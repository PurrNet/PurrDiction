using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using PurrNet.Packing;
using PurrNet.Pooling;
using PurrNet.Utils;

namespace PurrNet.Prediction.Decoding
{
    public sealed class PredictionFrameReader
    {
        private static readonly uint[] NoModules = Array.Empty<uint>();
        private static readonly Type[] NoTypes = Type.EmptyTypes;

        private readonly IPredictionDecodeCatalog _catalog;
        private readonly Dictionary<PredictedComponentID, Track> _tracks = new(PredictionIdComparers.Components);
        private readonly List<Track> _systems = new();
        private readonly Track _hierarchy;
        private HashSet<PredictedComponentID> _live = new(PredictionIdComparers.Components);
        private readonly HashSet<long> _reportedPieces = new();

        private int _tickRate;
        private ulong _lastAppliedTick;
        private bool _hasApplied;
        private bool _awaitingFull = true;

        private BitPacker _carriedPayload;
        private readonly List<InputSpan> _carriedEntries = new();
        private ulong _carriedTick;
        private bool _hasCarried;

        private readonly Dictionary<ulong, Dictionary<PredictedComponentID, BitPacker>> _uploads = new();

        public PredictionFrameReader(IPredictionDecodeCatalog catalog)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));

            var builtIns = catalog.builtInSystems;
            AddBuiltIn(builtIns, BuiltInSystems.Hierarchy, typeof(PredictedHierarchy));
            AddBuiltIn(builtIns, BuiltInSystems.Players, typeof(PredictedPlayers));
            AddBuiltIn(builtIns, BuiltInSystems.Physics3D, typeof(Predicted3DPhysics));
            AddBuiltIn(builtIns, BuiltInSystems.Physics2D, typeof(Predicted2DPhysics));
            AddBuiltIn(builtIns, BuiltInSystems.Time, typeof(PredictedTime));
            AddBuiltIn(builtIns, BuiltInSystems.Random, typeof(PredictedRandomSystem));

            var additional = catalog.GetAdditionalSystems();
            if (additional != null)
            {
                for (int i = 0; i < additional.Count; i++)
                    AddSystem(additional[i]);
            }

            if ((builtIns & BuiltInSystems.Hierarchy) != 0)
                _hierarchy = _systems[0];
        }

        public ulong lastAppliedTick => _lastAppliedTick;

        public int tickRate => _tickRate;

        public bool awaitingFullFrame => _awaitingFull;

        public static object CreateDetachedTemplate(Type type) => FormatterServices.GetUninitializedObject(type);

        public static BitPacker RebuildFrame(uint frameBits, uint sharedStart, uint sharedBits,
            BitPackerWithLength rest, BitPackerWithLength shared, out int frameEndBit)
        {
            var frame = PredictionManager.DecodeFrame(frameBits, sharedStart, sharedBits, rest, shared);
            frameEndBit = frame.originalLength * 8;
            return frame.packer;
        }

        public static BitPacker RebuildFrame(uint frameBits, uint sharedStart, uint sharedBits,
            byte[] rest, byte[] shared, out int frameEndBit)
            => RebuildFrame(frameBits, sharedStart, sharedBits, Wrap(rest), Wrap(shared), out frameEndBit);

        private static BitPackerWithLength Wrap(byte[] bytes)
        {
            int length = bytes?.Length ?? 0;
            var packer = BitPackerPool.Get();
            if (length > 0)
            {
                var span = packer.GetSpan(length);
                bytes.AsSpan().CopyTo(span);
                packer.AdvanceBytes(length);
            }
            packer.ResetPositionAndMode(true);
            return new BitPackerWithLength(length, packer);
        }

        public void AddUploadedInput(ulong tick, PredictedComponentID id, BitPacker bits, int bitOrigin, int bitLength)
        {
            if (bits == null || bitLength <= 0)
                return;
            if (!_uploads.TryGetValue(tick, out var perTick))
            {
                perTick = new Dictionary<PredictedComponentID, BitPacker>(PredictionIdComparers.Components);
                _uploads[tick] = perTick;
            }

            if (perTick.ContainsKey(id))
                return;
            var copy = new BitPacker(((bitLength + 7) >> 3) + 8);
            copy.WriteBitDataWithoutConsumingIt(new BitData(bits, bitOrigin, bitLength));
            perTick[id] = copy;
        }

        public int AddUploadPacket(ulong firstTick, uint tickCount, BitPacker payload)
        {
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));
            var bytes = payload.ToByteData();
            using var source = BitPackerPool.Get();
            source.WriteBytes(bytes.span);
            source.ResetPositionAndMode(true);
            return ParseUpload(firstTick, tickCount, source, bytes.length * 8);
        }

        public int AddUploadPacket(ulong firstTick, uint tickCount, byte[] payload, int bitLength)
        {
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));
            using var source = BitPackerPool.Get();
            source.WriteBytes(payload);
            source.ResetPositionAndMode(true);
            return ParseUpload(firstTick, tickCount, source, Math.Min(bitLength, payload.Length * 8));
        }

        public ulong restoredInputsResolved => _restoredResolved;

        private ulong _restoredResolved;
        private readonly Dictionary<PredictedComponentID, int> _uploadIndexScratch = new(PredictionIdComparers.Components);

        private int ParseUpload(ulong firstTick, uint tickCount, BitPacker payload, int endBit)
        {
            if (tickCount > PredictionManager.MaxInputWindow ||
                (tickCount > 0 && firstTick > ulong.MaxValue - (tickCount - 1)))
                return 0;

            int stored = 0;
            using var expandedA = BitPackerPool.Get();
            using var expandedB = BitPackerPool.Get();
            var prevExpanded = expandedA;
            var curExpanded = expandedB;
            var prevSpans = new List<PredictionManager.InputHistorySpan>();
            var curSpans = new List<PredictionManager.InputHistorySpan>();
            uint viewOffset = 0;
            uint relayOffset = 0;

            try
            {
                for (uint i = 0; i < tickCount; i++)
                {
                    if (payload.positionInBits >= endBit)
                        return stored;
                    PredictionManager.ReadViewOffset(payload, ref viewOffset);
                    PredictionManager.ReadRelayOffset(payload, ref relayOffset);
                    uint blockBits = Packer<PackedUInt>.Read(payload);
                    int blockStart = payload.positionInBits;
                    if (blockBits > (uint)(endBit - blockStart))
                        return stored;

                    curExpanded.ResetPositionAndMode(false);
                    curSpans.Clear();
                    bool indexedPrevious = false;

                    bool keptRoster = i > 0 && Packer<bool>.Read(payload);
                    uint count;
                    if (keptRoster)
                    {
                        count = (uint)prevSpans.Count;
                        if (count > 0 && !PredictionManager.ExpandUploadPatches(payload, blockStart + (int)blockBits, count,
                                prevExpanded, prevSpans, curExpanded, curSpans))
                            return stored;
                    }
                    else
                    {
                        count = Packer<PackedUInt>.Read(payload);
                    }

                    for (uint e = 0; !keptRoster && e < count; e++)
                    {
                        var id = Packer<PredictedComponentID>.Read(payload);
                        if (Packer<bool>.Read(payload))
                        {
                            if (!PredictionManager.TryFindPreviousInputSpan(prevSpans, (int)e, id, _uploadIndexScratch,
                                    ref indexedPrevious, out int previousIndex))
                                return stored;
                            var previous = prevSpans[previousIndex];
                            int origin = curExpanded.positionInBits;
                            curExpanded.WriteBitDataWithoutConsumingIt(
                                new BitData(prevExpanded, previous.bitOrigin, previous.bitLength));
                            curSpans.Add(new PredictionManager.InputHistorySpan
                                { id = id, bitOrigin = origin, bitLength = previous.bitLength });
                        }
                        else if (Packer<bool>.Read(payload))
                        {
                            if (!PredictionManager.TryShareSameUploadSpan(payload, (int)e, id, curSpans))
                                return stored;
                        }
                        else
                        {
                            int length = checked((int)(uint)Packer<PackedUInt>.Read(payload));
                            int sourceOrigin = payload.positionInBits;
                            if (length > endBit - sourceOrigin)
                                return stored;
                            payload.SkipBits(length);
                            int origin = curExpanded.positionInBits;
                            curExpanded.WriteBitDataWithoutConsumingIt(new BitData(payload, sourceOrigin, length));
                            curSpans.Add(new PredictionManager.InputHistorySpan
                                { id = id, bitOrigin = origin, bitLength = length });
                        }
                    }

                    if (payload.positionInBits - blockStart != (int)blockBits)
                        return stored;

                    ulong tick = firstTick + i;
                    if (!_uploads.ContainsKey(tick))
                    {
                        var perTick = new Dictionary<PredictedComponentID, BitPacker>(PredictionIdComparers.Components);
                        for (int s = 0; s < curSpans.Count; s++)
                        {
                            var span = curSpans[s];
                            if (perTick.ContainsKey(span.id))
                                continue;
                            var copy = new BitPacker(((span.bitLength + 7) >> 3) + 8);
                            copy.WriteBitDataWithoutConsumingIt(new BitData(curExpanded, span.bitOrigin, span.bitLength));
                            perTick[span.id] = copy;
                        }
                        _uploads[tick] = perTick;
                        stored++;
                    }

                    (prevExpanded, curExpanded) = (curExpanded, prevExpanded);
                    (prevSpans, curSpans) = (curSpans, prevSpans);
                }
            }
            catch (Exception)
            {
            }

            return stored;
        }

        public void ReadFrame(ulong serverTick, ulong baselineTick, bool fullFrame, BitPacker frame, int frameEndBit,
            IPredictionFrameSink sink)
        {
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));
            if (sink == null)
                throw new ArgumentNullException(nameof(sink));

            if (_hasApplied && serverTick <= _lastAppliedTick)
            {
                sink.OnUndecodable(serverTick, default,
                    $"frame {serverTick} is not newer than the last decoded frame {_lastAppliedTick}; the client discards it");
                return;
            }

            if (!fullFrame && _awaitingFull)
            {
                sink.OnUndecodable(serverTick, default,
                    "delta frame before a full frame (stream start or after a failed frame); the client discards it too");
                return;
            }

            if (!fullFrame && baselineTick > _lastAppliedTick)
            {
                sink.OnUndecodable(serverTick, default,
                    $"delta frame continues tick {baselineTick} but only {_lastAppliedTick} was decoded; waiting for a full frame");
                _awaitingFull = true;
                return;
            }

            using var packer = BitPackerPool.Get();
            packer.WriteBitDataWithoutConsumingIt(new BitData(frame, 0, frameEndBit));
            packer.ResetPositionAndMode(true);

            var ctx = new FrameContext
            {
                tick = serverTick,
                baseline = fullFrame ? 0 : baselineTick,
                full = fullFrame,
                endBit = frameEndBit,
                sink = sink
            };

            try
            {
                if (fullFrame)
                    ReadFullFrame(packer, ctx);
                else
                {
                    sink.OnFrame(serverTick, baselineTick, false, _tickRate);
                    ReadDeltaFrame(packer, ctx);
                }

                CarryInputs(ctx);
                _lastAppliedTick = serverTick;
                _hasApplied = true;
                if (fullFrame)
                    _awaitingFull = false;
                PruneUploads();
            }
            catch (Exception exception)
            {
                sink.OnUndecodable(serverTick, default,
                    $"frame structure could not be decoded past bit {packer.positionInBits}: {exception.Message}. " +
                    "Deltas are skipped until the next full frame.");
                _awaitingFull = true;
                DropCarriedInputs();
            }
            finally
            {
                ctx.transcript?.Dispose();
            }
        }

        private void ReadFullFrame(BitPacker frame, FrameContext ctx)
        {
            _tickRate = Packer<PackedInt>.Read(frame);
            Packer<float>.Read(frame);
            Packer<uint>.Read(frame);
            ctx.sink.OnFrame(ctx.tick, 0, true, _tickRate);

            ReadVisibilityDeletes(frame);
            var hierarchy = ReadHierarchyRecord(frame, ctx);
            if (hierarchy != null)
                ApplyFrameTopology(ctx, hierarchy);

            ReadStateSection(frame, ctx, false);

            var transcript = new InputTranscript(ctx.tick);
            ctx.transcript = transcript;
            transcript.BeginTick();
            AddressedPredictionRecords.ReadSection(
                (id, _, payload, bits) => transcript.AddBits(id, payload, 0, bits),
                frame,
                (id, error, _, _) => ctx.sink.OnUndecodable(ctx.tick, id, $"first input record skipped: {error.Message}"));
            EmitInputs(ctx, ctx.tick);

            var events = ReadPhysicsHistory(frame, ctx);
            if (events.Count != 0)
                throw new InvalidOperationException("a full frame carried historical physics batches");

            ReadStateSection(frame, ctx, true);
        }

        private void ReadDeltaFrame(BitPacker frame, FrameContext ctx)
        {
            ulong tick = ctx.tick;
            ulong baseline = ctx.baseline;

            ReadVisibilityDeletes(frame);
            var hierarchy = ReadHierarchyRecord(frame, ctx);
            ReadInputHistory(frame, ctx);
            var lifecycle = ReadLifecycleHistory(frame, ctx);

            if (frame.positionInBits >= ctx.endBit)
                throw new InvalidOperationException("missing addressed state section length");
            uint stateBits = Packer<PackedUInt>.Read(frame);
            int stateStart = frame.positionInBits;
            if (stateStart > ctx.endBit || stateBits > (uint)(ctx.endBit - stateStart))
                throw new InvalidOperationException("addressed state section exceeds its frame");
            frame.SetBitPosition(stateStart + (int)stateBits);
            var events = ReadPhysicsHistory(frame, ctx);
            int eventsStart = frame.positionInBits;

            int eventIndex = 0;
            for (ulong gapTick = baseline + 1; gapTick < tick; gapTick++)
            {
                if (lifecycle != null)
                {
                    int index = (int)(gapTick - baseline - 1);
                    if (index < 0 || index >= lifecycle.Count)
                        throw new InvalidOperationException($"missing lifecycle tick {gapTick}");
                    ApplyLifecycleTick(ctx, gapTick, lifecycle[index]);
                }

                EmitInputs(ctx, gapTick);
                EmitPhysics(ctx, events, gapTick, ref eventIndex);
            }

            if (hierarchy != null)
                ApplyFrameTopology(ctx, hierarchy);

            frame.SetBitPosition(stateStart);
            ReadStateSection(frame, ctx, false);
            if (frame.positionInBits != stateStart + (int)stateBits)
            {
                ctx.sink.OnUndecodable(tick, default,
                    $"state section ended at bit {frame.positionInBits}, expected {stateStart + (int)stateBits}");
            }

            EmitInputs(ctx, tick);
            frame.SetBitPosition(eventsStart);
            ReadStateSection(frame, ctx, true);
        }

        private static void ReadVisibilityDeletes(BitPacker frame)
        {
            uint count = Packer<PackedUInt>.Read(frame);
            for (uint i = 0; i < count; i++)
                Packer<PredictedObjectID>.Read(frame);
        }

        #region Hierarchy and topology

        private sealed class PendingHierarchy
        {
            public RecordResult result;
            public PredictedHierarchyState topology;
        }

        private PendingHierarchy ReadHierarchyRecord(BitPacker frame, FrameContext ctx)
        {
            bool hasHierarchy = Packer<bool>.Read(frame);
            if (hasHierarchy != (_hierarchy != null))
            {
                throw new InvalidOperationException(hasHierarchy
                    ? "the frame carries a hierarchy but the catalog disables BuiltInSystems.Hierarchy"
                    : "the catalog enables BuiltInSystems.Hierarchy but the frame carries none");
            }

            if (!hasHierarchy)
                return null;

            if (!ctx.full && !Packer<bool>.Read(frame))
            {
                var carried = CarryForward(_hierarchy, ctx.baseline);
                Commit(_hierarchy, carried, ctx.tick, false);
                return new PendingHierarchy
                {
                    result = carried,
                    topology = carried.identity.state is PredictedHierarchyState carriedState ? carriedState : default
                };
            }

            PendingHierarchy pending = null;
            Exception failure = null;
            AddressedPredictionRecords.ReadOne((id, isFull, payload, bits) =>
            {
                if (!id.Equals(_hierarchy.id))
                    throw new InvalidOperationException($"hierarchy record has id {id}, expected {_hierarchy.id}");
                var result = DecodeRecord(_hierarchy, payload, ctx.full || isFull, ctx.baseline);
                if (payload.positionInBits != bits)
                    throw new InvalidOperationException($"consumed {payload.positionInBits} of {bits} bits");
                pending = new PendingHierarchy
                {
                    result = result,
                    topology = result.identity.state is PredictedHierarchyState state ? state : default
                };
            }, frame, (id, error, declared, consumed) => failure = error);

            if (failure != null || pending == null)
                throw new InvalidOperationException(
                    $"required hierarchy record could not be decoded: {failure?.Message ?? "missing"}");

            Commit(_hierarchy, pending.result, ctx.tick, false);
            return pending;
        }

        private void ApplyFrameTopology(FrameContext ctx, PendingHierarchy pending)
        {
            _hierarchy.lastVerifiedTick = ctx.tick;
            _hierarchy.quarantined = false;
            ApplyTopology(ctx, ctx.tick, pending.topology);
            Emit(ctx.sink, _hierarchy, ctx.tick, pending.result);
        }

        private void ApplyTopology(FrameContext ctx, ulong tick, PredictedHierarchyState state)
        {
            var next = new HashSet<PredictedComponentID>(PredictionIdComparers.Components);
            for (int i = 0; i < _systems.Count; i++)
                next.Add(_systems[i].id);

            int count = state.spawnedPrefabs.isDisposed ? 0 : state.spawnedPrefabs.Count;
            for (int r = 0; r < count; r++)
            {
                var record = state.spawnedPrefabs[r];
                int prefabId = record.prefabId.value;
                uint pieceIndex = record.pieceIndex.value;
                var components = _catalog.GetPieceComponents(prefabId, (int)pieceIndex);
                if (components == null)
                {
                    long key = ((long)prefabId << 32) | pieceIndex;
                    if (_reportedPieces.Add(key))
                    {
                        ctx.sink.OnUndecodable(tick, new PredictedComponentID(record.instanceId, 0),
                            $"catalog has no component layout for prefab {prefabId} piece {pieceIndex}; its records are skipped");
                    }
                    continue;
                }

                for (int c = 0; c < components.Count; c++)
                {
                    var template = components[c];
                    if (template is null)
                        continue;
                    var id = new PredictedComponentID(record.instanceId, (uint)c);
                    var type = template.GetType();
                    if (!_tracks.TryGetValue(id, out var track) || track.templateType != type ||
                        track.prefabId != prefabId || track.pieceIndex != pieceIndex)
                    {
                        track = new Track(id, template, false, _catalog.GetStaticModules(template))
                        {
                            prefabId = prefabId,
                            pieceIndex = pieceIndex
                        };
                        _tracks[id] = track;
                    }
                    else if (!track.live || !Nullable.Equals(track.owner, record.owner) ||
                             !Nullable.Equals(track.parent, record.parent))
                    {
                        track.lastVerifiedTick = null;
                    }

                    track.owner = record.owner;
                    track.parent = record.parent;
                    next.Add(id);
                }
            }

            foreach (var id in _live)
            {
                if (!next.Contains(id) && _tracks.TryGetValue(id, out var gone))
                    gone.live = false;
            }

            foreach (var id in next)
            {
                if (_tracks.TryGetValue(id, out var track))
                    track.live = true;
            }

            _live = next;
            ctx.sink.OnTopology(tick, state);
        }

        #endregion

        #region State sections

        private void ReadStateSection(BitPacker frame, FrameContext ctx, bool eventHandlers)
        {
            List<Track> carry = null;
            if (!ctx.full && ctx.baseline > 0)
            {
                carry = new List<Track>();
                foreach (var id in _live)
                {
                    if (_tracks.TryGetValue(id, out var track) && track.isEventHandler == eventHandlers &&
                        !track.isHierarchy && track.lastVerifiedTick is { } verified && verified >= ctx.baseline)
                        carry.Add(track);
                }
            }

            var seen = new HashSet<PredictedComponentID>(PredictionIdComparers.Components);
            AddressedPredictionRecords.ReadSectionInPlace((id, isFull, payload, bits) =>
            {
                int origin = payload.positionInBits;
                if (!_live.Contains(id) || !_tracks.TryGetValue(id, out var track))
                {
                    ctx.sink.OnUndecodable(ctx.tick, id,
                        $"record ({bits} bits) for a component that is not live in the decoded topology; skipped like the client does");
                    return;
                }

                if (track.isEventHandler != eventHandlers || track.isHierarchy)
                {
                    ctx.sink.OnUndecodable(ctx.tick, id,
                        $"record ({bits} bits) in the wrong state section for {track.templateType.Name}; skipped like the client does");
                    return;
                }

                if (!seen.Add(id))
                    throw new InvalidOperationException($"duplicate addressed state record {id}");

                bool full = ctx.full || isFull;
                if (track.quarantined && !full)
                {
                    ctx.sink.OnUndecodable(ctx.tick, id,
                        $"delta record ({bits} bits) skipped: an earlier record of this component failed, waiting for a full record");
                    return;
                }

                ulong recordBaseline = ctx.baseline;
                if (!full && Packer<bool>.Read(payload))
                {
                    uint offset = Packer<PackedUInt>.Read(payload);
                    if (offset == 0 || offset >= ctx.tick - ctx.baseline)
                        throw new MissingPredictionBaselineException($"invalid entering baseline offset {offset}");
                    recordBaseline = ctx.tick - offset;
                }

                var result = DecodeRecord(track, payload, full, recordBaseline);
                int consumed = payload.positionInBits - origin;
                if (consumed != bits)
                    throw new InvalidOperationException($"decoder consumed {consumed} of the record's {bits} bits");

                Commit(track, result, ctx.tick, true);
                Emit(ctx.sink, track, ctx.tick, result);
            }, frame, (id, error, declared, consumed) =>
            {
                seen.Add(id);
                if (_tracks.TryGetValue(id, out var failed))
                    failed.quarantined = true;
                ctx.sink.OnUndecodable(ctx.tick, id,
                    $"record skipped by its length ({declared} bits, decoder stopped after {consumed}): {error.Message}");
            });

            if (carry == null)
                return;

            for (int i = 0; i < carry.Count; i++)
            {
                var track = carry[i];
                if (seen.Contains(track.id) || track.quarantined || !track.live)
                    continue;
                try
                {
                    var result = CarryForward(track, ctx.baseline);
                    Commit(track, result, ctx.tick, true);
                    Emit(ctx.sink, track, ctx.tick, result);
                }
                catch (Exception exception)
                {
                    track.quarantined = true;
                    ctx.sink.OnUndecodable(ctx.tick, track.id,
                        $"omitted record could not be carried forward: {exception.Message}");
                }
            }
        }

        private sealed class RecordResult
        {
            public Type[] staticModules;
            public uint[] dynamicModules;
            public bool storeModuleSet;
            public ModuleDecodeCodec[] moduleCodecs;
            public DecodedModuleValue[] modules;
            public bool[] modulesCarried;
            public DecodedIdentityValue identity;
            public bool identityCarried;
            public bool identityWithoutState;
        }

        private RecordResult DecodeRecord(Track track, BitPacker payload, bool full, ulong baseline)
        {
            var codec = track.codec;
            if (codec.kind == DecodedIdentityKind.Unsupported)
                throw new NotSupportedException(
                    $"{track.templateType.Name} overrides the record format; only PredictedIdentity<STATE>, " +
                    "DeterministicIdentity<STATE>, StatelessPredictedIdentity and StaticPredictedIdentity are decodable");

            var result = new RecordResult();
            if (full)
            {
                uint staticCount = 0;
                uint staticHash = 0;
                if (payload.ReadBit())
                {
                    staticCount = Packer<PackedUInt>.Read(payload);
                    if (staticCount > 0)
                        staticHash = Packer<uint>.Read(payload);
                }
                result.staticModules = ResolveStaticModules(track, staticCount, staticHash);

                if (Packer<bool>.Read(payload))
                {
                    DisposableList<uint> incoming = default;
                    Packer<DisposableList<uint>>.Read(payload, ref incoming);
                    result.dynamicModules = ToArray(incoming);
                    result.storeModuleSet = true;
                }
                else
                {
                    result.dynamicModules = NoModules;
                    result.storeModuleSet = track.moduleSet.Count > 0 || track.dynamicModules.Length > 0;
                }
            }
            else
            {
                if (baseline > 0 && !track.identity.HasAtOrBefore(baseline))
                    throw new MissingPredictionBaselineException(
                        $"no decoded state at or before baseline tick {baseline}");
                if (!track.staticResolved)
                    throw new InvalidOperationException(
                        "delta record before any full record of this component; its static module roster is unknown");
                result.staticModules = track.staticModules;

                if (Packer<bool>.Read(payload))
                {
                    DisposableList<uint> baseList = default;
                    if (track.moduleSet.ReadOrPrevious(baseline, out var baseArray))
                        baseList = DisposableList<uint>.Create(baseArray);
                    DisposableList<uint> incoming = default;
                    DeltaPacker<DisposableList<uint>>.Read(payload, baseList, ref incoming);
                    result.dynamicModules = ToArray(incoming);
                    result.storeModuleSet = true;
                }
                else
                {
                    result.dynamicModules = NoModules;
                    result.storeModuleSet = track.moduleSet.Count > 0 || track.dynamicModules.Length > 0;
                }
            }

            int staticModules = result.staticModules.Length;
            int moduleCount = staticModules + result.dynamicModules.Length;
            result.moduleCodecs = new ModuleDecodeCodec[moduleCount];
            result.modules = new DecodedModuleValue[moduleCount];
            result.modulesCarried = new bool[moduleCount];
            for (int i = 0; i < moduleCount; i++)
            {
                Type moduleType;
                if (i < staticModules)
                    moduleType = result.staticModules[i];
                else if (!Hasher.TryGetType(result.dynamicModules[i - staticModules], out moduleType))
                    throw new InvalidOperationException(
                        $"dynamic module type hash {result.dynamicModules[i - staticModules]} is not registered with Hasher");

                var moduleCodec = ModuleDecodeCodec.For(moduleType, out var moduleError);
                if (moduleCodec == null)
                    throw new NotSupportedException(moduleError);
                result.moduleCodecs[i] = moduleCodec;

                if (full)
                {
                    result.modules[i] = moduleCodec.ReadFirst(payload);
                    continue;
                }

                bool changed = Packer<bool>.Read(payload);
                track.ModuleStore(i).ReadOrPrevious(baseline, out var moduleBaseline);
                if (changed)
                    result.modules[i] = moduleCodec.ReadChanged(payload, moduleBaseline);
                else
                {
                    result.modules[i] = moduleBaseline ?? new DecodedModuleValue(default, moduleCodec.DefaultState());
                    result.modulesCarried[i] = true;
                }
            }

            if (full)
            {
                result.identity = codec.ReadFirst(payload, track.template);
                return result;
            }

            bool identityChanged = Packer<bool>.Read(payload);
            track.identity.ReadOrPrevious(baseline, out var identityBaseline);
            if (identityChanged)
                result.identity = codec.ReadChanged(payload, track.template, identityBaseline);
            else
            {
                result.identity = identityBaseline ?? new DecodedIdentityValue(default,
                    codec.kind == DecodedIdentityKind.Stateful ? codec.DefaultState() : null);
                result.identityCarried = true;
            }

            result.identityWithoutState = codec.kind == DecodedIdentityKind.Deterministic;
            return result;
        }

        private RecordResult CarryForward(Track track, ulong baseline)
        {
            if (!track.identity.ReadOrPrevious(baseline, out var identity))
                throw new MissingPredictionBaselineException($"no decoded state at or before baseline tick {baseline}");

            bool hasDynamics = track.dynamicModules.Length > 0;
            var result = new RecordResult
            {
                staticModules = track.staticResolved ? track.staticModules : NoTypes,
                identity = identity,
                identityCarried = true,
                identityWithoutState = track.codec.kind == DecodedIdentityKind.Deterministic
            };

            if (hasDynamics || track.moduleSet.Count > 0)
            {
                if (track.moduleSet.ReadOrPrevious(baseline, out var set))
                    result.dynamicModules = set;
                else if (hasDynamics)
                    throw new MissingPredictionBaselineException($"no dynamic module roster at or before tick {baseline}");
                else
                    result.dynamicModules = NoModules;
                result.storeModuleSet = true;
            }
            else
                result.dynamicModules = NoModules;

            int staticCount = result.staticModules.Length;
            int moduleCount = staticCount + result.dynamicModules.Length;
            result.moduleCodecs = new ModuleDecodeCodec[moduleCount];
            result.modules = new DecodedModuleValue[moduleCount];
            result.modulesCarried = new bool[moduleCount];
            for (int i = 0; i < moduleCount; i++)
            {
                if (!track.ModuleStore(i).ReadOrPrevious(baseline, out var module))
                    throw new MissingPredictionBaselineException($"module {i} has no state at or before tick {baseline}");
                Type moduleType = i < staticCount ? result.staticModules[i] : null;
                if (moduleType == null)
                    Hasher.TryGetType(result.dynamicModules[i - staticCount], out moduleType);
                result.moduleCodecs[i] = moduleType != null ? ModuleDecodeCodec.For(moduleType, out _) : null;
                result.modules[i] = module;
                result.modulesCarried[i] = true;
            }

            return result;
        }

        private Type[] ResolveStaticModules(Track track, uint count, uint hash)
        {
            if (count == 0)
                return NoTypes;

            var known = track.catalogStaticModules;
            if (known == null)
                throw new InvalidOperationException(
                    $"{track.templateType.Name} registers {count} static module(s) but the catalog does not list them");

            uint localHash = 2166136261u;
            for (int i = 0; i < known.Count; i++)
            {
                localHash ^= Hasher.PrepareType(known[i]);
                localHash *= 16777619u;
            }

            if (known.Count != count || localHash != hash)
                throw new InvalidOperationException(
                    $"static module roster mismatch on {track.templateType.Name}: the record has {count} " +
                    $"(hash {hash:X8}), the catalog lists {known.Count} (hash {localHash:X8})");

            var types = new Type[known.Count];
            for (int i = 0; i < types.Length; i++)
                types[i] = known[i];
            return types;
        }

        private void Commit(Track track, RecordResult result, ulong tick, bool markVerified)
        {
            ulong floor = PruneFloor(tick);
            track.staticModules = result.staticModules;
            track.staticResolved = true;
            if (result.storeModuleSet)
            {
                track.moduleSet.Write(tick, result.dynamicModules);
                track.moduleSet.Prune(floor);
            }
            track.dynamicModules = result.dynamicModules;

            for (int i = 0; i < result.modules.Length; i++)
            {
                var module = result.modules[i];
                var codec = result.moduleCodecs[i];
                var store = track.ModuleStore(i);
                store.Write(tick, codec != null
                    ? new DecodedModuleValue(module.prediction, codec.CopyState(module.state))
                    : module);
                store.Prune(floor);
            }

            var identity = result.identity;
            object stored = track.codec.kind == DecodedIdentityKind.Stateful ? track.codec.CopyState(identity.state) : null;
            track.identity.Write(tick, new DecodedIdentityValue(identity.prediction, stored));
            track.identity.Prune(floor);

            if (markVerified)
            {
                track.lastVerifiedTick = tick;
                track.quarantined = false;
            }
        }

        private void Emit(IPredictionFrameSink sink, Track track, ulong tick, RecordResult result)
        {
            var identity = result.identity;
            object state = identity.state;
            if (result.identityWithoutState)
            {
                state = null;
                if (!track.reportedMissingDeterministicState)
                {
                    track.reportedMissingDeterministicState = true;
                    sink.OnUndecodable(tick, track.id,
                        $"{track.templateType.Name} is deterministic: only full records carry its state, delta frames " +
                        "carry metadata and clients re-simulate the rest (reported once per component)");
                }
            }

            sink.OnState(tick, track.id, identity.prediction, track.codec.stateType, state,
                result.identityCarried);

            for (int i = 0; i < result.modules.Length; i++)
            {
                var codec = result.moduleCodecs[i];
                sink.OnModuleState(tick, track.id, i, codec?.stateType, result.modules[i].state,
                    result.modulesCarried[i]);
            }
        }

        private ulong PruneFloor(ulong tick)
        {
            ulong keep = 2 * PredictionManager.VerifiedHistoryWindowTicks(_tickRate > 0 ? _tickRate : 1) + 8;
            return tick > keep ? tick - keep : 0;
        }

        private static uint[] ToArray(DisposableList<uint> list)
        {
            if (list.isDisposed || list.Count == 0)
                return NoModules;
            var array = new uint[list.Count];
            for (int i = 0; i < array.Length; i++)
                array[i] = list[i];
            return array;
        }

        #endregion

        #region Lifecycle history

        private sealed class LifecycleTick
        {
            public PredictedHierarchyState topology;
            public BitPacker payload;
            public readonly List<(PredictedComponentID id, int origin, int bits)> entrants = new();
        }

        private List<LifecycleTick> ReadLifecycleHistory(BitPacker frame, FrameContext ctx)
        {
            bool present = Packer<bool>.Read(frame);
            if (present != (_hierarchy != null))
                throw new InvalidOperationException("lifecycle section presence does not match the hierarchy setting");
            if (!present)
                return null;

            uint count = Packer<PackedUInt>.Read(frame);
            if (ctx.tick <= ctx.baseline || count != ctx.tick - ctx.baseline - 1)
                throw new InvalidOperationException($"lifecycle history covers {count} ticks, expected {ctx.tick - ctx.baseline - 1}");

            if (!_hierarchy.identity.ReadOrPrevious(ctx.baseline, out var baseTopology) ||
                baseTopology.state is not PredictedHierarchyState previous)
                throw new MissingPredictionBaselineException($"no decoded topology at baseline tick {ctx.baseline}");

            var result = new List<LifecycleTick>((int)count);
            for (uint i = 0; i < count; i++)
            {
                var batch = new LifecycleTick();
                result.Add(batch);
                if (Packer<bool>.Read(frame))
                    batch.topology = previous;
                else
                {
                    uint bits = Packer<PackedUInt>.Read(frame);
                    if (bits == 0 || bits > ctx.endBit - frame.positionInBits)
                        throw new InvalidOperationException("truncated lifecycle topology");
                    using var payload = BitPackerPool.Get();
                    payload.WriteBits(frame, (int)bits);
                    payload.ResetPositionAndMode(true);
                    batch.topology = HistoricalTopologyCodec.Read(previous, payload, (int)bits);
                }

                previous = batch.topology;
                ulong lifecycleTick = ctx.baseline + 1 + i;
                AddressedPredictionRecords.ReadSection((id, full, payload, bits) =>
                {
                    if (!full || bits == 0)
                        throw new InvalidOperationException("lifecycle entrant records must be full states");
                    batch.payload ??= new BitPacker(64);
                    int origin = batch.payload.positionInBits;
                    batch.payload.WriteBitDataWithoutConsumingIt(new BitData(payload, 0, bits));
                    batch.entrants.Add((id, origin, bits));
                    payload.SetBitPosition(bits);
                }, frame, (id, error, declared, _) => ctx.sink.OnUndecodable(lifecycleTick, id,
                    $"lifecycle entrant record skipped ({declared} bits): {error.Message}"));
            }

            return result;
        }

        private void ApplyLifecycleTick(FrameContext ctx, ulong tick, LifecycleTick batch)
        {
            ApplyTopology(ctx, tick, batch.topology);
            if (batch.payload == null)
                return;

            using var payload = BitPackerPool.Get();
            foreach (var (id, origin, bits) in batch.entrants)
            {
                if (!_live.Contains(id) || !_tracks.TryGetValue(id, out var track) || track.isHierarchy)
                {
                    ctx.sink.OnUndecodable(tick, id,
                        "lifecycle entrant is not live in the decoded topology of its tick; skipped");
                    continue;
                }

                try
                {
                    payload.ResetPositionAndMode(false);
                    payload.WriteBitDataWithoutConsumingIt(new BitData(batch.payload, origin, bits));
                    payload.ResetPositionAndMode(true);
                    var result = DecodeRecord(track, payload, true, tick);
                    if (payload.positionInBits != bits)
                        throw new InvalidOperationException($"decoder consumed {payload.positionInBits} of {bits} bits");
                    Commit(track, result, tick, true);
                    Emit(ctx.sink, track, tick, result);
                }
                catch (Exception exception)
                {
                    track.quarantined = true;
                    ctx.sink.OnUndecodable(tick, id, $"lifecycle entrant skipped ({bits} bits): {exception.Message}");
                }
            }
        }

        #endregion

        #region Physics event history

        private readonly struct PhysicsBatch
        {
            public readonly ulong tick;
            public readonly PredictedComponentID id;
            public readonly Type type;
            public readonly object events;

            public PhysicsBatch(ulong tick, PredictedComponentID id, Type type, object events)
            {
                this.tick = tick;
                this.id = id;
                this.type = type;
                this.events = events;
            }
        }

        private List<PhysicsBatch> ReadPhysicsHistory(BitPacker frame, FrameContext ctx)
        {
            var result = new List<PhysicsBatch>();
            if (frame.positionInBits >= ctx.endBit)
                throw new InvalidOperationException("missing physics event history header");
            uint count = Packer<PackedUInt>.Read(frame);
            if (count == 0)
                return result;
            if (ctx.full || ctx.baseline == 0 || ctx.baseline >= ctx.tick)
                throw new InvalidOperationException("historical physics batches outside a delta window");

            ulong previous = ctx.baseline;
            for (uint i = 0; i < count; i++)
            {
                uint offset = Packer<PackedUInt>.Read(frame);
                ulong batchTick = ctx.baseline + offset;
                if (offset == 0 || offset >= ctx.tick - ctx.baseline || batchTick <= previous)
                    throw new InvalidOperationException("physics event ticks must be ordered inside the delta window");
                previous = batchTick;

                AddressedPredictionRecords.ReadSection((id, full, payload, bits) =>
                {
                    if (!full)
                        throw new InvalidOperationException("historical physics batches must be self-contained");
                    if (!_tracks.TryGetValue(id, out var track) || !track.isSystem || !track.isEventHandler)
                        throw new InvalidOperationException($"unknown historical physics handler {id}");
                    var events = track.codec.ReadPacked(payload);
                    if (payload.positionInBits != bits)
                        throw new InvalidOperationException($"decoder consumed {payload.positionInBits} of {bits} bits");
                    result.Add(new PhysicsBatch(batchTick, id, track.codec.stateType, events));
                }, frame, (id, error, declared, _) => ctx.sink.OnUndecodable(batchTick, id,
                    $"historical physics batch skipped ({declared} bits): {error.Message}"));
            }

            return result;
        }

        private void EmitPhysics(FrameContext ctx, List<PhysicsBatch> batches, ulong tick, ref int index)
        {
            while (index < batches.Count && batches[index].tick < tick)
                index++;
            while (index < batches.Count && batches[index].tick == tick)
            {
                var batch = batches[index++];
                if (batch.tick > _lastAppliedTick)
                    ctx.sink.OnPhysicsEvents(batch.tick, batch.id, batch.type, batch.events);
            }
        }

        #endregion

        #region Inputs

        private struct InputSpan
        {
            public PredictedComponentID id;
            public int origin;
            public int length;
        }

        private sealed class InputTranscript : IDisposable
        {
            public readonly BitPacker payload = BitPackerPool.Get();
            public readonly ulong firstTick;
            public readonly List<(int first, int count)> ticks = new();
            public readonly List<InputSpan> entries = new();
            public readonly List<List<(PlayerID player, uint quantized)>> viewOffsets = new();

            public InputTranscript(ulong firstTick) => this.firstTick = firstTick;

            public void BeginTick()
            {
                ticks.Add((entries.Count, 0));
                viewOffsets.Add(null);
            }

            private void Count()
            {
                var last = ticks[ticks.Count - 1];
                ticks[ticks.Count - 1] = (last.first, last.count + 1);
            }

            public void AddBits(PredictedComponentID id, BitPacker source, int origin, int length)
            {
                int destination = payload.positionInBits;
                payload.WriteBitDataWithoutConsumingIt(new BitData(source, origin, length));
                entries.Add(new InputSpan { id = id, origin = destination, length = length });
                Count();
            }

            public void AddSpan(PredictedComponentID id, int origin, int length)
            {
                entries.Add(new InputSpan { id = id, origin = origin, length = length });
                Count();
            }

            public void Dispose() => payload.Dispose();
        }

        private void ReadInputHistory(BitPacker frame, FrameContext ctx)
        {
            ulong tick0 = ctx.baseline;
            int end = ctx.endBit;
            uint count = Packer<PackedUInt>.Read(frame);
            if (count != ctx.tick - ctx.baseline)
                throw new InvalidOperationException($"input history covers {count} ticks, expected {ctx.tick - ctx.baseline}");
            bool carried = count > 0 && Packer<bool>.Read(frame);
            if (carried && (!_hasCarried || _carriedTick != ctx.baseline))
                throw new InvalidOperationException(
                    $"input history repeats the roster of tick {ctx.baseline}, which this reader does not hold");

            var transcript = new InputTranscript(ctx.baseline + 1);
            ctx.transcript = transcript;

            int carriedFirst = transcript.entries.Count;
            int carriedCount = 0;
            if (carried)
            {
                for (int i = 0; i < _carriedEntries.Count; i++)
                {
                    var entry = _carriedEntries[i];
                    if (entry.length < 0)
                        transcript.entries.Add(entry);
                    else
                    {
                        int origin = transcript.payload.positionInBits;
                        transcript.payload.WriteBitDataWithoutConsumingIt(
                            new BitData(_carriedPayload, entry.origin, entry.length));
                        transcript.entries.Add(new InputSpan { id = entry.id, origin = origin, length = entry.length });
                    }
                }
                carriedCount = _carriedEntries.Count;
            }

            var repeats = new List<bool>();
            var sames = new List<int>();
            var deltas = new List<bool>();
            var restoreds = new List<bool>();
            for (uint k = 0; k < count; k++)
            {
                ulong tick = tick0 + 1 + k;
                uint entries = Packer<PackedUInt>.Read(frame);
                if (entries > (uint)(end - frame.positionInBits))
                    throw new InvalidOperationException($"invalid input count at tick {tick}");
                transcript.BeginTick();
                if (entries == 0)
                    continue;

                var previousBatch = k > 0 ? transcript.ticks[(int)k - 1] : (carriedFirst, carriedCount);
                bool sameRoster = (k > 0 || carried) && Packer<bool>.Read(frame);
                ReadViewOffsets(frame, transcript, (int)k, k > 0 && previousBatch.Item2 > 0);

                repeats.Clear();
                sames.Clear();
                deltas.Clear();
                restoreds.Clear();
                if (sameRoster)
                {
                    if ((uint)previousBatch.Item2 != entries)
                        throw new InvalidOperationException($"input roster at tick {tick} does not match the tick it repeats");
                    for (uint e = 0; e < entries; e++)
                    {
                        bool repeat = Packer<bool>.Read(frame);
                        bool same = !repeat && Packer<bool>.Read(frame);
                        int sameAs = -1;
                        if (same)
                        {
                            uint distance = Packer<PackedUInt>.Read(frame);
                            if (distance >= e)
                                throw new InvalidOperationException($"input at tick {tick} repeats an entry outside its tick");
                            sameAs = (int)(e - distance - 1);
                        }
                        bool delta = !repeat && !same && Packer<bool>.Read(frame);
                        bool restored = !repeat && !same && !delta && Packer<bool>.Read(frame);
                        repeats.Add(repeat);
                        sames.Add(sameAs);
                        deltas.Add(delta);
                        restoreds.Add(restored);
                    }
                }

                int pad = (8 - frame.positionInBits % 8) % 8;
                if (pad > 0)
                    frame.SkipBits(pad);

                int tickFirst = transcript.entries.Count;
                for (int e = 0; e < (int)entries; e++)
                {
                    var previous = sameRoster ? transcript.entries[previousBatch.Item1 + e] : default;
                    if (sameRoster && repeats[e])
                    {
                        transcript.AddSpan(previous.id, previous.origin, previous.length);
                        continue;
                    }

                    if (sameRoster && sames[e] >= 0)
                    {
                        var earlier = transcript.entries[tickFirst + sames[e]];
                        transcript.AddSpan(previous.id, earlier.origin, earlier.length);
                        continue;
                    }

                    var id = sameRoster ? previous.id : Packer<PredictedComponentID>.Read(frame);
                    bool restored = sameRoster ? restoreds[e] : Packer<bool>.Read(frame);
                    if (restored)
                    {
                        if (TryGetUpload(tick, id, out var upload))
                        {
                            transcript.AddBits(id, upload, 0, upload.positionInBits);
                            _restoredResolved++;
                        }
                        else
                            transcript.AddSpan(id, 0, -1);
                        continue;
                    }

                    if (sameRoster && deltas[e])
                    {
                        if (previous.length < 0)
                            throw new InvalidOperationException(
                                $"input for {id} at tick {tick} is delta-coded against an entry whose bits are unknown " +
                                "(a restored input without its upload); the rest of the transcript cannot be parsed");
                        int origin = transcript.payload.positionInBits;
                        var previousBits = new BitData(transcript.payload, previous.origin, previous.length);
                        InputHistoryDelta.Read(frame, end, in previousBits, transcript.payload);
                        transcript.AddSpan(id, origin, previous.length);
                        continue;
                    }

                    uint bits = Packer<PackedUInt>.Read(frame);
                    int start = frame.positionInBits;
                    if (bits == 0 || bits > (uint)(end - start))
                        throw new InvalidOperationException($"truncated input for {id} at tick {tick}");
                    frame.SkipBits((int)bits);
                    transcript.AddBits(id, frame, start, (int)bits);
                }
            }
        }

        private static void ReadViewOffsets(BitPacker frame, InputTranscript transcript, int tickIndex, bool allowRepeat)
        {
            uint count = Packer<PackedUInt>.Read(frame);
            var offsets = new List<(PlayerID player, uint quantized)>((int)Math.Min(count, 64u));
            transcript.viewOffsets[tickIndex] = offsets;
            if (count == 0)
                return;

            bool sameRoster = allowRepeat && Packer<bool>.Read(frame);
            if (sameRoster)
            {
                var previous = transcript.viewOffsets[tickIndex - 1];
                if (previous == null || previous.Count != (int)count)
                    throw new InvalidOperationException("view offset roster does not match the tick it repeats");
                for (int i = 0; i < count; i++)
                    offsets.Add((previous[i].player, 0));
            }
            else
            {
                for (int i = 0; i < count; i++)
                    offsets.Add((Packer<PlayerID>.Read(frame), 0));
            }

            for (int i = 0; i < count; i++)
                offsets[i] = (offsets[i].player, (uint)frame.ReadBits((byte)PredictionManager.ViewOffsetBits));
        }

        private bool TryGetUpload(ulong tick, PredictedComponentID id, out BitPacker bits)
        {
            bits = null;
            return _uploads.TryGetValue(tick, out var perTick) && perTick.TryGetValue(id, out bits);
        }

        private void EmitInputs(FrameContext ctx, ulong tick)
        {
            var transcript = ctx.transcript;
            if (transcript == null || tick < transcript.firstTick || tick - transcript.firstTick >= (ulong)transcript.ticks.Count)
                return;

            int index = (int)(tick - transcript.firstTick);
            var offsets = transcript.viewOffsets[index];
            if (offsets != null)
            {
                for (int i = 0; i < offsets.Count; i++)
                    ctx.sink.OnViewOffset(tick, offsets[i].player, (int)offsets[i].quantized);
            }

            var (first, count) = transcript.ticks[index];
            using var payload = BitPackerPool.Get();
            for (int i = first; i < first + count; i++)
            {
                var entry = transcript.entries[i];
                if (entry.length < 0)
                {
                    ctx.sink.OnUndecodable(tick, entry.id,
                        "input was restored from this client's own upload, which was not provided (AddUploadedInput)");
                    continue;
                }

                if (!_tracks.TryGetValue(entry.id, out var track) || track.codec.input == null)
                {
                    ctx.sink.OnUndecodable(tick, entry.id, track == null
                        ? $"input ({entry.length} bits) for a component the decoder does not know"
                        : $"input ({entry.length} bits) for {track.templateType.Name}, which has no generic INPUT type");
                    continue;
                }

                try
                {
                    payload.ResetPositionAndMode(false);
                    payload.WriteBitDataWithoutConsumingIt(new BitData(transcript.payload, entry.origin, entry.length));
                    payload.ResetPositionAndMode(true);
                    var input = track.codec.input.Read(payload);
                    if (payload.positionInBits != entry.length)
                        throw new InvalidOperationException($"decoder consumed {payload.positionInBits} of {entry.length} bits");
                    ctx.sink.OnInput(tick, entry.id, track.codec.input.inputType, input);
                }
                catch (Exception exception)
                {
                    ctx.sink.OnUndecodable(tick, entry.id, $"input ({entry.length} bits) skipped: {exception.Message}");
                }
            }
        }

        private void CarryInputs(FrameContext ctx)
        {
            var transcript = ctx.transcript;
            if (transcript == null || ctx.tick < transcript.firstTick ||
                ctx.tick - transcript.firstTick >= (ulong)transcript.ticks.Count)
            {
                DropCarriedInputs();
                return;
            }

            var (first, count) = transcript.ticks[(int)(ctx.tick - transcript.firstTick)];
            var payload = new BitPacker(64);
            _carriedEntries.Clear();
            for (int i = first; i < first + count; i++)
            {
                var entry = transcript.entries[i];
                if (entry.length >= 0)
                {
                    int origin = payload.positionInBits;
                    payload.WriteBitDataWithoutConsumingIt(new BitData(transcript.payload, entry.origin, entry.length));
                    entry.origin = origin;
                }
                _carriedEntries.Add(entry);
            }

            _carriedPayload = payload;
            _carriedTick = ctx.tick;
            _hasCarried = true;
        }

        private void DropCarriedInputs()
        {
            _hasCarried = false;
            _carriedEntries.Clear();
            _carriedPayload = null;
        }

        private void PruneUploads()
        {
            ulong window = PredictionManager.VerifiedHistoryWindowTicks(_tickRate > 0 ? _tickRate : 1);
            if (_lastAppliedTick <= window || _uploads.Count == 0)
                return;
            List<ulong> stale = null;
            foreach (var tick in _uploads.Keys)
            {
                if (tick <= _lastAppliedTick - window)
                    (stale ??= new List<ulong>()).Add(tick);
            }
            if (stale == null)
                return;
            for (int i = 0; i < stale.Count; i++)
                _uploads.Remove(stale[i]);
        }

        #endregion

        #region Tracks

        private sealed class FrameContext
        {
            public ulong tick;
            public ulong baseline;
            public bool full;
            public int endBit;
            public IPredictionFrameSink sink;
            public InputTranscript transcript;
        }

        private sealed class Track
        {
            public readonly PredictedComponentID id;
            public readonly PredictedIdentity template;
            public readonly Type templateType;
            public readonly IdentityDecodeCodec codec;
            public readonly bool isSystem;
            public readonly bool isEventHandler;
            public bool isHierarchy;
            public readonly IReadOnlyList<Type> catalogStaticModules;

            public int prefabId;
            public uint pieceIndex;
            public PlayerID? owner;
            public PredictedComponentID? parent;

            public bool live;
            public ulong? lastVerifiedTick;
            public bool quarantined;
            public bool reportedMissingDeterministicState;

            public Type[] staticModules = NoTypes;
            public bool staticResolved;
            public uint[] dynamicModules = NoModules;

            public readonly DecodedTickStore<DecodedIdentityValue> identity = new();
            public readonly DecodedTickStore<uint[]> moduleSet = new();
            private readonly List<DecodedTickStore<DecodedModuleValue>> _modules = new();

            public Track(PredictedComponentID id, PredictedIdentity template, bool isSystem,
                IReadOnlyList<Type> staticModules)
            {
                this.id = id;
                this.template = template;
                templateType = template.GetType();
                codec = IdentityDecodeCodec.For(templateType);
                this.isSystem = isSystem;
                isEventHandler = template.isEventHandler;
                catalogStaticModules = staticModules;
            }

            public DecodedTickStore<DecodedModuleValue> ModuleStore(int index)
            {
                while (_modules.Count <= index)
                    _modules.Add(new DecodedTickStore<DecodedModuleValue>());
                return _modules[index];
            }
        }

        private void AddBuiltIn(BuiltInSystems enabled, BuiltInSystems system, Type type)
        {
            if ((enabled & system) == 0)
                return;
            AddSystem((PredictedIdentity)CreateDetachedTemplate(type));
            if (system == BuiltInSystems.Hierarchy)
                _systems[_systems.Count - 1].isHierarchy = true;
        }

        private void AddSystem(PredictedIdentity template)
        {
            if (template is null)
                throw new ArgumentException("catalog returned a null system template");
            var id = new PredictedComponentID(new PredictedObjectID(1), (uint)_systems.Count);
            var track = new Track(id, template, true, _catalog.GetStaticModules(template)) { live = true };
            _systems.Add(track);
            _tracks[id] = track;
            _live.Add(id);
        }

        #endregion
    }
}
