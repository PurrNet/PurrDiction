using System;
using System.Collections.Generic;
using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Pooling;
using Unity.Profiling;
using UnityEngine;

namespace PurrNet.Prediction
{
    public abstract partial class PredictedIdentity : MonoBehaviour
    {
        public virtual string GetExtraString()
        {
            return string.Empty;
        }

        private static readonly Dictionary<Type, ProfilerMarker> _simulateMarkers = new ();

        protected PredictedIdentity()
        {
            var type = GetType();
            if (!_simulateMarkers.TryGetValue(type, out simulateMarker))
            {
                simulateMarker = new ProfilerMarker($"{type.Name}.Simulate");
                _simulateMarkers.Add(type, simulateMarker);
            }
        }

        /// <summary>
        /// Represents the identifier of the owner associated with this object.
        /// Used to track ownership, enabling control over inputs.
        /// </summary>
        public PlayerID? owner
        {
            get => _owner;
            set
            {
                if (predictionManager)
                    SetOwner(value);
                else
                    AssignOwner(value);
            }
        }

        /// <summary>
        /// Id of the root piece of the spawn instance this component belongs to.
        /// Use this instead of id.objectId when comparing whether two components
        /// come from the same spawned prefab: id.objectId identifies the piece
        /// (the GameObject carrying this component), not the whole instance.
        /// </summary>
        public PredictedObjectID rootObjectId
        {
            get
            {
                var manager = predictionManager;
                var hierarchy = manager ? manager.hierarchy : null;
                return hierarchy ? ResolveRootIn(hierarchy) : id.objectId;
            }
        }

        // Roots only move when a hierarchy record changes, so reuse the last lookup until then.
        internal PredictedObjectID ResolveRootIn(PredictedHierarchy hierarchy)
        {
            var objectId = id.objectId;
            if (ReferenceEquals(_rootCacheHierarchy, hierarchy) &&
                _rootCacheRevision == hierarchy.recordsRevision &&
                _rootCacheObjectId.Equals(objectId))
            {
                return _rootCacheId;
            }

            var root = hierarchy.TryGetRootId(objectId, out var rootId) ? rootId : objectId;
            _rootCacheHierarchy = hierarchy;
            _rootCacheRevision = hierarchy.recordsRevision;
            _rootCacheObjectId = objectId;
            _rootCacheId = root;
            return root;
        }


        internal bool isFreshSpawn = true;
        internal bool preservesStateOnSetup { get; private set; }
        private bool _simulateSoftCorrectionDuringReplay;
        private bool _skipReplaySpawnInitialization;

        public virtual bool hasInput => false;

        /// <summary>
        /// Hands this identity's current state, and its current input if it has one, to <paramref name="visitor"/>
        /// as their concrete types. On the server inside <see cref="PredictionManager.onServerTickReady"/> these are the
        /// state the tick starts from and the input it applies.
        /// </summary>
        public virtual void VisitData(IPredictedDataVisitor visitor) { }

        internal virtual bool isEventHandler => false;

        public virtual bool controlsTransformPolicy => false;

        /// <summary>
        /// True when this non-deterministic identity consumes verified state as a correction target
        /// instead of requiring rollback. Implementations must override OnVerifiedStateReceived and
        /// apply the resulting correction during live simulation. Deterministic identities cannot use
        /// soft correction even if a subclass overrides this property; policies requesting it
        /// automatically resolve to ServerRelay for unsupported identities.
        /// </summary>
        public virtual bool supportsSoftCorrection => false;

        [SerializeField, Tooltip("Use the nearest PredictionPolicyScope by default, or explicitly override it for this identity.")]
        private PredictionPolicySource _predictionPolicySource = PredictionPolicySource.UseScope;

        [SerializeField, Tooltip("Local prediction policy used when this identity overrides its scope, or when no PredictionPolicyScope is found.")]
        private PredictionPolicy _predictionPolicy = PredictionPolicy.FullPrediction;

        private PredictionPolicy _lastRegisteredEffectivePredictionPolicy;
        private bool _hasLastRegisteredPredictionPolicy;
        private bool _hasPendingSetupPolicyChange;
        private PredictionPolicy _pendingSetupOldPolicy;
        private PredictionPolicy _pendingSetupNewPolicy;
        private PredictionPolicy _pendingSetupOldEffectivePolicy;
        private PredictionPolicy _pendingSetupNewEffectivePolicy;
        private bool _isResolvingSetupPredictionPolicy;

        /// <summary>
        /// The configured (serialized) policy, re-applied on every registration including pooled reuse.
        /// Setting this on a spawned identity applies the change immediately via <see cref="SetPredictionPolicy"/>.
        /// </summary>
        public PredictionPolicy configuredPredictionPolicy
        {
            get => _predictionPolicy;
            set
            {
                _predictionPolicy = NormalizePredictionPolicy(value, predictionManager);
                if (predictionManager && UsesConfiguredPredictionPolicy())
                    SetPredictionPolicy(ResolvePredictionPolicy());
            }
        }

        public PredictionPolicySource predictionPolicySource
        {
            get => _predictionPolicySource;
            set
            {
                if (_predictionPolicySource == value)
                    return;

                _predictionPolicySource = value;
                RefreshResolvedPredictionPolicy();
            }
        }

        internal bool OverridesPredictionPolicyScope()
            => _predictionPolicySource == PredictionPolicySource.OverrideScope;

        private bool UsesConfiguredPredictionPolicy()
            => OverridesPredictionPolicyScope() || !TryGetPredictionPolicyScope(out _);

        public bool TryGetPredictionPolicyScope(out PredictionPolicyScope scope)
        {
            var current = transform;
            while (current)
            {
                if (current.TryGetComponent(out scope) && scope.isActiveAndEnabled)
                    return true;

                current = current.parent;
            }

            scope = null;
            return false;
        }

        protected virtual PredictionPolicy ResolvePredictionPolicy()
        {
            if (!OverridesPredictionPolicyScope())
            {
                var hasScope = _isResolvingSetupPredictionPolicy
                    ? TryGetPredictionPolicyScopeForSetup(out var scope)
                    : TryGetPredictionPolicyScope(out scope);

                if (hasScope)
                {
                    var policy = _isResolvingSetupPredictionPolicy
                        ? scope.ResolvePolicyForSetup(this)
                        : scope.ResolvePolicy(this);
                    return NormalizePredictionPolicy(policy, false);
                }
            }

            return NormalizePredictionPolicy(_predictionPolicy, false);
        }

        protected virtual PredictionPolicy ResolveSetupPredictionPolicy()
        {
            var wasResolvingSetupPolicy = _isResolvingSetupPredictionPolicy;
            _isResolvingSetupPredictionPolicy = true;
            try
            {
                return ResolvePredictionPolicy();
            }
            finally
            {
                _isResolvingSetupPredictionPolicy = wasResolvingSetupPolicy;
            }
        }

        private bool TryGetPredictionPolicyScopeForSetup(out PredictionPolicyScope scope)
        {
            var current = transform;
            while (current)
            {
                if (current.TryGetComponent(out scope) && scope.enabled)
                    return true;

                current = current.parent;
            }

            scope = null;
            return false;
        }

        internal PredictionPolicy ResolvePredictionPolicyForSetup()
            => ResolveSetupPredictionPolicy();

        internal PredictionPolicy previousRegisteredEffectivePredictionPolicy
            => _hasLastRegisteredPredictionPolicy
                ? _lastRegisteredEffectivePredictionPolicy
                : EffectivePolicy();

        internal void RecordCompletedRegistrationPolicy()
        {
            _lastRegisteredEffectivePredictionPolicy = EffectivePolicy();
            _hasLastRegisteredPredictionPolicy = true;
        }

        internal PredictionPolicy ResolveEffectivePredictionPolicyForSetup(
            PlayerID? setupOwner,
            PredictionManager manager)
        {
            var policy = ResolvePredictionPolicyForSetup();
            bool locallyOwned = manager && manager.isSpawned && setupOwner == manager.localPlayer;
            return ResolveEffectivePolicy(
                policy,
                locallyOwned,
                !isDeterministic && supportsSoftCorrection);
        }

        /// <summary>
        /// Returns the currently applied policy for a registered identity, or resolves the
        /// configured source for an identity that has not been registered yet.
        /// </summary>
        public PredictionPolicy GetResolvedPredictionPolicy()
            => predictionManager && !isFreshSpawn ? predictionPolicy : ResolvePredictionPolicy();

        internal PredictionPolicy ResolveDelegatedPredictionPolicy()
            => GetResolvedPredictionPolicy();

        internal void RefreshResolvedPredictionPolicy()
        {
            if (predictionManager)
                SetPredictionPolicy(ResolvePredictionPolicy());
        }

        protected virtual void OnTransformParentChanged()
        {
            RefreshResolvedPredictionPolicy();

            var manager = predictionManager;
            if (manager && manager.hierarchy)
                manager.hierarchy.NotifyInstanceParentChanged(gameObject);
        }

        /// <summary>
        /// Configures and applies a persistent local override. Subsequent scope updates do
        /// not replace this policy until <see cref="UsePredictionPolicyScope"/> is called.
        /// </summary>
        public void SetPredictionPolicyOverride(PredictionPolicy policy)
        {
            _predictionPolicy = NormalizePredictionPolicy(policy, predictionManager);
            _predictionPolicySource = PredictionPolicySource.OverrideScope;
            RefreshResolvedPredictionPolicy();
        }

        /// <summary>
        /// Returns this identity to its nearest active scope. If no scope exists, the local
        /// configured policy remains the fallback.
        /// </summary>
        public void UsePredictionPolicyScope()
        {
            _predictionPolicySource = PredictionPolicySource.UseScope;
            RefreshResolvedPredictionPolicy();
        }

        /// <summary>
        /// Changes the currently applied prediction policy at runtime without changing its
        /// configured source. Use <see cref="SetPredictionPolicyOverride"/> for a local policy
        /// that must survive later scope refreshes. Policies requesting soft correction retain their
        /// configured value but resolve behaviorally to <see cref="PredictionPolicy.ServerRelay"/>
        /// on deterministic identities and identities that do not implement verified-state correction.
        /// Switching mid-game is safest at ownership changes; the next reconcile realigns the identity
        /// with its new timeline.
        /// </summary>
        public void SetPredictionPolicy(PredictionPolicy policy)
        {
            policy = NormalizePredictionPolicy(policy, true);

            CancelPendingPredictionPolicySetup();

            if (predictionPolicy == policy)
                return;

            var oldPolicy = predictionPolicy;
            var oldEffectivePolicy = EffectivePolicy();
            predictionPolicy = policy;
            var newEffectivePolicy = EffectivePolicy();
            OnPredictionPolicyChanged(oldPolicy, policy);
            if (predictionManager)
                predictionManager.HandlePredictionPolicyChanged(
                    this,
                    oldEffectivePolicy,
                    newEffectivePolicy);
            RecordEffectivePredictionPolicy(newEffectivePolicy);
        }

        private void PreparePredictionPolicyForSetup(PredictionPolicy policy)
        {
            CancelPendingPredictionPolicySetup();
            policy = NormalizePredictionPolicy(policy, true);

            if (predictionPolicy == policy)
                return;

            _pendingSetupOldPolicy = predictionPolicy;
            _pendingSetupOldEffectivePolicy = _hasLastEffectivePredictionPolicy
                ? _lastEffectivePredictionPolicy
                : EffectivePolicy();
            _pendingSetupNewPolicy = policy;
            predictionPolicy = policy;
            _pendingSetupNewEffectivePolicy = EffectivePolicy();
            _hasPendingSetupPolicyChange = true;
        }

        internal void CompletePredictionPolicySetup()
        {
            if (!_hasPendingSetupPolicyChange)
            {
                SynchronizeEffectivePredictionPolicy();
                return;
            }

            var oldPolicy = _pendingSetupOldPolicy;
            var newPolicy = _pendingSetupNewPolicy;
            var oldEffectivePolicy = _pendingSetupOldEffectivePolicy;
            var newEffectivePolicy = _pendingSetupNewEffectivePolicy;
            _hasPendingSetupPolicyChange = false;
            _pendingSetupOldPolicy = default;
            _pendingSetupNewPolicy = default;
            _pendingSetupOldEffectivePolicy = default;
            _pendingSetupNewEffectivePolicy = default;

            OnPredictionPolicyChanged(oldPolicy, newPolicy);
            if (predictionManager)
                predictionManager.HandlePredictionPolicyChanged(
                    this,
                    oldEffectivePolicy,
                    newEffectivePolicy);
            RecordEffectivePredictionPolicy(newEffectivePolicy);
            SyncEffectivePolicySideEffects();
        }

        internal void CancelPendingPredictionPolicySetup()
        {
            if (!_hasPendingSetupPolicyChange)
                return;

            predictionPolicy = _pendingSetupOldPolicy;
            _hasPendingSetupPolicyChange = false;
            _pendingSetupOldPolicy = default;
            _pendingSetupNewPolicy = default;
            _pendingSetupOldEffectivePolicy = default;
            _pendingSetupNewEffectivePolicy = default;
        }

        private PredictionPolicy NormalizePredictionPolicy(PredictionPolicy policy, bool _)
            => policy;

        protected virtual void OnPredictionPolicyChanged(PredictionPolicy oldPolicy, PredictionPolicy newPolicy) { }

        protected void SyncControlledTransformPolicy(PredictionPolicy policy)
        {
            if (!controlsTransformPolicy)
                return;

            if (TryGetComponent(out PredictedTransform predictedTransform) && predictedTransform != this)
                predictedTransform.SetPredictionPolicy(policy);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal PredictionPolicy EffectivePolicy()
        {
            var policy = predictionPolicy;
            if (policy is PredictionPolicy.FullPrediction or PredictionPolicy.ServerRelay)
                return policy;

            if (policy == PredictionPolicy.PredictedIfOwned)
                return IsOwner() ? PredictionPolicy.FullPrediction : PredictionPolicy.ServerRelay;

            return ResolveEffectivePolicy(
                policy,
                policy == PredictionPolicy.PredictedIfOwnedWithSoftFallback && IsOwner(),
                !isDeterministic && supportsSoftCorrection);
        }

        private static PredictionPolicy ResolveEffectivePolicy(
            PredictionPolicy policy,
            bool locallyOwned,
            bool canUseSoftCorrection)
            => policy switch
            {
                PredictionPolicy.SoftCorrection => canUseSoftCorrection
                    ? PredictionPolicy.SoftCorrection
                    : PredictionPolicy.ServerRelay,
                PredictionPolicy.PredictedIfOwned => locallyOwned
                    ? PredictionPolicy.FullPrediction
                    : PredictionPolicy.ServerRelay,
                PredictionPolicy.PredictedIfOwnedWithSoftFallback => locallyOwned
                    ? PredictionPolicy.FullPrediction
                    : canUseSoftCorrection
                        ? PredictionPolicy.SoftCorrection
                        : PredictionPolicy.ServerRelay,
                _ => policy
            };

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool UsesSoftCorrectionTimeline()
            => EffectivePolicy() == PredictionPolicy.SoftCorrection;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool UsesServerRelayTimeline()
            => EffectivePolicy() == PredictionPolicy.ServerRelay;

        /// <summary>
        /// A client shows this identity's verified states as they arrive instead of predicting it,
        /// so its view samples are stamped on the relayed timeline
        /// (see <see cref="PredictionManager.TryStampRelayedView"/>).
        /// </summary>
        internal bool PresentsRelayedView(PredictionManager manager)
            => !manager.cachedIsServer && UsesServerRelayTimeline();

        /// <summary>
        /// Whether <paramref name="viewer"/>'s client shows this identity relayed, resolved on
        /// any peer from the policy and ownership alone.
        /// </summary>
        internal bool PresentsRelayedViewTo(PlayerID viewer)
        {
            bool owned = ownerFlags != 0 && ownerIdValue == viewer.id.value;
            return ResolveEffectivePolicy(predictionPolicy, owned, !isDeterministic && supportsSoftCorrection)
                   == PredictionPolicy.ServerRelay;
        }

        private ColliderRollback[] _rollbackColliders;
        private bool _rollbackCollidersResolved;
        private PurrNet.Modules.RollbackModule _relayedRollback;

        // The ColliderRollback components this object owns: those whose nearest identity is on this
        // GameObject. Only the object's first identity answers, so each collider has one owner.
        private ColliderRollback[] RollbackColliders()
        {
            if (_rollbackCollidersResolved)
                return _rollbackColliders;

            _rollbackCollidersResolved = true;
            if (GetComponent<PredictedIdentity>() != this)
                return null;

            var found = GetComponentsInChildren<ColliderRollback>(true);
            int kept = 0;
            for (var i = 0; i < found.Length; i++)
            {
                var nearest = found[i].GetComponentInParent<PredictedIdentity>(true);
                if (nearest && nearest.gameObject == gameObject)
                    found[kept++] = found[i];
            }

            if (kept == 0)
                return null;
            if (kept < found.Length)
                System.Array.Resize(ref found, kept);
            _rollbackColliders = found;
            return found;
        }

        /// <summary>
        /// On a client, while this object is relayed its colliders are also tracked by
        /// <paramref name="relayedRollback"/>, a history keyed by server tick that is filled from
        /// applied frames: <paramref name="stateTick"/> is the tick of the state the last frame left
        /// this object in. It holds the server's poses, so a lag-compensated query rewinds relayed
        /// colliders on the client exactly as the server does. Called after every applied frame.
        /// </summary>
        internal bool SyncRelayedColliderCapture(PurrNet.Modules.RollbackModule relayedRollback, bool relayed, ulong stateTick)
        {
            if (!relayed)
            {
                if (_relayedRollback != null)
                    LeaveRelayedRollback();
                return false;
            }

            var rollbacks = RollbackColliders();
            if (rollbacks == null)
                return false;

            if (relayedRollback == null)
                return true;

            if (_relayedRollback != relayedRollback)
            {
                LeaveRelayedRollback();
                _relayedRollback = relayedRollback;
                ForEachRollbackCollider(rollbacks, relayedRollback, ColliderAction.Register, 0);
            }

            ForEachRollbackCollider(rollbacks, relayedRollback, ColliderAction.Capture, stateTick);
            return true;
        }

        internal void LeaveRelayedRollback()
        {
            if (_relayedRollback == null)
                return;
            ForEachRollbackCollider(_rollbackColliders, _relayedRollback, ColliderAction.Unregister, 0);
            _relayedRollback = null;
        }

        private enum ColliderAction { Register, Unregister, Capture }

        private static void ForEachRollbackCollider(ColliderRollback[] rollbacks, PurrNet.Modules.RollbackModule module,
            ColliderAction action, ulong tick)
        {
            if (rollbacks == null)
                return;

            for (var r = 0; r < rollbacks.Length; r++)
            {
                var rollback = rollbacks[r];
                if (!rollback)
                    continue;
#if UNITY_PHYSICS_3D
                var colliders3D = rollback.colliders3D;
                for (var i = 0; colliders3D != null && i < colliders3D.Length; i++)
                {
                    var collider = colliders3D[i];
                    if (!collider)
                        continue;
                    if (action == ColliderAction.Register)
                        module.Register(collider, rollback.storeHistoryInSeconds);
                    else if (action == ColliderAction.Unregister)
                        module.Unregister(collider);
                    else module.Capture(tick, collider);
                }
#endif
#if UNITY_PHYSICS_2D
                var colliders2D = rollback.colliders2D;
                for (var i = 0; colliders2D != null && i < colliders2D.Length; i++)
                {
                    var collider = colliders2D[i];
                    if (!collider)
                        continue;
                    if (action == ColliderAction.Register)
                        module.Register(collider, rollback.storeHistoryInSeconds);
                    else if (action == ColliderAction.Unregister)
                        module.Unregister(collider);
                    else module.Capture(tick, collider);
                }
#endif
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool UsesFullPredictionTimeline()
            => EffectivePolicy() == PredictionPolicy.FullPrediction;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool TracksEffectivePolicyChanges()
            => predictionPolicy is PredictionPolicy.PredictedIfOwned or
                PredictionPolicy.PredictedIfOwnedWithSoftFallback;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool AccumulatesRollbackInterpolationError()
            => UsesFullPredictionTimeline();

        internal bool IsSoftCorrectionReplaySimulating()
            => _simulateSoftCorrectionDuringReplay;

        internal bool SkipsReplaySpawnInitialization()
            => _skipReplaySpawnInitialization;

        public bool shouldSkipReplaySpawnInitialization => _skipReplaySpawnInitialization;

        // Every phase asks this of every identity; full prediction never skips, so only the
        // policy load stays inline.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool SkipsCurrentSimulationPhase()
            => predictionPolicy != PredictionPolicy.FullPrediction && SkipsCurrentSimulationPhaseForPolicy();

        private bool SkipsCurrentSimulationPhaseForPolicy()
        {
            var manager = predictionManager;
            if (manager.cachedIsServer)
                return false;

            var policy = EffectivePolicy();
            if (policy == PredictionPolicy.FullPrediction)
                return false;

            if (policy == PredictionPolicy.SoftCorrection)
                return manager.isReplaying && !_simulateSoftCorrectionDuringReplay;

            return !(manager.isReplaying && manager.isVerified);
        }

        internal virtual void OnReplayStart() { }

        internal virtual void OnReplayEnd() { }

        internal virtual void SyncEffectivePolicySideEffects() { }

        internal void SynchronizeEffectivePredictionPolicy()
        {
            var effectivePolicy = EffectivePolicy();
            if (_hasLastEffectivePredictionPolicy &&
                _lastEffectivePredictionPolicy != effectivePolicy)
            {
                var oldEffectivePolicy = _lastEffectivePredictionPolicy;
                RecordEffectivePredictionPolicy(effectivePolicy);
                OnPredictionPolicyChanged(oldEffectivePolicy, effectivePolicy);
                if (predictionManager)
                {
                    predictionManager.HandlePredictionPolicyChanged(
                        this,
                        oldEffectivePolicy,
                        effectivePolicy);
                }
            }
            else
            {
                RecordEffectivePredictionPolicy(effectivePolicy);
            }

            SyncEffectivePolicySideEffects();
        }

        private void RecordEffectivePredictionPolicy(PredictionPolicy policy)
        {
            _lastEffectivePredictionPolicy = policy;
            _hasLastEffectivePredictionPolicy = true;
        }

        [UsedByIL]
        public bool IsSimulating()
        {
            return predictionManager.isSimulating;
        }

        public virtual void OnPreSetup() {  }

        internal virtual void OnPrepareSimulationInputs(ulong tick, float delta) {  }

        public virtual void ResetState()
        {
            CancelPendingPredictionPolicySetup();
            isServer = false;
            isFreshSpawn = true;
            preservesStateOnSetup = false;
            continuesSpawnOnSetup = false;
            _simulateSoftCorrectionDuringReplay = false;
            _skipReplaySpawnInitialization = false;
            _hasLastEffectivePredictionPolicy = false;
            _lastEffectivePredictionPolicy = default;
            lastVerifiedTick = null;
            AssignOwner(null);
            id = default;
            ResetModulesForPool();
            OnRemovedFromPool();
        }

        internal void SetPreserveStateOnSetup(bool preserve)
        {
            preservesStateOnSetup = preserve;
        }

        internal bool continuesSpawnOnSetup { get; private set; }

        internal void SetContinuesSpawnOnSetup(bool continues)
        {
            continuesSpawnOnSetup = continues;
        }

        internal void SetSoftCorrectionReplaySimulation(bool simulate)
        {
            _simulateSoftCorrectionDuringReplay = simulate;
        }

        internal void SetSkipReplaySpawnInitialization(bool skip)
        {
            _skipReplaySpawnInitialization = skip;
        }

        internal void SetOwner(PlayerID? player, bool syncPolicySideEffects = true)
        {
            var previousOwner = _owner;
            AssignOwner(player);
            OnOwnerAssigned(player);

            if (syncPolicySideEffects)
            {
                if (previousOwner != player && predictionManager)
                    RefreshResolvedPredictionPolicy();

                SynchronizeEffectivePredictionPolicy();
            }

            if (previousOwner != player && predictionManager)
            {
                DropPreviousOwnerInput();
                if (previousOwner.HasValue)
                    predictionManager.NoteInputControlEnded(this);
                predictionManager.HandleVisibilityOwnershipChanged(
                    this,
                    previousOwner,
                    player);
            }
        }

        protected virtual void OnOwnerAssigned(PlayerID? player) { }

        /// <summary>
        /// The input the server repeats while uploads are missing, and any upload still queued,
        /// came from the previous owner and must not be simulated for the next one.
        /// </summary>
        internal virtual void DropPreviousOwnerInput() { }

        private void AssignOwner(PlayerID? player)
        {
            _owner = player;
            ulong idValue = CompactIdentityState.OwnerId(player);
            byte flags = CompactIdentityState.OwnerFlags(player);
            if (idValue != ownerIdValue || flags != ownerFlags)
                SimulationSkipEpoch.value++;
            ownerIdValue = idValue;
            ownerFlags = flags;
        }

        private History<PredictedIdentityState> _metadataVerified;

        private History<PredictedIdentityState> metadataVerified
            => _metadataVerified ??= predictionManager.GetVerifiedHistory<PredictedIdentityState>(id, out _);

        internal void RefreshMetadataLedger(ulong tick, in PredictedIdentityState metadata)
        {
            var store = metadataVerified;
            if (store.Count > 0 && store.MostRecentTick >= tick)
                return;

            StoreVerifiedMetadata(tick, in metadata);
        }

        internal void StoreVerifiedMetadata(ulong serverTick, in PredictedIdentityState metadata)
        {
            var store = metadataVerified;
            store.PruneByTickWindow(serverTick);

            if (store.TryReadLatest(serverTick, out var latest))
            {
                var current = metadata;
                if (Packer.AreEqualRef(ref latest, ref current))
                    return;
            }

            store.Write(serverTick, metadata);
        }

        internal bool WritePredictionMetadata(BitPacker packer, ulong baselineTick, in PredictedIdentityState metadata)
        {
            RefreshMetadataLedger(predictionManager.localTick, in metadata);
            var store = metadataVerified;

            if (baselineTick > 0 && store.MostRecentTick <= baselineTick)
            {
                Packer<bool>.Write(packer, false);
                return false;
            }

            if (!store.ReadOrPrevious(baselineTick, out var baseline))
                baseline = default;

            var current = metadata;
            if (baselineTick > 0 && Packer.AreEqualRef(ref baseline, ref current))
            {
                Packer<bool>.Write(packer, false);
                return false;
            }

            Packer<bool>.Write(packer, true);
            DeltaPacker<PredictedIdentityState>.Write(packer, baseline, metadata);
            return true;
        }

        internal bool TryGetPredictionMetadataBaseline(
            ulong baselineTick,
            out PredictedIdentityState metadata)
        {
            return metadataVerified.ReadOrPrevious(baselineTick, out metadata);
        }

        internal bool HasPredictionMetadataBaseline(ulong baselineTick)
            => metadataVerified.HasAtOrBefore(baselineTick);

        internal void ReadPredictionMetadata(BitPacker packer, ulong baselineTick, ulong serverTick, ref PredictedIdentityState metadata)
        {
            bool changed = Packer<bool>.Read(packer);

            if (!metadataVerified.ReadOrPrevious(baselineTick, out var baseline))
                baseline = default;

            if (changed)
                DeltaPacker<PredictedIdentityState>.Read(packer, baseline, ref metadata);
            else metadata = baseline;

            StoreVerifiedMetadata(serverTick, in metadata);
        }

        internal void TriggerOnRemovedFromPool()
        {
            OnRemovedFromPool();
        }

        protected virtual void OnRemovedFromPool() {}

        protected virtual void OnAddedToPool() {}

        protected virtual void LateAwake() {}

        protected virtual void Destroyed() {}

        private bool _destroyedFired;

        internal void TriggerDestroyedEvent()
        {
            if (_destroyedFired)
                return;

            _destroyedFired = true;
            // Destroyed is user code, and it runs while a world tears down. One identity throwing must not stop
            // the rest from being unregistered: a world left half torn down cannot take the next one.
            try
            {
                Destroyed();
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
            TriggerModuleDestroyedEvents();
        }

        public bool isServer { get; private set; }

        public SceneID sceneId { get; private set; }

        internal virtual void Setup(NetworkManager manager, PredictionManager world, PredictedComponentID id, PlayerID? owner)
        {
            isServer = manager.isServer;
            this.id = id;
            _destroyedFired = false;
            _poolPrewarmed = true;
            predictionManager = world;
            SimulationSkipEpoch.value++;
            sceneId = world.sceneId;
            _metadataVerified = null;
            _moduleSetVerified = null;
            SetOwner(owner, false);
            PreparePredictionPolicyForSetup(ResolvePredictionPolicyForSetup());

            if (!isFreshSpawn)
            {
                if (preservesStateOnSetup && UsesSoftCorrectionTimeline())
                    ModuleSetup(world);
                else ResetModulesForReuse(world);
                return;
            }

            isFreshSpawn = false;

            BeginInitialModuleSetup();
            try
            {
                ModuleSetup(world);
                LateAwake();
            }
            finally
            {
                EndInitialModuleSetup();
            }
        }

        protected virtual void OnDestroy()
        {
            LeaveRelayedRollback();
            DisposeUploadedInputBits();
            TriggerDestroyedEvent();
            TearDownAllModules();

            if (predictionManager)
            {
                if (predictionManager.hierarchy && gameObject.scene.isLoaded && IsLastLiveIdentityOnGameObject())
                    predictionManager.hierarchy.NotifyPieceDestroyed(gameObject);

                predictionManager.UnregisterInstance(this);
            }
        }

        private bool IsLastLiveIdentityOnGameObject()
        {
            var identities = ListPool<PredictedIdentity>.Instantiate();
            gameObject.GetComponents(identities);

            bool last = true;

            for (var i = 0; i < identities.Count; i++)
            {
                if (identities[i] && !ReferenceEquals(identities[i], this))
                {
                    last = false;
                    break;
                }
            }

            ListPool<PredictedIdentity>.Destroy(identities);
            return last;
        }

        public bool isOwner => IsOwner();

        /// <summary>
        /// The precise prediction tick the controlling player was presenting when it produced the
        /// input for the tick being simulated. Pass it to <see cref="PredictionManager.lagCompensation"/>
        /// queries to hit-test the world as that player saw it. Server-controlled identities return
        /// the tick being simulated. Only meaningful inside Simulate.
        /// </summary>
        public double lagCompensationTick => predictionManager
            ? predictionManager.GetLagCompensationTick(owner, predictionManager.localTickInContext)
            : 0d;

        public bool isController
        {
            get
            {
                var manager = predictionManager;
                if (manager is not null && manager.hasStableLocalPlayer)
                    return IsOwnerById(manager.stableLocalPlayerId, manager.cachedIsServer);

                if (!predictionManager)
                    return false;

                var player = predictionManager.isSpawned ? predictionManager.localPlayer ?? default : default;
                return IsOwner(player, predictionManager.cachedIsServer);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool IsOwner()
        {
            var manager = predictionManager;
            if (manager is not null && manager.hasStableLocalPlayer)
                return ownerFlags != 0 && ownerIdValue == manager.stableLocalPlayerId;
            return IsOwnerUncached(manager);
        }

        private bool IsOwnerUncached(PredictionManager manager)
        {
            if (!manager || !manager.isSpawned)
                return false;
            // Lifted equality on two nullable ids, without copying through the nullable wrappers.
            var local = manager.localPlayer;
            if (local.HasValue)
                manager.KeepStableLocalPlayer(local.GetValueOrDefault());
            if (_owner.HasValue != local.HasValue)
                return false;
            return !_owner.HasValue || _owner.GetValueOrDefault().id.value == local.GetValueOrDefault().id.value;
        }

        // PlayerID equality compares ids only, so these compare the mirrored owner id.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool IsOwner(PlayerID player)
        {
            return ownerFlags != 0 && ownerIdValue == player.id.value;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool IsOwner(PlayerID? player)
        {
            return player.HasValue ? IsOwner(player.GetValueOrDefault()) : ownerFlags == 0;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool IsOwner(PlayerID player, bool asServer)
        {
            return IsOwnerById(player.id.value, asServer);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool IsOwnerById(ulong playerId, bool asServer)
        {
            if (ownerFlags == 0)
                return asServer;
            // Bots are driven by the server.
            if ((ownerFlags & 2) != 0)
                return asServer;
            return ownerIdValue == playerId;
        }

        internal abstract void SimulateTick(ulong tick, float delta);

        internal abstract void LateSimulateTick(float delta);

        public virtual void PostSimulate() {}

        internal abstract void PrepareInput(bool isServer, bool isLocal, ulong tick, bool extrapolate);

        internal abstract void SaveStateInHistory(ulong tick);

        internal ulong GetAcceptedHistoryRetentionFloor(ulong tick)
        {
            ulong floor = predictionManager?.acceptedHistoryBaselineFloor ?? 0;
            // A quarantined component can retain an older verified view than its peers.
            var verified = lastVerifiedTick;
            return floor > 0 && verified.HasValue
                ? Math.Min(Math.Min(floor, verified.GetValueOrDefault()), tick) : 0;
        }

        internal ulong GetAcceptedVerifiedHistoryRetentionFloor(ulong tick)
            => predictionManager && predictionManager.isClient && !predictionManager.isServer
                ? GetAcceptedHistoryRetentionFloor(tick) : 0;

        internal abstract void Rollback(ulong tick);

        public abstract void UpdateRollbackInterpolationState(float delta, bool accumulateError);

        public abstract void ResetInterpolation();

        private PlayerID? _lastOwner;

        public virtual bool isDeterministic => false;

        /// <summary>
        /// Called once when owner changes
        /// This is meant to be used for view/visuals only and not part of the simulation
        /// </summary>
        public virtual void OnViewOwnerChanged(PlayerID? oldOwner, PlayerID? newOwner) { }

        internal virtual void UpdateView(float deltaTime)
        {
            if (owner != _lastOwner)
            {
                OnViewOwnerChanged(_lastOwner, owner);
                _lastOwner = owner;
            }
        }

        internal virtual void LateUpdateView(float deltaTime) { }

        internal abstract void GetLatestUnityState();

        internal abstract void WriteFirstState(ulong tick, BitPacker packer);

        internal abstract bool WriteCurrentState(PlayerID receiver, BitPacker packer, ulong baselineTick);

        internal abstract void ReadFirstState(ulong tick, BitPacker packer, ulong serverTick);

        internal virtual void ReadFirstStateSoft(ulong tick, BitPacker packer, ulong serverTick)
            => ReadFirstState(tick, packer, serverTick);

        internal virtual bool skipsVerifiedRelayPhysicsStep => false;

        internal virtual void AlignRelayedViewForFirstVerification(ulong stateTick) { }

        internal abstract void ReadState(ulong tick, BitPacker packer, ulong baselineTick, ulong serverTick);

        internal virtual bool HasUnchangedStateBaseline(ulong baselineTick) => false;

        internal virtual bool TryGetFirstVerifiedTick(out ulong tick)
        {
            if (_metadataVerified != null && _metadataVerified.Count > 0)
            {
                tick = _metadataVerified.OldestTick;
                return true;
            }
            tick = 0;
            return false;
        }

        internal virtual void ReadUnchangedState(
            ulong tick,
            ulong baselineTick,
            ulong serverTick)
        {
            throw new InvalidOperationException(
                $"{GetType().Name} does not support unchanged-state carry-forward.");
        }

        internal abstract void QueueInput(BitPacker packer, PlayerID sender);

        internal void RecordUploadedInputBits(BitPacker packer, int origin)
        {
            // This identity retains one input, not a whole packet. Keep its storage out
            // of the shared scratch pool, whose buffers can be much larger than the input.
            _uploadedInputBits ??= new BitPacker(((packer.positionInBits - origin + 7) >> 3) + 8);
            _uploadedInputBits.ResetPositionAndMode(false);
            _uploadedInputBits.WriteBitDataWithoutConsumingIt(new BitData(packer, origin, packer.positionInBits - origin));
            _uploadedInputPending = true;
        }

        internal void ConsumeUploadedInputBits(ulong tick, bool used, bool verbatim = false)
        {
            _hasUploadedInputBits = used && _uploadedInputPending;
            _uploadedInputVerbatim = verbatim && _hasUploadedInputBits;
            _uploadedInputTick = tick;
            _uploadedInputPending = false;
        }

        internal bool TryWriteVerbatimUploadedInput(ulong tick, BitPacker packer)
        {
            if (!_uploadedInputVerbatim || _uploadedInputTick != tick)
                return false;
            packer.WriteBitDataWithoutConsumingIt(new BitData(_uploadedInputBits, 0, _uploadedInputBits.positionInBits));
            return true;
        }

        internal bool TryGetUploadedInputBits(ulong tick, out BitData bits)
        {
            bits = default;
            if (!_hasUploadedInputBits || _uploadedInputTick != tick)
                return false;
            bits = new BitData(_uploadedInputBits, 0, _uploadedInputBits.positionInBits);
            return true;
        }

        private void DisposeUploadedInputBits()
        {
            _uploadedInputBits = null;
            _uploadedInputPending = false;
            _hasUploadedInputBits = false;
            _uploadedInputVerbatim = false;
        }

        public GameObject GetRoot()
        {
            var current = transform;

            while (current.parent != null)
            {
                if (current.parent.GetComponent<PredictedIdentity>() == null)
                    break;

                current = current.parent;
            }

            return current.gameObject;
        }

        internal void TriggerOnPooledEvent()
        {
            ReleasePredictionStateForPool();
            OnAddedToPool();
        }

        private bool _poolPrewarmed;

        internal void PrewarmForPool(PredictionManager world)
        {
            if (_poolPrewarmed)
                return;

            _poolPrewarmed = true;
            PrewarmPredictionState(world);
        }

        internal virtual void PrewarmPredictionState(PredictionManager world) { }

        /// <summary>
        /// Host migration: the world this identity lives in became the server. The current state is kept as the
        /// authoritative state; only the role-dependent setup (histories, verified stores, client-only policy
        /// side effects) switches over.
        /// </summary>
        internal virtual void PromoteToServer(PredictionManager world)
        {
            isServer = true;
            LeaveRelayedRollback();
            _metadataVerified = null;
            _moduleSetVerified = null;
            _simulateSoftCorrectionDuringReplay = false;
            _skipReplaySpawnInitialization = false;
            PromoteModulesToServer();
        }

        internal virtual void ReleasePredictionStateForPool()
        {
            LeaveRelayedRollback();
            _metadataVerified = null;
            _moduleSetVerified = null;
            ReleaseModuleStateForPool();
        }

        public abstract void WriteFirstInput(ulong localTick, BitPacker packer);

        public abstract void ReadFirstInput(ulong localTick, BitPacker packer);

        internal abstract void ClearFuture(ulong stateTick);

        internal virtual bool HasInputAt(ulong tick) => false;

        internal DesyncPolicy resolvedDesyncPolicy = DesyncPolicy.Ignore;

        internal virtual bool TryGetDeterministicStateHash(ulong tick, out ushort hash)
        {
            hash = 0;
            return false;
        }

        internal virtual string GetDeterministicStateString(ulong tick) => null;
    }
}
