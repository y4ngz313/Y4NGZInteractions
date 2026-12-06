using System;
using UnityEngine;

namespace Y4NGZInteractions.InteractionAnimationApi.Presenters
{
    /// <summary>
    /// Pure, engine-independent kinematic math for adapting custom 3D player models to interaction
    /// rigs: camera-space first-person arm sightline clearance, swing-preserving bone aiming that
    /// is agnostic to FBX bone-roll conventions, proportional world-space prop placement, and
    /// analytical two-bone IK for off-hand weapon/gadget grips. Uses only managed struct fields
    /// and <see cref="Math"/> so every method executes identically in Unity and headless .NET tests
    /// without crossing native icalls.
    /// </summary>
    internal static class CustomSuitKinematicsMath
    {
        internal const float NearSightlineMinZ = -0.15f;
        internal const float NearSightlineMaxZ = 0.65f;
        internal const float HandSightlineCeilingY = -0.235f;
        internal const float ElbowCeilingY = -0.24f;
        internal const float OutboardElbowCeilingY = -0.02f;
        internal const float ElbowMinLateralX = 0.16f;
        internal const float OutboardElbowLateralX = 0.24f;
        internal const float RetractedUpperArmMaxZ = -0.12f;
        internal const float RetractedUpperArmMaxY = -0.24f;
        internal const float DistalFingerCurlRatio = 0.65f;
        internal const float DistalFingerMaxCurlRadians = 0.96f; // ~55 deg safety cap

        internal const float TwoHandedFullEngageMeters = 0.54f;
        internal const float TwoHandedDisengageMeters = 0.80f;
        internal const float MaxIkStretchFraction = 0.995f;
        private const float DirectionEpsilonSqr = 1e-8f;

        internal readonly struct FirstPersonArmTargets
        {
            internal FirstPersonArmTargets(
                Vector3 shoulderCamPos,
                Vector3 upperArmCamPos,
                Vector3 elbowCamPos,
                Vector3 handCamPos)
            {
                ShoulderCamPos = shoulderCamPos;
                UpperArmCamPos = upperArmCamPos;
                ElbowCamPos = elbowCamPos;
                HandCamPos = handCamPos;
            }

            internal Vector3 ShoulderCamPos { get; }
            internal Vector3 UpperArmCamPos { get; }
            internal Vector3 ElbowCamPos { get; }
            internal Vector3 HandCamPos { get; }
        }

        internal static FirstPersonArmTargets ComputeFirstPersonArmTargets(
            Vector3 vanillaHandCamPos,
            Vector3 vanillaElbowCamPos,
            bool isLeftArm,
            float customForearmLength,
            float customUpperArmLength,
            bool lockHandToVanilla = false)
        {
            float side = isLeftArm ? -1f : 1f;
            float forearmLen = customForearmLength > 0.05f ? customForearmLength : 0.05f;
            float upperLen = customUpperArmLength > 0.05f ? customUpperArmLength : 0.05f;

            Vector3 adjustedHand = vanillaHandCamPos;
            if (!lockHandToVanilla &&
                adjustedHand.z > 0.05f && adjustedHand.z < NearSightlineMaxZ &&
                Math.Abs(adjustedHand.x) < 0.14f && adjustedHand.y > HandSightlineCeilingY)
            {
                adjustedHand.y = HandSightlineCeilingY;
                if (Math.Abs(adjustedHand.x) < 0.06f)
                    adjustedHand.x = side * 0.06f;
            }

            Vector3 handToElbow = Sub(vanillaElbowCamPos, vanillaHandCamPos);
            Vector3 forearmDir = LengthSqr(handToElbow) > DirectionEpsilonSqr
                ? Normalize(handToElbow)
                : Normalize(Vec3(side * 0.42f, -0.35f, -0.84f));

            Vector3 elbow = Add(adjustedHand, Scale(forearmDir, forearmLen));

            if (elbow.z > NearSightlineMinZ && elbow.z < NearSightlineMaxZ)
            {
                bool clamped = false;
                float absElbowX = Math.Abs(elbow.x);
                float effectiveElbowCeilingY = ElbowCeilingY;
                if (lockHandToVanilla && absElbowX > ElbowMinLateralX)
                {
                    float t = Clamp(
                        (absElbowX - ElbowMinLateralX) / (OutboardElbowLateralX - ElbowMinLateralX),
                        0f,
                        1f);
                    effectiveElbowCeilingY = ElbowCeilingY + (OutboardElbowCeilingY - ElbowCeilingY) * t;
                }

                if (elbow.y > effectiveElbowCeilingY)
                {
                    elbow.y = effectiveElbowCeilingY;
                    clamped = true;
                }

                if (elbow.z < 0.28f && Math.Abs(elbow.x) < ElbowMinLateralX)
                {
                    elbow.x = side * ElbowMinLateralX;
                    clamped = true;
                }

                if (clamped)
                {
                    Vector3 adjustedDir = Sub(elbow, adjustedHand);
                    if (LengthSqr(adjustedDir) > DirectionEpsilonSqr)
                    {
                        elbow = Add(adjustedHand, Scale(Normalize(adjustedDir), forearmLen));
                        if (elbow.z > NearSightlineMinZ && elbow.z < NearSightlineMaxZ && elbow.y > effectiveElbowCeilingY)
                            elbow.y = effectiveElbowCeilingY;
                    }
                }
            }

            Vector3 retractedAnchor = Vec3(side * 0.26f, -0.28f, -0.32f);
            Vector3 elbowToShoulderDir = Sub(retractedAnchor, elbow);
            if (LengthSqr(elbowToShoulderDir) <= DirectionEpsilonSqr)
                elbowToShoulderDir = Vec3(side * 0.2f, -0.3f, -0.9f);

            Vector3 upperArm = Add(elbow, Scale(Normalize(elbowToShoulderDir), upperLen));
            if (upperArm.z > RetractedUpperArmMaxZ)
                upperArm.z = RetractedUpperArmMaxZ;
            if (upperArm.y > RetractedUpperArmMaxY)
                upperArm.y = RetractedUpperArmMaxY;

            float shoulderZ = upperArm.z - 0.14f;
            if (shoulderZ > -0.32f)
                shoulderZ = -0.32f;

            Vector3 shoulder = Vec3(
                upperArm.x + side * 0.04f,
                upperArm.y - 0.04f,
                shoulderZ);

            return new FirstPersonArmTargets(shoulder, upperArm, elbow, adjustedHand);
        }

        internal static Quaternion AimBoneSwing(
            Quaternion currentWorldRotation,
            Vector3 currentChildVectorWorld,
            Vector3 desiredDirWorld)
        {
            if (LengthSqr(currentChildVectorWorld) <= DirectionEpsilonSqr ||
                LengthSqr(desiredDirWorld) <= DirectionEpsilonSqr)
            {
                return currentWorldRotation;
            }

            Vector3 from = Normalize(currentChildVectorWorld);
            Vector3 to = Normalize(desiredDirWorld);
            float dot = Clamp(Dot(from, to), -1f, 1f);
            if (dot >= 0.999999f)
                return currentWorldRotation;

            Quaternion swing;
            if (dot <= -0.9999f)
            {
                Vector3 ortho = Cross(from, Vec3(0f, 1f, 0f));
                if (LengthSqr(ortho) <= 1e-6f)
                    ortho = Cross(from, Vec3(1f, 0f, 0f));
                ortho = Normalize(ortho);
                swing = Quat(ortho.x, ortho.y, ortho.z, 0f);
            }
            else
            {
                Vector3 cross = Cross(from, to);
                float s = (float)Math.Sqrt((1.0 + dot) * 2.0);
                float invS = 1f / s;
                swing = NormalizeQuaternion(Quat(
                    cross.x * invS,
                    cross.y * invS,
                    cross.z * invS,
                    s * 0.5f));
            }

            return NormalizeQuaternion(MultiplyQuat(swing, currentWorldRotation));
        }

        /// <summary>
        /// Aims a bone from an explicit twist-preserving <paramref name="baseWorldRotation"/>
        /// (such as the vanilla forearm rotation multiplied by the avatar's bind offset) so a
        /// parent bone's swing never injects spurious axial twist into the child wrist.
        /// </summary>
        internal static Quaternion AimBoneSwingFromBase(
            Quaternion baseWorldRotation,
            Vector3 localChildAxis,
            Vector3 desiredDirWorld)
        {
            if (LengthSqr(localChildAxis) <= DirectionEpsilonSqr ||
                LengthSqr(desiredDirWorld) <= DirectionEpsilonSqr)
            {
                return baseWorldRotation;
            }

            Vector3 baseChildDirWorld = RotateVector(baseWorldRotation, localChildAxis);
            return AimBoneSwing(baseWorldRotation, baseChildDirWorld, desiredDirWorld);
        }

        /// <summary>
        /// Propagates a fraction of an intermediate phalanx's local curl onto a child distal
        /// phalanx (for 30-finger Humanoid avatars whose distal tips are unmapped on LC's 20-finger
        /// metarig), preserving <paramref name="distalRestLocal"/> and clamping angle safely.
        /// </summary>
        internal static Quaternion ComputeDistalCurlLocalRotation(
            Quaternion intermediateLocalRotation,
            Quaternion distalRestLocal,
            float ratio = DistalFingerCurlRatio)
        {
            Quaternion inter = NormalizeQuaternion(intermediateLocalRotation);
            if (inter.w < 0f)
                inter = Quat(-inter.x, -inter.y, -inter.z, -inter.w);

            float sinHalf = (float)Math.Sqrt(inter.x * inter.x + inter.y * inter.y + inter.z * inter.z);
            float fullAngle = 2f * (float)Math.Atan2(sinHalf, inter.w);
            if (sinHalf <= 1e-6f || fullAngle <= 1e-4f || fullAngle > 2.2f)
                return NormalizeQuaternion(distalRestLocal);

            float scaledAngle = Clamp(fullAngle * Clamp(ratio, 0f, 1f), 0f, DistalFingerMaxCurlRadians);
            float half = scaledAngle * 0.5f;
            float s = (float)Math.Sin(half) / sinHalf;
            Quaternion delta = Quat(inter.x * s, inter.y * s, inter.z * s, (float)Math.Cos(half));
            return NormalizeQuaternion(MultiplyQuat(distalRestLocal, delta));
        }

        internal static void ComputeProportionalPropPose(
            Vector3 customAttachBoneWorldPos,
            Quaternion vanillaAttachBoneWorldRot,
            Vector3 localPosition,
            Vector3 localRotationQuatEulerOrOffset,
            Quaternion localRotation,
            Vector3 baseLocalScale,
            float avatarScaleMultiplier,
            out Vector3 worldPosition,
            out Quaternion worldRotation,
            out Vector3 worldScale)
        {
            float mult = avatarScaleMultiplier > 0.01f ? avatarScaleMultiplier : 1f;
            Vector3 scaledLocal = Scale(localPosition, mult);
            worldPosition = Add(customAttachBoneWorldPos, RotateVector(vanillaAttachBoneWorldRot, scaledLocal));
            worldRotation = NormalizeQuaternion(MultiplyQuat(vanillaAttachBoneWorldRot, localRotation));
            worldScale = Scale(baseLocalScale, mult);
        }

        internal static float ComputeOffHandIkWeight(
            float offHandDistanceToPropMeters,
            float sessionWeight)
        {
            float clampedSession = Clamp(sessionWeight, 0f, 1f);
            if (clampedSession <= 0f || float.IsNaN(offHandDistanceToPropMeters) || offHandDistanceToPropMeters >= TwoHandedDisengageMeters)
                return 0f;
            if (offHandDistanceToPropMeters <= TwoHandedFullEngageMeters)
                return clampedSession;

            float t = 1f - (offHandDistanceToPropMeters - TwoHandedFullEngageMeters) /
                (TwoHandedDisengageMeters - TwoHandedFullEngageMeters);
            t = Clamp(t, 0f, 1f);
            float smooth = t * t * (3f - 2f * t);
            return clampedSession * smooth;
        }

        internal static bool SolveTwoBoneIkPositions(
            Vector3 rootPos,
            Vector3 midPos,
            Vector3 tipPos,
            Vector3 targetPos,
            Vector3 bendHintDir,
            out Vector3 solvedMidPos,
            out Vector3 solvedTipPos)
        {
            solvedMidPos = midPos;
            solvedTipPos = tipPos;

            float len1 = Distance(rootPos, midPos);
            float len2 = Distance(midPos, tipPos);
            if (len1 <= 1e-4f || len2 <= 1e-4f)
                return false;

            Vector3 toTarget = Sub(targetPos, rootPos);
            float rawDist = Length(toTarget);
            if (rawDist <= 1e-5f)
                return false;

            Vector3 dir = Scale(toTarget, 1f / rawDist);
            float minReach = Math.Abs(len1 - len2) + 0.005f;
            float maxReach = (len1 + len2) * MaxIkStretchFraction;
            if (minReach > maxReach)
                minReach = maxReach;

            float clampedDist = Clamp(rawDist, minReach, maxReach);
            float cosAngle = Clamp(
                (len1 * len1 + clampedDist * clampedDist - len2 * len2) / (2f * len1 * clampedDist),
                -1f,
                1f);
            float sinAngle = (float)Math.Sqrt(Math.Max(0f, 1f - cosAngle * cosAngle));

            Vector3 hint = bendHintDir;
            if (LengthSqr(hint) <= DirectionEpsilonSqr)
            {
                Vector3 rootToMid = Sub(midPos, rootPos);
                hint = Sub(rootToMid, Scale(dir, Dot(rootToMid, dir)));
            }

            Vector3 perp = Sub(hint, Scale(dir, Dot(hint, dir)));
            if (LengthSqr(perp) <= DirectionEpsilonSqr)
            {
                perp = Cross(dir, Vec3(0f, 1f, 0f));
                if (LengthSqr(perp) <= DirectionEpsilonSqr)
                    perp = Cross(dir, Vec3(1f, 0f, 0f));
            }
            perp = Normalize(perp);

            Vector3 elbowOffset = Scale(Add(Scale(dir, cosAngle), Scale(perp, sinAngle)), len1);
            solvedMidPos = Add(rootPos, elbowOffset);
            solvedTipPos = Add(rootPos, Scale(dir, clampedDist));
            return true;
        }

        internal static Vector3 Vec3(float x, float y, float z)
        {
            Vector3 v = default;
            v.x = x;
            v.y = y;
            v.z = z;
            return v;
        }

        internal static Quaternion Quat(float x, float y, float z, float w)
        {
            Quaternion q = default;
            q.x = x;
            q.y = y;
            q.z = z;
            q.w = w;
            return q;
        }

        internal static Vector3 Add(Vector3 a, Vector3 b) => Vec3(a.x + b.x, a.y + b.y, a.z + b.z);
        internal static Vector3 Sub(Vector3 a, Vector3 b) => Vec3(a.x - b.x, a.y - b.y, a.z - b.z);
        internal static Vector3 Scale(Vector3 v, float s) => Vec3(v.x * s, v.y * s, v.z * s);
        internal static float Dot(Vector3 a, Vector3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
        internal static Vector3 Cross(Vector3 a, Vector3 b) => Vec3(
            a.y * b.z - a.z * b.y,
            a.z * b.x - a.x * b.z,
            a.x * b.y - a.y * b.x);
        internal static float LengthSqr(Vector3 v) => v.x * v.x + v.y * v.y + v.z * v.z;
        internal static float Length(Vector3 v) => (float)Math.Sqrt(LengthSqr(v));
        internal static float Distance(Vector3 a, Vector3 b) => Length(Sub(a, b));

        internal static Vector3 Normalize(Vector3 v)
        {
            float len = Length(v);
            return len > 1e-9f ? Scale(v, 1f / len) : Vec3(0f, 0f, 0f);
        }

        internal static float Clamp(float value, float min, float max)
        {
            if (value < min)
                return min;
            if (value > max)
                return max;
            return value;
        }

        internal static Quaternion MultiplyQuat(Quaternion lhs, Quaternion rhs) => Quat(
            lhs.w * rhs.x + lhs.x * rhs.w + lhs.y * rhs.z - lhs.z * rhs.y,
            lhs.w * rhs.y + lhs.y * rhs.w + lhs.z * rhs.x - lhs.x * rhs.z,
            lhs.w * rhs.z + lhs.z * rhs.w + lhs.x * rhs.y - lhs.y * rhs.x,
            lhs.w * rhs.w - lhs.x * rhs.x - lhs.y * rhs.y - lhs.z * rhs.z);

        internal static Vector3 RotateVector(Quaternion q, Vector3 v)
        {
            Vector3 u = Vec3(q.x, q.y, q.z);
            Vector3 t = Scale(Cross(u, v), 2f);
            return Add(v, Add(Scale(t, q.w), Cross(u, t)));
        }

        internal static Quaternion NormalizeQuaternion(Quaternion q)
        {
            float magSqr = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (magSqr <= 1e-12f)
                return Quat(0f, 0f, 0f, 1f);
            float inv = 1f / (float)Math.Sqrt(magSqr);
            return Quat(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
        }
    }
}
