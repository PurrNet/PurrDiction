using System;
using System.Collections.Generic;
using JetBrains.Annotations;
using PurrNet.Logging;
using PurrNet.Modules;
using PurrNet.Packing;
using PurrNet.Pooling;
using PurrNet.Prediction.Profiler;
using PurrNet.Transports;
using PurrNet.Utils;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PurrNet.Prediction
{
    [DefaultExecutionOrder(1000)]
    [AddComponentMenu("PurrDiction/Prediction Manager")]
    [PackerDependencies(typeof(NetworkID), typeof(SceneID))]
    [PurrNet.Recording.DontRecord]
    public partial class PredictionManager : NetworkIdentity
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        static void Initialize() => _instances.Clear();

#if UNITY_6000_3_OR_NEWER
        static readonly Dictionary<SceneHandle, PredictionManager> _instances = new ();
#else
        static readonly Dictionary<int, PredictionManager> _instances = new ();
#endif

#if UNITY_6000_3_OR_NEWER
        public static event Action<SceneHandle, PredictionManager> OnInstanceAdded;
#else
        public static event Action<int, PredictionManager> OnInstanceAdded;
#endif

        [SerializeField] private PredictionPhysicsProvider _physicsProvider;
        [SerializeField] private UpdateViewMode _updateViewMode = UpdateViewMode.Update;
        [SerializeField, PurrLock] private BuiltInSystems _builtInSystems =
            BuiltInSystems.Physics3D |
            BuiltInSystems.Physics2D |
            BuiltInSystems.Time |
            BuiltInSystems.Hierarchy |
            BuiltInSystems.Players |
            BuiltInSystems.Random;
        [SerializeField] private PredictedPrefabs _predictedPrefabs;
        [Tooltip("When a client's input for a tick is missing, reuse its last known input, passed through ModifyExtrapolatedInput, instead of simulating with default input. This covers inputs that have not reached the server and the ticks a client skips when it moves its lead ahead.")]
        [SerializeField] private bool _extrapolateMissingInputs = true;

        internal bool extrapolateMissingInputs => _extrapolateMissingInputs;
        [Tooltip("Ordinary server updates per second. 0 follows the simulation tick rate; higher values are capped at it. Simulation, client input uploads and full frames are unaffected.")]
        [SerializeField, Min(0)] private int _serverUpdateRate;

        [Header("Lag Compensation")]
        [Tooltip("Longest rewind a client may request when hit tests are resolved against collider rollback history, in seconds. Requests beyond this are clamped on the server. The view interpolation buffer never holds more than 0.1 s, so 0.15 s covers legitimate clients with headroom.")]
        [SerializeField, Min(0f)] private float _maxLagCompensationSeconds = 0.15f;
        [Tooltip("Longest extra rewind the server applies to colliders a client shows relayed (ServerRelay, including other players' objects under PredictedIfOwned), in seconds. A client shows those about one round trip plus jitter behind the rest of its view; requests beyond this are clamped. Relayed objects are never shown further back than this, so too small a value makes them stop and start on slow or jittery links.")]
        [SerializeField, Min(0f)] private float _maxRelayLagCompensationSeconds = 1f;
        [Tooltip("Forward every player's view offset in verified frames so clients replay other players' lag-compensated hits with the exact rewind. Costs about 10 bits per player per transcript tick downstream. Off, clients predict other players' hits with an estimated rewind; the server's result is unaffected either way.")]
        [SerializeField] private bool _forwardViewOffsets = true;

        [Header("Relay View")]
        [Tooltip("Share of recent server frames a client's relayed view waits for, 0.5 to 1. Relayed objects are drawn behind the newest server state by the lateness this share of the last 8 s of frames arrived within. Higher means fewer stops when frames come late, and more delay.")]
        [SerializeField] private float _relayViewCoverage = (float)RelayViewClock.DefaultCoverage;
        [Tooltip("Largest share by which relayed objects run faster to play back frames that arrived late, 0 to 1 (0.25 = up to a quarter faster). Higher catches up sooner; lower looks gentler. The view can skip ticks outside the rewind or buffer limits.")]
        [SerializeField] private float _relayViewMaxCatchUp = (float)RelayViewClock.DefaultMaxCatchUp;

        [Header("Determinism")]
        [Tooltip("How the server responds when a client's deterministic state diverges. Per-identity overrides on DeterministicIdentity take precedence. Ignore has zero overhead.")]
        [SerializeField] private DesyncPolicy _desyncPolicy = DesyncPolicy.Ignore;
        [Tooltip("How often clients report deterministic state hashes to the server, in seconds. Only applies when the resolved policy of at least one identity is not Ignore.")]
        [SerializeField, Min(0.05f)] private float _desyncCheckIntervalSeconds = 0.25f;

        public PredictedPrefabs predictedPrefabs
        {
            get => _predictedPrefabs;
            set
            {
                _predictedPrefabs = value;
                InitPooling();
            }
        }

        public DesyncPolicy desyncPolicy => _desyncPolicy;

        static readonly ProfilerMarker SimulateMarker = new("PredictionManager.Simulate");
        static readonly ProfilerMarker SimulateInputsMarker = new("PredictionManager.PrepareSimulationInputs");
        static readonly ProfilerMarker LateSimulateMarker = new("PredictionManager.LateSimulate");
        static readonly ProfilerMarker UpdateViewMarker = new("PredictionManager.UpdateView");
        static readonly ProfilerMarker SaveHistoryMarker = new("PredictionManager.SaveHistory");
        static readonly ProfilerMarker WriteFrameOnServerMarker = new("PredictionManager.WriteFrameOnServer");
        static readonly ProfilerMarker WriteInputHistoryMarker = new("PredictionManager.WriteInputHistory");
        static readonly ProfilerMarker WriteStateDeltasMarker = new("PredictionManager.WriteStateDeltas");
        static readonly ProfilerMarker WriteFullFrameMarker = new("PredictionManager.WriteFullFrame");
        static readonly ProfilerMarker WriteEventHandlesMarker = new("PredictionManager.WriteEventHandles");
        static readonly ProfilerMarker SendFrameMarker = new("PredictionManager.SendFrame");
        static readonly ProfilerMarker RollbackToFrameMarker = new("PredictionManager.RollbackToFrame");
        static readonly ProfilerMarker ReadInputHistoryMarker = new("PredictionManager.ReadInputHistory");
        static readonly ProfilerMarker ReplayToLatestTickMarker = new("PredictionManager.ReplayToLatestTick");

        readonly List<PredictedIdentity> _queue = new ();
        readonly PredictedSystemList _systems = new ();
        private int _systemsCount;

        GameObjectPoolCollection _pools;

        [UsedImplicitly]
#if UNITY_6000_3_OR_NEWER
        public static bool TryGetInstance(SceneHandle sceneHandle, out PredictionManager world)
#else
        public static bool TryGetInstance(int sceneHandle, out PredictionManager world)
#endif
        {
            return _instances.TryGetValue(sceneHandle, out world);
        }

        [ContextMenu("Debug/Print all systems")]
        public void PrintAllSystems()
        {
            for (var i = 0; i < _systems.Count; i++)
                Debug.Log(_systems[i], _systems[i]);
        }

        private uint _sessionSeed;

        /// <summary>
        /// The session seed for this prediction manager instance.
        /// This is randomly generated on Awake and is used to seed any predicted random number generators.
        /// </summary>
        public uint sessionSeed => _sessionSeed;

        private void Awake()
        {
            var sceneHandle = gameObject.scene.handle;
            _instances[sceneHandle] = this;
            OnInstanceAdded?.Invoke(sceneHandle, this);
            _sessionSeed = (uint)UnityEngine.Random.Range(int.MinValue, int.MaxValue);

#if UNITY_PHYSICS_2D
            if ((_physicsProvider & PredictionPhysicsProvider.UnityPhysics2D) != 0)
                Physics2D.simulationMode = SimulationMode2D.Script;
#endif
#if UNITY_PHYSICS_3D
            if ((_physicsProvider & PredictionPhysicsProvider.UnityPhysics3D) != 0)
                Physics.simulationMode = SimulationMode.Script;
#endif
            InitPooling();
        }

        private GameObject _poolParent;

        private void InitPooling()
        {
            if (!_predictedPrefabs)
                return;

            if (!_poolParent)
            {
                _poolParent = new GameObject("PooledPrefabs");
                SceneManager.MoveGameObjectToScene(_poolParent, gameObject.scene);
#if !PURRNET_DEBUG_POOLING
                _poolParent.hideFlags = HideFlags.HideAndDontSave;
#endif
                _poolParent.SetActive(false);
            }

            _pools ??= new GameObjectPoolCollection(_poolParent.transform);
            for (var i = 0; i < _predictedPrefabs.prefabs.Count; i++)
            {
                var prefab = _predictedPrefabs.prefabs[i];
                if (prefab.pooled)
                    _pools.Register(prefab.prefab, prefab.warmupCount);
            }

            if (isSpawned)
                PrewarmPooledPredictionState();
        }

        private void PrewarmPooledPredictionState()
        {
            if (_pools == null || tickRate <= 0)
                return;

            var pooled = ListPool<GameObject>.Instantiate();
            var identities = ListPool<PredictedIdentity>.Instantiate();
            _pools.CollectPooled(pooled);

            for (var i = 0; i < pooled.Count; i++)
            {
                identities.Clear();
                pooled[i].GetComponentsInChildren(true, identities);
                for (var k = 0; k < identities.Count; k++)
                    identities[k].PrewarmForPool(this);
            }

            ListPool<PredictedIdentity>.Destroy(identities);
            ListPool<GameObject>.Destroy(pooled);
        }

        public float tickDelta { get; private set; }

        public int tickRate { get; private set; }

        public ulong localTick { get; private set; } = 1;

        [UsedImplicitly]
        public ulong localTickInContext { get; private set; } = 1;

        public PredictedHierarchy hierarchy { get; private set; }

        public PredictedPlayers players { get; private set; }

        internal Predicted3DPhysics physics3d { get; private set; }

        internal Predicted2DPhysics physics2d { get; private set; }

        public PredictedTime time { get; private set; }

        public PredictedRandomSystem random { get; private set; }

        internal abstract class VerifiedStore
        {
            internal uint typeHash;
            internal PredictedComponentID componentId;
            internal int subKey;
            internal int maintenanceIndex;
            internal VerifiedStore nextForComponent;

            internal bool inTable;

            public abstract void Clear();
            // A store that will not be reused gives its table slot back.
            public abstract void Discard();
            public abstract bool CanRecycle(int capacity);
            public abstract bool TryMaintainBackingStorage(int maximumPayloadBytes, bool pruneBeforeBaseline, ulong baselineTick,
                out int prunedEntries, out int prunedPayloadBytes, out int allocatedPayloadBytes);
        }

        private sealed class VerifiedStateStore<T> : VerifiedStore where T : struct, IDisposable
        {
            public readonly History<T> history;

            public VerifiedStateStore(int capacity)
                : this(capacity, capacity) { }

            public VerifiedStateStore(int capacity, int initialWindow)
            {
                history = History<T>.ForTickWindow(capacity, initialWindow);
            }

            public VerifiedStateStore(int capacity, int initialWindow, DenseStateHistory<T> table)
            {
                history = History<T>.InTable(table, capacity, initialWindow);
                inTable = true;
            }

            public override void Clear() => history.Clear();

            public override void Discard() => history.LeaveTable();

            public override bool CanRecycle(int capacity) => history.Capacity == capacity && history.HasEagerBackingStorage;

            public override bool TryMaintainBackingStorage(int maximumPayloadBytes, bool pruneBeforeBaseline, ulong baselineTick,
                out int prunedEntries, out int prunedPayloadBytes, out int allocatedPayloadBytes)
            {
                int entryBytes = System.Runtime.CompilerServices.Unsafe.SizeOf<T>() + sizeof(ulong);
                prunedEntries = pruneBeforeBaseline
                    ? history.PruneBeforeBaseline(baselineTick, Math.Min(VerifiedHistoryEntriesPrunedPerFrame, maximumPayloadBytes / entryBytes))
                    : 0;
                prunedPayloadBytes = prunedEntries * entryBytes;
                bool compacted = history.TryCompactBackingStorage(maximumPayloadBytes - prunedPayloadBytes);
                allocatedPayloadBytes = compacted ? (int)history.BackingStoragePayloadBytes : 0;
                return prunedEntries > 0 || compacted;
            }
        }

        readonly Dictionary<(uint, PredictedComponentID, int), VerifiedStore> _verifiedStores = new ();
        readonly Dictionary<PredictedComponentID, VerifiedStore> _verifiedStoresByComponent = new (PredictionIdComparers.Components);
        readonly List<VerifiedStore> _verifiedStoreMaintenance = new ();
        readonly Dictionary<uint, Stack<VerifiedStore>> _recycledVerifiedStores = new ();
        readonly Dictionary<uint, Stack<VerifiedStore>> _recycledTableVerifiedStores = new ();
        readonly List<PredictedComponentID> _retiredVerifiedComponents = new ();
        readonly HashSet<PredictedComponentID> _retiredVerifiedComponentSet = new (PredictionIdComparers.Components);
        readonly HashSet<PredictedObjectID> _verifiedPieceScratch = new (PredictionIdComparers.Objects);
        int _verifiedStoreMaintenanceCursor;
        const int VerifiedStoresInspectedPerFrame = 8;
        const int VerifiedStoreCompactionPayloadBudget = 64 * 1024;
        const int VerifiedHistoryEntriesPrunedPerFrame = 64;
        const int RetiredVerifiedComponentsReleasedPerFrame = 128;
        const int RecycledVerifiedStoresPerType = 512;
        static readonly ProfilerMarker VerifiedHistoryMaintenanceMarker = new("PredictionManager.VerifiedHistoryMaintenance");
        static readonly ProfilerMarker VerifiedHistoryRebindMarker = new("PredictionManager.VerifiedHistoryRebind");

        public ulong spawnBaselineRecordsTotal { get; private set; }
        public ulong lifecycleEntrantsOmittedTotal { get; private set; }

        internal long verifiedHistoryMaintenanceInspectionsTotal;
        internal long verifiedHistoryMaintainedStoresTotal;
        internal long verifiedHistoryPrunedEntriesTotal;
        internal long verifiedHistoryPrunedPayloadBytesTotal;
        internal long verifiedHistoryCompactedArrayPayloadBytesTotal;
        internal long verifiedHistoryRestoredArrayPayloadBytesTotal;
        internal long verifiedHistoryReleasedStoresTotal;
        internal long verifiedHistoryRecycledStoresTotal;

        internal int verifiedStoreCount => _verifiedStores.Count;

        // The protocol window remains the logical ceiling. Pure clients can discard
        // states before an accepted baseline, and grow if that floor stops advancing.
        // Receiver stores advance on server ticks; delivery delay does not age them.
        // Prediction, verified view sampling and deterministic replay use separate histories.
        private int verifiedStoreCapacity => checked((int)verifiedHistoryWindowTicks);

        private readonly Dictionary<Type, object> _denseStateHistories = new ();
        private readonly Dictionary<Type, object> _verifiedStateTables = new ();

        // One row-per-tick table of predicted states or inputs per type, shared by every identity of it.
        internal DenseStateHistory<T> GetDenseStateHistory<T>(int window) where T : struct
            => GetTable<T>(_denseStateHistories, window);

        // Verified histories advance on server ticks and keep their own rows.
        private DenseStateHistory<T> GetVerifiedStateTable<T>() where T : struct
            => GetTable<T>(_verifiedStateTables, verifiedStoreCapacity);

        private DenseStateHistory<T> GetTable<T>(Dictionary<Type, object> tables, int window) where T : struct
        {
            if (tables.TryGetValue(typeof(T), out var table))
            {
                var existing = (DenseStateHistory<T>)table;
                existing.AllowWindow(window);
                return existing;
            }
            var created = new DenseStateHistory<T>(initialLocalHistoryWindowTicks + 2, window);
            tables.Add(typeof(T), created);
            return created;
        }

        internal History<T> GetVerifiedHistory<T>(PredictedComponentID componentId, out bool created) where T : struct, IDisposable
        {
            return GetVerifiedHistory<T>(componentId, 0, false, out created);
        }

        internal History<T> GetVerifiedHistory<T>(PredictedComponentID componentId, int subKey, out bool created) where T : struct, IDisposable
        {
            return GetVerifiedHistory<T>(componentId, subKey, false, out created);
        }

        // A plain value type may keep its verified history in the world's shared verified table.
        internal History<T> GetVerifiedHistory<T>(PredictedComponentID componentId, bool inTable, out bool created) where T : struct, IDisposable
        {
            return GetVerifiedHistory<T>(componentId, 0, inTable, out created);
        }

        private History<T> GetVerifiedHistory<T>(PredictedComponentID componentId, int subKey, bool inTable, out bool created) where T : struct, IDisposable
        {
            var typeHash = Hasher<T>.stableHash;
            var key = (typeHash, componentId, subKey);

            if (_verifiedStores.TryGetValue(key, out var store))
            {
                created = false;
                var history = ((VerifiedStateStore<T>)store).history;
                using (VerifiedHistoryRebindMarker.Auto())
                    verifiedHistoryRestoredArrayPayloadBytesTotal += history.RestoreEagerBackingStorage(
                        initialLocalHistoryWindowTicks + 2);
                return history;
            }

            int capacity = verifiedStoreCapacity;
            var newStore = TakeRecycledVerifiedStore(typeHash, capacity, inTable) as VerifiedStateStore<T> ??
                           NewVerifiedStateStore<T>(capacity, inTable);
            verifiedHistoryRestoredArrayPayloadBytesTotal += newStore.history.RestoreEagerBackingStorage(
                initialLocalHistoryWindowTicks + 2);
            newStore.typeHash = typeHash;
            newStore.componentId = componentId;
            newStore.subKey = subKey;
            newStore.maintenanceIndex = _verifiedStoreMaintenance.Count;
            _verifiedStoreMaintenance.Add(newStore);
            _verifiedStoresByComponent.TryGetValue(componentId, out var componentHead);
            newStore.nextForComponent = componentHead;
            _verifiedStoresByComponent[componentId] = newStore;
            _verifiedStores[key] = newStore;
            created = true;
            return newStore.history;
        }

        private VerifiedStateStore<T> NewVerifiedStateStore<T>(int capacity, bool inTable) where T : struct, IDisposable
            => inTable
                ? new VerifiedStateStore<T>(capacity, initialLocalHistoryWindowTicks, GetVerifiedStateTable<T>())
                : new VerifiedStateStore<T>(capacity, initialLocalHistoryWindowTicks);

        private VerifiedStore TakeRecycledVerifiedStore(uint typeHash, int capacity, bool inTable)
        {
            var pools = inTable ? _recycledTableVerifiedStores : _recycledVerifiedStores;
            if (!pools.TryGetValue(typeHash, out var recycled))
                return null;

            while (recycled.Count > 0)
            {
                var store = recycled.Pop();
                // A client adopts the server's tick rate from its first full frame.
                if (!store.CanRecycle(capacity))
                {
                    store.Discard();
                    continue;
                }
                verifiedHistoryRecycledStoresTotal++;
                return store;
            }

            return null;
        }

        private void ClearVerifiedStores()
        {
            foreach (var store in _verifiedStores.Values)
                store.Clear();
            _verifiedStores.Clear();
            _verifiedStoresByComponent.Clear();
            _verifiedStoreMaintenance.Clear();
            _recycledVerifiedStores.Clear();
            _recycledTableVerifiedStores.Clear();
            // Every slot belonged to a store dropped above.
            _verifiedStateTables.Clear();
            _retiredVerifiedComponents.Clear();
            _retiredVerifiedComponentSet.Clear();
            _verifiedStoreMaintenanceCursor = 0;
        }

        private void RetireVerifiedStores(PredictedComponentID componentId)
        {
            if (componentId.objectId.instanceId.value == 1 ||
                !_verifiedStoresByComponent.ContainsKey(componentId))
            {
                return;
            }

            if (_retiredVerifiedComponentSet.Add(componentId))
                _retiredVerifiedComponents.Add(componentId);
        }

        private void ReleaseRetiredVerifiedStores()
        {
            int count = _retiredVerifiedComponents.Count;
            if (count == 0)
                return;

            bool pureClient = isClient && !isServer;
            if (pureClient && !hierarchy)
            {
                _retiredVerifiedComponents.Clear();
                _retiredVerifiedComponentSet.Clear();
                return;
            }

            int released = 0;
            int kept = 0;
            bool collectedVerifiedPieces = false;
            bool hasVerifiedTopology = false;

            for (var i = 0; i < count; i++)
            {
                var componentId = _retiredVerifiedComponents[i];
                bool keep;

                if (_instanceMap.ContainsKey(componentId) || !_verifiedStoresByComponent.ContainsKey(componentId))
                {
                    keep = false;
                }
                else if (released >= RetiredVerifiedComponentsReleasedPerFrame ||
                         (hierarchy && hierarchy.ContainsPooledObject(componentId.objectId)))
                {
                    keep = true;
                }
                else if (!pureClient)
                {
                    ReleaseVerifiedStores(componentId);
                    released++;
                    keep = false;
                }
                else
                {
                    if (!collectedVerifiedPieces)
                    {
                        hasVerifiedTopology = hierarchy.CollectVerifiedPieceIds(_verifiedHistoryBaselineFloor, _verifiedPieceScratch);
                        collectedVerifiedPieces = true;
                    }

                    keep = !hasVerifiedTopology || _verifiedPieceScratch.Contains(componentId.objectId);
                    if (!keep)
                    {
                        ReleaseVerifiedStores(componentId);
                        released++;
                    }
                }

                if (keep)
                    _retiredVerifiedComponents[kept++] = componentId;
                else
                    _retiredVerifiedComponentSet.Remove(componentId);
            }

            _retiredVerifiedComponents.RemoveRange(kept, count - kept);
            _verifiedPieceScratch.Clear();
        }

        private void ReleaseVerifiedStores(PredictedComponentID componentId)
        {
            if (!_verifiedStoresByComponent.Remove(componentId, out var store))
                return;

            int capacity = verifiedStoreCapacity;
            while (store != null)
            {
                var next = store.nextForComponent;
                _verifiedStores.Remove((store.typeHash, componentId, store.subKey));
                RemoveFromVerifiedStoreMaintenance(store);
                store.Clear();
                store.nextForComponent = null;
                store.componentId = default;
                verifiedHistoryReleasedStoresTotal++;

                var recycled = store.CanRecycle(capacity) ? RecycledVerifiedStores(store.typeHash, store.inTable) : null;
                if (recycled != null && recycled.Count < RecycledVerifiedStoresPerType)
                    recycled.Push(store);
                else
                    store.Discard();

                store = next;
            }
        }

        internal void PrewarmVerifiedStore<T>(bool inTable = false) where T : struct, IDisposable
        {
            var recycled = RecycledVerifiedStores(Hasher<T>.stableHash, inTable);
            if (recycled.Count < RecycledVerifiedStoresPerType)
                recycled.Push(NewVerifiedStateStore<T>(verifiedStoreCapacity, inTable));
        }

        private Stack<VerifiedStore> RecycledVerifiedStores(uint typeHash, bool inTable = false)
        {
            var pools = inTable ? _recycledTableVerifiedStores : _recycledVerifiedStores;
            if (!pools.TryGetValue(typeHash, out var recycled))
            {
                recycled = new Stack<VerifiedStore>();
                pools.Add(typeHash, recycled);
            }

            return recycled;
        }

        private void RemoveFromVerifiedStoreMaintenance(VerifiedStore store)
        {
            int index = store.maintenanceIndex;
            int last = _verifiedStoreMaintenance.Count - 1;
            var moved = _verifiedStoreMaintenance[last];
            _verifiedStoreMaintenance[index] = moved;
            moved.maintenanceIndex = index;
            _verifiedStoreMaintenance.RemoveAt(last);
            store.maintenanceIndex = -1;
        }

        private void MaintainVerifiedStoreStorage()
        {
            if (!isSpawned || isSimulating || isReplaying)
                return;

            using var maintenanceScope = VerifiedHistoryMaintenanceMarker.Auto();
            ReleaseRetiredVerifiedStores();

            int count = _verifiedStoreMaintenance.Count;
            int remaining = Math.Min(VerifiedStoresInspectedPerFrame, count);
            while (remaining-- > 0)
            {
                if (_verifiedStoreMaintenanceCursor >= count)
                    _verifiedStoreMaintenanceCursor = 0;
                var store = _verifiedStoreMaintenance[_verifiedStoreMaintenanceCursor++];
                verifiedHistoryMaintenanceInspectionsTotal++;
                if (_instanceMap.ContainsKey(store.componentId) ||
                    _retiredVerifiedComponentSet.Contains(store.componentId) ||
                    (hierarchy && hierarchy.ContainsPooledObject(store.componentId.objectId)))
                    continue;

                // Only pure clients have a monotonic baseline floor; server stores serve independent client baselines.
                if (store.TryMaintainBackingStorage(VerifiedStoreCompactionPayloadBudget,
                        isClient && !isServer, _verifiedHistoryBaselineFloor,
                        out int prunedEntries, out int prunedPayloadBytes, out int allocatedPayloadBytes))
                {
                    verifiedHistoryMaintainedStoresTotal++;
                    verifiedHistoryPrunedEntriesTotal += prunedEntries;
                    verifiedHistoryPrunedPayloadBytesTotal += prunedPayloadBytes;
                    verifiedHistoryCompactedArrayPayloadBytesTotal += allocatedPayloadBytes;
                    break;
                }
            }
        }

        bool ShouldRegisterSystem(BuiltInSystems system)
        {
            return (_builtInSystems & system) != 0;
        }

        protected override void OnEarlySpawn()
        {
            _stableLocalPlayerBlocked = false;

            // Host migration: the world kept from the client spawn is adopted in OnSpawned.
            if (_worldKeptForPromotion)
                return;

            RegisterScene();

            tickRate = networkManager.tickModule.tickRate;
            tickDelta = 1f / tickRate;

            hierarchy = ShouldRegisterSystem(BuiltInSystems.Hierarchy) ? RegisterSystem<PredictedHierarchy>() : null;
            players = ShouldRegisterSystem(BuiltInSystems.Players) ? RegisterSystem<PredictedPlayers>() : null;
            physics3d = ShouldRegisterSystem(BuiltInSystems.Physics3D) ? RegisterSystem<Predicted3DPhysics>() : null;
            physics2d = ShouldRegisterSystem(BuiltInSystems.Physics2D) ? RegisterSystem<Predicted2DPhysics>() : null;
            time = ShouldRegisterSystem(BuiltInSystems.Time) ? RegisterSystem<PredictedTime>() : null;
            random = ShouldRegisterSystem(BuiltInSystems.Random) ? RegisterSystem<PredictedRandomSystem>() : null;

            var roots = HashSetPool<GameObject>.Instantiate();
            var pid = -1;

            if (hierarchy)
            {
                for (var i = 0; i < _queue.Count; i++)
                {
                    var queued = _queue[i];
                    var root = queued.GetRoot();

                    if (roots.Add(root))
                    {
                        if (!_poolParent || root.transform.root != _poolParent.transform)
                            hierarchy.ReserveSceneObject(root, pid--);
                    }
                }

                hierarchy.RegisterReservedSceneObjects();
            }

            HashSetPool<GameObject>.Destroy(roots);

            WarnAboutUndiscoveredIdentities();

            _queue.Clear();

            if ((_physicsProvider & PredictionPhysicsProvider.UnityPhysics2D) != 0 ||
                (_physicsProvider & PredictionPhysicsProvider.UnityPhysics3D) != 0)
            {
                Time.fixedDeltaTime = tickDelta;
            }

            PrewarmPooledPredictionState();
        }

        // Undiscovered identities never receive Setup, leaving state uninitialized and callback IDs at zero.
        private void WarnAboutUndiscoveredIdentities()
        {
            var known = HashSetPool<PredictedIdentity>.Instantiate();
            for (var i = 0; i < _queue.Count; i++)
                known.Add(_queue[i]);

            // SortMode was obsoleted in Unity 6.4. Skip the argument in future versions.
            var all =
#if UNITY_6000_4_OR_NEWER
                UnityEngine.Object.FindObjectsByType<PredictedIdentity>();
#else
                UnityEngine.Object.FindObjectsByType<PredictedIdentity>(FindObjectsSortMode.None);
#endif
            for (var i = 0; i < all.Length; i++)
            {
                var identity = all[i];

                if (!identity ||
                    identity.gameObject.scene.handle != gameObject.scene.handle ||
                    identity.transform.root == transform.root ||
                    identity.predictionManager ||
                    known.Contains(identity))
                {
                    continue;
                }

                PurrLogger.LogWarning(
                    $"PredictedIdentity '{identity.name}' ({identity.GetType().Name}) is in the scene but was not discovered during registration. " +
                    "It will never simulate or sync, its state stays uninitialized, and physics events involving it pass a null 'other' to callbacks. " +
                    "Spawn it with PredictionManager.hierarchy.Create, keep it in the scene file, or enable 'includeInstantiatedSceneObjects' in NetworkRules.",
                    identity);
            }

            HashSetPool<PredictedIdentity>.Destroy(known);
        }

        private void RegisterScene()
        {
            var identities = ListPool<PredictedIdentity>.Instantiate();

#if HAS_DISCOVERY_RULE
            SceneObjectsModule.GetScenePredictedIdentities(gameObject.scene, identities, networkManager.networkRules.ShouldIncludeInstantiatedSceneObjects());
#else
            SceneObjectsModule.GetScenePredictedIdentities(gameObject.scene, identities);
#endif

            int count = identities.Count;
            for (var i = 0; i < count; ++i)
            {
                var pid = identities[i];
                _queue.Add(pid);
            }
            ListPool<PredictedIdentity>.Destroy(identities);
        }

        private TickManager _tickManager;

        protected override void OnSpawned()
        {
            if (_worldKeptForPromotion)
            {
                _worldKeptForPromotion = false;
                if (isServer)
                    AdoptWorldAsServer();
                else
                {
                    CleanupAllSystems();
                    OnEarlySpawn();
                }
            }

            HookMigrationRoster(networkManager);

            _tickManager = networkManager.tickModule;
            _tickManager.onPreTick += OnPreTick;
            _tickManager.onPostTick += OnPostTick;
        }

        protected override void OnDespawned()
        {
            ForgetStableLocalPlayer();

            if (_tickManager != null)
            {
                _tickManager.onPreTick -= OnPreTick;
                _tickManager.onPostTick -= OnPostTick;
                _tickManager.tickPacingScale = 1d;
                _tickManager = null;
            }

            // PurrNet promotes a client by despawning its identities as client and spawning them again as
            // server. Keep the simulated world through that so the new host continues the match.
            if (networkManager && networkManager.isPromotingToServer && _systemsCount > 0)
            {
                _worldKeptForPromotion = true;
                return;
            }

            _worldKeptForPromotion = false;
            _migrationRejoiners.Clear();
            CleanupAllSystems();
        }

        private bool _worldKeptForPromotion;

        // Players from the old session that reconnected to this promoted host but do not observe it yet, with the
        // time they stop being waited for. The NetworkManager forgets them once they join; they only observe
        // after loading the scene.
        private readonly Dictionary<PlayerID, double> _migrationRejoiners = new ();
        private NetworkManager _migrationRosterSource;

        // Hooked from the first spawn and kept through the promotion, since a returning player can join before
        // this identity spawns again as server.
        private void HookMigrationRoster(NetworkManager source)
        {
            if (_migrationRosterSource == source)
                return;

            UnhookMigrationRoster();
            _migrationRosterSource = source;
            if (!source)
                return;

            source.onHostMigrationPlayerReturned += OnMigrationPlayerReturned;
            source.onPlayerLeft += OnMigrationPlayerLeft;
        }

        private void UnhookMigrationRoster()
        {
            if (_migrationRosterSource)
            {
                _migrationRosterSource.onHostMigrationPlayerReturned -= OnMigrationPlayerReturned;
                _migrationRosterSource.onPlayerLeft -= OnMigrationPlayerLeft;
            }

            _migrationRosterSource = null;
            _migrationRejoiners.Clear();
        }

        private void OnMigrationPlayerReturned(PlayerID player)
        {
            if (IsObserver(player))
                return;

            var timeout = _migrationRosterSource ? _migrationRosterSource.hostMigrationRejoinTimeout : 0f;
            _migrationRejoiners[player] = timeout > 0
                ? Time.unscaledTimeAsDouble + timeout
                : double.MaxValue;
        }

        private void OnMigrationPlayerLeft(PlayerID player, bool asServer)
        {
            if (asServer)
                _migrationRejoiners.Remove(player);
        }

        /// <summary>
        /// True on a promoted host while a player from the old session has not reconnected yet
        /// (NetworkManager.hostMigrationPendingPlayers), or has reconnected but does not observe this
        /// PredictionManager yet. Treat such a player as present: keep their objects and ownership. How long they
        /// are waited for, each step, is NetworkManager.hostMigrationRejoinTimeout.
        /// </summary>
        public bool IsAwaitingMigrationRejoin(PlayerID player)
        {
            if (!networkManager)
                return false;

            if (networkManager.IsHostMigrationPlayerPending(player))
                return true;

            if (!_migrationRejoiners.TryGetValue(player, out var deadline))
                return false;

            if (IsObserver(player) || Time.unscaledTimeAsDouble >= deadline)
            {
                _migrationRejoiners.Remove(player);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Raised on the promoted host once its predicted world has switched to the server role, before the
        /// first server tick.
        /// </summary>
        public event Action onPromotedToServer;

        /// <summary>
        /// Host migration: the state this client currently has becomes the authoritative state. Every object
        /// keeps its id, owner and state; only the networking session and the role-dependent setup restart.
        /// Returning clients receive it as a full frame like any late joiner.
        /// </summary>
        private void AdoptWorldAsServer()
        {
            cachedIsServer = true;
            isVerified = false;
            isReplaying = false;
            isSimulating = false;
            isCatchingUpFrames = false;
            _awaitingFullFrame = false;
            _pauseAdvanceTicks = 0;
            localTickInContext = localTick;

            for (var i = _replayFrozenSystems.Count - 1; i >= 0; i--)
            {
                var frozen = _replayFrozenSystems[i];
                if (frozen)
                    frozen.OnReplayEnd();
            }
            _replayFrozenSystems.Clear();

            ResetSessionState();

            for (var i = 0; i < _systemsCount; i++)
            {
                var system = _systems[i];
                try
                {
                    system.PromoteToServer(this);
                    system.lastVerifiedTick = localTick;
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }

            try
            {
                onPromotedToServer?.Invoke();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        protected override void OnDestroy()
        {
            ForgetStableLocalPlayer();
            UnhookMigrationRoster();
            base.OnDestroy();

            foreach (var packer in _clientFrames)
                packer.Dispose();
            _clientFrames.Clear();
            _hostView = false;

            if (_tickManager != null)
            {
                _tickManager.onPreTick -= OnPreTick;
                _tickManager.onPostTick -= OnPostTick;
                _tickManager.tickPacingScale = 1d;
            }

            if (_pools != null)
            {
                _pools.Dispose();
                _pools = null;
            }

            DisposeCachedInputPayload();
            DisposeSharedStateSections();
            ClearUploadedInputs();
        }

        private void CleanupAllSystems()
        {
            if (hierarchy)
                hierarchy.Cleanup();

            for (var i = _systemsCount - 1; i >= 0; i--)
            {
                if (_systems[i])
                    Destroy(_systems[i]);
            }

            _instanceMap.Clear();
            _instanceMapVersion++;
            _queue.Clear();
            _systems.Clear();
            _replayFrozenSystems.Clear();
            _systemsCount = 0;
            _inputHistorySystems = 0;
            _deterministicSystemsCount = 0;
            _softCorrectionReplaySimulatingCount = 0;
            _lastPolicySyncEpoch = -1;
            _nextSystemId = 0;
            localTick = 1;
            localTickInContext = 1;
            ResetSessionState();
        }

        // Everything tied to one network session but not to the simulated world itself.
        private void ResetSessionState()
        {
            _nextHistoryResyncRequestAt = 0;
            _historyResyncPending = false;
            _historyResyncRequiredAfterTick = 0;
            _applyingFrameServerTick = 0;
            _historyResyncServedAt.Clear();
            _preparedDesyncHeals.Clear();
            _physicsEventTraceCount = 0;
            DisposeInputBlockCache();
            DisposeLifecycleHistory();
            ClearVerifiedInputTranscript();
            DropCarriedInputs();
            DisposeCachedInputPayload();
            DisposeSharedStateSections();
            ClearUploadedInputs();
            ResetLagCompensation();
            foreach (var queue in _clientTicks.Values)
                queue.Clear();
            _clientTicks.Clear();
            _pendingFullSync.Clear();
            foreach (var packer in _clientFrames)
                packer.Dispose();
            _clientFrames.Clear();
            _hostView = false;
            _verifiedServerTick = 0;
            ResetRelayViewTimeline();
            _verifiedHistoryBaselineFloor = 0;
            _frameApplyHadBaselineFailure = false;
            _lastPerformanceReconcileTime = double.NegativeInfinity;
            _ackedServerTick = 0;
            _lastWrittenFrameTick = 0;
            ClearCheckpointDelivery();
            _recordDecodeQuarantine.Clear();
            _recordFailureLogAt.Clear();
            _pauseAdvanceTicks = 0;
            _lastFrameLocalTick = 0;
            _frameOutageEndTick = 0;
            _latestFrameServerTick = 0;
            _inputStarved = false;
            _inputAckTick = 0;
            _frameInputMargin = 0;
            _frameInputMarginTick = 0;
            _hasFrameInputMargin = false;
            _leadAdjustGateTick = 0;
            _frameInputSlackMs = 0;
            _frameInputSlackServerTick = 0;
            _frameInputSlackInputTick = 0;
            _serverSendsInputSlack = false;
            _serverTickBoundaryTime = 0;
            lastInputSlackMs = 0;
            leadJumpsTotal = 0;
            leadPausesTotal = 0;
            minLeadSnapsTotal = 0;
            starvationJumpsTotal = 0;
            ResetSlackController();
            fullFramesSentTotal = 0;
            deltaSectionDeleteBitsTotal = 0;
            deltaSectionHierarchyBitsTotal = 0;
            deltaSectionInputBitsTotal = 0;
            deltaSectionStateBitsTotal = 0;
            deltaFramesWrittenTotal = 0;
            deltaFrameBytesTotal = 0;
            maxDeltaFrameBytes = 0;
            fullFrameBytesTotal = 0;
            renderPhaseFrameAppliesTotal = 0;
            tickPhaseFrameAppliesTotal = 0;
            maxFrameApplyAgeFrames = 0;
            refreshViewLatchOnly = false;
            ClearVerifiedStores();
            ClearVisibilityReplication();
            while (_deltas.Count > 0)
                _deltas.Dequeue().Dispose();
        }

        private uint _nextSystemId;

        public T RegisterSystem<T>() where T : PredictedIdentity
        {
            var system = gameObject.AddComponent<T>();
            system.hideFlags = HideFlags.NotEditable;
            if (cachedIsServer)
                system.OnPreSetup();
            RegisterInstance(system, new PredictedObjectID(1), _nextSystemId++, null);
            return system;
        }

        public void RegisterInstance(GameObject go, PredictedObjectID objectID, PlayerID? owner, bool reset, bool triggedOnRemovedFromPool)
            => RegisterInstance(go, objectID, owner, reset, triggedOnRemovedFromPool, false);

        internal void RegisterInstance(GameObject go, PredictedObjectID objectID, PlayerID? owner, bool reset,
            bool triggedOnRemovedFromPool, bool sameSpawn)
        {
            var components = ListPool<PredictedIdentity>.Instantiate();
            go.GetComponents(components);
            int count = components.Count;

            for (uint i = 0; i < count; i++)
            {
                var component = components[(int)i];

                if (!_systems.Contains(component))
                {
                    var componentId = new PredictedComponentID(objectID, i);
                    bool sameId = component.id.Equals(componentId);
                    bool sameLogicalObject = !component.isFreshSpawn &&
                                             (sameId || sameSpawn) &&
                                             component.owner == owner;
                    bool preserveState = !reset && sameLogicalObject;
                    bool recycledForNewId = !reset && !component.isFreshSpawn && !sameLogicalObject;
                    var incomingPolicy = component.ResolveEffectivePredictionPolicyForSetup(owner, this);
                    bool preserveSoftState = preserveState &&
                                             component.previousRegisteredEffectivePredictionPolicy == PredictionPolicy.SoftCorrection &&
                                             incomingPolicy == PredictionPolicy.SoftCorrection;

                    if (!preserveSoftState)
                        component.OnPreSetup();
                    if (reset || recycledForNewId)
                         component.ResetState();
                    if (triggedOnRemovedFromPool)
                        component.TriggerOnRemovedFromPool();
                    component.SetContinuesSpawnOnSetup(!reset && sameLogicalObject);
                    try
                    {
                        RegisterInstance(component, objectID, i, owner, preserveSoftState);
                    }
                    finally
                    {
                        component.SetContinuesSpawnOnSetup(false);
                    }
                }
            }

            ListPool<PredictedIdentity>.Destroy(components);
        }

        // Every simulated identity enters and leaves this scope each tick. Plain fields keep the
        // swap in registers instead of round-tripping a nullable through memory.
        private PredictedComponentID _spawnCreatorId;
        private bool _hasSpawnCreator;

        internal PredictedComponentID? spawnCreator => _hasSpawnCreator ? _spawnCreatorId : null;

        internal uint spawnPass { get; private set; }

        internal struct SpawnCreatorScope
        {
            internal PredictedComponentID id;
            internal bool has;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal SpawnCreatorScope EnterSpawnCreator(PredictedComponentID creator)
        {
            var previous = new SpawnCreatorScope { id = _spawnCreatorId, has = _hasSpawnCreator };
            _spawnCreatorId = creator;
            _hasSpawnCreator = true;
            return previous;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal void ExitSpawnCreator(in SpawnCreatorScope previous)
        {
            _spawnCreatorId = previous.id;
            _hasSpawnCreator = previous.has;
        }

        public void UnregisterInstance(GameObject go, bool reset, bool destroyEvent)
        {
            if (!go)
                return;

            var components = ListPool<PredictedIdentity>.Instantiate();
            go.GetComponents(components);

            for (var i = 0; i < components.Count; i++)
            {
                if (components[i].hideFlags != HideFlags.NotEditable)
                {
                    UnregisterInstance(components[i]);
                    if (reset)
                        components[i].ResetState();
                    if (destroyEvent)
                        components[i].TriggerDestroyedEvent();
                }
            }

            ListPool<PredictedIdentity>.Destroy(components);
        }

        public void UnregisterPooledInstance(GameObject go)
        {
            if (!go) return;

            var components = ListPool<PredictedIdentity>.Instantiate();
            go.GetComponentsInChildren(true, components);

            for (var i = 0; i < components.Count; i++)
            {
                UnregisterInstance(components[i]);
                components[i].TriggerDestroyedEvent();
                components[i].TriggerOnPooledEvent();
            }

            ListPool<PredictedIdentity>.Destroy(components);
        }

        readonly Dictionary<PredictedComponentID, PredictedIdentity> _instanceMap = new (PredictionIdComparers.Components);

        public bool TryGetIdentity(PredictedComponentID id, out PredictedIdentity instance)
        {
            return _instanceMap.TryGetValue(id, out instance);
        }

        public PredictedIdentity GetIdentity(PredictedComponentID id)
        {
            return _instanceMap.GetValueOrDefault(id);
        }

        private void RegisterInstance(PredictedIdentity system, PredictedObjectID objectId, uint componentId, PlayerID? owner, bool preserveState = false)
        {
            if (!isSpawned)
            {
                _queue.Add(system);
                return;
            }

            var pid = new PredictedComponentID(objectId, componentId);
            _instanceMap[pid] = system;
            _instanceMapVersion++;
            system.SetSoftCorrectionReplaySimulation(false);
            system.SetSkipReplaySpawnInitialization(false);
            system.SetPreserveStateOnSetup(preserveState);
            try
            {
                system.Setup(networkManager, this, pid, owner);
                system.CompletePredictionPolicySetup();
            }
            finally
            {
                system.CancelPendingPredictionPolicySetup();
                system.SetPreserveStateOnSetup(false);
            }

            var myObjId = pid.objectId.instanceId.value;
            var myCompId = pid.componentId.value;
            int posToInsert = _systemsCount;

            if (_systemsCount > 0)
            {
                var lastId = _systems[_systemsCount - 1].id;
                var lastObjId = lastId.objectId.instanceId.value;
                if (lastObjId > myObjId || (lastObjId == myObjId && lastId.componentId.value > myCompId))
                {
                    int lo = 0;
                    int hi = _systemsCount - 1;
                    while (lo < hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        var midId = _systems[mid].id;
                        var midObjId = midId.objectId.instanceId.value;
                        if (midObjId > myObjId || (midObjId == myObjId && midId.componentId.value > myCompId))
                            hi = mid;
                        else
                            lo = mid + 1;
                    }
                    posToInsert = lo;
                }
            }

            _systems.Insert(posToInsert, system);
            ++_systemsCount;
            if (system.hasInput)
                ++_inputHistorySystems;
            if (system.isDeterministic)
                ++_deterministicSystemsCount;

            if (isReplaying && system.UsesSoftCorrectionTimeline() && !preserveState)
            {
                system.OnReplayEnd();
                system.SetSoftCorrectionReplaySimulation(true);
                ++_softCorrectionReplaySimulatingCount;
            }
            else if (isReplaying && preserveState && system.UsesSoftCorrectionTimeline())
            {
                system.SetSkipReplaySpawnInitialization(true);
            }
        }

        private int _deterministicSystemsCount;
        private int _softCorrectionReplaySimulatingCount;
        private int _lastPolicySyncEpoch = -1;
        private uint _lastPolicySyncRevision;
        private readonly List<PredictedIdentity> _ownedInputScratch = new ();

        public void UnregisterInstance(PredictedIdentity predictedIdentity)
        {
            int systemIndex = _systems.IndexOf(predictedIdentity);
            if (systemIndex >= 0)
                HandleVisibilitySystemRemoved(predictedIdentity);

            // An expired pooled instance may share its old ID with a live replacement.
            if (_instanceMap.TryGetValue(predictedIdentity.id, out var mapped) &&
                ReferenceEquals(mapped, predictedIdentity))
            {
                _instanceMap.Remove(predictedIdentity.id);
                _instanceMapVersion++;
                NoteInputControlEnded(predictedIdentity);
                _recordDecodeQuarantine.Remove(predictedIdentity.id);
                _recordFailureLogAt.Remove(predictedIdentity.id);
                RetireVerifiedStores(predictedIdentity.id);
            }

            if (systemIndex >= 0)
            {
                _systems.RemoveAt(systemIndex);
                --_systemsCount;
                if (predictedIdentity.hasInput)
                    --_inputHistorySystems;
                if (predictedIdentity.isDeterministic)
                    --_deterministicSystemsCount;
                if (predictedIdentity.IsSoftCorrectionReplaySimulating() && _softCorrectionReplaySimulatingCount > 0)
                    --_softCorrectionReplaySimulatingCount;
                predictedIdentity.RecordCompletedRegistrationPolicy();
            }
        }

        protected override void OnObserverRemoved(PlayerID player)
        {
            RemoveViewer(player);
        }

        private bool _hostView;

        private void RefreshHostView()
        {
            var local = localPlayer;
            bool keeps = networkManager && networkManager.keepsHostView && local.HasValue && IsObserver(local.Value);

            if (keeps == _hostView)
                return;

            _hostView = keeps;

            if (keeps)
                _pendingFullSync.Add(PlayerID.hostView);
            else RemoveViewer(PlayerID.hostView);
        }

        private void RemoveViewer(PlayerID player)
        {
            if (hierarchy)
                hierarchy.networkMirror.RemovePlayer(player);
            if (_clientTicks.Remove(player, out var input))
                input.Clear();
            _pendingFullSync.RemoveAll(pending => pending == player);
            RemovePlayerVisibility(player);
            RemovePlayerLagCompensationOffsets(player);

            var frames = _clientFrames.Count;
            for (var i = 0; i < frames; i++)
            {
                if (_clientFrames[i].player == player)
                {
                    _clientFrames[i].Dispose();
                    _clientFrames.RemoveAt(i);
                    break;
                }
            }
        }

        protected override void OnPreObserverAdded(PlayerID player)
        {
            if (player == localPlayer || player.isBot)
                return;

            if (localTick == 1)
                OnPreTick();
        }

        readonly List<PlayerID> _pendingFullSync = new ();

        protected override void OnObserverAdded(PlayerID player)
        {
            if (player == localPlayer)
            {
                if (hierarchy)
                    hierarchy.networkMirror.AddHostPlayer(player);
                return;
            }

            if (player.isBot)
                return;

            _pendingFullSync.Add(player);
        }

        private void FlushPendingFullSyncs()
        {
            for (var p = 0; p < _pendingFullSync.Count; p++)
            {
                var player = _pendingFullSync[p];

                var found = false;
                for (var i = 0; i < _clientFrames.Count; i++)
                {
                    var clientFrame = _clientFrames[i];
                    if (!clientFrame.player.Equals(player))
                        continue;

                    // A repeated observer notification restarts this peer's stream from a full frame.
                    clientFrame.requiresFullCheckpoint = true;
                    clientFrame.fullFrame = false;
                    clientFrame.preparedFrameTick = 0;
                    clientFrame.preparedBaselineTick = 0;
                    clientFrame.preparedVisibilityTick = 0;
                    _clientFrames[i] = clientFrame;
                    found = true;
                    break;
                }

                if (found)
                    continue;

                _clientTicks[player] = new InputQueue();
                ClearDesyncTrackingForPlayer(player);

                _clientFrames.Add(new PlayerPacker
                {
                    player = player,
                    packer = BitPackerPool.Get(),
                    requiresFullCheckpoint = true
                });
            }

            _pendingFullSync.Clear();
        }

        private void ReadFullFrame(BitPacker frame, ulong stateTick, ulong inputTick, ulong serverTick)
        {
            localTickInContext = serverTick;
            int frameEndBit = frame.positionInBits;
            frame.ResetPositionAndMode(true);

            tickRate = Packer<PackedInt>.Read(frame);
            tickDelta = Packer<float>.Read(frame);
            _sessionSeed = Packer<uint>.Read(frame);

            ReadVisibilityDeleteSection(frame);
            ReadAddressedHierarchyRecord(frame, stateTick, 0, serverTick, true);
            ReadAddressedStateRecords(frame, stateTick, 0, serverTick, true, false);
            ReadAddressedFirstInputSection(frame, inputTick);
            using var eventHistory = ReadPhysicsEventHistory(frame, serverTick, 0, true, frameEndBit);
            ReadAddressedStateRecords(frame, stateTick, 0, serverTick, true, true);

            SyncTransforms();
            PredictionPerformanceTelemetry.StateRestored(this);
        }

        readonly List<PlayerPacker> _clientFrames = new (16);

        public bool cachedIsServer { get; private set; }

        // Once a spawned manager resolves its local player, that player stays fixed until the
        // manager despawns, so ownership checks compare against this copy instead of going
        // through the network identity on every call.
        internal bool hasStableLocalPlayer;
        internal ulong stableLocalPlayerId;
        private bool _stableLocalPlayerBlocked;

        internal void KeepStableLocalPlayer(PlayerID player)
        {
            if (_stableLocalPlayerBlocked)
                return;
            if (!hasStableLocalPlayer || stableLocalPlayerId != player.id.value)
                SimulationSkipEpoch.value++;
            stableLocalPlayerId = player.id.value;
            hasStableLocalPlayer = true;
        }

        // Despawn and destroy change what IsOwner answers, and a check made while they run must
        // not cache the player again until the next spawn.
        private void ForgetStableLocalPlayer()
        {
            if (hasStableLocalPlayer)
                SimulationSkipEpoch.value++;
            hasStableLocalPlayer = false;
            _stableLocalPlayerBlocked = true;
        }

        private void OnPreTick()
        {
            cachedIsServer = isServer;
            SendPendingHistoryResyncRequest();
            localTickInContext = localTick;

            if (cachedIsServer && _tickManager != null)
                _serverTickBoundaryTime = _tickManager.lastTickTime;

            if (!cachedIsServer && _pauseAdvanceTicks > 0)
            {
                _pauseAdvanceTicks--;
                RecordColliderTick(localTick);
                return;
            }

            using var performance = PredictionPerformanceTelemetry.BeginPass(this, PredictionPassKind.Forward);
            var myPlayer = isSpawned ? localPlayer ?? default : default;
            var cachedIsClient = isClient;

            isSimulating = true;
            if (cachedIsServer)
                isVerified = true;

            if (cachedIsServer)
                PrepareInputs();

            if (cachedIsClient)
            {
                RecordLocalViewOffset(localTick);
                if (!cachedIsServer)
                    RecordLocalRelayOffset(localTick);
            }

            _ownedInputScratch.Clear();

            if (_inputHistorySystems > 0)
            {
                uint preRev = _systems.revision;
                for (var i = 0; i < _systemsCount; i++)
                {
                    var system = _systems[i];
                    if (!system.hasInput)
                        continue;
                    bool controller = system.IsOwner(myPlayer, cachedIsServer);
                    if (controller && !cachedIsServer)
                        _ownedInputScratch.Add(system);
                    system.PrepareInput(cachedIsServer, controller, localTick, _extrapolateMissingInputs);
                }

                // Input preparation can insert new identities before the current iteration index.
                if (_systems.revision != preRev)
                {
                    for (var i = 0; i < _systemsCount; i++)
                    {
                        var system = _systems[i];
                        if (!system.hasInput || system.HasInputAt(localTick))
                            continue;
                        bool controller = system.IsOwner(myPlayer, cachedIsServer);
                        if (controller && !cachedIsServer)
                            _ownedInputScratch.Add(system);
                        system.PrepareInput(cachedIsServer, controller, localTick, _extrapolateMissingInputs);
                    }
                }
            }

            if (!cachedIsServer)
            {
                int epoch = SimulationSkipEpoch.value;
                uint rev = _systems.revision;
                if (_lastPolicySyncEpoch != epoch || _lastPolicySyncRevision != rev)
                {
                    _lastPolicySyncEpoch = epoch;
                    _lastPolicySyncRevision = rev;
                    for (var i = 0; i < _systemsCount; i++)
                        _systems[i].SynchronizeEffectivePredictionPolicy();
                }
            }

            using (SaveHistoryMarker.Auto())
            {
                for (var i = 0; i < _systemsCount; i++)
                {
                    var system = _systems[i];
                    if (!system.isEventHandler)
                        system.RunSaveState(localTick);
                }
            }

            if (cachedIsServer)
            {
                using (WriteFrameOnServerMarker.Auto())
                {
                    RefreshHostView();
                    if (_pendingFullSync.Count > 0)
                        FlushPendingFullSyncs();
                    CaptureInputHistory(localTick);
                    CaptureLifecycleHistory(localTick);
                    CapturePhysicsEventHierarchy(localTick);
                    _lastWrittenFrameTick = localTick;
                    WriteInitialFrameToOthers();
                }

                if (onServerTickReady != null)
                {
                    try
                    {
                        onServerTickReady(localTick);
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                    }
                }
            }

            float delta = this.tickDelta;

            if (time)
                delta *= time.timeScale;

            spawnPass++;
            long prepareStarted = performance.Timestamp();
            using (SimulateInputsMarker.Auto())
            {
                try
                {
                    PrepareSimulationInputs(localTick, delta);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }

            performance.PrepareDone(prepareStarted);
            long simulateStarted = performance.Timestamp();
            var simulateMarker = SimulateMarker.Auto();
            try
            {
                SimulateSystems(localTick, delta);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                simulateMarker.Dispose();
            }

            performance.SimulateDone(simulateStarted);
            DoPhysicsPass(performance);

            long lateStarted = performance.Timestamp();
            var lateSimulateMarker = LateSimulateMarker.Auto();
            try
            {
                for (var i = 0; i < _systemsCount; i++)
                {
                    if (_systems.Runs(i, PredictedIdentity.LateSimulatePhase))
                        _systems[i].RunLateSimulateTick(delta);
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                lateSimulateMarker.Dispose();
            }
            performance.LateDone(lateStarted);

            var eventHandlers = _systems.eventHandlers;
            if (eventHandlers.Count > 0)
            {
                using (SaveHistoryMarker.Auto())
                {
                    for (var i = 0; i < eventHandlers.Count; i++)
                        eventHandlers[i].RunSaveState(localTick);
                }
            }

            if (cachedIsServer)
            {
                using (WriteFrameOnServerMarker.Auto())
                {
                    for (var i = 0; i < _systemsCount; i++)
                        _systems[i].lastVerifiedTick = localTick;
                    CapturePhysicsEventState(localTick);
                    WriteEventHandles();
                    DispatchPreparedServerFrames();
                }
            }

            try
            {
                for (var i = 0; i < _systemsCount; i++)
                {
                    if (_systems.Runs(i, PredictedIdentity.PostSimulatePhase))
                        _systems[i].RunPostSimulate();
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }

            if (cachedIsServer)
                FinalizeTickOnServer(cachedIsClient);
            else FinalizeInputOnClientList(_ownedInputScratch);

            isSimulating = false;

            localTick += 1;
            localTickInContext = localTick;
            RecordColliderTick(localTick);
        }

        private void PrepareInputs()
        {
            foreach (var (player, queue) in _clientTicks)
            {
                if (queue.byTick.Remove(localTick, out var entry))
                {
                    RecordViewOffset(player, localTick, entry.viewOffset);
                    RecordRelayOffset(player, localTick, entry.relayOffset);
                    HandleIncomingInput(entry, player, queue);
                    entry.Dispose();
                    queue.lastConsumedTick = localTick;
                }

                if (queue.Count > 0)
                    PruneStaleInputs(queue);
            }
        }

        private static readonly List<ulong> _staleInputScratch = new ();

        private void PruneStaleInputs(InputQueue queue)
        {
            _staleInputScratch.Clear();

            foreach (var tick in queue.byTick.Keys)
            {
                if (tick <= localTick)
                    _staleInputScratch.Add(tick);
            }

            for (var i = 0; i < _staleInputScratch.Count; i++)
            {
                if (queue.byTick.Remove(_staleInputScratch[i], out var stale))
                    stale.Dispose();
            }
        }

        private const int InputMtu = 960;
        internal const ulong MaxInputWindow = 32;

        // Retain at least 1.6 seconds of history to cover ACK round-trip delay at higher tick rates.
        internal static ulong VerifiedHistoryWindowTicks(int rate)
            => (ulong)Math.Max((long)MaxInputWindow, (Math.Max(1L, rate) * 8 + 4) / 5);

        internal ulong verifiedHistoryWindowTicks => VerifiedHistoryWindowTicks(tickRate);

        internal ulong acceptedHistoryBaselineFloor => _verifiedHistoryBaselineFloor;

        // Local client timelines grow if ACKs stall or prediction runs further ahead.
        // Clients also start receiver stores small; their full protocol ceiling is unchanged.
        internal int initialLocalHistoryWindowTicks => isServer
            ? checked((int)verifiedHistoryWindowTicks)
            : Math.Max(16, (tickRate + 3) / 4);

        private const double InputResendIntervalSeconds = 0.02;
        // Copies sent after the input slack window cannot beat the server simulation deadline.
        internal static ulong InputRedundancyTicks(int tickRate)
        {
            var ticks = (ulong)(2 * InputMarginTargetTicks(tickRate) + 1);
            if (ticks < 4)
                ticks = 4;
            return ticks > MaxInputWindow ? MaxInputWindow : ticks;
        }

        private int _inputHistorySystems;

        /// <summary>
        /// Number of registered input-bearing systems. Every authoritative input is retained for verification.
        /// Diagnostic only.
        /// </summary>
        public int inputHistorySystems => _inputHistorySystems;

        /// <summary>
        /// The upload loss-burst redundancy window in ticks at the current tick rate.
        /// Diagnostic only.
        /// </summary>
        public ulong inputRedundancyTickCount => InputRedundancyTicks(tickRate);

        private ulong _inputAckTick;

        private BitPacker _cachedInputPayload;
        private ulong _cachedInputFirstTick;
        private uint _cachedInputTickCount;
        private bool _cachedInputFragmented;
        private double _lastInputSendTime;

        private readonly Dictionary<PredictedComponentID, int> _uploadPreviousInputIndex = new(PredictionIdComparers.Components);
        private readonly Dictionary<PredictedComponentID, int> _receivePreviousInputIndex = new(PredictionIdComparers.Components);
        private readonly ContentIndex _uploadContentIndex = new();

        private static void IndexInputSpans(List<InputHistorySpan> spans, Dictionary<PredictedComponentID, int> indices)
        {
            indices.Clear();
            for (int i = 0; i < spans.Count; i++)
                indices.TryAdd(spans[i].id, i);
        }

        // Stable rosters keep each input at the same ordinal, so index the previous tick only
        // when an entry moved.
        internal static bool TryFindPreviousInputSpan(List<InputHistorySpan> previous, int ordinal,
            PredictedComponentID id, Dictionary<PredictedComponentID, int> indices, ref bool indexed, out int index)
        {
            if (ordinal < previous.Count && previous[ordinal].id.Equals(id))
            {
                index = ordinal;
                return true;
            }

            if (!indexed)
            {
                IndexInputSpans(previous, indices);
                indexed = true;
            }

            return indices.TryGetValue(id, out index);
        }

        private void CacheInputPayload(ulong firstTick, uint tickCount, BitPacker payload)
        {
            if (_cachedInputPayload == null)
                _cachedInputPayload = BitPackerPool.Get();
            else
                _cachedInputPayload.ResetPositionAndMode(false);
            _cachedInputPayload.WriteBitsWithoutConsumingIt(payload, payload.positionInBits);
            _cachedInputFirstTick = firstTick;
            _cachedInputTickCount = tickCount;
            _cachedInputFragmented = payload.positionInBytes >= InputMtu;
        }

        private void DisposeCachedInputPayload()
        {
            _cachedInputPayload?.Dispose();
            _cachedInputPayload = null;
            _cachedInputTickCount = 0;
            _lastInputSendTime = 0;
        }

        private void ResendCachedInput()
        {
            if (_cachedInputPayload == null || _cachedInputTickCount == 0)
                return;

            var now = Time.unscaledTimeAsDouble;
            if (now - _lastInputSendTime < InputResendIntervalSeconds)
                return;

            _lastInputSendTime = now;

            using var payload = BitPackerPool.Get();
            payload.WriteBitsWithoutConsumingIt(_cachedInputPayload, _cachedInputPayload.positionInBits);

            if (_cachedInputFragmented)
                SendInputToServerFragmented(_cachedInputFirstTick, (byte)_cachedInputTickCount,
                    unchecked((long)(_ackedServerTick - _cachedInputFirstTick)), payload);
            else SendInputToServer(_cachedInputFirstTick, (byte)_cachedInputTickCount,
                    unchecked((long)(_ackedServerTick - _cachedInputFirstTick)), payload);

            inputSendsTotal++;
            inputBytesSentTotal += (ulong)payload.positionInBytes;
            inputTicksSentTotal += _cachedInputTickCount;
        }

        // Kept for reflection-based upload tests that pass DisposableList<PredictedIdentity>.
        private void FinalizeInputOnClient(DisposableList<PredictedIdentity> ownedIdentities)
            => FinalizeInputOnClientList(ownedIdentities.list);

        private void FinalizeInputOnClientList(List<PredictedIdentity> ownedIdentities)
        {
            try
            {
                for (var systemIdx = 0; systemIdx < _systemsCount; systemIdx++)
                {
                    if (_systems.RunsExtra(systemIdx, PredictedIdentity.GetUnityStatePhase))
                        _systems[systemIdx].RunGetLatestUnityState();
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }

            ulong firstTick = _inputAckTick + 1;

            if (localTick >= MaxInputWindow && firstTick < localTick - MaxInputWindow + 1)
                firstTick = localTick - MaxInputWindow + 1;

            var redundancy = InputRedundancyTicks(tickRate);
            ulong cappedFirstTick = localTick >= redundancy ? localTick - redundancy + 1 : firstTick;
            if (cappedFirstTick < firstTick)
                cappedFirstTick = firstTick;

            firstTick = cappedFirstTick;

            if (firstTick > localTick)
                firstTick = localTick;

            using var payload = BitPackerPool.Get();
            PrepareUploadTickBlocks();

            uint tickCount = 0;
            uint previousViewOffset = 0;
            uint previousRelayOffset = 0;
            UploadTickBlock previous = null;

            for (ulong tick = firstTick; tick <= localTick; tick++)
            {
                var entry = GetUploadTickBlock(tick, ownedIdentities);
                RecordUploadedInputs(tick, entry.block, entry.spans);

                // The window's first tick has no predecessor in the payload, so it cannot repeat.
                BitPacker wire = entry.standalone;
                if (previous != null)
                {
                    if (entry.relativeBaseStamp != previous.stamp)
                    {
                        EncodeUploadWire(entry, previous, entry.relative);
                        entry.relativeBaseStamp = previous.stamp;
                    }
                    wire = entry.relative;
                }

                int blockBits = wire.positionInBits;
                WriteViewOffset(payload, GetUploadViewOffset(tick), ref previousViewOffset);
                WriteRelayOffset(payload, GetUploadRelayOffset(tick), ref previousRelayOffset);
                Packer<PackedUInt>.Write(payload, (uint)blockBits);
                payload.WriteBitsWithoutConsumingIt(wire, blockBits);
                tickCount += 1;
                previous = entry;
            }

            CacheInputPayload(firstTick, tickCount, payload);
            _lastInputSendTime = Time.unscaledTimeAsDouble;

            if (payload.positionInBytes >= InputMtu)
                SendInputToServerFragmented(firstTick, (byte)tickCount,
                    unchecked((long)(_ackedServerTick - firstTick)), payload);
            else SendInputToServer(firstTick, (byte)tickCount,
                    unchecked((long)(_ackedServerTick - firstTick)), payload);

            inputSendsTotal++;
            inputBytesSentTotal += (ulong)payload.positionInBytes;
            inputTicksSentTotal += tickCount;
        }

        // Upload windows overlap by all but one tick and a tick's inputs are final once it has
        // run, so each tick is encoded once with the roster it ran with and resent unchanged.
        // The server decodes an upload against the newest tick it already accepted, so a sent
        // tick must never be rebuilt: an owned roster change only shapes the ticks after it.
        private sealed class UploadTickBlock
        {
            public ulong tick;
            public bool valid;
            public uint stamp;
            public uint relativeBaseStamp;
            public readonly BitPacker block = new (64);
            public readonly List<InputHistorySpan> spans = new ();
            // Per span, the nearest earlier span of this tick with identical bits, or -1.
            public readonly List<int> sameAs = new ();
            public readonly BitPacker standalone = new (64);
            public readonly BitPacker relative = new (64);
        }

        private UploadTickBlock[] _uploadTickBlocks;
        private uint _uploadTickBlockStamp;

        private void PrepareUploadTickBlocks()
        {
            if (_uploadTickBlocks != null)
                return;

            _uploadTickBlocks = new UploadTickBlock[MaxInputWindow + 1];
            for (var i = 0; i < _uploadTickBlocks.Length; i++)
                _uploadTickBlocks[i] = new UploadTickBlock();
        }

        private void InvalidateUploadTickBlocks()
        {
            if (_uploadTickBlocks == null)
                return;
            for (var i = 0; i < _uploadTickBlocks.Length; i++)
                _uploadTickBlocks[i].valid = false;
        }

        private UploadTickBlock GetUploadTickBlock(ulong tick, List<PredictedIdentity> owned)
        {
            var entry = _uploadTickBlocks[(int)(tick % (ulong)_uploadTickBlocks.Length)];
            if (entry.valid && entry.tick == tick)
                return entry;

            entry.tick = tick;
            entry.valid = true;
            entry.stamp = ++_uploadTickBlockStamp;
            entry.relativeBaseStamp = 0;
            entry.block.ResetPositionAndMode(false);
            entry.spans.Clear();
            entry.sameAs.Clear();
            _uploadContentIndex.Clear();

            for (var ownedIdx = 0; ownedIdx < owned.Count; ownedIdx++)
            {
                var identity = owned[ownedIdx];
                if (identity && identity.hasInput)
                {
                    int origin = entry.block.positionInBits;
                    identity.WriteFirstInput(tick, entry.block);
                    int length = entry.block.positionInBits - origin;
                    var bits = new BitData(entry.block, origin, length);
                    ulong hash = InputHistoryDelta.Hash(in bits);
                    int sameAs = -1;
                    if (_uploadContentIndex.TryGetValue(hash, out int candidate))
                    {
                        var earlier = entry.spans[candidate];
                        if (new BitData(entry.block, earlier.bitOrigin, earlier.bitLength).Equals(bits))
                            sameAs = candidate;
                    }
                    _uploadContentIndex.Set(hash, entry.spans.Count);
                    entry.sameAs.Add(sameAs);
                    entry.spans.Add(new InputHistorySpan
                    {
                        id = identity.id,
                        bitOrigin = origin,
                        bitLength = length
                    });
                }
            }

            EncodeUploadWire(entry, null, entry.standalone);
            return entry;
        }

        // A tick that follows another in the same upload states whether it keeps that tick's roster;
        // a kept roster drops the count and ids and may patch each changed input instead of resending it.
        private void EncodeUploadWire(UploadTickBlock entry, UploadTickBlock previous, BitPacker wire)
        {
            wire.ResetPositionAndMode(false);
            var spans = entry.spans;
            if (previous != null)
            {
                bool sameRoster = SameInputRoster(spans, previous.spans);
                Packer<bool>.Write(wire, sameRoster);
                if (sameRoster)
                {
                    if (spans.Count > 0)
                        EncodeUploadPatches(entry, previous, wire);
                    return;
                }
            }

            Packer<PackedUInt>.Write(wire, (uint)spans.Count);
            bool indexedPrevious = false;
            for (var s = 0; s < spans.Count; s++)
            {
                var span = spans[s];
                Packer<PredictedComponentID>.Write(wire, span.id);

                bool repeat = false;
                if (previous != null &&
                    TryFindPreviousInputSpan(previous.spans, s, span.id, _uploadPreviousInputIndex,
                        ref indexedPrevious, out int previousIndex))
                {
                    var prevSpan = previous.spans[previousIndex];
                    repeat = new BitData(entry.block, span.bitOrigin, span.bitLength)
                        .Equals(new BitData(previous.block, prevSpan.bitOrigin, prevSpan.bitLength));
                }

                Packer<bool>.Write(wire, repeat);
                if (repeat)
                    continue;
                if (WriteSameUploadSpan(entry, s, wire))
                    continue;

                Packer<PackedUInt>.Write(wire, (uint)span.bitLength);
                wire.WriteBitDataWithoutConsumingIt(new BitData(entry.block, span.bitOrigin, span.bitLength));
            }
        }

        // An input identical to an earlier one of its tick refers back to it instead of being resent.
        private static bool WriteSameUploadSpan(UploadTickBlock entry, int span, BitPacker wire)
        {
            int sameAs = entry.sameAs[span];
            Packer<bool>.Write(wire, sameAs >= 0);
            if (sameAs < 0)
                return false;
            Packer<PackedUInt>.Write(wire, (uint)(span - sameAs - 1));
            return true;
        }

        private static bool SameInputRoster(List<InputHistorySpan> current, List<InputHistorySpan> previous)
        {
            if (current.Count != previous.Count)
                return false;
            for (var i = 0; i < current.Count; i++)
            {
                if (!current[i].id.Equals(previous[i].id))
                    return false;
            }
            return true;
        }

        private readonly BitPacker _uploadPatchScratch = new (64);

        private void EncodeUploadPatches(UploadTickBlock entry, UploadTickBlock previous, BitPacker wire)
        {
            var spans = entry.spans;
            for (var s = 0; s < spans.Count; s++)
            {
                var span = spans[s];
                var prevSpan = previous.spans[s];
                var current = new BitData(entry.block, span.bitOrigin, span.bitLength);
                var before = new BitData(previous.block, prevSpan.bitOrigin, prevSpan.bitLength);
                bool repeat = current.Equals(before);
                Packer<bool>.Write(wire, repeat);
                if (repeat)
                    continue;
                if (WriteSameUploadSpan(entry, s, wire))
                    continue;

                _uploadPatchScratch.ResetPositionAndMode(false);
                bool patch = InputHistoryDelta.TryWrite(_uploadPatchScratch, in before, in current);
                Packer<bool>.Write(wire, patch);
                if (patch)
                {
                    wire.WriteBitsWithoutConsumingIt(_uploadPatchScratch, _uploadPatchScratch.positionInBits);
                    continue;
                }

                Packer<PackedUInt>.Write(wire, (uint)span.bitLength);
                wire.WriteBitDataWithoutConsumingIt(current);
            }
        }

        internal bool hasMultipleStateRecipients => _clientFrames.Count > 1;

        private void FinalizeTickOnServer(bool cachedIsClient)
        {
            if (cachedIsClient)
            {
                for (var systemIdx = 0; systemIdx < _systemsCount; systemIdx++)
                {
                    var system = _systems[systemIdx];
                    if (_systems.RunsExtra(systemIdx, PredictedIdentity.GetUnityStatePhase))
                        system.GetLatestUnityState();
                    system.RunUpdateRollbackInterpolation(tickDelta, false);
                }
            }
            else
            {
                for (var systemIdx = 0; systemIdx < _systemsCount; systemIdx++)
                {
                    if (_systems.RunsExtra(systemIdx, PredictedIdentity.GetUnityStatePhase))
                        _systems[systemIdx].GetLatestUnityState();
                }
            }
        }

        private void WriteInitialFrameToOthers()
        {
            var fCount = _clientFrames.Count;
            PackedInt packedTickRate = tickRate;
            ulong maxAckLag = 0;

            for (var j = 0; j < fCount; j++)
            {
                var clientFrame = _clientFrames[j];
                var player = clientFrame.player;

                ulong ackedTick = 0;
                if (_clientTicks.TryGetValue(player, out var ackQueue))
                    ackedTick = ackQueue.ackedServerTick;

                ulong ackLag = localTick > ackedTick ? localTick - ackedTick : 0;
                if (ackLag > maxAckLag)
                    maxAckLag = ackLag;

                // Frames share one ordered reliable stream, so the client applies every frame sent
                // before this one: the previous frame is the baseline and nothing is repeated.
                ulong baselineTick = clientFrame.lastSentFrameTick;
                bool historyUnavailable = localTick > baselineTick &&
                    localTick - baselineTick > verifiedHistoryWindowTicks;
                historyUnavailable |= !HasPhysicsEventHistory(baselineTick, localTick);
                historyUnavailable |= !HasReplayHistory(baselineTick, localTick);
                var timeline = PreparePlayerVisibility(player, localTick, baselineTick);
                if (hierarchy && player != PlayerID.hostView)
                    hierarchy.networkMirror.SyncObservers(player, timeline, ackQueue?.ackedServerTick ?? 0);
                historyUnavailable |= !timeline.isPassThrough && hierarchy &&
                    !hierarchy.TryGetVerifiedState(baselineTick + 1, out _, out _);
                clientFrame.requiresFullCheckpoint |= clientFrame.fullFrame;
                clientFrame.fullFrame = clientFrame.requiresFullCheckpoint || historyUnavailable;

                if (!clientFrame.fullFrame &&
                    !clientFrame.frameSendSchedule.ShouldSend(localTick, tickRate, serverUpdateRate))
                {
                    clientFrame.preparedFrameTick = 0;
                    clientFrame.preparedVisibilityTick = 0;
                    clientFrame.sharedSectionIndex = -1;
                    clientFrame.sharedSectionBits = 0;
                    _clientFrames[j] = clientFrame;
                    continue;
                }

                clientFrame.preparedFrameTick = localTick;
                clientFrame.preparedBaselineTick = baselineTick;
                clientFrame.preparedVisibilityTick = localTick;
                // Full and delta frames both end with this tick's complete visible input roster.
                clientFrame.preparedInputCarryTick = localTick;
                clientFrame.preparedInputCarry = timeline.isPassThrough;
                clientFrame.sharedSectionIndex = -1;
                clientFrame.sharedSectionBits = 0;
                _clientFrames[j] = clientFrame;
                BeginPreparingDesyncHeals(player);

                clientFrame.packer.ResetPositionAndMode(false);
                var frame = clientFrame.packer;
                var fullFrame = clientFrame.fullFrame;

                if (fullFrame)
                {
                    using var _ = WriteFullFrameMarker.Auto();

                    Packer<PackedInt>.Write(frame, packedTickRate);
                    Packer<float>.Write(frame, tickDelta);
                    Packer<uint>.Write(frame, _sessionSeed);

                    WritePendingVisibilityDeleteSection(player, frame, localTick);
                    WriteAddressedHierarchy(
                        player,
                        timeline,
                        frame,
                        localTick,
                        baselineTick,
                        true);
                    WriteAddressedStateSection(
                        player,
                        timeline,
                        frame,
                        localTick,
                        baselineTick,
                        true,
                        false);
                    WriteAddressedFirstInputSection(timeline, frame, localTick);
                }
                else
                {
                    long sectionStart = frame.positionInBits;
                    WritePendingVisibilityDeleteSection(player, frame, localTick);
                    deltaSectionDeleteBitsTotal += (ulong)(frame.positionInBits - sectionStart);

                    sectionStart = frame.positionInBits;
                    WriteAddressedHierarchy(
                        player,
                        timeline,
                        frame,
                        localTick,
                        baselineTick,
                        false);
                    deltaSectionHierarchyBitsTotal += (ulong)(frame.positionInBits - sectionStart);

                    sectionStart = frame.positionInBits;
                    _inputCarryAvailable = clientFrame.sentInputCarry &&
                                           clientFrame.sentInputCarryTick == baselineTick &&
                                           timeline.isPassThrough;
                    try
                    {
                        using (WriteInputHistoryMarker.Auto())
                            WriteVisibilityInputHistory(player, frame, baselineTick, timeline);
                    }
                    finally
                    {
                        _inputCarryAvailable = false;
                    }
                    deltaSectionInputBitsTotal += (ulong)(frame.positionInBits - sectionStart);

                    sectionStart = frame.positionInBits;
                    WriteLifecycleHistory(frame, baselineTick, timeline, baselineTick + 1);
                    deltaSectionHierarchyBitsTotal += (ulong)(frame.positionInBits - sectionStart);

                    sectionStart = frame.positionInBits;
                    int sharedIndex;
                    using (WriteStateDeltasMarker.Auto())
                        WriteLengthPrefixedStateSection(player, timeline, frame, localTick, baselineTick, out sharedIndex);
                    deltaSectionStateBitsTotal += (ulong)(frame.positionInBits - sectionStart);
                    deltaFramesWrittenTotal++;
                    if (sharedIndex >= 0)
                    {
                        var prepared = _clientFrames[j];
                        prepared.sharedSectionIndex = sharedIndex;
                        prepared.sharedSectionStart = (int)sectionStart;
                        prepared.sharedSectionBits = frame.positionInBits - (int)sectionStart;
                        _clientFrames[j] = prepared;
                    }
                }
            }

            lastMaxAckLagTicks = maxAckLag;
        }

        /// <summary>
        /// Largest gap, in ticks, between the current server tick and any connected client's
        /// last acked frame at the time the previous server frame was written. Diagnostic only.
        /// </summary>
        public ulong lastMaxAckLagTicks { get; private set; }


        [Obsolete("Every frame is sent reliably; use fullFramesSentTotal to count full frames.")]
        public ulong reliableFramesSentTotal => fullFramesSentTotal;

        /// <summary>
        /// Count of per-client full (non-delta) frames sent since the session started.
        /// Diagnostic only.
        /// </summary>
        public ulong fullFramesSentTotal { get; private set; }

        /// <summary>
        /// Checkpoint credit accounting: ticks deferred for unavailable history, completed
        /// checkpoints, cumulative and worst acknowledgement delay in ticks. Diagnostic only.
        /// </summary>
        [Obsolete("Frames are delivered reliably and in order; a full frame no longer holds back other frames.")]
        public ulong suppressedTicksTotal => 0;
        [Obsolete("Frames are delivered reliably and in order; a full frame no longer holds back other frames.")]
        public ulong latchCyclesTotal => 0;
        [Obsolete("Frames are delivered reliably and in order; a full frame no longer holds back other frames.")]
        public ulong latchTicksTotal => 0;
        [Obsolete("Frames are delivered reliably and in order; a full frame no longer holds back other frames.")]
        public ulong maxLatchTicks => 0;

        /// <summary>
        /// Client-side input upload accounting: payload sends (including timer-driven resends),
        /// cumulative payload bytes, and cumulative window ticks per send. Diagnostic only.
        /// </summary>
        public ulong inputSendsTotal { get; private set; }
        public ulong inputBytesSentTotal { get; private set; }
        public ulong inputTicksSentTotal { get; private set; }

        /// <summary>
        /// Cumulative bits written into each section of per-client delta frames, plus delta and
        /// full frame byte totals and the largest single delta frame. Diagnostic only.
        /// </summary>
        public ulong deltaSectionDeleteBitsTotal { get; private set; }
        public ulong deltaSectionHierarchyBitsTotal { get; private set; }
        public ulong deltaSectionInputBitsTotal { get; private set; }
        public ulong deltaSectionStateBitsTotal { get; private set; }
        public ulong deltaFramesWrittenTotal { get; private set; }
        public ulong deltaFrameBytesTotal { get; private set; }
        public int maxDeltaFrameBytes { get; private set; }
        public ulong fullFrameBytesTotal { get; private set; }

        internal struct InputHistorySpan
        {
            public PredictedComponentID id;
            public int bitOrigin;
            public int bitLength;
        }

        private readonly List<InputHistorySpan> _recvPrevSpans = new();
        private readonly List<InputHistorySpan> _recvCurSpans = new();

        private void RollbackAllToVerified(ulong tick)
        {
            for (var i = 0; i < _systemsCount; i++)
            {
                var system = _systems[i];
                if (!system.UsesSoftCorrectionTimeline())
                    system.RunRollback(tick);
            }
            SyncTransforms();
            PredictionPerformanceTelemetry.StateRestored(this);
        }

        private void WriteEventHandles()
        {
            using var _ = WriteEventHandlesMarker.Auto();

            var fCount = _clientFrames.Count;
            for (var j = 0; j < fCount; j++)
            {
                var frame = _clientFrames[j];
                if (frame.preparedFrameTick != localTick ||
                    !_playerVisibility.TryGetValue(frame.player, out var timeline))
                {
                    continue;
                }

                ulong baselineTick = frame.preparedBaselineTick;

                TracePhysicsFrameSend(frame.player, localTick, baselineTick, frame.fullFrame);
                WritePhysicsEventHistory(
                    frame.player, timeline, frame.packer, localTick, baselineTick, frame.fullFrame);
                WriteAddressedStateSection(
                    frame.player,
                    timeline,
                    frame.packer,
                    localTick,
                    baselineTick,
                    frame.fullFrame,
                    true);
            }
        }

        private void SendPreparedServerFrame(int index)
        {
            using var _ = SendFrameMarker.Auto();
            var clientFrame = _clientFrames[index];
            ulong frameTick = clientFrame.preparedFrameTick;

            var player = clientFrame.player;
            var packer = clientFrame.packer;
            var deltaLen = packer.ToByteData().length;
            var fullFrame = clientFrame.fullFrame;

            ulong inputAck = 0;
            ulong baselineTick = clientFrame.preparedBaselineTick;
            bool hasInputMargin = false;
            PackedInt inputMargin = 0;
            bool hasInputSlack = false;
            PackedInt inputSlackMs = 0;

            if (_clientTicks.TryGetValue(player, out var queue))
            {
                ulong contiguous = queue.lastConsumedTick;
                while (queue.byTick.ContainsKey(contiguous + 1))
                    contiguous++;
                inputAck = contiguous;

                if (queue.rawHighestReceivedTick > 0)
                {
                    long margin = (long)queue.rawHighestReceivedTick - (long)frameTick;
                    if (margin > InputMarginClamp) margin = InputMarginClamp;
                    else if (margin < -InputMarginClamp) margin = -InputMarginClamp;
                    hasInputMargin = true;
                    inputMargin = (int)margin;
                }

                if (queue.hasPendingInputSlack)
                {
                    double slack = queue.pendingInputSlackMs;
                    if (slack > InputSlackClampMs) slack = InputSlackClampMs;
                    else if (slack < -InputSlackClampMs) slack = -InputSlackClampMs;
                    hasInputSlack = true;
                    inputSlackMs = (int)Math.Round(slack);
                    queue.hasPendingInputSlack = false;
                }
            }

            int frameBits = packer.positionInBits;
            using (var rest = BitPackerPool.Get())
            {
                int sharedStart = 0;
                int sharedBits = 0;
                var shared = _emptyFramePart;
                if (!fullFrame && clientFrame.sharedSectionIndex >= 0 &&
                    clientFrame.sharedSectionBits >= MinSharedSectionSplitBits &&
                    TryGetCompressedSharedSection(clientFrame.sharedSectionIndex, frameTick,
                        clientFrame.sharedSectionBits, out var compressedShared))
                {
                    sharedStart = clientFrame.sharedSectionStart;
                    sharedBits = clientFrame.sharedSectionBits;
                    shared = compressedShared;
                    using var remainder = BitPackerPool.Get();
                    remainder.WriteBitDataWithoutConsumingIt(new BitData(packer, 0, sharedStart));
                    remainder.WriteBitDataWithoutConsumingIt(new BitData(packer, sharedStart + sharedBits,
                        frameBits - sharedStart - sharedBits));
                    remainder.PickleInto(rest);
                }
                else packer.PickleInto(rest);

                var header = new ServerFrameHeader
                {
                    serverTick = frameTick,
                    baselineTick = baselineTick,
                    inputAck = inputAck,
                    fullFrame = fullFrame,
                    hasInputMargin = hasInputMargin,
                    inputMargin = inputMargin,
                    hasInputSlack = hasInputSlack,
                    inputSlackMs = inputSlackMs,
                    frameBits = (uint)frameBits,
                    sharedStart = (uint)sharedStart,
                    sharedBits = (uint)sharedBits
                };

                SendFrameToRemote(player, header,
                    new BitPackerWithLength(rest.ToByteData().length, rest),
                    new BitPackerWithLength(shared.ToByteData().length, shared));
            }

            if (queue != null && player == PlayerID.hostView)
                queue.ackedServerTick = frameTick;

            if (fullFrame)
            {
                fullFramesSentTotal++;
                fullFrameBytesTotal += (ulong)deltaLen;
            }
            else
            {
                deltaFrameBytesTotal += (ulong)deltaLen;
                if (deltaLen > maxDeltaFrameBytes)
                    maxDeltaFrameBytes = deltaLen;
            }

            clientFrame.sentVisibilityTick = frameTick;
            clientFrame.lastSentFrameTick = frameTick;
            clientFrame.sentInputCarryTick = clientFrame.preparedInputCarryTick;
            clientFrame.sentInputCarry = clientFrame.preparedInputCarry &&
                                         clientFrame.preparedInputCarryTick == frameTick;
            clientFrame.preparedVisibilityTick = 0;
            if (_playerVisibility.TryGetValue(player, out var visibilityTimeline))
                HandleVisibilityFrameSent(player, visibilityTimeline, frameTick);
            MarkPendingVisibilityDeletesSent(player, frameTick);
            CommitPreparedDesyncHeals(player);

            if (fullFrame)
                clientFrame.BeginFullFrame(frameTick);

            clientFrame.preparedFrameTick = 0;
            clientFrame.frameSendSchedule.MarkSent(frameTick, fullFrame);
            if (fullFrame)
            {
                clientFrame.fullFrame = false;
            }

            _clientFrames[index] = clientFrame;
        }

        /// <summary>
        /// Is the prediction manager currently replaying a frame?
        /// </summary>
        [UsedImplicitly]
        public bool isReplaying { get; private set; }

        /// <summary>
        /// Is the prediction manager currently replaying a verified frame?
        /// </summary>
        [UsedImplicitly]
        public bool isVerified { get; private set; }

        public bool isVerifiedAndReplaying
        {
            get => isVerified && isReplaying;
        }

        /// <summary>
        /// True while the simulation is re-running an already-verified tick purely to rebuild
        /// state (client catch-up before a jumped or in-place frame, server full-state rebuild
        /// when a new observer joins). Deterministic simulation code — including physics event
        /// handlers that mutate predicted state — still runs and must not be skipped.
        /// Gate one-shot side effects (VFX, SFX, scoring, notifications) on this flag to avoid
        /// reacting twice to the same tick.
        /// </summary>
        public bool isCatchingUpFrames { get; private set; }

        /// <summary>
        /// True when one-shot, user-facing reactions (VFX, SFX, scoring, UI) should run for
        /// the tick being simulated: the tick is verified and this is its first delivery,
        /// not a state-rebuilding catch-up pass. Prefer this over checking
        /// <see cref="isVerified"/> directly for visual/audio feedback.
        /// </summary>
        public bool isVerifiedView => isVerified && !isCatchingUpFrames;

        /// <summary>
        /// Is the prediction manager currently simulating a frame?
        /// This includes replaying frames.
        /// If this is false nothing should act on the state of the game and expect it to be correct.
        /// </summary>
        [UsedImplicitly]
        public bool isSimulating
        {
            get; private set;
        }

        /// <summary>
        /// True if the prediction manager is currently in the physics pass.
        /// </summary>
        [UsedImplicitly]
        public bool isInPhysicsPass
        {
            get; private set;
        }

        /// <summary>
        /// Invoked immediately before PurrDiction simulates its configured physics scenes.
        /// Also fires during rollback resimulation, after identity simulation and before late simulation.
        /// </summary>
        public event Action onBeforePhysicsPass;

        /// <summary>
        /// Invoked immediately after PurrDiction simulates its configured physics scenes.
        /// Also fires during rollback resimulation, after identity simulation and before late simulation.
        /// </summary>
        public event Action onAfterPhysicsPass;

        /// <summary>
        /// Server only. Invoked once per authoritative tick, after every identity saved its state for the tick
        /// and every input for the tick was resolved, and before the tick is simulated. Reading identities here
        /// (see <see cref="identityCount"/> and <see cref="PredictedIdentity.VisitData"/>) yields the
        /// state the tick starts from and the input it applies. Never fires during rollback.
        /// </summary>
        public event Action<ulong> onServerTickReady;

        /// <summary>
        /// Number of registered predicted identities. Index them with <see cref="GetIdentityAt"/>.
        /// </summary>
        public int identityCount => _systemsCount;

        /// <summary>
        /// The registered identity at <paramref name="index"/>, ordered by object id then component id.
        /// </summary>
        public PredictedIdentity GetIdentityAt(int index) => _systems[index];

        /// <summary>
        /// How many ticks behind <paramref name="tick"/> the given player's screen was when they produced
        /// their input for that tick. Known on the server for players whose input arrived for the tick,
        /// and for the local player.
        /// </summary>
        public bool TryGetPlayerViewOffset(PlayerID player, ulong tick, out double viewOffsetTicks)
        {
            if (TryGetViewOffset(player, tick, out var quantized))
            {
                viewOffsetTicks = DequantizeViewOffset(quantized);
                return true;
            }

            viewOffsetTicks = 0;
            return false;
        }

        private void DoPhysicsPass(PredictionPerformanceTelemetry.PassScope performance)
        {
            var delta = tickDelta;
            if (time)
                delta *= time.timeScale;

            try
            {
                onBeforePhysicsPass?.Invoke();
            }
            catch (Exception e) when (swallowsSimulationHookFailures)
            {
                LogSimulationHookFailure(e);
            }

            isInPhysicsPass = true;
            long physicsStarted = performance.Timestamp();
            try
            {
                // A paused timeScale has nothing to step; Unity warns on every zero-length Simulate call.
                if (delta <= 0f)
                    return;

#if UNITY_PHYSICS_2D
                if ((_physicsProvider & PredictionPhysicsProvider.UnityPhysics2D) != 0)
                {
                    var physicsScene = gameObject.scene.GetPhysicsScene2D();
                    if (physicsScene.IsValid())
                        physicsScene.Simulate(delta);
                }
#endif
#if UNITY_PHYSICS_3D
                if ((_physicsProvider & PredictionPhysicsProvider.UnityPhysics3D) != 0)
                {
                    var physicsScene = gameObject.scene.GetPhysicsScene();
                    if (physicsScene.IsValid())
                        physicsScene.Simulate(delta);
                }
#endif
            }
            finally
            {
                performance.PhysicsDone(physicsStarted);
                isInPhysicsPass = false;

                try
                {
                    onAfterPhysicsPass?.Invoke();
                }
                catch (Exception e) when (swallowsSimulationHookFailures)
                {
                    LogSimulationHookFailure(e);
                }
            }
        }

        struct FrameDelta : IDisposable
        {
            public BitPacker packer;
            public ulong serverTick;
            public ulong baselineTick;
            public ulong inputAck;
            public bool fullFrame;
            public bool hasInputMargin;
            public PackedInt inputMargin;
            public bool hasInputSlack;
            public PackedInt inputSlackMs;
            public int enqueuedFrame;
            public bool trackAge;

            public void Dispose()
            {
                packer?.Dispose();
            }
        }

        readonly Queue<FrameDelta> _deltas = new ();

        private const int MinSharedSectionSplitBits = 256;

        internal struct ServerFrameHeader : IPackedSimple
        {
            public ulong serverTick;
            public ulong baselineTick;
            public ulong inputAck;
            public bool fullFrame;
            public bool hasInputMargin;
            public int inputMargin;
            public bool hasInputSlack;
            public int inputSlackMs;
            public uint frameBits;
            public uint sharedStart;
            public uint sharedBits;

            private const byte FlagFullFrame = 1 << 0;
            private const byte FlagConsecutiveBaseline = 1 << 1;
            private const byte FlagHasInputAck = 1 << 2;
            private const byte FlagHasInputMargin = 1 << 3;
            private const byte FlagHasInputSlack = 1 << 4;
            private const byte FlagHasShared = 1 << 5;
            private const byte FlagHasBaseline = 1 << 6;

            public void Serialize(BitPacker packer)
            {
                if (packer.isWriting)
                {
                    bool consecutiveBaseline = !fullFrame && serverTick > 0 && baselineTick == serverTick - 1;
                    bool hasBaseline = !consecutiveBaseline && baselineTick != 0;
                    bool hasAck = inputAck != 0;
                    bool hasShared = sharedBits > 0;

                    byte flags = 0;
                    if (fullFrame) flags |= FlagFullFrame;
                    if (consecutiveBaseline) flags |= FlagConsecutiveBaseline;
                    if (hasAck) flags |= FlagHasInputAck;
                    if (hasInputMargin) flags |= FlagHasInputMargin;
                    if (hasInputSlack) flags |= FlagHasInputSlack;
                    if (hasShared) flags |= FlagHasShared;
                    if (hasBaseline) flags |= FlagHasBaseline;

                    packer.WriteBits(flags, 7);
                    Packer<PackedULong>.Write(packer, serverTick);

                    if (hasBaseline)
                    {
                        if (serverTick >= baselineTick)
                        {
                            packer.WriteBit(true);
                            Packer<PackedULong>.Write(packer, serverTick - baselineTick);
                        }
                        else
                        {
                            packer.WriteBit(false);
                            Packer<PackedULong>.Write(packer, baselineTick);
                        }
                    }

                    if (hasAck)
                        Packer<PackedLong>.Write(packer, unchecked((long)(inputAck - serverTick)));
                    if (hasInputMargin)
                        Packer<PackedInt>.Write(packer, inputMargin);
                    if (hasInputSlack)
                        Packer<PackedInt>.Write(packer, inputSlackMs);

                    Packer<PackedUInt>.Write(packer, frameBits);

                    if (hasShared)
                    {
                        Packer<PackedUInt>.Write(packer, sharedStart);
                        Packer<PackedUInt>.Write(packer, sharedBits);
                    }
                }
                else
                {
                    byte flags = (byte)packer.ReadBits(7);
                    fullFrame = (flags & FlagFullFrame) != 0;
                    bool consecutiveBaseline = (flags & FlagConsecutiveBaseline) != 0;
                    bool hasAck = (flags & FlagHasInputAck) != 0;
                    hasInputMargin = (flags & FlagHasInputMargin) != 0;
                    hasInputSlack = (flags & FlagHasInputSlack) != 0;
                    bool hasShared = (flags & FlagHasShared) != 0;
                    bool hasBaseline = (flags & FlagHasBaseline) != 0;

                    serverTick = Packer<PackedULong>.Read(packer);

                    if (consecutiveBaseline)
                        baselineTick = serverTick - 1;
                    else if (hasBaseline)
                        baselineTick = packer.ReadBit()
                            ? serverTick - Packer<PackedULong>.Read(packer)
                            : Packer<PackedULong>.Read(packer);
                    else
                        baselineTick = 0;

                    inputAck = hasAck
                        ? unchecked(serverTick + (ulong)(long)Packer<PackedLong>.Read(packer))
                        : 0;
                    inputMargin = hasInputMargin ? (int)Packer<PackedInt>.Read(packer) : 0;
                    inputSlackMs = hasInputSlack ? (int)Packer<PackedInt>.Read(packer) : 0;
                    frameBits = Packer<PackedUInt>.Read(packer);

                    if (hasShared)
                    {
                        sharedStart = Packer<PackedUInt>.Read(packer);
                        sharedBits = Packer<PackedUInt>.Read(packer);
                    }
                    else
                    {
                        sharedStart = 0;
                        sharedBits = 0;
                    }
                }
            }
        }

        // Every frame travels on one ordered reliable stream, so a delta can always use the frame before it.
        // Frames compress here rather than in the RPC layer: the state section that pass-through
        // receivers share is compressed once per tick, and only the rest of each frame per receiver.
        [TargetRpc(channel: Channel.ReliableOrdered)]
        private void SendFrameToRemote([UsedImplicitly] PlayerID player, ServerFrameHeader header,
            BitPackerWithLength rest, BitPackerWithLength shared)
        {
            var delta = DecodeFrame(header.frameBits, header.sharedStart, header.sharedBits, rest, shared);
            HandleFrameFromServer(header.serverTick, header.baselineTick, header.inputAck, header.fullFrame,
                header.hasInputMargin, header.inputMargin, header.hasInputSlack, header.inputSlackMs, delta);
        }

        private readonly BitPacker _emptyFramePart = new (0);

        /// <summary>
        /// Rebuilds the frame a server wrote from its compressed parts: the frame without its shared
        /// state section, and that section, which goes back at sharedStart. Takes ownership of both parts.
        /// </summary>
        internal static BitPackerWithLength DecodeFrame(uint frameBits, uint sharedStart, uint sharedBits,
            BitPackerWithLength rest, BitPackerWithLength shared)
        {
            var remainder = BitPackerPool.Get();
            try
            {
                rest.packer.SkipBytes(rest.originalLength);
                remainder.UnpickleFrom(rest.packer);
            }
            finally
            {
                rest.Dispose();
            }

            var frame = remainder;
            if (sharedBits > 0)
            {
                using var section = BitPackerPool.Get();
                shared.packer.SkipBytes(shared.originalLength);
                section.UnpickleFrom(shared.packer);
                frame = BitPackerPool.Get();
                frame.WriteBitDataWithoutConsumingIt(new BitData(remainder, 0, (int)sharedStart));
                frame.WriteBitDataWithoutConsumingIt(new BitData(section, 0, (int)sharedBits));
                frame.WriteBitDataWithoutConsumingIt(new BitData(remainder, (int)sharedStart,
                    (int)(frameBits - sharedStart - sharedBits)));
                remainder.Dispose();
            }
            shared.Dispose();

            frame.ResetPosition();
            return new BitPackerWithLength((int)((frameBits + 7) >> 3), frame);
        }

        /// <summary>
        /// Client-side counts of frames received from the server, split by kind. Diagnostic only.
        /// </summary>
        public ulong framesReceivedTotal { get; private set; }
        public ulong fullFramesReceivedTotal { get; private set; }

        private void HandleFrameFromServer(ulong serverTick, ulong baselineTick, ulong inputAck, bool fullFrame, bool hasInputMargin, PackedInt inputMargin, bool hasInputSlack, PackedInt inputSlackMs, BitPackerWithLength delta)
        {
            delta.packer.SkipBytes(delta.originalLength);

            framesReceivedTotal++;
            if (fullFrame)
                fullFramesReceivedTotal++;

            // Input ACKs remain valid even if replay rejects this frame; pacing feedback does not.
            _inputAckTick = Math.Max(_inputAckTick, inputAck);

            ReceiveFrame(new FrameDelta
            {
                packer = delta.packer,
                serverTick = serverTick,
                baselineTick = baselineTick,
                inputAck = inputAck,
                fullFrame = fullFrame,
                hasInputMargin = hasInputMargin,
                inputMargin = inputMargin,
                hasInputSlack = hasInputSlack,
                inputSlackMs = inputSlackMs
            });
        }

        private void ApplyAcceptedFrameFeedback(in FrameDelta frame)
        {
            _inputAckTick = Math.Max(_inputAckTick, frame.inputAck);
            if (frame.serverTick > _latestFrameServerTick)
            {
                _latestFrameServerTick = frame.serverTick;
                _inputStarved = frame.serverTick > frame.inputAck + MaxInputWindow;
            }

            if (frame.hasInputMargin && frame.serverTick >= _frameInputMarginTick)
            {
                _frameInputMargin = frame.inputMargin;
                _frameInputMarginTick = frame.serverTick;
                _hasFrameInputMargin = true;
            }

            if (frame.hasInputSlack && frame.serverTick >= _frameInputSlackServerTick)
            {
                _frameInputSlackMs = frame.inputSlackMs;
                _frameInputSlackServerTick = frame.serverTick;
                _frameInputSlackInputTick = (long)frame.serverTick +
                    (frame.hasInputMargin ? (long)(int)frame.inputMargin : 0);
                _hasFrameInputSlack = true;
                _serverSendsInputSlack = true;
                lastInputSlackMs = frame.inputSlackMs;
            }
        }

        private void RollbackToFrame(BitPacker frame, ulong stateTick, ulong baselineTick, ulong serverTick)
        {
            using var _ = RollbackToFrameMarker.Auto();
            localTickInContext = serverTick;

            int frameEndBit = frame.positionInBits;
            frame.ResetPositionAndMode(true);

            // Decide before anything is staged whether this frame continues this peer's verified timeline.
            if (baselineTick > _verifiedServerTick)
                throw new MissingPredictionBaselineException(
                    $"Frame {serverTick} continues tick {baselineTick} but tick {_verifiedServerTick + 1} was never verified.");

            bool crossedGap = _verifiedServerTick > 0 &&
                              serverTick > _verifiedServerTick + 1;

            ReadVisibilityDeleteSection(frame);

            // Keep the old live topology until its historical inputs have replayed.
            ReadAddressedHierarchyRecord(
                frame,
                stateTick,
                baselineTick,
                serverTick,
                false,
                crossedGap);
            ReadInputHistory(frame, serverTick, baselineTick, frameEndBit);
            using var lifecycleHistory = ReadLifecycleHistory(frame, baselineTick, serverTick, frameEndBit);
            if (frame.positionInBits >= frameEndBit)
                throw new InvalidOperationException("Missing addressed state section length.");
            uint stateRecordsBits = Packer<PackedUInt>.Read(frame);
            int stateRecordsStart = frame.positionInBits;
            if (stateRecordsStart > frameEndBit || stateRecordsBits > (uint)(frameEndBit - stateRecordsStart))
                throw new InvalidOperationException("Addressed state section exceeds its frame.");

            // Validate the entire event transcript before dispatching any callbacks.
            frame.SetBitPosition(stateRecordsStart + (int)stateRecordsBits);
            using var eventHistory = ReadPhysicsEventHistory(frame, serverTick, baselineTick, false, frameEndBit);
            int currentEventsStart = frame.positionInBits;
            frame.SetBitPosition(stateRecordsStart);

            if (crossedGap)
            {
                RollbackAllToVerified(_verifiedServerTick + 1);

                int eventIndex = 0;
                for (ulong tick = _verifiedServerTick + 1; tick < serverTick; tick++)
                {
                    ApplyLifecycleHistory(lifecycleHistory, tick);
                    ApplyPhysicsEventHistory(eventHistory, tick, ref eventIndex);
                    SimulateFrame(tick, HistorySaveMode.Full, PredictionPassKind.GapCatchup);
                }

                // Remove leavers after their gap inputs; create entrants before reading their state.
                localTickInContext = serverTick;
                if (hierarchy)
                {
                    ApplyPendingRemoteVisibilityDeletes(serverTick);
                    if (!hierarchy.RestoreVerifiedState(serverTick))
                    {
                        throw new InvalidOperationException(
                            $"Failed to restore staged hierarchy state for tick {serverTick}.");
                    }
                    hierarchy.lastVerifiedTick = stateTick;
                }
                SaveEnteringState(serverTick);

            }

            ReadAddressedStateRecords(
                frame,
                stateTick,
                baselineTick,
                serverTick,
                false,
                false);
            if (frame.positionInBits != stateRecordsStart + (int)stateRecordsBits)
                throw new InvalidOperationException("Addressed state section length does not match its records.");
            frame.SetBitPosition(currentEventsStart);
            ReadAddressedStateRecords(
                frame,
                stateTick,
                baselineTick,
                serverTick,
                false,
                true);

            SyncTransforms();
            PredictionPerformanceTelemetry.StateRestored(this);
        }

        private void SyncTransforms()
        {
#if UNITY_PHYSICS_2D
            if ((_physicsProvider & PredictionPhysicsProvider.UnityPhysics2D) != 0)
                Physics2D.SyncTransforms();
#endif
#if UNITY_PHYSICS_3D
            if ((_physicsProvider & PredictionPhysicsProvider.UnityPhysics3D) != 0)
                Physics.SyncTransforms();
#endif
        }

        public event Action onStartingToRollback;
        public event Action onRollbackFinished;

        private ulong _verifiedServerTick;
        private ulong _verifiedHistoryBaselineFloor;
        private ulong _ackedServerTick;
        private ulong _pauseAdvanceTicks;
        private ulong _lastFrameLocalTick;
        private ulong _frameOutageEndTick;
        private ulong _latestFrameServerTick;
        private bool _inputStarved;

        private const ulong MinLead = 2;
        private const ulong TargetLead = 3;
        // Prediction lead spans the round trip and must scale with the retained replay window.
        private ulong absoluteMaxLead => verifiedHistoryWindowTicks - 2;

        private const long InputMarginClamp = 64;
        private const long InputMarginLow = 1;
        private const float InputMarginTargetSeconds = 0.04f;
        private const long MaxLeadAdjustPerFrame = 16;
        private const float FrameOutageSeconds = 0.4f;

        private const long InputSlackClampMs = 1000;
        internal const double SlackTargetBaseMs = 12;
        internal const double SlackTargetMaxMs = 150;
        internal const double SlackDeadbandMs = 4;
        internal const double SlackJitterHeadroom = 1.5;
        internal const double SlackScalePerMs = 0.0005;
        internal const double MaxTickPacingOffset = 0.02;
        internal const double SlackDroopMarginMs = 4;
        internal const double SlackFloorDecayMsPerSample = 0.25;
        private const double SlackEmaAlpha = 0.15;
        private const double SlackDeviationAlpha = 0.1;
        internal const int LowMarginJumpStreak = 3;

        internal static long InputMarginTargetTicks(int tickRate) =>
            Math.Max(2, (long)Math.Ceiling(InputMarginTargetSeconds * tickRate));

        private long inputMarginTarget => InputMarginTargetTicks(tickRate);

        private long inputMarginHigh => inputMarginTarget * 2;

        private long _frameInputMargin;
        private ulong _frameInputMarginTick;
        private bool _hasFrameInputMargin;
        private ulong _leadAdjustGateTick;

        private long _frameInputSlackMs;
        private ulong _frameInputSlackServerTick;
        private long _frameInputSlackInputTick;
        private bool _hasFrameInputSlack;
        private bool _serverSendsInputSlack;
        private int _lowMarginStreak;
        private double _slackEmaMs;
        private double _slackDevEmaMs;
        private double _slackFloorEstimateMs;
        private bool _hasSlackEma;
        private double _serverTickBoundaryTime;

        /// <summary>
        /// Latest server-echoed input slack sample, in milliseconds: how long before its
        /// consumption deadline the newest input tick arrived at the server. Positive means
        /// early, negative means late. Diagnostic only.
        /// </summary>
        public double lastInputSlackMs { get; private set; }

        /// <summary>
        /// Smoothed input slack estimate driving the tick pacing controller, in milliseconds.
        /// Diagnostic only.
        /// </summary>
        public double smoothedInputSlackMs => _hasSlackEma ? _slackEmaMs : 0d;

        /// <summary>
        /// Current slack the pacing controller aims for, in milliseconds. Grows with observed
        /// arrival jitter. Diagnostic only.
        /// </summary>
        public double currentSlackTargetMs => _hasSlackEma
            ? ComputeSlackTargetMs(_slackDevEmaMs, Math.Max(0d, _slackEmaMs - _slackFloorEstimateMs))
            : ComputeSlackTargetMs(0d);

        /// <summary>
        /// Tick pacing scale last applied to the local tick clock. 1 means neutral pacing.
        /// Diagnostic only.
        /// </summary>
        public double currentTickPacingScale { get; private set; } = 1d;

        /// <summary>
        /// True once the server has echoed at least one input slack sample this session.
        /// Diagnostic only.
        /// </summary>
        public bool hasInputSlackFeedback => _serverSendsInputSlack;

        /// <summary>
        /// Count of forward prediction-head jumps triggered by the input margin feedback loop
        /// since the session started. Diagnostic only.
        /// </summary>
        public ulong leadJumpsTotal { get; private set; }

        /// <summary>
        /// Count of tick pauses scheduled by the input margin feedback loop or the absolute
        /// lead clamp since the session started. Diagnostic only.
        /// </summary>
        public ulong leadPausesTotal { get; private set; }

        /// <summary>
        /// Count of minimum-lead snaps of the prediction head since the session started.
        /// Diagnostic only.
        /// </summary>
        public ulong minLeadSnapsTotal { get; private set; }

        /// <summary>
        /// Count of input starvation rescue jumps since the session started. Diagnostic only.
        /// </summary>
        public ulong starvationJumpsTotal { get; private set; }

        internal static double ComputeSlackTargetMs(double deviationMs, double droopMs = 0d)
        {
            double jitterHeadroom = SlackJitterHeadroom * Math.Max(0d, deviationMs);
            double droopHeadroom = droopMs > 0d ? droopMs + SlackDroopMarginMs : 0d;
            double target = SlackTargetBaseMs + Math.Max(jitterHeadroom, droopHeadroom);
            return Math.Min(target, SlackTargetMaxMs);
        }

        internal static double ComputeTickPacingScale(double emaSlackMs, double targetSlackMs)
        {
            double error = emaSlackMs - targetSlackMs;
            double magnitude = Math.Abs(error) - SlackDeadbandMs;
            if (magnitude <= 0d)
                return 1d;

            double offset = Math.Min(magnitude * SlackScalePerMs, MaxTickPacingOffset);
            return error > 0d ? 1d + offset : 1d - offset;
        }

        internal static double ClampPacingScaleForLead(double scale, ulong lead, ulong minLead)
        {
            return scale > 1d && lead <= minLead ? 1d : scale;
        }

        internal static bool ShouldJumpForLowMargin(long margin, long marginTarget, bool slackFeedback, int lowMarginStreak)
        {
            if (!slackFeedback)
                return margin < InputMarginLow;

            if (margin >= 0)
                return false;

            return lowMarginStreak >= LowMarginJumpStreak || margin <= -marginTarget;
        }

        /// <summary>
        /// The frame stream is ordered, so after an outage it hands over the frames it held back oldest first.
        /// Until one shows that the server has input made since, the lead looks too long and the input margins
        /// are those of the outage, so neither may move the clock.
        /// </summary>
        private bool IsWorkingOffFrameOutage()
        {
            // A gap while already waiting doesn't start over: frames that always come this far apart would hold
            // the clock for good.
            ulong outageTicks = (ulong)Math.Ceiling(FrameOutageSeconds * tickRate);
            if (_frameOutageEndTick == 0 && _lastFrameLocalTick > 0 && localTick >= _lastFrameLocalTick + outageTicks)
                _frameOutageEndTick = localTick;

            if (_frameOutageEndTick == 0 || !_hasFrameInputMargin)
                return false;

            if ((long)_frameInputMarginTick + _frameInputMargin > (long)_frameOutageEndTick)
            {
                _frameOutageEndTick = 0;
                return false;
            }

            // Input waiting on the server that accounts for the lead means it was the server that stood still.
            return _frameInputMargin < InputMarginClamp &&
                   _frameInputMargin * 2 <= (long)localTick - (long)_verifiedServerTick;
        }

        private void AdjustLeadFromInputMargin()
        {
            if (_hasFrameInputMargin)
            {
                long sampleInputTick = (long)_frameInputMarginTick + _frameInputMargin;
                if (sampleInputTick > (long)_leadAdjustGateTick)
                {
                    if (_serverSendsInputSlack)
                    {
                        if (_frameInputMargin < 0)
                            _lowMarginStreak++;
                        else
                            _lowMarginStreak = 0;
                    }

                    if (ShouldJumpForLowMargin(_frameInputMargin, inputMarginTarget, _serverSendsInputSlack, _lowMarginStreak))
                    {
                        long deficit = inputMarginTarget - _frameInputMargin;
                        if (deficit > MaxLeadAdjustPerFrame)
                            deficit = MaxLeadAdjustPerFrame;

                        localTick += (ulong)deficit;
                        localTickInContext = localTick;
                        _pauseAdvanceTicks = 0;
                        _leadAdjustGateTick = localTick;
                        _hasFrameInputMargin = false;
                        leadJumpsTotal++;
                        ResetSlackController();
                    }
                    else if (_frameInputMargin > inputMarginHigh)
                    {
                        long excess = _frameInputMargin - inputMarginTarget;
                        if (excess > MaxLeadAdjustPerFrame)
                            excess = MaxLeadAdjustPerFrame;

                        _pauseAdvanceTicks = (ulong)excess;
                        _leadAdjustGateTick = localTick;
                        _hasFrameInputMargin = false;
                        leadPausesTotal++;
                        ResetSlackController();
                    }
                }
            }

            UpdateTickPacingFromSlack();
        }

        private void UpdateTickPacingFromSlack()
        {
            if (!_hasFrameInputSlack)
                return;

            _hasFrameInputSlack = false;

            if (_frameInputSlackInputTick <= (long)_leadAdjustGateTick)
                return;

            double sample = _frameInputSlackMs;

            if (!_hasSlackEma)
            {
                _slackEmaMs = sample;
                _slackDevEmaMs = 0d;
                _slackFloorEstimateMs = sample;
                _hasSlackEma = true;
            }
            else
            {
                _slackEmaMs += SlackEmaAlpha * (sample - _slackEmaMs);
                _slackDevEmaMs += SlackDeviationAlpha * (Math.Abs(sample - _slackEmaMs) - _slackDevEmaMs);
                _slackFloorEstimateMs = Math.Min(sample, _slackFloorEstimateMs + SlackFloorDecayMsPerSample);
            }

            double droop = Math.Max(0d, _slackEmaMs - _slackFloorEstimateMs);
            double scale = ComputeTickPacingScale(_slackEmaMs, ComputeSlackTargetMs(_slackDevEmaMs, droop));
            ulong curLead = localTick > _verifiedServerTick ? localTick - _verifiedServerTick : 0;
            SetTickPacingScale(ClampPacingScaleForLead(scale, curLead, MinLead));
        }

        private void ResetSlackController()
        {
            _hasSlackEma = false;
            _slackEmaMs = 0d;
            _slackDevEmaMs = 0d;
            _slackFloorEstimateMs = 0d;
            _hasFrameInputSlack = false;
            _lowMarginStreak = 0;
            SetTickPacingScale(1d);
        }

        private void SetTickPacingScale(double scale)
        {
            currentTickPacingScale = scale;
            if (_tickManager != null && isClient && !cachedIsServer)
                _tickManager.tickPacingScale = scale;
        }

        // Tick whose entering state the batch's last applied frame saved; nothing has run since.
        private ulong _savedEnteringStateTick;

        private void SaveEnteringState(ulong tick)
        {
            using (SaveHistoryMarker.Auto())
            {
                for (var i = 0; i < _systemsCount; i++)
                {
                    var system = _systems[i];
                    if (!system.isEventHandler)
                        system.RunSaveState(tick);
                }
            }
        }

        private void OnPostTick()
        {
            // Active clients reconcile once in Update after catch-up; disabled managers need this fallback.
            if (!cachedIsServer && _deltas.Count > 0 && !isActiveAndEnabled)
            {
                ProcessQueuedFrames(false);
                return;
            }

            // Capture before correction so ordinary movement is not mistaken for rollback error.
            if (isClient)
                UpdateInterpolation(false);
            TickBandwidthProfiler.MarkEndOfTick();
        }

        internal static bool ShouldApplyQueuedFramesInRenderPhase(
            ulong localTick,
            int queuedFrames,
            bool isSimulating,
            bool isReplaying)
        {
            return queuedFrames > 0 && localTick > 1 && !isSimulating && !isReplaying;
        }

        internal static bool ShouldReplaceViewLatch(bool refreshOnly, bool hasPendingLatch)
        {
            return !refreshOnly || hasPendingLatch;
        }

        internal const float ViewInterpolationMaxBufferSeconds = 0.1f;
        internal const int ViewInterpolationMaxBufferFloor = 3;

        internal static int GetViewInterpolationMaxBufferSize(int tickRate)
        {
            return Math.Max(ViewInterpolationMaxBufferFloor,
                (int)(tickRate * ViewInterpolationMaxBufferSeconds));
        }

        /// <summary>
        /// Pending samples a view buffer holds while it is presented at <see cref="viewTick"/>.
        /// Allocated up front.
        /// </summary>
        internal static int GetPredictedViewBufferSize(int tickRate)
            => GetViewInterpolationMaxBufferSize(tickRate) + 2;

        /// <summary>
        /// The view buffer of an identity or module: room for the predicted view up front, grown up
        /// to <see cref="GetViewBufferCapacity"/> only when samples queue that deep.
        /// </summary>
        internal static PredictedViewBuffer<T> CreateViewBuffer<T>(LerpFunction<T> lerp, ulong tick, T initial,
            int tickRate) where T : struct, IDisposable
            => new PredictedViewBuffer<T>(lerp, tick, initial, GetViewBufferCapacity(tickRate),
                GetPredictedViewBufferSize(tickRate));

        internal bool refreshViewLatchOnly { get; private set; }

        /// <summary>
        /// Count of view interpolation buffer overflow trims across all identities and modules
        /// since the session started. Each trim discards buffered view samples and snaps the
        /// view forward. Diagnostic only.
        /// </summary>
        public ulong viewBufferTrimsTotal { get; private set; }

        /// <summary>
        /// Count of view updates that advanced with an empty interpolation buffer across all
        /// identities and modules since the session started. The view holds its last sample on
        /// those frames. Diagnostic only.
        /// </summary>
        public ulong viewBufferStarvedFramesTotal { get; private set; }

        internal void ReportViewBufferTrim() => viewBufferTrimsTotal++;

        internal void ReportViewBufferStarved() => viewBufferStarvedFramesTotal++;

        /// <summary>
        /// Count of server-frame batches applied from the render-frame path since the session
        /// started. Diagnostic only.
        /// </summary>
        public ulong renderPhaseFrameAppliesTotal { get; private set; }

        /// <summary>
        /// Count of server-frame batches applied from the post-tick fallback for disabled
        /// managers since the session started. Active clients reconcile in Update instead.
        /// </summary>
        public ulong tickPhaseFrameAppliesTotal { get; private set; }

        /// <summary>
        /// Largest number of render frames any received server frame spent queued before being
        /// consumed, ignoring frames received before the first local tick. Diagnostic only.
        /// </summary>
        public int maxFrameApplyAgeFrames { get; private set; }

        private double _lastPerformanceReconcileTime = double.NegativeInfinity;

        internal static bool ShouldDeferReconciliation(
            bool server, ulong verifiedTick, double intervalSeconds, double now, double lastBatchTime)
        {
            return !server && verifiedTick > 0 && intervalSeconds > 0 &&
                   now - lastBatchTime < intervalSeconds;
        }

        private void ProcessQueuedFrames(bool renderPhase)
        {
            double interval = PredictionPerformanceTelemetry.reconcileIntervalSeconds;
            if (interval > 0)
            {
                double now = Time.unscaledTimeAsDouble;
                if (ShouldDeferReconciliation(cachedIsServer, _verifiedServerTick,
                        interval, now, _lastPerformanceReconcileTime))
                {
                    PredictionPerformanceTelemetry.CadenceDeferred(this);
                    if (!renderPhase)
                    {
                        UpdateInterpolation(false);
                        TickBandwidthProfiler.MarkEndOfTick();
                    }
                    return;
                }
                _lastPerformanceReconcileTime = now;
            }

            using var performance = PredictionPerformanceTelemetry.BeginBatch(this, _deltas.Count);
            onStartingToRollback?.Invoke();

            if (!renderPhase)
                UpdateInterpolation(false);

            isSimulating = true;
            isReplaying = true;

            NotifyReplayStart();

            bool applied = false;

            try
            {
                bool firstContact = _latestFrameServerTick == 0;

                while (_deltas.Count > 0)
                {
                    using var frame = _deltas.Dequeue();

                    if (frame.trackAge)
                    {
                        int age = currentFrameCount - frame.enqueuedFrame;
                        if (age > maxFrameApplyAgeFrames)
                            maxFrameApplyAgeFrames = age;
                    }

                    if (frame.serverTick <= _verifiedServerTick)
                        continue;

                    // Only a full frame can follow a frame that failed; its callbacks must not run twice.
                    if (!frame.fullFrame && _awaitingFullFrame)
                        continue;

                    isVerified = true;

                    _frameApplyHadRecordFailure = false;
                    _frameApplyHadBaselineFailure = false;
                    _applyingFrameServerTick = frame.serverTick;
                    _savedEnteringStateTick = 0;
                    _tolerateReplayHookFailures =
                        _consecutiveRejectedCheckpoints >= MaxRejectedCheckpointsBeforeTolerance;
                    _toleratedReplayHookFailures = 0;

                    if (frame.fullFrame)
                    {
                        TracePhysicsEventReset(frame.serverTick);
                        try
                        {
                            ReadFullFrame(frame.packer, frame.serverTick, frame.serverTick, frame.serverTick);
                            if (_frameApplyHadRecordFailure)
                            {
                                DropCarriedInputs();
                                MarkHistoryResyncNeeded(frame.serverTick);
                                continue;
                            }
                            SimulateFrame(frame.serverTick, HistorySaveMode.VerifiedFrame);
                            SaveEnteringState(frame.serverTick + 1);
                            _savedEnteringStateTick = frame.serverTick + 1;
                            CaptureRelayedColliders(frame.serverTick + 1);
                            _verifiedServerTick = frame.serverTick;
                            RecordRelayedFrameArrival(frame.serverTick);
                            CarryVerifiedInputs(frame.serverTick);
                        }
                        catch (Exception error)
                        {
                            HandleFrameApplicationFailure(frame, error);
                            continue;
                        }
                    }
                    else
                    {
                        try
                        {
                            RollbackToFrame(frame.packer, frame.serverTick, frame.baselineTick, frame.serverTick);
                            SimulateFrame(frame.serverTick, HistorySaveMode.VerifiedFrame);
                            SaveEnteringState(frame.serverTick + 1);
                            _savedEnteringStateTick = frame.serverTick + 1;
                            CaptureRelayedColliders(frame.serverTick + 1);
                        }
                        catch (Exception error)
                        {
                            HandleFrameApplicationFailure(frame, error);
                            continue;
                        }
                        _verifiedServerTick = frame.serverTick;
                        RecordRelayedFrameArrival(frame.serverTick);
                        CarryVerifiedInputs(frame.serverTick);
                    }

                    ApplyAcceptedFrameFeedback(frame);

                    if (_toleratedReplayHookFailures == 0)
                        _consecutiveRejectedCheckpoints = 0;

                    if (!_frameApplyHadRecordFailure)
                    {
                        _ackedServerTick = frame.serverTick;
                        if (frame.fullFrame)
                        {
                            _awaitingFullFrame = false;
                            CompleteHistoryResync(frame.serverTick);
                        }
                        // Advance the baseline floor only after decoding, replay and state capture succeed.
                        if (!_frameApplyHadBaselineFailure && isClient && !isServer && !frame.fullFrame &&
                            frame.baselineTick > _verifiedHistoryBaselineFloor)
                            _verifiedHistoryBaselineFloor = frame.baselineTick;
                    }

                    MaybeSendDesyncReport(frame.serverTick);

                    if (_deltas.Count > 0)
                        LatchRelayedViews();

                    applied = true;
                    isVerified = false;
                }

                isVerified = false;
                ClearVerifiedInputTranscript();

                if (applied)
                {
                    if (_inputStarved && _latestFrameServerTick + TargetLead + 4 > localTick)
                    {
                        localTick = _latestFrameServerTick + TargetLead + 4;
                        localTickInContext = localTick;
                        _pauseAdvanceTicks = 0;
                        _leadAdjustGateTick = localTick;
                        starvationJumpsTotal++;
                        ResetSlackController();
                        if (!firstContact)
                            PurrLogger.LogWarning($"Input starvation detected; jumping prediction head to {localTick} (server at {_latestFrameServerTick}).");
                    }

                    bool workingOffOutage = IsWorkingOffFrameOutage();
                    if (!workingOffOutage)
                        AdjustLeadFromInputMargin();

                    ulong curLead = localTick > _verifiedServerTick ? localTick - _verifiedServerTick : 0;

                    if (curLead < MinLead)
                    {
                        localTick = _verifiedServerTick + TargetLead;
                        localTickInContext = localTick;
                        _pauseAdvanceTicks = 0;
                        _leadAdjustGateTick = localTick;
                        minLeadSnapsTotal++;
                        ResetSlackController();
                    }
                    else if (curLead > absoluteMaxLead && !workingOffOutage)
                    {
                        _pauseAdvanceTicks = curLead - absoluteMaxLead;
                        leadPausesTotal++;
                    }

                    _lastFrameLocalTick = localTick;

                    SimulateFrame(_verifiedServerTick + 1, HistorySaveMode.Full);
                    _savedEnteringStateTick = 0;
                    ReplayToLatestTick(_verifiedServerTick + 2, HistorySaveMode.None);
                }

                if (!renderPhase)
                {
                    SyncTransforms();
                    UpdateInterpolation(true);
                }
                else if (applied)
                {
                    SyncTransforms();
                    refreshViewLatchOnly = true;
                    try
                    {
                        UpdateInterpolation(true);
                    }
                    finally
                    {
                        refreshViewLatchOnly = false;
                    }
                }
            }
            finally
            {
                NotifyReplayEnd();

                ClearVerifiedInputTranscript();
                _applyingFrameServerTick = 0;
                _savedEnteringStateTick = 0;
                localTickInContext = localTick;
                isVerified = false;
                isCatchingUpFrames = false;
                isReplaying = false;
                isSimulating = false;
            }

            if (applied)
            {
                if (renderPhase)
                    renderPhaseFrameAppliesTotal++;
                else tickPhaseFrameAppliesTotal++;
            }

            if (!renderPhase)
                TickBandwidthProfiler.MarkEndOfTick();

            if (applied && hierarchy)
                hierarchy.SyncNetworkMirror();

            onRollbackFinished?.Invoke();
        }

        // Repeated callback faults must not reject every replacement checkpoint indefinitely.
        internal const int MaxRejectedCheckpointsBeforeTolerance = 3;
        private int _consecutiveRejectedCheckpoints;
        private bool _tolerateReplayHookFailures;
        private int _toleratedReplayHookFailures;

        /// <summary>
        /// Client-side count of verified-replay callback exceptions that were logged and
        /// skipped under the tolerant fallback instead of rejecting the frame. Diagnostic only.
        /// </summary>
        public ulong toleratedReplayHookFailuresTotal { get; private set; }

        // Client replay rejects callback failures to avoid acknowledging a partially simulated tick.
        private bool swallowsSimulationHookFailures
            => !isVerifiedAndReplaying || cachedIsServer || _tolerateReplayHookFailures;

        private void LogSimulationHookFailure(Exception error)
        {
            if (isVerifiedAndReplaying && !cachedIsServer)
            {
                _toleratedReplayHookFailures++;
                toleratedReplayHookFailuresTotal++;
            }
            Debug.LogException(error);
        }

        private void HandleFrameApplicationFailure(in FrameDelta frame, Exception error)
        {
            DropCarriedInputs();
            _frameApplyHadRecordFailure = true;
            _frameApplyHadBaselineFailure = true;
            if (frame.fullFrame)
            {
                MarkHistoryResyncNeeded(frame.serverTick);
                PurrLogger.LogError($"Cannot apply full prediction frame {frame.serverTick}: {error}");
                if (++_consecutiveRejectedCheckpoints == MaxRejectedCheckpointsBeforeTolerance)
                    PurrLogger.LogWarning($"{_consecutiveRejectedCheckpoints} consecutive prediction checkpoints " +
                        "were rejected; callback exceptions during verified replay will now be logged and " +
                        "skipped until a frame applies cleanly.");
                return;
            }

            // Even a state-save failure can follow callbacks; require a full frame to avoid delivering them twice.
            MarkHistoryResyncNeeded(frame.serverTick);
            string reason = error is MissingPredictionBaselineException
                ? "A full sync was requested for the missing baseline."
                : "A full sync was requested after frame application failed.";
            string details = error is MissingPredictionBaselineException ? error.Message : error.ToString();
            PurrLogger.LogError($"Cannot apply prediction frame {frame.serverTick}: {details} {reason}");
        }

        readonly List<PredictedIdentity> _replayFrozenSystems = new ();

        private void NotifyReplayStart()
        {
            for (var i = 0; i < _systemsCount; i++)
            {
                var system = _systems[i];
                if (system.UsesSoftCorrectionTimeline())
                    FreezeForReplay(system);
            }
        }

        private void FreezeForReplay(PredictedIdentity system)
        {
            system.OnReplayStart();
            _replayFrozenSystems.Add(system);
        }

        private void EnableSoftCorrectionReplaySimulation(PredictedIdentity system)
        {
            for (var i = _replayFrozenSystems.Count - 1; i >= 0; i--)
            {
                if (_replayFrozenSystems[i] == system)
                    _replayFrozenSystems.RemoveAt(i);
            }

            system.OnReplayEnd();
            if (!system.IsSoftCorrectionReplaySimulating())
            {
                system.SetSoftCorrectionReplaySimulation(true);
                ++_softCorrectionReplaySimulatingCount;
            }
        }

        private void LatchRelayedViews()
        {
            for (var i = 0; i < _systemsCount; i++)
            {
                var system = _systems[i];
                if (system.PresentsRelayedView(this))
                    system.RunUpdateRollbackInterpolation(tickDelta, false);
            }
        }

        internal void HandlePredictionPolicyChanged(
            PredictedIdentity system,
            PredictionPolicy oldPolicy,
            PredictionPolicy newPolicy)
        {
            if (!isReplaying || !_systems.Contains(system))
                return;

            bool wasSoftCorrected = oldPolicy == PredictionPolicy.SoftCorrection;
            bool isSoftCorrected = newPolicy == PredictionPolicy.SoftCorrection;
            if (wasSoftCorrected == isSoftCorrected)
                return;

            if (isSoftCorrected)
            {
                for (var i = 0; i < _replayFrozenSystems.Count; i++)
                {
                    if (_replayFrozenSystems[i] == system)
                        return;
                }

                system.SetSoftCorrectionReplaySimulation(false);
                FreezeForReplay(system);
                return;
            }

            system.SetSoftCorrectionReplaySimulation(false);
            for (var i = _replayFrozenSystems.Count - 1; i >= 0; i--)
            {
                if (_replayFrozenSystems[i] != system)
                    continue;

                _replayFrozenSystems.RemoveAt(i);
                system.OnReplayEnd();
            }
        }

        private void NotifyReplayEnd()
        {
            for (var i = 0; i < _replayFrozenSystems.Count; i++)
            {
                var system = _replayFrozenSystems[i];
                if (system)
                    system.OnReplayEnd();
            }

            _replayFrozenSystems.Clear();

            for (var i = 0; i < _systemsCount; i++)
            {
                _systems[i].SetSoftCorrectionReplaySimulation(false);
                _systems[i].SetSkipReplaySpawnInitialization(false);
            }
            _softCorrectionReplaySimulatingCount = 0;
        }

        private void UpdateInterpolation(bool accumulateError)
        {
            LatchViewClock();
            for (var j = 0; j < _systemsCount; j++)
                _systems[j].RunUpdateRollbackInterpolation(tickDelta, accumulateError);
        }

        private enum HistorySaveMode
        {
            None,
            Full,
            VerifiedFrame
        }

        // The prepare loop records the systems a pass may run: every one it did not skip, and
        // every skipped one whose skip could still change. The simulate and Unity-state loops then
        // walk only those while the skip epoch and the system list hold; if either moves mid-walk,
        // the walk continues over every later system exactly as the full loop would.
        private int[] _passRoster = new int[64];
        private int _passRosterCount;
        private int _passRosterEpoch;
        private uint _passRosterRevision;
        private bool _passRosterBuilt;

        private bool PassRosterHolds() => _passRosterBuilt &&
                                          _passRosterEpoch == SimulationSkipEpoch.value &&
                                          _passRosterRevision == _systems.revision;

        private void AddToPassRoster(int index)
        {
            if (_passRosterCount == _passRoster.Length)
                Array.Resize(ref _passRoster, _passRoster.Length * 2);
            _passRoster[_passRosterCount++] = index;
        }

        private void PrepareSimulationInputs(ulong tick, float delta)
        {
            if (cachedIsServer)
            {
                _passRosterBuilt = false;
                if (_systems.hasPrepareInput)
                {
                    for (var i = 0; i < _systemsCount; i++)
                    {
                        if (_systems.RunsExtra(i, PredictedIdentity.PrepareInputPhase))
                            _systems[i].OnPrepareSimulationInputs(tick, delta);
                    }
                }
                return;
            }

            _passRosterBuilt = false;
            _passRosterCount = 0;
            _passRosterEpoch = SimulationSkipEpoch.value;
            _passRosterRevision = _systems.revision;
            for (var i = 0; i < _systemsCount; i++)
            {
                var system = _systems[i];
                if (system.SkipsCurrentSimulationPhase())
                {
                    if (!system.HasStableSimulationSkip())
                        AddToPassRoster(i);
                    continue;
                }

                AddToPassRoster(i);
                if (_systems.RunsExtra(i, PredictedIdentity.PrepareInputPhase))
                    system.OnPrepareSimulationInputs(tick, delta);
            }
            _passRosterBuilt = true;
        }

        private void SimulateSystems(ulong tick, float delta)
        {
            if (!PassRosterHolds())
            {
                for (var j = 0; j < _systemsCount; j++)
                    _systems[j].RunSimulateTick(tick, delta);
                return;
            }

            for (var k = 0; k < _passRosterCount; k++)
            {
                int index = _passRoster[k];
                _systems[index].RunSimulateTick(tick, delta);
                if (PassRosterHolds())
                    continue;
                for (var j = index + 1; j < _systemsCount; j++)
                    _systems[j].RunSimulateTick(tick, delta);
                return;
            }
        }

        private void GetLatestUnityStates()
        {
            if (!PassRosterHolds())
            {
                for (var j = 0; j < _systemsCount; j++)
                {
                    if (_systems.RunsExtra(j, PredictedIdentity.GetUnityStatePhase))
                        _systems[j].RunGetLatestUnityState();
                }
                return;
            }

            for (var k = 0; k < _passRosterCount; k++)
            {
                int index = _passRoster[k];
                if (_systems.RunsExtra(index, PredictedIdentity.GetUnityStatePhase))
                    _systems[index].RunGetLatestUnityState();
                if (PassRosterHolds())
                    continue;
                for (var j = index + 1; j < _systemsCount; j++)
                {
                    if (_systems.RunsExtra(j, PredictedIdentity.GetUnityStatePhase))
                        _systems[j].RunGetLatestUnityState();
                }
                return;
            }
        }

        private void ReplayToLatestTick(ulong verifiedTick, HistorySaveMode saveMode)
        {
            using var _ = ReplayToLatestTickMarker.Auto();

            for (ulong simTick = verifiedTick; simTick < localTick; simTick++)
                SimulateFrame(simTick, saveMode);
        }

        private void SimulateFrame(ulong verifiedTick, HistorySaveMode saveMode,
            PredictionPassKind passKind = PredictionPassKind.SpeculativeReplay)
        {
            if (saveMode == HistorySaveMode.VerifiedFrame)
                passKind = PredictionPassKind.Verified;
            using var performance = PredictionPerformanceTelemetry.BeginPass(this, passKind);
            var delta = tickDelta;
            if (time)
                delta *= time.timeScale;

            isSimulating = true;
            localTickInContext = verifiedTick;
            spawnPass++;

            try
            {
                if (isVerifiedAndReplaying && !cachedIsServer)
                    ApplyVerifiedInputs(verifiedTick);

                bool needsSaveLoop = saveMode == HistorySaveMode.Full ||
                                     ((saveMode == HistorySaveMode.VerifiedFrame || isReplaying) &&
                                      (_systems.hasDeterministic || _softCorrectionReplaySimulatingCount > 0));
                if (needsSaveLoop)
                {
                    using (SaveHistoryMarker.Auto())
                    {
                        // Full-prediction identities save regardless of verification, so the
                        // entering state the last applied frame saved for this tick still holds.
                        bool enteringStateSaved = verifiedTick == _savedEnteringStateTick;
                        for (var i = 0; i < _systemsCount; i++)
                        {
                            var system = _systems[i];
                            if (!system.isEventHandler &&
                                (saveMode == HistorySaveMode.Full ||
                                 system.isDeterministic ||
                                 system.IsSoftCorrectionReplaySimulating()) &&
                                !(enteringStateSaved && system.predictionPolicy == PredictionPolicy.FullPrediction))
                            {
                                system.RunSaveState(verifiedTick);
                            }
                        }
                    }
                }

                long prepareStarted = performance.Timestamp();
                using (SimulateInputsMarker.Auto())
                {
                    try
                    {
                        PrepareSimulationInputs(verifiedTick, delta);
                    }
                    catch (Exception e) when (swallowsSimulationHookFailures)
                    {
                        LogSimulationHookFailure(e);
                    }
                }

                performance.PrepareDone(prepareStarted);
                long simulateStarted = performance.Timestamp();
                var simulateMarker = SimulateMarker.Auto();
                try
                {
                    SimulateSystems(verifiedTick, delta);
                }
                catch (Exception e) when (swallowsSimulationHookFailures)
                {
                    LogSimulationHookFailure(e);
                }
                finally
                {
                    simulateMarker.Dispose();
                }

                performance.SimulateDone(simulateStarted);
                DoPhysicsPass(performance);

                long lateStarted = performance.Timestamp();
                var lateSimulateMarker = LateSimulateMarker.Auto();
                try
                {
                    for (var j = 0; j < _systemsCount; j++)
                    {
                        if (_systems.Runs(j, PredictedIdentity.LateSimulatePhase))
                            _systems[j].RunLateSimulateTick(delta);
                    }
                }
                catch (Exception e) when (swallowsSimulationHookFailures)
                {
                    LogSimulationHookFailure(e);
                }
                finally
                {
                    lateSimulateMarker.Dispose();
                }
                performance.LateDone(lateStarted);

                if (saveMode is HistorySaveMode.Full or HistorySaveMode.VerifiedFrame)
                {
                    if (isVerifiedAndReplaying)
                        TracePhysicsEvents("dispatch", verifiedTick);
                    var eventHandlers = _systems.eventHandlers;
                    if (eventHandlers.Count > 0)
                    {
                        using (SaveHistoryMarker.Auto())
                        {
                            for (var i = 0; i < eventHandlers.Count; i++)
                                eventHandlers[i].RunSaveState(verifiedTick);
                        }
                    }
                }

                try
                {
                    for (var i = 0; i < _systemsCount; i++)
                    {
                        if (_systems.Runs(i, PredictedIdentity.PostSimulatePhase))
                            _systems[i].RunPostSimulate();
                    }
                }
                catch (Exception e) when (swallowsSimulationHookFailures)
                {
                    LogSimulationHookFailure(e);
                }

                try
                {
                    GetLatestUnityStates();
                }
                catch (Exception e) when (swallowsSimulationHookFailures)
                {
                    LogSimulationHookFailure(e);
                }
            }
            finally
            {
                isSimulating = false;
                localTickInContext = localTick;
            }
        }

        public struct InputQueueValue
        {
            public PackedUInt count;
            public BitPacker inputPacket;
            public ulong clientTick;
            public uint viewOffset;
            /// <summary>Quantized ticks the client presented relayed objects behind its view.</summary>
            public uint relayOffset;
            // Where each input's bits sit in inputPacket; identical inputs share one span's bits.
            internal List<InputHistorySpan> spans;

            internal void Dispose()
            {
                inputPacket?.Dispose();
                if (spans != null)
                    ListPool<InputHistorySpan>.Destroy(spans);
                spans = null;
            }
        }

        public class InputQueue
        {
            public ulong highestReceivedTick;
            public ulong rawHighestReceivedTick;
            public ulong ackedServerTick;
            public ulong lastConsumedTick;
            public double pendingInputSlackMs;
            public bool hasPendingInputSlack;
            public readonly Dictionary<ulong, InputQueueValue> byTick = new (PredictionIdComparers.Ticks);
            public int Count => byTick.Count;

            // The identities of this sender's last applied roster, valid while the instance map
            // is unchanged, so a repeated roster resolves without a lookup per input.
            internal readonly List<PredictedIdentity> roster = new ();
            internal uint rosterVersion;

            // Expansion of the newest accepted upload tick. Accepted inputs never change, so a
            // later upload's repeats can resolve against it without re-expanding older blocks.
            internal BitPacker expandedTail;
            internal readonly List<InputHistorySpan> expandedTailSpans = new ();
            internal ulong expandedTailTick;
            internal bool hasExpandedTail;

            // The object of the last rejected input, so a stale object is reported once, not every tick.
            internal PredictedObjectID lastRejectedObject;
            internal bool hasRejectedObject;

            public void Clear()
            {
                foreach (var entry in byTick.Values)
                    entry.Dispose();
                byTick.Clear();
                roster.Clear();
                rawHighestReceivedTick = 0;
                pendingInputSlackMs = 0;
                hasPendingInputSlack = false;
                hasExpandedTail = false;
                expandedTailSpans.Clear();
                hasRejectedObject = false;
            }
        }

        readonly Dictionary<PlayerID, InputQueue> _clientTicks = new (PredictionIdComparers.Players);

        [ServerRpc(requireOwnership: false, channel: Channel.Unreliable, mtuExceeded: MTUBehaviour.Fragment, immediate: true)]
        private void SendInputToServerFragmented(PackedULong firstTick, byte tickCount, PackedLong frameAckDelta, BitPacker payload, RPCInfo info = default)
        {
            ReceivedInput(firstTick, tickCount, unchecked(firstTick.value + (ulong)frameAckDelta.value), payload, info);
        }

        [ServerRpc(requireOwnership: false, channel: Channel.Unreliable, immediate: true)]
        private void SendInputToServer(PackedULong firstTick, byte tickCount, PackedLong frameAckDelta, BitPacker payload, RPCInfo info = default)
        {
            ReceivedInput(firstTick, tickCount, unchecked(firstTick.value + (ulong)frameAckDelta.value), payload, info);
        }

        private ulong _lastWrittenFrameTick;

        /// <summary>
        /// Server only: the first frame that carries a change made now. Frame T is written before
        /// tick T simulates, so changes during that tick land in frame T + 1 and changes made
        /// between ticks land in the next frame, numbered with the current tick.
        /// </summary>
        internal ulong nextOutgoingFrameTick => _lastWrittenFrameTick == localTick ? localTick + 1 : localTick;

        /// <summary>
        /// Client only: sent right before mirrored NetworkIdentities spawn from a verified frame. It
        /// travels ahead of the RPCs those identities send on the same ordered channel, so the server
        /// counts this client as an observer before their ServerRpcs arrive.
        /// </summary>
        internal void AcknowledgeNetworkMirrorSpawns()
        {
            if (!isClient || isServer || _ackedServerTick == 0)
                return;

            SendNetworkMirrorAck(_ackedServerTick);
        }

        [ServerRpc(requireOwnership: false)]
        private void SendNetworkMirrorAck(PackedULong frameAck, RPCInfo info = default)
        {
            if (!_clientTicks.TryGetValue(info.sender, out var ticks))
                return;

            if (frameAck > ticks.ackedServerTick && frameAck <= localTick)
                ticks.ackedServerTick = frameAck;

            // The committed timeline covers every frame sent so far, which includes the acked one.
            if (hierarchy && _playerVisibility.TryGetValue(info.sender, out var timeline))
                hierarchy.networkMirror.SyncObservers(info.sender, timeline, ticks.ackedServerTick);
        }

        private void ReceivedInput(ulong firstTick, uint tickCount, ulong frameAck, BitPacker payload, RPCInfo info)
        {
            using (payload)
            {
                if (tickCount > MaxInputWindow ||
                    (tickCount > 0 && firstTick > ulong.MaxValue - (tickCount - 1)))
                    return;

                if (!_clientTicks.TryGetValue(info.sender, out var ticks))
                {
                    ticks = new InputQueue();
                    _clientTicks[info.sender] = ticks;
                }

                if (frameAck > ticks.ackedServerTick && frameAck <= localTick)
                    ticks.ackedServerTick = frameAck;

                if (tickCount > 0)
                {
                    ulong newestTick = firstTick + (tickCount - 1);
                    if (newestTick > ticks.rawHighestReceivedTick)
                    {
                        ticks.rawHighestReceivedTick = newestTick;

                        if (_serverTickBoundaryTime > 0 && _tickManager != null)
                        {
                            double deadline = _serverTickBoundaryTime +
                                ((long)newestTick - (long)localTick + 1) * _tickManager.tickDeltaDouble;
                            ticks.pendingInputSlackMs = (deadline - Time.unscaledTimeAsDouble) * 1000d;
                            ticks.hasPendingInputSlack = true;
                        }
                    }
                }

                bool anyTickNeeded = false;
                ulong firstNeededTick = 0;
                for (uint i = 0; i < tickCount; i++)
                {
                    ulong tick = firstTick + i;
                    if (tick < localTick || tick <= ticks.lastConsumedTick)
                        continue;
                    if (tick > localTick && tick - localTick > MaxInputWindow * 2)
                        continue;
                    if (ticks.byTick.ContainsKey(tick))
                        continue;
                    anyTickNeeded = true;
                    firstNeededTick = tick;
                    break;
                }

                if (!anyTickNeeded)
                    return;

                using var expandedA = BitPackerPool.Get();
                using var expandedB = BitPackerPool.Get();
                var prevExpanded = expandedA;
                var curExpanded = expandedB;
                var prevSpans = _recvPrevSpans;
                var curSpans = _recvCurSpans;
                prevSpans.Clear();
                curSpans.Clear();

                uint startIndex = 0;
                uint rawViewOffset = 0;
                uint relayOffset = 0;
                if (ticks.hasExpandedTail && ticks.expandedTailTick >= firstTick &&
                    ticks.expandedTailTick < firstNeededTick)
                {
                    startIndex = checked((uint)(ticks.expandedTailTick - firstTick + 1));
                    for (uint i = 0; i < startIndex; i++)
                    {
                        ReadViewOffset(payload, ref rawViewOffset);
                        ReadRelayOffset(payload, ref relayOffset);
                        PackedUInt skippedBits = default;
                        Packer<PackedUInt>.Read(payload, ref skippedBits);
                        payload.SkipBits(checked((int)skippedBits.value));
                    }
                    prevExpanded.WriteBitsWithoutConsumingIt(ticks.expandedTail, ticks.expandedTail.positionInBits);
                    prevSpans.AddRange(ticks.expandedTailSpans);
                }

                for (uint i = startIndex; i < tickCount; i++)
                {
                    uint viewOffset = ClampViewOffset(
                        ReadViewOffset(payload, ref rawViewOffset), maxLagCompensationTicks);
                    ReadRelayOffset(payload, ref relayOffset);
                    PackedUInt blockBits = default;
                    Packer<PackedUInt>.Read(payload, ref blockBits);

                    ulong tick = firstTick + i;
                    int blockStart = payload.positionInBits;

                    curExpanded.ResetPositionAndMode(false);
                    curSpans.Clear();
                    bool indexedPrevious = false;

                    bool keptRoster = i > 0 && Packer<bool>.Read(payload);
                    PackedUInt count;
                    if (keptRoster)
                    {
                        count = (uint)prevSpans.Count;
                        if (count.value > 0 && !ExpandUploadPatches(payload, blockStart + (int)blockBits.value, count.value,
                                prevExpanded, prevSpans, curExpanded, curSpans))
                            return;
                    }
                    else
                    {
                        count = default;
                        Packer<PackedUInt>.Read(payload, ref count);
                    }

                    for (uint e = 0; !keptRoster && e < count.value; e++)
                    {
                        PredictedComponentID pid = default;
                        Packer<PredictedComponentID>.Read(payload, ref pid);
                        bool repeat = Packer<bool>.Read(payload);

                        int payloadLength;
                        int origin = -1;

                        if (repeat)
                        {
                            if (TryFindPreviousInputSpan(prevSpans, (int)e, pid, _receivePreviousInputIndex,
                                    ref indexedPrevious, out int previousIndex))
                            {
                                var prevSpan = prevSpans[previousIndex];
                                origin = curExpanded.positionInBits;
                                curExpanded.WriteBitDataWithoutConsumingIt(
                                    new BitData(prevExpanded, prevSpan.bitOrigin, prevSpan.bitLength));
                                payloadLength = prevSpan.bitLength;
                                curSpans.Add(new InputHistorySpan
                                {
                                    id = pid,
                                    bitOrigin = origin,
                                    bitLength = payloadLength
                                });
                            }

                            if (origin < 0)
                                return;
                        }
                        else if (Packer<bool>.Read(payload))
                        {
                            if (!TryShareSameUploadSpan(payload, (int)e, pid, curSpans))
                                return;
                        }
                        else
                        {
                            PackedUInt bits = default;
                            Packer<PackedUInt>.Read(payload, ref bits);
                            payloadLength = checked((int)bits.value);
                            int sourceOrigin = payload.positionInBits;
                            payload.SkipBits(payloadLength);

                            origin = curExpanded.positionInBits;
                            curExpanded.WriteBitDataWithoutConsumingIt(
                                new BitData(payload, sourceOrigin, payloadLength));
                            curSpans.Add(new InputHistorySpan
                            {
                                id = pid,
                                bitOrigin = origin,
                                bitLength = payloadLength
                            });
                        }
                    }

                    if (payload.positionInBits - blockStart != (int)blockBits.value)
                        return;

                    bool tooOld = tick < localTick || tick <= ticks.lastConsumedTick;
                    bool tooFar = tick > localTick && tick - localTick > MaxInputWindow * 2;

                    if (!tooOld && !tooFar && !ticks.byTick.ContainsKey(tick))
                    {
                        var slice = BitPackerPool.Get();
                        int expandedBits = curExpanded.positionInBits;
                        slice.WriteBitDataWithoutConsumingIt(new BitData(curExpanded, 0, expandedBits));
                        slice.ResetPositionAndMode(true);

                        if (tick > ticks.highestReceivedTick)
                            ticks.highestReceivedTick = tick;

                        var spans = ListPool<InputHistorySpan>.Instantiate();
                        spans.AddRange(curSpans);
                        ticks.byTick[tick] = new InputQueueValue
                        {
                            count = count,
                            inputPacket = slice,
                            clientTick = tick,
                            viewOffset = viewOffset,
                            relayOffset = relayOffset,
                            spans = spans
                        };
                    }

                    (prevExpanded, curExpanded) = (curExpanded, prevExpanded);
                    (prevSpans, curSpans) = (curSpans, prevSpans);
                }

                ulong newestUploadTick = firstTick + (tickCount - 1);
                ticks.hasExpandedTail = ticks.byTick.ContainsKey(newestUploadTick);
                if (ticks.hasExpandedTail)
                {
                    ticks.expandedTail ??= new BitPacker(Math.Max(32, prevExpanded.positionInBytes + 8));
                    ticks.expandedTail.ResetPositionAndMode(false);
                    ticks.expandedTail.WriteBitsWithoutConsumingIt(prevExpanded, prevExpanded.positionInBits);
                    ticks.expandedTailSpans.Clear();
                    ticks.expandedTailSpans.AddRange(prevSpans);
                    ticks.expandedTailTick = newestUploadTick;
                }
            }
        }

        // An input identical to an earlier one of the same tick reads that input's bits.
        internal static bool TryShareSameUploadSpan(BitPacker payload, int entry, PredictedComponentID id,
            List<InputHistorySpan> curSpans)
        {
            uint distance = Packer<PackedUInt>.Read(payload);
            if (distance >= (uint)entry || entry - (int)distance - 1 >= curSpans.Count)
                return false;
            var earlier = curSpans[entry - (int)distance - 1];
            curSpans.Add(new InputHistorySpan { id = id, bitOrigin = earlier.bitOrigin, bitLength = earlier.bitLength });
            return true;
        }

        // A tick that keeps the previous tick's roster repeats, patches or resends each input in order.
        internal static bool ExpandUploadPatches(BitPacker payload, int blockEnd, uint count,
            BitPacker prevExpanded, List<InputHistorySpan> prevSpans, BitPacker curExpanded,
            List<InputHistorySpan> curSpans)
        {
            if (count != (uint)prevSpans.Count)
                return false;

            try
            {
                for (var e = 0; e < prevSpans.Count; e++)
                {
                    var prevSpan = prevSpans[e];
                    var before = new BitData(prevExpanded, prevSpan.bitOrigin, prevSpan.bitLength);
                    int origin = curExpanded.positionInBits;
                    int length = prevSpan.bitLength;
                    if (Packer<bool>.Read(payload))
                        curExpanded.WriteBitDataWithoutConsumingIt(before);
                    else if (Packer<bool>.Read(payload))
                    {
                        if (!TryShareSameUploadSpan(payload, e, prevSpan.id, curSpans))
                            return false;
                        continue;
                    }
                    else if (Packer<bool>.Read(payload))
                        InputHistoryDelta.Read(payload, blockEnd, in before, curExpanded);
                    else
                    {
                        length = checked((int)(uint)Packer<PackedUInt>.Read(payload));
                        int sourceOrigin = payload.positionInBits;
                        payload.SkipBits(length);
                        curExpanded.WriteBitDataWithoutConsumingIt(new BitData(payload, sourceOrigin, length));
                    }
                    curSpans.Add(new InputHistorySpan { id = prevSpan.id, bitOrigin = origin, bitLength = length });
                }
            }
            catch (MissingPredictionBaselineException)
            {
                return false;
            }

            return true;
        }

        private uint _instanceMapVersion;

        // A system's modules went from none to some or back, which changes its LateSimulate phase.
        internal void RefreshSystemPhases(PredictedIdentity system) => _systems.RefreshPhases(system);

        private void HandleIncomingInput(in InputQueueValue entry, PlayerID sender, InputQueue queue)
        {
            var spans = entry.spans;
            if (spans == null)
                return;

            var inputPacket = entry.inputPacket;
            var roster = queue.roster;
            if (queue.rosterVersion != _instanceMapVersion)
            {
                roster.Clear();
                queue.rosterVersion = _instanceMapVersion;
            }

            try
            {
                bool senderIsServer = sender == default;
                int count = spans.Count;

                for (var i = 0; i < count; i++)
                {
                    var span = spans[i];
                    var pid = span.id;
                    PredictedIdentity system;
                    bool known;
                    if (i < roster.Count && roster[i] is { } cached && cached.id.Equals(pid))
                    {
                        system = cached;
                        known = true;
                    }
                    else
                    {
                        known = _instanceMap.TryGetValue(pid, out system);
                        if (i < roster.Count)
                            roster[i] = system;
                        else if (i == roster.Count)
                            roster.Add(system);
                    }

                    if (known && system.IsOwner(sender, senderIsServer))
                    {
                        inputPacket.SetBitPosition(span.bitOrigin);
                        system.QueueInput(inputPacket, sender);
                    }
                    // Every input has its own span, so a rejected one does not cost the sender the rest.
                    else ReportRejectedInput(sender, queue, pid, known ? system : null);
                }
            }
            catch
            {
                /* ignored */
            }
        }

        // Tick at which the server deleted an input identity or took it from its owner. The client keeps
        // sending that input until the frame reaches it, so rejections right after are expected.
        private readonly Dictionary<PredictedComponentID, ulong> _inputControlEndedAt = new(PredictionIdComparers.Components);
        private readonly List<PredictedComponentID> _inputControlPruneScratch = new();
        private int _inputControlPruneAt = 64;

        internal void NoteInputControlEnded(PredictedIdentity system)
        {
            if (!cachedIsServer || !system.hasInput)
                return;

            if (_inputControlEndedAt.Count >= _inputControlPruneAt)
            {
                ulong window = verifiedHistoryWindowTicks;
                foreach (var pair in _inputControlEndedAt)
                {
                    if (localTick - pair.Value > window)
                        _inputControlPruneScratch.Add(pair.Key);
                }

                for (var i = 0; i < _inputControlPruneScratch.Count; i++)
                    _inputControlEndedAt.Remove(_inputControlPruneScratch[i]);
                _inputControlPruneScratch.Clear();
                _inputControlPruneAt = Math.Max(64, _inputControlEndedAt.Count * 2);
            }

            _inputControlEndedAt[system.id] = localTick;
        }

        private void ReportRejectedInput(PlayerID sender, InputQueue queue, PredictedComponentID pid, PredictedIdentity system)
        {
            if (_inputControlEndedAt.TryGetValue(pid, out var endedAt) && localTick - endedAt <= verifiedHistoryWindowTicks)
                return;

            if (queue.hasRejectedObject && queue.lastRejectedObject.Equals(pid.objectId))
                return;

            queue.hasRejectedObject = true;
            queue.lastRejectedObject = pid.objectId;

            if (system)
            {
                PurrLogger.LogWarning(
                    $"Ignoring input from {sender} for '{system.name}' ({pid}): it is controlled by " +
                    $"{system.owner?.ToString() ?? "the server"}, not by {sender}.", system);
            }
            else
            {
                PurrLogger.LogWarning(
                    $"Ignoring input from {sender} for {pid}: the server has no such object. The client most likely " +
                    "created it on its own, for example with hierarchy.Create outside Simulate, and the next server " +
                    "state removes it there.");
            }
        }

        private void Update()
        {
            PredictionPerformanceTelemetry.ObserveFrame(this);
            if (isSpawned && isServer)
                FlushPendingServerFrames();
            if (isSpawned && isClient && !isServer)
            {
                ResendCachedInput();
                SendPendingHistoryResyncRequest();

                // NetworkManager.Update (-999) finishes catch-up before this Update (1000) reconciles once.
                if (ShouldApplyQueuedFramesInRenderPhase(localTick, _deltas.Count, isSimulating, isReplaying))
                    ProcessQueuedFrames(true);
            }

            if (_updateViewMode != UpdateViewMode.Update)
                return;

            if (!isClient)
                return;

            UpdateView();
        }

        private readonly List<PredictedTransform> _detachedGraphicsToHide = new();

        internal void HideDetachedGraphicsAtEndOfFrame(PredictedTransform predictedTransform)
            => _detachedGraphicsToHide.Add(predictedTransform);

        private void HidePendingDetachedGraphics()
        {
            for (var i = 0; i < _detachedGraphicsToHide.Count; i++)
            {
                var pending = _detachedGraphicsToHide[i];
                if (pending)
                    pending.HideDetachedGraphicsIfInactive();
            }

            _detachedGraphicsToHide.Clear();
        }

        private void LateUpdate()
        {
            HidePendingDetachedGraphics();
            MaintainVerifiedStoreStorage();

            if (_updateViewMode != UpdateViewMode.LateUpdate)
                return;

            if (!isClient)
                return;

            UpdateView();
        }

        internal uint viewPassId { get; private set; }

        private void UpdateView()
        {
            viewPassId++;

            var updateViewMarker = UpdateViewMarker.Auto();
            try
            {
                var dt = Time.unscaledDeltaTime;
                AdvanceViewClock(dt);
                AdvanceRelayViewOffset(dt);
                for (var i = 0; i < _systemsCount; i++)
                    _systems[i].RunUpdateView(dt);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                updateViewMarker.Dispose();
            }

            LateUpdateView();
        }

        private void LateUpdateView()
        {
            var lateUpdateViewMarker = UpdateViewMarker.Auto();
            try
            {
                var dt = Time.unscaledDeltaTime;
                for (var i = 0; i < _systemsCount; i++)
                {
                    if (_systems.RunsExtra(i, PredictedIdentity.LateUpdateViewPhase))
                        _systems[i].RunLateUpdateView(dt);
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                lateUpdateViewMarker.Dispose();
            }
        }

        private PredictedPrefabs _prefabLookupSource;
        private int _prefabLookupCount;
        private Dictionary<GameObject, int> _prefabLookup;

        public bool TryGetPrefab(int pid, out GameObject prefab)
        {
            if (pid < 0 || pid >= _predictedPrefabs.prefabs.Count)
            {
                prefab = null;
                return false;
            }

            prefab = _predictedPrefabs.prefabs[pid].prefab;
            return true;
        }

        public bool TryGetPrefab(GameObject prefab, out int id)
        {
            if (!_predictedPrefabs)
            {
                PurrLogger.LogError($"No predicted prefabs scriptable found on prediction manager! Make sure you've populated the field.", this);
                id = -1;
                return false;
            }

            var prefabs = _predictedPrefabs.prefabs;
            if (!prefab)
            {
                for (id = 0; id < prefabs.Count; id++)
                {
                    if (prefabs[id].prefab == prefab)
                        return true;
                }
                id = -1;
                return false;
            }

            if (_prefabLookup == null || !ReferenceEquals(_prefabLookupSource, _predictedPrefabs) ||
                _prefabLookupCount != prefabs.Count)
            {
                _prefabLookup ??= new Dictionary<GameObject, int>(prefabs.Count);
                _prefabLookup.Clear();
                for (int i = 0; i < prefabs.Count; i++)
                {
                    var p = prefabs[i].prefab;
                    if (p && !_prefabLookup.ContainsKey(p))
                        _prefabLookup[p] = i;
                }
                _prefabLookupSource = _predictedPrefabs;
                _prefabLookupCount = prefabs.Count;
            }

            if (_prefabLookup.TryGetValue(prefab, out id) && id < prefabs.Count && prefabs[id].prefab == prefab)
                return true;

            for (id = 0; id < prefabs.Count; id++)
            {
                if (prefabs[id].prefab == prefab)
                {
                    _prefabLookup[prefab] = id;
                    return true;
                }
            }

            id = -1;
            return false;
        }

        public static void ProperlySetPosAndRot(Transform transform, Vector3 position, Quaternion rotation)
        {
#if UNITY_PHYSICS_2D
            if (transform.TryGetComponent(out Rigidbody2D rb2d))
            {
                rb2d.position = position;
                rb2d.rotation = rotation.eulerAngles.z;
                transform.SetPositionAndRotation(position, rotation);
                return;
            }
#endif
#if UNITY_PHYSICS_3D
            if  (transform.TryGetComponent(out Rigidbody rb))
            {
                rb.position = position;
                rb.rotation = rotation;
                transform.SetPositionAndRotation(position, rotation);
                return;
            }

            if (transform.TryGetComponent(out CharacterController ctrler) && ctrler.enabled)
            {
                ctrler.enabled = false;
                transform.SetPositionAndRotation(position, rotation);
                ctrler.enabled = true;
                return;
            }
#endif
            transform.SetPositionAndRotation(position, rotation);
        }

        internal GameObject InternalCreate(GameObject prefab, Vector3 position, Quaternion rotation, out bool fromPool)
        {
            if (_pools.TryGetPool(prefab, out var pool))
            {
                var go = pool.Allocate();
                var trs = go.transform;
                ProperlySetPosAndRot(trs, position, rotation);
                trs.SetParent(null);
                if (!go.activeSelf)
                    go.SetActive(true);
                fromPool = true;
                return go;
            }
            else
            {
                var go = UnityProxy.InstantiateDirectly(prefab, position, rotation, gameObject.scene);
                if (!go.activeSelf)
                    go.SetActive(true);
                fromPool = false;
                return go;
            }
        }

        internal void InternalDelete(PackedInt prefabId, GameObject instance)
        {
            int pid = prefabId;

            if (!_predictedPrefabs || pid < 0 || pid >= _predictedPrefabs.prefabs.Count)
            {
                UnregisterInstance(instance, false, true);
                UnityProxy.DestroyImmediateDirectly(instance);
                return;
            }

            var prefabsInfo = _predictedPrefabs.prefabs[pid];

            if (!prefabsInfo.pooled)
            {
                UnregisterInstance(instance, false, true);
                UnityProxy.DestroyImmediateDirectly(instance);
                return;
            }

            if (_pools != null && _pools.TryGetPool(prefabsInfo.prefab, out var pool))
            {
                UnregisterPooledInstance(instance);
                pool.Delete(instance);
            }
            else
            {
                UnregisterInstance(instance, false, true);
                UnityProxy.DestroyImmediateDirectly(instance);
            }
        }

        public void SetOwnership(PredictedObjectID? root, PlayerID? player, bool cascade = true)
        {
            if (!hierarchy.TryGetGameObject(root, out var rootGo))
                return;

            var children = ListPool<PredictedIdentity>.Instantiate();

            if (cascade)
                hierarchy.CollectInstanceIdentities(rootGo, root!.Value, children);
            else
                rootGo.GetComponents(children);

            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];
                child.SetOwner(player);
            }

            ListPool<PredictedIdentity>.Destroy(children);

            if (hierarchy && isServer)
                hierarchy.networkMirror.OnOwnershipChanged(root!.Value, player, cascade);
        }

        public static bool TryGetClosestPredictedID(GameObject go, out PredictedComponentID pid)
        {
            if (!go)
            {
                pid = default;
                return false;
            }

            if (go.TryGetComponent<PredictedIdentity>(out var identity))
            {
                pid = identity.id;
                return true;
            }

            var parent = go.GetComponentInParent<PredictedIdentity>();
            if (parent != null)
            {
                pid = parent.id;
                return true;
            }

            pid = default;
            return false;
        }
    }
}
