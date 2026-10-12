using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.modular_avatar.core;
using nadena.dev.ndmf;
using UnityEngine;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace SoftDeformPB.Editor
{
    // MA scales renderer-only proxies, so its scale is not inherited by the PhysBone.
    // Capture it before MA removes the component, then fit against the final hierarchy.
    internal sealed class SoftDeformCollisionPass : Pass<SoftDeformCollisionPass>
    {
        internal sealed class Entry
        {
            public Transform Left, Right;
            public VRCPhysBone LeftPB, RightPB;
            public Vector3 LeftScale, RightScale;
            public SoftDeformCollisionRig.Settings Settings;
        }

        internal sealed class BuildState
        {
            public readonly List<Entry> Entries = new List<Entry>();
            public BuildState() { }
        }

        internal static Vector3 Adjustment(Transform bone)
        {
            var adjuster = bone.GetComponent<ModularAvatarScaleAdjuster>();
            var scale = adjuster != null ? adjuster.Scale : Vector3.one;
            if (!SoftDeformRigGeometry.Finite(scale) || Mathf.Abs(scale.x * scale.y * scale.z) < 1e-12f)
                throw new InvalidOperationException($"[Soft Deform PB] '{bone.name}' has a zero or invalid Scale Adjuster scale.");
            return scale;
        }

        internal static float RadiusMultiplier(Transform bone, Vector3 adjustment)
        {
            // Match the enclosing-radius convention used by the support planner.
            // Comparing world scales avoids applying an authored Transform scale twice.
            var matrix = bone.localToWorldMatrix * Matrix4x4.Scale(adjustment);
            float adjusted = Mathf.Max(matrix.MultiplyVector(Vector3.right).magnitude,
                matrix.MultiplyVector(Vector3.up).magnitude, matrix.MultiplyVector(Vector3.forward).magnitude);
            return adjusted / SoftDeformRigGeometry.MaximumScale(bone);
        }

        internal static void Schedule(BuildContext context, SoftDeformPBSetup setup)
        {
            context.GetState<BuildState>().Entries.Add(new Entry
            {
                Left = setup.leftBreast, Right = setup.rightBreast,
                LeftPB = SoftDeformPBGeneratePass.FindExistingPhysBone(context.AvatarRootObject.transform, setup, setup.leftBreast),
                RightPB = SoftDeformPBGeneratePass.FindExistingPhysBone(context.AvatarRootObject.transform, setup, setup.rightBreast),
                LeftScale = Adjustment(setup.leftBreast), RightScale = Adjustment(setup.rightBreast),
                Settings = setup
            });
        }

        protected override void Execute(BuildContext context)
        {
            foreach (var entry in context.GetState<BuildState>().Entries)
            {
                Fit(context, entry.Left, entry.LeftPB, entry.LeftScale);
                Fit(context, entry.Right, entry.RightPB, entry.RightScale);
                var left = SoftDeformRigGeometry.Capture(entry.Left, entry.LeftPB);
                var right = SoftDeformRigGeometry.Capture(entry.Right, entry.RightPB);
                // The torso stays with the chest; the opposing surface follows attachment motion.
                var sides = context.GetState<SoftDeformBuildState>().Sides;
                left.Frame = sides.Single(s => s.Physical == entry.Left).OriginalParent;
                right.Frame = sides.Single(s => s.Physical == entry.Right).OriginalParent;
                SoftDeformCollisionRig.Create(context.AvatarRootObject, left, right, entry.Settings);
            }
        }

        private static void Fit(BuildContext context, Transform bone, VRCPhysBone pb, Vector3 adjustment)
        {
            if (bone == null || pb == null)
                throw new InvalidOperationException("[Soft Deform PB] A selected collision chain was removed during avatar processing.");
            if (adjustment == Vector3.one) return;
            pb.radius *= RadiusMultiplier(bone, adjustment);
            // Only the hand sensor follows visual sizing. The inward direction sensor
            // and its probe must stay in physical coordinates to preserve neutral values.
            foreach (var entry in context.GetState<SoftDeformParallelMotion.BuildState>().Entries)
            {
                if (entry.Physical != bone || !entry.CopyFullPose) continue;
                foreach (var receiver in entry.Reference.GetComponentsInChildren<VRCContactReceiver>(true))
                {
                    if (receiver.parameter != pb.parameter + "_OuterTouch") continue;
                    receiver.position = Vector3.Scale(receiver.position, adjustment);
                    receiver.radius *= RadiusMultiplier(entry.Reference, adjustment);
                }
            }
        }
    }
}
