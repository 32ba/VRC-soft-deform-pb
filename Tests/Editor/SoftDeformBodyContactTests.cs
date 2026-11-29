using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.platform;
using NUnit.Framework;
using SoftDeformPB.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace SoftDeformPB.Tests.Editor
{
    public sealed class SoftDeformBodyContactTests
    {
        private GameObject avatar;
        private SoftDeformPBSetup setup;
        private VRCPhysBone left, right;

        [SetUp]
        public void CreateAvatar()
        {
            avatar = new GameObject("Body contact test");
            avatar.AddComponent<Animator>();
            avatar.AddComponent<VRCAvatarDescriptor>().specialAnimationLayers = System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
            var chest = new GameObject("Chest").transform;
            chest.SetParent(avatar.transform, false);
            left = Breast(chest, "Breast_L", -.1f);
            right = Breast(chest, "Breast_R", .1f);
            setup = avatar.AddComponent<SoftDeformPBSetup>();
            setup.leftBreast = left.transform;
            setup.rightBreast = right.transform;
            setup.responseSamples = 3;
        }

        [TearDown]
        public void DestroyAvatar() => Object.DestroyImmediate(avatar);

        private static VRCPhysBone Breast(Transform parent, string name, float x)
        {
            var bone = new GameObject(name).transform;
            bone.SetParent(parent, false);
            bone.localPosition = new Vector3(x, .1f, .1f);
            var end = new GameObject(name + "_End").transform;
            end.SetParent(bone, false);
            end.localPosition = new Vector3(0, 0, .12f);
            var pb = bone.gameObject.AddComponent<VRCPhysBone>();
            pb.radius = .03f;
            return pb;
        }

        private void Process()
        {
            using (new OverrideTemporaryDirectoryScope(null))
                Assert.That(AvatarProcessor.ProcessAvatar(avatar, AmbientPlatform.CurrentPlatform).Successful, Is.True);
        }

        private AnimatorControllerLayer Layer(string side) => (avatar.GetComponent<VRCAvatarDescriptor>().baseAnimationLayers
                .Single(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController as AnimatorController)
            .layers.Single(l => l.name.EndsWith($"{side} Body Contact"));

        [Test]
        public void Plan_StartsAtRestPlaneAndReachesFullDepth()
        {
            var chain = SoftDeformRigGeometry.Capture(left.transform, left);
            var layout = SoftDeformBodyContact.Plan(chain, .3f);
            float tip = 1 + .03f / .12f;
            Assert.That(layout.RestPlane, Is.GreaterThan(tip));
            Assert.That(layout.FullPlane, Is.EqualTo(tip - .3f).Within(1e-5f));
            Assert.That(layout.StartProximity, Is.InRange(0f, 1f));
            // The other surface reaches the rest plane at StartProximity and the full plane at the center.
            float surfaceAtStart = layout.ReceiverCenter + layout.ReceiverRadius * (1 - layout.StartProximity);
            Assert.That(surfaceAtStart, Is.EqualTo(layout.RestPlane).Within(1e-5f));
        }

        [Test]
        public void HeadOrTorsoOfOthersPushesThePrimaryPhysBone()
        {
            Process();
            foreach (var (pb, side) in new[] { (left, "Left"), (right, "Right") })
            {
                var receiver = avatar.GetComponentsInChildren<VRCContactReceiver>(true)
                    .Single(r => r.parameter == pb.parameter + SoftDeformBodyContact.ParameterSuffix);
                Assert.That(receiver.allowOthers, Is.True);
                Assert.That(receiver.allowSelf, Is.False);
                Assert.That(receiver.localOnly, Is.False);
                Assert.That(receiver.collisionTags, Is.EquivalentTo(new[] { "Head", "Torso" }));
                // The sensor stays with the chest instead of following the simulated chain.
                Assert.That(receiver.transform.IsChildOf(pb.transform), Is.False);

                var plane = pb.colliders.OfType<VRCPhysBoneCollider>().Single(c => c.transform.parent.name == "Push");
                Assert.That(plane.shapeType, Is.EqualTo(VRCPhysBoneColliderBase.ShapeType.Plane));
                Assert.That(plane.transform.IsChildOf(receiver.transform.parent), Is.True);
                Vector3 tip = pb.transform.TransformPoint(new Vector3(0, 0, .12f));
                Vector3 normal = plane.transform.up;
                Assert.That(Vector3.Dot(normal, tip - pb.transform.position), Is.LessThan(0), "plane pushes toward the body");
                float clearance = Vector3.Dot(tip - plane.transform.position, normal);
                Assert.That(clearance, Is.GreaterThan(.03f), "no contact at rest, including stretch");

                var layer = Layer(side);
                var tree = (BlendTree)layer.stateMachine.defaultState.motion;
                Assert.That(tree.blendParameter, Is.EqualTo(receiver.parameter));
                var fullClip = (AnimationClip)tree.children.Last().motion;
                var binding = AnimationUtility.GetCurveBindings(fullClip).Single();
                float push = AnimationUtility.GetEditorCurve(fullClip, binding).Evaluate(0);
                // At full proximity the plane moves past the rest tip surface by the configured depth.
                float reach = plane.transform.parent.parent.lossyScale.z;
                float fullClearance = clearance + push * reach;
                Assert.That(fullClearance, Is.EqualTo(.03f - .3f * reach).Within(1e-3f));
                Assert.That(layer.stateMachine.anyStateTransitions.Any(t =>
                    t.conditions.Any(c => c.parameter == "SoftDeformPB" + SoftDeformBodyContact.OffSuffix)), Is.True);
            }
        }

        [Test]
        public void ZeroDepthDisablesContactAndItsMenuToggle()
        {
            setup.bodyContactDepth = 0;
            Process();
            Assert.That(avatar.GetComponentsInChildren<VRCContactReceiver>(true)
                .Any(r => r.parameter.EndsWith(SoftDeformBodyContact.ParameterSuffix)), Is.False);
            Assert.That(left.colliders.OfType<VRCPhysBoneCollider>().Any(c => c.shapeType == VRCPhysBoneColliderBase.ShapeType.Plane && c.transform.parent != null && c.transform.parent.name == "Push"), Is.False);
            var parameters = avatar.GetComponent<VRCAvatarDescriptor>().expressionParameters.parameters;
            Assert.That(parameters.Any(p => p.name.EndsWith(SoftDeformBodyContact.OffSuffix)), Is.False);
        }
    }
}
