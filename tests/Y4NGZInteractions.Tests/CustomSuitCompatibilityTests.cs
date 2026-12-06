using UnityEngine;
using Xunit;
using Y4NGZInteractions.InteractionAnimationApi;
using Y4NGZInteractions.InteractionAnimationApi.Presenters;

namespace Y4NGZInteractions.Tests;

public sealed class CustomSuitCompatibilityTests
{
    private static Vector3 V(float x, float y, float z) => CustomSuitKinematicsMath.Vec3(x, y, z);
    private static Quaternion Q(float x, float y, float z, float w) => CustomSuitKinematicsMath.Quat(x, y, z, w);

    [Fact]
    public void CustomSuitSettings_DefaultsAreSafeAndTogglesRoundTrip()
    {
        CustomSuitSettings.Shutdown();
        Assert.True(CustomSuitSettings.EnableCompatibility);
        Assert.True(CustomSuitSettings.StabilizeFirstPersonArms);
        Assert.True(CustomSuitSettings.ProportionalThirdPersonProps);
        Assert.False(CustomSuitSettings.ScalePropsWithAvatar);
        Assert.True(CustomSuitSettings.RetargetDedicatedViewmodels);

        try
        {
            CustomSuitSettings.StabilizeFirstPersonArms = false;
            CustomSuitSettings.ScalePropsWithAvatar = true;
            Assert.False(CustomSuitSettings.StabilizeFirstPersonArms);
            Assert.True(CustomSuitSettings.ScalePropsWithAvatar);
        }
        finally
        {
            CustomSuitSettings.EnableCompatibility = true;
            CustomSuitSettings.StabilizeFirstPersonArms = true;
            CustomSuitSettings.ProportionalThirdPersonProps = true;
            CustomSuitSettings.ScalePropsWithAvatar = false;
            CustomSuitSettings.RetargetDedicatedViewmodels = true;
        }
    }

    [Fact]
    public void ComputeFirstPersonArmTargets_LocksHandAndRetractsShoulderBehindCamera()
    {
        var vanillaHandCam = V(-0.09f, -0.26f, 0.55f);
        var highElbowCam = V(-0.02f, -0.05f, 0.18f);

        var targets = CustomSuitKinematicsMath.ComputeFirstPersonArmTargets(
            vanillaHandCam,
            highElbowCam,
            isLeftArm: true,
            customForearmLength: 0.34f,
            customUpperArmLength: 0.36f);

        Assert.Equal(vanillaHandCam.x, targets.HandCamPos.x, 5);
        Assert.Equal(vanillaHandCam.y, targets.HandCamPos.y, 5);
        Assert.Equal(vanillaHandCam.z, targets.HandCamPos.z, 5);

        Assert.True(targets.ElbowCamPos.y <= CustomSuitKinematicsMath.ElbowCeilingY + 1e-4f);
        Assert.True(targets.UpperArmCamPos.z <= CustomSuitKinematicsMath.RetractedUpperArmMaxZ + 1e-4f);
        Assert.True(targets.UpperArmCamPos.y <= CustomSuitKinematicsMath.RetractedUpperArmMaxY + 1e-4f);
        Assert.True(targets.ShoulderCamPos.z < targets.UpperArmCamPos.z);
        Assert.True(targets.ShoulderCamPos.y < targets.UpperArmCamPos.y);

        // Verify high center-line grips (e.g. bulky animatronic bear paws on rifle handguards)
        // drop cleanly below HandSightlineCeilingY so the center crosshair stays unobstructed.
        var highCenterHandCam = V(-0.03f, -0.15f, 0.48f);
        var clearedTargets = CustomSuitKinematicsMath.ComputeFirstPersonArmTargets(
            highCenterHandCam,
            highElbowCam,
            isLeftArm: true,
            customForearmLength: 0.34f,
            customUpperArmLength: 0.36f);
        Assert.Equal(CustomSuitKinematicsMath.HandSightlineCeilingY, clearedTargets.HandCamPos.y, 5);
        Assert.True(clearedTargets.HandCamPos.x <= -0.06f + 1e-4f);
    }

    [Theory]
    [InlineData(1f, 0f, 0f)] // Maya +X bone axis
    [InlineData(0f, 1f, 0f)] // Blender +Y bone axis
    [InlineData(0f, 0f, 1f)] // +Z bone axis
    public void AimBoneSwing_AlignsArbitraryBoneAxisConventionToDesiredWorldDirection(
        float axisX,
        float axisY,
        float axisZ)
    {
        Quaternion initialRot = CustomSuitKinematicsMath.NormalizeQuaternion(
            Q(0.19f, -0.37f, 0.51f, 0.75f));
        var localBoneAxis = V(axisX, axisY, axisZ);
        Vector3 currentChildDirWorld = CustomSuitKinematicsMath.RotateVector(initialRot, localBoneAxis);
        Vector3 desiredWorldDir = CustomSuitKinematicsMath.Normalize(V(-0.3f, -0.4f, 0.86f));

        Quaternion swung = CustomSuitKinematicsMath.AimBoneSwing(
            initialRot,
            currentChildDirWorld,
            desiredWorldDir);

        Vector3 alignedAxisWorld = CustomSuitKinematicsMath.Normalize(
            CustomSuitKinematicsMath.RotateVector(swung, localBoneAxis));
        float dot = CustomSuitKinematicsMath.Dot(alignedAxisWorld, desiredWorldDir);
        Assert.InRange(dot, 0.9995f, 1.0001f);
    }

    [Fact]
    public void AimBoneSwing_HandlesAntiparallelAndZeroVectorsWithoutNaN()
    {
        var identity = Q(0f, 0f, 0f, 1f);
        var forward = V(0f, 0f, 1f);
        var back = V(0f, 0f, -1f);
        Quaternion same = CustomSuitKinematicsMath.AimBoneSwing(identity, V(0f, 0f, 0f), forward);
        Assert.Equal(identity.w, same.w, 5);

        Quaternion flipped = CustomSuitKinematicsMath.AimBoneSwing(identity, forward, back);
        Vector3 resultDir = CustomSuitKinematicsMath.RotateVector(flipped, forward);
        Assert.False(float.IsNaN(resultDir.x) || float.IsNaN(resultDir.y) || float.IsNaN(resultDir.z));
        Assert.InRange(CustomSuitKinematicsMath.Dot(CustomSuitKinematicsMath.Normalize(resultDir), back), 0.999f, 1.0001f);
    }

    [Fact]
    public void SolveTwoBoneIkPositions_PreservesSegmentLengthsAndReachesTarget()
    {
        var root = V(0f, 1.5f, 0f);
        var mid = V(0.30f, 1.5f, 0f);
        var tip = V(0.60f, 1.5f, 0f);
        var target = V(0.15f, 1.35f, 0.42f);

        bool solved = CustomSuitKinematicsMath.SolveTwoBoneIkPositions(
            root,
            mid,
            tip,
            target,
            V(0.5f, -0.5f, 0f),
            out Vector3 solvedMid,
            out Vector3 solvedTip);

        Assert.True(solved);
        Assert.InRange(CustomSuitKinematicsMath.Distance(root, solvedMid), 0.299f, 0.301f);
        Assert.InRange(CustomSuitKinematicsMath.Distance(solvedMid, solvedTip), 0.299f, 0.301f);
        Assert.InRange(CustomSuitKinematicsMath.Distance(solvedTip, target), 0f, 0.002f);
    }

    [Fact]
    public void SolveTwoBoneIkPositions_ClampsOutOfReachTargetsCleanlyWithoutStretching()
    {
        var root = V(0f, 0f, 0f);
        var mid = V(0f, -0.25f, 0f);
        var tip = V(0f, -0.50f, 0f);
        var farTarget = V(0f, 0f, 2.0f);

        bool solved = CustomSuitKinematicsMath.SolveTwoBoneIkPositions(
            root,
            mid,
            tip,
            farTarget,
            V(0f, -1f, 0f),
            out Vector3 solvedMid,
            out Vector3 solvedTip);

        Assert.True(solved);
        Assert.InRange(CustomSuitKinematicsMath.Distance(root, solvedMid), 0.249f, 0.251f);
        Assert.InRange(CustomSuitKinematicsMath.Distance(solvedMid, solvedTip), 0.249f, 0.251f);
        Assert.InRange(solvedTip.z, 0.49f, 0.50f);
    }

    [Fact]
    public void ComputeOffHandIkWeight_EngagesForTwoHandedGripsAndFadesForIdleOffHand()
    {
        Assert.Equal(1f, CustomSuitKinematicsMath.ComputeOffHandIkWeight(0.25f, 1f), 4);
        Assert.Equal(0.5f, CustomSuitKinematicsMath.ComputeOffHandIkWeight(0.25f, 0.5f), 4);
        Assert.Equal(0f, CustomSuitKinematicsMath.ComputeOffHandIkWeight(0.85f, 1f), 4);
        float mid = CustomSuitKinematicsMath.ComputeOffHandIkWeight(0.60f, 1f);
        Assert.InRange(mid, 0.1f, 0.9f);
    }

    [Fact]
    public void TryMapBoneNameToHumanBone_ResolvesCanonicalPathsAndItemHolders()
    {
        Assert.True(ExternalPlayerModelBridge.TryMapBoneNameToHumanBone(
            "spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R",
            out HumanBodyBones rightHand,
            out bool isLeft,
            out bool isRight));
        Assert.Equal(HumanBodyBones.RightHand, rightHand);
        Assert.False(isLeft);
        Assert.True(isRight);

        Assert.True(ExternalPlayerModelBridge.TryMapBoneNameToHumanBone(
            "hand.L",
            out HumanBodyBones leftHand,
            out bool isLeft2,
            out bool isRight2));
        Assert.Equal(HumanBodyBones.LeftHand, leftHand);
        Assert.True(isLeft2);
        Assert.False(isRight2);

        Assert.True(ExternalPlayerModelBridge.TryMapBoneNameToHumanBone(
            "ServerItemHolder",
            out HumanBodyBones holderBone,
            out _,
            out bool holderRight));
        Assert.Equal(HumanBodyBones.RightHand, holderBone);
        Assert.True(holderRight);
    }

    [Fact]
    public void ComputeFirstPersonArmTargets_LockHandToVanilla_KeepsExactPropGripWhileRetractingShoulder()
    {
        var raisedPropHandCam = V(-0.03f, -0.15f, 0.48f);
        var highElbowCam = V(-0.02f, -0.05f, 0.18f);

        var targets = CustomSuitKinematicsMath.ComputeFirstPersonArmTargets(
            raisedPropHandCam,
            highElbowCam,
            isLeftArm: true,
            customForearmLength: 0.34f,
            customUpperArmLength: 0.36f,
            lockHandToVanilla: true);

        Assert.Equal(raisedPropHandCam.x, targets.HandCamPos.x, 5);
        Assert.Equal(raisedPropHandCam.y, targets.HandCamPos.y, 5);
        Assert.Equal(raisedPropHandCam.z, targets.HandCamPos.z, 5);
        Assert.True(targets.ElbowCamPos.y <= CustomSuitKinematicsMath.ElbowCeilingY + 1e-4f);
        Assert.True(targets.UpperArmCamPos.z <= CustomSuitKinematicsMath.RetractedUpperArmMaxZ + 1e-4f);
        Assert.True(targets.ShoulderCamPos.z < targets.UpperArmCamPos.z);
    }

    [Fact]
    public void TryMapBoneNameToHumanBone_MapsAllTwentyMetarigFingerBonesAndBridgeHelpersGuardNull()
    {
        (string lc, HumanBodyBones expected)[] fingers =
        {
            ("finger1.L", HumanBodyBones.LeftThumbProximal),
            ("finger1.L.001", HumanBodyBones.LeftThumbDistal),
            ("finger2.L", HumanBodyBones.LeftIndexProximal),
            ("finger2.L.001", HumanBodyBones.LeftIndexIntermediate),
            ("finger3.L", HumanBodyBones.LeftMiddleProximal),
            ("finger3.L.001", HumanBodyBones.LeftMiddleIntermediate),
            ("finger4.L", HumanBodyBones.LeftRingProximal),
            ("finger4.L.001", HumanBodyBones.LeftRingIntermediate),
            ("finger5.L", HumanBodyBones.LeftLittleProximal),
            ("finger5.L.001", HumanBodyBones.LeftLittleIntermediate),
            ("finger1.R", HumanBodyBones.RightThumbProximal),
            ("finger1.R.001", HumanBodyBones.RightThumbDistal),
            ("finger2.R", HumanBodyBones.RightIndexProximal),
            ("finger2.R.001", HumanBodyBones.RightIndexIntermediate),
            ("finger3.R", HumanBodyBones.RightMiddleProximal),
            ("finger3.R.001", HumanBodyBones.RightMiddleIntermediate),
            ("finger4.R", HumanBodyBones.RightRingProximal),
            ("finger4.R.001", HumanBodyBones.RightRingIntermediate),
            ("finger5.R", HumanBodyBones.RightLittleProximal),
            ("finger5.R.001", HumanBodyBones.RightLittleIntermediate),
        };

        foreach (var (lc, expected) in fingers)
        {
            Assert.True(ExternalPlayerModelBridge.TryMapBoneNameToHumanBone(
                "spine/spine.001/spine.002/spine.003/shoulder.L/arm.L_upper/arm.L_lower/hand.L/" + lc,
                out HumanBodyBones actual,
                out _,
                out _));
            Assert.Equal(expected, actual);
        }

        Assert.False(ExternalPlayerModelBridge.SyncCustomViewModelFromVanillaArms(null));
        Assert.False(ExternalPlayerModelBridge.TrySyncExternalAvatar(null));
        Assert.Equal(4, ExternalPlayerModelBridge.ResolveFirstPersonPropLayer(null, 4));
    }
}
