using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using GameNetcodeStuff;
using Unity.Netcode;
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
    public void NetworkSyncClientSenderAuthorizationAllowsServerOnly()
    {
        Assert.True(LCInteractionNetworkSync.IsClientSenderAuthorized(senderClientId: 0UL, serverClientId: 0UL));
        Assert.False(LCInteractionNetworkSync.IsClientSenderAuthorized(senderClientId: 1UL, serverClientId: 0UL));
        Assert.False(LCInteractionNetworkSync.IsClientSenderAuthorized(senderClientId: 2UL, serverClientId: 0UL));
    }

    [Fact]
    public void NetworkSyncReadinessRejectsShutdownInProgressAndInactiveManagers()
    {
        Assert.True(LCInteractionNetworkSync.IsNetworkManagerReady(
            isListening: true, shutdownInProgress: false, hasCustomMessagingManager: true));
        Assert.False(LCInteractionNetworkSync.IsNetworkManagerReady(
            isListening: true, shutdownInProgress: true, hasCustomMessagingManager: true));
        Assert.False(LCInteractionNetworkSync.IsNetworkManagerReady(
            isListening: false, shutdownInProgress: false, hasCustomMessagingManager: true));
        Assert.False(LCInteractionNetworkSync.IsNetworkManagerReady(
            isListening: true, shutdownInProgress: false, hasCustomMessagingManager: false));
    }

    [Fact]
    public void NetworkSyncRegistersPerCustomMessagingManagerAndResetsAcrossLobbies()
    {
        var lobby1Messaging = (CustomMessagingManager)RuntimeHelpers.GetUninitializedObject(typeof(CustomMessagingManager));
        var lobby2Messaging = (CustomMessagingManager)RuntimeHelpers.GetUninitializedObject(typeof(CustomMessagingManager));
        var registered = new List<CustomMessagingManager>();
        var unregistered = new List<CustomMessagingManager>();

        LCInteractionNetworkSync.Reset(unregister: null);
        try
        {
            Assert.True(LCInteractionNetworkSync.EnsureRegisteredOn(
                lobby1Messaging, registered.Add, unregistered.Add));
            Assert.Same(lobby1Messaging, LCInteractionNetworkSync.RegisteredMessagingManager);
            Assert.Single(registered);
            Assert.Empty(unregistered);

            // Idempotent when the same CustomMessagingManager is still active.
            Assert.True(LCInteractionNetworkSync.EnsureRegisteredOn(
                lobby1Messaging, registered.Add, unregistered.Add));
            Assert.Single(registered);
            Assert.Empty(unregistered);

            // Seed a Lobby #1 remote handle so we prove a new CustomMessagingManager clears stale lobby state.
            var remoteHandles = (Dictionary<ulong, InteractionAnimationHandle>)typeof(LCInteractionNetworkSync)
                .GetField("RemoteHandlesByPlayer", BindingFlags.Static | BindingFlags.NonPublic)!
                .GetValue(null)!;
            remoteHandles[1UL] = InteractionAnimationHandle.NewHandle();
            Assert.Equal(1, LCInteractionNetworkSync.TrackedRemoteHandleCount);

            // Lobby #2 brings a new CustomMessagingManager even on the same DontDestroyOnLoad NetworkManager.
            Assert.True(LCInteractionNetworkSync.EnsureRegisteredOn(
                lobby2Messaging, registered.Add, unregistered.Add));
            Assert.Same(lobby2Messaging, LCInteractionNetworkSync.RegisteredMessagingManager);
            Assert.Equal(0, LCInteractionNetworkSync.TrackedRemoteHandleCount);
            Assert.Equal(2, registered.Count);
            Assert.Same(lobby2Messaging, registered[1]);
            Assert.Single(unregistered);
            Assert.Same(lobby1Messaging, unregistered[0]);

            // Disconnect reset unregisters and clears the cached messaging manager and tracked state so Lobby #3 re-registers.
            remoteHandles[2UL] = InteractionAnimationHandle.NewHandle();
            Assert.Equal(1, LCInteractionNetworkSync.TrackedRemoteHandleCount);
            LCInteractionNetworkSync.Reset(unregistered.Add);
            Assert.Null(LCInteractionNetworkSync.RegisteredMessagingManager);
            Assert.Equal(0, LCInteractionNetworkSync.TrackedRemoteHandleCount);
            Assert.Equal(0, LCInteractionNetworkSync.TrackedLocalRecordCount);
            Assert.Equal(2, unregistered.Count);
            Assert.Same(lobby2Messaging, unregistered[1]);

            Assert.True(LCInteractionNetworkSync.EnsureRegisteredOn(
                lobby2Messaging, registered.Add, unregistered.Add));
            Assert.Same(lobby2Messaging, LCInteractionNetworkSync.RegisteredMessagingManager);
            Assert.Equal(3, registered.Count);

            // Failed registration leaves no stale latch.
            LCInteractionNetworkSync.Reset(unregister: null);
            Assert.False(LCInteractionNetworkSync.EnsureRegisteredOn(
                lobby1Messaging,
                _ => throw new InvalidOperationException("boom"),
                unregistered.Add));
            Assert.Null(LCInteractionNetworkSync.RegisteredMessagingManager);
        }
        finally
        {
            LCInteractionNetworkSync.Reset(unregister: null);
        }
    }

    [Fact]
    public void NetworkSyncResolvesSpawnedOwnerClientIdAndRejectsUnoccupiedServerSlots()
    {
        // Host occupies slot 0 with ServerClientId.
        Assert.True(LCInteractionNetworkSync.TryResolvePlayerClientId(
            isSpawned: true, ownerClientId: 0UL, playerSlotId: 0UL, serverClientId: 0UL, out ulong hostId));
        Assert.Equal(0UL, hostId);

        // Connected non-host clients resolve via OwnerClientId (including 3+ late joiners whose actualClientId may still be 0).
        Assert.True(LCInteractionNetworkSync.TryResolvePlayerClientId(
            isSpawned: true, ownerClientId: 1UL, playerSlotId: 1UL, serverClientId: 0UL, out ulong client1Id));
        Assert.Equal(1UL, client1Id);

        Assert.True(LCInteractionNetworkSync.TryResolvePlayerClientId(
            isSpawned: true, ownerClientId: 5UL, playerSlotId: 2UL, serverClientId: 0UL, out ulong lateJoinerId));
        Assert.Equal(5UL, lateJoinerId);

        // Unoccupied server-owned slots (playerSlotId != 0, OwnerClientId == ServerClientId) must never alias Host 0UL.
        Assert.False(LCInteractionNetworkSync.TryResolvePlayerClientId(
            isSpawned: true, ownerClientId: 0UL, playerSlotId: 1UL, serverClientId: 0UL, out _));
        Assert.False(LCInteractionNetworkSync.TryResolvePlayerClientId(
            isSpawned: true, ownerClientId: 0UL, playerSlotId: 2UL, serverClientId: 0UL, out _));
        Assert.False(LCInteractionNetworkSync.TryResolvePlayerClientId(
            isSpawned: true, ownerClientId: 0UL, playerSlotId: 3UL, serverClientId: 0UL, out _));

        // Unspawned or null players do not resolve.
        Assert.False(LCInteractionNetworkSync.TryResolvePlayerClientId(
            isSpawned: false, ownerClientId: 0UL, playerSlotId: 0UL, serverClientId: 0UL, out _));
        Assert.False(LCInteractionNetworkSync.TryGetPlayerClientId(null, out _));
    }

    [Fact]
    public void NetworkSyncDisconnectPatchTargetsVanillaDisconnectAndResetsState()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Assert.NotNull(typeof(GameNetworkManager).GetMethod(nameof(GameNetworkManager.Disconnect), flags));

        MethodInfo onDisconnect = typeof(InteractionNetworkSyncDisconnectPatch)
            .GetMethod("OnDisconnect", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(onDisconnect);

        var lobbyMessaging = (CustomMessagingManager)RuntimeHelpers.GetUninitializedObject(typeof(CustomMessagingManager));
        var remoteHandles = (Dictionary<ulong, InteractionAnimationHandle>)typeof(LCInteractionNetworkSync)
            .GetField("RemoteHandlesByPlayer", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;

        LCInteractionNetworkSync.Reset(unregister: null);
        try
        {
            Assert.True(LCInteractionNetworkSync.EnsureRegisteredOn(lobbyMessaging, _ => { }, _ => { }));
            remoteHandles[3UL] = InteractionAnimationHandle.NewHandle();
            Assert.Same(lobbyMessaging, LCInteractionNetworkSync.RegisteredMessagingManager);
            Assert.Equal(1, LCInteractionNetworkSync.TrackedRemoteHandleCount);

            onDisconnect.Invoke(null, null);
            Assert.Null(LCInteractionNetworkSync.RegisteredMessagingManager);
            Assert.Equal(0, LCInteractionNetworkSync.TrackedRemoteHandleCount);
            Assert.Equal(0, LCInteractionNetworkSync.TrackedLocalRecordCount);
        }
        finally
        {
            LCInteractionNetworkSync.Reset(unregister: null);
        }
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
