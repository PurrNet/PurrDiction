using System;
using PurrNet.Packing;
using PurrNet.Utils;
using UnityEngine;

namespace PurrNet.Prediction
{
    [Flags]
    public enum PhysicsEventMask
    {
        None = 0,
        CollisionEnter = 1 << 0,
        CollisionExit = 1 << 1,
        CollisionStay = 1 << 2,
        TriggerEnter = 1 << 3,
        TriggerExit = 1 << 4,
        TriggerStay = 1 << 5,
        ControllerColliderHit = 1 << 6
    }

    public enum FloatAccuracy
    {
        Purrfect = 0,
        Medium = 1,
        Low = 2
    }

    public delegate void OnCollisionDelegate(GameObject other, PhysicsCollision physicsEvent);
    public delegate void OnTriggerDelegate(GameObject other);
    public delegate void OnControllerColliderHitDelegate(GameObject other, PhysicsControllerHit physicsEvent);

#if UNITY_PHYSICS_3D
    [RequireComponent(typeof(Rigidbody))]
#endif
    [RequireComponent(typeof(PredictedTransform))]
    [AddComponentMenu("PurrDiction/Unity Rigidbody/Predicted Rigidbody")]
    public class PredictedRigidbody : PredictedIdentity<UnityRigidbodyState>, IPredictedPhysicsCallbacks
    {
        [Tooltip("Fraction of the remaining velocity error corrected per second when using SoftCorrection.")]
        [SerializeField, Min(0f)] private float _softVelocityCorrectionRate = 8f;

#if UNITY_PHYSICS_3D
        [SerializeField, PurrLock] private Rigidbody _rigidbody;
        [SerializeField, PurrLock] private FloatAccuracy _floatAccuracy = FloatAccuracy.Medium;
        // Stay events fire once per touching pair per physics step and are opt-in; see eventMask.
        [SerializeField, PurrLock] private PhysicsEventMask _eventMask = DEFAULT_EVENT_MASK;
        [SerializeField] private bool _ignoreTriggerOnTrigger;

        public const PhysicsEventMask DEFAULT_EVENT_MASK =
            PhysicsEventMask.CollisionEnter | PhysicsEventMask.CollisionExit |
            PhysicsEventMask.TriggerEnter | PhysicsEventMask.TriggerExit;

        public new Rigidbody rigidbody => _rigidbody;

        public Rigidbody rb => _rigidbody;

        [Obsolete("Use onPredictedCollisionEnter. It also carries the other object's PredictedComponentID and, on Exit, still fires after the other object was deleted.")]
        public event OnCollisionDelegate onCollisionEnter;
        [Obsolete("Use onPredictedCollisionExit. It also carries the other object's PredictedComponentID and, on Exit, still fires after the other object was deleted.")]
        public event OnCollisionDelegate onCollisionExit;
        [Obsolete("Use onPredictedCollisionStay. It also carries the other object's PredictedComponentID and, on Exit, still fires after the other object was deleted.")]
        public event OnCollisionDelegate onCollisionStay;

        [Obsolete("Use onPredictedTriggerEnter. It also carries the other object's PredictedComponentID and, on Exit, still fires after the other object was deleted.")]
        public event OnTriggerDelegate onTriggerEnter;
        [Obsolete("Use onPredictedTriggerExit. It also carries the other object's PredictedComponentID and, on Exit, still fires after the other object was deleted.")]
        public event OnTriggerDelegate onTriggerExit;
        [Obsolete("Use onPredictedTriggerStay. It also carries the other object's PredictedComponentID and, on Exit, still fires after the other object was deleted.")]
        public event OnTriggerDelegate onTriggerStay;

        public event OnPredictedCollisionDelegate onPredictedCollisionEnter;
        public event OnPredictedCollisionDelegate onPredictedCollisionExit;
        public event OnPredictedCollisionDelegate onPredictedCollisionStay;

        public event OnPredictedTriggerDelegate onPredictedTriggerEnter;
        public event OnPredictedTriggerDelegate onPredictedTriggerExit;
        public event OnPredictedTriggerDelegate onPredictedTriggerStay;

        public Vector3 position
        {
            get => _rigidbody.position;
            set => _rigidbody.position = value;
        }

        public Quaternion rotation
        {
            get => _rigidbody.rotation;
            set => _rigidbody.rotation = value;
        }

        public Vector3 linearVelocity
        {
            get
            {
                if (_holdsLinearVelocity)
                {
                    if (BodyIsInactive())
                        return _heldLinearVelocity;
                    ApplyHeldVelocity();
                }

                return bodyLinearVelocity;
            }
            set
            {
                if (_rigidbody.isKinematic)
                    return;

                _holdsLinearVelocity = BodyIsInactive();
                _heldLinearVelocity = value;
                bodyLinearVelocity = value;
            }
        }

        private Vector3 bodyLinearVelocity
        {
#if UNITY_6000_0_OR_NEWER
            get => _rigidbody.linearVelocity;
            set => _rigidbody.linearVelocity = value;
#else
            get => _rigidbody.velocity;
            set => _rigidbody.velocity = value;
#endif
        }

        public Vector3 velocity
        {
            get => linearVelocity;
            set => linearVelocity = value;
        }

        public Vector3 angularVelocity
        {
            get
            {
                if (_holdsAngularVelocity)
                {
                    if (BodyIsInactive())
                        return _heldAngularVelocity;
                    ApplyHeldVelocity();
                }

                return _rigidbody.angularVelocity;
            }
            set
            {
                if (_rigidbody.isKinematic)
                    return;

                _holdsAngularVelocity = BodyIsInactive();
                _heldAngularVelocity = value;
                _rigidbody.angularVelocity = value;
            }
        }

        // Newer Unity versions drop a velocity written to a deactivated body, and give the body back the
        // velocity it was deactivated with once it is enabled again. A pooled spawn is set up while it is
        // still inactive, so a velocity written then is held here and applied when the body is enabled.
        private bool _bodyEnabled;
        private bool _holdsLinearVelocity;
        private bool _holdsAngularVelocity;
        private Vector3 _heldLinearVelocity;
        private Vector3 _heldAngularVelocity;

        private bool BodyIsInactive() => !_bodyEnabled && !_rigidbody.gameObject.activeInHierarchy;

        private void ApplyHeldVelocity()
        {
            bool linear = _holdsLinearVelocity;
            bool angular = _holdsAngularVelocity;
            _holdsLinearVelocity = false;
            _holdsAngularVelocity = false;

            if (!_rigidbody || _rigidbody.isKinematic)
                return;

            if (linear)
                bodyLinearVelocity = _heldLinearVelocity;
            if (angular)
                _rigidbody.angularVelocity = _heldAngularVelocity;
        }

        protected virtual void OnEnable()
        {
            _bodyEnabled = true;
            if (_holdsLinearVelocity || _holdsAngularVelocity)
                ApplyHeldVelocity();
        }

        protected virtual void OnDisable()
        {
            _bodyEnabled = false;
        }

        public bool isKinematic
        {
            get => _rigidbody.isKinematic;
            set => _rigidbody.isKinematic = value;
        }
        public bool useGravity
        {
            get => _rigidbody.useGravity;
            set => _rigidbody.useGravity = value;
        }

        private bool _defaultKinematic;
        private CollisionDetectionMode _defaultCollisionMode;
        private PredictionPolicy _appliedKinematicPolicy = PredictionPolicy.FullPrediction;

        private bool _replayFrozen;
        private bool _frozenKinematic;
        private bool _constraintsFrozen;
        private RigidbodyConstraints _frozenConstraints;
        private Vector3 _frozenLinearVelocity;
        private Vector3 _frozenAngularVelocity;
        private Vector3 _softLinearVelocityError;
        private Vector3 _softAngularVelocityError;
        private bool _hasSoftVelocityError;

        private struct AppliedVelocityTotals
        {
            public Vector3 linear;
            public Vector3 angular;
        }

        private AppliedCorrectionRing<AppliedVelocityTotals> _appliedRing;
        private Vector3 _appliedLinearTotal;
        private Vector3 _appliedAngularTotal;

        public override bool controlsTransformPolicy => true;
        public override bool supportsSoftCorrection => true;

        private void Awake()
        {
            if (!_rigidbody)
                _rigidbody = GetComponent<Rigidbody>();
            _defaultKinematic = _rigidbody.isKinematic;
            _defaultCollisionMode = _rigidbody.collisionDetectionMode;
        }

        internal override void Setup(NetworkManager manager, PredictionManager world, PredictedComponentID id, PlayerID? owner)
        {
            if (!_rigidbody)
                _rigidbody = GetComponent<Rigidbody>();
            if (_rigidbody && !preservesStateOnSetup)
                RestoreDefaultPhysicsMode();

            base.Setup(manager, world, id, owner);
            SyncEventProxies();

            if (!_rigidbody)
                return;

            if (_replayFrozen)
            {
                if (predictionManager && predictionManager.isReplaying)
                    return;

                ClearStaleFreeze();
                if (!preservesStateOnSetup)
                    RestoreDefaultPhysicsMode();
            }

            _appliedKinematicPolicy = PredictionPolicy.FullPrediction;
            ApplyEffectiveKinematic();
        }

        private void ApplyEffectiveKinematic()
        {
            if (isServer || !_rigidbody)
                return;

            var effective = EffectivePolicy();
            if (effective == _appliedKinematicPolicy)
                return;
            var previous = _appliedKinematicPolicy;
            _appliedKinematicPolicy = effective;

            if (_replayFrozen)
                return;

            if (effective == PredictionPolicy.ServerRelay)
                ForceRelayKinematic();
            else if (previous == PredictionPolicy.ServerRelay)
                RestoreAuthoritativePhysicsState();
        }

        internal override void PromoteToServer(PredictionManager world)
        {
            base.PromoteToServer(world);
            if (!_rigidbody)
                return;

            if (_replayFrozen)
                ClearStaleFreeze();

            // The server simulates every body; undo the client-only relay kinematic switch.
            if (_appliedKinematicPolicy == PredictionPolicy.ServerRelay)
                RestoreAuthoritativePhysicsState();
            _appliedKinematicPolicy = PredictionPolicy.FullPrediction;
        }

        internal override void SyncEffectivePolicySideEffects()
        {
            if (TracksEffectivePolicyChanges())
                ApplyEffectiveKinematic();
        }

        private void ForceRelayKinematic()
        {
            if (!_rigidbody.isKinematic)
            {
                linearVelocity = default;
                angularVelocity = default;
            }

            if (_rigidbody.collisionDetectionMode is CollisionDetectionMode.Continuous or CollisionDetectionMode.ContinuousDynamic)
                _rigidbody.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            _rigidbody.isKinematic = true;
        }

        private void ClearStaleFreeze()
        {
            _replayFrozen = false;
            if (_constraintsFrozen)
            {
                _rigidbody.constraints = _frozenConstraints;
                _constraintsFrozen = false;
            }
            RestoreDefaultPhysicsMode();
        }

        private void RestoreDefaultPhysicsMode()
        {
            _rigidbody.isKinematic = _defaultKinematic;
            _rigidbody.collisionDetectionMode = _defaultCollisionMode;
        }

        private void RestoreAuthoritativePhysicsState()
        {
            ref var state = ref currentState;
            _rigidbody.isKinematic = state.isKinematic;
            _rigidbody.collisionDetectionMode = state.isKinematic &&
                                                _defaultCollisionMode is CollisionDetectionMode.Continuous or
                                                    CollisionDetectionMode.ContinuousDynamic
                ? CollisionDetectionMode.ContinuousSpeculative
                : _defaultCollisionMode;
            _rigidbody.useGravity = state.useGravity;

            if (state.isKinematic)
                return;

            linearVelocity = state.linearVelocity;
            angularVelocity = state.angularVelocity;
        }

        protected override void OnPredictionPolicyChanged(PredictionPolicy oldPolicy, PredictionPolicy newPolicy)
        {
            base.OnPredictionPolicyChanged(oldPolicy, newPolicy);
            ClearSoftVelocityCorrection();

            SyncControlledTransformPolicy(predictionPolicy);

            ApplyEffectiveKinematic();
        }

        private void ClearSoftVelocityCorrection()
        {
            _softLinearVelocityError = default;
            _softAngularVelocityError = default;
            _hasSoftVelocityError = false;
            _appliedRing?.Clear();
            _appliedLinearTotal = default;
            _appliedAngularTotal = default;
        }

        internal override void OnReplayStart()
        {
            if (_replayFrozen)
                return;

            _replayFrozen = true;
            _frozenKinematic = _rigidbody.isKinematic;
            _frozenLinearVelocity = linearVelocity;
            _frozenAngularVelocity = angularVelocity;
            _constraintsFrozen = !_frozenKinematic;

            if (_constraintsFrozen)
            {
                _frozenConstraints = _rigidbody.constraints;
                _rigidbody.constraints = RigidbodyConstraints.FreezeAll;
                linearVelocity = default;
                angularVelocity = default;
            }
        }

        internal override void OnReplayEnd()
        {
            if (!_replayFrozen)
                return;

            _replayFrozen = false;

            if (_constraintsFrozen)
            {
                _rigidbody.constraints = _frozenConstraints;
                _constraintsFrozen = false;
            }

            if (!isServer && UsesServerRelayTimeline())
            {
                ForceRelayKinematic();
                return;
            }

            _rigidbody.isKinematic = _frozenKinematic;
            if (!_frozenKinematic)
            {
                linearVelocity = _frozenLinearVelocity;
                angularVelocity = _frozenAngularVelocity;
            }
        }

        internal override void SaveStateInHistory(ulong tick)
        {
            base.SaveStateInHistory(tick);

            if (isServer || !UsesSoftCorrectionTimeline())
                return;

            _appliedRing ??= new AppliedCorrectionRing<AppliedVelocityTotals>(
                Mathf.Max(1, predictionManager.tickRate * 10));
            _appliedRing.Record(tick, new AppliedVelocityTotals
            {
                linear = _appliedLinearTotal,
                angular = _appliedAngularTotal
            });
        }

        protected override void OnVerifiedStateReceived(ulong tick, in UnityRigidbodyState predicted, in UnityRigidbodyState verified)
        {
            if (_replayFrozen)
                _frozenKinematic = verified.isKinematic;
            else if (_rigidbody.isKinematic != verified.isKinematic)
                _rigidbody.isKinematic = verified.isKinematic;
            useGravity = verified.useGravity;

            var pendingLinear = verified.linearVelocity - predicted.linearVelocity;
            var pendingAngular = verified.angularVelocity - predicted.angularVelocity;

            if (_appliedRing != null && _appliedRing.TryGetBaseline(tick, out var baseline))
            {
                pendingLinear -= _appliedLinearTotal - baseline.linear;
                pendingAngular -= _appliedAngularTotal - baseline.angular;
            }

            _softLinearVelocityError = pendingLinear;
            _softAngularVelocityError = pendingAngular;
            _hasSoftVelocityError = pendingLinear.sqrMagnitude > 1e-6f ||
                                    pendingAngular.sqrMagnitude > 1e-6f;
        }

        protected override void Simulate(ref UnityRigidbodyState state, float delta)
        {
            if (!_hasSoftVelocityError || _rigidbody.isKinematic)
                return;

            float blend = 1f - Mathf.Exp(-Mathf.Max(0f, _softVelocityCorrectionRate) * delta);
            var linearStep = _softLinearVelocityError * blend;
            var angularStep = _softAngularVelocityError * blend;

            _softLinearVelocityError -= linearStep;
            _softAngularVelocityError -= angularStep;
            _appliedLinearTotal += linearStep;
            _appliedAngularTotal += angularStep;

            if (_softLinearVelocityError.sqrMagnitude < 1e-6f &&
                _softAngularVelocityError.sqrMagnitude < 1e-6f)
            {
                _softLinearVelocityError = default;
                _softAngularVelocityError = default;
                _hasSoftVelocityError = false;
            }

            linearVelocity += linearStep;
            angularVelocity += angularStep;
            state.linearVelocity = linearVelocity;
            state.angularVelocity = angularVelocity;
        }

        public override void OnPreSetup()
        {
            if (!_rigidbody)
                _rigidbody = GetComponent<Rigidbody>();
            if (!_rigidbody)
                return;

            RestoreDefaultPhysicsMode();
            if (_rigidbody.isKinematic)
                return;

            linearVelocity = default;
            angularVelocity = default;
        }

        protected override void LateAwake()
        {
            if (!predictionManager.physics3d)
                _eventMask = PhysicsEventMask.None;
        }

        protected override UnityRigidbodyState GetFirstStateBaseline() => new UnityRigidbodyState
        {
            useGravity = true
        };

        internal override void WriteFirstStateValue(BitPacker packer, in UnityRigidbodyState baseline, in UnityRigidbodyState current)
        {
            WriteDeltaStateAndCheckChanged(packer, in baseline, in current);
        }

        internal override void ReadFirstStateValue(BitPacker packer, in UnityRigidbodyState baseline, ref UnityRigidbodyState state)
        {
            ReadDeltaState(packer, in baseline, ref state);
        }

        private static byte PackFlags(in UnityRigidbodyState state)
            => (byte)((state.isKinematic ? 1 : 0) | (state.isSleeping ? 2 : 0) | (state.useGravity ? 4 : 0));

        internal override bool WriteDeltaStateAndCheckChanged(BitPacker packer, in UnityRigidbodyState baseline, in UnityRigidbodyState current)
        {
            switch (_floatAccuracy)
            {
                case FloatAccuracy.Purrfect:
                    return DeltaPacker<UnityRigidbodyState>.Write(packer, baseline, current);
                case FloatAccuracy.Medium:
                {
                    byte bFlags = PackFlags(in baseline);
                    byte cFlags = PackFlags(in current);
                    bool flagsChanged = bFlags != cFlags;
                    packer.WriteBit(flagsChanged);
                    if (flagsChanged)
                        packer.WriteBits(cFlags, 3);

                    if (current.isKinematic || current.isSleeping)
                        return flagsChanged;

                    bool linChanged = QuantizedDeltaCodec.WriteVector3Delta(in baseline.linearVelocity, in current.linearVelocity, packer);
                    bool angChanged = QuantizedDeltaCodec.WriteVector3Delta(in baseline.angularVelocity, in current.angularVelocity, packer);
                    return flagsChanged | linChanged | angChanged;
                }
                case FloatAccuracy.Low:
                {
                    byte bFlags = PackFlags(in baseline);
                    byte cFlags = PackFlags(in current);
                    bool flagsChanged = bFlags != cFlags;
                    packer.WriteBit(flagsChanged);
                    if (flagsChanged)
                        packer.WriteBits(cFlags, 3);

                    if (current.isKinematic || current.isSleeping)
                        return flagsChanged;

                    bool linChanged = DeltaPacker<HalfVector3>.Write(packer, baseline.linearVelocity, current.linearVelocity);
                    bool angChanged = DeltaPacker<HalfVector3>.Write(packer, baseline.angularVelocity, current.angularVelocity);
                    return flagsChanged | linChanged | angChanged;
                }
                default: throw new ArgumentOutOfRangeException();
            }
        }

        protected override void WriteDeltaState(BitPacker packer, in UnityRigidbodyState baseline, in UnityRigidbodyState current)
        {
            WriteDeltaStateAndCheckChanged(packer, in baseline, in current);
        }

        protected override void ReadDeltaState(BitPacker packer, in UnityRigidbodyState baseline, ref UnityRigidbodyState state)
        {
            switch (_floatAccuracy)
            {
                case FloatAccuracy.Purrfect:
                    base.ReadDeltaState(packer, in baseline, ref state);
                    break;
                case FloatAccuracy.Medium:
                {
                    byte flags = packer.ReadBit() ? (byte)packer.ReadBits(3) : PackFlags(in baseline);
                    state.isKinematic = (flags & 1) != 0;
                    state.isSleeping = (flags & 2) != 0;
                    state.useGravity = (flags & 4) != 0;
                    if (state.isKinematic || state.isSleeping)
                    {
                        state.linearVelocity = default;
                        state.angularVelocity = default;
                        break;
                    }

                    state.linearVelocity = QuantizedDeltaCodec.ReadVector3Delta(in baseline.linearVelocity, packer);
                    state.angularVelocity = QuantizedDeltaCodec.ReadVector3Delta(in baseline.angularVelocity, packer);
                    break;
                }
                case FloatAccuracy.Low:
                {
                    byte flags = packer.ReadBit() ? (byte)packer.ReadBits(3) : PackFlags(in baseline);
                    state.isKinematic = (flags & 1) != 0;
                    state.isSleeping = (flags & 2) != 0;
                    state.useGravity = (flags & 4) != 0;
                    if (state.isKinematic || state.isSleeping)
                    {
                        state.linearVelocity = default;
                        state.angularVelocity = default;
                        break;
                    }

                    HalfVector3 lin = default;
                    HalfVector3 ang = default;
                    DeltaPacker<HalfVector3>.Read(packer, baseline.linearVelocity, ref lin);
                    DeltaPacker<HalfVector3>.Read(packer, baseline.angularVelocity, ref ang);
                    state.linearVelocity = lin;
                    state.angularVelocity = ang;
                    break;
                }
                default: throw new ArgumentOutOfRangeException();
            }
        }

        /// <summary>
        ///   <para>Adds a force to the Rigidbody.</para>
        /// </summary>
        /// <param name="force">Force vector in world coordinates.</param>
        /// <param name="mode">Type of force to apply.</param>
        public void AddForce(Vector3 force, ForceMode mode = ForceMode.Force)
        {
            linearVelocity += mode switch
            {
                ForceMode.Force => force / _rigidbody.mass * predictionManager.tickDelta,
                ForceMode.Acceleration => force * predictionManager.tickDelta,
                ForceMode.Impulse => force / _rigidbody.mass,
                ForceMode.VelocityChange => force,
                _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
            };
        }

        /// <summary>
        ///   <para>Adds a torque to the Rigidbody.</para>
        /// </summary>
        /// <param name="torque">Torque vector in world coordinates.</param>
        /// <param name="mode">Type of torque to apply.</param>
        public void AddTorque(Vector3 torque, ForceMode mode = ForceMode.Force)
        {
            angularVelocity += mode switch
            {
                ForceMode.Force => ApplyInverseInertia(torque) * predictionManager.tickDelta,
                ForceMode.Acceleration => torque * predictionManager.tickDelta,
                ForceMode.Impulse => ApplyInverseInertia(torque),
                ForceMode.VelocityChange => torque,
                _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
            };
        }

        private Vector3 ApplyInverseInertia(Vector3 torque)
        {
            var tensorSpace = _rigidbody.rotation * _rigidbody.inertiaTensorRotation;
            var local = Quaternion.Inverse(tensorSpace) * torque;
            var tensor = _rigidbody.inertiaTensor;
            local.x = tensor.x > 0f ? local.x / tensor.x : 0f;
            local.y = tensor.y > 0f ? local.y / tensor.y : 0f;
            local.z = tensor.z > 0f ? local.z / tensor.z : 0f;
            return tensorSpace * local;
        }

        /// <summary>
        ///   <para>Adds a force to the Rigidbody in local coordinates.</para>
        /// </summary>
        /// <param name="force">Force vector in local coordinates.</param>
        /// <param name="mode">Type of force to apply.</param>
        public void AddRelativeForce(Vector3 force, ForceMode mode = ForceMode.Force)
        {
            AddForce(_rigidbody.rotation * force, mode);
        }

        /// <summary>
        /// Adds a torque to the rigidbody relative to its local coordinate system.
        /// </summary>
        /// <param name="torque">Torque vector in local coordinates.</param>
        /// <param name="mode">Type of torque to apply.</param>
        public void AddRelativeTorque(Vector3 torque, ForceMode mode = ForceMode.Force)
        {
            AddTorque(_rigidbody.rotation * torque, mode);
        }

        /// <summary>
        /// Applies a force at a specific position, creating both linear and angular motion.
        /// </summary>
        /// <param name="force">Force vector in world coordinates.</param>
        /// <param name="position">Position in world coordinates where the force is applied.</param>
        /// <param name="mode">Type of force to apply.</param>
        public void AddForceAtPosition(Vector3 force, Vector3 position, ForceMode mode = ForceMode.Force)
        {
            AddForce(force, mode);

            Vector3 relativePosition = position - _rigidbody.worldCenterOfMass;
            Vector3 torque = Vector3.Cross(relativePosition, force);
            AddTorque(torque, mode);
        }

        /// <summary>
        /// Applies a force to the rigidbody that simulates an explosion effect.
        /// </summary>
        /// <param name="explosionForce">The force of the explosion.</param>
        /// <param name="explosionPosition">The center of the explosion.</param>
        /// <param name="explosionRadius">The radius of the explosion.</param>
        /// <param name="upwardsModifier">Adjustment to the apparent position of the explosion to make it seem to lift objects.</param>
        /// <param name="mode">Type of force to apply.</param>
        public void AddExplosionForce(float explosionForce, Vector3 explosionPosition, float explosionRadius, float upwardsModifier = 0.0f, ForceMode mode = ForceMode.Force)
        {
            Vector3 explosionToObject = _rigidbody.position - explosionPosition;
            float distance = explosionToObject.magnitude;

            Vector3 direction = distance > 0.01f ? explosionToObject / distance : Vector3.up;

            direction += Vector3.up * upwardsModifier;
            direction.Normalize();

            float force = explosionForce * (1.0f - Mathf.Clamp01(distance / explosionRadius));

            AddForceAtPosition(direction * force, _rigidbody.position, mode);
        }

        private void Reset()
        {
            _rigidbody = GetComponent<Rigidbody>();
        }

        public override void ResetState()
        {
            base.ResetState();
            ClearSoftVelocityCorrection();
            _replayFrozen = false;
            if (_constraintsFrozen)
            {
                _rigidbody.constraints = _frozenConstraints;
                _constraintsFrozen = false;
            }
            RestoreDefaultPhysicsMode();
        }

        public override void ResetInterpolation()
        {
            base.ResetInterpolation();
            ClearSoftVelocityCorrection();
        }

        protected override UnityRigidbodyState GetInitialState()
        {
            return new UnityRigidbodyState
            {
                linearVelocity = linearVelocity,
                angularVelocity = angularVelocity,
                isKinematic = isKinematic,
                isSleeping = _rigidbody.IsSleeping(),
                useGravity = useGravity,
            };
        }

        protected override void GetUnityState(ref UnityRigidbodyState state)
        {
            if (!isServer && UsesServerRelayTimeline())
                return;

            state.isKinematic = isKinematic;
            state.linearVelocity = linearVelocity;
            state.angularVelocity = angularVelocity;
            state.isSleeping = _rigidbody.IsSleeping();
            state.useGravity = useGravity;
        }

        protected override void SetUnityState(UnityRigidbodyState state)
        {
            if (_replayFrozen)
            {
                _frozenKinematic = state.isKinematic;
                _frozenLinearVelocity = state.linearVelocity;
                _frozenAngularVelocity = state.angularVelocity;
                useGravity = state.useGravity;
                return;
            }

            if (!isServer && UsesServerRelayTimeline())
            {
                useGravity = state.useGravity;
                return;
            }

            if (isKinematic != state.isKinematic)
                isKinematic = state.isKinematic;
            if (useGravity != state.useGravity)
                useGravity = state.useGravity;

            bool currentlySleeping = _rigidbody.IsSleeping();
            if (!state.isKinematic)
            {
                // Avoid writing velocity onto an already-sleeping body when restoring a sleeping state,
                // because assigning velocity wakes the PhysX actor only to re-sleep it immediately below.
                if (!(state.isSleeping && currentlySleeping))
                {
                    linearVelocity = state.linearVelocity;
                    angularVelocity = state.angularVelocity;
                    currentlySleeping = _rigidbody.IsSleeping();
                }
            }

            if (currentlySleeping != state.isSleeping)
            {
                if (state.isSleeping)
                    _rigidbody.Sleep();
                else _rigidbody.WakeUp();
            }
        }

        public PhysicsEventMask eventMask
        {
            get => _eventMask;
            set
            {
                if (_eventMask == value)
                    return;
                _eventMask = value;
                SyncEventProxies();
            }
        }

        private const PhysicsEventMask ContactProxyMask =
            PhysicsEventMask.CollisionEnter | PhysicsEventMask.CollisionExit |
            PhysicsEventMask.TriggerEnter | PhysicsEventMask.TriggerExit;

        private const PhysicsEventMask StayProxyMask =
            PhysicsEventMask.CollisionStay | PhysicsEventMask.TriggerStay;

        internal void SyncEventProxies()
        {
            if (PredictedPhysicsEventProxies.Sync<PredictedRigidbodyContactProxy>(
                    gameObject, (_eventMask & ContactProxyMask) != 0, out var contact))
                contact.target = this;
            if (PredictedPhysicsEventProxies.Sync<PredictedRigidbodyStayProxy>(
                    gameObject, (_eventMask & StayProxyMask) != 0, out var stay))
                stay.target = this;
        }

        internal void HandleCollision(PhysicsEventType type, PhysicsEventMask kind, Collision other)
        {
            if ((_eventMask & kind) == 0)
                return;

            if (!predictionManager || !predictionManager.isSimulating || predictionManager.isVerifiedAndReplaying)
                return;

            predictionManager.physics3d.RegisterEvent(type, this, other);
        }

        internal void HandleTrigger(PhysicsEventType type, PhysicsEventMask kind, Collider other)
        {
            if ((_eventMask & kind) == 0)
                return;

            if (!predictionManager || !predictionManager.isSimulating || predictionManager.isVerifiedAndReplaying)
                return;

            if (_ignoreTriggerOnTrigger && other.isTrigger)
                return;

            predictionManager.physics3d.RegisterEvent(type, this, other);
        }

        public void MovePosition(Vector3 position)
        {
            _rigidbody.MovePosition(position);
        }

        public void MoveRotation(Quaternion rotation)
        {
            _rigidbody.MoveRotation(rotation);
        }

        public void Move(Vector3 position, Quaternion rotation)
        {
            _rigidbody.Move(position, rotation);
        }


#pragma warning disable CS0618 // the GameObject-only events stay raised until they are removed
        public void RaiseTriggerEnter(GameObject other) => onTriggerEnter?.Invoke(other);

        public void RaiseTriggerExit(GameObject other) => onTriggerExit?.Invoke(other);

        public void RaiseTriggerStay(GameObject other) => onTriggerStay?.Invoke(other);

        public void RaiseCollisionEnter(GameObject other, PhysicsCollision evContacts)
            => onCollisionEnter?.Invoke(other, evContacts);

        public void RaiseCollisionExit(GameObject other, PhysicsCollision evContacts)
            => onCollisionExit?.Invoke(other, evContacts);

        public void RaiseCollisionStay(GameObject other, PhysicsCollision evContacts)
            => onCollisionStay?.Invoke(other, evContacts);
#pragma warning restore CS0618

        public void RaiseTriggerEnter(PredictedTrigger trigger) => onPredictedTriggerEnter?.Invoke(trigger);

        public void RaiseTriggerExit(PredictedTrigger trigger) => onPredictedTriggerExit?.Invoke(trigger);

        public void RaiseTriggerStay(PredictedTrigger trigger) => onPredictedTriggerStay?.Invoke(trigger);

        public void RaiseCollisionEnter(PredictedCollision collision) => onPredictedCollisionEnter?.Invoke(collision);

        public void RaiseCollisionExit(PredictedCollision collision) => onPredictedCollisionExit?.Invoke(collision);

        public void RaiseCollisionStay(PredictedCollision collision) => onPredictedCollisionStay?.Invoke(collision);
#else
        public void RaiseTriggerEnter(GameObject other) => throw new NotImplementedException();

        public void RaiseTriggerExit(GameObject other) => throw new NotImplementedException();

        public void RaiseTriggerStay(GameObject other) => throw new NotImplementedException();

        public void RaiseCollisionEnter(GameObject other, PhysicsCollision evContacts) => throw new NotImplementedException();

        public void RaiseCollisionExit(GameObject other, PhysicsCollision evContacts) => throw new NotImplementedException();

        public void RaiseCollisionStay(GameObject other, PhysicsCollision evContacts) => throw new NotImplementedException();

        public void RaiseTriggerEnter(PredictedTrigger trigger) => throw new NotImplementedException();

        public void RaiseTriggerExit(PredictedTrigger trigger) => throw new NotImplementedException();

        public void RaiseTriggerStay(PredictedTrigger trigger) => throw new NotImplementedException();

        public void RaiseCollisionEnter(PredictedCollision collision) => throw new NotImplementedException();

        public void RaiseCollisionExit(PredictedCollision collision) => throw new NotImplementedException();

        public void RaiseCollisionStay(PredictedCollision collision) => throw new NotImplementedException();
#endif
    }
}
