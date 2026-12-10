using System;
using System.Collections.Generic;
using PurrNet.Logging;
using PurrNet.Packing;
using PurrNet.Pooling;
using Unity.Profiling;
using UnityEngine;

namespace PurrNet.Prediction
{
    public partial class PredictionManager
    {
        static readonly ProfilerMarker PreparePlayerVisibilityMarker =
            new("PredictionManager.PreparePlayerVisibility");
        static readonly ProfilerMarker CommitVisibilityChangesMarker =
            new("PredictionManager.CommitVisibilityChanges");
        static readonly ProfilerMarker BuildVisibilityHierarchyProjectionMarker =
            new("PredictionManager.BuildVisibilityHierarchyProjection");

        readonly Dictionary<PlayerID, PlayerVisibilityTimeline> _playerVisibility = new (PredictionIdComparers.Players);
        readonly Dictionary<PlayerID, HashSet<PredictedObjectID>> _hiddenVisibility = new (PredictionIdComparers.Players);
        readonly Dictionary<PlayerID, Dictionary<PredictedObjectID, int>> _visibilityAcquisitions = new (PredictionIdComparers.Players);
        readonly Dictionary<PlayerID, HashSet<PredictedObjectID>> _dirtyVisibility = new (PredictionIdComparers.Players);
        readonly Dictionary<PlayerID, Dictionary<PredictedObjectID, ulong>> _hiddenVisibilityAckCandidates = new (PredictionIdComparers.Players);
        readonly Dictionary<PlayerID, HashSet<PredictedObjectID>> _retiredVisibilityRoots = new (PredictionIdComparers.Players);
        readonly Dictionary<ulong, VisibilityAcquisition> _visibilityAcquisitionTokens = new (PredictionIdComparers.Ticks);
        readonly List<ulong> _visibilityTokenScratch = new ();
        readonly HashSet<PlayerID> _visibilityDependencyRebuild = new (PredictionIdComparers.Players);
        readonly HashSet<PredictedObjectID> _desiredVisibilityScratch = new (PredictionIdComparers.Objects);
        readonly HashSet<PredictedObjectID> _hiddenDependencyScratch = new (PredictionIdComparers.Objects);
        readonly HashSet<PredictedObjectID> _spawnedRootScratch = new (PredictionIdComparers.Objects);
        readonly HashSet<PredictedObjectID> _ownedRootScratch = new (PredictionIdComparers.Objects);
        readonly List<PredictedIdentity> _addressedSystemScratch = new ();
        readonly List<PredictedIdentity> _addressedReadSystemScratch = new ();
        readonly List<PredictedObjectID> _visibilityRootScratch = new ();

        ulong _nextVisibilityAcquisitionToken = 1;

        /// <summary>
        /// Hides one whole predicted hierarchy root and its attached descendant roots from a
        /// player. Passing a piece id resolves it to its root while that piece exists. An owned
        /// or acquired descendant remains visible and promotes only the ancestors it requires.
        /// </summary>
        public bool HideFrom(PlayerID player, PredictedObjectID objectId)
        {
            objectId = ResolveVisibilityRoot(objectId);
            if (!_hiddenVisibility.TryGetValue(player, out var hidden))
            {
                hidden = new HashSet<PredictedObjectID>(PredictionIdComparers.Objects);
                _hiddenVisibility.Add(player, hidden);
            }

            if (!hidden.Add(objectId))
                return false;

            MarkVisibilityDirty(player, objectId);
            return true;
        }

        /// <summary>
        /// Restores the default-visible policy for one whole predicted hierarchy root.
        /// Active visibility acquisitions are unaffected.
        /// </summary>
        public bool ShowTo(PlayerID player, PredictedObjectID objectId)
        {
            objectId = ResolveVisibilityRoot(objectId);
            if (!_hiddenVisibility.TryGetValue(player, out var hidden) ||
                !hidden.Remove(objectId))
            {
                return false;
            }

            if (hidden.Count == 0)
                _hiddenVisibility.Remove(player);
            MarkVisibilityDirty(player, objectId);
            return true;
        }

        /// <summary>
        /// Clears the explicit hidden state and returns the root to the default-visible policy.
        /// </summary>
        public bool ResetVisibility(PlayerID player, PredictedObjectID objectId)
        {
            return ShowTo(player, objectId);
        }

        /// <summary>
        /// Temporarily forces one whole predicted hierarchy root visible to a player, together
        /// with any attached ancestors required to represent it. Acquisitions overlap safely:
        /// the underlying hidden policy becomes effective only after the final handle is disposed.
        /// </summary>
        public IDisposable AcquireVisibility(
            PlayerID player,
            PredictedObjectID objectId)
        {
            objectId = ResolveVisibilityRoot(objectId);

            if (!_visibilityAcquisitions.TryGetValue(player, out var acquisitions))
            {
                acquisitions = new Dictionary<PredictedObjectID, int>();
                _visibilityAcquisitions.Add(player, acquisitions);
            }

            acquisitions.TryGetValue(objectId, out int count);
            if (count == int.MaxValue)
                throw new InvalidOperationException("Too many overlapping visibility acquisitions.");

            acquisitions[objectId] = count + 1;
            if (count == 0)
                MarkVisibilityDirty(player, objectId);

            ulong token = AllocateVisibilityAcquisitionToken();
            _visibilityAcquisitionTokens.Add(
                token,
                new VisibilityAcquisition(player, objectId));
            return new VisibilityAcquisitionHandle(this, token);
        }

        PredictedObjectID ResolveVisibilityRoot(PredictedObjectID objectId)
        {
            if (hierarchy && hierarchy.TryGetRootId(objectId, out var rootId))
                return rootId;
            return objectId;
        }

        PredictedObjectID ResolveVisibilityRoot(PredictedIdentity system)
            => hierarchy ? system.ResolveRootIn(hierarchy) : system.id.objectId;

        internal PlayerVisibilityTimeline PreparePlayerVisibility(
            PlayerID player,
            ulong tick,
            ulong acknowledgedTick)
        {
            using var prepareVisibilityScope = PreparePlayerVisibilityMarker.Auto();

            if (!_playerVisibility.TryGetValue(player, out var timeline))
            {
                timeline = new PlayerVisibilityTimeline(defaultVisible: true);
                _playerVisibility.Add(player, timeline);
            }

            AcknowledgeHiddenVisibility(player, timeline, acknowledgedTick);
            AcknowledgePendingVisibilityDeletes(player, timeline, acknowledgedTick);

            using (CommitVisibilityChangesMarker.Auto())
                CommitVisibilityChanges(player, timeline, tick);
            timeline.PruneThrough(acknowledgedTick);

            return timeline;
        }

        bool CommitVisibilityChanges(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            ulong tick)
        {
            bool rebuildDependencies = _visibilityDependencyRebuild.Remove(player);
            if (!_dirtyVisibility.TryGetValue(player, out var dirty) ||
                dirty.Count == 0)
            {
                return rebuildDependencies &&
                       RebuildPlayerVisibility(player, timeline, tick);
            }

            bool changed;
            if (rebuildDependencies ||
                hierarchy && hierarchy.hasCrossRootVisibilityDependencies)
            {
                changed = RebuildPlayerVisibility(player, timeline, tick);

                foreach (var rootId in dirty)
                {
                    if (_spawnedRootScratch.Contains(rootId))
                        continue;

                    changed |= SetTimelineVisibility(
                        player,
                        timeline,
                        tick,
                        rootId,
                        IsVisibilityRequested(player, rootId));
                }
            }
            else
            {
                changed = false;
                CollectOwnedVisibilityRoots(player);
                foreach (var rootId in dirty)
                {
                    changed |= SetTimelineVisibility(
                        player,
                        timeline,
                        tick,
                        rootId,
                        IsVisibilityRequested(player, rootId));
                }
            }

            _dirtyVisibility.Remove(player);
            HashSetPool<PredictedObjectID>.Destroy(dirty);
            return changed;
        }

        bool RebuildPlayerVisibility(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            ulong tick)
        {
            _spawnedRootScratch.Clear();
            _desiredVisibilityScratch.Clear();
            _hiddenDependencyScratch.Clear();
            _ownedRootScratch.Clear();

            if (!hierarchy)
                return false;

            hierarchy.CollectSpawnedRoots(_spawnedRootScratch);
            CollectOwnedVisibilityRoots(player);

            if (_hiddenVisibility.TryGetValue(player, out var hidden))
            {
                foreach (var rootId in hidden)
                    _hiddenDependencyScratch.Add(rootId);
                hierarchy.ExpandVisibilityDependents(_hiddenDependencyScratch);
            }

            foreach (var rootId in _spawnedRootScratch)
            {
                if (_ownedRootScratch.Contains(rootId) ||
                    IsVisibilityAcquired(player, rootId) ||
                    !_hiddenDependencyScratch.Contains(rootId))
                {
                    _desiredVisibilityScratch.Add(rootId);
                }
            }

            hierarchy.ExpandVisibilityDependencies(_desiredVisibilityScratch);

            bool changed = false;
            foreach (var rootId in _spawnedRootScratch)
            {
                changed |= SetTimelineVisibility(
                    player,
                    timeline,
                    tick,
                    rootId,
                    _desiredVisibilityScratch.Contains(rootId));
            }

            // Detached roots resume their own visibility policy; retain transitions for unacknowledged frames.
            _desiredVisibilityScratch.Clear();
            timeline.CollectCurrentExceptions(_desiredVisibilityScratch);
            foreach (var rootId in _desiredVisibilityScratch)
            {
                if (_spawnedRootScratch.Contains(rootId))
                    continue;

                changed |= SetTimelineVisibility(
                    player,
                    timeline,
                    tick,
                    rootId,
                    IsVisibilityRequested(player, rootId));
            }

            return changed;
        }

        bool SetTimelineVisibility(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            ulong tick,
            PredictedObjectID rootId,
            bool visible)
        {
            bool wasVisible = timeline.IsVisible(rootId);
            bool changed = timeline.SetVisible(tick, rootId, visible);
            if (wasVisible != visible)
            {
                TrackVisibilityTransition(
                    player,
                    timeline,
                    rootId,
                    visible,
                    tick);
            }
            return changed;
        }

        void TrackVisibilityTransition(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            PredictedObjectID rootId,
            bool visible,
            ulong tick)
        {
            if (visible ||
                !TryGetPlayerVisibilityFrame(player, out var frame) ||
                GetVisibilityProjectionStatus(
                    timeline,
                    rootId,
                    frame.sentVisibilityTick) == VisibilityProjectionStatus.Absent)
            {
                return;
            }

            if (!_hiddenVisibilityAckCandidates.TryGetValue(player, out var candidates))
            {
                candidates = new Dictionary<PredictedObjectID, ulong>();
                _hiddenVisibilityAckCandidates.Add(player, candidates);
            }

            candidates[rootId] = tick;
        }

        internal bool HasSentVisibilityRoot(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            PredictedObjectID rootId,
            ulong acknowledgedTick)
        {
            if (!TryGetPlayerVisibilityFrame(player, out var frame))
                return false;

            return HasSentVisibilityRoot(
                player,
                timeline,
                rootId,
                acknowledgedTick,
                frame);
        }

        bool HasSentVisibilityRoot(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            PredictedObjectID rootId,
            ulong acknowledgedTick,
            in PlayerPacker frame)
        {
            AcknowledgeHiddenVisibility(player, timeline, acknowledgedTick);
            var prepared = GetVisibilityProjectionStatus(
                timeline,
                rootId,
                frame.preparedVisibilityTick);
            if (prepared != VisibilityProjectionStatus.Absent)
                return true;

            if (_retiredVisibilityRoots.TryGetValue(player, out var retired) &&
                retired.Contains(rootId))
            {
                return false;
            }

            return GetVisibilityProjectionStatus(
                       timeline,
                       rootId,
                       frame.sentVisibilityTick) != VisibilityProjectionStatus.Absent;
        }

        bool TryGetPlayerVisibilityFrame(
            PlayerID player,
            out PlayerPacker frame)
        {
            for (var i = 0; i < _clientFrames.Count; i++)
            {
                frame = _clientFrames[i];
                if (frame.player.Equals(player))
                    return true;
            }

            frame = default;
            return false;
        }

        VisibilityProjectionStatus GetVisibilityProjectionStatus(
            PlayerVisibilityTimeline timeline,
            PredictedObjectID rootId,
            ulong tick)
        {
            if (tick == 0 || !timeline.WasVisibleAt(rootId, tick))
                return VisibilityProjectionStatus.Absent;

            if (!hierarchy)
                return VisibilityProjectionStatus.Absent;

            if (!hierarchy.TryGetVerifiedState(
                    tick,
                    out _,
                    out PredictedHierarchyState state))
            {
                // If checkpoint delivery outlasts history retention, resend tombstones rather than miss a delete.
                return VisibilityProjectionStatus.Unknown;
            }

            return PredictedHierarchy.StateContainsRoot(state, rootId)
                ? VisibilityProjectionStatus.Present
                : VisibilityProjectionStatus.Absent;
        }

        internal void HandleVisibilityFrameSent(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            ulong tick)
        {
            if (_hiddenVisibilityAckCandidates.TryGetValue(player, out var hidden))
            {
                _visibilityRootScratch.Clear();
                foreach (var pair in hidden)
                {
                    if (GetVisibilityProjectionStatus(
                            timeline,
                            pair.Key,
                            tick) == VisibilityProjectionStatus.Present)
                    {
                        _visibilityRootScratch.Add(pair.Key);
                    }
                }

                for (var i = 0; i < _visibilityRootScratch.Count; i++)
                    hidden.Remove(_visibilityRootScratch[i]);
                _visibilityRootScratch.Clear();

                if (hidden.Count == 0)
                    _hiddenVisibilityAckCandidates.Remove(player);
            }

            if (!_retiredVisibilityRoots.TryGetValue(player, out var retired))
                return;

            _visibilityRootScratch.Clear();
            foreach (var rootId in retired)
            {
                if (GetVisibilityProjectionStatus(timeline, rootId, tick) !=
                    VisibilityProjectionStatus.Unknown)
                {
                    _visibilityRootScratch.Add(rootId);
                }
            }

            for (var i = 0; i < _visibilityRootScratch.Count; i++)
                retired.Remove(_visibilityRootScratch[i]);
            _visibilityRootScratch.Clear();

            if (retired.Count == 0)
            {
                _retiredVisibilityRoots.Remove(player);
                HashSetPool<PredictedObjectID>.Destroy(retired);
            }
        }

        void AcknowledgeHiddenVisibility(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            ulong acknowledgedTick)
        {
            if (!_hiddenVisibilityAckCandidates.TryGetValue(player, out var candidates) ||
                candidates.Count == 0)
            {
                return;
            }

            _visibilityRootScratch.Clear();
            foreach (var pair in candidates)
            {
                if (pair.Value <= acknowledgedTick &&
                    !timeline.WasVisibleAt(pair.Key, acknowledgedTick))
                {
                    _visibilityRootScratch.Add(pair.Key);
                }
            }

            for (var i = 0; i < _visibilityRootScratch.Count; i++)
            {
                var rootId = _visibilityRootScratch[i];
                candidates.Remove(rootId);
                RetireVisibilityRoot(player, rootId);
            }
            _visibilityRootScratch.Clear();

            if (candidates.Count == 0)
                _hiddenVisibilityAckCandidates.Remove(player);
        }

        internal void RetireVisibilityRoot(
            PlayerID player,
            PredictedObjectID rootId)
        {
            if (!_retiredVisibilityRoots.TryGetValue(player, out var retired))
            {
                retired = HashSetPool<PredictedObjectID>.Instantiate();
                _retiredVisibilityRoots.Add(player, retired);
            }

            retired.Add(rootId);
        }

        enum VisibilityProjectionStatus : byte
        {
            Absent,
            Present,
            Unknown
        }
        bool IsVisibilityRequested(PlayerID player, PredictedObjectID rootId)
        {
            if (_ownedRootScratch.Contains(rootId) ||
                IsVisibilityAcquired(player, rootId))
            {
                return true;
            }

            return !_hiddenVisibility.TryGetValue(player, out var hidden) ||
                   !hidden.Contains(rootId);
        }

        bool IsVisibilityAcquired(PlayerID player, PredictedObjectID rootId)
        {
            return _visibilityAcquisitions.TryGetValue(player, out var acquisitions) &&
                   acquisitions.TryGetValue(rootId, out int count) &&
                   count > 0;
        }

        void CollectOwnedVisibilityRoots(PlayerID player)
        {
            _ownedRootScratch.Clear();
            for (var i = 0; i < _systemsCount; i++)
            {
                var system = _systems[i];
                if (!system ||
                    !system.owner.HasValue ||
                    system.owner.Value != player ||
                    system.id.objectId.instanceId.value == 1)
                {
                    continue;
                }

                _ownedRootScratch.Add(ResolveVisibilityRoot(system));
            }
        }

        void MarkVisibilityDirty(PlayerID player, PredictedObjectID rootId)
        {
            if (!_dirtyVisibility.TryGetValue(player, out var dirty))
            {
                dirty = HashSetPool<PredictedObjectID>.Instantiate();
                _dirtyVisibility.Add(player, dirty);
            }

            dirty.Add(rootId);
        }

        void MarkVisibilityDirtyForOwnership(
            PlayerID player,
            PredictedObjectID rootId)
        {
            if (_playerVisibility.ContainsKey(player) ||
                _hiddenVisibility.ContainsKey(player) ||
                _visibilityAcquisitions.ContainsKey(player) ||
                _dirtyVisibility.ContainsKey(player))
            {
                MarkVisibilityDirty(player, rootId);
            }
        }

        internal void HandleVisibilityOwnershipChanged(
            PredictedIdentity system,
            PlayerID? previousOwner,
            PlayerID? currentOwner)
        {
            if (!cachedIsServer ||
                !system ||
                system.id.objectId.instanceId.value == 1 ||
                previousOwner == currentOwner)
            {
                return;
            }

            var rootId = ResolveVisibilityRoot(system);
            if (previousOwner.HasValue)
                MarkVisibilityDirtyForOwnership(previousOwner.Value, rootId);
            if (currentOwner.HasValue)
                MarkVisibilityDirtyForOwnership(currentOwner.Value, rootId);
        }

        internal void HandleVisibilitySystemRemoved(PredictedIdentity system)
        {
            if (!cachedIsServer ||
                !system ||
                !system.owner.HasValue ||
                system.id.objectId.instanceId.value == 1)
            {
                return;
            }

            MarkVisibilityDirtyForOwnership(
                system.owner.Value,
                ResolveVisibilityRoot(system));
        }

        internal void HandleVisibilityTopologyChanged()
        {
            if (!cachedIsServer)
                return;

            foreach (var player in _hiddenVisibility.Keys)
                _visibilityDependencyRebuild.Add(player);
            foreach (var player in _dirtyVisibility.Keys)
                _visibilityDependencyRebuild.Add(player);
            foreach (var player in _visibilityAcquisitions.Keys)
                _visibilityDependencyRebuild.Add(player);
        }

        ulong AllocateVisibilityAcquisitionToken()
        {
            ulong token;
            do
            {
                token = _nextVisibilityAcquisitionToken++;
                if (_nextVisibilityAcquisitionToken == 0)
                    _nextVisibilityAcquisitionToken = 1;
            } while (token == 0 || _visibilityAcquisitionTokens.ContainsKey(token));

            return token;
        }

        void ReleaseVisibility(ulong token)
        {
            if (!_visibilityAcquisitionTokens.Remove(token, out var acquisition) ||
                !_visibilityAcquisitions.TryGetValue(
                    acquisition.player,
                    out var acquisitions) ||
                !acquisitions.TryGetValue(acquisition.rootId, out int count))
            {
                return;
            }

            if (count > 1)
            {
                acquisitions[acquisition.rootId] = count - 1;
                return;
            }

            acquisitions.Remove(acquisition.rootId);
            if (acquisitions.Count == 0)
                _visibilityAcquisitions.Remove(acquisition.player);
            MarkVisibilityDirty(acquisition.player, acquisition.rootId);
        }

        void RemoveVisibilityAcquisitions(PlayerID player)
        {
            _visibilityAcquisitions.Remove(player);
            _visibilityTokenScratch.Clear();
            foreach (var pair in _visibilityAcquisitionTokens)
            {
                if (pair.Value.player == player)
                    _visibilityTokenScratch.Add(pair.Key);
            }

            for (var i = 0; i < _visibilityTokenScratch.Count; i++)
                _visibilityAcquisitionTokens.Remove(_visibilityTokenScratch[i]);
            _visibilityTokenScratch.Clear();
        }

        readonly struct VisibilityAcquisition
        {
            public readonly PlayerID player;
            public readonly PredictedObjectID rootId;

            public VisibilityAcquisition(
                PlayerID player,
                PredictedObjectID rootId)
            {
                this.player = player;
                this.rootId = rootId;
            }
        }

        sealed class VisibilityAcquisitionHandle : IDisposable
        {
            PredictionManager _manager;
            readonly ulong _token;

            public VisibilityAcquisitionHandle(
                PredictionManager manager,
                ulong token)
            {
                _manager = manager;
                _token = token;
            }

            public void Dispose()
            {
                var manager = _manager;
                _manager = null;
                if (!manager)
                    return;

                manager.ReleaseVisibility(_token);
            }
        }

        bool IsSystemVisible(
            PlayerVisibilityTimeline timeline,
            PredictedIdentity system)
        {
            if (timeline.isPassThrough)
                return true;
            if (!system || system.id.objectId.instanceId.value == 1 || !hierarchy)
                return true;

            var rootId = ResolveVisibilityRoot(system);
            return timeline.IsVisible(rootId);
        }

        bool WasSystemVisibleAt(
            PlayerVisibilityTimeline timeline,
            PredictedIdentity system,
            ulong tick)
        {
            if (timeline.isPassThrough)
                return true;
            if (!system || system.id.objectId.instanceId.value == 1 || !hierarchy)
                return true;

            var rootId = ResolveVisibilityRoot(system);
            return timeline.WasVisibleAt(rootId, tick);
        }

        bool TryGetEnteringBaseline(
            PredictedIdentity system,
            PlayerVisibilityTimeline timeline,
            ulong baselineTick,
            ulong tick,
            out ulong enteringTick)
        {
            enteringTick = baselineTick;
            if (!hierarchy || !system.TryGetFirstVerifiedTick(out var firstTick) ||
                firstTick <= baselineTick || firstTick >= tick || !IsLifecycleEntrant(firstTick, system.id))
                return false;
            if (!timeline.isPassThrough &&
                !timeline.HasContinuousVisibilityFrom(ResolveVisibilityRoot(system), firstTick))
                return false;
            enteringTick = firstTick;
            return true;
        }

        bool RequiresFullEntryState(
            PlayerVisibilityTimeline timeline,
            PredictedIdentity system,
            ulong baselineTick,
            bool hasHierarchyBaseline,
            PredictionObjectSet baselineRoots,
            PredictionObjectSet baselinePieces)
        {
            if (system.id.objectId.instanceId.value == 1 || !hierarchy)
                return false;

            var rootId = ResolveVisibilityRoot(system);
            return (!timeline.isPassThrough && !timeline.HasContinuousVisibilityFrom(rootId, baselineTick)) ||
                   !hasHierarchyBaseline ||
                   !baselineRoots.Contains(rootId) ||
                   !baselinePieces.Contains(system.id.objectId);
        }

        sealed class HierarchyBaselineScratch
        {
            public bool hasBaseline;
            public readonly PredictionObjectSet roots = new();
            public readonly PredictionObjectSet pieces = new();
            // A non-owning lease copy detects disposal before a pooled list can be reused.
            public DisposableList<InstanceDetails> sourcePieces;
        }

        readonly Dictionary<ulong, HierarchyBaselineScratch> _hierarchyBaselineScratchByTick = new(PredictionIdComparers.Ticks);
        readonly List<HierarchyBaselineScratch> _hierarchyBaselineScratchPool = new();
        ulong _hierarchyBaselineCacheTick = ulong.MaxValue;

        // Share the global baseline scan across receivers, state and event writes.
        // Revalidate each tick: a stalled ACK can outlive its retained baseline.
        // Membership can reuse the same immutable snapshot while its lease remains valid.
        HierarchyBaselineScratch GetHierarchyBaselineScratch(ulong baselineTick)
        {
            if (_hierarchyBaselineCacheTick != localTick)
            {
                _hierarchyBaselineScratchByTick.Clear();
                _hierarchyBaselineCacheTick = localTick;
            }

            if (_hierarchyBaselineScratchByTick.TryGetValue(baselineTick, out var scratch))
                return scratch;

            int index = _hierarchyBaselineScratchByTick.Count;
            if (index == _hierarchyBaselineScratchPool.Count)
                _hierarchyBaselineScratchPool.Add(new HierarchyBaselineScratch());
            scratch = _hierarchyBaselineScratchPool[index];

            if (hierarchy &&
                hierarchy.TryGetVerifiedState(
                    baselineTick,
                    out _,
                    out PredictedHierarchyState hierarchyBaseline))
            {
                var source = hierarchyBaseline.spawnedPrefabs;
                var sourceList = source.list;
                if (!scratch.hasBaseline || scratch.sourcePieces.isDisposed ||
                    !ReferenceEquals(scratch.sourcePieces.list, sourceList) ||
                    scratch.pieces.Count != (sourceList?.Count ?? 0))
                {
                    scratch.roots.Clear();
                    scratch.pieces.Clear();
                    if (sourceList != null)
                    {
                        for (var i = 0; i < sourceList.Count; i++)
                        {
                            var piece = sourceList[i];
                            scratch.roots.Add(piece.rootId);
                            scratch.pieces.Add(piece.instanceId);
                        }
                    }
                }
                scratch.sourcePieces = source;
                scratch.hasBaseline = true;
            }
            else
            {
                scratch.hasBaseline = false;
                scratch.sourcePieces = default;
                scratch.roots.Clear();
                scratch.pieces.Clear();
            }

            _hierarchyBaselineScratchByTick.Add(baselineTick, scratch);
            return scratch;
        }

        void WriteAddressedHierarchy(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            BitPacker destination,
            ulong tick,
            ulong baselineTick,
            bool fullFrame)
        {
            bool hasHierarchy = hierarchy;
            Packer<bool>.Write(destination, hasHierarchy);
            if (!hasHierarchy)
                return;

            hierarchy.RefreshVerifiedFromLive(tick);

            if (!fullFrame && timeline.isPassThrough && baselineTick > 0 &&
                hierarchy.verifiedStateHistory.MostRecentTick <= baselineTick &&
                hierarchy.RunCanOmitUnchangedState(baselineTick))
            {
                Packer<bool>.Write(destination, false);
                return;
            }

            if (!hierarchy.TryGetVerifiedState(
                    tick,
                    out _,
                    out PredictedHierarchyState currentGlobal))
            {
                throw new InvalidOperationException(
                    $"No authoritative hierarchy state exists for tick {tick}.");
            }

            using var payload = BitPackerPool.Get();
            if (timeline.isPassThrough)
            {
                bool directWriteFull = fullFrame;
                if (!directWriteFull &&
                    hierarchy.TryGetVerifiedState(
                        baselineTick,
                        out var directBaselinePrediction,
                        out PredictedHierarchyState directBaselineGlobal))
                {
                    bool changed = hierarchy.RunWriteVisibilityState(
                        player,
                        payload,
                        baselineTick,
                        directBaselinePrediction,
                        directBaselineGlobal,
                        currentGlobal);
                    if (!changed && baselineTick > 0 && hierarchy.RunCanOmitUnchangedState(baselineTick))
                    {
                        Packer<bool>.Write(destination, false);
                        return;
                    }
                }
                else
                {
                    directWriteFull = true;
                    hierarchy.RunWriteFirstVisibilityState(
                        tick,
                        payload,
                        currentGlobal);
                }

                if (!fullFrame)
                    Packer<bool>.Write(destination, true);
                AddressedPredictionRecords.WriteRecord(
                    destination,
                    hierarchy.id,
                    directWriteFull,
                    payload);
                return;
            }

            PredictedHierarchyState currentProjection;
            using (BuildVisibilityHierarchyProjectionMarker.Auto())
            {
                currentProjection = PredictedHierarchy.BuildVisibilityProjection(
                    currentGlobal,
                    timeline,
                    tick);
            }

            bool writeFull = fullFrame;
            PredictedHierarchyState baselineProjection = default;

            try
            {
                if (!writeFull &&
                    hierarchy.TryGetVerifiedState(
                        baselineTick,
                        out var baselinePrediction,
                        out PredictedHierarchyState baselineGlobal))
                {
                    using (BuildVisibilityHierarchyProjectionMarker.Auto())
                    {
                        baselineProjection = PredictedHierarchy.BuildVisibilityProjection(
                            baselineGlobal,
                            timeline,
                            baselineTick);
                    }
                    bool changed = hierarchy.RunWriteVisibilityState(
                        player,
                        payload,
                        baselineTick,
                        baselinePrediction,
                        baselineProjection,
                        currentProjection);
                    if (!changed && baselineTick > 0 && hierarchy.RunCanOmitUnchangedState(baselineTick))
                    {
                        Packer<bool>.Write(destination, false);
                        return;
                    }
                }
                else
                {
                    writeFull = true;
                    hierarchy.RunWriteFirstVisibilityState(tick, payload, currentProjection);
                }

                if (!fullFrame)
                    Packer<bool>.Write(destination, true);
                AddressedPredictionRecords.WriteRecord(
                    destination,
                    hierarchy.id,
                    writeFull,
                    payload);
            }
            finally
            {
                baselineProjection.Dispose();
                currentProjection.Dispose();
            }
        }

        struct SharedStateSection
        {
            public ulong baselineTick;
            public bool fullFrame;
            public bool eventHandlers;
            public ulong spawnBaselineRecords;
            public BitPacker bits;
            // The length-prefixed section as frames carry it, compressed on first send.
            public BitPacker compressed;
            public int framedBits;
        }

        // Pass-through receivers of one baseline get bit-identical sections; only desync heals
        // add receiver-specific records. Write each section once per tick and copy it.
        readonly List<SharedStateSection> _sharedStateSections = new ();
        readonly List<BitPacker> _sharedStateSectionBuffers = new ();
        readonly List<BitPacker> _sharedStateCompressedBuffers = new ();
        readonly BitPacker _sharedStateFramedScratch = new (1024);
        ulong _sharedStateSectionTick = ulong.MaxValue;

        internal bool writingSharedStateSection { get; private set; }

        bool CanShareStateSection(PlayerID player, PlayerVisibilityTimeline timeline)
            => hasMultipleStateRecipients && timeline.isPassThrough &&
               (!_pendingDesyncHeals.TryGetValue(player, out var pending) || pending.Count == 0);

        bool TryCopySharedStateSection(
            ulong tick,
            ulong baselineTick,
            bool fullFrame,
            bool eventHandlers,
            BitPacker destination,
            bool lengthPrefixed = false)
            => TryCopySharedStateSection(tick, baselineTick, fullFrame, eventHandlers, destination, lengthPrefixed, out _);

        bool TryCopySharedStateSection(
            ulong tick,
            ulong baselineTick,
            bool fullFrame,
            bool eventHandlers,
            BitPacker destination,
            bool lengthPrefixed,
            out int index)
        {
            index = -1;
            if (_sharedStateSectionTick != tick)
            {
                _sharedStateSections.Clear();
                _sharedStateSectionTick = tick;
                return false;
            }

            for (var i = 0; i < _sharedStateSections.Count; i++)
            {
                var section = _sharedStateSections[i];
                if (section.baselineTick != baselineTick || section.fullFrame != fullFrame ||
                    section.eventHandlers != eventHandlers)
                    continue;

                if (lengthPrefixed)
                    Packer<PackedUInt>.Write(destination, (uint)section.bits.positionInBits);
                destination.WriteBitsWithoutConsumingIt(section.bits, section.bits.positionInBits);
                spawnBaselineRecordsTotal += section.spawnBaselineRecords;
                index = i;
                return true;
            }

            return false;
        }

        int StoreSharedStateSection(
            ulong baselineTick,
            bool fullFrame,
            bool eventHandlers,
            BitPacker source,
            int origin,
            ulong spawnBaselineRecords)
        {
            int index = _sharedStateSections.Count;
            if (index == _sharedStateSectionBuffers.Count)
                _sharedStateSectionBuffers.Add(BitPackerPool.Get());

            var bits = _sharedStateSectionBuffers[index];
            bits.ResetPositionAndMode(false);
            bits.WriteBitDataWithoutConsumingIt(new BitData(source, origin, source.positionInBits - origin));
            _sharedStateSections.Add(new SharedStateSection
            {
                baselineTick = baselineTick,
                fullFrame = fullFrame,
                eventHandlers = eventHandlers,
                spawnBaselineRecords = spawnBaselineRecords,
                bits = bits
            });
            return index;
        }

        // The compressed length-prefixed section that a frame prepared at tick carries in
        // framedBits bits, built once and reused for every receiver of that section.
        bool TryGetCompressedSharedSection(int index, ulong tick, int framedBits, out BitPacker compressed)
        {
            compressed = null;
            if (_sharedStateSectionTick != tick || index < 0 || index >= _sharedStateSections.Count)
                return false;

            var section = _sharedStateSections[index];
            if (section.fullFrame || section.eventHandlers)
                return false;

            if (section.compressed == null)
            {
                var framed = _sharedStateFramedScratch;
                framed.ResetPositionAndMode(false);
                Packer<PackedUInt>.Write(framed, (uint)section.bits.positionInBits);
                framed.WriteBitsWithoutConsumingIt(section.bits, section.bits.positionInBits);

                while (_sharedStateCompressedBuffers.Count <= index)
                    _sharedStateCompressedBuffers.Add(BitPackerPool.Get());
                var buffer = _sharedStateCompressedBuffers[index];
                buffer.ResetPositionAndMode(false);
                framed.PickleInto(buffer);
                section.compressed = buffer;
                section.framedBits = framed.positionInBits;
                _sharedStateSections[index] = section;
            }

            if (section.framedBits != framedBits)
                return false;
            compressed = section.compressed;
            return true;
        }

        void DisposeSharedStateSections()
        {
            for (var i = 0; i < _sharedStateSectionBuffers.Count; i++)
                _sharedStateSectionBuffers[i].Dispose();
            _sharedStateSectionBuffers.Clear();
            for (var i = 0; i < _sharedStateCompressedBuffers.Count; i++)
                _sharedStateCompressedBuffers[i].Dispose();
            _sharedStateCompressedBuffers.Clear();
            _sharedStateSections.Clear();
            _sharedStateSectionTick = ulong.MaxValue;
        }

        void WriteAddressedStateSection(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            BitPacker destination,
            ulong tick,
            ulong baselineTick,
            bool fullFrame,
            bool eventHandlers)
        {
            bool share = CanShareStateSection(player, timeline);
            if (share && TryCopySharedStateSection(tick, baselineTick, fullFrame, eventHandlers, destination))
                return;

            int sharedOrigin = destination.positionInBits;
            ulong spawnBaselineRecordsBefore = spawnBaselineRecordsTotal;
            // Other pass-through receivers copy this section, so per-record delta caching would only add work.
            writingSharedStateSection = share;
            try
            {
                WriteAddressedStateSectionRecords(player, timeline, destination, tick, baselineTick, fullFrame, eventHandlers);
            }
            finally
            {
                writingSharedStateSection = false;
            }

            if (share)
            {
                StoreSharedStateSection(baselineTick, fullFrame, eventHandlers, destination, sharedOrigin,
                    spawnBaselineRecordsTotal - spawnBaselineRecordsBefore);
            }
        }

        // Delta frames place their event transcript after this section. Receivers validate that
        // transcript before applying any state, so the length lets them jump over the records.
        void WriteLengthPrefixedStateSection(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            BitPacker destination,
            ulong tick,
            ulong baselineTick)
            => WriteLengthPrefixedStateSection(player, timeline, destination, tick, baselineTick, out _);

        // sharedIndex names the shared section this receiver's copy came from, or -1.
        void WriteLengthPrefixedStateSection(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            BitPacker destination,
            ulong tick,
            ulong baselineTick,
            out int sharedIndex)
        {
            sharedIndex = -1;
            bool share = CanShareStateSection(player, timeline);
            if (share && TryCopySharedStateSection(tick, baselineTick, false, false, destination, true, out sharedIndex))
                return;

            var section = _lengthPrefixedSectionScratch;
            section.ResetPositionAndMode(false);
            ulong spawnBaselineRecordsBefore = spawnBaselineRecordsTotal;
            writingSharedStateSection = share;
            try
            {
                WriteAddressedStateSectionRecords(player, timeline, section, tick, baselineTick, false, false);
            }
            finally
            {
                writingSharedStateSection = false;
            }

            if (share)
            {
                sharedIndex = StoreSharedStateSection(baselineTick, false, false, section, 0,
                    spawnBaselineRecordsTotal - spawnBaselineRecordsBefore);
            }

            AddressedPredictionRecords.WriteLengthPrefixed(section.positionInBits, section, destination);
        }

        readonly BitPacker _lengthPrefixedSectionScratch = new (1024);

        void WriteAddressedStateSectionRecords(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            BitPacker destination,
            ulong tick,
            ulong baselineTick,
            bool fullFrame,
            bool eventHandlers)
        {
            _addressedSystemScratch.Clear();

            var baselineScratch = GetHierarchyBaselineScratch(baselineTick);

            if (eventHandlers)
            {
                var handlers = _systems.eventHandlers;
                for (var i = 0; i < handlers.Count; i++)
                {
                    var system = handlers[i];
                    if (ReferenceEquals(system, hierarchy))
                        continue;
                    if (!IsSystemVisible(timeline, system))
                        continue;

                    _addressedSystemScratch.Add(system);
                }
            }
            else
            {
                for (var i = 0; i < _systemsCount; i++)
                {
                    var system = _systems[i];
                    if (ReferenceEquals(system, hierarchy) || system.isEventHandler)
                        continue;
                    if (!IsSystemVisible(timeline, system))
                        continue;

                    _addressedSystemScratch.Add(system);
                }
            }

            bool allowOmission = !fullFrame && baselineTick > 0;
            bool hasPendingHeals = _pendingDesyncHeals.TryGetValue(player, out var pendingHeals) && pendingHeals.Count > 0;
            int sectionOrigin = destination.positionInBits;
            AddressedPredictionRecords.WriteSectionCount(_addressedSystemScratch.Count, destination);
            int recordsOrigin = destination.positionInBits;
            using var body = BitPackerPool.Get();
            int writtenCount = 0;
            AddressedPredictionRecords.IdState idState = default;

            try
            {
                for (var i = 0; i < _addressedSystemScratch.Count; i++)
                {
                    var system = _addressedSystemScratch[i];

                    bool hasBaseline = baselineTick > 0 && system.HasUnchangedStateBaseline(baselineTick);
                    bool writeFull = fullFrame ||
                                     (baselineTick > 0 && !hasBaseline) ||
                                     RequiresFullEntryState(
                                         timeline,
                                         system,
                                         baselineTick,
                                         baselineScratch.hasBaseline,
                                         baselineScratch.roots,
                                         baselineScratch.pieces);
                    // A prepared continuation may be discarded for size; consume the request only when sent.
                    bool heal = hasPendingHeals && PrepareDesyncHeal(player, system.id);
                    if (heal)
                        writeFull = true;

                    ulong recordBaseline = baselineTick;
                    bool ownBaseline = false;
                    if (writeFull && !fullFrame && !heal && baselineTick > 0 &&
                        TryGetEnteringBaseline(system, timeline, baselineTick, tick, out var enteringTick))
                    {
                        writeFull = false;
                        ownBaseline = true;
                        recordBaseline = enteringTick;
                    }
                    bool changed;

                    body.ResetPositionAndMode(false);
                    if (!TryWriteAggregateVisibilityState(
                            system,
                            player,
                            timeline,
                            body,
                            tick,
                            recordBaseline,
                            ref writeFull,
                            out changed))
                    {
                        if (writeFull)
                        {
                            system.RunWriteFirstState(tick, body);
                            changed = true;
                        }
                        else
                        {
                            changed = system.RunWriteCurrentState(
                                player,
                                body,
                                recordBaseline);
                        }
                    }
                    ownBaseline &= !writeFull;
                    if (ownBaseline)
                        spawnBaselineRecordsTotal++;

                    bool canOmit = allowOmission &&
                                   !writeFull &&
                                   !ownBaseline &&
                                   !changed &&
                                   hasBaseline &&
                                   system.RunCanOmitUnchangedState(baselineTick);
                    if (canOmit)
                        continue;

                    AddressedPredictionRecords.WriteStateRecord(
                        system.id,
                        writeFull,
                        ownBaseline,
                        ownBaseline ? checked((uint)(tick - recordBaseline)) : 0u,
                        body,
                        destination,
                        ref idState);
                    writtenCount++;
                }

                if (allowOmission)
                    AddressedPredictionRecords.CompleteSection(writtenCount, sectionOrigin, recordsOrigin, destination);
            }
            catch
            {
                // A failing user codec must not publish a partial delta section.
                if (allowOmission)
                    destination.SetBitPosition(sectionOrigin);
                throw;
            }
        }
        void WriteAddressedFirstInputSection(
            PlayerVisibilityTimeline timeline,
            BitPacker destination,
            ulong tick)
        {
            var block = GetInputBlockForTick(tick);
            _visibleInputEntryScratch.Clear();
            for (int i = 0; i < block.entries.Count; i++)
            {
                ref readonly var entry = ref block.entries[i];
                if (!hierarchy || timeline.isPassThrough || entry.id.objectId.instanceId.value == 1 ||
                    timeline.WasVisibleAt(entry.rootId, tick))
                    _visibleInputEntryScratch.Add(i);
            }
            Packer<PackedUInt>.Write(destination, (uint)_visibleInputEntryScratch.Count);
            using var payload = BitPackerPool.Get();
            AddressedPredictionRecords.IdState idState = default;
            foreach (int index in _visibleInputEntryScratch)
            {
                ref readonly var entry = ref block.entries[index];
                payload.ResetPositionAndMode(false);
                payload.WriteBitDataWithoutConsumingIt(new BitData(block.packer, entry.bitOrigin, entry.bitLength));
                AddressedPredictionRecords.WriteRecord(destination, entry.id, true, payload, ref idState);
            }
        }

        readonly List<int> _visibleInputEntryScratch = new();
        readonly List<int> _previousVisibleInputEntryScratch = new();

        void WriteVisibilityInputHistory(
            PlayerID player,
            BitPacker frame,
            ulong baselineTick,
            PlayerVisibilityTimeline timeline)
        {
            if (baselineTick > localTick || localTick - baselineTick > verifiedHistoryWindowTicks)
                throw new MissingPredictionBaselineException(
                    $"Authoritative inputs from tick {baselineTick + 1} through {localTick} are outside retained history.");

            // Empty ticks still need entries to prove verification. The first tick can repeat
            // only the roster the receiver kept from the baseline frame.
            Packer<PackedUInt>.Write(frame, checked((uint)(localTick - baselineTick)));
            bool carry = _inputCarryAvailable && localTick > baselineTick &&
                         TryGetInputBlockForTick(baselineTick, out _);
            if (localTick > baselineTick)
                Packer<bool>.Write(frame, carry);
            for (ulong tick = baselineTick + 1; tick <= localTick; tick++)
            {
                var block = GetInputBlockForTick(tick);
                bool laterTick = tick > baselineTick + 1;
                WriteTranscriptTick(player, timeline, tick, in block, frame, laterTick || carry, laterTick);
            }
        }

        // Set while writing a frame whose receiver holds the baseline tick's complete input roster.
        bool _inputCarryAvailable;

        bool IsInputEntryVisible(PlayerVisibilityTimeline timeline, in CachedInputEntry entry, ulong tick)
            => !hierarchy || timeline.isPassThrough || entry.id.objectId.instanceId.value == 1 ||
               timeline.WasVisibleAt(entry.rootId, tick);

        void CollectVisibleInputEntries(PlayerVisibilityTimeline timeline, in CachedInputBlock block, ulong tick, List<int> into)
        {
            into.Clear();
            var entries = block.entries;
            for (var i = 0; i < entries.Count; i++)
            {
                if (IsInputEntryVisible(timeline, in entries[i], tick))
                    into.Add(i);
            }
        }

        // Without a hierarchy or with a pass-through timeline every entry is visible.
        bool SeesEveryInputEntry(PlayerVisibilityTimeline timeline) => !hierarchy || timeline.isPassThrough;

        void WriteTranscriptTick(
            PlayerID player,
            PlayerVisibilityTimeline timeline,
            ulong tick,
            in CachedInputBlock block,
            BitPacker frame,
            bool allowRepeat,
            bool allowOffsetRepeat)
        {
            var entries = block.entries;
            bool all = SeesEveryInputEntry(timeline);
            var visible = _visibleInputEntryScratch;
            if (all)
                visible.Clear();
            else
                CollectVisibleInputEntries(timeline, in block, tick, visible);
            int visibleCount = all ? entries.Count : visible.Count;
            Packer<PackedUInt>.Write(frame, (uint)visibleCount);
            if (visibleCount == 0)
                return;

            bool sameRoster = false;
            bool previousWroteOffsets = false;
            if (allowRepeat)
            {
                if (TryGetInputBlockForTick(tick - 1, out var previous))
                {
                    if (timeline.isPassThrough)
                    {
                        sameRoster = block.rosterRepeatsPrevious;
                        previousWroteOffsets = previous.entries.Count > 0;
                    }
                    else
                    {
                        var previousVisible = _previousVisibleInputEntryScratch;
                        CollectVisibleInputEntries(timeline, in previous, tick - 1, previousVisible);
                        previousWroteOffsets = previousVisible.Count > 0;
                        sameRoster = previousVisible.Count == visibleCount;
                        for (var i = 0; sameRoster && i < visibleCount; i++)
                            sameRoster = entries[all ? i : visible[i]].id.Equals(previous.entries[previousVisible[i]].id);
                    }
                }
                Packer<bool>.Write(frame, sameRoster);
            }
            WriteTranscriptViewOffsets(frame, in block, allowOffsetRepeat && previousWroteOffsets);

            // Every entry of a pass-through roster is visible, so an entry index is its position.
            bool allowSame = sameRoster && timeline.isPassThrough;
            if (sameRoster)
            {
                for (var i = 0; i < visibleCount; i++)
                {
                    ref readonly var entry = ref entries[all ? i : visible[i]];
                    frame.WriteBit(entry.repeatsPrevious);
                    if (entry.repeatsPrevious)
                        continue;
                    bool same = allowSame && entry.sameAs >= 0;
                    frame.WriteBit(same);
                    if (same)
                    {
                        Packer<PackedUInt>.Write(frame, (uint)(i - entry.sameAs - 1));
                        continue;
                    }
                    bool restored = entry.RestoredBy(player);
                    bool delta = !restored && entry.deltaLength > 0;
                    frame.WriteBit(delta);
                    if (!delta)
                        frame.WriteBit(restored);
                }
            }

            WriteTranscriptPadding(frame);
            for (var i = 0; i < visibleCount; i++)
            {
                int index = all ? i : visible[i];
                ref readonly var entry = ref entries[index];
                if (sameRoster && (entry.repeatsPrevious || allowSame && entry.sameAs >= 0 || entry.RestoredBy(player)))
                    continue;
                WriteTranscriptEntry(frame, in block, index, sameRoster, player);
            }
        }

        readonly HashSet<PredictedComponentID> _recordDecodeQuarantine = new (PredictionIdComparers.Components);
        readonly Dictionary<PredictedComponentID, double> _recordFailureLogAt = new ();
        private bool _frameApplyHadRecordFailure;
        private bool _frameApplyHadBaselineFailure;

        private const double RecordFailureLogIntervalSeconds = 5d;

        void OnAddressedRecordFailure(PredictedComponentID id, Exception error, int declaredBits, int consumedBits)
        {
            // A quarantined roster mismatch may still be ACKed, but cannot establish a baseline floor.
            _frameApplyHadBaselineFailure = true;
            if (error is PredictedModuleRosterMismatchException)
            {
                if (_recordDecodeQuarantine.Add(id))
                {
                    PurrLogger.LogError(
                        $"{error.Message} State replication for this identity is suspended until it is destroyed or respawned.");
                }
                return;
            }

            _frameApplyHadRecordFailure = true;
            if (error is MissingPredictionBaselineException)
                MarkHistoryResyncNeeded(_applyingFrameServerTick);

            double now = Time.unscaledTimeAsDouble;
            if (_recordFailureLogAt.TryGetValue(id, out var lastLogged) &&
                now - lastLogged < RecordFailureLogIntervalSeconds)
                return;

            _recordFailureLogAt[id] = now;

            string identityName = _instanceMap.TryGetValue(id, out var failed) && failed
                ? failed.GetType().Name
                : "unresolved identity";

            PurrLogger.LogError(
                $"Discarded prediction record {id} ({identityName}); it consumed {consumedBits} of its " +
                $"declared {declaredBits} bits: {error.Message}\n" +
                (error is MissingPredictionBaselineException
                    ? "The rest of the frame was applied; a full sync was requested for the missing baseline."
                    : "The rest of the frame was applied; the server will answer the stalled ack with a full sync."));
        }

        private struct AddressedReadContext
        {
            public ulong stateTick;
            public ulong baselineTick;
            public ulong serverTick;
            public bool fullFrame;
            public bool eventHandlers;
            public bool deferUnityApply;
            public uint stamp;
        }

        private AddressedReadContext _addressedRead;
        private uint _addressedReadStamp;
        private AddressedPredictionRecords.ReadRecord _readHierarchyRecord;
        private AddressedPredictionRecords.ReadRecord _readStateRecord;
        private AddressedPredictionRecords.RecordFailure _addressedRecordFailure;

        private AddressedPredictionRecords.RecordFailure addressedRecordFailure =>
            _addressedRecordFailure ??= OnAddressedRecordFailure;

        void ReadAddressedHierarchy(
            BitPacker frame,
            ulong stateTick,
            ulong baselineTick,
            ulong serverTick,
            bool fullFrame,
            bool deferUnityApply)
        {
            bool hasHierarchy = default;
            Packer<bool>.Read(frame, ref hasHierarchy);
            if (hasHierarchy != (bool)hierarchy)
                throw new MissingPredictionBaselineException("Required authoritative hierarchy is missing or unexpected.");
            if (!hasHierarchy)
                return;

            if (!fullFrame && !Packer<bool>.Read(frame))
            {
                ApplyAddressedUnchangedState(hierarchy, stateTick, baselineTick, serverTick, !deferUnityApply);
                return;
            }

            var outer = _addressedRead;
            _addressedRead = new AddressedReadContext
            {
                stateTick = stateTick,
                baselineTick = baselineTick,
                serverTick = serverTick,
                fullFrame = fullFrame,
                deferUnityApply = deferUnityApply
            };
            try
            {
                AddressedPredictionRecords.ReadOne(
                    source: frame,
                    readRecord: _readHierarchyRecord ??= ReadHierarchyRecord,
                    onRecordFailure: addressedRecordFailure);
            }
            finally
            {
                _addressedRead = outer;
            }

            if (_frameApplyHadBaselineFailure)
                throw new MissingPredictionBaselineException("Required authoritative hierarchy could not be decoded.");
        }

        void ReadHierarchyRecord(PredictedComponentID id, bool isFullState, BitPacker payload, int payloadBitCount)
        {
            if (!_instanceMap.TryGetValue(id, out var system) || system != hierarchy)
            {
                throw new InvalidOperationException(
                    $"Required hierarchy record {id} could not be resolved.");
            }

            var read = _addressedRead;
            ApplyAddressedState(
                system,
                payload,
                read.fullFrame || isFullState,
                read.stateTick,
                read.baselineTick,
                read.serverTick,
                false,
                !read.deferUnityApply,
                read.fullFrame);
        }

        void ReadAddressedStateSection(
            BitPacker frame,
            ulong stateTick,
            ulong baselineTick,
            ulong serverTick,
            bool fullFrame,
            bool eventHandlers)
        {
            _addressedReadSystemScratch.Clear();
            if (++_addressedReadStamp == 0)
                _addressedReadStamp = 1;
            uint stamp = _addressedReadStamp;

            if (!fullFrame && baselineTick > 0)
            {
                // Destroyed systems are dropped after the section, where liveness is checked anyway.
                for (var i = 0; i < _systemsCount; i++)
                {
                    var system = _systems[i];
                    if (system is not null &&
                        system.isEventHandler == eventHandlers &&
                        system.lastVerifiedTick is { } verifiedTick &&
                        verifiedTick >= baselineTick &&
                        !ReferenceEquals(system, hierarchy))
                    {
                        _addressedReadSystemScratch.Add(system);
                    }
                }
            }

            var outer = _addressedRead;
            _addressedRead = new AddressedReadContext
            {
                stateTick = stateTick,
                baselineTick = baselineTick,
                serverTick = serverTick,
                fullFrame = fullFrame,
                eventHandlers = eventHandlers,
                stamp = stamp
            };
            try
            {
                // State readers only read forward, so records decode straight from the frame.
                AddressedPredictionRecords.ReadSectionInPlace(
                    source: frame,
                    readRecord: _readStateRecord ??= ReadStateRecord,
                    onRecordFailure: addressedRecordFailure);
            }
            finally
            {
                _addressedRead = outer;
            }

            if (fullFrame || baselineTick == 0)
                return;

            for (var i = 0; i < _addressedReadSystemScratch.Count; i++)
            {
                var system = _addressedReadSystemScratch[i];
                // Most systems had a record, so test the stamp before Unity's liveness check.
                // A live system equals only itself, so the map entry compares by reference.
                if (system is null ||
                    system.addressedReadStamp == stamp ||
                    !system ||
                    _recordDecodeQuarantine.Contains(system.id) ||
                    !_instanceMap.TryGetValue(system.id, out var current) ||
                    !ReferenceEquals(current, system))
                {
                    continue;
                }

                try
                {
                    ApplyAddressedUnchangedState(
                        system,
                        stateTick,
                        baselineTick,
                        serverTick);
                }
                catch (Exception exception)
                {
                    OnAddressedRecordFailure(system.id, exception, 0, 0);
                }
            }

        }
        void ApplyAddressedUnchangedState(
            PredictedIdentity system,
            ulong stateTick,
            ulong baselineTick,
            ulong serverTick,
            bool applyUnityState = true)
        {
            if (!system.RunCanReadUnchangedState(baselineTick))
            {
                throw new MissingPredictionBaselineException(
                    $"Missing acknowledged state baseline for omitted record {system.id} " +
                    $"at tick {baselineTick}.");
            }

            bool softCorrected = system.UsesSoftCorrectionTimeline();
            if (!softCorrected)
                system.RunClearFuture(stateTick);

            system.RunReadUnchangedState(
                stateTick,
                baselineTick,
                serverTick);

            if (!softCorrected && applyUnityState)
                system.RunRollback(stateTick);
            system.lastVerifiedTick = stateTick;
        }

        void ReadStateRecord(PredictedComponentID id, bool isFullState, BitPacker payload, int payloadBitCount)
        {
            var read = _addressedRead;
            // Unity's equality only differs from a reference compare when the hierarchy is absent.
            if (!_instanceMap.TryGetValue(id, out var system) ||
                system.isEventHandler != read.eventHandlers ||
                (hierarchy is null ? !system : ReferenceEquals(system, hierarchy)))
            {
                return;
            }

            if (_recordDecodeQuarantine.Count > 0 && _recordDecodeQuarantine.Contains(id))
                return;

            if (system.addressedReadStamp == read.stamp)
            {
                throw new InvalidOperationException(
                    $"Duplicate addressed state record {id}.");
            }
            system.addressedReadStamp = read.stamp;

            bool full = read.fullFrame || isFullState;
            ulong recordBaseline = read.baselineTick;
            if (!full)
            {
                if (Packer<bool>.Read(payload))
                {
                    uint offset = Packer<PackedUInt>.Read(payload);
                    if (offset == 0 || offset >= read.stateTick - read.baselineTick)
                        throw new MissingPredictionBaselineException(
                            $"Invalid entering baseline for record {id} at tick {read.stateTick}.");
                    recordBaseline = read.stateTick - offset;
                }
            }

            ApplyAddressedState(
                system,
                payload,
                full,
                read.stateTick,
                recordBaseline,
                read.serverTick,
                read.eventHandlers,
                true,
                read.fullFrame);
        }

        private ulong _firstInputReadTick;
        private AddressedPredictionRecords.ReadRecord _readFirstInputRecord;

        void ReadFirstInputRecord(PredictedComponentID id, bool isFullState, BitPacker payload, int payloadBitCount)
        {
            StageVerifiedInput(_firstInputReadTick, id, payload, 0, payloadBitCount);
        }

        void ReadAddressedFirstInputSection(BitPacker frame, ulong inputTick)
        {
            BeginVerifiedInputTranscript(inputTick, inputTick);
            BeginVerifiedInputTick();
            _firstInputReadTick = inputTick;
            AddressedPredictionRecords.ReadSection(
                source: frame,
                readRecord: _readFirstInputRecord ??= ReadFirstInputRecord,
                onRecordFailure: OnAddressedRecordFailure);
        }

        void ApplyAddressedState(
            PredictedIdentity system,
            BitPacker payload,
            bool fullState,
            ulong stateTick,
            ulong baselineTick,
            ulong serverTick,
            bool eventHandler,
            bool applyUnityState = true,
            bool fullFrame = false)
        {
            bool softCorrected = system.UsesSoftCorrectionTimeline();
            if (fullState)
            {
                bool wasPreviouslyVerified = system.lastVerifiedTick.HasValue;
                bool preserveSoftCorrection = !fullFrame && softCorrected && !system.IsSoftCorrectionReplaySimulating();
                if (!preserveSoftCorrection)
                    system.RunClearFuture(stateTick);
                system.RunReadFirstState(stateTick, payload, serverTick, preserveSoftCorrection);
                if (applyUnityState)
                {
                    if (ReferenceEquals(system, hierarchy))
                        ApplyPendingRemoteVisibilityDeletes(stateTick);
                    if (!preserveSoftCorrection)
                    {
                        bool resetSoftFullFrame = fullFrame && softCorrected && !system.IsSoftCorrectionReplaySimulating();
                        if (resetSoftFullFrame)
                            EnableSoftCorrectionReplaySimulation(system);
                        system.RunRollback(stateTick);
                        if (resetSoftFullFrame || (hierarchy && hierarchy.WasMaterializedByVerifiedApply(system.id.objectId)))
                            system.RunResetInterpolation();
                        else if (system.PresentsRelayedView(this))
                        {
                            if (fullFrame)
                                system.RunResetInterpolation();
                            else if (!wasPreviouslyVerified)
                                system.AlignRelayedViewForFirstVerification(stateTick);
                        }
                    }
                    system.lastVerifiedTick = stateTick;
                }
                return;
            }

            // New modules may decode from default after topology is installed; this baseline check is for identities.
            if (baselineTick > 0 && !system.HasUnchangedStateBaseline(baselineTick))
            {
                throw new MissingPredictionBaselineException(
                    $"Missing acknowledged state baseline for record {system.id} at tick {baselineTick}.");
            }

            if (!softCorrected)
                system.RunClearFuture(stateTick);
            system.RunReadState(
                stateTick,
                payload,
                baselineTick,
                serverTick);
            if (applyUnityState)
            {
                if (ReferenceEquals(system, hierarchy))
                    ApplyPendingRemoteVisibilityDeletes(stateTick);
                if (!softCorrected)
                    system.RunRollback(stateTick);
                system.lastVerifiedTick = stateTick;
            }
        }

        void ReadAddressedHierarchyRecord(
            BitPacker frame,
            ulong stateTick,
            ulong baselineTick,
            ulong serverTick,
            bool fullFrame,
            bool deferUnityApply = false)
        {
            ReadAddressedHierarchy(
                frame,
                stateTick,
                baselineTick,
                serverTick,
                fullFrame,
                deferUnityApply);
        }

        void ReadAddressedStateRecords(
            BitPacker frame,
            ulong stateTick,
            ulong baselineTick,
            ulong serverTick,
            bool fullFrame,
            bool eventHandlers)
        {
            ReadAddressedStateSection(
                frame,
                stateTick,
                baselineTick,
                serverTick,
                fullFrame,
                eventHandlers);
        }

        internal void RemovePlayerVisibility(PlayerID player)
        {
            if (_playerVisibility.Remove(player, out var timeline))
                timeline.Clear();
            _hiddenVisibility.Remove(player);
            _dirtyVisibility.Remove(player);
            _hiddenVisibilityAckCandidates.Remove(player);
            _retiredVisibilityRoots.Remove(player);
            _visibilityDependencyRebuild.Remove(player);
            RemoveVisibilityAcquisitions(player);
            RemovePendingVisibilityDeletes(player);
            _hiddenPiecesScratchByPlayer.Remove(player);
            ClearDesyncTrackingForPlayer(player);
        }

        void ClearVisibilityReplication()
        {
            foreach (var timeline in _playerVisibility.Values)
                timeline.Clear();
            _playerVisibility.Clear();
            _hiddenVisibility.Clear();
            _visibilityAcquisitions.Clear();
            _dirtyVisibility.Clear();
            _hiddenVisibilityAckCandidates.Clear();
            _retiredVisibilityRoots.Clear();
            _visibilityAcquisitionTokens.Clear();
            _visibilityTokenScratch.Clear();
            _visibilityDependencyRebuild.Clear();
            _desiredVisibilityScratch.Clear();
            _hiddenDependencyScratch.Clear();
            _spawnedRootScratch.Clear();
            _ownedRootScratch.Clear();
            _hierarchyBaselineScratchByTick.Clear();
            _hierarchyBaselineScratchPool.Clear();
            _hierarchyBaselineCacheTick = ulong.MaxValue;
            _hiddenPiecesScratchByPlayer.Clear();
            _visibilityRootScratch.Clear();
            ClearPendingVisibilityDeletes();
        }
    }
}
