using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Utils;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PurrNet.Prediction.Tests.Editor
{
    public sealed class PredictedRigidbodySpawnSmoothnessTests
    {
        private const int TickRate = 30;
        private const float TickDelta = 1f / TickRate;
        private const int FramesPerTick = 2;
        private const float FrameDelta = TickDelta / FramesPerTick;
        private const float Speed = 10f;
        private const float NominalFrameStep = Speed * FrameDelta;
        private const ulong LeadTicks = 4;
        private const ulong SpawnTick = 20;
        private const ulong EndTick = 45;
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;

        [OneTimeSetUp]
        public void RegisterPackers()
        {
            NetworkManager.CallAllRegisters();
            Hasher.PrepareType(typeof(PredictedHierarchyState));
            Hasher.PrepareType(typeof(InstanceDetails));
            Hasher.PrepareType(typeof(PredictedTransformState));
            Hasher.PrepareType(typeof(UnityRigidbodyState));
            Hasher.PrepareType(typeof(UnityRigidbody2DState));
            Hasher.PrepareType(typeof(SpawnTestRigState));
            Packer<SpawnTestRigState>.RegisterWriter((p, v) => Packer<bool>.Write(p, v.spawned));
            Packer<SpawnTestRigState>.RegisterReader((BitPacker p, ref SpawnTestRigState v) =>
                v.spawned = Packer<bool>.Read(p));
            DeltaPacker<SpawnTestRigState>.Register(
                (BitPacker p, SpawnTestRigState old, SpawnTestRigState value) => DeltaPacker<bool>.Write(p, old.spawned, value.spawned),
                (BitPacker p, SpawnTestRigState old, ref SpawnTestRigState value) => DeltaPacker<bool>.Read(p, old.spawned, ref value.spawned));
        }

        private bool _previousIgnoreFailingMessages;

        [SetUp]
        public void SetUp()
        {
            _previousIgnoreFailingMessages = UnityEngine.TestTools.LogAssert.ignoreFailingMessages;
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = _previousIgnoreFailingMessages;
        }

        [TestCase(PredictionPolicy.FullPrediction)]
        [TestCase(PredictionPolicy.SoftCorrection)]
        [TestCase(PredictionPolicy.ServerRelay)]
        [TestCase(PredictionPolicy.PredictedIfOwned)]
        [TestCase(PredictionPolicy.PredictedIfOwnedWithSoftFallback)]
        public void PredictedSpawnVisualMotionIsSmooth(PredictionPolicy policy)
        {
            var trace = RunScenario(new ScenarioOptions
            {
                policy = policy,
                predictedSpawn = true,
                clientOwnsBody = false
            });

            AssertSmoothMotion(trace, policy, "predicted spawn (unowned)", isRelayedOnClient: IsUnownedRelay(policy));
        }

        [TestCase(PredictionPolicy.PredictedIfOwned)]
        [TestCase(PredictionPolicy.PredictedIfOwnedWithSoftFallback)]
        public void OwnedPredictedSpawnVisualMotionIsSmooth(PredictionPolicy policy)
        {
            var trace = RunScenario(new ScenarioOptions
            {
                policy = policy,
                predictedSpawn = true,
                clientOwnsBody = true
            });

            AssertSmoothMotion(trace, policy, "predicted spawn (owned)", isRelayedOnClient: false);
        }

        [TestCase(PredictionPolicy.FullPrediction)]
        [TestCase(PredictionPolicy.SoftCorrection)]
        [TestCase(PredictionPolicy.ServerRelay)]
        [TestCase(PredictionPolicy.PredictedIfOwned)]
        [TestCase(PredictionPolicy.PredictedIfOwnedWithSoftFallback)]
        public void ServerOnlySpawnVisualMotionIsSmooth(PredictionPolicy policy)
        {
            var trace = RunScenario(new ScenarioOptions
            {
                policy = policy,
                predictedSpawn = false,
                clientOwnsBody = false
            });

            AssertSmoothMotion(trace, policy, "server-only spawn", isRelayedOnClient: IsUnownedRelay(policy));
        }

        [TestCase(PredictionPolicy.ServerRelay)]
        [TestCase(PredictionPolicy.PredictedIfOwned)]
        public void ServerOnlyCoalescedSpawnDoesNotMoveAtHalfSpeed(PredictionPolicy policy)
        {
            var trace = RunScenario(new ScenarioOptions
            {
                policy = policy,
                predictedSpawn = false,
                clientOwnsBody = false,
                coalesceFirstTwoSpawnFrames = true
            });

            AssertSmoothMotion(trace, policy, "coalesced server-only spawn", isRelayedOnClient: true);
        }

        [TestCase(PredictionPolicy.FullPrediction)]
        [TestCase(PredictionPolicy.SoftCorrection)]
        [TestCase(PredictionPolicy.ServerRelay)]
        [TestCase(PredictionPolicy.PredictedIfOwned)]
        [TestCase(PredictionPolicy.PredictedIfOwnedWithSoftFallback)]
        public void ScenePlacedInitialFullFrameVisualMotionIsSmooth(PredictionPolicy policy)
        {
            var trace = RunScenePlacedScenario(policy);
            bool relayed = IsUnownedRelay(policy);

            Assert.That(trace.samples.Count, Is.GreaterThan(10), $"{policy}: too few visual samples");
            Assert.That(trace.maxBackwardStep, Is.LessThan(0.01f),
                $"{policy} (scene-placed): visual position jumped backwards by {trace.maxBackwardStep:F3}m\n{trace.Format()}");

            // Scene body already moved to x=3.33m on server before full frame tick 11; relayed view must not slide from 0.
            if (relayed)
            {
                Assert.That(trace.samples[0].x, Is.GreaterThan(3.0f),
                    $"{policy} (scene-placed): relayed view slid from default origin instead of starting at verified pose\n{trace.Format()}");
                AssertSteadyRelaySpeed(trace, policy, "scene-placed");
            }
            else
            {
                Assert.That(trace.samples[0].rbX, Is.GreaterThan(4.0f),
                    $"{policy} (scene-placed): body did not replay forward on initial full frame\n{trace.Format()}");
                if (policy is PredictionPolicy.SoftCorrection or PredictionPolicy.PredictedIfOwnedWithSoftFallback)
                {
                    Assert.That(trace.samples[0].x, Is.GreaterThan(3.0f),
                        $"{policy} (scene-placed): soft-corrected view slid from default origin instead of full-frame pose\n{trace.Format()}");
                    for (int i = 1; i < trace.samples.Count; i++)
                    {
                        double dclk = trace.samples[i].clock - trace.samples[i - 1].clock;
                        if (dclk > 1e-4d)
                        {
                            double unitsPerTick = trace.samples[i].dx / dclk;
                            Assert.That(unitsPerTick, Is.InRange(Speed * TickDelta * 0.9, Speed * TickDelta * 1.1),
                                $"{policy} (scene-placed): velocity mismatch {unitsPerTick:F4} m/tick at sample {i}\n{trace.Format()}");
                        }
                    }
                }
            }
        }

        [TestCase(PredictionPolicy.SoftCorrection)]
        [TestCase(PredictionPolicy.PredictedIfOwnedWithSoftFallback)]
        public void PredictedSpawnWithShiftedInstanceIdPreservesSoftCorrectionSmoothness(PredictionPolicy policy)
        {
            var trace = RunScenario(new ScenarioOptions
            {
                policy = policy,
                predictedSpawn = true,
                clientOwnsBody = false,
                serverSpawnsDecoyBeforeSpawn = true
            });

            AssertSmoothMotion(trace, policy, "predicted spawn with shifted id", isRelayedOnClient: false);
        }

        [TestCase(PredictionPolicy.FullPrediction)]
        [TestCase(PredictionPolicy.SoftCorrection)]
        [TestCase(PredictionPolicy.PredictedIfOwnedWithSoftFallback)]
        public void PredictedSpawnWithGravityVisualMotionIsSmooth(PredictionPolicy policy)
        {
            var trace = RunScenario(new ScenarioOptions
            {
                policy = policy,
                predictedSpawn = true,
                clientOwnsBody = false,
                useGravity = true
            });

            Assert.That(trace.samples.Count, Is.GreaterThan(10), $"{policy} (gravity): too few samples");
            Assert.That(trace.maxBackwardStep, Is.LessThan(0.01f),
                $"{policy} (gravity): falling body snapped upwards by {trace.maxBackwardStep:F3}m\n{trace.Format()}");
            Assert.That(trace.stalledFramesAtSpawn, Is.EqualTo(0),
                $"{policy} (gravity): falling body stalled for {trace.stalledFramesAtSpawn} frames\n{trace.Format()}");
        }

        [TestCase(PredictionPolicy.FullPrediction)]
        [TestCase(PredictionPolicy.SoftCorrection)]
        [TestCase(PredictionPolicy.ServerRelay)]
        [TestCase(PredictionPolicy.PredictedIfOwned)]
        [TestCase(PredictionPolicy.PredictedIfOwnedWithSoftFallback)]
        public void PredictedRigidbody2DPredictedSpawnIsSmooth(PredictionPolicy policy)
        {
            var trace = RunScenario(new ScenarioOptions
            {
                policy = policy,
                predictedSpawn = true,
                clientOwnsBody = false,
                use2D = true
            });

            AssertSmoothMotion(trace, policy, "2D predicted spawn", isRelayedOnClient: IsUnownedRelay(policy));
        }

        [Test]
        public void PooledSoftCorrectionBodyDoesNotLeakFrozenVelocityOnRecycle()
        {
            var previousSimMode = Physics.simulationMode;
            Physics.simulationMode = SimulationMode.Script;
            try
            {
                var clientPlayer = new PlayerID(new PackedULong(2), false);
                using var client = new PeerWorld(new ScenarioOptions
                {
                    policy = PredictionPolicy.SoftCorrection,
                    predictedSpawn = false,
                    clientOwnsBody = false
                }, isServer: false, bodyOwner: null, clientPlayer: clientPlayer, sceneBody: false);

                var go = client.InstantiateTrackedPrefab();
                go.SetActive(true);
                client.manager.RegisterInstance(go, new PredictedObjectID(50), null, false, false);

                var prb = go.GetComponent<PredictedRigidbody>();
                prb.linearVelocity = new Vector3(25f, 0f, 0f);

                // Freeze body as NotifyReplayStart does during replay.
                Set(client.manager, "<isReplaying>k__BackingField", true);
                prb.OnReplayStart();

                // Recycle the same pooled GameObject for a brand new object ID during replay.
                client.manager.UnregisterInstance(go, false, false);
                client.manager.RegisterInstance(go, new PredictedObjectID(51), null, false, false);

                // Ending replay must not restore the old object's frozen 25 m/s velocity onto the recycled spawn.
                prb.OnReplayEnd();
                Set(client.manager, "<isReplaying>k__BackingField", false);

                Assert.That(prb.linearVelocity.magnitude, Is.LessThan(0.01f),
                    $"Recycled SoftCorrection body leaked stale frozen velocity {prb.linearVelocity}");
            }
            finally
            {
                Physics.simulationMode = previousSimMode;
            }
        }

        private static bool IsUnownedRelay(PredictionPolicy policy)
            => policy is PredictionPolicy.ServerRelay or PredictionPolicy.PredictedIfOwned;

        private static void AssertSmoothMotion(MotionTrace trace, PredictionPolicy policy, string mode, bool isRelayedOnClient)
        {
            Assert.That(trace.samples.Count, Is.GreaterThan(10), $"{policy} ({mode}): too few visual samples");
            Assert.That(trace.maxBackwardStep, Is.LessThan(0.01f),
                $"{policy} ({mode}): visual position jumped backwards by {trace.maxBackwardStep:F3}m\n{trace.Format()}");

            if (!isRelayedOnClient)
            {
                Assert.That(trace.stalledFramesAtSpawn, Is.EqualTo(0),
                    $"{policy} ({mode}): visual body stalled for {trace.stalledFramesAtSpawn} frames at spawn\n{trace.Format()}");
                Assert.That(trace.maxForwardStep, Is.LessThan(NominalFrameStep * 1.3f),
                    $"{policy} ({mode}): visual body rubberbanded/jumped forward by {trace.maxForwardStep:F3}m\n{trace.Format()}");
                Assert.That(trace.minMovingStep, Is.GreaterThan(NominalFrameStep * 0.8f),
                    $"{policy} ({mode}): visual body slowed down to {trace.minMovingStep:F3}m/frame\n{trace.Format()}");
            }
            else
            {
                Assert.That(trace.maxForwardStep, Is.LessThan(NominalFrameStep * 1.35f),
                    $"{policy} ({mode}): relayed body teleported forward by {trace.maxForwardStep:F3}m\n{trace.Format()}");
                Assert.That(trace.stampedBeforeFirstVerification, Is.False,
                    $"{policy} ({mode}): unverified relayed spawn polluted view buffer with stale server ticks\n{trace.Format()}");
                Assert.That(trace.hadDuplicateSpawnAnchor, Is.False,
                    $"{policy} ({mode}): relayed body created duplicate (S, pos(S)) -> (S+1, pos(S)) flat dead tick\n{trace.Format()}");
                AssertSteadyRelaySpeed(trace, policy, mode);
            }
        }

        private static void AssertSteadyRelaySpeed(MotionTrace trace, PredictionPolicy policy, string mode)
        {
            // After the first partial-tick ramp frame when relayViewTick crosses the anchor tick,
            // every subsequent frame must advance at nominal speed (no half-speed stretch, no stall).
            int firstMovingIndex = -1;
            for (int i = 1; i < trace.samples.Count; i++)
            {
                if (trace.samples[i].dx > 0.01f)
                {
                    firstMovingIndex = i;
                    break;
                }
            }

            Assert.That(firstMovingIndex, Is.GreaterThan(0),
                $"{policy} ({mode}): relayed body never started moving\n{trace.Format()}");

            for (int i = firstMovingIndex + 1; i < trace.samples.Count; i++)
            {
                float dx = trace.samples[i].dx;
                Assert.That(dx, Is.InRange(NominalFrameStep * 0.75f, NominalFrameStep * 1.35f),
                    $"{policy} ({mode}): irregular relayed step dx={dx:F4} at sample {i} (f={trace.samples[i].frame})\n{trace.Format()}");
            }
        }

        private sealed class ScenarioOptions
        {
            public PredictionPolicy policy;
            public bool predictedSpawn;
            public bool clientOwnsBody;
            public bool coalesceFirstTwoSpawnFrames;
            public bool serverSpawnsDecoyBeforeSpawn;
            public bool useGravity;
            public bool use2D;
        }

        private sealed class Packet : IDisposable
        {
            public readonly ulong tick;
            public readonly ulong baseline;
            public readonly bool full;
            public readonly BitPacker payload;

            public Packet(ulong tick, ulong baseline, bool full, BitPacker source)
            {
                this.tick = tick;
                this.baseline = baseline;
                this.full = full;
                payload = Copy(source);
            }

            public void Dispose() => payload.Dispose();
        }

        private sealed class MotionTrace
        {
            public readonly List<(int frame, ulong localTick, ulong verifiedTick, double clock, float x, float dx, float rbX)> samples = new();
            public float maxBackwardStep;
            public float maxForwardStep;
            public float minMovingStep = float.MaxValue;
            public int stalledFramesAtSpawn;
            public bool stampedBeforeFirstVerification;
            public bool hadDuplicateSpawnAnchor;

            public string Format()
            {
                var sb = new StringBuilder();
                sb.AppendLine($"samples={samples.Count} maxBackward={maxBackwardStep:F4} maxForward={maxForwardStep:F4} stalledAtSpawn={stalledFramesAtSpawn}");
                int limit = Math.Min(samples.Count, 30);
                for (int i = 0; i < limit; i++)
                {
                    var s = samples[i];
                    sb.AppendLine($"  f={s.frame,2} local={s.localTick,2} ver={s.verifiedTick,2} clk={s.clock,6:F2} gfx={s.x,7:F4} dx={s.dx,7:F4} rb={s.rbX,7:F4}");
                }
                return sb.ToString();
            }
        }

        private static MotionTrace RunScenePlacedScenario(PredictionPolicy policy)
        {
            var previousSimMode = Physics.simulationMode;
            var previousCadence = PredictionPerformanceTelemetry.reconcileIntervalSeconds;
            Physics.simulationMode = SimulationMode.Script;
            PredictionPerformanceTelemetry.reconcileIntervalSeconds = 0;

            var packets = new List<Packet>();
            try
            {
                var clientPlayer = new PlayerID(new PackedULong(2), false);
                var options = new ScenarioOptions
                {
                    policy = policy,
                    predictedSpawn = false,
                    clientOwnsBody = false
                };

                using (var server = new PeerWorld(options, isServer: true, bodyOwner: null, clientPlayer: clientPlayer, sceneBody: true))
                {
                    // Advance server 10 ticks before client joins so the scene body is already moving away from origin.
                    for (ulong tick = 1; tick <= 10; tick++)
                        server.StepServer(tick).Dispose();
                    server.RequestFullSyncForClient();
                    for (ulong tick = 11; tick <= EndTick; tick++)
                        packets.Add(server.StepServer(tick));
                }

                var trace = new MotionTrace();
                using (var client = new PeerWorld(options, isServer: false, bodyOwner: null, clientPlayer: clientPlayer, sceneBody: true))
                {
                    client.StepClientTick();
                    client.StepView(FrameDelta);
                    client.StepClientTick();
                    client.StepView(FrameDelta);

                    // Deliver initial full frame (tick 11) with body already at ~3.33m.
                    client.Receive(packets[0]);
                    client.ProcessFrames();

                    int nextPacketIdx = 1;
                    int renderFrame = 0;
                    bool sawFirstSample = false;
                    float prevPos = 0f;
                    bool everMoved = false;

                    for (ulong step = 0; step < (EndTick - 11); step++)
                    {
                        for (int sub = 0; sub < FramesPerTick; sub++)
                        {
                            renderFrame++;
                            if (sub == 0)
                                client.StepClientTick();

                            ulong curLocal = client.manager.localTick;
                            while (nextPacketIdx < packets.Count && packets[nextPacketIdx].tick + LeadTicks <= curLocal)
                            {
                                client.Receive(packets[nextPacketIdx]);
                                nextPacketIdx++;
                            }

                            client.ProcessFramesIfAny();
                            client.StepView(FrameDelta);

                            var body = client.FindSpawnedTransform();
                            if (body != null)
                                RecordSample(trace, client, body, renderFrame, false, ref sawFirstSample, ref prevPos, ref everMoved);
                        }
                    }
                }

                return trace;
            }
            finally
            {
                for (int i = 0; i < packets.Count; i++)
                    packets[i].Dispose();
                Physics.simulationMode = previousSimMode;
                PredictionPerformanceTelemetry.reconcileIntervalSeconds = previousCadence;
            }
        }

        private static MotionTrace RunScenario(ScenarioOptions options)
        {
            var previousSimMode = Physics.simulationMode;
            var previousSimMode2D = Physics2D.simulationMode;
            var previousCadence = PredictionPerformanceTelemetry.reconcileIntervalSeconds;
            Physics.simulationMode = SimulationMode.Script;
            Physics2D.simulationMode = SimulationMode2D.Script;
            PredictionPerformanceTelemetry.reconcileIntervalSeconds = 0;

            var packets = new List<Packet>();
            try
            {
                var clientPlayer = new PlayerID(new PackedULong(2), false);
                PlayerID? bodyOwner = options.clientOwnsBody ? clientPlayer : null;

                using (var server = new PeerWorld(options, isServer: true, bodyOwner: bodyOwner, clientPlayer: clientPlayer, sceneBody: false))
                {
                    for (ulong tick = 10; tick <= EndTick; tick++)
                        packets.Add(server.StepServer(tick));
                }

                var trace = new MotionTrace();
                using (var client = new PeerWorld(options, isServer: false, bodyOwner: bodyOwner, clientPlayer: clientPlayer, sceneBody: false))
                {
                    client.Receive(packets[0]);
                    client.ProcessFrames();
                    Set(client.manager, "<localTick>k__BackingField", 10UL + LeadTicks);
                    Set(client.manager, "<localTickInContext>k__BackingField", 10UL + LeadTicks);

                    int nextPacketIdx = 1;
                    int renderFrame = 0;
                    bool sawFirstSample = false;
                    float prevPos = 0f;
                    bool everMoved = false;

                    for (ulong step = 0; step < (EndTick - 10); step++)
                    {
                        for (int sub = 0; sub < FramesPerTick; sub++)
                        {
                            renderFrame++;
                            if (sub == 0)
                                client.StepClientTick();

                            ulong curLocal = client.manager.localTick;
                            while (nextPacketIdx < packets.Count && packets[nextPacketIdx].tick + LeadTicks <= curLocal)
                            {
                                // Hold SpawnTick+1 by one tick so SpawnTick+1 and SpawnTick+2 arrive together.
                                if (options.coalesceFirstTwoSpawnFrames &&
                                    packets[nextPacketIdx].tick == SpawnTick + 1 &&
                                    packets[nextPacketIdx].tick + LeadTicks + 1 > curLocal)
                                {
                                    break;
                                }

                                client.Receive(packets[nextPacketIdx]);
                                nextPacketIdx++;
                            }

                            client.ProcessFramesIfAny();
                            client.StepView(FrameDelta);

                            var body = client.FindSpawnedTransform();
                            if (body != null)
                            {
                                if (body.PresentsRelayedView(client.manager))
                                {
                                    if (!body.lastVerifiedTick.HasValue && body.viewInterpolationBufferSize > 0)
                                        trace.stampedBeforeFirstVerification = true;
                                    if (body.lastVerifiedTick.HasValue &&
                                        body.lastVerifiedTick.Value == SpawnTick + 1 &&
                                        body.viewAnchorTick == SpawnTick + 1 &&
                                        body.viewNextSampleTick == SpawnTick + 2 &&
                                        !options.predictedSpawn)
                                    {
                                        trace.hadDuplicateSpawnAnchor = true;
                                    }
                                }

                                RecordSample(trace, client, body, renderFrame, options.useGravity, ref sawFirstSample, ref prevPos, ref everMoved);
                            }
                        }
                    }
                }

                return trace;
            }
            finally
            {
                for (int i = 0; i < packets.Count; i++)
                    packets[i].Dispose();
                Physics.simulationMode = previousSimMode;
                Physics2D.simulationMode = previousSimMode2D;
                PredictionPerformanceTelemetry.reconcileIntervalSeconds = previousCadence;
            }
        }

        private static void RecordSample(
            MotionTrace trace,
            PeerWorld client,
            PredictedTransform body,
            int renderFrame,
            bool useGravity,
            ref bool sawFirstSample,
            ref float prevPos,
            ref bool everMoved)
        {
            // For gravity tests, measure downward displacement (-y) so forward motion is positive.
            float pos = useGravity ? -body.graphics.position.y : body.graphics.position.x;
            float rbPos = useGravity ? -body.transform.position.y : body.transform.position.x;
            float dx = sawFirstSample ? pos - prevPos : 0f;

            if (sawFirstSample)
            {
                if (dx < 0f && -dx > trace.maxBackwardStep)
                    trace.maxBackwardStep = -dx;
                if (dx > trace.maxForwardStep)
                    trace.maxForwardStep = dx;
                if (!everMoved)
                {
                    if (Mathf.Abs(dx) > 0.005f)
                        everMoved = true;
                    else
                        trace.stalledFramesAtSpawn++;
                }
                if (everMoved && dx > 0f && dx < trace.minMovingStep)
                    trace.minMovingStep = dx;
            }

            double clk = body.PresentsRelayedView(client.manager)
                ? client.manager.relayViewTick
                : client.manager.viewTick;
            trace.samples.Add((renderFrame, client.manager.localTick, client.VerifiedTick, clk, pos, dx, rbPos));
            prevPos = pos;
            sawFirstSample = true;
        }

        private sealed class PeerWorld : IDisposable
        {
            private readonly List<Object> _cleanup = new();
            private readonly ScenarioOptions _options;
            private readonly bool _isServer;
            private readonly PlayerID _clientPlayer;
            public readonly PredictionManager manager;
            private readonly List<PlayerPacker> _frames;
            private readonly PredictionManager.InputQueue _input;
            private readonly GameObject _prefab;
            private readonly GameObject _decoyPrefab;
            private readonly SpawnTestRig _rig;
            private readonly Action<PredictedPreSpawn> _preSpawnHandler;
            private bool _sentFirstFull;

            public ulong VerifiedTick => Get<ulong>(manager, "_verifiedServerTick");

            public PeerWorld(ScenarioOptions options, bool isServer, PlayerID? bodyOwner, PlayerID clientPlayer, bool sceneBody)
            {
                _options = options;
                _isServer = isServer;
                _clientPlayer = clientPlayer;

                var netGo = Track(new GameObject(isServer ? "ServerNet" : "ClientNet"));
                var net = netGo.AddComponent<NetworkManager>();
                var tickMgr = new TickManager(TickRate, net, null, isServer);
                Set(typeof(NetworkManager), net, "_clientTickManager", tickMgr);
                Set(typeof(NetworkManager), net, "<isServer>k__BackingField", isServer);
                Set(typeof(NetworkManager), net, "<isClient>k__BackingField", !isServer);

                var pmGo = Track(new GameObject(isServer ? "ServerPM" : "ClientPM"));
                manager = pmGo.AddComponent<PredictionManager>();
                Set(typeof(NetworkIdentity), manager, "<networkManager>k__BackingField", net);
                Set(typeof(NetworkIdentity), manager, "_isSpawnedServer", isServer);
                Set(typeof(NetworkIdentity), manager, "_isSpawnedClient", !isServer);
                Set(manager, "<cachedIsServer>k__BackingField", isServer);
                Set(manager, "<tickRate>k__BackingField", TickRate);
                Set(manager, "<tickDelta>k__BackingField", TickDelta);
                Set(manager, "<localTick>k__BackingField", 10UL);
                Set(manager, "<localTickInContext>k__BackingField", 10UL);
                Set(manager, "_physicsProvider", options.use2D
                    ? PredictionPhysicsProvider.UnityPhysics2D
                    : PredictionPhysicsProvider.UnityPhysics3D);
                Set(manager, "_updateViewMode", UpdateViewMode.None);
                Set(manager, "_tickManager", tickMgr);
                if (!isServer)
                    manager.KeepStableLocalPlayer(clientPlayer);

                _prefab = CreateBodyPrefab(options);

                _decoyPrefab = Track(new GameObject("DecoyProp"));
                _decoyPrefab.SetActive(false);
                _decoyPrefab.AddComponent<PredictedTransform>();

                var prefabs = ScriptableObject.CreateInstance<PredictedPrefabs>();
                Track(prefabs);
                prefabs.prefabs = new List<PredictedPrefab>
                {
                    new PredictedPrefab { prefab = _prefab, pooled = false },
                    new PredictedPrefab { prefab = _decoyPrefab, pooled = false }
                };
                manager.predictedPrefabs = prefabs;
                var poolParent = Get<GameObject>(manager, "_poolParent");
                if (poolParent)
                    Track(poolParent);

                var hierarchy = manager.RegisterSystem<PredictedHierarchy>();
                Set(manager, "<hierarchy>k__BackingField", hierarchy);

                _preSpawnHandler = ev =>
                {
                    if (ev.predictionManager != manager || !ev.gameObject)
                        return;
                    InvokeAwake(ev.gameObject);
                };
                PredictedHierarchy.onPreSpawn += _preSpawnHandler;

                if (sceneBody)
                {
                    var sceneGo = InstantiateTrackedPrefab();
                    sceneGo.SetActive(true);
                    manager.hierarchy.ReserveSceneObject(sceneGo, -1);
                    manager.hierarchy.RegisterReservedSceneObjects();
                    if (isServer)
                        ApplyInitialBodyVelocity(sceneGo, new Vector3(Speed, 0f, 0f));
                }

                if (options.predictedSpawn)
                {
                    var rigGo = Track(new GameObject("SpawnRig"));
                    _rig = rigGo.AddComponent<SpawnTestRig>();
                    _rig.prefab = _prefab;
                    _rig.spawnTick = SpawnTick;
                    _rig.initialVelocity = options.useGravity ? Vector3.zero : new Vector3(Speed, 0f, 0f);
                    _rig.bodyOwner = bodyOwner;
                    manager.RegisterInstance(rigGo, new PredictedObjectID(100), null, false, false);
                }

                if (isServer)
                {
                    _frames = Get<List<PlayerPacker>>(manager, "_clientFrames");
                    var queues = Get<Dictionary<PlayerID, PredictionManager.InputQueue>>(manager, "_clientTicks");
                    _input = new PredictionManager.InputQueue();
                    queues[clientPlayer] = _input;

                    var packer = new PlayerPacker { player = clientPlayer, packer = new BitPacker(512) };
                    _frames.Add(packer);
                    Get<List<PlayerID>>(manager, "_pendingFullSync").Add(clientPlayer);
                }
            }

            public void RequestFullSyncForClient()
            {
                Get<List<PlayerID>>(manager, "_pendingFullSync").Add(_clientPlayer);
                _sentFirstFull = false;
            }

            public GameObject InstantiateTrackedPrefab()
            {
                var go = Track(Object.Instantiate(_prefab, Vector3.zero, Quaternion.identity));
                InvokeAwake(go);
                return go;
            }

            private GameObject CreateBodyPrefab(ScenarioOptions options)
            {
                var prefab = Track(new GameObject("SpawnedRB"));
                prefab.SetActive(false);
                var gfx = new GameObject("Graphics").transform;
                gfx.SetParent(prefab.transform, false);

                var settings = ScriptableObject.CreateInstance<TransformInterpolationSettings>();
                Track(settings);

                if (options.use2D)
                {
                    var rb2d = prefab.AddComponent<Rigidbody2D>();
                    rb2d.gravityScale = options.useGravity ? 1f : 0f;
                    rb2d.linearDamping = 0f;
                    rb2d.angularDamping = 0f;
                }
                else
                {
                    var rb = prefab.AddComponent<Rigidbody>();
                    rb.useGravity = options.useGravity;
                    rb.linearDamping = 0f;
                    rb.angularDamping = 0f;
                }

                var pt = prefab.AddComponent<PredictedTransform>();
                var so = new SerializedObject(pt);
                so.FindProperty("_graphics").objectReferenceValue = gfx;
                so.FindProperty("_interpolationSettings").objectReferenceValue = settings;
                so.ApplyModifiedPropertiesWithoutUndo();

                if (options.use2D)
                {
                    var prb2d = prefab.AddComponent<PredictedRigidbody2D>();
                    prb2d.SetPredictionPolicyOverride(options.policy);
                }
                else
                {
                    var prb = prefab.AddComponent<PredictedRigidbody>();
                    prb.SetPredictionPolicyOverride(options.policy);
                }

                return prefab;
            }

            private static void ApplyInitialBodyVelocity(GameObject go, Vector3 velocity)
            {
                if (go.TryGetComponent(out PredictedRigidbody prb))
                    prb.linearVelocity = velocity;
                else if (go.TryGetComponent(out PredictedRigidbody2D prb2d))
                    prb2d.linearVelocity = new Vector2(velocity.x, velocity.y);
            }

            private static void InvokeAwake(GameObject go)
            {
                var components = go.GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = 0; i < components.Length; i++)
                {
                    var m = components[i].GetType().GetMethod("Awake",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    m?.Invoke(components[i], null);
                }
            }

            public Packet StepServer(ulong tick)
            {
                Set(manager, "<localTick>k__BackingField", tick);
                Set(manager, "<localTickInContext>k__BackingField", tick);
                Set(manager, "<isSimulating>k__BackingField", true);
                Set(manager, "<isVerified>k__BackingField", true);

                var systems = Get<PredictedSystemList>(manager, "_systems");
                int count = Get<int>(manager, "_systemsCount");

                for (int i = 0; i < count; i++)
                    systems[i].SynchronizeEffectivePredictionPolicy();

                for (int i = 0; i < count; i++)
                {
                    if (!systems[i].isEventHandler)
                        systems[i].RunSaveState(tick);
                }

                Invoke(manager, "CaptureInputHistory", tick);
                Invoke(manager, "CaptureLifecycleHistory", tick);
                Invoke(manager, "CapturePhysicsEventHierarchy", tick);
                Set(manager, "_lastWrittenFrameTick", tick);

                bool sendingFull = !_sentFirstFull;
                if (sendingFull)
                {
                    Invoke(manager, "FlushPendingFullSyncs");
                    _sentFirstFull = true;
                }

                Invoke(manager, "WriteInitialFrameToOthers");

                // Simulate systems + server-only spawns + physics
                Invoke(manager, "SimulateSystems", tick, TickDelta);

                if (_options.serverSpawnsDecoyBeforeSpawn && tick == SpawnTick - 1)
                    manager.hierarchy.Create(_decoyPrefab, new Vector3(0f, 100f, 0f), Quaternion.identity);

                if (!_options.predictedSpawn && tick == SpawnTick && _rig == null && FindSpawnedTransform() == null)
                {
                    var created = manager.hierarchy.Create(_prefab, Vector3.zero, Quaternion.identity);
                    if (created.HasValue && manager.hierarchy.TryGetGameObject(created.Value, out var go))
                    {
                        ApplyInitialBodyVelocity(go, _options.useGravity ? Vector3.zero : new Vector3(Speed, 0f, 0f));
                    }
                }

                if (_options.use2D)
                    Physics2D.Simulate(TickDelta);
                else
                    Physics.Simulate(TickDelta);

                count = Get<int>(manager, "_systemsCount");
                for (int i = 0; i < count; i++)
                {
                    systems[i].RunGetLatestUnityState();
                    systems[i].lastVerifiedTick = tick;
                }

                Invoke(manager, "CapturePhysicsEventState", tick);
                Invoke(manager, "WriteEventHandles");

                var frame = _frames[0];
                var packet = new Packet(frame.preparedFrameTick, frame.preparedBaselineTick, frame.fullFrame, frame.packer);
                frame.sentVisibilityTick = tick;
                frame.lastSentFrameTick = tick;
                frame.preparedVisibilityTick = 0;
                if (frame.fullFrame)
                {
                    frame.BeginFullFrame(tick);
                    frame.fullFrame = false;
                }
                frame.preparedFrameTick = 0;
                frame.frameSendSchedule.MarkSent(tick, packet.full);
                _frames[0] = frame;
                _input.ackedServerTick = tick;

                Set(manager, "<isSimulating>k__BackingField", false);
                Set(manager, "<localTick>k__BackingField", tick + 1);
                Set(manager, "<localTickInContext>k__BackingField", tick + 1);
                return packet;
            }

            public void StepClientTick()
            {
                Invoke(manager, "OnPreTick");
                Invoke(manager, "OnPostTick");
            }

            public void Receive(Packet packet)
            {
                var copy = Copy(packet.payload);
                int byteLen = copy.positionInBytes;
                copy.ResetPosition();
                var wrapped = new BitPackerWithLength(byteLen, copy);
                Invoke(manager, "HandleFrameFromServer",
                    packet.tick, packet.baseline, packet.tick, packet.full, false, (PackedInt)0, false, (PackedInt)0, wrapped);
            }

            public void ProcessFrames()
            {
                Invoke(manager, "ProcessQueuedFrames", true);
            }

            public void ProcessFramesIfAny()
            {
                var deltas = Get<System.Collections.ICollection>(manager, "_deltas");
                if (deltas.Count > 0)
                    Invoke(manager, "ProcessQueuedFrames", true);
            }

            public void StepView(float dt)
            {
                Set(manager, "<viewPassId>k__BackingField", manager.viewPassId + 1);
                Invoke(manager, "AdvanceViewClock", dt);
                Invoke(manager, "AdvanceRelayViewOffset", dt);
                var systems = Get<PredictedSystemList>(manager, "_systems");
                int count = Get<int>(manager, "_systemsCount");
                for (int i = 0; i < count; i++)
                    systems[i].RunUpdateView(dt);
                for (int i = 0; i < count; i++)
                    systems[i].RunLateUpdateView(dt);
            }

            public PredictedTransform FindSpawnedTransform()
            {
                var systems = Get<PredictedSystemList>(manager, "_systems");
                int count = Get<int>(manager, "_systemsCount");
                for (int i = 0; i < count; i++)
                {
                    if (systems[i] is PredictedTransform pt && pt && pt.graphics)
                        return pt;
                }
                return null;
            }

            private T Track<T>(T obj) where T : Object
            {
                _cleanup.Add(obj);
                return obj;
            }

            public void Dispose()
            {
                PredictedHierarchy.onPreSpawn -= _preSpawnHandler;
                if (manager)
                {
                    var systems = Get<PredictedSystemList>(manager, "_systems");
                    int count = Get<int>(manager, "_systemsCount");
                    var toDestroy = new List<GameObject>();
                    for (int i = 0; i < count; i++)
                    {
                        var s = systems[i];
                        if (s && s.gameObject != manager.gameObject && !toDestroy.Contains(s.gameObject))
                            toDestroy.Add(s.gameObject);
                    }
                    for (int i = 0; i < toDestroy.Count; i++)
                    {
                        if (toDestroy[i])
                            Object.DestroyImmediate(toDestroy[i]);
                    }
                }
                for (int i = _cleanup.Count - 1; i >= 0; i--)
                {
                    if (_cleanup[i])
                        Object.DestroyImmediate(_cleanup[i]);
                }
                _cleanup.Clear();
            }
        }

        public struct SpawnTestRigState : IPredictedData<SpawnTestRigState>
        {
            public bool spawned;

            public void Dispose() { }
        }

        private sealed class SpawnTestRig : PredictedIdentity<SpawnTestRigState>
        {
            public GameObject prefab;
            public ulong spawnTick;
            public Vector3 initialVelocity;
            public PlayerID? bodyOwner;

            protected override SpawnTestRigState Interpolate(SpawnTestRigState from, SpawnTestRigState to, float t) => to;

            protected override void Simulate(ref SpawnTestRigState state, float delta)
            {
                if (state.spawned || !prefab || predictionManager.localTickInContext < spawnTick)
                    return;

                var created = hierarchy.Create(prefab, Vector3.zero, Quaternion.identity, bodyOwner);
                if (created.HasValue && hierarchy.TryGetGameObject(created.Value, out var go))
                {
                    if (go.TryGetComponent(out PredictedRigidbody prb))
                    {
                        if (!prb.shouldSkipReplaySpawnInitialization)
                            prb.linearVelocity = initialVelocity;
                    }
                    else if (go.TryGetComponent(out PredictedRigidbody2D prb2d))
                    {
                        if (!prb2d.shouldSkipReplaySpawnInitialization)
                            prb2d.linearVelocity = new Vector2(initialVelocity.x, initialVelocity.y);
                    }
                }

                state.spawned = true;
            }
        }

        private static BitPacker Copy(BitPacker source)
        {
            var copy = BitPackerPool.Get();
            copy.WriteBitDataWithoutConsumingIt(new BitData(source, 0, source.positionInBits));
            return copy;
        }

        private static T Get<T>(object target, string name) => (T)Field(target.GetType(), name).GetValue(target);

        private static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

        private static void Set(Type type, object target, string name, object value) => Field(type, name).SetValue(target, value);

        private static FieldInfo Field(Type type, string name)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                var field = current.GetField(name, Fields);
                if (field != null)
                    return field;
            }

            throw new MissingFieldException(type.FullName, name);
        }

        private static void Invoke(object target, string name, params object[] args)
        {
            var types = new Type[args.Length];
            for (int i = 0; i < args.Length; i++)
                types[i] = args[i].GetType();

            for (var current = target.GetType(); current != null; current = current.BaseType)
            {
                var method = current.GetMethod(name, Fields, null, types, null);
                if (method != null)
                {
                    method.Invoke(target, args);
                    return;
                }
            }

            throw new MissingMethodException(target.GetType().FullName, name);
        }
    }
}
