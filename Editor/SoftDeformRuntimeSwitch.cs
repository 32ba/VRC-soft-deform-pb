using System.Collections.Generic;
using System.Linq;
using nadena.dev.modular_avatar.core;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using Object = UnityEngine.Object;

namespace SoftDeformPB.Editor
{
    // In-game fallbacks for clothing penetration or worlds where the deformation misbehaves.
    // "Soft deform off" leaves the selected PhysBones as plain PhysBones; "PhysBone off" also
    // disables them. Both are synced Bools installed through a Modular Avatar menu.
    internal static class SoftDeformRuntimeSwitch
    {
        internal const string SoftOffSuffix = "_SoftOff";
        internal const string PhysBoneOffSuffix = "_PhysBoneOff";
        private const float ClipDuration = 1.0f / 60.0f;

        internal sealed class Snapshot
        {
            internal readonly HashSet<VRCPhysBone> PhysBones;
            internal readonly HashSet<ModularAvatarMergeAnimator> Merges;
            internal readonly HashSet<VRCRotationConstraint> Rotations;

            internal Snapshot(GameObject avatar)
            {
                PhysBones = new HashSet<VRCPhysBone>(avatar.GetComponentsInChildren<VRCPhysBone>(true));
                Merges = new HashSet<ModularAvatarMergeAnimator>(avatar.GetComponentsInChildren<ModularAvatarMergeAnimator>(true));
                Rotations = new HashSet<VRCRotationConstraint>(avatar.GetComponentsInChildren<VRCRotationConstraint>(true));
            }
        }

        internal static void Create(BuildContext context, SoftDeformPBSetup setup, string prefix, Snapshot before,
            IReadOnlyList<VRCPhysBone> primary, IReadOnlyList<SoftDeformBuildState.Side> sides)
        {
            if (!setup.generateMenu) return;
            GameObject avatar = context.AvatarRootObject;
            string softOff = prefix + SoftOffSuffix;
            string physBoneOff = prefix + PhysBoneOffSuffix;
            var clipNames = new List<string>();
            var animatedWeights = new HashSet<VRCRotationConstraint>();

            // Every generated layer gets an Off state that restores the bindings it writes.
            foreach (var merge in avatar.GetComponentsInChildren<ModularAvatarMergeAnimator>(true))
            {
                if (before.Merges.Contains(merge) || !(merge.animator is AnimatorController controller)) continue;
                foreach (AnimationClip clip in AddOffStates(context, controller, merge.gameObject, softOff, animatedWeights))
                    clipNames.Add(clip.name);
            }
            foreach (var side in sides)
                foreach (string name in clipNames) side.ClipNames.Add(name);

            var generatedBones = avatar.GetComponentsInChildren<VRCPhysBone>(true)
                .Where(pb => !before.PhysBones.Contains(pb)).ToArray();
            // Static retention weights are not owned by a layer, so the switch layer clears them.
            var staticWeights = avatar.GetComponentsInChildren<VRCRotationConstraint>(true)
                .Where(c => !before.Rotations.Contains(c) && !animatedWeights.Contains(c) &&
                            sides.Any(s => c.transform.IsChildOf(s.Visual)))
                .ToArray();

            var switchObject = new GameObject("SoftDeformPB Runtime Switch " + prefix);
            switchObject.transform.SetParent(avatar.transform, false);
            AddSwitchLayer(context, avatar, switchObject, setup.name, softOff, physBoneOff, generatedBones, primary, staticWeights);
            AddMenu(switchObject, softOff, physBoneOff,
                SoftDeformBodyContact.Enabled(setup) ? prefix + SoftDeformBodyContact.OffSuffix : null);
        }

        private static IEnumerable<AnimationClip> AddOffStates(BuildContext context, AnimatorController controller,
            GameObject root, string parameter, ISet<VRCRotationConstraint> animatedWeights)
        {
            if (controller.parameters.All(p => p.name != parameter))
                controller.AddParameter(parameter, AnimatorControllerParameterType.Bool);
            var clips = new List<AnimationClip>();
            foreach (var layer in controller.layers)
            {
                AnimatorStateMachine machine = layer.stateMachine;
                AnimatorState active = machine.defaultState;
                if (active == null) continue;
                var clip = new AnimationClip { name = layer.name + " Soft Deform Off" };
                foreach (EditorCurveBinding binding in Bindings(active.motion).Distinct())
                {
                    float value;
                    if (binding.type == typeof(VRCRotationConstraint) && binding.propertyName == "GlobalWeight")
                    {
                        value = 0;
                        Transform target = binding.path.Length == 0 ? root.transform : root.transform.Find(binding.path);
                        var constraint = target != null ? target.GetComponent<VRCRotationConstraint>() : null;
                        if (constraint != null) animatedWeights.Add(constraint);
                    }
                    else if (binding.type == typeof(GameObject) && binding.propertyName == "m_IsActive")
                    {
                        // GetFloatValue does not read GameObject activity.
                        Transform target = binding.path.Length == 0 ? root.transform : root.transform.Find(binding.path);
                        if (target == null) continue;
                        value = target.gameObject.activeSelf ? 1 : 0;
                    }
                    else if (!AnimationUtility.GetFloatValue(root, binding, out value)) continue;
                    AnimationUtility.SetEditorCurve(clip, binding, AnimationCurve.Constant(0, ClipDuration, value));
                }
                AnimatorState off = machine.AddState("Soft Deform Off");
                off.motion = clip;
                off.writeDefaultValues = false;
                AnimatorStateTransition enter = machine.AddAnyStateTransition(off);
                Immediate(enter, AnimatorConditionMode.If, parameter);
                enter.canTransitionToSelf = false;
                AnimatorStateTransition exit = off.AddTransition(active);
                Immediate(exit, AnimatorConditionMode.IfNot, parameter);
                context.AssetSaver.SaveAssets(new Object[] { clip, off, enter, exit });
                clips.Add(clip);
            }
            return clips;
        }

        private static IEnumerable<EditorCurveBinding> Bindings(Motion motion)
        {
            if (motion is AnimationClip clip) return AnimationUtility.GetCurveBindings(clip);
            if (motion is BlendTree tree) return tree.children.SelectMany(child => Bindings(child.motion));
            return Enumerable.Empty<EditorCurveBinding>();
        }

        private static void Immediate(AnimatorStateTransition transition, AnimatorConditionMode mode, string parameter)
        {
            transition.AddCondition(mode, 0, parameter);
            transition.hasExitTime = false;
            transition.duration = 0;
            transition.offset = 0;
        }

        private static void AddSwitchLayer(BuildContext context, GameObject avatar, GameObject switchObject, string name,
            string softOff, string physBoneOff, IEnumerable<VRCPhysBone> generated, IEnumerable<VRCPhysBone> primary,
            IEnumerable<VRCRotationConstraint> staticWeights)
        {
            // Each state writes the same bindings, so the result does not depend on Write Defaults.
            AnimationClip Clip(string suffix, bool generatedEnabled, bool primaryEnabled)
            {
                var clip = new AnimationClip { name = "SoftDeformPB Switch " + suffix };
                foreach (var pb in generated) Enabled(clip, avatar, pb, generatedEnabled);
                foreach (var pb in primary) Enabled(clip, avatar, pb, primaryEnabled);
                foreach (var constraint in staticWeights)
                    AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(Path(avatar, constraint.transform),
                        typeof(VRCRotationConstraint), "GlobalWeight"),
                        AnimationCurve.Constant(0, ClipDuration, generatedEnabled ? constraint.GlobalWeight : 0));
                return clip;
            }

            var controller = new AnimatorController { name = "SoftDeformPB Switch " + name };
            controller.AddParameter(softOff, AnimatorControllerParameterType.Bool);
            controller.AddParameter(physBoneOff, AnimatorControllerParameterType.Bool);
            var machine = new AnimatorStateMachine { name = controller.name };
            AnimatorState State(string stateName, AnimationClip clip)
            {
                AnimatorState state = machine.AddState(stateName);
                state.motion = clip;
                state.writeDefaultValues = false;
                return state;
            }
            AnimationClip onClip = Clip("On", true, true), softClip = Clip("Soft Off", false, true), pbClip = Clip("PhysBone Off", false, false);
            AnimatorState on = State("On", onClip), soft = State("Soft Off", softClip), pbOff = State("PhysBone Off", pbClip);
            machine.defaultState = on;
            var assets = new List<Object> { controller, machine, on, soft, pbOff, onClip, softClip, pbClip };
            void To(AnimatorState target, params (AnimatorConditionMode mode, string parameter)[] conditions)
            {
                AnimatorStateTransition transition = machine.AddAnyStateTransition(target);
                transition.canTransitionToSelf = false;
                transition.hasExitTime = false;
                transition.duration = 0;
                foreach (var condition in conditions) transition.AddCondition(condition.mode, 0, condition.parameter);
                assets.Add(transition);
            }
            To(pbOff, (AnimatorConditionMode.If, physBoneOff));
            To(soft, (AnimatorConditionMode.If, softOff), (AnimatorConditionMode.IfNot, physBoneOff));
            To(on, (AnimatorConditionMode.IfNot, softOff), (AnimatorConditionMode.IfNot, physBoneOff));
            controller.AddLayer(new AnimatorControllerLayer { name = controller.name, defaultWeight = 1, stateMachine = machine });
            context.AssetSaver.SaveAssets(assets);

            var merge = switchObject.AddComponent<ModularAvatarMergeAnimator>();
            merge.animator = controller;
            merge.layerType = VRCAvatarDescriptor.AnimLayerType.FX;
            merge.pathMode = MergeAnimatorPathMode.Absolute;
            merge.matchAvatarWriteDefaults = false;
            merge.deleteAttachedAnimator = false;
        }

        private static void Enabled(AnimationClip clip, GameObject avatar, VRCPhysBone pb, bool enabled)
        {
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(Path(avatar, pb.transform), typeof(VRCPhysBone), "m_Enabled"),
                AnimationCurve.Constant(0, ClipDuration, enabled ? 1 : 0));
        }

        private static string Path(GameObject avatar, Transform target) =>
            AnimationUtility.CalculateTransformPath(target, avatar.transform);

        private static void AddMenu(GameObject switchObject, string softOff, string physBoneOff, string contactOff)
        {
            switchObject.AddComponent<ModularAvatarMenuInstaller>();
            var folder = switchObject.AddComponent<ModularAvatarMenuItem>();
            folder.label = "Soft Deform PB";
            folder.Control = new VRCExpressionsMenu.Control
            {
                name = "Soft Deform PB", type = VRCExpressionsMenu.Control.ControlType.SubMenu
            };
            folder.MenuSource = SubmenuSource.Children;
            Toggle(switchObject.transform, "柔らか変形OFF", softOff);
            Toggle(switchObject.transform, "PhysBone OFF", physBoneOff);
            if (contactOff != null) Toggle(switchObject.transform, "他の人との接触OFF", contactOff);
        }

        private static void Toggle(Transform parent, string label, string parameter)
        {
            var item = new GameObject(label).AddComponent<ModularAvatarMenuItem>();
            item.transform.SetParent(parent, false);
            item.label = label;
            item.Control = new VRCExpressionsMenu.Control
            {
                name = label,
                type = VRCExpressionsMenu.Control.ControlType.Toggle,
                parameter = new VRCExpressionsMenu.Control.Parameter { name = parameter },
                value = 1
            };
            item.isSynced = true;
            item.isSaved = true;
            item.isDefault = false;
        }
    }
}
