using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace PurrNet.Prediction.Tests.Editor
{
    public sealed class PredictedViewAttachmentTests
    {
        private GameObject _item;
        private GameObject _holder;
        private Transform _graphics;
        private Transform _anchor;
        private PredictedTransform _predictedTransform;
        private PredictedViewAttachment _attachment;

        [SetUp]
        public void SetUp()
        {
            _item = new GameObject("Item");
            _item.SetActive(false);
            _item.transform.SetPositionAndRotation(new Vector3(10f, 0f, 0f), Quaternion.identity);

            _graphics = new GameObject("Visuals").transform;
            _graphics.SetParent(_item.transform, false);

            _predictedTransform = _item.AddComponent<PredictedTransform>();
            var serialized = new SerializedObject(_predictedTransform);
            serialized.FindProperty("_graphics").objectReferenceValue = _graphics;
            serialized.ApplyModifiedPropertiesWithoutUndo();

            _attachment = _item.AddComponent<PredictedViewAttachment>();
            _item.SetActive(true);

            _holder = new GameObject("Holder");
            _holder.transform.SetPositionAndRotation(new Vector3(0f, 2f, 0f), Quaternion.Euler(0f, 90f, 0f));
            _anchor = new GameObject("ItemHold").transform;
            _anchor.SetParent(_holder.transform, false);
            _anchor.localPosition = new Vector3(0f, 0f, 1f);
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_item);
            if (_holder)
                Object.DestroyImmediate(_holder);
        }

        [Test]
        public void AttachedGraphicsFollowAnchorWithOffset()
        {
            var rotationOffset = Quaternion.Euler(0f, 0f, 30f);
            _attachment.Attach(_anchor, new Vector3(0f, 0.5f, 0f), rotationOffset);

            Assert.IsTrue(_attachment.isAttached);
            Assert.IsFalse(_predictedTransform.updateGraphics, "attachment owns the graphics while attached");
            AssertPose(_anchor.position + _anchor.rotation * new Vector3(0f, 0.5f, 0f), _anchor.rotation * rotationOffset);

            _holder.transform.SetPositionAndRotation(new Vector3(-3f, 1f, 4f), Quaternion.Euler(20f, -45f, 0f));
            _attachment.Apply();
            AssertPose(_anchor.position + _anchor.rotation * new Vector3(0f, 0.5f, 0f), _anchor.rotation * rotationOffset);
        }

        [Test]
        public void AttachmentNeverMovesTheSimulatedTransform()
        {
            _attachment.Attach(_anchor);
            _holder.transform.position = new Vector3(5f, 5f, 5f);
            _attachment.Apply();

            Assert.AreEqual(new Vector3(10f, 0f, 0f), _item.transform.position);
            Assert.AreEqual(_anchor.position, _graphics.position);
        }

        [Test]
        public void DetachHandsGraphicsBackToInterpolation()
        {
            _attachment.Attach(_anchor);
            _attachment.Detach();

            Assert.IsFalse(_attachment.isAttached);
            Assert.IsTrue(_predictedTransform.updateGraphics);
        }

        [Test]
        public void DetachRestoresUserChoiceToFreezeGraphics()
        {
            _predictedTransform.updateGraphics = false;
            _attachment.Attach(_anchor);
            _attachment.Detach();

            Assert.IsFalse(_predictedTransform.updateGraphics);
        }

        [Test]
        public void DestroyedAnchorDetachesOnItsOwn()
        {
            _attachment.Attach(_anchor);
            Object.DestroyImmediate(_holder);

            _attachment.Apply();

            Assert.IsFalse(_attachment.isAttached);
            Assert.IsNull(_attachment.anchor);
            Assert.IsTrue(_predictedTransform.updateGraphics);
        }

        private void AssertPose(Vector3 position, Quaternion rotation)
        {
            Assert.Less(Vector3.Distance(position, _graphics.position), 1e-4f);
            Assert.Less(Quaternion.Angle(rotation, _graphics.rotation), 0.01f);
        }
    }
}
