using System;
using System.IO;
using System.Runtime.CompilerServices;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.LowLevel;
using Xunit;
using Y4NGZInteractions.InteractionAnimationApi;
using Y4NGZInteractions.InteractionAnimationApi.Authoring;
using Y4NGZInteractions.InteractionAnimationApi.Networking;
using Y4NGZInteractions.InteractionAnimationApi.Presenters;

namespace Y4NGZInteractions.Tests;

public sealed class NetworkSyncAndStabilityTests : IDisposable
{
    private readonly string assetRoot = Path.Combine(
        Path.GetTempPath(), "Y4NGZInteractions.StabilityTests", Guid.NewGuid().ToString("N"));
    private readonly PlayerControllerB player =
        (PlayerControllerB)RuntimeHelpers.GetUninitializedObject(typeof(PlayerControllerB));

    public NetworkSyncAndStabilityTests()
    {
        Directory.CreateDirectory(assetRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(assetRoot))
            Directory.Delete(assetRoot, true);
    }

    [Fact]
    public void InteractionSyncPacketRoundTripsAndRejectsCorruptData()
    {
        var original = new InteractionSyncPacket(
            InteractionSyncCommandKind.Start,
            targetPlayerClientId: 42UL,
            packId: "author.pack",
            interactionId: "wave",
            conflictPolicy: InteractionAnimationConflictPolicy.PreemptByPriority,
            priority: InteractionAnimationPriority.StationOrMovement,
            suspendWhenPreempted: true,
            stopReason: InteractionAnimationStopReason.Requested);

        byte[] bytes = original.Serialize();
        Assert.True(InteractionSyncPacket.TryDeserialize(bytes, out InteractionSyncPacket decoded));
        Assert.Equal(original.Command, decoded.Command);
        Assert.Equal(original.TargetPlayerClientId, decoded.TargetPlayerClientId);
        Assert.Equal(original.PackId, decoded.PackId);
        Assert.Equal(original.InteractionId, decoded.InteractionId);
        Assert.Equal(original.ConflictPolicy, decoded.ConflictPolicy);
        Assert.Equal(original.Priority, decoded.Priority);
        Assert.Equal(original.SuspendWhenPreempted, decoded.SuspendWhenPreempted);

        // Corrupt version byte fails cleanly.
        bytes[0] = 99;
        Assert.False(InteractionSyncPacket.TryDeserialize(bytes, out _));
        Assert.False(InteractionSyncPacket.TryDeserialize(new byte[] { 1, 2 }, out _));
    }

    [Fact]
    public void NetworkSyncAuthorizationAllowsOwnerAndHostOnly()
    {
        Assert.True(LCInteractionNetworkSync.IsSenderAuthorized(senderClientId: 0UL, targetPlayerClientId: 3UL, serverClientId: 0UL));
        Assert.True(LCInteractionNetworkSync.IsSenderAuthorized(senderClientId: 3UL, targetPlayerClientId: 3UL, serverClientId: 0UL));
        Assert.False(LCInteractionNetworkSync.IsSenderAuthorized(senderClientId: 2UL, targetPlayerClientId: 3UL, serverClientId: 0UL));
    }

    [Fact]
    public void ExitPoseBlendPlayerLoopEnsureInstalledReinstallsAfterExternalReset()
    {
        PlayerLoopSystem simulatedLoop = new PlayerLoopSystem
        {
            subSystemList = new[]
            {
                new PlayerLoopSystem
                {
                    type = typeof(UnityEngine.PlayerLoop.PreLateUpdate),
                    subSystemList = Array.Empty<PlayerLoopSystem>()
                }
            }
        };

        Func<PlayerLoopSystem> prevRead = ExitPoseBlendPlayerLoop.ReadLoop;
        Action<PlayerLoopSystem> prevWrite = ExitPoseBlendPlayerLoop.WriteLoop;
        try
        {
            ExitPoseBlendPlayerLoop.ReadLoop = () => simulatedLoop;
            ExitPoseBlendPlayerLoop.WriteLoop = updated => simulatedLoop = updated;

            Assert.True(ExitPoseBlendPlayerLoop.Install());
            Assert.True(ExitPoseBlendPlayerLoop.Contains(
                simulatedLoop, typeof(ExitPoseBlendPlayerLoop.ExitPoseBlendBeforeAnimationPass)));

            // Simulate another mod replacing the PlayerLoop with default (evicting our system).
            simulatedLoop.subSystemList[0].subSystemList = Array.Empty<PlayerLoopSystem>();
            Assert.False(ExitPoseBlendPlayerLoop.Contains(
                simulatedLoop, typeof(ExitPoseBlendPlayerLoop.ExitPoseBlendBeforeAnimationPass)));

            // EnsureInstalled detects the eviction and restores our pre-pass system.
            Assert.True(ExitPoseBlendPlayerLoop.EnsureInstalled());
            Assert.True(ExitPoseBlendPlayerLoop.Contains(
                simulatedLoop, typeof(ExitPoseBlendPlayerLoop.ExitPoseBlendBeforeAnimationPass)));
        }
        finally
        {
            ExitPoseBlendPlayerLoop.Uninstall();
            ExitPoseBlendPlayerLoop.ReadLoop = prevRead;
            ExitPoseBlendPlayerLoop.WriteLoop = prevWrite;
        }
    }

    [Fact]
    public void SessionUsesDeltaTimeClockWhenNoCustomUtcClockInjected()
    {
        var manifest = new InteractionAnimationManifest
        {
            schemaVersion = 2,
            interactionId = "timed",
            durationSeconds = 0.5f
        };
        var context = new InteractionAnimationContext(
            InteractionAnimationHandle.NewHandle(),
            new InteractionAnimationRequest { Player = player, PackId = "p", InteractionId = "timed" },
            new InteractionAnimationDefinition
            {
                InteractionId = "timed",
                PresentationKind = InteractionAnimationPresentationKind.BodyWorld
            },
            manifest,
            assetRoot,
            null);
        var presenter = new FakeSessionPresenter();
        var session = new InteractionAnimationSession(context, presenter, utcNow: null, invalidationResolver: () => null);

        Assert.True(session.TryPreflight(out _));
        Assert.True(session.TryStart(out _));
        Assert.Null(session.Tick(0.25f));
        Assert.Null(session.Tick(0.20f));
        Assert.Equal(InteractionAnimationStopReason.NaturalEnd, session.Tick(0.10f));
    }

    [Fact]
    public void SessionForwardsPlaybackSpeedAndAbortsPreflightOnCleanup()
    {
        var presenter = new FakeSessionPresenter();
        var context = new InteractionAnimationContext(
            InteractionAnimationHandle.NewHandle(),
            new InteractionAnimationRequest { Player = player, PackId = "p", InteractionId = "x" },
            new InteractionAnimationDefinition
            {
                InteractionId = "x",
                PresentationKind = InteractionAnimationPresentationKind.DedicatedLocalViewmodel
            },
            new InteractionAnimationManifest { schemaVersion = 2, interactionId = "x" },
            assetRoot,
            null);
        var session = new InteractionAnimationSession(context, presenter, null, () => null);

        Assert.True(session.TryPreflight(out _));
        session.AbortPreflight();
        Assert.Equal(1, presenter.PreflightAborts);

        Assert.True(session.TryStart(out _));
        Assert.True(session.TrySetPlaybackSpeed(1.5f));
        Assert.Equal(1.5f, presenter.Speed, 3);
        Assert.False(session.TrySetPlaybackSpeed(-0.5f));
    }

    private sealed class FakeSessionPresenter : IInteractionPresenter, IInteractionPreflightCleanup, IInteractionPlaybackSpeedControl
    {
        public int PreflightAborts { get; private set; }
        public float Speed { get; private set; } = 1f;
        public InteractionAnimationStopReason? RequestedStopReason => null;
        public bool HasResourceOwnership { get; private set; }
        public bool TryPreflight(InteractionAnimationContext context, out string reason) { reason = string.Empty; return true; }
        public bool TryStart(InteractionAnimationContext context, out string reason) { reason = string.Empty; HasResourceOwnership = true; return true; }
        public void Tick(float deltaTime) { }
        public float BeginExit() => 0.1f;
        public void Stop(InteractionAnimationStopReason stopReason) => HasResourceOwnership = false;
        public bool TrySetAnimatorParameter(string parameterName, AnimatorControllerParameterType parameterType, float value) => true;
        public void AbortPreflight() => PreflightAborts++;
        public bool TrySetPlaybackSpeed(float speed)
        {
            if (float.IsNaN(speed) || float.IsInfinity(speed) || speed < 0f)
                return false;
            Speed = speed;
            return true;
        }
    }
}
