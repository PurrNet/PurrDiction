using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet.Modules;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PurrNet.Prediction.Tests.Editor
{
    /// <summary>
    /// A body moved far inside Simulate and followed by ResetInterpolation() in the same tick must
    /// show its graphics at the new pose on the next rendered frame, instead of sliding there from
    /// the old pose over the following tick.
    /// </summary>
    public sealed class PredictedTransformTeleportViewTests
    {
        const int TickRate = 20;
        const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.NonPublic;

        static readonly Vector3 Start = new (0f, 0f, 0f);
        static readonly Vector3 Target = new (12f, 3f, 0f);

        readonly List<Object> _cleanup = new ();
        PredictionManager _manager;
        PredictionViewClock _clock;
        bool _previousIgnoreFailingMessages;

        public enum Body
        {
            Transform,
#if UNITY_PHYSICS_2D
            Rigidbody2D,
#endif
#if UNITY_PHYSICS_3D
            Rigidbody,
#endif
        }

        [OneTimeSetUp]
        public void RegisterPackers() => NetworkManager.CallAllRegisters();

        [SetUp]
        public void SetUp()
        {
            _previousIgnoreFailingMessages = UnityEngine.TestTools.LogAssert.ignoreFailingMessages;
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
        }

        [TearDown]
        public void TearDown()
        {
            for (var i = _cleanup.Count - 1; i >= 0; i--)
            {
                if (_cleanup[i])
                    Object.DestroyImmediate(_cleanup[i]);
            }

            _cleanup.Clear();
            _manager = null;
            _clock = null;
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = _previousIgnoreFailingMessages;
        }

        [Test]
        public void ResetInterpolationAfterMoveInSimulateSnapsGraphics([Values] Body body)
        {
            var (predictedTransform, graphics, mover) = CreateWorld(body);

            // A few still ticks so the view buffer holds the start pose.
            for (var i = 0; i < 3; i++)
                TickAndRender(predictedTransform, 1f);
            Assert.That(Vector3.Distance(graphics.position, Start), Is.LessThan(1e-3f), "precondition: graphics at start");

            mover.teleportTo = Target;
            ulong teleportTick = _manager.localTick;
            Tick();
            Assert.That(Vector3.Distance(predictedTransform.currentState.unityPosition, Target), Is.LessThan(1e-3f),
                "precondition: the simulated state jumped");

            // Every frame presented after the teleport tick must already show the target.
            for (var step = 1; step <= 4; step++)
            {
                double viewTick = teleportTick + step / 4d;
                Render(predictedTransform, viewTick);
                Assert.That(Vector3.Distance(graphics.position, Target), Is.LessThan(1e-3f),
                    $"{body}: graphics at {graphics.position} on view tick {viewTick:0.00} after teleporting to {Target}");
            }
        }

        (PredictedTransform, Transform, TeleportInSimulate) CreateWorld(Body body)
        {
            var networkObject = Track(new GameObject("NetworkManager"));
            var managerObject = Track(new GameObject("PredictionManager"));
            var networkManager = networkObject.AddComponent<NetworkManager>();
            _manager = CreateSpawnedPredictionManager(managerObject, networkManager);
            _clock = new PredictionViewClock(TickRate, _manager.localTick);
            SetField(typeof(PredictionManager), _manager, "_viewClock", _clock);

            var root = Track(new GameObject("Teleported"));
            root.SetActive(false);
            root.transform.position = Start;
            var graphics = new GameObject("Graphics").transform;
            graphics.SetParent(root.transform, false);

            var settings = ScriptableObject.CreateInstance<TransformInterpolationSettings>();
            Track(settings);

            switch (body)
            {
#if UNITY_PHYSICS_2D
                case Body.Rigidbody2D:
                    root.AddComponent<Rigidbody2D>().gravityScale = 0f;
                    break;
#endif
#if UNITY_PHYSICS_3D
                case Body.Rigidbody:
                    root.AddComponent<Rigidbody>().useGravity = false;
                    break;
#endif
            }

            var predictedTransform = root.AddComponent<PredictedTransform>();
            var serialized = new SerializedObject(predictedTransform);
            serialized.FindProperty("_graphics").objectReferenceValue = graphics;
            serialized.FindProperty("_interpolationSettings").objectReferenceValue = settings;
            serialized.ApplyModifiedPropertiesWithoutUndo();

            switch (body)
            {
#if UNITY_PHYSICS_2D
                case Body.Rigidbody2D:
                    root.AddComponent<PredictedRigidbody2D>();
                    break;
#endif
#if UNITY_PHYSICS_3D
                case Body.Rigidbody:
                    root.AddComponent<PredictedRigidbody>();
                    break;
#endif
            }

            var mover = root.AddComponent<TeleportInSimulate>();
            root.SetActive(true);

            // Edit mode skips Awake, which is where the components find their rigidbodies.
            foreach (var behaviour in root.GetComponents<MonoBehaviour>())
            {
                for (var type = behaviour.GetType(); type != null && type != typeof(MonoBehaviour); type = type.BaseType)
                {
                    var awake = type.GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                    if (awake == null || awake.GetParameters().Length != 0)
                        continue;
                    awake.Invoke(behaviour, null);
                    break;
                }
            }
            _manager.RegisterInstance(root, new PredictedObjectID(10), null, false, false);
            return (predictedTransform, graphics, mover);
        }

        void Tick()
        {
            Invoke("OnPreTick");
            // OnPostTick only latches the view on clients; this manager is neither side.
            Invoke("UpdateInterpolation", false);
        }

        void TickAndRender(PredictedIdentity identity, double viewOffset)
        {
            Tick();
            Render(identity, _manager.localTick - 1 + viewOffset);
        }

        void Render(PredictedIdentity identity, double viewTick)
        {
            // The manager may replace its clock when it latches, so drive whichever one it holds.
            var clock = GetField<PredictionViewClock>(typeof(PredictionManager), _manager, "_viewClock") ?? _clock;
            SetField(typeof(PredictionManager), _manager, "_viewClock", clock);
            SetField(typeof(PredictionViewClock), clock, "<viewTick>k__BackingField", viewTick);
            Assert.That(_manager.viewTick, Is.EqualTo(viewTick), "precondition: the view presents the requested tick");
            var pass = GetField<uint>(typeof(PredictionManager), _manager, "<viewPassId>k__BackingField");
            SetField(typeof(PredictionManager), _manager, "<viewPassId>k__BackingField", pass + 1);
            identity.RunUpdateView(1f / 60f);
        }

        void Invoke(string method, params object[] args)
        {
            var info = typeof(PredictionManager).GetMethod(method, InstanceFields);
            Assert.That(info, Is.Not.Null, $"Missing PredictionManager.{method}");
            info.Invoke(_manager, args);
        }

        GameObject Track(GameObject go)
        {
            _cleanup.Add(go);
            return go;
        }

        void Track(Object asset) => _cleanup.Add(asset);

        static PredictionManager CreateSpawnedPredictionManager(GameObject managerObject, NetworkManager networkManager)
        {
            var tickManager = new TickManager(TickRate, networkManager, null, false);
            SetField(typeof(NetworkManager), networkManager, "_clientTickManager", tickManager);

            var manager = managerObject.AddComponent<PredictionManager>();
            SetField(typeof(NetworkIdentity), manager, "<networkManager>k__BackingField", networkManager);
            SetField(typeof(PredictionManager), manager, "<tickRate>k__BackingField", TickRate);
            manager.SetIsSpawned(true, false);
            return manager;
        }

        static void SetField(Type declaringType, object target, string fieldName, object value)
        {
            var field = declaringType.GetField(fieldName, InstanceFields);
            Assert.That(field, Is.Not.Null, $"Missing field {declaringType.FullName}.{fieldName}");
            field.SetValue(target, value);
        }

        static T GetField<T>(Type declaringType, object target, string fieldName)
        {
            var field = declaringType.GetField(fieldName, InstanceFields);
            Assert.That(field, Is.Not.Null, $"Missing field {declaringType.FullName}.{fieldName}");
            return (T)field.GetValue(target);
        }
    }

    /// <summary>
    /// Moves its body in Simulate and resets the interpolation in the same tick, as a game would
    /// when teleporting a player.
    /// </summary>
    public sealed class TeleportInSimulate : StatelessPredictedIdentity
    {
        [NonSerialized] public Vector3? teleportTo;

        protected override void Simulate(float delta)
        {
            if (!teleportTo.HasValue)
                return;

            var target = teleportTo.Value;
            teleportTo = null;

#if UNITY_PHYSICS_2D
            if (TryGetComponent(out Rigidbody2D rb2d))
            {
                rb2d.position = target;
                GetComponent<PredictedRigidbody2D>().ResetInterpolation();
            }
            else
#endif
#if UNITY_PHYSICS_3D
            if (TryGetComponent(out Rigidbody rb))
            {
                rb.position = target;
                GetComponent<PredictedRigidbody>().ResetInterpolation();
            }
            else
#endif
                transform.position = target;

            GetComponent<PredictedTransform>().ResetInterpolation();
        }
    }
}
