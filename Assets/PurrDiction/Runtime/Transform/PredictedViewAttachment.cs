using UnityEngine;

namespace PurrNet.Prediction
{
    /// <summary>
    /// Pins this object's graphics to an anchor in another object's view, for example a hand
    /// bone or an "ItemHold" point under another predicted body's graphics. Visual only: the
    /// simulation, its state and its physics are never touched. While attached, the
    /// <see cref="PredictedTransform"/> on this object stops moving its graphics and they
    /// follow the anchor every frame instead; detaching hands them back to interpolation.
    /// </summary>
    /// <remarks>
    /// Drive it from view code (for example from state you already simulate, such as who
    /// holds an item). Pair it with <see cref="PredictedParent"/> when the simulated body
    /// should also travel with its holder.
    /// </remarks>
    [AddComponentMenu("PurrDiction/Predicted View Attachment")]
    [RequireComponent(typeof(PredictedTransform))]
    [DefaultExecutionOrder(1001)]
    public class PredictedViewAttachment : MonoBehaviour
    {
        [Tooltip("Transform the graphics follow, usually a point under another predicted body's graphics. Leave empty to stay detached.")]
        [SerializeField] private Transform _anchor;
        [Tooltip("Graphics position in the anchor's rotation frame (scale is ignored, like view interpolation).")]
        [SerializeField] private Vector3 _positionOffset;
        [Tooltip("Graphics rotation relative to the anchor.")]
        [SerializeField] private Vector3 _rotationOffset;

        private PredictedTransform _predictedTransform;
        private bool _ownsGraphics;
        private bool _previousUpdateGraphics = true;
        private bool _warnedNoGraphics;

        /// <summary>The transform the graphics currently follow, or null when detached.</summary>
        public Transform anchor => _anchor;

        /// <summary>True while the graphics follow an anchor.</summary>
        public bool isAttached => _anchor;

        /// <summary>Graphics position in the anchor's rotation frame.</summary>
        public Vector3 positionOffset
        {
            get => _positionOffset;
            set => _positionOffset = value;
        }

        /// <summary>Graphics rotation relative to the anchor.</summary>
        public Quaternion rotationOffset
        {
            get => Quaternion.Euler(_rotationOffset);
            set => _rotationOffset = value.eulerAngles;
        }

        private PredictedTransform predictedTransform
        {
            get
            {
                if (!_predictedTransform)
                    _predictedTransform = GetComponent<PredictedTransform>();
                return _predictedTransform;
            }
        }

        /// <summary>Makes the graphics follow <paramref name="target"/> with the current offsets.</summary>
        public void Attach(Transform target)
        {
            _anchor = target;
            Apply();
        }

        /// <summary>Makes the graphics follow <paramref name="target"/> at the given offset.</summary>
        public void Attach(Transform target, Vector3 position, Quaternion rotation)
        {
            _positionOffset = position;
            rotationOffset = rotation;
            Attach(target);
        }

        /// <summary>
        /// Stops following the anchor; the next view update places the graphics back at this
        /// object's own interpolated pose.
        /// </summary>
        public void Detach()
        {
            _anchor = null;
            Release();
        }

        private void LateUpdate() => Apply();

        private void OnDisable() => Release();

        /// <summary>
        /// Places the graphics at the anchor. Runs every LateUpdate after the prediction
        /// manager's view pass and after animation; call it yourself if something moves the
        /// anchor later in the frame.
        /// </summary>
        public void Apply()
        {
            if (!_anchor)
            {
                // A destroyed anchor (its owner despawned) detaches on its own.
                _anchor = null;
                Release();
                return;
            }

            if (!isActiveAndEnabled)
                return;

            var pt = predictedTransform;
            var target = pt ? pt.graphics : null;
            if (!target)
            {
                if (!_warnedNoGraphics)
                {
                    _warnedNoGraphics = true;
                    Debug.LogWarning($"'{name}' has a {nameof(PredictedViewAttachment)} but its {nameof(PredictedTransform)} has no graphics assigned, so there is nothing to attach.", this);
                }
                return;
            }

            if (!_ownsGraphics)
            {
                _previousUpdateGraphics = _predictedTransform.updateGraphics;
                _predictedTransform.updateGraphics = false;
                _ownsGraphics = true;
            }

            if (!_cachedRotationValid || _cachedRotationEuler != _rotationOffset)
            {
                _cachedRotationEuler = _rotationOffset;
                _cachedRotationQuat = Quaternion.Euler(_rotationOffset);
                _cachedRotationValid = true;
            }

            _anchor.GetPositionAndRotation(out var anchorPosition, out var anchorRotation);
            target.SetPositionAndRotation(
                anchorPosition + anchorRotation * _positionOffset,
                anchorRotation * _cachedRotationQuat);
        }

        private Vector3 _cachedRotationEuler;
        private Quaternion _cachedRotationQuat = Quaternion.identity;
        private bool _cachedRotationValid;

        private void Release()
        {
            if (!_ownsGraphics)
                return;

            _ownsGraphics = false;
            if (_predictedTransform)
                _predictedTransform.updateGraphics = _previousUpdateGraphics;
        }
    }
}
