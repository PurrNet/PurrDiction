using UnityEngine;

namespace PurrNet.Prediction.Tests
{
    // Probes for StaticRpcOnPredictedIdentityTests. They live in this assembly because PurrNet's codegen
    // skips assemblies whose name contains "Editor", so RPCs declared in the edit-mode test assembly are never woven.

    public struct StaticRpcHealthState : IPredictedData<StaticRpcHealthState>
    {
        public int health;
        public void Dispose() { }
    }

    public struct StaticRpcHealthInput : IPredictedData<StaticRpcHealthInput>
    {
        public bool hurt;
        public void Dispose() { }
    }

    public sealed class StaticRpcStateHealth : PredictedIdentity<StaticRpcHealthState>
    {
        public static int deaths;

        protected override void Simulate(ref StaticRpcHealthState state, float delta)
        {
            if (state.health <= 0)
                OnDeath(transform.position);
        }

        [ObserversRpc(runLocally: true)]
        static void OnDeath(Vector3 position) => deaths++;
    }

    public sealed class StaticRpcInputHealth : PredictedIdentity<StaticRpcHealthInput, StaticRpcHealthState>
    {
        public static int deaths;

        protected override void Simulate(StaticRpcHealthInput input, ref StaticRpcHealthState state, float delta)
        {
            if (input.hurt && --state.health <= 0)
                OnDeath(transform.position);
        }

        [ObserversRpc(runLocally: true)]
        static void OnDeath(Vector3 position) => deaths++;
    }

    public sealed class StaticRpcSelfParamHealth : PredictedIdentity<StaticRpcHealthState>
    {
        public static int deaths;

        protected override void Simulate(ref StaticRpcHealthState state, float delta)
        {
            if (state.health <= 0)
                OnDeath(this);
        }

        [ObserversRpc(runLocally: true)]
        static void OnDeath(StaticRpcSelfParamHealth health) => deaths++;
    }
}
