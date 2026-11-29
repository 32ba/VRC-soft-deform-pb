using System.Collections.Generic;
using System.Linq;
using nadena.dev.modular_avatar.core;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using Object = UnityEngine.Object;

namespace SoftDeformPB.Editor
{
    // Arms push the selected PhysBones through their existing colliders. A breast pressed by an arm
    // against the opposing support, or held by a grab, is pinched between two colliders and jitters,
    // so the support registered on that breast is released while either happens. Arm contact is
    // detected with self-only contacts that copy the arm collider shapes, avoiding extra PhysBones.
    internal static class SoftDeformArmCollision
    {
        internal const string TouchSuffix = "_ArmTouch";
        internal const string GatePrefix = "SoftDeformPB Opposing Gate ";
        private const float ClipDuration = 1.0f / 60.0f;

        internal sealed class Side
        {
            public string Name;
            public VRCPhysBone PhysBone;
            public string Prefix;
            public Transform Frame, MotionParent;
            public SoftDeformRigGeometry.Chain Chain;
        }

        // Rest geometry with the PhysBone radius the collision pass will fit for MA Scale Adjuster.
        internal static SoftDeformRigGeometry.Chain CaptureFitted(Transform bone, VRCPhysBone pb) =>
            SoftDeformRigGeometry.Capture(bone, pb, SoftDeformCollisionPass.RadiusMultiplier(bone, SoftDeformCollisionPass.Adjustment(bone)));

        internal static List<VRCPhysBoneCollider> Resolve(GameObject avatar, SoftDeformPBSetup setup)
        {
            var result = new List<VRCPhysBoneCollider>();
            if (setup.useArmColliders)
            {
                var animator = avatar.GetComponent<Animator>();
                if (animator != null && animator.isHuman)
                {
                    var arms = new[] { HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm }
                        .Select(animator.GetBoneTransform);
                    var hands = new[] { HumanBodyBones.LeftHand, HumanBodyBones.RightHand }.Select(animator.GetBoneTransform);
                    result.AddRange(Candidates(avatar, arms, hands));
                }
            }
            foreach (var root in setup.additionalArmColliders ?? new List<Transform>())
                if (root != null && root.IsChildOf(avatar.transform))
                    result.AddRange(root.GetComponents<VRCPhysBoneCollider>().Where(Usable));
            return result.Distinct().ToList();
        }

        // Colliders attached to the given arm bones, excluding anything at or below the hands.
        internal static IEnumerable<VRCPhysBoneCollider> Candidates(GameObject avatar, IEnumerable<Transform> arms, IEnumerable<Transform> hands)
        {
            var armBones = arms.Where(t => t != null).ToArray();
            var handBones = hands.Where(t => t != null).ToArray();
            return avatar.GetComponentsInChildren<VRCPhysBoneCollider>(true).Where(collider =>
            {
                if (!Usable(collider)) return false;
                Transform root = Root(collider);
                return armBones.Any(root.IsChildOf) && !handBones.Any(root.IsChildOf);
            });
        }

        private static bool Usable(VRCPhysBoneCollider collider) => collider != null && !collider.insideBounds &&
            (collider.shapeType == VRCPhysBoneColliderBase.ShapeType.Sphere || collider.shapeType == VRCPhysBoneColliderBase.ShapeType.Capsule);

        private static Transform Root(VRCPhysBoneCollider collider) => collider.rootTransform != null ? collider.rootTransform : collider.transform;

        internal static void Create(BuildContext context, SoftDeformPBSetup setup, string setupPrefix, Side left, Side right)
        {
            GameObject avatar = context.AvatarRootObject;
            var colliders = Resolve(avatar, setup);
            foreach (var side in new[] { left, right })
            {
                var list = side.PhysBone.colliders != null ? new List<VRCPhysBoneColliderBase>(side.PhysBone.colliders) : new List<VRCPhysBoneColliderBase>();
                foreach (var collider in colliders) if (!list.Contains(collider)) list.Add(collider);
                side.PhysBone.colliders = list;
            }

            bool sensing = colliders.Count > 0 && setup.releaseOpposingSupport;
            string tag = "SoftDeformPB.Arm." + setupPrefix;
            if (sensing)
                foreach (var collider in colliders) AddSender(avatar, collider, tag);
            if (!setup.releaseOpposingSupport) return;
            foreach (var (self, other) in new[] { (left, right), (right, left) })
            {
                string touch = sensing ? AddReceiver(avatar, self, tag) : null;
                // The support pressing on this breast is owned by, and follows, the other side.
                var gate = new GameObject(GatePrefix + other.Name).transform;
                gate.SetParent(other.MotionParent, false);
                gate.gameObject.layer = other.MotionParent.gameObject.layer;
                SoftDeformCompressionRig.Exclude(avatar, gate);
                AddGateLayer(context, gate, self.Prefix + "_IsGrabbed", touch, self.Name);
            }
        }

        private static void AddSender(GameObject avatar, VRCPhysBoneCollider collider, string tag)
        {
            Transform root = Root(collider);
            var node = new GameObject("SoftDeformPB Arm Sender").transform;
            node.SetParent(root, false);
            node.gameObject.layer = root.gameObject.layer;
            SoftDeformCompressionRig.Exclude(avatar, node);
            var sender = node.gameObject.AddComponent<VRCContactSender>();
            sender.shapeType = collider.shapeType == VRCPhysBoneColliderBase.ShapeType.Capsule ? ContactBase.ShapeType.Capsule : ContactBase.ShapeType.Sphere;
            sender.radius = collider.radius;
            sender.height = collider.height;
            sender.position = collider.position;
            sender.rotation = collider.rotation;
            sender.localOnly = false;
            sender.collisionTags = new List<string> { tag };
        }

        private static string AddReceiver(GameObject avatar, Side side, string tag)
        {
            // A capsule around the rest chain, so only an arm reaching the breast itself counts.
            var chain = side.Chain;
            float radius = chain.Samples.Max(s => s.Radius) * 1.1f + chain.Reach * 0.02f;
            var node = new GameObject("SoftDeformPB Arm Touch " + side.Name).transform;
            node.SetParent(side.Frame, false);
            node.gameObject.layer = side.Frame.gameObject.layer;
            node.position = chain.Origin + chain.Direction * (chain.Reach * 0.5f);
            node.rotation = Quaternion.FromToRotation(Vector3.up, chain.Direction);
            SoftDeformCompressionRig.Exclude(avatar, node);
            float scale = SoftDeformRigGeometry.MaximumScale(node);
            var receiver = node.gameObject.AddComponent<VRCContactReceiver>();
            receiver.shapeType = ContactBase.ShapeType.Capsule;
            receiver.radius = radius / scale;
            receiver.height = (chain.Reach + 2 * radius) / scale;
            receiver.receiverType = ContactReceiver.ReceiverType.Constant;
            receiver.parameter = side.Prefix + TouchSuffix;
            receiver.allowSelf = true;
            receiver.allowOthers = false;
            receiver.localOnly = false;
            receiver.collisionTags = new List<string> { tag };
            return receiver.parameter;
        }

        private static void AddGateLayer(BuildContext context, Transform gate, string grabbed, string touch, string side)
        {
            AnimationClip Active(string name, bool active)
            {
                var clip = new AnimationClip { name = $"SoftDeformPB_{side}_OpposingSupport_{name}" };
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(GameObject), "m_IsActive"),
                    AnimationCurve.Constant(0, ClipDuration, active ? 1 : 0));
                return clip;
            }

            var controller = new AnimatorController { name = $"SoftDeformPB_{side}_OpposingSupportController" };
            controller.AddParameter(grabbed, AnimatorControllerParameterType.Bool);
            if (touch != null) controller.AddParameter(touch, AnimatorControllerParameterType.Bool);
            var machine = new AnimatorStateMachine { name = controller.name };
            AnimationClip onClip = Active("Supported", true), offClip = Active("Released", false);
            AnimatorState supported = machine.AddState("Supported"), released = machine.AddState("Released");
            supported.motion = onClip; released.motion = offClip;
            supported.writeDefaultValues = released.writeDefaultValues = false;
            machine.defaultState = supported;
            var assets = new List<Object> { controller, machine, supported, released, onClip, offClip };
            AnimatorStateTransition Configure(AnimatorStateTransition transition)
            {
                transition.hasExitTime = false;
                transition.duration = 0;
                assets.Add(transition);
                return transition;
            }
            foreach (string parameter in new[] { grabbed, touch }.Where(p => p != null))
            {
                var enter = Configure(machine.AddAnyStateTransition(released));
                enter.canTransitionToSelf = false;
                enter.AddCondition(AnimatorConditionMode.If, 0, parameter);
            }
            var exit = Configure(released.AddTransition(supported));
            exit.AddCondition(AnimatorConditionMode.IfNot, 0, grabbed);
            if (touch != null) exit.AddCondition(AnimatorConditionMode.IfNot, 0, touch);
            controller.AddLayer(new AnimatorControllerLayer { name = $"SoftDeformPB {side} Opposing Support", defaultWeight = 1, stateMachine = machine });
            context.AssetSaver.SaveAssets(assets);

            var merge = gate.gameObject.AddComponent<ModularAvatarMergeAnimator>();
            merge.animator = controller;
            merge.layerType = VRCAvatarDescriptor.AnimLayerType.FX;
            merge.pathMode = MergeAnimatorPathMode.Relative;
            merge.matchAvatarWriteDefaults = false;
            merge.deleteAttachedAnimator = false;
        }
    }
}
