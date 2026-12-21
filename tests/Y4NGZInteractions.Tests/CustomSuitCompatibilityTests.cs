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
    public void ExternalModelSyncRunner_BeforeRenderHookPolicy_UnhooksWhenRunnerDestroyedOrStopped()
    {
        Assert.True(ExternalModelSyncRunner.ShouldHookBeforeRender(instanceAlive: true, isRunning: true, alreadyHooked: false));
        Assert.False(ExternalModelSyncRunner.ShouldHookBeforeRender(instanceAlive: false, isRunning: true, alreadyHooked: false));
        Assert.False(ExternalModelSyncRunner.ShouldHookBeforeRender(instanceAlive: true, isRunning: false, alreadyHooked: false));
        Assert.False(ExternalModelSyncRunner.ShouldHookBeforeRender(instanceAlive: true, isRunning: true, alreadyHooked: true));

        Assert.True(ExternalModelSyncRunner.ShouldUnhookBeforeRender(instanceAlive: false, isRunning: true, alreadyHooked: true));
        Assert.True(ExternalModelSyncRunner.ShouldUnhookBeforeRender(instanceAlive: true, isRunning: false, alreadyHooked: true));
        Assert.False(ExternalModelSyncRunner.ShouldUnhookBeforeRender(instanceAlive: true, isRunning: true, alreadyHooked: true));
        Assert.False(ExternalModelSyncRunner.ShouldUnhookBeforeRender(instanceAlive: false, isRunning: false, alreadyHooked: false));
    }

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

    [Fact]
    public void ComputeFirstPersonArmTargets_LockHandToVanilla_PreservesSideEnteringForearmOutsideCrosshair()
    {
        // Side-entering left arm (e.g. Extinguisher / Flamethrower FP hold): elbow is far outboard
        // (x = -0.36) and slightly below eye level (y = -0.12), completely clear of the crosshair.
        var vanillaHandCam = V(-0.08f, -0.10f, 0.52f);
        var sideElbowCam = V(-0.36f, -0.12f, 0.36f);

        var targets = CustomSuitKinematicsMath.ComputeFirstPersonArmTargets(
            vanillaHandCam,
            sideElbowCam,
            isLeftArm: true,
            customForearmLength: 0.32f,
            customUpperArmLength: 0.34f,
            lockHandToVanilla: true);

        Vector3 expectedDir = CustomSuitKinematicsMath.Normalize(
            CustomSuitKinematicsMath.Sub(sideElbowCam, vanillaHandCam));
        Vector3 actualDir = CustomSuitKinematicsMath.Normalize(
            CustomSuitKinematicsMath.Sub(targets.ElbowCamPos, targets.HandCamPos));

        // Forearm must stay horizontal/side-entering rather than plunging below ElbowCeilingY (-0.24).
        Assert.True(targets.ElbowCamPos.y > -0.16f);
        Assert.InRange(CustomSuitKinematicsMath.Dot(expectedDir, actualDir), 0.999f, 1.0001f);
    }

    [Fact]
    public void AimBoneSwingFromBase_PreservesAuthoredForearmTwistDespiteParentRoll()
    {
        // Forearm bone along +Y with an authored roll around its own axis; when the desired
        // direction already matches the authored forearm direction, AimBoneSwingFromBase returns
        // the exact authored twist without inheriting any parent-bone axial roll.
        var localAxis = V(0f, 1f, 0f);
        Quaternion authoredBaseRot = CustomSuitKinematicsMath.NormalizeQuaternion(
            Q(0.25f, 0.45f, -0.35f, 0.78f));
        Vector3 authoredDir = CustomSuitKinematicsMath.RotateVector(authoredBaseRot, localAxis);

        Quaternion result = CustomSuitKinematicsMath.AimBoneSwingFromBase(
            authoredBaseRot,
            localAxis,
            authoredDir);

        float dot = authoredBaseRot.x * result.x + authoredBaseRot.y * result.y +
                    authoredBaseRot.z * result.z + authoredBaseRot.w * result.w;
        Assert.InRange(System.Math.Abs(dot), 0.9999f, 1.0001f);
    }

    [Fact]
    public void ComputeDistalCurlLocalRotation_ScalesIntermediateFlexionAndClampsExtremeAngles()
    {
        var rest = Q(0f, 0f, 0f, 1f);
        // 60 deg curl around local Z -> 0.65x = 39 deg.
        float rad60 = 60f * (float)System.Math.PI / 180f;
        var inter60 = Q(0f, 0f, (float)System.Math.Sin(rad60 * 0.5f), (float)System.Math.Cos(rad60 * 0.5f));

        Quaternion curled = CustomSuitKinematicsMath.ComputeDistalCurlLocalRotation(inter60, rest);
        float curledAngleRad = 2f * (float)System.Math.Atan2(
            System.Math.Sqrt(curled.x * curled.x + curled.y * curled.y + curled.z * curled.z),
            curled.w);
        Assert.InRange(curledAngleRad, rad60 * 0.64f, rad60 * 0.66f);

        // Extreme (>126 deg) bind-mismatch angles safely preserve rest rotation.
        float rad150 = 150f * (float)System.Math.PI / 180f;
        var extreme = Q(0f, 0f, (float)System.Math.Sin(rad150 * 0.5f), (float)System.Math.Cos(rad150 * 0.5f));
        Quaternion safe = CustomSuitKinematicsMath.ComputeDistalCurlLocalRotation(extreme, rest);
        Assert.InRange(System.Math.Abs(safe.w), 0.9999f, 1.0001f);
    }

    [Theory]
    [InlineData(true, 0f, 0.28f, 0f, 0f, 0.26f, 0f, 1.06f)]   // Left arm, Blender/Mixamo +Y bone axis
    [InlineData(false, 0f, 0.28f, 0f, 0f, 0.26f, 0f, 1.06f)]  // Right arm, Blender/Mixamo +Y bone axis
    [InlineData(true, 0.29f, 0f, 0f, 0.25f, 0f, 0f, 0.94f)]   // Left arm, Unreal/Maya +X bone axis
    [InlineData(false, -0.29f, 0f, 0f, -0.25f, 0f, 0f, 0.94f)] // Right arm, mirrored -X bone axis
    public void SolveStabilizedFirstPersonArmPose_FadeOutSequence_KeepsForeArmAndHandLocalPositionsExact(
        bool isLeftArm,
        float bindLowerX,
        float bindLowerY,
        float bindLowerZ,
        float bindHandX,
        float bindHandY,
        float bindHandZ,
        float viewModelScale)
    {
        float side = isLeftArm ? -1f : 1f;
        Vector3 bindLowerLocal = V(bindLowerX, bindLowerY, bindLowerZ);
        Vector3 bindHandLocal = V(bindHandX, bindHandY, bindHandZ);

        // Construct an initial unstabilized sprint/idle viewmodel pose in front of camera at origin.
        Vector3 origShoulderPos = V(side * 0.17f, -0.18f, -0.05f);
        Quaternion origShoulderRot = CustomSuitKinematicsMath.NormalizeQuaternion(Q(0.05f, side * 0.08f, 0f, 0.995f));
        Vector3 origUpperPos = V(side * 0.20f, -0.20f, 0.02f);
        Quaternion origUpperRot = CustomSuitKinematicsMath.NormalizeQuaternion(Q(0.22f, side * -0.14f, side * 0.18f, 0.94f));
        Quaternion origLowerRot = CustomSuitKinematicsMath.NormalizeQuaternion(Q(-0.31f, side * 0.19f, side * -0.11f, 0.92f));
        Quaternion origHandRot = CustomSuitKinematicsMath.NormalizeQuaternion(Q(-0.18f, side * 0.24f, side * 0.09f, 0.95f));

        Vector3 origLowerPos = TransformPointUniform(origUpperPos, origUpperRot, viewModelScale, bindLowerLocal);
        Vector3 origHandPos = TransformPointUniform(origLowerPos, origLowerRot, viewModelScale, bindHandLocal);

        float upperLen = CustomSuitKinematicsMath.Distance(origUpperPos, origLowerPos);
        float forearmLen = CustomSuitKinematicsMath.Distance(origLowerPos, origHandPos);

        // Compute outboard stabilized camera-space targets (which push elbows outboard >= 0.16m
        // and retract upper arms behind camera to z <= -0.12m).
        Vector3 vanillaHandCam = V(side * 0.11f, -0.22f, 0.50f);
        Vector3 vanillaElbowCam = V(side * 0.05f, -0.08f, 0.20f);
        var targets = CustomSuitKinematicsMath.ComputeFirstPersonArmTargets(
            vanillaHandCam,
            vanillaElbowCam,
            isLeftArm,
            forearmLen,
            upperLen,
            lockHandToVanilla: true);

        Quaternion desiredUpperBaseRot = CustomSuitKinematicsMath.NormalizeQuaternion(Q(0.12f, side * -0.25f, side * 0.30f, 0.91f));
        Quaternion desiredLowerBaseRot = CustomSuitKinematicsMath.NormalizeQuaternion(Q(-0.42f, side * 0.15f, side * -0.22f, 0.87f));
        Quaternion desiredHandRot = CustomSuitKinematicsMath.NormalizeQuaternion(Q(-0.28f, side * 0.31f, side * 0.12f, 0.90f));

        float[] fadeWeights = { 1.0f, 0.5f, 0.1f, 0.0f };
        foreach (float w in fadeWeights)
        {
            var solved = CustomSuitKinematicsMath.SolveStabilizedFirstPersonArmPose(
                hasShoulder: true,
                origShoulderPos,
                origShoulderRot,
                origUpperPos,
                origUpperRot,
                origLowerPos,
                origLowerRot,
                origHandPos,
                origHandRot,
                desiredUpperBaseRot,
                desiredLowerBaseRot,
                desiredHandRot,
                targets.ShoulderCamPos,
                targets.UpperArmCamPos,
                targets.ElbowCamPos,
                targets.HandCamPos,
                w);

            // Forward kinematics when ForeArm and Hand keep their pristine bindLocalPosition:
            Vector3 fkLowerWorld = TransformPointUniform(solved.UpperWorldPos, solved.UpperWorldRot, viewModelScale, bindLowerLocal);
            Vector3 fkHandWorld = TransformPointUniform(fkLowerWorld, solved.LowerWorldRot, viewModelScale, bindHandLocal);

            // Inverse-transform back into parent local space to verify zero lateral/axial localPosition drift:
            Vector3 recoveredLowerLocal = InverseTransformPointUniform(solved.UpperWorldPos, solved.UpperWorldRot, viewModelScale, fkLowerWorld);
            Vector3 recoveredHandLocal = InverseTransformPointUniform(fkLowerWorld, solved.LowerWorldRot, viewModelScale, fkHandWorld);

            Assert.Equal(bindLowerLocal.x, recoveredLowerLocal.x, 4);
            Assert.Equal(bindLowerLocal.y, recoveredLowerLocal.y, 4);
            Assert.Equal(bindLowerLocal.z, recoveredLowerLocal.z, 4);
            Assert.Equal(bindHandLocal.x, recoveredHandLocal.x, 4);
            Assert.Equal(bindHandLocal.y, recoveredHandLocal.y, 4);
            Assert.Equal(bindHandLocal.z, recoveredHandLocal.z, 4);

            // Verify exact Hand world trajectory at every weight in the fade-out:
            Vector3 expectedBlendedHand = CustomSuitKinematicsMath.LerpVec3(origHandPos, targets.HandCamPos, w);
            Assert.InRange(CustomSuitKinematicsMath.Distance(fkHandWorld, expectedBlendedHand), 0f, 1e-4f);

            // Verify exact limb segment lengths never stretch or compress during partial blends:
            float clavicleLen = CustomSuitKinematicsMath.Distance(origShoulderPos, origUpperPos);
            Assert.InRange(CustomSuitKinematicsMath.Distance(solved.ShoulderWorldPos, solved.UpperWorldPos), clavicleLen - 1e-4f, clavicleLen + 1e-4f);
            Assert.InRange(CustomSuitKinematicsMath.Distance(solved.UpperWorldPos, fkLowerWorld), upperLen - 1e-4f, upperLen + 1e-4f);
            Assert.InRange(CustomSuitKinematicsMath.Distance(fkLowerWorld, fkHandWorld), forearmLen - 1e-4f, forearmLen + 1e-4f);
        }

        // At weight = 0, pose matches the unstabilized vanilla-synced arm pose with zero residual offset.
        var atZero = CustomSuitKinematicsMath.SolveStabilizedFirstPersonArmPose(
            hasShoulder: true,
            origShoulderPos,
            origShoulderRot,
            origUpperPos,
            origUpperRot,
            origLowerPos,
            origLowerRot,
            origHandPos,
            origHandRot,
            desiredUpperBaseRot,
            desiredLowerBaseRot,
            desiredHandRot,
            targets.ShoulderCamPos,
            targets.UpperArmCamPos,
            targets.ElbowCamPos,
            targets.HandCamPos,
            0f);

        Assert.InRange(CustomSuitKinematicsMath.Distance(atZero.UpperWorldPos, origUpperPos), 0f, 1e-6f);
        Assert.InRange(QuatAbsDot(atZero.UpperWorldRot, origUpperRot), 0.9999f, 1.0001f);
        Assert.InRange(QuatAbsDot(atZero.LowerWorldRot, origLowerRot), 0.9999f, 1.0001f);
        Assert.InRange(QuatAbsDot(atZero.HandWorldRot, origHandRot), 0.9999f, 1.0001f);
    }

    [Fact]
    public void LegacyDirectChildPositionWrite_CorruptsForeArmLocalPosition_WhereasKinematicSolverKeepsZeroDrift()
    {
        Vector3 bindLowerLocal = V(0f, 0.28f, 0f);
        Vector3 bindHandLocal = V(0f, 0.26f, 0f);
        Vector3 origUpperPos = V(-0.18f, -0.20f, 0.04f);
        Quaternion origUpperRot = CustomSuitKinematicsMath.NormalizeQuaternion(Q(0.32f, 0.28f, 0.34f, 0.84f));
        Vector3 origLowerPos = TransformPointUniform(origUpperPos, origUpperRot, 1f, bindLowerLocal);
        Quaternion origLowerRot = CustomSuitKinematicsMath.NormalizeQuaternion(Q(-0.25f, 0.22f, -0.18f, 0.92f));
        Vector3 origHandPos = TransformPointUniform(origLowerPos, origLowerRot, 1f, bindHandLocal);

        var targets = CustomSuitKinematicsMath.ComputeFirstPersonArmTargets(
            V(-0.05f, -0.24f, 0.48f),
            V(-0.36f, -0.06f, 0.24f),
            isLeftArm: true,
            customForearmLength: 0.26f,
            customUpperArmLength: 0.28f,
            lockHandToVanilla: true);

        const float exitBlendWeight = 0.5f;
        Vector3 blendedUpper = CustomSuitKinematicsMath.LerpVec3(origUpperPos, targets.UpperArmCamPos, exitBlendWeight);
        Vector3 blendedElbow = CustomSuitKinematicsMath.LerpVec3(origLowerPos, targets.ElbowCamPos, exitBlendWeight);
        Quaternion swungUpper = CustomSuitKinematicsMath.AimBoneSwingFromBase(
            origUpperRot,
            bindLowerLocal,
            CustomSuitKinematicsMath.Sub(blendedElbow, blendedUpper));
        Quaternion legacySlerpedUpper = CustomSuitKinematicsMath.SlerpQuat(origUpperRot, swungUpper, exitBlendWeight);

        // Writing world position blendedElbow under Slerp(origUpperRot, swungUpper, 0.5) corrupts localPosition laterally!
        Vector3 legacyCorruptedLocal = InverseTransformPointUniform(blendedUpper, legacySlerpedUpper, 1f, blendedElbow);
        float legacyLateralDrift = (float)System.Math.Sqrt(
            legacyCorruptedLocal.x * legacyCorruptedLocal.x + legacyCorruptedLocal.z * legacyCorruptedLocal.z);
        Assert.True(legacyLateralDrift > 0.05f);
        Assert.True(CustomSuitKinematicsMath.Distance(legacyCorruptedLocal, bindLowerLocal) > 0.05f);

        // Solver keeps ForeArm.localPosition == (0, 0.28, 0) with zero lateral X/Z offset:
        var solved = CustomSuitKinematicsMath.SolveStabilizedFirstPersonArmPose(
            hasShoulder: false,
            V(0f, 0f, 0f),
            Q(0f, 0f, 0f, 1f),
            origUpperPos,
            origUpperRot,
            origLowerPos,
            origLowerRot,
            origHandPos,
            origLowerRot,
            origUpperRot,
            origLowerRot,
            origLowerRot,
            targets.ShoulderCamPos,
            targets.UpperArmCamPos,
            targets.ElbowCamPos,
            targets.HandCamPos,
            exitBlendWeight);

        Vector3 cleanElbowWorld = TransformPointUniform(solved.UpperWorldPos, solved.UpperWorldRot, 1f, bindLowerLocal);
        Vector3 cleanLowerLocal = InverseTransformPointUniform(solved.UpperWorldPos, solved.UpperWorldRot, 1f, cleanElbowWorld);
        Assert.Equal(0f, cleanLowerLocal.x, 5);
        Assert.Equal(0.28f, cleanLowerLocal.y, 5);
        Assert.Equal(0f, cleanLowerLocal.z, 5);
    }

    [Fact]
    public void ShouldStabilizeFirstPersonArms_AndSessionUnregisterTeardown_CleanUpCleanly()
    {
        Assert.True(CustomSuitKinematicsMath.ShouldStabilizeFirstPersonArms(true, 1f));
        Assert.True(CustomSuitKinematicsMath.ShouldStabilizeFirstPersonArms(true, 0.5f));
        Assert.True(CustomSuitKinematicsMath.ShouldStabilizeFirstPersonArms(true, 0.1f));
        Assert.False(CustomSuitKinematicsMath.ShouldStabilizeFirstPersonArms(true, 0.001f));
        Assert.False(CustomSuitKinematicsMath.ShouldStabilizeFirstPersonArms(true, 0f));
        Assert.False(CustomSuitKinematicsMath.ShouldStabilizeFirstPersonArms(true, float.NaN));
        Assert.False(CustomSuitKinematicsMath.ShouldStabilizeFirstPersonArms(false, 1f));

        object owner = new object();
        try
        {
            ExternalPlayerModelBridge.RegisterOrUpdateSession(new ActiveCustomSuitSessionState
            {
                Owner = owner,
                FirstPersonArmsWeight = 1f
            });
            Assert.Equal(1, ExternalPlayerModelBridge.ActiveSessionCount);

            ExternalPlayerModelBridge.RegisterOrUpdateSession(new ActiveCustomSuitSessionState
            {
                Owner = owner,
                FirstPersonArmsWeight = 0f
            });
            Assert.Equal(1, ExternalPlayerModelBridge.ActiveSessionCount);

            ExternalPlayerModelBridge.UnregisterSession(owner);
            Assert.Equal(0, ExternalPlayerModelBridge.ActiveSessionCount);
        }
        finally
        {
            ExternalPlayerModelBridge.Shutdown();
        }
    }

    [Theory]
    [InlineData(0f, 1f, 0f, 128f)]
    [InlineData(1f, 0f, 0f, -140f)]
    [InlineData(-1f, 0f, 0f, 112f)]
    public void DistributeForearmTwist_SplitsAxialRoll55To45_AndPreservesExactHandWorldPose(
        float axisX,
        float axisY,
        float axisZ,
        float rollDegrees)
    {
        Vector3 localAxis = V(axisX, axisY, axisZ);
        Vector3 orthoAxis = System.Math.Abs(axisZ) < 0.9f ? V(0f, 0f, 1f) : V(0f, 1f, 0f);
        Vector3 bindHandLocal = CustomSuitKinematicsMath.Scale(localAxis, 0.23f);

        Quaternion forearmBind = AxisAngle(V(0.35f, 0.55f, -0.45f), 44f);
        Quaternion handBind = CustomSuitKinematicsMath.MultiplyQuat(
            forearmBind,
            AxisAngle(V(-0.2f, 0.4f, 0.85f), 18f));
        Quaternion handInForearmBind = CustomSuitKinematicsMath.MultiplyQuat(
            CustomSuitKinematicsMath.InverseQuaternion(forearmBind),
            handBind);

        Quaternion untwistedForearm = AxisAngle(V(-0.45f, 0.72f, 0.22f), 58f);
        Quaternion wristDelta = CustomSuitKinematicsMath.MultiplyQuat(
            AxisAngle(localAxis, rollDegrees),
            AxisAngle(orthoAxis, 28f));
        Quaternion targetHand = CustomSuitKinematicsMath.NormalizeQuaternion(
            CustomSuitKinematicsMath.MultiplyQuat(
                CustomSuitKinematicsMath.MultiplyQuat(untwistedForearm, wristDelta),
                handInForearmBind));

        Quaternion twistedForearm = CustomSuitKinematicsMath.DistributeForearmTwist(
            untwistedForearm,
            targetHand,
            handInForearmBind,
            localAxis);

        Quaternion forearmAddedLocal = CustomSuitKinematicsMath.MultiplyQuat(
            CustomSuitKinematicsMath.InverseQuaternion(untwistedForearm),
            twistedForearm);
        float forearmDeg = CustomSuitKinematicsMath.ExtractAxialTwistRadians(
            Q(0f, 0f, 0f, 1f),
            forearmAddedLocal,
            Q(0f, 0f, 0f, 1f),
            localAxis,
            out _) * 180f / (float)System.Math.PI;
        Assert.InRange(forearmDeg, rollDegrees * 0.55f - 0.05f, rollDegrees * 0.55f + 0.05f);

        float remainingWristDeg = CustomSuitKinematicsMath.ExtractAxialTwistRadians(
            twistedForearm,
            targetHand,
            handInForearmBind,
            localAxis,
            out _) * 180f / (float)System.Math.PI;
        Assert.InRange(remainingWristDeg, rollDegrees * 0.45f - 0.05f, rollDegrees * 0.45f + 0.05f);

        // Axial roll around localAxis never displaces the child Hand world position:
        Vector3 handBefore = TransformPointUniform(V(0.2f, 1.4f, 0.1f), untwistedForearm, 1f, bindHandLocal);
        Vector3 handAfter = TransformPointUniform(V(0.2f, 1.4f, 0.1f), twistedForearm, 1f, bindHandLocal);
        Assert.InRange(CustomSuitKinematicsMath.Distance(handBefore, handAfter), 0f, 1e-6f);
    }

    [Fact]
    public void SolveStabilizedFirstPersonArmPose_NaturalScaleShortArm_PreservesClavicleBindLengthWithoutStretch()
    {
        // Natural-scale custom avatar (clavicle = 0.145m, upper = 0.23m, forearm = 0.22m) reaching a
        // forward weapon grip at z = +0.52m while ComputeFirstPersonArmTargets clamps targetShoulderCam to z = -0.32m.
        Vector3 origShoulderPos = V(-0.04f, -0.22f, -0.08f);
        Vector3 origUpperPos = V(-0.185f, -0.22f, -0.08f); // clavicleLen = 0.145m
        Vector3 origLowerPos = V(-0.185f, -0.45f, -0.08f); // upperLen = 0.230m
        Vector3 origHandPos = V(-0.185f, -0.45f, 0.14f);   // forearmLen = 0.220m
        Quaternion id = Q(0f, 0f, 0f, 1f);

        var targets = CustomSuitKinematicsMath.ComputeFirstPersonArmTargets(
            V(-0.08f, -0.22f, 0.52f),
            V(-0.18f, -0.28f, 0.30f),
            isLeftArm: true,
            customForearmLength: 0.22f,
            customUpperArmLength: 0.23f,
            lockHandToVanilla: true);

        var solved = CustomSuitKinematicsMath.SolveStabilizedFirstPersonArmPose(
            hasShoulder: true,
            origShoulderPos,
            id,
            origUpperPos,
            id,
            origLowerPos,
            id,
            origHandPos,
            id,
            id,
            id,
            id,
            targets.ShoulderCamPos,
            targets.UpperArmCamPos,
            targets.ElbowCamPos,
            targets.HandCamPos,
            weight: 1f);

        // Clavicle distance stays strictly equal to 0.145m instead of stretching >0.40m back to z = -0.32m:
        Assert.InRange(
            CustomSuitKinematicsMath.Distance(solved.ShoulderWorldPos, solved.UpperWorldPos),
            0.1449f,
            0.1451f);
    }

    [Fact]
    public void CalibrateFirstPersonShoulderOffset_EliminatesAsymmetricSourceShoulderRestRoll()
    {
        Quaternion armsSpine003Rest = Q(-0.0455f, 0f, 0f, 0.9990f);
        Quaternion upperChestOffset = Q(-0.0114f, 0f, 0f, 0.9999f);
        Quaternion asymmetricSrcShoulderL = Q(0.0280f, -0.0841f, 0.6872f, 0.7210f);
        Quaternion raw3PShoulderOffset = Q(-0.0922f, 0.0004f, 0.0085f, 0.9957f);
        Quaternion authoredShoulderInUpperChestBind = CustomSuitKinematicsMath.NormalizeQuaternion(
            Q(-0.5208f, 0.4449f, 0.5573f, 0.4693f));

        Quaternion calibrated = CustomSuitKinematicsMath.CalibrateFirstPersonShoulderOffset(
            armsSpine003Rest,
            upperChestOffset,
            asymmetricSrcShoulderL,
            raw3PShoulderOffset,
            authoredShoulderInUpperChestBind);

        Quaternion posedUpperChest = CustomSuitKinematicsMath.MultiplyQuat(armsSpine003Rest, upperChestOffset);
        Quaternion posedShoulder = CustomSuitKinematicsMath.MultiplyQuat(asymmetricSrcShoulderL, calibrated);
        Quaternion posedLocalShoulder = CustomSuitKinematicsMath.MultiplyQuat(
            CustomSuitKinematicsMath.InverseQuaternion(posedUpperChest),
            posedShoulder);

        Assert.InRange(QuatAbsDot(posedLocalShoulder, authoredShoulderInUpperChestBind), 0.9999f, 1.0001f);
    }

    private static Quaternion AxisAngle(Vector3 axis, float degrees)
    {
        Vector3 n = CustomSuitKinematicsMath.Normalize(axis);
        float halfRad = degrees * (float)System.Math.PI / 360f;
        float s = (float)System.Math.Sin(halfRad);
        return CustomSuitKinematicsMath.NormalizeQuaternion(
            Q(n.x * s, n.y * s, n.z * s, (float)System.Math.Cos(halfRad)));
    }

    private static Vector3 TransformPointUniform(Vector3 parentPos, Quaternion parentRot, float uniformScale, Vector3 localPos)
    {
        Vector3 scaled = CustomSuitKinematicsMath.Scale(localPos, uniformScale);
        return CustomSuitKinematicsMath.Add(parentPos, CustomSuitKinematicsMath.RotateVector(parentRot, scaled));
    }

    private static Vector3 InverseTransformPointUniform(Vector3 parentPos, Quaternion parentRot, float uniformScale, Vector3 worldPos)
    {
        Vector3 delta = CustomSuitKinematicsMath.Sub(worldPos, parentPos);
        Vector3 unrotated = CustomSuitKinematicsMath.RotateVector(CustomSuitKinematicsMath.InverseQuaternion(parentRot), delta);
        return CustomSuitKinematicsMath.Scale(unrotated, 1f / uniformScale);
    }

    private static float QuatAbsDot(Quaternion a, Quaternion b) =>
        System.Math.Abs(a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w);
}
