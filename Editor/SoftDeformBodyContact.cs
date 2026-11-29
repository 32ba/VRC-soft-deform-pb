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
    // PhysBones only collide with other players' hand and finger colliders. A head or torso
    // pressing in (a hug, leaning on someone) is detected by a contact receiver instead, and a
    // plane collider is moved toward the body so the selected PhysBone is physically pushed.
    // The existing Squish response then drives the shape. Every client evaluates the contact
    // locally, so this needs no synced parameter except the optional menu toggle.
    internal static class SoftDeformBodyContact
    {
        internal const string ParameterSuffix = "_BodyContact";
        internal const string OffSuffix = "_ContactOff";
        internal static readonly string[] Tags = { "Head", "Torso" };
        private const float ClipDuration = 1.0f / 60.0f;
        // Receiver range beyond the rest plane, in forward reach, so the response starts smoothly.
        private const float Skin = 0.15f;

        internal sealed class Layout
        {
            // All values are in forward-reach units along the chain direction from its origin.
            public float RestPlane, FullPlane, ReceiverCenter, ReceiverRadius;
            public float FullPush => RestPlane - FullPlane;
            // Proximity at which the other surface reaches the rest plane.
            public float StartProximity => 1 - (RestPlane - ReceiverCenter) / ReceiverRadius;
        }

        internal static bool Enabled(SoftDeformPBSetup setup) => setup.bodyContactDepth > 0;

        internal static Layout Plan(SoftDeformRigGeometry.Chain chain, float depth)
        {
            var pb = chain.PhysBone;
            float tipRadius = chain.Samples.Max(s => s.Radius) / chain.Reach;
            float stretch = pb.maxStretch * SoftDeformCompressionMath.CurveUpperBound(pb.maxStretchCurve);
            // Clear the fully stretched chain at rest, so the plane never limits normal motion.
            float rest = (1 + stretch) * chain.Length / chain.Reach + tipRadius + 0.02f;
            float full = 1 + tipRadius - depth;
            float radius = rest - full + Skin;
            return new Layout { RestPlane = rest, FullPlane = full, ReceiverCenter = full, ReceiverRadius = radius };
        }

        // Call before the bone is moved under generated motion parents.
        internal static void Create(BuildContext context, SoftDeformPBSetup setup, Transform bone, VRCPhysBone pb,
            string prefix, string switchPrefix, string side)
        {
            if (!Enabled(setup)) return;
            Vector3 adjustment = SoftDeformCollisionPass.Adjustment(bone);
            var chain = SoftDeformRigGeometry.Capture(bone, pb, SoftDeformCollisionPass.RadiusMultiplier(bone, adjustment));
            var layout = Plan(chain, setup.bodyContactDepth);
            Transform parent = bone.parent;

            // The frame stays with the chest, independent of the simulated chain.
            var root = Node("SoftDeformPB Body Contact " + side, parent);
            root.position = chain.Origin;
            Vector3 up = Mathf.Abs(Vector3.Dot(chain.Direction, parent.up)) < 0.99f ? parent.up : parent.forward;
            root.rotation = Quaternion.LookRotation(chain.Direction, up);
            root.localScale = Vector3.one * (chain.Reach / SoftDeformRigGeometry.MaximumScale(parent));

            var push = Node("Push", root);
            var planeObject = Node("Plane", push);
            planeObject.localPosition = Vector3.forward * layout.RestPlane;
            planeObject.localRotation = Quaternion.FromToRotation(Vector3.up, Vector3.back);
            var plane = planeObject.gameObject.AddComponent<VRCPhysBoneCollider>();
            plane.shapeType = VRCPhysBoneColliderBase.ShapeType.Plane;
            plane.insideBounds = false;
            plane.bonesAsSpheres = true;
            plane.globalCollision = VRCPhysBoneBase.AdvancedBool.False;
            var colliders = pb.colliders != null ? new List<VRCPhysBoneColliderBase>(pb.colliders) : new List<VRCPhysBoneColliderBase>();
            colliders.Add(plane);
            pb.colliders = colliders;

            var receiver = Node("Receiver", root).gameObject.AddComponent<VRCContactReceiver>();
            receiver.shapeType = ContactBase.ShapeType.Sphere;
            receiver.position = Vector3.forward * layout.ReceiverCenter;
            receiver.radius = layout.ReceiverRadius;
            receiver.receiverType = ContactReceiver.ReceiverType.Proximity;
            receiver.parameter = prefix + ParameterSuffix;
            receiver.allowSelf = false;
            receiver.allowOthers = true;
            receiver.localOnly = false;
            receiver.collisionTags = new List<string>(Tags);

            var controller = CreateController(context, layout, receiver.parameter, switchPrefix + OffSuffix, side);
            var merge = root.gameObject.AddComponent<ModularAvatarMergeAnimator>();
            merge.animator = controller;
            merge.layerType = VRCAvatarDescriptor.AnimLayerType.FX;
            merge.pathMode = MergeAnimatorPathMode.Relative;
            merge.matchAvatarWriteDefaults = false;
            merge.deleteAttachedAnimator = false;
        }

        private static AnimatorController CreateController(BuildContext context, Layout layout, string proximity,
            string off, string side)
        {
            AnimationClip Push(string name, float amount)
            {
                var clip = new AnimationClip { name = $"SoftDeformPB_{side}_BodyContact_{name}" };
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Push", typeof(Transform), "m_LocalPosition.z"),
                    AnimationCurve.Constant(0, ClipDuration, -amount));
                return clip;
            }

            var controller = new AnimatorController { name = $"SoftDeformPB_{side}_BodyContactController" };
            controller.AddParameter(proximity, AnimatorControllerParameterType.Float);
            controller.AddParameter(off, AnimatorControllerParameterType.Bool);
            AnimationClip rest = Push("Rest", 0), full = Push("Full", layout.FullPush), disabled = Push("Off", 0);
            var tree = new BlendTree
            {
                name = $"SoftDeformPB_{side}_BodyContact", blendType = BlendTreeType.Simple1D,
                blendParameter = proximity, useAutomaticThresholds = false
            };
            tree.AddChild(rest, Mathf.Clamp(layout.StartProximity, 0, 0.99f));
            tree.AddChild(full, 1);

            var machine = new AnimatorStateMachine { name = controller.name };
            AnimatorState active = machine.AddState("Body Contact");
            active.motion = tree;
            active.writeDefaultValues = false;
            AnimatorState inactive = machine.AddState("Body Contact Off");
            inactive.motion = disabled;
            inactive.writeDefaultValues = false;
            machine.defaultState = active;
            var enter = machine.AddAnyStateTransition(inactive);
            enter.AddCondition(AnimatorConditionMode.If, 0, off);
            enter.canTransitionToSelf = false;
            var exit = inactive.AddTransition(active);
            exit.AddCondition(AnimatorConditionMode.IfNot, 0, off);
            foreach (var transition in new[] { enter, exit })
            {
                transition.hasExitTime = false;
                transition.duration = 0;
            }
            controller.AddLayer(new AnimatorControllerLayer { name = $"SoftDeformPB {side} Body Contact", defaultWeight = 1, stateMachine = machine });
            context.AssetSaver.SaveAssets(new Object[] { controller, machine, active, inactive, enter, exit, tree, rest, full, disabled });
            return controller;
        }

        private static Transform Node(string name, Transform parent)
        {
            var node = new GameObject(name).transform;
            node.SetParent(parent, false);
            node.gameObject.layer = parent.gameObject.layer;
            return node;
        }
    }
}
