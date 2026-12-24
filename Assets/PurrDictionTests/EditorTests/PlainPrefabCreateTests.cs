using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PurrNet.Modules;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace PurrNet.Prediction.Tests.Editor
{
    /// <summary>
    /// hierarchy.Create on a prefab without any predicted component (a plain particle-system prefab)
    /// must not fail silently. Such prefabs are left out of the auto-generated PredictedPrefabs list,
    /// so the lookup misses and Create used to return null without a word.
    /// </summary>
    public sealed class PlainPrefabCreateTests
    {
        readonly List<GameObject> _cleanup = new ();
        readonly List<Object> _assetCleanup = new ();
        PredictionManager _manager;

        [TearDown]
        public void TearDown()
        {
            if (_manager)
            {
                var poolParent = GetField<GameObject>(typeof(PredictionManager), _manager, "_poolParent");
                if (poolParent)
                    Object.DestroyImmediate(poolParent);
                _manager = null;
            }

            for (var i = 0; i < _cleanup.Count; i++)
            {
                if (_cleanup[i])
                    Object.DestroyImmediate(_cleanup[i]);
            }

            for (var i = 0; i < _assetCleanup.Count; i++)
            {
                if (_assetCleanup[i])
                    Object.DestroyImmediate(_assetCleanup[i]);
            }

            _cleanup.Clear();
            _assetCleanup.Clear();
        }

        GameObject Track(GameObject go)
        {
            _cleanup.Add(go);
            return go;
        }

        [Test]
        public void CreateOfUnlistedPlainPrefabLogsClearError()
        {
            var hierarchy = CreateHierarchyWorld();

            var predicted = Track(new GameObject("PredictedPrefab"));
            predicted.AddComponent<PredictedGameObject>();

            var particles = Track(new GameObject("ParticlePrefab"));
            particles.AddComponent<ParticleSystem>();

            // What auto-generation produces: only prefabs carrying a PredictedIdentity are listed.
            RegisterPrefabs(predicted);

            LogAssert.Expect(LogType.Error, new Regex("ParticlePrefab.*PredictedIdentity"));
            var id = hierarchy.Create(particles, Vector3.one, Quaternion.identity);

            Assert.That(id.HasValue, Is.False, "a prefab without predicted components cannot be spawned");
        }

        [Test]
        public void CreateOfListedPlainPrefabLogsClearError()
        {
            var hierarchy = CreateHierarchyWorld();

            var particles = Track(new GameObject("ParticlePrefab"));
            particles.AddComponent<ParticleSystem>();

            RegisterPrefabs(particles);

            LogAssert.Expect(LogType.Error, new Regex("ParticlePrefab.*PredictedIdentity"));
            LogAssert.Expect(LogType.Error, new Regex("Failed to get prefab"));
            var id = hierarchy.Create(particles, Vector3.one, Quaternion.identity);

            Assert.That(id.HasValue, Is.False, "a prefab without predicted components cannot be spawned");
        }

        [Test]
        public void CreateOfPrefabWithPredictedComponentSpawns()
        {
            var hierarchy = CreateHierarchyWorld();

            var particles = Track(new GameObject("ParticlePrefab"));
            particles.AddComponent<ParticleSystem>();
            particles.AddComponent<PredictedGameObject>();

            RegisterPrefabs(particles);

            var id = hierarchy.Create(particles, Vector3.one, Quaternion.identity);

            Assert.That(id.HasValue, Is.True);
            Assert.That(hierarchy.TryGetGameObject(id, out var instance), Is.True);
            Track(instance);
            Assert.That(instance.transform.position, Is.EqualTo(Vector3.one));
        }

        void RegisterPrefabs(params GameObject[] prefabs)
        {
            var prefabsAsset = ScriptableObject.CreateInstance<PredictedPrefabs>();
            prefabsAsset.autoGenerate = false;
            _assetCleanup.Add(prefabsAsset);
            for (var i = 0; i < prefabs.Length; i++)
                prefabsAsset.prefabs.Add(new PredictedPrefab { prefab = prefabs[i], pooled = false });

            _manager.predictedPrefabs = prefabsAsset;
        }

        PredictedHierarchy CreateHierarchyWorld()
        {
            PurrNet.Utils.Hasher.PrepareType<PredictedHierarchyState>();
            PurrNet.Utils.Hasher.PrepareType<InstanceDetails>();
            PurrNet.Utils.Hasher.PrepareType<PredictedObjectID>();
            PurrNet.Utils.Hasher.PrepareType<PredictedComponentID>();
            PurrNet.Utils.Hasher.PrepareType<PredictedGameObjectState>();

            var networkObject = Track(new GameObject("NetworkManager"));
            var managerObject = Track(new GameObject("PredictionManager"));

            var networkManager = networkObject.AddComponent<NetworkManager>();
            var tickManager = new TickManager(20, networkManager, null, false);
            SetField(typeof(NetworkManager), networkManager, "_clientTickManager", tickManager);

            _manager = managerObject.AddComponent<PredictionManager>();
            SetField(typeof(NetworkIdentity), _manager, "<networkManager>k__BackingField", networkManager);
            SetField(typeof(PredictionManager), _manager, "<tickRate>k__BackingField", 20);
            _manager.SetIsSpawned(true, false);

            var hierarchy = _manager.RegisterSystem<PredictedHierarchy>();
            SetField(typeof(PredictionManager), _manager, "<hierarchy>k__BackingField", hierarchy);
            return hierarchy;
        }

        private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.NonPublic;

        private static void SetField(Type declaringType, object target, string fieldName, object value)
        {
            var field = declaringType.GetField(fieldName, InstanceFields);
            Assert.That(field, Is.Not.Null, $"Missing field {declaringType.FullName}.{fieldName}");
            field.SetValue(target, value);
        }

        private static T GetField<T>(Type declaringType, object target, string fieldName)
        {
            var field = declaringType.GetField(fieldName, InstanceFields);
            Assert.That(field, Is.Not.Null, $"Missing field {declaringType.FullName}.{fieldName}");
            return (T)field.GetValue(target);
        }
    }
}
