#nullable enable

using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.Assertions;
using UnityEngine.Pool;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace PurrNet.Prediction.Editor
{
    [CanEditMultipleObjects]
    [CustomEditor(typeof(PredictedTransform), true)]
#if UNITY_6000_5_OR_NEWER
    [NoAutoStaticsCleanup]
#endif
    public class PredictedTransformEditor : PredictedIdentityEditor
    {
        private static readonly Func<VisualElement> makeItem = MakeItem;
        private static readonly Action<VisualElement, int> bindItem = BindItem;

        private List<VisualElement?>? invalidComponentBoxes;
        private static readonly EventCallback<DetachFromPanelEvent, List<Object>> onObjectListDetached = (_, args) => { ListPool<Object>.Release(args); };

        private void OnEnable()
        {
            Undo.undoRedoPerformed += OnUndoPerformed;
            invalidComponentBoxes = ListPool<VisualElement?>.Get();
        }

        /// <inheritdoc />
        protected override void OnDisable()
        {
            base.OnDisable();
            Undo.undoRedoPerformed -= OnUndoPerformed;
            ListPool<VisualElement?>.Release(invalidComponentBoxes);
        }

        private void OnUndoPerformed()
        {
            if (invalidComponentBoxes == null)
            {
                return;
            }

            Assert.AreEqual(targets.Length, invalidComponentBoxes.Count, "There should be the same amount of invalid component boxes as there are targets.");

            for (int i = 0; i < invalidComponentBoxes.Count; i++)
            {
                // The box may be null because nulls are added to the list in order to keep the count the same as the number of targets.
                VisualElement? box = invalidComponentBoxes[i];

                if (box == null)
                {
                    continue;
                }

                ListView? listView = box.Q<ListView>();
                if (listView == null)
                {
                    continue;
                }

                List<Object> list = (List<Object>) listView.itemsSource;

                GetInvalidComponents(list, targets[i]);

                listView.RefreshItems();

                box.style.display = list.Count == 0 ? DisplayStyle.None : DisplayStyle.Flex;
            }
        }

        private static void GetInvalidComponents(List<Object> list, Object target)
        {
            list.Clear();
            if (target == null || target is not PredictedTransform predictedTransform)
            {
                return;
            }

            Transform graphics = predictedTransform.graphics;

            if (graphics == null)
            {
                return;
            }

            using (ListPool<Collider>.Get(out List<Collider> colliders))
            using (ListPool<Rigidbody>.Get(out List<Rigidbody> rigidbodies))
            using (ListPool<PredictedIdentity>.Get(out List<PredictedIdentity> identities))
            {
                graphics.GetComponentsInChildren(true, colliders);
                graphics.GetComponentsInChildren(true, rigidbodies);
                graphics.GetComponentsInChildren(true, identities);

                list.AddRange(identities);
                list.AddRange(colliders);
                list.AddRange(rigidbodies);
            }
        }

        /// <inheritdoc />
        protected override VisualElement? CreateInspectorExtras()
        {
            VisualElement? root = base.CreateInspectorExtras();

            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i] == null || targets[i] is not PredictedTransform predictedTransform)
                {
                    // Add null just to keep the count same as targets.
                    invalidComponentBoxes?.Add(null);
                    continue;
                }

                Transform? graphics = predictedTransform.graphics;

                if (graphics == null)
                {
                    // Add null just to keep the count same as targets.
                    invalidComponentBoxes?.Add(null);
                    continue;
                }

                // The main red box.
                VisualElement box = new VisualElement();
                box.AddToClassList("unity-help-box");
                box.AddToClassList("purrdiction-error-box");

                // The header.
                Label header = new Label("Graphical object contains potentially invalid components");
                header.AddToClassList("purrdiction-error-box-header");

                // Prepare the list of invalid components.
                List<Object> all = ListPool<Object>.Get();
                GetInvalidComponents(all, predictedTransform);

                // The list of invalid components.
                ListView objectsList = new ListView(all)
                {
                    virtualizationMethod = CollectionVirtualizationMethod.FixedHeight,
                    makeItem = makeItem,
                    bindItem = bindItem,
                    fixedItemHeight = 20,
                    selectionType = SelectionType.None,
                    reorderable = false,
                    allowAdd = false,
                    allowRemove = false,
                    userData = all
                };

                // The remove button.
                Button removeButton = new Button(() =>
                {
                    int maxIterations = 20;
                    Undo.IncrementCurrentGroup();
                    while (all.Count > 0 && maxIterations > 0)
                    {
                        try
                        {
                            for (int j = 0; j < all.Count; j++)
                            {
                                if (all[j])
                                {
                                    EditorUtility.SetDirty(all[j]);
                                    Undo.DestroyObjectImmediate(all[j]);
                                    // Check if the object was successfully destroyed
                                    if (all[j] == null)
                                    {
                                        // Only removed from list if it was successfully destroyed.
                                        // Otherwise it may stick around.
                                        all.RemoveAt(j--);
                                    }
                                }
                            }
                        }
                        catch { }

                        maxIterations--;
                    }

                    EditorUtility.SetDirty(graphics);
                    objectsList.RefreshItems();

                    if (all.Count == 0)
                    {
                        box.style.display = DisplayStyle.None;
                    }
                })
                {
                    text = "Remove"
                };

                // Add elements to error box.
                box.Add(header);
                box.Add(objectsList);
                box.Add(removeButton);

                // Add error box to root.
                root.Add(box);

                // Return object list to pool when the list element is destroyed.
                objectsList.RegisterCallback(onObjectListDetached, all);

                // Check for invalid components.
                box.schedule.Execute(() =>
                {
                    GetInvalidComponents(all, predictedTransform);
                    objectsList.RefreshItems();

                    box.style.display = all.Count == 0 ? DisplayStyle.None : DisplayStyle.Flex;
                }).Every(250);

                // Lastly, add error box to list so it can be updated in Undo/Redo events.
                invalidComponentBoxes?.Add(box);
            }

            return root;
        }

        private static void BindItem(VisualElement container, int index)
        {
            object data = container.FindAncestorUserData();
            if (data is not List<Object> objects)
            {
                return;
            }

            ObjectField? objectField = container.Q<ObjectField>();
            if (objectField == null)
            {
                return;
            }

            objectField.objectType = objects[index].GetType();
            objectField.value = objects[index];
        }

        private static VisualElement MakeItem()
        {
            // Needs a container in order to have margins. Otherwise, the margins will be ignored.
            VisualElement container = new VisualElement();

            ObjectField field = new ObjectField();
            field.SetEnabled(false);
            container.Add(field);

            return container;
        }
    }
}