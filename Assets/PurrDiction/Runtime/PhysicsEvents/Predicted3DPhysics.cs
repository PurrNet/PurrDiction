using System;
using PurrNet.Pooling;
using UnityEngine;

namespace PurrNet.Prediction
{
    public class Predicted3DPhysics : PredictedIdentity<PredictedPhysicsData>
    {
        internal override bool isEventHandler => true;

        protected override PredictedPhysicsData GetInitialState()
        {
            return new PredictedPhysicsData
            {
#if UNITY_PHYSICS_3D
                events = DisposableList<PhysicsEvent>.Create(16)
#endif
            };
        }

#if UNITY_PHYSICS_3D
        protected override void SetUnityState(PredictedPhysicsData state)
        {
            // History copies of an empty batch need no array. Restored live batches
            // retain the original collision headroom before callbacks can append.
            if (!state.events.isDisposed && state.events.list.Capacity < 16)
                state.events.list.Capacity = 16;
        }

        public override void PostSimulate()
        {
            ref var state = ref currentState;

            if (predictionManager.isVerifiedAndReplaying)
            {
                for (var i = 0; i < state.events.Count; i++)
                {
                    var ev = state.events[i];
                    TriggerEvent(predictionManager, ev);
                    ev.Dispose();
                }
            }
            else
            {
                int count = state.events.Count;
                for (var i = 0; i < count; i++)
                    state.events[i].Dispose();
            }

            state.events.Clear();
        }

        private static void TriggerEvent(PredictionManager predictionManager, PhysicsEvent ev)
        {
            if (ev.controllerHit.HasValue)
            {
                if (ev.me.TryGetIdentity<PredictedPhysicsCallbacks>(predictionManager, out var controller))
                {
                    var otherGo = ev.other.GetGameObject(predictionManager);
                    if (!otherGo && ev.other.objectId.instanceId.value != 0)
                        return;
                    controller.RaiseControllerColliderHit(otherGo, ev.controllerHit.Value);
                }
                return;
            }

            if (ev.me.TryGetIdentity<IPredictedPhysicsCallbacks>(predictionManager, out var me))
            {
                var otherGo = ev.other.GetGameObject(predictionManager);
                bool hasOther = otherGo || ev.other.objectId.instanceId.value == 0;
                if (!hasOther && ev.type != PhysicsEventType.Exit)
                    return;
                if (ev.isTrigger)
                {
                    var trigger = new PredictedTrigger(otherGo, ev.other);
                    switch (ev.type)
                    {
                        case PhysicsEventType.Enter:
                            me.RaiseTriggerEnter(otherGo);
                            me.RaiseTriggerEnter(trigger);
                            break;
                        case PhysicsEventType.Exit:
                            if (hasOther)
                                me.RaiseTriggerExit(otherGo);
                            me.RaiseTriggerExit(trigger);
                            break;
                        case PhysicsEventType.Stay:
                            me.RaiseTriggerStay(otherGo);
                            me.RaiseTriggerStay(trigger);
                            break;
                        default: throw new ArgumentOutOfRangeException();
                    }
                }
                else
                {
                    var collision = new PredictedCollision(otherGo, ev.other, ev.collision);
                    switch (ev.type)
                    {
                        case PhysicsEventType.Enter:
                            me.RaiseCollisionEnter(otherGo, ev.collision);
                            me.RaiseCollisionEnter(collision);
                            break;
                        case PhysicsEventType.Exit:
                            if (hasOther)
                                me.RaiseCollisionExit(otherGo, ev.collision);
                            me.RaiseCollisionExit(collision);
                            break;
                        case PhysicsEventType.Stay:
                            me.RaiseCollisionStay(otherGo, ev.collision);
                            me.RaiseCollisionStay(collision);
                            break;
                        default: throw new ArgumentOutOfRangeException();
                    }
                }
            }
        }

        public void RegisterControllerColliderHit(PredictedIdentity caller, ControllerColliderHit hit)
        {
            if (predictionManager && predictionManager.isVerifiedAndReplaying)
                return;

            if (hit == null || !PredictionManager.TryGetClosestPredictedID(hit.gameObject, out var otherId))
                return;

            var state = currentState;
            var ev = new PhysicsEvent
            {
                me = caller.id,
                other = otherId,
                controllerHit = new PhysicsControllerHit(hit)
            };

            state.events.Add(ev);

            if (!predictionManager.isVerifiedAndReplaying)
                TriggerEvent(predictionManager, ev);
            currentState = state;
        }

        private static ContactPoint[] s_contactScratch = new ContactPoint[16];

        public void RegisterEvent(PhysicsEventType type, PredictedIdentity caller, Collision other)
        {
            if (predictionManager && predictionManager.isVerifiedAndReplaying)
                return;

            if (PredictionManager.TryGetClosestPredictedID(other.gameObject, out var otherId))
            {
                ref var state = ref currentState;
                int contactCount = other.contactCount;
                if (contactCount > s_contactScratch.Length)
                    s_contactScratch = new ContactPoint[Math.Max(contactCount, s_contactScratch.Length * 2)];
                int copied = contactCount > 0 ? other.GetContacts(s_contactScratch) : 0;

                var ev = new PhysicsEvent
                {
                    isTrigger = false,
                    type = type,
                    me = caller.id,
                    other = otherId,
                    collision = new PhysicsCollision
                    {
                        impulse = other.impulse,
                        relativeVelocity = other.relativeVelocity,
                        contacts = DisposableList<PhysicsContactPoint>.Create(copied)
                    }
                };

                for (var i = 0; i < copied; i++)
                    ev.collision.contacts.Add(new PhysicsContactPoint(s_contactScratch[i]));
                state.events.Add(ev);

                TriggerEvent(predictionManager, ev);
            }
        }

        public void RegisterEvent(PhysicsEventType type, PredictedIdentity caller, Collider other)
        {
            if (predictionManager && predictionManager.isVerifiedAndReplaying)
                return;

            if (PredictionManager.TryGetClosestPredictedID(other.gameObject, out var otherId))
            {
                ref var state = ref currentState;
                var ev = new PhysicsEvent
                {
                    isTrigger = true,
                    type = type,
                    me = caller.id,
                    other = otherId
                };

                state.events.Add(ev);

                TriggerEvent(predictionManager, ev);
            }
        }

        /// <summary>
        /// Registers a physics event from custom/manual collision detection (e.g. raycasts, spherecasts).
        /// Use this when the caller does not use Unity's built-in collision callbacks.
        /// </summary>
        /// <param name="type">The event type (Enter, Exit, Stay).</param>
        /// <param name="caller">The predicted identity that detected the hit.</param>
        /// <param name="other">The GameObject that was hit.</param>
        /// <param name="isTrigger">Whether the hit was a trigger (no physics response) or solid collision.</param>
        /// <param name="contactPoint">Contact point in world space. Required for solid collisions.</param>
        /// <param name="contactNormal">Surface normal at contact. Required for solid collisions.</param>
        /// <param name="relativeVelocity">Relative velocity at impact. Required for solid collisions.</param>
        public void RegisterEvent(PhysicsEventType type, PredictedIdentity caller, GameObject other, bool isTrigger,
            Vector3 contactPoint = default, Vector3 contactNormal = default, Vector3 relativeVelocity = default)
        {
            if (predictionManager && predictionManager.isVerifiedAndReplaying)
                return;

            if (!PredictionManager.TryGetClosestPredictedID(other, out var otherId))
                return;

            var state = currentState;
            PhysicsCollision collision = default;

            if (!isTrigger)
            {
                var contacts = DisposableList<PhysicsContactPoint>.Create(1);
                contacts.Add(new PhysicsContactPoint
                {
                    point = contactPoint,
                    normal = contactNormal,
                    separation = 0
                });
                collision = new PhysicsCollision
                {
                    contacts = contacts,
                    impulse = default,
                    relativeVelocity = relativeVelocity
                };
            }

            var ev = new PhysicsEvent
            {
                isTrigger = isTrigger,
                type = type,
                me = caller.id,
                other = otherId,
                collision = collision
            };

            state.events.Add(ev);

            if (!predictionManager.isVerifiedAndReplaying)
                TriggerEvent(predictionManager, ev);
            currentState = state;
        }

        public override void UpdateRollbackInterpolationState(float delta, bool accumulateError) { }

        protected override PredictedPhysicsData Interpolate(PredictedPhysicsData from, PredictedPhysicsData to, float t)
        {
            return from;
        }
#endif
    }
}
