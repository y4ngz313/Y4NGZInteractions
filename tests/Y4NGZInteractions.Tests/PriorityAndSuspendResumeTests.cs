using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using GameNetcodeStuff;
using UnityEngine;
using Xunit;
using Y4NGZInteractions.InteractionAnimationApi;
using Y4NGZInteractions.InteractionAnimationApi.Authoring;
using Y4NGZInteractions.InteractionAnimationApi.Presenters;

namespace Y4NGZInteractions.Tests;

public sealed class PriorityAndSuspendResumeTests : IDisposable
{
    private readonly string assetRoot = Path.Combine(
        Path.GetTempPath(), "Y4NGZInteractions.PriorityTests", Guid.NewGuid().ToString("N"));
    private readonly PlayerControllerB player =
        (PlayerControllerB)RuntimeHelpers.GetUninitializedObject(typeof(PlayerControllerB));
    private InteractionAnimationCoordinator coordinator;
    private VanillaPlayerStateSnapshot? currentVanillaState;

    public PriorityAndSuspendResumeTests()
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
    public void PreemptByPrioritySuspendsAndAutoResumesHeldItemAfterSettle()
    {
        var presenters = new Queue<FakePresenter>(new[]
        {
            new FakePresenter(),
            new FakePresenter()
        });
        coordinator = CreateCoordinator(presenters);
        RegisterPack();
        LCInteractionAnimationAPI.Initialize(coordinator);

        var ended = new List<InteractionAnimationEndedEventArgs>();
        EventHandler<InteractionAnimationEndedEventArgs> handler = (_, e) => ended.Add(e);
        LCInteractionAnimationAPI.InteractionEnded += handler;
        try
        {
            var holdRequest = new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "hold",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.HeldItem,
                SuspendWhenPreempted = true,
                ResumeSettleSeconds = 0.25f
            };
            Assert.True(coordinator.TryStartInteraction(holdRequest, out InteractionAnimationHandle holdHandle, out _));

            var stationRequest = new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "station",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.StationOrMovement
            };
            Assert.True(coordinator.TryStartInteraction(stationRequest, out InteractionAnimationHandle stationHandle, out _));

            // Held item is parked, NOT terminated!
            Assert.Empty(ended);
            Assert.False(coordinator.IsInteractionActive(holdHandle));
            Assert.True(coordinator.TryGetInteractionInfo(holdHandle, out InteractionAnimationSessionInfo holdInfo));
            Assert.True(holdInfo.IsSuspended);
            Assert.Equal("test.pack", holdInfo.PackId);
            Assert.Equal(InteractionAnimationPriority.HeldItem, holdInfo.Priority);

            // Lower-priority request is rejected while StationOrMovement runs.
            var gestureRequest = new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "gesture",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.AmbientGesture
            };
            Assert.False(coordinator.TryStartInteraction(gestureRequest, out _, out string rejectReason));
            Assert.Equal("interaction_resource_busy", rejectReason);

            // End station; held item waits ResumeSettleSeconds then resumes automatically.
            Assert.True(coordinator.TryStopInteraction(stationHandle, InteractionAnimationStopReason.Requested));
            Assert.Single(ended);
            Assert.Equal(stationHandle, ended[0].Handle);

            coordinator.Tick(0.10f);
            Assert.False(coordinator.IsInteractionActive(holdHandle));

            coordinator.Tick(0.20f);
            Assert.True(coordinator.IsInteractionActive(holdHandle));
            Assert.True(coordinator.TryGetInteractionInfo(holdHandle, out InteractionAnimationSessionInfo resumedInfo));
            Assert.False(resumedInfo.IsSuspended);
        }
        finally
        {
            LCInteractionAnimationAPI.InteractionEnded -= handler;
        }
    }

    [Fact]
    public void ClaimPlayerBodySuspendsHeldItemBlocksLowerStartsAndResumesOnRelease()
    {
        var presenters = new Queue<FakePresenter>(new[]
        {
            new FakePresenter(),
            new FakePresenter()
        });
        coordinator = CreateCoordinator(presenters);
        RegisterPack();
        LCInteractionAnimationAPI.Initialize(coordinator);

        var holdRequest = new InteractionAnimationRequest
        {
            Player = player,
            PackId = "test.pack",
            InteractionId = "hold",
            ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
            Priority = InteractionAnimationPriority.HeldItem,
            SuspendWhenPreempted = true,
            ResumeSettleSeconds = 0.2f
        };
        Assert.True(coordinator.TryStartInteraction(holdRequest, out InteractionAnimationHandle holdHandle, out _));

        // Claiming at StationOrMovement synchronously suspends HeldItem.
        Assert.True(coordinator.TryClaimPlayerBody(
            player,
            "TestStation.Mainframe",
            InteractionAnimationPriority.StationOrMovement,
            out InteractionBodyClaimHandle claim,
            out _));
        Assert.True(claim.IsValid);
        Assert.True(coordinator.IsPlayerBodyClaimed(player, out string ownerId));
        Assert.Equal("TestStation.Mainframe", ownerId);
        Assert.False(coordinator.IsInteractionActive(holdHandle));

        // Lower-priority starts fail while claimed.
        Assert.False(coordinator.TryStartInteraction(holdRequest, out _, out string claimReason));
        Assert.Equal("player_body_claimed:TestStation.Mainframe", claimReason);

        // Claiming below an active session's priority fails.
        var enemyRequest = new InteractionAnimationRequest
        {
            Player = player,
            PackId = "test.pack",
            InteractionId = "station",
            ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
            Priority = InteractionAnimationPriority.EnemyOrCutscene
        };
        Assert.True(coordinator.TryStartInteraction(enemyRequest, out InteractionAnimationHandle enemyHandle, out _));
        Assert.False(coordinator.TryClaimPlayerBody(
            player,
            "LowerClaim",
            InteractionAnimationPriority.StationOrMovement,
            out _,
            out string higherReason));
        Assert.Equal("player_body_owned_higher_priority", higherReason);

        Assert.True(coordinator.TryStopInteraction(enemyHandle, InteractionAnimationStopReason.Requested));
        Assert.True(coordinator.TryReleasePlayerBody(claim));
        Assert.False(coordinator.IsPlayerBodyClaimed(player, out _));

        coordinator.Tick(0.25f);
        Assert.True(coordinator.IsInteractionActive(holdHandle));
    }

    [Fact]
    public void StoppingParkedSessionTerminatesItCleanlyWithoutResuming()
    {
        var presenters = new Queue<FakePresenter>(new[] { new FakePresenter() });
        coordinator = CreateCoordinator(presenters);
        RegisterPack();
        LCInteractionAnimationAPI.Initialize(coordinator);

        var ended = new List<InteractionAnimationEndedEventArgs>();
        EventHandler<InteractionAnimationEndedEventArgs> handler = (_, e) => ended.Add(e);
        LCInteractionAnimationAPI.InteractionEnded += handler;
        try
        {
            Assert.True(coordinator.TryStartInteraction(
                new InteractionAnimationRequest
                {
                    Player = player,
                    PackId = "test.pack",
                    InteractionId = "hold",
                    Priority = InteractionAnimationPriority.HeldItem,
                    SuspendWhenPreempted = true,
                    ResumeSettleSeconds = 0.1f
                },
                out InteractionAnimationHandle handle,
                out _));

            Assert.True(coordinator.TryClaimPlayerBody(
                player, "Ladder", InteractionAnimationPriority.StationOrMovement, out InteractionBodyClaimHandle claim, out _));
            Assert.True(coordinator.TryStopInteraction(handle, InteractionAnimationStopReason.Requested));
            Assert.Single(ended);
            Assert.Equal(InteractionAnimationStopReason.Requested, ended[0].StopReason);

            Assert.True(coordinator.TryReleasePlayerBody(claim));
            coordinator.Tick(0.5f);
            Assert.False(coordinator.IsInteractionActive(handle));
            Assert.False(coordinator.TryGetInteractionInfo(handle, out _));
        }
        finally
        {
            LCInteractionAnimationAPI.InteractionEnded -= handler;
        }
    }

    [Fact]
    public void ChallengerIsActiveBeforeInteractionEndedFiresForInterruptedIncumbent()
    {
        var presenters = new Queue<FakePresenter>(new[] { new FakePresenter(), new FakePresenter() });
        coordinator = CreateCoordinator(presenters);
        RegisterPack();
        LCInteractionAnimationAPI.Initialize(coordinator);

        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "hold"
            },
            out InteractionAnimationHandle first,
            out _));

        bool challengerAlreadyActiveDuringCallback = false;
        EventHandler<InteractionAnimationEndedEventArgs> handler = (_, args) =>
        {
            if (args.Handle == first)
            {
                challengerAlreadyActiveDuringCallback = coordinator.TryGetActiveInteraction(
                    player, InteractionAnimationPresentationKind.BodyWorld, out InteractionAnimationHandle active) &&
                    active != first;
            }
        };
        LCInteractionAnimationAPI.InteractionEnded += handler;
        try
        {
            Assert.True(coordinator.TryStartInteraction(
                new InteractionAnimationRequest
                {
                    Player = player,
                    PackId = "test.pack",
                    InteractionId = "station",
                    ConflictPolicy = InteractionAnimationConflictPolicy.InterruptExisting
                },
                out _,
                out _));
            Assert.True(challengerAlreadyActiveDuringCallback);
        }
        finally
        {
            LCInteractionAnimationAPI.InteractionEnded -= handler;
        }
    }

    [Fact]
    public void VanillaPlayerStateMonitorSuspendsAndResumesHeldItemOnLadder()
    {
        var presenters = new Queue<FakePresenter>(new[] { new FakePresenter() });
        currentVanillaState = new VanillaPlayerStateSnapshot(false, false, false, false, false, false, false, false, false, false);
        coordinator = CreateCoordinator(presenters);
        RegisterPack();
        LCInteractionAnimationAPI.Initialize(coordinator);

        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "hold",
                Priority = InteractionAnimationPriority.HeldItem,
                SuspendWhenPreempted = true,
                ResumeSettleSeconds = 0.2f
            },
            out InteractionAnimationHandle handle,
            out _));

        // Climbing ladder suspends the held item cleanly.
        currentVanillaState = new VanillaPlayerStateSnapshot(false, true, false, false, false, false, false, false, false, false);
        coordinator.Tick(0.05f);
        Assert.False(coordinator.IsInteractionActive(handle));
        Assert.True(coordinator.TryGetInteractionInfo(handle, out InteractionAnimationSessionInfo info));
        Assert.True(info.IsSuspended);

        // Exiting ladder resumes after settle window.
        currentVanillaState = new VanillaPlayerStateSnapshot(false, false, false, false, false, false, false, false, false, false);
        coordinator.Tick(0.25f);
        Assert.True(coordinator.IsInteractionActive(handle));
    }

    [Fact]
    public void SamePriorityPreemptReplacesInsteadOfParking()
    {
        var presenters = new Queue<FakePresenter>(new[] { new FakePresenter(), new FakePresenter() });
        coordinator = CreateCoordinator(presenters);
        RegisterPack();
        LCInteractionAnimationAPI.Initialize(coordinator);

        // Start TP held-item session with SuspendWhenPreempted = true.
        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "hold",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.HeldItem,
                SuspendWhenPreempted = true,
                ResumeSettleSeconds = 0.2f
            },
            out InteractionAnimationHandle tpHandle,
            out _));

        // Start FP held-item session at the SAME priority (HeldItem): must replace, NOT park TP!
        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "hold",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.HeldItem,
                SuspendWhenPreempted = true,
                ResumeSettleSeconds = 0.2f
            },
            out InteractionAnimationHandle fpHandle,
            out _));

        Assert.False(coordinator.IsInteractionActive(tpHandle));
        Assert.False(coordinator.TryGetInteractionInfo(tpHandle, out _));
        Assert.True(coordinator.IsInteractionActive(fpHandle));

        // Stopping FP must NOT resurrect TP on an empty-handed player.
        Assert.True(coordinator.TryStopInteraction(fpHandle, InteractionAnimationStopReason.Requested));
        coordinator.Tick(1.0f);
        Assert.False(coordinator.IsInteractionActive(tpHandle));
        Assert.False(coordinator.TryGetActiveInteraction(player, InteractionAnimationPresentationKind.BodyWorld, out _));
    }

    [Fact]
    public void NewSamePrioritySessionEvictsStaleParkedPeer()
    {
        var presenters = new Queue<FakePresenter>(new[] { new FakePresenter(), new FakePresenter(), new FakePresenter() });
        coordinator = CreateCoordinator(presenters);
        RegisterPack();
        LCInteractionAnimationAPI.Initialize(coordinator);

        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "hold",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.HeldItem,
                SuspendWhenPreempted = true,
                ResumeSettleSeconds = 0.2f
            },
            out InteractionAnimationHandle firstHold,
            out _));

        // Higher-priority station suspends firstHold cleanly.
        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "station",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.StationOrMovement
            },
            out InteractionAnimationHandle stationHandle,
            out _));
        Assert.True(coordinator.TryGetInteractionInfo(firstHold, out InteractionAnimationSessionInfo parkedInfo));
        Assert.True(parkedInfo.IsSuspended);

        // Station ends, then before settle finishes a new HeldItem starts -> stale parked firstHold is evicted.
        Assert.True(coordinator.TryStopInteraction(stationHandle, InteractionAnimationStopReason.Requested));
        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "hold",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.HeldItem,
                SuspendWhenPreempted = true,
                ResumeSettleSeconds = 0.2f
            },
            out InteractionAnimationHandle secondHold,
            out _));

        Assert.False(coordinator.TryGetInteractionInfo(firstHold, out _));
        Assert.True(coordinator.TryStopInteraction(secondHold, InteractionAnimationStopReason.Requested));
        coordinator.Tick(1.0f);
        Assert.False(coordinator.IsInteractionActive(firstHold));
    }

    [Fact]
    public void VanillaPlayerStatePolicyHandlesEveryVanillaFlag()
    {
        var dead = new VanillaPlayerStateSnapshot(true, false, false, false, false, false, false, false, false, false);
        Assert.Equal(
            VanillaPlayerStateAction.StopPlayerDied,
            VanillaPlayerStatePolicy.Evaluate(dead, true, true, InteractionAnimationPriority.EnemyOrCutscene, out _));

        var specialExempt = new VanillaPlayerStateSnapshot(false, false, true, false, false, false, false, false, false, false);
        Assert.Equal(
            VanillaPlayerStateAction.Continue,
            VanillaPlayerStatePolicy.Evaluate(specialExempt, false, false, InteractionAnimationPriority.StationOrMovement, out _));
        Assert.Equal(
            VanillaPlayerStateAction.Suspend,
            VanillaPlayerStatePolicy.Evaluate(specialExempt, true, true, InteractionAnimationPriority.HeldItem, out _));

        var jetpack = new VanillaPlayerStateSnapshot(false, false, false, false, false, false, false, true, false, false);
        Assert.Equal(
            VanillaPlayerStateAction.Suspend,
            VanillaPlayerStatePolicy.Evaluate(jetpack, true, true, InteractionAnimationPriority.HeldItem, out _));
        Assert.Equal(
            VanillaPlayerStateAction.Continue,
            VanillaPlayerStatePolicy.Evaluate(jetpack, true, false, InteractionAnimationPriority.StationOrMovement, out _));

        var vehicle = new VanillaPlayerStateSnapshot(false, false, false, true, false, false, false, false, false, false);
        Assert.Equal(
            VanillaPlayerStateAction.StopInterrupted,
            VanillaPlayerStatePolicy.Evaluate(vehicle, true, false, InteractionAnimationPriority.HeldItem, out _));
    }

    [Fact]
    public void VanillaPlayerStatePolicyInterruptsLowerPriorityInteractionsOnEnemyGrabEvenWhenSpecialExempt()
    {
        var enemyGrab = new VanillaPlayerStateSnapshot(false, false, true, false, true, false, false, false, false, false);

        // StationOrMovement with stopOnVanillaSpecialAnimation=false (e.g. CCTV / Mainframe) must still yield to enemy grabs.
        Assert.Equal(
            VanillaPlayerStateAction.StopInterrupted,
            VanillaPlayerStatePolicy.Evaluate(
                enemyGrab,
                stopOnVanillaSpecialAnimation: false,
                suspendWhenPreempted: false,
                InteractionAnimationPriority.StationOrMovement,
                out string stationBlocker));
        Assert.Equal("animation_with_enemy", stationBlocker);

        Assert.Equal(
            VanillaPlayerStateAction.Suspend,
            VanillaPlayerStatePolicy.Evaluate(
                enemyGrab,
                stopOnVanillaSpecialAnimation: false,
                suspendWhenPreempted: true,
                InteractionAnimationPriority.StationOrMovement,
                out string suspendBlocker));
        Assert.Equal("animation_with_enemy", suspendBlocker);

        // EnemyOrCutscene owns enemy grabs and continues.
        Assert.Equal(
            VanillaPlayerStateAction.Continue,
            VanillaPlayerStatePolicy.Evaluate(
                enemyGrab,
                stopOnVanillaSpecialAnimation: false,
                suspendWhenPreempted: false,
                InteractionAnimationPriority.EnemyOrCutscene,
                out _));
    }

    [Fact]
    public void TickPrunesBodyClaimsForDestroyedPlayersAndRetainsLiveClaims()
    {
        // Default production validator treats uninitialized / Unity-destroyed PlayerControllerB
        // (m_CachedPtr == 0 -> Unity operator== null) as invalid and prunes it on Tick.
        var defaultCoordinator = CreateCoordinator(new Queue<FakePresenter>());
        try
        {
            Assert.True(defaultCoordinator.TryClaimPlayerBody(
                player, "Lobby1.Station", InteractionAnimationPriority.StationOrMovement, out _, out _));
            Assert.Equal(1, defaultCoordinator.ActiveBodyClaimCount);
            Assert.True(defaultCoordinator.IsPlayerBodyClaimed(player, out _));

            defaultCoordinator.Tick(0.016f);

            Assert.Equal(0, defaultCoordinator.ActiveBodyClaimCount);
            Assert.False(defaultCoordinator.IsPlayerBodyClaimed(player, out _));
        }
        finally
        {
            defaultCoordinator.Shutdown();
        }

        // Injectable liveness validator proves live claims survive Tick while destroyed claims are pruned.
        var playerA = (PlayerControllerB)RuntimeHelpers.GetUninitializedObject(typeof(PlayerControllerB));
        var playerB = (PlayerControllerB)RuntimeHelpers.GetUninitializedObject(typeof(PlayerControllerB));
        bool playerAAlive = true;
        bool playerBAlive = true;
        var trackedCoordinator = new InteractionAnimationCoordinator(
            null,
            _ => new FakePresenter(),
            () => playerA,
            (PlayerControllerB _, InteractionAnimationPresentationKind _, InteractionAnimationHandle[] _, out string reason) =>
            {
                reason = string.Empty;
                return true;
            },
            (context, presenter) => new InteractionAnimationSession(context, presenter, null, () => null),
            null,
            _ => currentVanillaState,
            p => (ReferenceEquals(p, playerA) && playerAAlive) || (ReferenceEquals(p, playerB) && playerBAlive));
        try
        {
            Assert.True(trackedCoordinator.TryClaimPlayerBody(
                playerA, "Lobby1.Mainframe", InteractionAnimationPriority.StationOrMovement, out _, out _));
            Assert.True(trackedCoordinator.TryClaimPlayerBody(
                playerB, "Lobby1.Cctv", InteractionAnimationPriority.StationOrMovement, out _, out _));
            Assert.Equal(2, trackedCoordinator.ActiveBodyClaimCount);

            trackedCoordinator.Tick(0.016f);
            Assert.Equal(2, trackedCoordinator.ActiveBodyClaimCount);
            Assert.True(trackedCoordinator.IsPlayerBodyClaimed(playerA, out string ownerA));
            Assert.Equal("Lobby1.Mainframe", ownerA);
            Assert.True(trackedCoordinator.IsPlayerBodyClaimed(playerB, out string ownerB));
            Assert.Equal("Lobby1.Cctv", ownerB);

            // Simulate playerA being destroyed on scene unload / disconnect.
            playerAAlive = false;
            trackedCoordinator.Tick(0.016f);

            Assert.Equal(1, trackedCoordinator.ActiveBodyClaimCount);
            Assert.False(trackedCoordinator.IsPlayerBodyClaimed(playerA, out _));
            Assert.True(trackedCoordinator.IsPlayerBodyClaimed(playerB, out ownerB));
            Assert.Equal("Lobby1.Cctv", ownerB);
        }
        finally
        {
            trackedCoordinator.Shutdown();
        }
    }

    [Fact]
    public void TryStopInteractionsForPlayerRespectsMaxPriorityFilter()
    {
        var presenters = new Queue<FakePresenter>(new[] { new FakePresenter() });
        coordinator = CreateCoordinator(presenters);
        RegisterPack();
        LCInteractionAnimationAPI.Initialize(coordinator);

        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "station",
                Priority = InteractionAnimationPriority.StationOrMovement
            },
            out InteractionAnimationHandle handle,
            out _));

        Assert.False(coordinator.TryStopInteractionsForPlayer(
            player, InteractionAnimationStopReason.Interrupted, InteractionAnimationPriority.HeldItem));
        Assert.True(coordinator.IsInteractionActive(handle));

        Assert.True(coordinator.TryStopInteractionsForPlayer(
            player, InteractionAnimationStopReason.Interrupted, InteractionAnimationPriority.StationOrMovement));
        Assert.False(coordinator.IsInteractionActive(handle));
    }

    [Fact]
    public void PlayableOverlayCoexistsWithHeldItemBodyWorldButYieldsToStation()
    {
        var presenters = new Queue<FakePresenter>(new[] { new FakePresenter(), new FakePresenter(), new FakePresenter() });
        coordinator = CreateCoordinator(presenters);
        RegisterPack();
        RuntimeInteractionPackDefinition overlayPack = new RuntimeInteractionPackBuilder("test.overlay", "1.0.0")
            .AddOverlayClip("point", null, o =>
            {
                o.Priority = InteractionAnimationPriority.AmbientGesture;
                o.ConflictPolicy = InteractionAnimationConflictPolicy.RejectIfBusy;
            })
            .Build();
        Assert.True(coordinator.TryRegisterRuntimePack(overlayPack, out string regReason), regReason);
        LCInteractionAnimationAPI.Initialize(coordinator);

        // Start a HeldItem BodyWorld session (e.g., Better Armory weapon).
        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "hold",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.HeldItem,
                SuspendWhenPreempted = true,
                ResumeSettleSeconds = 0.2f
            },
            out InteractionAnimationHandle holdHandle,
            out string holdReason), holdReason);

        // AmbientGesture PlayableOverlay (e.g., Foreman Ping) must coexist cleanly alongside HeldItem BodyWorld.
        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.overlay",
                InteractionId = "point",
                ConflictPolicy = InteractionAnimationConflictPolicy.RejectIfBusy,
                Priority = InteractionAnimationPriority.AmbientGesture
            },
            out InteractionAnimationHandle overlayHandle,
            out string overlayReason), overlayReason);

        Assert.True(coordinator.IsInteractionActive(holdHandle));
        Assert.True(coordinator.IsInteractionActive(overlayHandle));

        // Higher-priority StationOrMovement BodyWorld DOES claim BodyOverlay and preempts both.
        Assert.True(coordinator.TryStartInteraction(
            new InteractionAnimationRequest
            {
                Player = player,
                PackId = "test.pack",
                InteractionId = "station",
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.StationOrMovement
            },
            out InteractionAnimationHandle stationHandle,
            out string stationReason), stationReason);

        Assert.True(coordinator.IsInteractionActive(stationHandle));
        Assert.False(coordinator.IsInteractionActive(overlayHandle));
        Assert.False(coordinator.IsInteractionActive(holdHandle));
    }

    private InteractionAnimationCoordinator CreateCoordinator(Queue<FakePresenter> presenters)
    {
        return new InteractionAnimationCoordinator(
            null,
            _ => presenters.Dequeue(),
            () => player,
            (PlayerControllerB _, InteractionAnimationPresentationKind _, InteractionAnimationHandle[] _, out string reason) =>
            {
                reason = string.Empty;
                return true;
            },
            (context, presenter) => new InteractionAnimationSession(context, presenter, null, () => null),
            null,
            _ => currentVanillaState);
    }

    private void RegisterPack()
    {
        var pack = new InteractionAnimationPackDefinition
        {
            PackId = "test.pack",
            Version = "1.0.0",
            AssetRootPath = assetRoot,
            Interactions = new[]
            {
                MakeBodyDef("hold"),
                MakeBodyDef("station"),
                MakeBodyDef("gesture")
            }
        };
        Assert.True(coordinator.TryRegisterInteractionPack(pack, out string reason), reason);
    }

    private static InteractionAnimationDefinition MakeBodyDef(string id)
    {
        return new InteractionAnimationDefinition
        {
            InteractionId = id,
            PresentationKind = InteractionAnimationPresentationKind.BodyWorld,
            ManifestJson = "{\"schemaVersion\":2,\"interactionId\":\"" + id +
                           "\",\"durationSeconds\":0,\"body\":{\"enabled\":true,\"bundleFileName\":\"a.bundle\"," +
                           "\"controllerAssetName\":\"Ctrl\",\"fullBodyLayer\":\"Full\",\"firstPersonArmsLayer\":\"FP\"}}"
        };
    }

    private sealed class FakePresenter : IInteractionPresenter, IInteractionPreflightCleanup, IInteractionPlaybackSpeedControl
    {
        public int PreflightAbortCount { get; private set; }
        public float PlaybackSpeed { get; private set; } = 1f;
        public InteractionAnimationStopReason? RequestedStopReason => null;
        public bool HasResourceOwnership { get; private set; }

        public bool TryPreflight(InteractionAnimationContext context, out string reason)
        {
            reason = string.Empty;
            return true;
        }

        public bool TryStart(InteractionAnimationContext context, out string reason)
        {
            reason = string.Empty;
            HasResourceOwnership = true;
            return true;
        }

        public void Tick(float deltaTime) { }
        public float BeginExit() => 0.1f;
        public void Stop(InteractionAnimationStopReason stopReason) => HasResourceOwnership = false;
        public bool TrySetAnimatorParameter(string parameterName, AnimatorControllerParameterType parameterType, float value) => true;
        public void AbortPreflight() => PreflightAbortCount++;
        public bool TrySetPlaybackSpeed(float speed)
        {
            if (float.IsNaN(speed) || float.IsInfinity(speed) || speed < 0f)
                return false;
            PlaybackSpeed = speed;
            return true;
        }
    }
}
