#if UNITY_PHYSICS_3D
using System.Reflection;
using NUnit.Framework;
using PurrNet.Modules;
using PurrNet.Prediction.Prebuilt;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PurrNet.Prediction.Tests.Editor
{
    /// <summary>
    /// Built-in components must query the physics scene of the scene they live in. A scene loaded with
    /// LocalPhysicsMode.Physics3D has its own PhysicsScene, so static Physics queries (which only see the
    /// default physics scene) found no ground for RigidbodyJump and let projectiles pass through walls.
    /// Edit mode can't load a LocalPhysicsMode scene, so a preview scene stands in: it gets its own
    /// PhysicsScene the same way.
    /// </summary>
    public sealed class LocalPhysicsSceneQueryTests
    {
        Scene _scene;
        GameObject _managerObject;
        GameObject _networkObject;

        [OneTimeSetUp]
        public void RegisterPackers() => NetworkManager.CallAllRegisters();

        [SetUp]
        public void SetUp()
        {
            _scene = EditorSceneManager.NewPreviewScene();
            Assert.That(_scene.GetPhysicsScene(), Is.Not.EqualTo(Physics.defaultPhysicsScene),
                "the test scene must have its own physics scene");

            var floor = new GameObject("Floor");
            SceneManager.MoveGameObjectToScene(floor, _scene);
            floor.transform.localScale = new Vector3(10f, 1f, 10f); // top face at y = 0.5
            floor.AddComponent<BoxCollider>();
            Physics.SyncTransforms();
        }

        [TearDown]
        public void TearDown()
        {
            if (_managerObject)
                Object.DestroyImmediate(_managerObject);
            if (_networkObject)
                Object.DestroyImmediate(_networkObject);
            EditorSceneManager.ClosePreviewScene(_scene);
        }

        [Test]
        public void RigidbodyJumpFindsGroundInLocalPhysicsScene()
        {
            var player = new GameObject("Player");
            SceneManager.MoveGameObjectToScene(player, _scene);
            player.transform.position = new Vector3(0f, 0.6f, 0f);
            var jump = player.AddComponent<RigidbodyJump>();
            player.GetComponent<Rigidbody>().isKinematic = true;

            typeof(RigidbodyJump).GetField("groundLayer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(jump, (LayerMask)~0);
            Physics.SyncTransforms();

            var isGrounded = (bool)typeof(RigidbodyJump)
                .GetMethod("IsGrounded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(jump, null);

            Assert.That(isGrounded, Is.True, "the floor in the player's own physics scene is ground");
        }

        [Test]
        public void ProjectileHitsWallInLocalPhysicsScene()
        {
            _managerObject = new GameObject("PredictionManager");
            var manager = _managerObject.AddComponent<PredictionManager>();

            var go = new GameObject("Projectile");
            SceneManager.MoveGameObjectToScene(go, _scene);
            go.transform.position = new Vector3(0f, 1.2f, 0f);
            var projectile = go.AddComponent<LocalSceneProjectileProbe>();
            projectile.AttachForTest(manager);

            var state = new ProjectileState3D
            {
                velocity = new Vector3(0f, -10f, 0f),
                radius = 0.1f
            };

            // One step travels 1 m: without a hit it would end at y = 0.2, inside the floor.
            projectile.SimulateForTest(ref state, 0.1f);

            Assert.That(go.transform.position.y, Is.GreaterThan(0.5f), "the projectile must stop on the floor");
            Assert.That(state.velocity.y, Is.GreaterThanOrEqualTo(0f), "the hit must cancel the downward velocity");
            state.overlappingTriggers.Dispose();
        }

        [Test]
        public void ProjectileOverlapFindsTriggerInLocalPhysicsScene()
        {
            _networkObject = new GameObject("Network");
            var network = _networkObject.AddComponent<NetworkManager>();
            Set(typeof(NetworkManager), network, "_clientTickManager", new TickManager(20, network, null, false));
            _managerObject = new GameObject("PredictionManager");
            var manager = _managerObject.AddComponent<PredictionManager>();
            Set(typeof(NetworkIdentity), manager, "<networkManager>k__BackingField", network);
            Set(typeof(PredictionManager), manager, "<tickRate>k__BackingField", 20);
            manager.SetIsSpawned(true, false);
            Set(typeof(PredictionManager), manager, "<physics3d>k__BackingField", manager.RegisterSystem<Predicted3DPhysics>());

            // A trigger zone far above the floor that encloses the whole step. The sphere cast starts inside it,
            // so the cast never reports it: only the overlap query can find it.
            var zone = new GameObject("Zone");
            SceneManager.MoveGameObjectToScene(zone, _scene);
            zone.transform.position = new Vector3(0f, 10f, 0f);
            var zoneCollider = zone.AddComponent<BoxCollider>();
            zoneCollider.isTrigger = true;
            zoneCollider.size = new Vector3(4f, 4f, 4f);
            var zoneIdentity = zone.AddComponent<PredictedPhysicsCallbacks>();

            var go = new GameObject("Projectile");
            SceneManager.MoveGameObjectToScene(go, _scene);
            go.transform.position = new Vector3(0f, 10f, 0f);
            var projectile = go.AddComponent<LocalSceneProjectileProbe>();

            manager.RegisterInstance(zone, new PredictedObjectID(10), null, false, false);
            manager.RegisterInstance(go, new PredictedObjectID(20), null, false, false);
            Physics.SyncTransforms();

            var state = new ProjectileState3D
            {
                velocity = new Vector3(0f, -1f, 0f),
                radius = 0.1f
            };

            projectile.SimulateForTest(ref state, 0.1f);

            bool found = false;
            int count = state.overlappingTriggers.isDisposed ? 0 : state.overlappingTriggers.Count;
            for (int i = 0; i < count; i++)
                found |= state.overlappingTriggers[i].Equals(zoneIdentity.id);
            if (!state.overlappingTriggers.isDisposed)
                state.overlappingTriggers.Dispose();

            Assert.That(found, Is.True, "the trigger in the projectile's own physics scene must be overlapping");
        }

        static void Set(System.Type type, object target, string fieldName, object value)
        {
            var field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, $"Missing field {type.Name}.{fieldName}");
            field!.SetValue(target, value);
        }
    }

    public sealed class LocalSceneProjectileProbe : PredictedProjectile3D
    {
        public void AttachForTest(PredictionManager manager) => predictionManager = manager;

        public void SimulateForTest(ref ProjectileState3D state, float delta) => Simulate(ref state, delta);
    }
}
#endif
