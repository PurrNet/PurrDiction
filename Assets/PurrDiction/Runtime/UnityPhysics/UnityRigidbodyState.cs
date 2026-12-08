using PurrNet.Packing;
using UnityEngine;

namespace PurrNet.Prediction
{
    public struct UnityRigidbodyState : IPredictedData<UnityRigidbodyState>
    {
        public Vector3 linearVelocity;
        public Vector3 angularVelocity;
        public bool isKinematic;
        public bool isSleeping;
        public bool useGravity;

        public override string ToString()
        {
            return
                $"LinearVelocity: {linearVelocity}\n" +
                $"AngularVelocity: {angularVelocity}\n" +
                $"IsKinematic: {isKinematic}\n" +
                $"IsSleeping: {isSleeping}\n" +
                $"UseGravity: {useGravity}";
        }

#if UNITY_PHYSICS_3D
        public UnityRigidbodyState(Rigidbody rigidbody)
        {
#if UNITY_6000_0_OR_NEWER
            linearVelocity = rigidbody.linearVelocity;
#else
            linearVelocity = rigidbody.velocity;
#endif
            angularVelocity = rigidbody.angularVelocity;
            isKinematic = rigidbody.isKinematic;
            isSleeping = rigidbody.IsSleeping();
            useGravity = rigidbody.useGravity;
        }
#endif
        public void Dispose() { }
    }

    public struct UnityRigidbodyCompressedState : IPackedAuto
    {
        public CompressedVector3 linearVelocity;
        public CompressedVector3 angularVelocity;
        public bool isKinematic;
        public bool isSleeping;
        public bool useGravity;

        public UnityRigidbodyCompressedState(UnityRigidbodyState state)
        {
            linearVelocity = new CompressedVector3(
                new CompressedFloat(state.linearVelocity.x),
                new CompressedFloat(state.linearVelocity.y),
                new CompressedFloat(state.linearVelocity.z)
            );

            angularVelocity = new CompressedVector3(
                new CompressedFloat(state.angularVelocity.x),
                new CompressedFloat(state.angularVelocity.y),
                new CompressedFloat(state.angularVelocity.z)
            );

            isKinematic = state.isKinematic;
			isSleeping = state.isSleeping;
            useGravity = state.useGravity;
        }

        public override string ToString()
        {
            return $"MediumState LinearVelocity: {linearVelocity}\nAngularVelocity: {angularVelocity}\nIsKinematic: {isKinematic}\nIsSleeping: {isSleeping}\nUseGravity : {useGravity}";
        }
    }

    public struct UnityRigidbodyHalfState : IPackedAuto
    {
        public HalfVector3 linearVelocity;
        public HalfVector3 angularVelocity;
        public bool isKinematic;
        public bool isSleeping;
        public bool useGravity;
        public UnityRigidbodyHalfState(UnityRigidbodyState state)
        {
            linearVelocity = state.linearVelocity;
            angularVelocity = state.angularVelocity;
            isKinematic = state.isKinematic;
			isSleeping = state.isSleeping;
            useGravity = state.useGravity;
        }

        public override string ToString()
        {
            return $"HalfState LinearVelocity: {(Vector3)linearVelocity}\nAngularVelocity: {(Vector3)angularVelocity}\nIsKinematic: {isKinematic}\nIsSleeping: {isSleeping}\nUseGravity: {useGravity}";
        }
    }
}
