using System.Collections.Generic;
using PurrNet.Pooling;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace PurrNet.Prediction.Editor
{
    [CanEditMultipleObjects]
    [CustomEditor(typeof(PredictedTransform), true)]
    public class PredictedTransformEditor : PredictedIdentityEditor
    {
        const string InvalidComponentsTitle = "Graphical object contains potentially invalid components";

        /// <inheritdoc />
        protected override VisualElement CreateInspectorExtras()
        {
            var root = base.CreateInspectorExtras();

            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i] && targets[i] is PredictedTransform predictedTransform)
                    root.Add(CreateInvalidComponentsBox(predictedTransform));
            }

            return root;
        }

        private static VisualElement CreateInvalidComponentsBox(PredictedTransform predictedTransform)
        {
            var box = new VisualElement();
            box.AddToClassList("unity-help-box");
            box.AddToClassList("purrdiction-error-box");
            box.style.flexDirection = FlexDirection.Column;

            var header = new Label(InvalidComponentsTitle);
            header.AddToClassList("purrdiction-error-box-header");
            box.Add(header);

            var fields = new VisualElement();
            box.Add(fields);

            var shown = new List<Object>();
            var found = new List<Object>();

            box.Add(new Button(() =>
            {
                RemoveInvalidComponents(predictedTransform);
                Refresh();
            })
            {
                text = "Remove"
            });

            Refresh();
            // The graphics reference and its children can change at any time, including through undo.
            box.schedule.Execute(Refresh).Every(250);
            return box;

            void Refresh()
            {
                GetInvalidComponents(predictedTransform, found);
                box.style.display = found.Count == 0 ? DisplayStyle.None : DisplayStyle.Flex;

                if (HasSameContent(found, shown))
                    return;

                shown.Clear();
                shown.AddRange(found);
                fields.Clear();

                for (int i = 0; i < shown.Count; i++)
                {
                    var field = new ObjectField
                    {
                        objectType = shown[i].GetType(),
                        value = shown[i]
                    };
                    field.SetEnabled(false);
                    fields.Add(field);
                }
            }
        }

        private static bool HasSameContent(List<Object> a, List<Object> b)
        {
            if (a.Count != b.Count)
                return false;

            for (int i = 0; i < a.Count; i++)
            {
                if (!ReferenceEquals(a[i], b[i]))
                    return false;
            }

            return true;
        }

        protected override void DrawInspectorExtras()
        {
            base.DrawInspectorExtras();

            for (int i = 0; i < targets.Length; i++)
            {
                if (!targets[i] || targets[i] is not PredictedTransform predictedTransform)
                    continue;

                var all = ListPool<Object>.Instantiate();
                GetInvalidComponents(predictedTransform, all);

                if (all.Count > 0)
                {
                    var oldCol = GUI.backgroundColor;
                    GUI.backgroundColor = Color.red;
                    EditorGUILayout.BeginVertical("helpbox");
                    GUI.backgroundColor = oldCol;

                    EditorGUILayout.LabelField(InvalidComponentsTitle);

                    for (int j = 0; j < all.Count; j++)
                        EditorGUILayout.ObjectField(all[j], all[j].GetType(), true);

                    if (GUILayout.Button("Remove"))
                        RemoveInvalidComponents(predictedTransform);

                    EditorGUILayout.EndVertical();
                }

                ListPool<Object>.Destroy(all);
            }
        }

        private static void GetInvalidComponents(PredictedTransform predictedTransform, List<Object> result)
        {
            result.Clear();

            if (!predictedTransform || !predictedTransform.graphics)
                return;

            var graphics = predictedTransform.graphics;
            result.AddRange(graphics.GetComponentsInChildren<PredictedIdentity>(true));
            result.AddRange(graphics.GetComponentsInChildren<Collider>(true));
            result.AddRange(graphics.GetComponentsInChildren<Rigidbody>(true));
        }

        private static void RemoveInvalidComponents(PredictedTransform predictedTransform)
        {
            var all = new List<Object>();
            GetInvalidComponents(predictedTransform, all);

            Undo.IncrementCurrentGroup();

            // Components required by others only go away once their dependents are gone.
            for (int pass = 0; pass < 20 && all.Count > 0; pass++)
            {
                for (int i = all.Count - 1; i >= 0; i--)
                {
                    if (all[i])
                        Undo.DestroyObjectImmediate(all[i]);
                    if (!all[i])
                        all.RemoveAt(i);
                }
            }

            if (predictedTransform && predictedTransform.graphics)
                EditorUtility.SetDirty(predictedTransform.graphics);
        }
    }
}
