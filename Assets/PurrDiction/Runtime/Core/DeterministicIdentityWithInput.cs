using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Prediction.Profiler;
using PurrNet.Utils;
using UnityEngine;

namespace PurrNet.Prediction
{
    public abstract class DeterministicIdentity<INPUT, STATE> : DeterministicIdentity<STATE>
        where STATE : struct, IPredictedData<STATE>
        where INPUT : struct, IPredictedData
    {
        [Header("Predicted Input")]
        [SerializeField] protected float _repeatInputFactor = 0.8f;
        [SerializeField] protected bool _extrapolateInput = true;

        public override bool hasInput => true;

        private History<INPUT> _inputHistory;

        public ref INPUT currentInput => ref _currentInput;
        private INPUT _currentInput;

        public override string ToString()
        {
            return $"State:\n{fullPredictedState.state}";
        }

        public override string GetExtraString()
        {
            return $"Input:\n{_lastInput}";
        }

        protected virtual void GetFinalInput(ref INPUT input) {}

        protected virtual void UpdateInput(ref INPUT input) { }

        private INPUT? _lastInput;
        // First tick this identity prepared its own input since it last changed owner; inputs before it
        // belong to a previous owner, which the server does not extrapolate from.
        private ulong? _firstOwnInputTick;
        private INPUT _nextInput;

        internal override void Setup(NetworkManager manager, PredictionManager world, PredictedComponentID id, PlayerID? owner)
        {
            base.Setup(manager, world, id, owner);

            EnsureInputHistory(world);
            DisposeInputStorage();
        }

        internal override void PrewarmPredictionState(PredictionManager world)
        {
            base.PrewarmPredictionState(world);
            EnsureInputHistory(world);
        }

        private void EnsureInputHistory(PredictionManager world)
        {
            if (_inputHistory != null && _inputHistory.Capacity == world.tickRate * 5)
                return;

            _inputHistory?.Clear();
            _inputHistory = new History<INPUT>(world.tickRate * 5);
        }

        internal override void ReleasePredictionStateForPool()
        {
            base.ReleasePredictionStateForPool();
            DisposeInputStorage();
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            DisposeInputStorage();
        }

        private void DisposeInputStorage()
        {
            _inputHistory?.Clear();
            _currentInput.Dispose();
            _currentInput = default;
            _nextInput.Dispose();
            _nextInput = default;
            _lastInput?.Dispose();
            _lastInput = null;
            _firstOwnInputTick = null;
            if (_queuedInput.HasValue)
            {
                var queuedInput = _queuedInput.Value;
                queuedInput.Dispose();
                _queuedInput = null;
            }
        }

        internal override void DropPreviousOwnerInput()
        {
            _lastInput?.Dispose();
            _lastInput = null;
            _firstOwnInputTick = null;
            if (_queuedInput.HasValue)
            {
                var queuedInput = _queuedInput.Value;
                queuedInput.Dispose();
                _queuedInput = null;
            }
        }

        internal override void SimulateTick(ulong tick, float delta)
        {
            using (simulateMarker.Auto())
            {
                var sdelta = sfloat.FromFloat(delta);

                if (!fullPredictedState.prediction.wasOnSimulationStartCalled)
                {
                    SimulationStart();
                    fullPredictedState.prediction.wasOnSimulationStartCalled = true;
                }

                PreSimulate(_currentInput, ref fullPredictedState.state, sdelta);
            }
        }

        internal override void OnPrepareSimulationInputs(ulong tick, float delta)
        {
            _currentInput.Dispose();
            _currentInput = GetInputForTick(tick, delta);
        }

        private INPUT GetInputForTick(ulong tick, float delta)
        {
            if (IsOwner())
            {
                return _inputHistory.TryGet(tick, out var input) ? PurrCopy<INPUT>.Copy(input) : GetMissingOwnInput(tick);
            }

            switch (_extrapolateInput)
            {
                case true when _inputHistory.TryGetClosest(tick, out var extrainput, out var distanceInTicks):
                    uint maxInputs = (uint)Mathf.CeilToInt(_repeatInputFactor * 10 / (delta * 60));
                    if (distanceInTicks > maxInputs)
                    {
                        return GetDefaultInput();
                    }
                    var copy = PurrCopy<INPUT>.Copy(extrainput);
                    if (distanceInTicks > 0)
                        ModifyExtrapolatedInput(ref copy);
                    return copy;
                case false when _inputHistory.TryGet(tick, out var input):
                    return PurrCopy<INPUT>.Copy(input);
                default: return GetDefaultInput();
            }
        }

        // A client that moves its lead ahead skips ticks, so it never prepared or sent input for them. The
        // server extrapolates those from the last input it received, so the owner predicts them the same way.
        private INPUT GetMissingOwnInput(ulong tick)
        {
            var manager = predictionManager;
            if (!manager || !manager.extrapolateMissingInputs || !_firstOwnInputTick.HasValue ||
                tick < _firstOwnInputTick.Value || !_inputHistory.ReadOrPrevious(tick, out var previous))
                return GetDefaultInput();

            var copy = PurrCopy<INPUT>.Copy(previous);
            ModifyExtrapolatedInput(ref copy);
            return copy;
        }

        protected virtual void LateSimulate(INPUT input, ref STATE state, sfloat delta) {}

        internal override void LateSimulateTick(float delta)
        {
            LateSimulate(_currentInput, ref fullPredictedState.state, sfloat.FromFloat(delta));
        }

        /// <summary>
        /// Modify the extrapolated input before it is used to simulate the state.
        /// </summary>
        protected virtual void ModifyExtrapolatedInput(ref INPUT input) { }

        private static readonly System.Collections.Generic.Dictionary<System.Type, bool> s_sanitizers = new ();
        private int _sanitizerState;

        private bool sanitizesInput
        {
            get
            {
                if (_sanitizerState == 0)
                    _sanitizerState = ResolveSanitizer(GetType()) ? 1 : -1;
                return _sanitizerState > 0;
            }
        }

        private static bool ResolveSanitizer(System.Type type)
        {
            if (s_sanitizers.TryGetValue(type, out bool sanitizes))
                return sanitizes;
            var method = type.GetMethod(nameof(SanitizeInput),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                null, new[] { typeof(INPUT).MakeByRefType() }, null);
            sanitizes = method == null || method.DeclaringType != typeof(DeterministicIdentity<INPUT, STATE>);
            s_sanitizers[type] = sanitizes;
            return sanitizes;
        }

        internal override void PrepareInput(bool isServer, bool isLocal, ulong tick, bool extrapolate)
        {
            if (isLocal)
            {
                GetFinalInput(ref _nextInput);
                SanitizeInput(ref _nextInput);
                _lastInput?.Dispose();
                _lastInput = _nextInput;
                _firstOwnInputTick ??= tick;
                _inputHistory.Write(tick, Packer.Copy(_nextInput));
                _nextInput = GetDefaultInput();
                ConsumeUploadedInputBits(tick, false);
            }
            else if (isServer)
            {
                ConsumeUploadedInputBits(tick, _queuedInput != null,
                    _queuedInput != null && !sanitizesInput);
                if (_queuedInput == null)
                {
                    _inputHistory.Write(tick, GetMissingServerInput(extrapolate));
                    return;
                }

                var input = _queuedInput.Value;
                SanitizeInput(ref input);
                _lastInput?.Dispose();
                _lastInput = input;
                _inputHistory.Write(tick, Packer.Copy(input));
                _queuedInput = null;
            }
        }

        // A tick the owner sent no input for is extrapolated from the last received input, the same way
        // clients extrapolate remote players, so one-shot inputs reset in ModifyExtrapolatedInput do not repeat.
        // _lastInput keeps the received input, so the modification is applied once rather than compounding.
        private INPUT GetMissingServerInput(bool extrapolate)
        {
            if (!extrapolate)
            {
                _lastInput?.Dispose();
                _lastInput = null;
            }

            if (!_lastInput.HasValue)
                return GetDefaultInput();

            var input = Packer.Copy(_lastInput.Value);
            ModifyExtrapolatedInput(ref input);
            return input;
        }

        protected virtual void Update()
        {
            if(isController)
                UpdateInput(ref _nextInput);
        }

        protected virtual INPUT GetDefaultInput() => default;

        private void PreSimulate(INPUT input, ref STATE state, sfloat delta)
        {
            Simulate(input, ref state, delta);
        }

        protected abstract void Simulate(INPUT input, ref STATE state, sfloat delta);

        protected override void Simulate(ref STATE state, sfloat delta)
        {
            throw new System.NotImplementedException();
        }

        internal override bool HasInputAt(ulong tick)
        {
            return _inputHistory != null && _inputHistory.Contains(tick);
        }

        public override void WriteFirstInput(ulong localTick, BitPacker packer)
        {
            int pos = packer.positionInBits;
            if (_inputHistory.TryGet(localTick, out var savedInput))
            {
                Packer<bool>.Write(packer, true);
                Packer<INPUT>.Write(packer, savedInput);
            }
            else
            {
                Packer<bool>.Write(packer, false);
            }
            TickBandwidthProfiler.OnWroteInput(myType, packer.positionInBits - pos, this);
        }

        public override void ReadFirstInput(ulong localTick, BitPacker packer)
        {
            var pos = packer.positionInBits;
            if (Packer<bool>.Read(packer))
            {
                var input = Packer<INPUT>.Read(packer);
                _inputHistory.Write(localTick, input);
            }
            else _inputHistory.Remove(localTick);

            TickBandwidthProfiler.OnReadInput(myType, packer.positionInBits - pos, this);
        }

        private INPUT? _queuedInput;

        /// <summary>
        /// Sanitize the input before using it.
        /// Use this to clamp values or prevent invalid input.
        /// </summary>
        protected virtual void SanitizeInput(ref INPUT input) { }

        internal override void QueueInput(BitPacker packer, PlayerID sender)
        {
            int pos = packer.positionInBits;
            if (Packer<bool>.Read(packer))
            {
                INPUT input = default;
                Packer<INPUT>.Read(packer, ref input);

                var sanitizedInput = input;
                SanitizeInput(ref sanitizedInput);

                if (_queuedInput.HasValue)
                {
                    var queuedInput = _queuedInput.Value;
                    queuedInput.Dispose();
                }

                _queuedInput = sanitizedInput;
            }
            RecordUploadedInputBits(packer, pos);
            TickBandwidthProfiler.OnReadInput(myType, packer.positionInBits - pos, this);
        }
    }
}
