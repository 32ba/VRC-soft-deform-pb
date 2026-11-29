using System.Collections.Generic;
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
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace SoftDeformPB.Tests.Editor
{
    public sealed class SoftDeformArmCollisionTests
    {
        private GameObject avatar;
        private SoftDeformPBSetup setup;
        private VRCPhysBone left, right;
        private Transform upperArm, hand;

        [SetUp]
        public void CreateAvatar()
        {
            avatar = new GameObject("Arm collision test");
            avatar.AddComponent<Animator>();
            avatar.AddComponent<VRCAvatarDescriptor>().specialAnimationLayers = System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
            var chest = Node("Chest", avatar.transform, Vector3.zero);
            left = Breast(chest, "Breast_L", -.1f);
            right = Breast(chest, "Breast_R", .1f);
            upperArm = Node("UpperArm_L", chest, new Vector3(-.2f, .15f, 0));
            hand = Node("Hand_L", Node("LowerArm_L", upperArm, new Vector3(-.25f, 0, 0)), new Vector3(-.25f, 0, 0));
            setup = avatar.AddComponent<SoftDeformPBSetup>();
            setup.leftBreast = left.transform;
            setup.rightBreast = right.transform;
            setup.responseSamples = 3;
        }

        [TearDown]
        public void DestroyAvatar() => Object.DestroyImmediate(avatar);

        private static Transform Node(string name, Transform parent, Vector3 position)
        {
            var node = new GameObject(name).transform;
            node.SetParent(parent, false);
            node.localPosition = position;
            return node;
        }

        private static VRCPhysBone Breast(Transform parent, string name, float x)
        {
            var bone = Node(name, parent, new Vector3(x, .1f, .1f));
            Node(name + "_End", bone, new Vector3(0, 0, .12f));
            var pb = bone.gameObject.AddComponent<VRCPhysBone>();
            pb.radius = .03f;
            return pb;
        }

        private static VRCPhysBoneCollider Collider(Transform bone, VRCPhysBoneColliderBase.ShapeType shape = VRCPhysBoneColliderBase.ShapeType.Capsule)
        {
            var collider = bone.gameObject.AddComponent<VRCPhysBoneCollider>();
            collider.shapeType = shape;
            collider.radius = .04f;
            collider.height = .2f;
            collider.rotation = Quaternion.Euler(0, 0, 90);
            return collider;
        }

        private void Process()
        {
            using (new OverrideTemporaryDirectoryScope(null))
                Assert.That(AvatarProcessor.ProcessAvatar(avatar, AmbientPlatform.CurrentPlatform).Successful, Is.True);
        }

        private AnimatorControllerLayer Layer(string side) => (avatar.GetComponent<VRCAvatarDescriptor>().baseAnimationLayers
                .Single(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController as AnimatorController)
            .layers.Single(l => l.name.EndsWith($"{side} Opposing Support"));

        [Test]
        public void Candidates_KeepArmCollidersButNotHandsOrInsideBounds()
        {
            var arm = Collider(upperArm);
            var forearm = Collider(upperArm.GetChild(0), VRCPhysBoneColliderBase.ShapeType.Sphere);
            Collider(hand);
            var inside = Collider(upperArm);
            inside.insideBounds = true;
            var plane = Collider(upperArm, VRCPhysBoneColliderBase.ShapeType.Plane);
            var found = SoftDeformArmCollision.Candidates(avatar, new[] { upperArm, upperArm.GetChild(0) }, new[] { hand }).ToArray();
            Assert.That(found, Is.EquivalentTo(new[] { arm, forearm }));
            Assert.That(found.Contains(plane), Is.False);
        }

        [Test]
        public void ArmCollidersPushBothBreastsAndReleaseTheOpposingSupport()
        {
            var arm = Collider(upperArm);
            setup.additionalArmColliders = new List<Transform> { upperArm };
            Process();

            Assert.That(left.colliders, Has.Member(arm));
            Assert.That(right.colliders, Has.Member(arm));
            var sender = upperArm.GetComponentsInChildren<VRCContactSender>(true).Single();
            Assert.That(sender.shapeType, Is.EqualTo(ContactBase.ShapeType.Capsule));
            Assert.That(sender.radius, Is.EqualTo(arm.radius));
            Assert.That(sender.height, Is.EqualTo(arm.height));
            Assert.That(sender.rotation, Is.EqualTo(arm.rotation));

            foreach (var (pb, other, side, otherSide) in new[] { (left, right, "Left", "Right"), (right, left, "Right", "Left") })
            {
                var receiver = avatar.GetComponentsInChildren<VRCContactReceiver>(true)
                    .Single(r => r.parameter == pb.parameter + SoftDeformArmCollision.TouchSuffix);
                Assert.That(receiver.allowSelf, Is.True);
                Assert.That(receiver.allowOthers, Is.False);
                Assert.That(receiver.collisionTags, Is.EquivalentTo(sender.collisionTags));
                Assert.That(receiver.receiverType, Is.EqualTo(ContactReceiver.ReceiverType.Constant));

                // The support registered on this breast lives in the other side's gate.
                var support = pb.colliders.OfType<VRCPhysBoneCollider>().Single(c => c.name == "SoftDeformPB Opposing Surface " + otherSide);
                Assert.That(support.transform.parent.name, Is.EqualTo(SoftDeformArmCollision.GatePrefix + otherSide));

                var layer = Layer(side);
                var gatePath = AnimationUtility.CalculateTransformPath(support.transform.parent, avatar.transform);
                var released = layer.stateMachine.states.Single(s => s.state.name == "Released").state;
                var binding = AnimationUtility.GetCurveBindings((AnimationClip)released.motion).Single();
                Assert.That(binding.path, Is.EqualTo(gatePath));
                Assert.That(binding.propertyName, Is.EqualTo("m_IsActive"));
                var triggers = layer.stateMachine.anyStateTransitions.Where(t => t.destinationState == released)
                    .Select(t => t.conditions.Single().parameter);
                Assert.That(triggers, Is.EquivalentTo(new[] { pb.parameter + "_IsGrabbed", receiver.parameter }));
            }
        }

        [Test]
        public void WithoutArmCollidersOnlyGrabsReleaseTheSupport()
        {
            Process();
            Assert.That(avatar.GetComponentsInChildren<VRCContactSender>(true).Any(s => s.name == "SoftDeformPB Arm Sender"), Is.False);
            var machine = Layer("Left").stateMachine;
            var triggers = machine.anyStateTransitions.Where(t => t.destinationState.name == "Released")
                .SelectMany(t => t.conditions).Select(c => c.parameter);
            Assert.That(triggers, Is.EquivalentTo(new[] { left.parameter + "_IsGrabbed" }));
        }

        [Test]
        public void ReleaseCanBeDisabled()
        {
            var arm = Collider(upperArm);
            setup.additionalArmColliders = new List<Transform> { upperArm };
            setup.releaseOpposingSupport = false;
            Process();
            Assert.That(left.colliders, Has.Member(arm));
            Assert.That(avatar.GetComponentsInChildren<Transform>(true).Any(t => t.name.StartsWith(SoftDeformArmCollision.GatePrefix)), Is.False);
            Assert.That(avatar.GetComponentsInChildren<VRCContactSender>(true).Any(s => s.name == "SoftDeformPB Arm Sender"), Is.False);
        }
    }
}
