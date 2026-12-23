using NUnit.Framework;
using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Utils;

namespace PurrNet.Prediction.Tests.Editor
{
    /// <summary>
    /// A static RPC sends the declaring type's stable hash, so the declaring type must be registered with
    /// <see cref="Hasher"/>. A PredictedIdentity is a MonoBehaviour, not a NetworkIdentity, so codegen only
    /// hash-registers it because it declares an RPC. Reported on Discord (2026-12-23): a Health PredictedIdentity
    /// calling a static death RPC from Simulate got "Type 'Health' is not registered".
    /// The probes live in PurrNet.Prediction.Tests (StaticRpcHealthProbes.cs) because codegen skips this assembly.
    /// </summary>
    public sealed class StaticRpcOnPredictedIdentityTests
    {
        [OneTimeSetUp]
        public void RegisterPackers() => NetworkManager.CallAllRegisters();

        [Test]
        public void StatefulIdentityWithStaticRpcIsRegistered()
        {
            AssertStaticRpcCanBeBuilt<StaticRpcStateHealth>();
        }

        [Test]
        public void InputIdentityWithStaticRpcIsRegistered()
        {
            AssertStaticRpcCanBeBuilt<StaticRpcInputHealth>();
        }

        [Test]
        public void IdentityPassingItselfToItsStaticRpcIsRegistered()
        {
            AssertStaticRpcCanBeBuilt<StaticRpcSelfParamHealth>();
        }

        static void AssertStaticRpcCanBeBuilt<T>()
        {
            Assert.That(Hasher.IsRegistered(typeof(T)), Is.True,
                $"{typeof(T).Name} declares a static RPC, so its type hash must be registered");

            using var data = BitPackerPool.Get();
            Assert.DoesNotThrow(() => RPCModule.BuildStaticRawRPC<T>(0, data));
        }
    }
}
