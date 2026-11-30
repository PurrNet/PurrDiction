using System;
using System.Collections.Generic;

namespace PurrNet.Prediction.Decoding
{
    public interface IPredictionDecodeCatalog
    {
        BuiltInSystems builtInSystems { get; }

        IReadOnlyList<PredictedIdentity> GetAdditionalSystems();

        IReadOnlyList<PredictedIdentity> GetPieceComponents(int prefabId, int pieceIndex);

        IReadOnlyList<Type> GetStaticModules(PredictedIdentity template);
    }

    public interface IPredictionFrameSink
    {
        void OnFrame(ulong serverTick, ulong baselineTick, bool full, int tickRate);

        void OnTopology(ulong tick, PredictedHierarchyState state);

        void OnState(ulong tick, PredictedComponentID id, PredictedIdentityState prediction, Type stateType,
            object state, bool carried);

        void OnModuleState(ulong tick, PredictedComponentID id, int moduleIndex, Type stateType, object state,
            bool carried);

        void OnInput(ulong tick, PredictedComponentID id, Type inputType, object input);

        void OnViewOffset(ulong tick, PlayerID player, int quantized);

        void OnPhysicsEvents(ulong tick, PredictedComponentID id, Type dataType, object events);

        void OnUndecodable(ulong tick, PredictedComponentID id, string reason);
    }
}
