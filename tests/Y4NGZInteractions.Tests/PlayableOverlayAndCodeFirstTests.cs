using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using GameNetcodeStuff;
using UnityEngine;
using Xunit;
using Y4NGZInteractions.InteractionAnimationApi;
using Y4NGZInteractions.InteractionAnimationApi.Presenters;

namespace Y4NGZInteractions.Tests;

public sealed class PlayableOverlayAndCodeFirstTests : IDisposable
{
    private readonly string assetRoot = Path.Combine(
        Path.GetTempPath(), "Y4NGZInteractions.OverlayTests", Guid.NewGuid().ToString("N"));
    private readonly PlayerControllerB player =
        (PlayerControllerB)RuntimeHelpers.GetUninitializedObject(typeof(PlayerControllerB));
    private InteractionAnimationCoordinator coordinator;

    public PlayableOverlayAndCodeFirstTests()
    {
        Directory.CreateDirectory(assetRoot);
    }

    public void Dispose()
    {
        LCInteractionAnimationAPI.Shutdown();
        coordinator?.Shutdown();
        if (Directory.Exists(assetRoot))
            Directory.Delete(assetRoot, true);
    }

    [Fact]
    public void PlayableOverlayCoreFadesInHoldsAndFadesOutAtNaturalEnd()
    {
        var core = new PlayableOverlayCore(
            layerCount: 2,
            naturalDurationSeconds: 1.0f,
            loop: false,
            fadeInSeconds: 0.2f,
            fadeOutSeconds: 0.2f,
            playbackSpeed: 1f,
            smoothFade: true);

        Assert.Equal(0f, core.SessionWeight);

        core.Step(0.1f);
        Assert.Equal(0.5f, core.SessionWeight, 3);

        core.Step(0.15f);
        Assert.Equal(1f, core.SessionWeight, 3);

        core.Step(0.65f); // elapsed 0.9s, remaining 0.1s -> halfway through 0.2s fadeout
        Assert.Equal(0.5f, core.SessionWeight, 3);
        Assert.False(core.IsFinished);

        core.Step(0.15f);
        Assert.True(core.IsFinished);
        Assert.Equal(0f, core.SessionWeight);
    }

    [Fact]
    public void PlayableOverlayCoreSupportsLoopingExplicitExitAndPerLayerControls()
    {
        var core = new PlayableOverlayCore(
            layerCount: 2,
            naturalDurationSeconds: 0f,
            loop: true,
            fadeInSeconds: 0f,
            fadeOutSeconds: 0.2f,
            playbackSpeed: 1f,
            smoothFade: false);

        Assert.Equal(1f, core.SessionWeight);
        Assert.True(core.TrySetLayerWeight(1, 0.5f));
        Assert.Equal(0.5f, core.GetEffectiveLayerWeight(1), 3);
        Assert.False(core.TrySetLayerWeight(2, 0.5f));

        Assert.True(core.TrySetClipTime(0, 0.42f));
        Assert.True(core.TryGetManualClipTime(0, out float t));
        Assert.Equal(0.42f, t, 3);

        Assert.True(core.TrySetPlaybackSpeed(2f));
        Assert.False(core.TrySetPlaybackSpeed(-1f));
        Assert.False(core.TrySetPlaybackSpeed(float.NaN));

        core.Step(10f);
        Assert.False(core.IsFinished);

        float exitSec = core.BeginExit();
        Assert.Equal(0.2f, exitSec, 3);
        core.Step(0.1f);
        Assert.Equal(0.5f, core.SessionWeight, 3);
        Assert.Equal(0.25f, core.GetEffectiveLayerWeight(1), 3);

        core.Step(0.15f);
        Assert.True(core.IsFinished);
    }

    [Fact]
    public void BodyMaskPrefixesMatchExpectedLethalCompanyBones()
    {
        string[] upperAndFp = PlayableOverlayPresenter.ResolveMaskPrefixes(
            InteractionBodyMask.UpperBodyAndFirstPersonArms, null);
        Assert.True(PlayableOverlayPresenter.MatchesAnyPrefix("spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper", upperAndFp));
        Assert.True(PlayableOverlayPresenter.MatchesAnyPrefix("ScavengerModelArmsOnly/metarig/spine.003/shoulder.R", upperAndFp));
        Assert.False(PlayableOverlayPresenter.MatchesAnyPrefix("spine/thigh.L/shin.L", upperAndFp));

        string[] rightArm = PlayableOverlayPresenter.ResolveMaskPrefixes(InteractionBodyMask.RightArmOnly, null);
        Assert.True(PlayableOverlayPresenter.MatchesAnyPrefix("spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper/hand.R", rightArm));
        Assert.False(PlayableOverlayPresenter.MatchesAnyPrefix("spine/spine.001/spine.002/spine.003/shoulder.L/arm.L_upper", rightArm));
    }

    [Fact]
    public void DedicatedLocalViewmodelAndPlayableOverlayCoexistOnLocalPlayer()
    {
        var presenters = new Queue<IInteractionPresenter>(new IInteractionPresenter[]
        {
            new StubPresenter(),
            new StubPresenter()
        });
        coordinator = new InteractionAnimationCoordinator(
            null,
            _ => presenters.Dequeue(),
            () => player,
            (PlayerControllerB _, InteractionAnimationPresentationKind _, InteractionAnimationHandle[] _, out string reason) =>
            {
                reason = string.Empty;
                return true;
            },
            (context, presenter) => new InteractionAnimationSession(context, presenter, null, () => null));
        LCInteractionAnimationAPI.Initialize(coordinator);

        // Register a JSON DedicatedLocalViewmodel pack AND a code-first PlayableOverlay pack.
        Assert.True(coordinator.TryRegisterInteractionPack(new InteractionAnimationPackDefinition
        {
            PackId = "vm.pack",
            Version = "1.0.0",
            AssetRootPath = assetRoot,
            Interactions = new[]
            {
                new InteractionAnimationDefinition
                {
                    InteractionId = "fp",
                    PresentationKind = InteractionAnimationPresentationKind.DedicatedLocalViewmodel,
                    ManifestJson = "{\"schemaVersion\":2,\"interactionId\":\"fp\",\"durationSeconds\":0," +
                                   "\"localViewmodel\":{\"bundleFileName\":\"vm.bundle\",\"prefabAssetName\":\"VM\"," +
                                   "\"controllerAssetName\":\"Ctrl\",\"cameraAnchorPath\":\"Anchor\"}}"
                }
            }
        }, out string vmRegErr), vmRegErr);

        var fakeClip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        RuntimeInteractionPackDefinition runtimePack = new RuntimeInteractionPackBuilder("overlay.pack", "1.0.0")
            .AddOverlayClip("world_pose", fakeClip, opts =>
            {
                opts.Mask = InteractionBodyMask.UpperBody;
                opts.Loop = true;
            })
            .Build();
        Assert.True(coordinator.TryRegisterRuntimePack(runtimePack, out string rtRegErr), rtRegErr);

        Assert.True(coordinator.TryStartInteraction(new InteractionAnimationRequest
        {
            Player = player,
            PackId = "vm.pack",
            InteractionId = "fp",
            ConflictPolicy = InteractionAnimationConflictPolicy.RejectIfBusy
        }, out InteractionAnimationHandle vmHandle, out string vmStartErr), vmStartErr);

        // PlayableOverlay starts concurrently on the SAME local player with RejectIfBusy!
        Assert.True(coordinator.TryStartInteraction(new InteractionAnimationRequest
        {
            Player = player,
            PackId = "overlay.pack",
            InteractionId = "world_pose",
            ConflictPolicy = InteractionAnimationConflictPolicy.RejectIfBusy
        }, out InteractionAnimationHandle overlayHandle, out string ovStartErr), ovStartErr);

        Assert.True(coordinator.IsInteractionActive(vmHandle));
        Assert.True(coordinator.IsInteractionActive(overlayHandle));
    }

    [Fact]
    public void TryPlayClipAndRuntimePackValidationRejectInvalidInputs()
    {
        coordinator = new InteractionAnimationCoordinator(
            null,
            _ => new StubPresenter(),
            () => player,
            (PlayerControllerB _, InteractionAnimationPresentationKind _, InteractionAnimationHandle[] _, out string reason) =>
            {
                reason = string.Empty;
                return true;
            },
            (context, presenter) => new InteractionAnimationSession(context, presenter, null, () => null));

        Assert.False(coordinator.TryRegisterRuntimePack(null, out string r1));
        Assert.Equal("pack_null", r1);

        Assert.False(coordinator.TryRegisterRuntimePack(
            new RuntimeInteractionPackBuilder("", "1.0.0").Build(), out string r2));
        Assert.Equal("pack_id_empty", r2);

        Assert.False(coordinator.TryPlayClip(player, new PlayClipOptions(), out _, out string r3));
        Assert.Equal("playable_overlay.clips_missing", r3);

        var fakeClip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        Assert.True(coordinator.TryPlayClip(
            player,
            new PlayClipOptions { Clip = fakeClip, Loop = true },
            out InteractionAnimationHandle handle,
            out string r4), r4);
        Assert.True(coordinator.IsInteractionActive(handle));
    }

    private sealed class StubPresenter : IInteractionPresenter
    {
        public InteractionAnimationStopReason? RequestedStopReason => null;
        public bool HasResourceOwnership { get; private set; }
        public bool TryPreflight(InteractionAnimationContext context, out string reason) { reason = string.Empty; return true; }
        public bool TryStart(InteractionAnimationContext context, out string reason) { reason = string.Empty; HasResourceOwnership = true; return true; }
        public void Tick(float deltaTime) { }
        public float BeginExit() => 0f;
        public void Stop(InteractionAnimationStopReason stopReason) => HasResourceOwnership = false;
        public bool TrySetAnimatorParameter(string parameterName, AnimatorControllerParameterType parameterType, float value) => true;
    }
}
