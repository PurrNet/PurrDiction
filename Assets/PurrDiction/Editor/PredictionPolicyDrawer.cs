using System;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace PurrNet.Prediction.Editor
{
    [CustomPropertyDrawer(typeof(PredictionPolicy))]
    public class PredictionPolicyDrawer : PropertyDrawer
    {
        public override VisualElement CreatePropertyGUI(SerializedProperty property)
        {
            string label = preferredLabel ?? property.displayName;
            string propertyTooltip = property.tooltip;

            if (property.propertyPath != "_predictionPolicy" || property.serializedObject.isEditingMultipleObjects)
            {
                return CreateEditableField(property, label, propertyTooltip);
            }

            VisualElement root = new VisualElement();
            SerializedObject serializedObject = property.serializedObject;

            Track(serializedObject.FindProperty("_predictionPolicySource"));
            Track(serializedObject.FindProperty("_inheritFromParent"));

            Refresh();
            return root;

            void Refresh()
            {
                root.Clear();
                VisualElement field = CreatePolicyField(property, label, propertyTooltip);
                root.Add(field);
                if (root.panel != null)
                {
                    field.Bind(serializedObject);
                }
            }

            void Track(SerializedProperty tracked)
            {
                if (tracked != null)
                {
                    root.TrackPropertyValue(tracked, _ => Refresh());
                }
            }
        }

        private static VisualElement CreatePolicyField(
            SerializedProperty property,
            string label,
            string propertyTooltip)
        {
            Object target = property.serializedObject.targetObject;
            PredictedIdentity identity = target as PredictedIdentity;

            if (identity && Application.isPlaying)
            {
                EnumField field = new EnumField(label, identity.predictionPolicy)
                {
                    tooltip = "Locked during play mode. Change it through configuredPredictionPolicy, SetPredictionPolicy, or SetPredictionPolicyOverride."
                };

                field.AddToClassList(EnumField.alignedFieldUssClassName);
                field.SetEnabled(false);
                field.schedule.Execute(() =>
                {
                    if (identity)
                        field.SetValueWithoutNotify(identity.predictionPolicy);
                }).Every(100);
                return field;
            }

            if (identity is PredictedTransform predictedTransform && predictedTransform.TryGetTransformPolicyOwner(out PredictedIdentity policyOwner))
            {
                return CreateDelegatedField(label, propertyTooltip,
                    () =>
                    {
                        if (predictedTransform && predictedTransform.TryGetTransformPolicyOwner(out PredictedIdentity owner) && owner)
                        {
                            return (owner, owner.GetResolvedPredictionPolicy());
                        }

                        return (null, PredictionPolicy.FullPrediction);
                    },
                    $"Controlled by {policyOwner.GetType().Name} on this GameObject. Pose and velocity for one physics body must use the same prediction policy.");
            }

            if (identity && UsesScope(identity, property) && identity.TryGetPredictionPolicyScope(out _))
            {
                return CreateDelegatedField(label, propertyTooltip,
                    () =>
                    {
                        if (identity && identity.TryGetPredictionPolicyScope(out PredictionPolicyScope scope))
                        {
                            PredictionPolicyScope provider = ResolvePolicyProvider(scope);
                            return (provider, scope.ResolvePolicy(identity));
                        }

                        return (null, PredictionPolicy.FullPrediction);
                    },
                    "Controlled by a PredictionPolicyScope. Set Prediction Policy Source to Override Scope to configure this identity independently.");
            }

            if (target is PredictionPolicyScope policyScope &&
                UsesParentScope(policyScope, property) &&
                policyScope.TryGetParentScope(out _))
            {
                return CreateDelegatedField(label, propertyTooltip,
                    () =>
                    {
                        if (policyScope && policyScope.TryGetParentScope(out PredictionPolicyScope parentScope))
                        {
                            PredictionPolicyScope provider = ResolvePolicyProvider(parentScope);
                            return (provider, parentScope.ResolvePolicy());
                        }

                        return (null, PredictionPolicy.FullPrediction);
                    },
                    "Inherited from a parent PredictionPolicyScope. Disable Inherit From Parent to configure this scope independently.");
            }

            if (identity && (identity.isDeterministic || !identity.supportsSoftCorrection))
            {
                string tooltip = identity.isDeterministic
                    ? "Deterministic identities do not receive authoritative state deltas for correction. SoftCorrection behaves as ServerRelay, while PredictedIfOwnedWithSoftFallback predicts when owned and relays otherwise."
                    : "This identity does not implement verified-state correction. SoftCorrection behaves as ServerRelay, while PredictedIfOwnedWithSoftFallback predicts when owned and relays otherwise. Override supportsSoftCorrection and OnVerifiedStateReceived to opt into soft correction.";

                return CreateEditableField(property, label, tooltip);
            }

            return CreateEditableField(property, label, propertyTooltip);
        }

        private static EnumField CreateEditableField(SerializedProperty property, string label, string tooltip)
        {
            EnumField field = new EnumField(label, (PredictionPolicy) property.enumValueIndex)
            {
                bindingPath = property.propertyPath,
                tooltip = tooltip
            };

            field.AddToClassList(EnumField.alignedFieldUssClassName);
            return field;
        }

        private static ObjectField CreateDelegatedField(
            string label,
            string labelTooltip,
            Func<(Object provider, PredictionPolicy policy)> resolve,
            string tooltip)
        {
            (Object provider, _) = resolve();
            ObjectField field = new ObjectField(label)
            {
                objectType = provider ? provider.GetType() : typeof(Object),
                value = provider,
                tooltip = tooltip
            };

            field.AddToClassList(ObjectField.alignedFieldUssClassName);

            if (!string.IsNullOrEmpty(labelTooltip))
            {
                field.labelElement.tooltip = labelTooltip;
            }

            UpdateDisplayText();
            field.RegisterCallback<AttachToPanelEvent>(_ => UpdateDisplayText());
            field.schedule.Execute(UpdateDisplayText).Every(100);
            field.SetEnabled(false);
            return field;

            void UpdateDisplayText()
            {
                (Object currentProvider, PredictionPolicy currentPolicy) = resolve();
                if (field.value != currentProvider)
                {
                    field.objectType = currentProvider ? currentProvider.GetType() : typeof(Object);
                    field.value = currentProvider;
                }

                string providerName = currentProvider ? currentProvider.name : "Missing Source";
                string displayText = $"{providerName} ({ObjectNames.NicifyVariableName(currentPolicy.ToString())})";
                Label displayLabel = field.Q<Label>(className: "unity-object-field-display__label");
                if (displayLabel != null)
                {
                    displayLabel.text = displayText;
                }
            }
        }

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            if (property.propertyPath != "_predictionPolicy" ||
                property.serializedObject.isEditingMultipleObjects)
            {
                EditorGUI.PropertyField(position, property, label);
                return;
            }

            var target = property.serializedObject.targetObject;
            var identity = target as PredictedIdentity;

            if (identity && Application.isPlaying)
            {
                using (new EditorGUI.DisabledScope(true))
                {
                    EditorGUI.EnumPopup(position,
                        new GUIContent(label.text, "Locked during play mode. Change it through configuredPredictionPolicy, SetPredictionPolicy, or SetPredictionPolicyOverride."),
                        identity.predictionPolicy);
                }
                return;
            }

            if (identity is PredictedTransform predictedTransform &&
                predictedTransform.TryGetTransformPolicyOwner(out var policyOwner))
            {
                DrawDelegated(position, label, policyOwner,
                    policyOwner.GetResolvedPredictionPolicy(),
                    $"Controlled by {policyOwner.GetType().Name} on this GameObject. Pose and velocity for one physics body must use the same prediction policy.");
                return;
            }

            if (identity && UsesScope(identity, property) && identity.TryGetPredictionPolicyScope(out var scope))
            {
                var provider = ResolvePolicyProvider(scope);
                DrawDelegated(position, label, provider,
                    scope.ResolvePolicy(identity),
                    "Controlled by a PredictionPolicyScope. Set Prediction Policy Source to Override Scope to configure this identity independently.");
                return;
            }

            if (target is PredictionPolicyScope policyScope &&
                UsesParentScope(policyScope, property) &&
                policyScope.TryGetParentScope(out var parentScope))
            {
                var provider = ResolvePolicyProvider(parentScope);
                DrawDelegated(position, label, provider, parentScope.ResolvePolicy(),
                    "Inherited from a parent PredictionPolicyScope. Disable Inherit From Parent to configure this scope independently.");
                return;
            }

            if (identity && (identity.isDeterministic || !identity.supportsSoftCorrection))
            {
                DrawWithAutomaticRelayFallback(position, property, label, identity.isDeterministic);
                return;
            }

            EditorGUI.PropertyField(position, property, label);
        }

        private static bool UsesScope(PredictedIdentity identity, SerializedProperty property)
        {
            var source = property.serializedObject.FindProperty("_predictionPolicySource");
            if (source == null)
                return identity.predictionPolicySource != PredictionPolicySource.OverrideScope;

            return source.enumValueIndex != (int)PredictionPolicySource.OverrideScope;
        }

        private static bool UsesParentScope(PredictionPolicyScope scope, SerializedProperty property)
        {
            var inherit = property.serializedObject.FindProperty("_inheritFromParent");
            return inherit == null ? scope.inheritFromParent : inherit.boolValue;
        }

        private static PredictionPolicyScope ResolvePolicyProvider(PredictionPolicyScope scope)
        {
            var provider = scope;
            while (provider && provider.inheritFromParent && provider.TryGetParentScope(out var parent))
                provider = parent;

            return provider;
        }

        private static void DrawWithAutomaticRelayFallback(
            Rect position,
            SerializedProperty property,
            GUIContent label,
            bool deterministic)
        {
            var tooltip = deterministic
                ? "Deterministic identities do not receive authoritative state deltas for correction. SoftCorrection behaves as ServerRelay, while PredictedIfOwnedWithSoftFallback predicts when owned and relays otherwise."
                : "This identity does not implement verified-state correction. SoftCorrection behaves as ServerRelay, while PredictedIfOwnedWithSoftFallback predicts when owned and relays otherwise. Override supportsSoftCorrection and OnVerifiedStateReceived to opt into soft correction.";
            var policyLabel = new GUIContent(label.text, tooltip);
            EditorGUI.PropertyField(position, property, policyLabel);
        }

        private static void DrawDelegated(
            Rect position,
            GUIContent label,
            Object provider,
            PredictionPolicy policy,
            string tooltip)
        {
            var fieldRect = EditorGUI.PrefixLabel(position, label);
            var icon = provider
                ? EditorGUIUtility.ObjectContent(provider, provider.GetType()).image
                : null;
            var providerName = provider ? provider.name : "Missing Source";
            var value = new GUIContent(
                $"{providerName} ({ObjectNames.NicifyVariableName(policy.ToString())})",
                icon,
                tooltip);

            using (new EditorGUI.DisabledScope(true))
                GUI.Button(fieldRect, value, EditorStyles.objectField);

            if (provider && GUI.Button(fieldRect, GUIContent.none, GUIStyle.none))
                EditorGUIUtility.PingObject(provider);
        }
    }

    [CustomPropertyDrawer(typeof(PredictionPolicySource))]
    public class PredictionPolicySourceDrawer : PropertyDrawer
    {
        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            bool locked = IsLocked(property);
            var content = GetContent(locked, label);

            using (new EditorGUI.DisabledScope(locked))
                EditorGUI.PropertyField(position, property, content);
        }

        public override VisualElement CreatePropertyGUI(SerializedProperty property)
        {
            bool locked = IsLocked(property);
            GUIContent content = GetContent(locked, new GUIContent(preferredLabel, property.tooltip));

            EnumField field = new EnumField(content.text)
            {
                bindingPath = property.propertyPath,
                tooltip = content.tooltip
            };

            field.AddToClassList(EnumField.alignedFieldUssClassName);
            field.SetEnabled(!locked);

            return field;
        }

        private static bool IsLocked(SerializedProperty property)
        {
            return Application.isPlaying && property.serializedObject.targetObject is PredictedIdentity;
        }

        private static GUIContent GetContent(bool locked, GUIContent existing)
        {
            return locked
                ? new GUIContent(existing.text,
                    "Locked during play mode. Change the source through predictionPolicySource, SetPredictionPolicyOverride, or UsePredictionPolicyScope.")
                : existing;
        }
    }
}
