using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.platform;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace SoftDeformPB.Tests.Editor
{
    public sealed class SoftDeformRuntimeSwitchTests
    {
        private GameObject avatar;
        private SoftDeformPBSetup setup;
        private VRCPhysBone left, right;

        [SetUp]
        public void CreateAvatar()
        {
            avatar = new GameObject("Runtime switch test");
            avatar.AddComponent<Animator>();
            var descriptor = avatar.AddComponent<VRCAvatarDescriptor>();
            descriptor.specialAnimationLayers = System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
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
            return bone.gameObject.AddComponent<VRCPhysBone>();
        }

        private void Process()
        {
            using (new OverrideTemporaryDirectoryScope(null))
                Assert.That(AvatarProcessor.ProcessAvatar(avatar, AmbientPlatform.CurrentPlatform).Successful, Is.True);
        }

        private AnimatorController Fx() => avatar.GetComponent<VRCAvatarDescriptor>().baseAnimationLayers
            .Single(layer => layer.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController as AnimatorController;

        private static float Value(AnimationClip clip, string path, System.Type type, string property)
        {
            var binding = AnimationUtility.GetCurveBindings(clip).Single(b => b.path == path && b.type == type && b.propertyName == property);
            return AnimationUtility.GetEditorCurve(clip, binding).Evaluate(0);
        }

        [Test]
        public void Menu_InstallsSyncedTogglesAndRestoresEveryGeneratedLayer()
        {
            setup.squishVerticalAngleRetention = .5f;
            setup.verticalAngleRetention = .3f;
            setup.horizontalAngleRetention = .2f;
            Process();

            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            foreach (string name in new[] { "SoftDeformPB_SoftOff", "SoftDeformPB_PhysBoneOff", "SoftDeformPB_ContactOff" })
            {
                var parameter = descriptor.expressionParameters.parameters.Single(p => p.name == name);
                Assert.That(parameter.valueType, Is.EqualTo(VRCExpressionParameters.ValueType.Bool));
                Assert.That(parameter.networkSynced, Is.True);
                Assert.That(parameter.saved, Is.True);
                Assert.That(parameter.defaultValue, Is.Zero);
            }
            var folder = descriptor.expressionsMenu.controls.Single(c => c.name == "Soft Deform PB");
            Assert.That(folder.type, Is.EqualTo(VRCExpressionsMenu.Control.ControlType.SubMenu));
            Assert.That(folder.subMenu.controls.Select(c => c.parameter.name),
                Is.EquivalentTo(new[] { "SoftDeformPB_SoftOff", "SoftDeformPB_PhysBoneOff", "SoftDeformPB_ContactOff" }));

            AnimatorController fx = Fx();
            var generated = fx.layers.Where(layer => layer.stateMachine.states.Any(s => s.state.name == "Soft Deform Off")).ToArray();
            // Opposing support, body contact, shape, posture root, and parallel retention for each side.
            Assert.That(generated, Has.Length.EqualTo(10));
            foreach (var layer in generated)
            {
                var states = layer.stateMachine.states.Select(s => s.state).ToArray();
                var off = states.Single(s => s.name == "Soft Deform Off");
                var active = layer.stateMachine.defaultState;
                Assert.That(active, Is.Not.EqualTo(off), layer.name);
                var activeBindings = active.motion is BlendTree tree
                    ? tree.children.SelectMany(c => c.motion is BlendTree inner
                        ? inner.children.SelectMany(i => AnimationUtility.GetCurveBindings((AnimationClip)i.motion))
                        : AnimationUtility.GetCurveBindings((AnimationClip)c.motion))
                    : AnimationUtility.GetCurveBindings((AnimationClip)active.motion);
                var offClip = (AnimationClip)off.motion;
                Assert.That(AnimationUtility.GetCurveBindings(offClip), Is.SupersetOf(activeBindings.Distinct()), layer.name);
                foreach (var binding in AnimationUtility.GetCurveBindings(offClip))
                {
                    float value = AnimationUtility.GetEditorCurve(offClip, binding).Evaluate(0);
                    if (binding.propertyName.StartsWith("m_LocalScale")) Assert.That(value, Is.EqualTo(1).Within(1e-5f), binding.path);
                    if (binding.propertyName == "GlobalWeight") Assert.That(value, Is.Zero, binding.path);
                }
                Assert.That(layer.stateMachine.anyStateTransitions.Single(t => t.destinationState == off).conditions.Single().parameter,
                    Is.EqualTo("SoftDeformPB_SoftOff"));
            }

            var switchLayer = fx.layers.Single(layer => layer.stateMachine.states.Any(s => s.state.name == "PhysBone Off"));
            AnimationClip Clip(string state) => (AnimationClip)switchLayer.stateMachine.states.Single(s => s.state.name == state).state.motion;
            string leftPath = AnimationUtility.CalculateTransformPath(left.transform, avatar.transform);
            Assert.That(Value(Clip("On"), leftPath, typeof(VRCPhysBone), "m_Enabled"), Is.EqualTo(1));
            Assert.That(Value(Clip("Soft Off"), leftPath, typeof(VRCPhysBone), "m_Enabled"), Is.EqualTo(1));
            Assert.That(Value(Clip("PhysBone Off"), leftPath, typeof(VRCPhysBone), "m_Enabled"), Is.EqualTo(0));
            var generatedBones = avatar.GetComponentsInChildren<VRCPhysBone>(true).Where(pb => pb != left && pb != right).ToArray();
            Assert.That(generatedBones, Is.Not.Empty);
            foreach (var pb in generatedBones)
            {
                string path = AnimationUtility.CalculateTransformPath(pb.transform, avatar.transform);
                Assert.That(Value(Clip("On"), path, typeof(VRCPhysBone), "m_Enabled"), Is.EqualTo(1), path);
                Assert.That(Value(Clip("Soft Off"), path, typeof(VRCPhysBone), "m_Enabled"), Is.EqualTo(0), path);
            }
            // Secondary rebound uses a static constraint weight that no generated layer owns.
            var staticBindings = AnimationUtility.GetCurveBindings(Clip("Soft Off"))
                .Where(b => b.type == typeof(VRCRotationConstraint)).ToArray();
            Assert.That(staticBindings, Is.Not.Empty);
            foreach (var binding in staticBindings)
            {
                Assert.That(AnimationUtility.GetEditorCurve(Clip("Soft Off"), binding).Evaluate(0), Is.Zero);
                var constraint = avatar.transform.Find(binding.path).GetComponent<VRCRotationConstraint>();
                Assert.That(AnimationUtility.GetEditorCurve(Clip("On"), binding).Evaluate(0), Is.EqualTo(constraint.GlobalWeight));
            }
        }

        [Test]
        public void Menu_CanBeDisabled()
        {
            setup.generateMenu = false;
            Process();
            var parameters = avatar.GetComponent<VRCAvatarDescriptor>().expressionParameters;
            Assert.That(parameters == null || parameters.parameters.All(p => !p.name.StartsWith("SoftDeformPB_")), Is.True);
            Assert.That(Fx().layers.SelectMany(l => l.stateMachine.states).Any(s => s.state.name == "Soft Deform Off"), Is.False);
            Assert.That(avatar.transform.Cast<Transform>().Any(t => t.name.StartsWith("SoftDeformPB Runtime Switch")), Is.False);
        }
    }
}
