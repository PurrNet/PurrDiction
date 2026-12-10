using System;
using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Utils;

namespace PurrNet.Prediction
{
    public readonly struct ModuleDeltaKey<T> : IStableHashable
    {
        private readonly PredictedComponentID id;
        private readonly int moduleIndex;

        public ModuleDeltaKey(PredictedComponentID id, int moduleIndex)
        {
            this.id = id;
            this.moduleIndex = moduleIndex;
        }

        public uint GetStableHash()
        {
            return Hasher<T>.stableHash ^ id.componentId.value ^ id.objectId.instanceId.value ^ (uint)moduleIndex;
        }
    }

    public abstract class PredictedModule
    {
        public PredictedIdentity identity { get; private set; }
        [Obsolete("Use predictionManager instead. This was a bad naming convention on me - Bobsi")]
        public PredictionManager manager => predictionManager;
#pragma warning disable CS0618 // Type or member is obsolete
        public PredictionManager predictionManager { get; private set; }
#pragma warning restore CS0618 // Type or member is obsolete

        /// <summary>
        /// The index of this module within the parent identity's module list.
        /// Used for network identification.
        /// </summary>
        public int moduleIndex { get; internal set; }

        // Static modules and modules reconstructed from authoritative topology use tick zero.
        internal ulong registeredAtTick { get; set; }

        internal readonly uint typeHash;

        public PredictedModule(PredictedIdentity identity)
        {
            this.identity = identity;
            this.predictionManager = identity.predictionManager;
            this.typeHash = Hasher.PrepareType(GetType());

            identity.RegisterModule(this);

            InitializeLifecycle();
        }

        private void InitializeLifecycle()
        {
            OnCoreInitialize();
            OnInitialize();
        }

        internal virtual void OnCoreInitialize() { }

        /// <summary>
        /// Called immediately after the module is constructed and registered.
        /// Use this for initialization logic that requires the identity or manager to be set.
        /// </summary>
        protected virtual void OnInitialize() { }

        internal void SetupInternal(PredictedIdentity parent, PredictionManager world) => Setup(parent, world);

        /// <summary>
        /// Called when the parent Identity is being set up by the PredictionManager.
        /// </summary>
        protected virtual void Setup(PredictedIdentity parent, PredictionManager world) { }

        internal void SimulateInternal(ulong tick, float delta) => Simulate(tick, delta);

        /// <summary>
        /// Executes the main simulation logic for this module for a specific tick.
        /// This happens during the fixed time step.
        /// </summary>
        /// <param name="tick">The current tick being simulated.</param>
        /// <param name="delta">The fixed time delta for this tick.</param>
        protected virtual void Simulate(ulong tick, float delta) { }
        internal void LateSimulateInternal(float delta) => LateSimulate(delta);

        /// <summary>
        /// Executed after the main simulation and physics pass.
        /// Use this for logic that reacts to the results of the physics step.
        /// </summary>
        protected virtual void LateSimulate(float delta) { }
        internal void RollbackInternal(ulong tick) => Rollback(tick);

        /// <summary>
        /// Restores the module's state to what it was at the specified tick.
        /// Used during prediction rollback to correct mispredictions.
        /// </summary>
        protected abstract void Rollback(ulong tick);
        internal void SaveStateInternal(ulong tick) => SaveState(tick);

        /// <summary>
        /// Saves the current state of the module into history for the specified tick.
        /// </summary>
        protected abstract void SaveState(ulong tick);
        internal bool WriteStateInternal(PlayerID receiver, BitPacker packer, ulong baselineTick) => WriteState(receiver, packer, baselineTick);
        internal bool HasUnchangedStateBaselineInternal(ulong baselineTick)
            => HasUnchangedStateBaseline(baselineTick);
        internal void ReadUnchangedStateInternal(ulong tick, ulong baselineTick, ulong serverTick)
            => ReadUnchangedState(tick, baselineTick, serverTick);

        /// <summary>
        /// Serializes the current state of the module as a delta against the shared baseline tick.
        /// Must be a pure function of the baseline and current state: ReadState must reconstruct
        /// the exact state from the written bits and the same baseline. Records whose state
        /// matches the receiver's acknowledged baseline may be omitted from the frame entirely,
        /// in which case the receiver carries the baseline forward without invoking ReadState.
        /// </summary>
        /// <returns>True if any data was written (i.e., state changed), otherwise False.</returns>
        protected abstract bool WriteState(PlayerID receiver, BitPacker packer, ulong baselineTick);
        internal void ReadStateInternal(ulong tick, BitPacker packer, ulong baselineTick, ulong serverTick) => ReadState(tick, packer, baselineTick, serverTick);

        /// <summary>
        /// Deserializes incoming network data and applies it to the module's state.
        /// </summary>
        protected abstract void ReadState(ulong tick, BitPacker packer, ulong baselineTick, ulong serverTick);

        protected virtual bool HasUnchangedStateBaseline(ulong baselineTick) => false;

        protected virtual void ReadUnchangedState(ulong tick, ulong baselineTick, ulong serverTick)
        {
            throw new InvalidOperationException(
                $"{GetType().Name} does not support unchanged-state carry-forward.");
        }

        internal void WriteFirstStateInternal(ulong tick, BitPacker packer) => WriteFirstState(tick, packer);

        /// <summary>
        /// Writes the full initial state of the module for a new observer.
        /// Unlike WriteState, this does not use delta compression.
        /// </summary>
        protected abstract void WriteFirstState(ulong tick, BitPacker packer);
        internal void ReadFirstStateInternal(ulong tick, BitPacker packer, ulong serverTick) => ReadFirstState(tick, packer, serverTick);

        internal virtual void ReadFirstStateSoftInternal(ulong tick, BitPacker packer, ulong serverTick)
            => ReadFirstState(tick, packer, serverTick);

        /// <summary>
        /// Reads the full initial state of the module.
        /// </summary>
        protected abstract void ReadFirstState(ulong tick, BitPacker packer, ulong serverTick);
        internal void ClearFutureInternal(ulong tick) => ClearFuture(tick);

        /// <summary>
        /// Clears any history or state recorded after the specified tick.
        /// </summary>
        protected abstract void ClearFuture(ulong tick);
        internal void UpdateViewInternal(float delta) => UpdateView(delta);

        internal void LateUpdateViewInternal(float delta) => LateUpdateView(delta);

        /// <summary>
        /// Called every frame (Update or LateUpdate) to handle visual interpolation or rendering logic.
        /// </summary>
        /// <param name="delta">Time since last frame.</param>
        protected virtual void UpdateView(float delta) { }
        /// <summary>
        /// Called every frame during LateUpdate to handle visual interpolation or rendering logic.
        /// </summary>
        /// <param name="delta">Time since last frame.</param>
        protected virtual void LateUpdateView(float delta) { }
        internal void UpdateInterpolationInternal(float delta, bool accumulateError) => UpdateInterpolation(delta, accumulateError);

        /// <summary>
        /// Updates the interpolation state used for smooth visual rollback.
        /// </summary>
        /// <param name="accumulateError">If true, the difference between predicted and actual state is added to an error accumulator for smoothing.</param>
        protected virtual void UpdateInterpolation(float delta, bool accumulateError) { }
        internal void ResetInterpolationInternal() => ResetInterpolation();

        /// <summary>
        /// Snaps the visual state to the authoritative state, bypassing interpolation.
        /// Typically called on teleport or spawn.
        /// </summary>
        protected virtual void ResetInterpolation() { }

        /// <summary>
        /// Removes this module from its parent identity.
        /// Only valid for modules registered during simulation.
        /// Modules created before the first simulation tick are not removable.
        /// </summary>
        public void Dispose()
        {
            if (identity != null)
                identity.RemoveModuleInternal(this);
        }

        internal void PromoteToServerInternal() => PromoteToServer();

        /// <summary>Host migration: drop client-only verified-store bindings; the current state is kept.</summary>
        internal virtual void PromoteToServer() { }

        internal void OnRemovedInternal()
        {
            OnDisposed();
            onDisposed?.Invoke();
        }

        internal void ReleaseStateForPoolInternal()
        {
            ReleaseStateForPool();
        }

        internal void TriggerDestroyedEvent()
        {
            Destroyed();
        }

        /// <summary>
        /// Invoked when the module is removed from its identity.
        /// Use this to drop any external references to the module.
        /// </summary>
        public event Action onDisposed;

        /// <summary>
        /// Called when the module is being removed from the identity.
        /// Override to release any owned resources.
        /// </summary>
        protected virtual void OnDisposed() { }

        /// <summary>
        /// Called when the owning identity is parked in a prefab pool but the module instance is kept for reuse.
        /// </summary>
        protected virtual void ReleaseStateForPool() { }

        /// <summary>
        /// Invoked when the owning identity is being despawned and cleaned up.
        /// Allows for any necessary teardown or resource release to be handled.
        /// </summary>
        protected virtual void Destroyed() { }
    }
}
