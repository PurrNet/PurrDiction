using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Prediction.Decoding;
using PurrNet.Utils;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PurrNet.Prediction.Tests.Editor
{
    public sealed class PredictionFrameReaderRoundTripTests
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        private const ulong Baseline = 10;
        private const ulong FinalTick = 24;
        private const ulong OwnedUploadsFrom = 12;

        [OneTimeSetUp]
        public void RegisterPackers()
        {
            NetworkManager.CallAllRegisters();
            Hasher.PrepareType(typeof(DecodeInput));
            Hasher.PrepareType(typeof(DecodeState));
            Hasher.PrepareType(typeof(DecodeLedgerState));
            Hasher.PrepareType(typeof(DecodeProbe));
            Hasher.PrepareType(typeof(DecodeLedger));
            Hasher.PrepareType(typeof(PredictedHierarchyState));
            Hasher.PrepareType(typeof(InstanceDetails));
            Packer<DecodeInput>.RegisterWriter((p, v) => Packer<int>.Write(p, v.amount));
            Packer<DecodeInput>.RegisterReader((BitPacker p, ref DecodeInput v) => v.amount = Packer<int>.Read(p));
            Packer<DecodeState>.RegisterWriter((p, v) =>
            {
                Packer<int>.Write(p, v.value);
                Packer<int>.Write(p, v.starts);
            });
            Packer<DecodeState>.RegisterReader((BitPacker p, ref DecodeState v) =>
            {
                v.value = Packer<int>.Read(p);
                v.starts = Packer<int>.Read(p);
            });
            Packer<DecodeLedgerState>.RegisterWriter((p, v) => Packer<long>.Write(p, v.sum));
            Packer<DecodeLedgerState>.RegisterReader((BitPacker p, ref DecodeLedgerState v) => v.sum = Packer<long>.Read(p));
        }

        [Test]
        public void DecodedFramesMatchTheServerStatesInputsAndTopology()
        {
            using var f = new Fixture();
            var sink = new CollectingSink();
            var reader = new PredictionFrameReader(new Catalog(f.prefab));
            var blindSink = new CollectingSink();
            var blind = new PredictionFrameReader(new Catalog(f.prefab));
            PredictedObjectID owned = default;

            PredictedObjectID first = default, second = default, third = default;
            var delivered = new List<ulong>();
            for (ulong tick = Baseline; tick <= FinalTick; tick++)
            {
                if (tick == Baseline)
                {
                    first = f.CreateServerIdentity(100);
                    f.serverLedger.currentState.sum = 42;
                }
                if (tick == 11)
                    owned = f.CreateServerIdentity(300, f.recipient);
                if (tick >= OwnedUploadsFrom)
                {
                    var upload = f.UploadFromClient(owned, tick);
                    Assert.That(reader.AddUploadPacket(upload.firstTick, upload.tickCount, upload.payload),
                        Is.GreaterThan(0), $"upload at {tick} stores its new tick");
                    upload.payload.Dispose();
                }
                if (tick == 13)
                    second = f.CreateServerIdentity(700);
                if (tick == 18)
                    third = f.CreateServerIdentity(900);
                if (tick == 21)
                    f.server.hierarchy.Delete(first);

                using var packet = f.StepServer(tick);
                Assert.That(packet.full, Is.EqualTo(tick == Baseline));
                if (tick >= 16 && tick <= 18)
                    continue;

                if (tick == 19)
                    Assert.That(packet.baseline, Is.EqualTo(15UL), "the frame after the skipped ticks spans the gap");

                f.Deliver(packet);
                delivered.Add(tick);
                int endBit = packet.payload.ToByteData().length * 8;
                reader.ReadFrame(packet.tick, packet.baseline, packet.full, packet.payload, endBit, sink);
                blind.ReadFrame(packet.tick, packet.baseline, packet.full, packet.payload, endBit, blindSink);

                if (tick == 12)
                    AssertRebuildFrame(packet);
            }

            Assert.That(f.ClientVerifiedTick, Is.EqualTo(FinalTick), "the real client applied every frame");
            Assert.That(reader.lastAppliedTick, Is.EqualTo(FinalTick));
            Assert.That(sink.undecodable.FindAll(u => !u.reason.Contains("deterministic")), Is.Empty,
                "nothing but the deterministic-state notice may be undecodable:\n" +
                string.Join("\n", sink.undecodable.ConvertAll(u => $"{u.tick} {u.id}: {u.reason}")));

            int compared = 0;
            foreach (var state in sink.states)
            {
                if (state.type != typeof(DecodeState))
                    continue;
                Assert.That(f.snapshots.TryGetValue((state.tick, state.id), out var expected), Is.True,
                    $"decoded a state for {state.id} at {state.tick} that the server never had");
                var actual = (DecodeState)state.state;
                Assert.That(actual.value, Is.EqualTo(expected.value), $"{state.id}@{state.tick} value");
                Assert.That(actual.starts, Is.EqualTo(expected.starts), $"{state.id}@{state.tick} starts");
                compared++;
            }

            foreach (ulong tick in delivered)
            {
                foreach (var key in f.snapshots.Keys)
                {
                    if (key.tick != tick)
                        continue;
                    Assert.That(sink.states.Exists(s => s.tick == tick && s.id.Equals(key.id)), Is.True,
                        $"no decoded state for {key.id} at delivered tick {tick}");
                }
            }
            var thirdId = new PredictedComponentID(third, 0);
            Assert.That(sink.states.Exists(s => s.tick == 18 && s.id.Equals(thirdId) && !s.carried), Is.True,
                "the entrant spawned inside the gap is decoded from its lifecycle record");
            Assert.That(sink.states.Exists(s => s.carried), Is.True, "unchanged states are carried forward");
            Assert.That(compared, Is.EqualTo(36));

            Assert.That(reader.restoredInputsResolved, Is.GreaterThan(0UL), "the server restored the owner's inputs");
            Assert.That(blindSink.undecodable.Exists(u => u.reason.Contains("restored") || u.reason.Contains("upload")),
                Is.True, "without the uploads the restored inputs are reported");
            var ownedId = new PredictedComponentID(owned, 0);

            for (ulong tick = Baseline; tick <= FinalTick; tick++)
            {
                foreach (var key in f.snapshots.Keys)
                {
                    if (key.tick != tick)
                        continue;
                    var input = sink.inputs.Find(i => i.tick == tick && i.id.Equals(key.id));
                    Assert.That(input.id.Equals(key.id), Is.True, $"no decoded input for {key.id} at {tick}");
                    int expected = !key.id.Equals(ownedId) ? (int)tick : tick >= OwnedUploadsFrom ? 1000 + (int)tick : 0;
                    Assert.That(((DecodeInput)input.input).amount, Is.EqualTo(expected), $"{key.id} input at {tick}");
                }
            }

            for (ulong tick = Baseline; tick <= FinalTick; tick++)
            {
                var decoded = sink.topologies.Find(t => t.tick == tick);
                Assert.That(decoded.ids, Is.Not.Null, $"no topology decoded for tick {tick}");
                Assert.That(decoded.ids, Is.EquivalentTo(f.topologies[tick]), $"topology at {tick}");
            }
            Assert.That(f.topologies[22], Has.No.Member(first), "the deleted object left the topology");
            Assert.That(f.topologies[22], Has.Member(second));

            var ledgerId = new PredictedComponentID(new PredictedObjectID(1), 1);
            var ledgerFull = sink.states.Find(s => s.tick == Baseline && s.id.Equals(ledgerId));
            Assert.That(ledgerFull.state, Is.Not.Null);
            Assert.That(((DecodeLedgerState)ledgerFull.state).sum, Is.EqualTo(42));
        }

        private static void AssertRebuildFrame(Packet packet)
        {
            using var rest = BitPackerPool.Get();
            var pickle = typeof(BitPacker).GetMethod(nameof(BitPacker.PickleInto));
            var level = pickle.GetParameters()[1].DefaultValue;
            pickle.Invoke(packet.payload, new[] { rest, level });
            var bytes = rest.ToByteData().span.ToArray();
            int frameBits = packet.payload.positionInBits;
            using var rebuilt = PredictionFrameReader.RebuildFrame((uint)frameBits, 0, 0, bytes, null, out int endBit);
            int length = packet.payload.ToByteData().length;
            Assert.That(endBit, Is.EqualTo(length * 8));
            Assert.That(new BitData(rebuilt, 0, frameBits).Equals(new BitData(packet.payload, 0, frameBits)), Is.True,
                "RebuildFrame restores the frame bits");
        }

        private sealed class Catalog : IPredictionDecodeCatalog
        {
            private readonly GameObject _prefab;
            public Catalog(GameObject prefab) => _prefab = prefab;
            public BuiltInSystems builtInSystems => BuiltInSystems.Hierarchy;

            public IReadOnlyList<PredictedIdentity> GetAdditionalSystems()
                => new[] { (PredictedIdentity)PredictionFrameReader.CreateDetachedTemplate(typeof(DecodeLedger)) };

            public IReadOnlyList<PredictedIdentity> GetPieceComponents(int prefabId, int pieceIndex)
                => prefabId == 0 && pieceIndex == 0 ? _prefab.GetComponents<PredictedIdentity>() : null;

            public IReadOnlyList<Type> GetStaticModules(PredictedIdentity template) => Type.EmptyTypes;
        }

        private sealed class CollectingSink : IPredictionFrameSink
        {
            public readonly List<(ulong tick, PredictedComponentID id, Type type, object state, bool carried)> states = new();
            public readonly List<(ulong tick, PredictedComponentID id, object input)> inputs = new();
            public readonly List<(ulong tick, List<PredictedObjectID> ids)> topologies = new();
            public readonly List<(ulong tick, PredictedComponentID id, string reason)> undecodable = new();

            public void OnFrame(ulong serverTick, ulong baselineTick, bool full, int tickRate) { }

            public void OnTopology(ulong tick, PredictedHierarchyState state)
            {
                var ids = new List<PredictedObjectID>();
                for (int i = 0; i < state.spawnedPrefabs.Count; i++)
                    ids.Add(state.spawnedPrefabs[i].instanceId);
                topologies.Add((tick, ids));
            }

            public void OnState(ulong tick, PredictedComponentID id, PredictedIdentityState prediction, Type stateType,
                object state, bool carried)
                => states.Add((tick, id, stateType, state, carried));

            public void OnModuleState(ulong tick, PredictedComponentID id, int moduleIndex, Type stateType,
                object state, bool carried) { }

            public void OnInput(ulong tick, PredictedComponentID id, Type inputType, object input)
                => inputs.Add((tick, id, input));

            public void OnViewOffset(ulong tick, PlayerID player, int quantized) { }
            public void OnPhysicsEvents(ulong tick, PredictedComponentID id, Type dataType, object events) { }

            public void OnUndecodable(ulong tick, PredictedComponentID id, string reason)
                => undecodable.Add((tick, id, reason));
        }

        private sealed class Packet : IDisposable
        {
            public readonly ulong tick, baseline;
            public readonly bool full;
            public readonly BitPacker payload;

            public Packet(ulong tick, PlayerPacker prepared)
            {
                this.tick = tick;
                baseline = prepared.preparedBaselineTick;
                full = prepared.fullFrame;
                payload = Copy(prepared.packer);
            }

            public void Dispose() => payload.Dispose();
        }

        private sealed class Fixture : IDisposable
        {
            private readonly List<GameObject> _objects = new();
            private readonly List<NetworkManager> _networks = new();
            private readonly PredictedPrefabs _prefabs;
            private readonly List<PlayerPacker> _frames;
            private readonly PredictionManager.InputQueue _ack;
            private readonly PlayerID _recipient = new(7, false);
            internal PlayerID recipient => _recipient;
            private readonly double _previousCadence;
            internal readonly PredictionManager server, client;
            internal readonly DecodeLedger serverLedger;
            internal readonly GameObject prefab;
            internal readonly Dictionary<(ulong tick, PredictedComponentID id), DecodeState> snapshots = new();
            internal readonly Dictionary<ulong, List<PredictedObjectID>> topologies = new();

            internal Fixture()
            {
                _previousCadence = PredictionPerformanceTelemetry.reconcileIntervalSeconds;
                PredictionPerformanceTelemetry.reconcileIntervalSeconds = 0;
                server = CreateWorld("Frame reader server", true);
                client = CreateWorld("Frame reader client", false);
                serverLedger = server.RegisterSystem<DecodeLedger>();
                client.RegisterSystem<DecodeLedger>();
                prefab = NewObject("Frame reader prefab");
                prefab.AddComponent<DecodeProbe>();
                _prefabs = ScriptableObject.CreateInstance<PredictedPrefabs>();
                _prefabs.prefabs.Add(new PredictedPrefab { prefab = prefab, pooled = false, warmupCount = 0 });
                server.predictedPrefabs = _prefabs;
                client.predictedPrefabs = _prefabs;

                _frames = Get<List<PlayerPacker>>(server, "_clientFrames");
                _frames.Add(new PlayerPacker
                {
                    player = _recipient, packer = BitPackerPool.Get(), requiresFullCheckpoint = true
                });
                _ack = new PredictionManager.InputQueue();
                Get<Dictionary<PlayerID, PredictionManager.InputQueue>>(server, "_clientTicks").Add(_recipient, _ack);
            }

            internal ulong ClientVerifiedTick => Get<ulong>(client, "_verifiedServerTick");

            internal PredictedObjectID CreateServerIdentity(int value, PlayerID? owner = null)
            {
                var id = server.hierarchy.Create(0, new Vector3(5, 0, 0), Quaternion.identity, owner);
                Assert.That(id.HasValue, Is.True);
                Assert.That(server.hierarchy.TryGetGameObject(id, out var instance), Is.True);
                instance.GetComponent<DecodeProbe>().currentState.value = value;
                return id.Value;
            }

            internal Packet StepServer(ulong tick)
            {
                Set(server, "<localTick>k__BackingField", tick);
                Set(server, "<localTickInContext>k__BackingField", tick);
                Set(server, "<isVerified>k__BackingField", true);
                var systems = Get<PredictedSystemList>(server, "_systems");
                Invoke(server, "PrepareInputs");
                for (var i = 0; i < systems.Count; i++)
                {
                    systems[i].RunGetLatestUnityState();
                    systems[i].PrepareInput(true, !systems[i].owner.HasValue, tick, false);
                }
                Invoke(server, "SaveEnteringState", tick);
                Invoke(server, "CaptureInputHistory", tick);
                Invoke(server, "CaptureLifecycleHistory", tick);
                Invoke(server, "CapturePhysicsEventHierarchy", tick);
                Invoke(server, "WriteInitialFrameToOthers");
                Assert.That(_frames[0].preparedFrameTick, Is.EqualTo(tick));
                Snapshot(tick);

                var mode = Enum.Parse(typeof(PredictionManager).GetNestedType("HistorySaveMode", BindingFlags.NonPublic), "None");
                Invoke(server, "SimulateFrame", tick, mode, PredictionPassKind.Forward);
                for (var i = 0; i < systems.Count; i++)
                    systems[i].lastVerifiedTick = tick;
                Invoke(server, "CapturePhysicsEventState", tick);
                Invoke(server, "WriteEventHandles");
                var packet = new Packet(tick, _frames[0]);
                Set(server, "<isVerified>k__BackingField", false);
                return packet;
            }

            private void Snapshot(ulong tick)
            {
                var ids = new List<PredictedObjectID>();
                var state = server.hierarchy.currentState;
                for (int i = 0; i < state.spawnedPrefabs.Count; i++)
                {
                    var objectId = state.spawnedPrefabs[i].instanceId;
                    ids.Add(objectId);
                    if (server.hierarchy.TryGetGameObject(objectId, out var go) && go.TryGetComponent(out DecodeProbe probe))
                        snapshots[(tick, new PredictedComponentID(objectId, 0))] = probe.currentState;
                }
                topologies[tick] = ids;
            }

            internal (ulong firstTick, uint tickCount, BitPacker payload) UploadFromClient(PredictedObjectID id, ulong tick)
            {
                Assert.That(client.hierarchy.TryGetGameObject(id, out var instance), Is.True,
                    "the client holds its owned probe before uploading");
                var probe = instance.GetComponent<DecodeProbe>();
                var history = (History<DecodeInput>)typeof(PredictedIdentity<DecodeInput, DecodeState>)
                    .GetField("_inputHistory", Fields).GetValue(probe);
                history.Write(tick, new DecodeInput { amount = 1000 + (int)tick });
                Set(client, "<localTick>k__BackingField", tick);
                var owned = PurrNet.Pooling.DisposableList<PredictedIdentity>.Create(1);
                owned.Add(probe);
                try
                {
                    typeof(PredictionManager).GetMethod("FinalizeInputOnClient", Fields).Invoke(client, new object[] { owned });
                }
                catch (TargetInvocationException) { }
                finally { owned.Dispose(); }

                var cached = Get<BitPacker>(client, "_cachedInputPayload");
                Assert.That(cached, Is.Not.Null);
                ulong firstTick = Get<ulong>(client, "_cachedInputFirstTick");
                uint tickCount = Get<uint>(client, "_cachedInputTickCount");

                var forServer = BitPackerPool.Get();
                forServer.WriteBitsWithoutConsumingIt(cached, cached.positionInBits);
                forServer.ResetPositionAndMode(true);
                Invoke(server, "ReceivedInput", firstTick, tickCount, 0UL, forServer, new RPCInfo { sender = _recipient });

                var forReader = BitPackerPool.Get();
                forReader.WriteBitsWithoutConsumingIt(cached, cached.positionInBits);
                return (firstTick, tickCount, forReader);
            }

            internal void Deliver(Packet packet)
            {
                var prepared = _frames[0];
                Assert.That(prepared.preparedFrameTick, Is.EqualTo(packet.tick));
                var visibility = Get<Dictionary<PlayerID, PlayerVisibilityTimeline>>(server, "_playerVisibility")[_recipient];
                Invoke(server, "HandleVisibilityFrameSent", _recipient, visibility, packet.tick);
                Invoke(server, "MarkPendingVisibilityDeletesSent", _recipient, packet.tick);
                Invoke(server, "CommitPreparedDesyncHeals", _recipient);
                if (prepared.fullFrame)
                    prepared.BeginFullFrame(packet.tick);
                prepared.fullFrame = false;
                prepared.sentVisibilityTick = packet.tick;
                prepared.lastSentFrameTick = packet.tick;
                prepared.preparedVisibilityTick = 0;
                prepared.preparedFrameTick = 0;
                _frames[0] = prepared;

                Set(client, "_nextHistoryResyncRequestAt", double.PositiveInfinity);
                var copy = Copy(packet.payload);
                try
                {
                    int bytes = copy.ToByteData().length;
                    copy.ResetPositionAndMode(true);
                    Invoke(client, "HandleFrameFromServer", packet.tick, packet.baseline,
                        packet.tick, packet.full, false, default(PackedInt), false, default(PackedInt),
                        new BitPackerWithLength(bytes, copy));
                }
                catch { copy.Dispose(); throw; }
                Invoke(client, "ProcessQueuedFrames", true);
                _ack.ackedServerTick = Get<ulong>(client, "_ackedServerTick");
            }

            private PredictionManager CreateWorld(string name, bool asServer)
            {
                var network = NewObject(name + " network").AddComponent<NetworkManager>();
                _networks.Add(network);
                Set(typeof(NetworkManager), network, asServer ? "<isServer>k__BackingField" : "<isClient>k__BackingField", true);
                var ticks = new TickManager(20, network, null, asServer);
                Set(typeof(NetworkManager), network, asServer ? "_serverTickManager" : "_clientTickManager", ticks);
                var manager = NewObject(name).AddComponent<PredictionManager>();
                Set(typeof(NetworkIdentity), manager, "<networkManager>k__BackingField", network);
                manager.SetIsSpawned(true, asServer);
                Set(manager, "<cachedIsServer>k__BackingField", asServer);
                Set(manager, "<tickRate>k__BackingField", 20);
                Set(manager, "<tickDelta>k__BackingField", 1f / 20);
                Set(manager, "<localTick>k__BackingField", 20UL);
                Set(manager, "<localTickInContext>k__BackingField", 20UL);
                Set(manager, "_physicsProvider", default(PredictionPhysicsProvider));
                Set(manager, "_updateViewMode", UpdateViewMode.None);
                var hierarchy = manager.RegisterSystem<PredictedHierarchy>();
                Set(manager, "<hierarchy>k__BackingField", hierarchy);
                return manager;
            }

            private GameObject NewObject(string name)
            {
                var go = new GameObject(name);
                _objects.Add(go);
                return go;
            }

            public void Dispose()
            {
                PredictionPerformanceTelemetry.reconcileIntervalSeconds = _previousCadence;
                foreach (var manager in new[] { client, server })
                {
                    if (!manager)
                        continue;
                    if (manager.hierarchy)
                        manager.hierarchy.Cleanup();
                    var systems = Get<PredictedSystemList>(manager, "_systems");
                    foreach (var identity in systems)
                        identity.ReleasePredictionStateForPool();
                    systems.Clear();
                    Get<Dictionary<PredictedComponentID, PredictedIdentity>>(manager, "_instanceMap").Clear();
                    Set(manager, "_systemsCount", 0);
                    Set(manager, "<hierarchy>k__BackingField", null);
                    Invoke(manager, "CleanupAllSystems");
                    manager.SetIsSpawned(false, true);
                    manager.SetIsSpawned(false, false);
                    var pools = Get<GameObjectPoolCollection>(manager, "_pools");
                    pools?.Dispose();
                    Set(manager, "_pools", null);
                    var parent = Get<GameObject>(manager, "_poolParent");
                    if (parent)
                        Object.DestroyImmediate(parent);
                }
                foreach (var network in _networks)
                {
                    Set(typeof(NetworkManager), network, "<isServer>k__BackingField", false);
                    Set(typeof(NetworkManager), network, "<isClient>k__BackingField", false);
                }
                for (var i = _objects.Count - 1; i >= 0; i--)
                    if (_objects[i]) Object.DestroyImmediate(_objects[i]);
                if (_prefabs) Object.DestroyImmediate(_prefabs);
            }
        }

        private static BitPacker Copy(BitPacker source)
        {
            int end = source.positionInBits;
            int bytes = source.ToByteData().length;
            var result = BitPackerPool.Get();
            source.ResetPositionAndMode(true);
            result.WriteBits(source, bytes * 8);
            source.SetBitPosition(end);
            result.SetBitPosition(end);
            return result;
        }

        private static T Get<T>(PredictionManager manager, string name) => (T)Field(typeof(PredictionManager), name).GetValue(manager);
        private static void Set(PredictionManager manager, string name, object value) => Set(typeof(PredictionManager), manager, name, value);
        private static void Set(Type type, object target, string name, object value) => Field(type, name).SetValue(target, value);

        private static FieldInfo Field(Type type, string name)
        {
            var result = type.GetField(name, Fields);
            Assert.That(result, Is.Not.Null, $"Missing field {type.Name}.{name}");
            return result;
        }

        private static object Invoke(PredictionManager manager, string name, params object[] args)
        {
            var method = typeof(PredictionManager).GetMethod(name, Fields);
            Assert.That(method, Is.Not.Null, $"Missing method PredictionManager.{name}");
            try { return method.Invoke(manager, args); }
            catch (TargetInvocationException error)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }
    }

    public struct DecodeInput : IPredictedData
    {
        public int amount;
        public void Dispose() { }
    }

    public struct DecodeState : IPredictedData<DecodeState>
    {
        public int value, starts;
        public void Dispose() { }
    }

    public struct DecodeLedgerState : IPredictedData<DecodeLedgerState>
    {
        public long sum;
        public void Dispose() { }
    }

    public sealed class DecodeLedger : DeterministicIdentity<DecodeLedgerState>
    {
        protected override void Simulate(ref DecodeLedgerState state, sfloat delta) { }
    }

    public sealed class DecodeProbe : PredictedIdentity<DecodeInput, DecodeState>
    {
        protected override DecodeState GetInitialState() => new() { value = -50 };
        protected override void SimulationStart() => currentState.starts++;
        protected override void GetFinalInput(ref DecodeInput input)
            => input.amount = owner.HasValue ? 1000 + (int)predictionManager.localTick : (int)predictionManager.localTick;
        protected override void Simulate(DecodeInput input, ref DecodeState state, float delta) => state.value += input.amount;
    }
}
