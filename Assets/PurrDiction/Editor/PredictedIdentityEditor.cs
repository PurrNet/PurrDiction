using System.Collections.Generic;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

namespace PurrNet.Prediction.Editor
{
    [CanEditMultipleObjects]
    [CustomEditor(typeof(PredictedIdentity), true)]
#if TRI_INSPECTOR_PACKAGE
    public class PredictedIdentityEditor : TriInspector.Editors.TriEditor
#elif ODIN_INSPECTOR
    public class PredictedIdentityEditor : Sirenix.OdinInspector.Editor.OdinEditor
#else
    public partial class PredictedIdentityEditor : UnityEditor.Editor
#endif
    {
#if UNITY_6000_5_OR_NEWER
        [NoAutoStaticsCleanup]
#endif
        private static StyleSheet style = null;

#if UNITY_6000_5_OR_NEWER
        [NoAutoStaticsCleanup]
#endif
        static GUIStyle _box;

        const string OverridesVisibleKey = "PurrDiction.PredictedIdentityEditor.OverridesVisible";
        const string ModulesVisibleKey = "PurrDiction.PredictedIdentityEditor.ModulesVisible";

        static bool overridesVisible
        {
            get => SessionState.GetBool(OverridesVisibleKey, false);
            set => SessionState.SetBool(OverridesVisibleKey, value);
        }

        static bool showPredictedModules
        {
            get => SessionState.GetBool(ModulesVisibleKey, false);
            set => SessionState.SetBool(ModulesVisibleKey, value);
        }

        static readonly string[] _defaultOverrideProps = { "m_Script", "_predictionPolicySource", "_predictionPolicy" };
        static readonly string[] _defaultOverridePropsWithDesync = { "m_Script", "_predictionPolicySource", "_predictionPolicy", "_desyncPolicy" };
        static readonly string[] _defaultOverridePropsWithoutScript = { "_predictionPolicySource", "_predictionPolicy" };
        static readonly string[] _defaultOverridePropsWithDesyncWithoutScript = { "_predictionPolicySource", "_predictionPolicy", "_desyncPolicy" };

#if UNITY_6000_5_OR_NEWER
        [NoAutoStaticsCleanup]
#endif
        private static readonly EventCallback<SerializedPropertyChangeEvent, (Foldout foldout, SerializedProperty source, SerializedProperty desync)> onOverrideDefaultChanged = OnOverrideDefaultChanged;
        
#if UNITY_6000_5_OR_NEWER
        [OnCodeDeinitializing]
#endif
        private static void OnCodeDeinitializing()
        {
            style = null;
        }

        protected static StyleSheet Style
        {
            get
            {
                if (style == null)
                {
                    style = AssetDatabase.LoadAssetAtPath<StyleSheet>("Packages/dev.purrnet.purrdiction/Editor/UI/Styles/PurrDiction.uss");
                }
                
                return style;
            }
        }

        public override VisualElement CreateInspectorGUI()
        {
            var inspector = EditorAttributesIntegration.CreateInspectorGUI(
                this, "_predictionPolicySource", "_predictionPolicy", "_desyncPolicy") ??
                AlchemyIntegration.CreateInspectorGUI(
                    this, "_predictionPolicySource", "_predictionPolicy", "_desyncPolicy");

            if (inspector == null)
            {
                inspector = new VisualElement();
                var desync = serializedObject.FindProperty("_desyncPolicy");
                var excludeProperties = desync != null ? _defaultOverridePropsWithDesyncWithoutScript : _defaultOverridePropsWithoutScript;
                InspectorElement.FillDefaultInspector(inspector, serializedObject, this, excludeProperties);
            }

            var source = serializedObject.FindProperty("_predictionPolicySource");
            var policy = serializedObject.FindProperty("_predictionPolicy");
            CreateOverrideDefaults(inspector, source, policy, serializedObject.FindProperty("_desyncPolicy"));

            var extras = CreateInspectorExtras();
            if (extras != null)
                inspector.Add(extras);

            if (Style != null)
            {
                inspector.styleSheets.Add(Style);
            }

            return inspector;
        }

        private static void CreateOverrideDefaults(VisualElement root, SerializedProperty source, SerializedProperty policy, SerializedProperty desync)
        {
            if (source == null || policy == null)
            {
                return;
            }

            Foldout foldout = new Foldout
            {
                value = overridesVisible
            };

            PropertyField sourceField = new PropertyField(source, "Prediction Policy Source");

            PropertyField policyField = new PropertyField(policy, "Prediction Policy");

            foldout.Add(sourceField);
            foldout.Add(policyField);

            (Foldout foldout, SerializedProperty source, SerializedProperty desync) args = (foldout, source, desync);

            sourceField.RegisterCallback(onOverrideDefaultChanged, args);
            policyField.RegisterCallback(onOverrideDefaultChanged, args);

            if (desync != null)
            {
                PropertyField desyncField = new PropertyField(desync, "Desync Policy");

                foldout.Add(desyncField);

                desyncField.RegisterCallback(onOverrideDefaultChanged, args);
            }

            foldout.RegisterCallback<ChangeEvent<bool>>(evt =>
            {
                // Makes sure only this foldout is being interacted with.
                // Otherwise, children can trigger this callback.
                if (evt.currentTarget == evt.target)
                {
                    overridesVisible = evt.newValue;
                }
            });

            UpdateOverrideDefaultsLabel(foldout, source, desync);

            root.Add(foldout);
        }

        private static void OnOverrideDefaultChanged(SerializedPropertyChangeEvent evt, (Foldout foldout, SerializedProperty source, SerializedProperty desync) args)
        {
            UpdateOverrideDefaultsLabel(args.foldout, args.source, args.desync);
        }

        private static void UpdateOverrideDefaultsLabel(Foldout foldout, SerializedProperty source, SerializedProperty desync)
        {
            string label = "Override Defaults";

            bool sourceMixed = source.hasMultipleDifferentValues;
            bool sourceOverridden = source.enumValueIndex == (int) PredictionPolicySource.OverrideScope;
            bool desyncMixed = desync != null && desync.hasMultipleDifferentValues;
            bool desyncOverridden = desync != null && desync.enumValueIndex != 0;

            if (sourceMixed || sourceOverridden || desyncMixed || desyncOverridden)
            {
                label += " (";
                label += sourceMixed ? "P*" : sourceOverridden ? "P" : string.Empty;
                if ((sourceMixed || sourceOverridden) && (desyncMixed || desyncOverridden))
                {
                    label += ",";
                }

                label += desyncMixed ? "D*" : desyncOverridden ? "D" : string.Empty;
                label += ")";
            }

            foldout.text = label;
        }

        protected virtual VisualElement CreateInspectorExtras()
        {
            VisualElement root = new VisualElement();

            Label header = new Label("Predicted State")
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    marginTop = 8
                }
            };

            root.Add(header);

            bool isUnsafe = false;

            for (int i = 0; i < targets.Length; i++)
            {
                if (!targets[i] || targets[i] is not PredictedIdentity predictedIdentity)
                {
                    continue;
                }

                if (Application.isPlaying)
                {
                    VisualElement playingHeader = new VisualElement
                    {
                        style =
                        {
                            paddingLeft = 4,
                            paddingTop = 2,
                            paddingBottom = 2,
                            paddingRight = 4,
                            marginTop = 4,
                            marginBottom = 4
                        }
                    };

                    playingHeader.AddToClassList("unity-tab-view__content-viewport");

                    Label idLabel = new Label
                    {
                        style =
                        {
                            width = new StyleLength(new Length(33, LengthUnit.Percent)),
                            unityTextAlign = TextAnchor.MiddleLeft
                        }
                    };

                    playingHeader.Add(idLabel);

                    Label ownerLabel = new Label
                    {
                        style =
                        {
                            width = new StyleLength(new Length(33, LengthUnit.Percent)),
                            unityTextAlign = TextAnchor.MiddleCenter
                        }
                    };

                    playingHeader.Add(ownerLabel);

                    Label localPlayerLabel = new Label
                    {
                        style =
                        {
                            width = new StyleLength(new Length(33, LengthUnit.Percent)),
                            unityTextAlign = TextAnchor.MiddleRight
                        }
                    };

                    playingHeader.Add(localPlayerLabel);

                    root.Add(playingHeader);

                    playingHeader.schedule.Execute(() => { UpdatePlayingLabels(predictedIdentity, idLabel, ownerLabel, localPlayerLabel); })
                                 .Every(1000); // Doesn't need to update very often.
                }

                VisualElement boxContainer = new VisualElement
                {
                    style =
                    {
                        flexDirection = FlexDirection.Row
                    }
                };

                HelpBox extraBox = new HelpBox(string.Empty, HelpBoxMessageType.None);
                HelpBox contentBox = new HelpBox(string.Empty, HelpBoxMessageType.None);

                boxContainer.Add(extraBox);
                boxContainer.Add(contentBox);

                if (Application.isPlaying)
                {
                    // Only need to update when playing.
                    boxContainer.schedule.Execute(() => { UpdateStateBoxes(predictedIdentity, extraBox, contentBox); }).Every(100);
                }
                else
                {
                    UpdateStateBoxes(predictedIdentity, extraBox, contentBox);
                }

                root.Add(boxContainer);

                CreatePredictedModules(predictedIdentity, root);

                // Check for any types marked as unsafe.
                // No need to check other types if they are unsafe if one is already marked as unsafe.
                if (!isUnsafe && predictedIdentity.GetType().GetCustomAttributes(typeof(PredictionUnsafeAttribute), true).Length > 0)
                {
                    isUnsafe = true;
                }
            }

            if (isUnsafe)
            {
                root.Add(new HelpBox("This identity is marked as PredictionUnsafe, which means use at your own risk.\n" +
                                     "It may not behave as expected or works against prediction.", HelpBoxMessageType.Warning));
            }

            return root;

            static void UpdatePlayingLabels(PredictedIdentity identity, Label idLabel, Label ownerLabel, Label localPlayerLabel)
            {
                try
                {
                    idLabel.text = $"ID: {identity.id}";
                    ownerLabel.text = $"Owner ID: {(identity.owner.HasValue ? identity.owner.Value.ToString() : "None")}";
                    PredictionManager pm = identity.predictionManager;
                    localPlayerLabel.text = pm
                        ? $"Local Player: {(pm.localPlayer.HasValue ? pm.localPlayer.Value.ToString() : "None")}"
                        : "Not ready";

                    ownerLabel.style.display = DisplayStyle.Flex;
                    localPlayerLabel.style.display = pm ? DisplayStyle.Flex : DisplayStyle.None;
                }
                catch
                {
                    idLabel.text = "Not spawned";
                    ownerLabel.style.display = DisplayStyle.None;
                    localPlayerLabel.style.display = DisplayStyle.None;
                }
            }

            static void UpdateStateBoxes(PredictedIdentity predictedIdentity, HelpBox extraBox, HelpBox contentBox)
            {
                string extraContent = predictedIdentity.GetExtraString();
                string content = predictedIdentity.ToString();

                bool bothNonEmpty = !string.IsNullOrEmpty(extraContent) && !string.IsNullOrEmpty(content);

                if (!string.IsNullOrEmpty(extraContent))
                {
                    if (bothNonEmpty)
                    {
                        extraBox.style.flexGrow = 0;
                        extraBox.style.width = new StyleLength(Length.Percent(50));
                    }
                    else
                    {
                        extraBox.style.flexGrow = 1;
                    }

                    extraBox.text = extraContent;
                    extraBox.style.display = DisplayStyle.Flex;
                }
                else
                {
                    extraBox.style.display = DisplayStyle.None;
                }

                if (!string.IsNullOrEmpty(content))
                {
                    if (bothNonEmpty)
                    {
                        contentBox.style.flexGrow = 0;
                        contentBox.style.width = new StyleLength(Length.Percent(50));
                    }
                    else
                    {
                        contentBox.style.flexGrow = 1;
                    }

                    contentBox.text = content;
                    contentBox.style.display = DisplayStyle.Flex;
                }
                else
                {
                    contentBox.style.display = DisplayStyle.None;
                }
            }
        }

        private static void CreatePredictedModules(PredictedIdentity identity, VisualElement root)
        {
            IReadOnlyList<PredictedModule> modules = identity.modules;
            if (modules == null || modules.Count == 0)
            {
                return;
            }

            VisualElement container = new VisualElement
            {
                style =
                {
                    marginTop = 4
                }
            };

            Foldout foldout = new Foldout
            {
                text = $"Predicted Modules ({modules.Count})",
                toggleOnLabelClick = true,
                value = showPredictedModules
            };

            for (int i = 0; i < modules.Count; i++)
            {
                PredictedModule module = modules[i];
                if (module == null)
                {
                    continue;
                }

                string content = module.ToString();
                string moduleName = module.GetType().Name;
                if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(moduleName))
                {
                    continue;
                }

                string moduleDisplayName = $"{moduleName} [#{module.moduleIndex}]";

                VisualElement box = new VisualElement
                {
                    style =
                    {
                        paddingLeft = 4,
                        paddingTop = 2,
                        paddingBottom = 2,
                        paddingRight = 4,
                        marginTop = 4,
                        marginBottom = 4,
                        flexDirection = FlexDirection.Column,
                        alignItems = Align.Stretch
                    }
                };

                box.AddToClassList("unity-tab-view__content-viewport");

                Label label = new Label(moduleDisplayName)
                {
                    style =
                    {
                        unityFontStyleAndWeight = FontStyle.Bold
                    }
                };

                HelpBox contentBox = new HelpBox(string.Empty, HelpBoxMessageType.None);

                box.Add(label);
                box.Add(contentBox);

                foldout.Add(box);

                box.schedule.Execute(() => UpdateModuleContent(contentBox, module)).Every(100);
            }

            foldout.RegisterValueChangedCallback(static evt => { showPredictedModules = evt.newValue; });

            container.Add(foldout);

            root.Add(container);

            static void UpdateModuleContent(HelpBox box, PredictedModule module)
            {
                box.text = module.ToString();
            }
        }

#if TRI_INSPECTOR_PACKAGE || ODIN_INSPECTOR
        protected override void OnDisable()
#else
        protected virtual void OnDisable()
#endif
        {
            EditorAttributesIntegration.OnDisable(this);
            AlchemyIntegration.OnDisable(this);
#if TRI_INSPECTOR_PACKAGE || ODIN_INSPECTOR
            base.OnDisable();
#endif
        }

        protected virtual void OnSceneGUI()
        {
            EditorAttributesIntegration.OnSceneGUI(this);
        }

        public override void OnInspectorGUI()
        {
#if TRI_INSPECTOR_PACKAGE || ODIN_INSPECTOR
            base.OnInspectorGUI();
#else
            var source = serializedObject.FindProperty("_predictionPolicySource");
            var policy = serializedObject.FindProperty("_predictionPolicy");

            if (source == null || policy == null)
            {
                base.OnInspectorGUI();
            }
            else
            {
                serializedObject.Update();
                var desync = serializedObject.FindProperty("_desyncPolicy");

                using (new EditorGUI.DisabledScope(true))
                    EditorGUILayout.PropertyField(serializedObject.FindProperty("m_Script"));

                DrawPropertiesExcluding(
                    serializedObject,
                    desync != null ? _defaultOverridePropsWithDesync : _defaultOverrideProps);
                DrawOverrideDefaults(source, policy, desync);
                serializedObject.ApplyModifiedProperties();
            }
#endif

            DrawInspectorExtras();
        }

        protected virtual void DrawInspectorExtras()
        {
            GUILayout.Space(10);
            GUILayout.Label($"Predicted State", EditorStyles.boldLabel);

            _box ??= new GUIStyle("helpbox")
            {
                wordWrap = true,
                stretchWidth = true,
                stretchHeight = true,
                alignment = TextAnchor.UpperLeft
            };

            bool isUnsafe = false;

            for (int i = 0; i < targets.Length; i++)
            {
                if (!targets[i] || targets[i] is not PredictedIdentity predictedIdentity)
                    continue;

                var extraContent = predictedIdentity.GetExtraString();
                var content = predictedIdentity.ToString();

                bool bothNonEmpty = !string.IsNullOrEmpty(extraContent) && !string.IsNullOrEmpty(content);

                if (Application.isPlaying)
                {
                    EditorGUILayout.BeginHorizontal("box", GUILayout.ExpandWidth(false));
                    try
                    {
                        GUILayout.Label($"ID: {predictedIdentity.id}", GUILayout.ExpandWidth(false));
                        GUILayout.FlexibleSpace();
                        GUILayout.Label(
                            $"Owner ID: {(predictedIdentity.owner.HasValue ? predictedIdentity.owner.Value.ToString() : "None")}",
                            GUILayout.ExpandWidth(false));
                        GUILayout.FlexibleSpace();
                        var pm = predictedIdentity.predictionManager;
                        GUILayout.Label(
                            pm
                                ? $"Local Player: {(pm.localPlayer.HasValue ? pm.localPlayer.Value.ToString() : "None")}"
                                : "Not ready",
                            GUILayout.ExpandWidth(false));

                    }
                    catch
                    {
                        GUILayout.Label($"Not Spawned", GUILayout.ExpandWidth(false));
                    }

                    EditorGUILayout.EndHorizontal();
                }

                GUILayout.BeginHorizontal(GUILayout.ExpandWidth(true));
                if (!string.IsNullOrEmpty(extraContent))
                {
                    if (bothNonEmpty)
                        GUILayout.Box(extraContent, _box, GUILayout.MinWidth(1));
                    else GUILayout.Box(extraContent, _box);
                }

                if (!string.IsNullOrEmpty(content))
                {
                    if (bothNonEmpty)
                        GUILayout.Box(content, _box, GUILayout.MinWidth(1));
                    else GUILayout.Box(content, _box);
                }
                GUILayout.EndHorizontal();

                DrawPredictedModules(predictedIdentity);

                if (!isUnsafe && predictedIdentity.GetType().GetCustomAttributes(typeof(PredictionUnsafeAttribute), true).Length > 0)
                {
                    isUnsafe = true;
                }
            }

            if (isUnsafe)
            {
                EditorGUILayout.HelpBox("This identity is marked as PredictionUnsafe, which means use at your own risk.\n" +
                                        "It may not behave as expected or works against prediction.",
                    MessageType.Warning);
            }
        }

        private void DrawOverrideDefaults(
            SerializedProperty source,
            SerializedProperty policy,
            SerializedProperty desync)
        {
            string label = "Override Defaults";

            bool sourceMixed = source.hasMultipleDifferentValues;
            bool sourceOverridden = source.enumValueIndex == (int)PredictionPolicySource.OverrideScope;
            bool desyncMixed = desync != null && desync.hasMultipleDifferentValues;
            bool desyncOverridden = desync != null && desync.enumValueIndex != 0;

            if (sourceMixed || sourceOverridden || desyncMixed || desyncOverridden)
            {
                label += " (";
                label += sourceMixed ? "P*" : (sourceOverridden ? "P" : "");
                if ((sourceMixed || sourceOverridden) && (desyncMixed || desyncOverridden))
                    label += ",";
                label += desyncMixed ? "D*" : (desyncOverridden ? "D" : "");
                label += ")";
            }

            bool expanded = EditorGUILayout.BeginFoldoutHeaderGroup(overridesVisible, label);
            if (expanded != overridesVisible)
                overridesVisible = expanded;

            if (expanded)
            {
                EditorGUI.indentLevel++;

                EditorGUI.showMixedValue = source.hasMultipleDifferentValues;
                EditorGUILayout.PropertyField(source, new GUIContent("Prediction Policy Source"));
                EditorGUI.showMixedValue = false;

                EditorGUI.showMixedValue = policy.hasMultipleDifferentValues;
                EditorGUILayout.PropertyField(policy, new GUIContent("Prediction Policy"));
                EditorGUI.showMixedValue = false;

                if (desync != null)
                {
                    EditorGUI.showMixedValue = desync.hasMultipleDifferentValues;
                    EditorGUILayout.PropertyField(desync, new GUIContent("Desync Policy"));
                    EditorGUI.showMixedValue = false;
                }

                EditorGUI.indentLevel--;
            }

            EditorGUILayout.EndFoldoutHeaderGroup();
        }

        private void DrawPredictedModules(PredictedIdentity predictedIdentity)
        {
            var modules = predictedIdentity.modules;
            if (modules == null || modules.Count == 0)
                return;

            GUILayout.Space(5);
            bool expanded = EditorGUILayout.Foldout(
                showPredictedModules,
                $"Predicted Modules ({modules.Count})",
                true);
            if (expanded != showPredictedModules)
                showPredictedModules = expanded;

            if (!expanded)
                return;

            for (int i = 0; i < modules.Count; i++)
            {
                var module = modules[i];
                if (module == null)
                    continue;

                var content = module.ToString();
                var moduleName = module.GetType().Name;
                if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(moduleName))
                    continue;

                EditorGUILayout.BeginVertical("box");

                var moduleDisplayName = $"{moduleName} [#{module.moduleIndex}]";
                EditorGUILayout.LabelField(moduleDisplayName, EditorStyles.boldLabel);
                GUILayout.Box(content, _box, GUILayout.ExpandWidth(true));

                EditorGUILayout.EndVertical();
            }
        }
    }
}
