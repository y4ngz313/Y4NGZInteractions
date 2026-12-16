using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;

namespace Y4NGZInteractions.InteractionAnimationApi.Networking
{
    internal enum InteractionSyncCommandKind : byte
    {
        Start = 1,
        Stop = 2,
        BeginExit = 3
    }

    internal readonly struct InteractionSyncPacket
    {
        internal const byte WireVersion = 1;

        internal InteractionSyncPacket(
            InteractionSyncCommandKind command,
            ulong targetPlayerClientId,
            string packId,
            string interactionId,
            InteractionAnimationConflictPolicy conflictPolicy,
            InteractionAnimationPriority priority,
            bool suspendWhenPreempted,
            InteractionAnimationStopReason stopReason)
        {
            Command = command;
            TargetPlayerClientId = targetPlayerClientId;
            PackId = packId ?? string.Empty;
            InteractionId = interactionId ?? string.Empty;
            ConflictPolicy = conflictPolicy;
            Priority = priority;
            SuspendWhenPreempted = suspendWhenPreempted;
            StopReason = stopReason;
        }

        internal InteractionSyncCommandKind Command { get; }
        internal ulong TargetPlayerClientId { get; }
        internal string PackId { get; }
        internal string InteractionId { get; }
        internal InteractionAnimationConflictPolicy ConflictPolicy { get; }
        internal InteractionAnimationPriority Priority { get; }
        internal bool SuspendWhenPreempted { get; }
        internal InteractionAnimationStopReason StopReason { get; }

        internal byte[] Serialize()
        {
            using (var ms = new MemoryStream(96))
            using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(WireVersion);
                writer.Write((byte)Command);
                writer.Write(TargetPlayerClientId);
                writer.Write(PackId);
                writer.Write(InteractionId);
                writer.Write((byte)ConflictPolicy);
                writer.Write((int)Priority);
                writer.Write(SuspendWhenPreempted);
                writer.Write((byte)StopReason);
                writer.Flush();
                return ms.ToArray();
            }
        }

        internal static bool TryDeserialize(byte[] bytes, out InteractionSyncPacket packet)
        {
            packet = default;
            if (bytes == null || bytes.Length < 14)
                return false;
            try
            {
                using (var ms = new MemoryStream(bytes, writable: false))
                using (var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true))
                {
                    byte version = reader.ReadByte();
                    if (version != WireVersion)
                        return false;
                    var command = (InteractionSyncCommandKind)reader.ReadByte();
                    if (!Enum.IsDefined(typeof(InteractionSyncCommandKind), command))
                        return false;
                    ulong targetPlayerClientId = reader.ReadUInt64();
                    string packId = reader.ReadString();
                    string interactionId = reader.ReadString();
                    var conflictPolicy = (InteractionAnimationConflictPolicy)reader.ReadByte();
                    var priority = (InteractionAnimationPriority)reader.ReadInt32();
                    bool suspendWhenPreempted = reader.ReadBoolean();
                    var stopReason = (InteractionAnimationStopReason)reader.ReadByte();

                    packet = new InteractionSyncPacket(
                        command,
                        targetPlayerClientId,
                        packId,
                        interactionId,
                        conflictPolicy,
                        priority,
                        suspendWhenPreempted,
                        stopReason);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Optional, opt-in multiplayer synchronization helper built on Unity Netcode's
    /// <see cref="CustomMessagingManager"/>. Sends zero messages unless a consumer explicitly
    /// invokes <see cref="TryStartSynced"/>, <see cref="TryStopSynced"/>, or
    /// <see cref="TryBeginExitSynced"/>.
    /// </summary>
    public static class LCInteractionNetworkSync
    {
        internal const string MessageChannelName = "Y4NGZInteractions.Sync.v1";

        private static readonly Dictionary<ulong, InteractionAnimationHandle> RemoteHandlesByPlayer =
            new Dictionary<ulong, InteractionAnimationHandle>();
        private static readonly Dictionary<InteractionAnimationHandle, SyncedLocalRecord> LocalSyncedRecords =
            new Dictionary<InteractionAnimationHandle, SyncedLocalRecord>();
        private static CustomMessagingManager registeredMessagingManager;

        internal static CustomMessagingManager RegisteredMessagingManager => registeredMessagingManager;
        internal static int TrackedRemoteHandleCount => RemoteHandlesByPlayer.Count;
        internal static int TrackedLocalRecordCount => LocalSyncedRecords.Count;

        internal static bool IsNetworkManagerReady(
            bool isListening,
            bool shutdownInProgress,
            bool hasCustomMessagingManager)
        {
            return isListening && !shutdownInProgress && hasCustomMessagingManager;
        }

        /// <summary>
        /// Ensures the named-message handler is registered on the active <see cref="NetworkManager"/>.
        /// Called automatically by the synced API methods, or early during round join to receive
        /// messages from other clients.
        /// </summary>
        public static bool EnsureRegistered()
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null ||
                !IsNetworkManagerReady(
                    manager.IsListening,
                    manager.ShutdownInProgress,
                    manager.CustomMessagingManager != null))
            {
                return false;
            }

            return EnsureRegisteredOn(
                manager.CustomMessagingManager,
                RegisterNamedHandler,
                UnregisterNamedHandler);
        }

        internal static bool EnsureRegisteredOn(
            CustomMessagingManager messagingManager,
            Action<CustomMessagingManager> register,
            Action<CustomMessagingManager> unregister)
        {
            if (messagingManager == null || register == null)
                return false;
            if (ReferenceEquals(registeredMessagingManager, messagingManager))
                return true;

            if (registeredMessagingManager != null)
                Reset(unregister);

            try
            {
                register(messagingManager);
                registeredMessagingManager = messagingManager;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void RegisterNamedHandler(CustomMessagingManager messagingManager)
        {
            messagingManager.RegisterNamedMessageHandler(MessageChannelName, OnMessageReceived);
        }

        private static void UnregisterNamedHandler(CustomMessagingManager messagingManager)
        {
            messagingManager.UnregisterNamedMessageHandler(MessageChannelName);
        }

        /// <summary>
        /// Starts an interaction locally and broadcasts it to every connected client so remote
        /// observers play the same registered pack/interaction on the target player.
        /// </summary>
        public static bool TryStartSynced(
            InteractionAnimationRequest request,
            out InteractionAnimationHandle localHandle,
            out string reason)
        {
            localHandle = InteractionAnimationHandle.Empty;
            if (!LCInteractionAnimationAPI.TryStartInteraction(request, out localHandle, out reason))
                return false;

            if (EnsureRegistered() && TryGetPlayerClientId(request?.Player, out ulong targetId))
            {
                LocalSyncedRecords[localHandle] = new SyncedLocalRecord(
                    targetId, request.PackId, request.InteractionId);
                var packet = new InteractionSyncPacket(
                    InteractionSyncCommandKind.Start,
                    targetId,
                    request.PackId,
                    request.InteractionId,
                    request.ConflictPolicy,
                    request.Priority,
                    request.SuspendWhenPreempted,
                    InteractionAnimationStopReason.Requested);
                SendPacket(packet);
            }
            return true;
        }

        /// <summary>Stops a previously started synced interaction locally and across all clients.</summary>
        public static bool TryStopSynced(
            InteractionAnimationHandle localHandle,
            InteractionAnimationStopReason stopReason)
        {
            bool stopped = LCInteractionAnimationAPI.TryStopInteraction(localHandle, stopReason);
            if (LocalSyncedRecords.TryGetValue(localHandle, out SyncedLocalRecord record))
            {
                LocalSyncedRecords.Remove(localHandle);
                if (EnsureRegistered())
                {
                    SendPacket(new InteractionSyncPacket(
                        InteractionSyncCommandKind.Stop,
                        record.TargetPlayerClientId,
                        record.PackId,
                        record.InteractionId,
                        InteractionAnimationConflictPolicy.RejectIfBusy,
                        InteractionAnimationPriority.AbilityAction,
                        false,
                        stopReason));
                }
            }
            return stopped;
        }

        /// <summary>Begins a graceful exit locally and broadcasts the exit to all clients.</summary>
        public static bool TryBeginExitSynced(
            InteractionAnimationHandle localHandle,
            out string reason)
        {
            bool begun = LCInteractionAnimationAPI.TryBeginInteractionExit(localHandle, out reason);
            if (begun && LocalSyncedRecords.TryGetValue(localHandle, out SyncedLocalRecord record) &&
                EnsureRegistered())
            {
                SendPacket(new InteractionSyncPacket(
                    InteractionSyncCommandKind.BeginExit,
                    record.TargetPlayerClientId,
                    record.PackId,
                    record.InteractionId,
                    InteractionAnimationConflictPolicy.RejectIfBusy,
                    InteractionAnimationPriority.AbilityAction,
                    false,
                    InteractionAnimationStopReason.Requested));
            }
            return begun;
        }

        internal static bool IsSenderAuthorized(
            ulong senderClientId,
            ulong targetPlayerClientId,
            ulong serverClientId)
        {
            return senderClientId == serverClientId || senderClientId == targetPlayerClientId;
        }

        internal static bool IsClientSenderAuthorized(
            ulong senderClientId,
            ulong serverClientId)
        {
            return senderClientId == serverClientId;
        }

        internal static bool TryResolvePlayerClientId(
            bool isSpawned,
            ulong ownerClientId,
            ulong playerSlotId,
            ulong serverClientId,
            out ulong clientId)
        {
            if (!isSpawned)
            {
                clientId = 0UL;
                return false;
            }

            // Unoccupied player slots remain server-owned (OwnerClientId == ServerClientId) while
            // carrying a non-zero slot index; gate ServerClientId on slot 0 so they never alias Host.
            if (ownerClientId == serverClientId && playerSlotId != 0UL)
            {
                clientId = 0UL;
                return false;
            }

            clientId = ownerClientId;
            return true;
        }

        internal static bool TryGetPlayerClientId(PlayerControllerB player, out ulong clientId)
        {
            clientId = 0UL;
            if (ReferenceEquals(player, null) || player == null || !player.IsSpawned)
                return false;

            return TryResolvePlayerClientId(
                isSpawned: true,
                player.OwnerClientId,
                player.playerClientId,
                NetworkManager.ServerClientId,
                out clientId);
        }

        internal static void Reset()
        {
            Reset(UnregisterNamedHandler);
        }

        internal static void Reset(Action<CustomMessagingManager> unregister)
        {
            CustomMessagingManager previous = registeredMessagingManager;
            registeredMessagingManager = null;
            if (previous != null && unregister != null)
            {
                try
                {
                    unregister(previous);
                }
                catch { }
            }
            RemoteHandlesByPlayer.Clear();
            LocalSyncedRecords.Clear();
        }

        private static void SendPacket(InteractionSyncPacket packet)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null ||
                !IsNetworkManagerReady(
                    manager.IsListening,
                    manager.ShutdownInProgress,
                    manager.CustomMessagingManager != null))
            {
                return;
            }
            if (!ReferenceEquals(registeredMessagingManager, manager.CustomMessagingManager))
                return;

            byte[] payload = packet.Serialize();
            if (manager.IsServer)
            {
                BroadcastToOtherClients(manager, payload, manager.LocalClientId);
                return;
            }

            SendRaw(manager, NetworkManager.ServerClientId, payload);
        }

        private static void OnMessageReceived(ulong senderClientId, FastBufferReader reader)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening || manager.ShutdownInProgress)
                return;

            if (!manager.IsServer && !IsClientSenderAuthorized(senderClientId, NetworkManager.ServerClientId))
                return;

            int length = reader.Length - reader.Position;
            if (length <= 0 || length > 4096)
                return;
            var bytes = new byte[length];
            reader.ReadBytesSafe(ref bytes, length);
            if (!InteractionSyncPacket.TryDeserialize(bytes, out InteractionSyncPacket packet))
                return;

            if (manager.IsServer)
            {
                if (!IsSenderAuthorized(senderClientId, packet.TargetPlayerClientId, NetworkManager.ServerClientId))
                    return;
                BroadcastToOtherClients(manager, bytes, senderClientId);
            }

            ApplyRemotePacket(packet);
        }

        private static void BroadcastToOtherClients(
            NetworkManager manager,
            byte[] payload,
            ulong excludeClientId)
        {
            IReadOnlyList<ulong> clients = manager.ConnectedClientsIds;
            for (int i = 0; i < clients.Count; i++)
            {
                ulong clientId = clients[i];
                if (clientId == excludeClientId || clientId == manager.LocalClientId)
                    continue;
                SendRaw(manager, clientId, payload);
            }
        }

        private static void SendRaw(NetworkManager manager, ulong recipientClientId, byte[] payload)
        {
            using (var writer = new FastBufferWriter(payload.Length, Allocator.Temp))
            {
                writer.WriteBytesSafe(payload, payload.Length);
                manager.CustomMessagingManager.SendNamedMessage(
                    MessageChannelName,
                    recipientClientId,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
        }

        private static void ApplyRemotePacket(InteractionSyncPacket packet)
        {
            PlayerControllerB target = FindPlayerByClientId(packet.TargetPlayerClientId);
            if (target == null)
                return;

            if (packet.Command == InteractionSyncCommandKind.Start)
            {
                var request = new InteractionAnimationRequest
                {
                    Player = target,
                    PackId = packet.PackId,
                    InteractionId = packet.InteractionId,
                    ConflictPolicy = packet.ConflictPolicy,
                    Priority = packet.Priority,
                    SuspendWhenPreempted = packet.SuspendWhenPreempted
                };
                if (LCInteractionAnimationAPI.TryStartInteraction(
                        request, out InteractionAnimationHandle handle, out _))
                {
                    RemoteHandlesByPlayer[packet.TargetPlayerClientId] = handle;
                }
                return;
            }

            if (!RemoteHandlesByPlayer.TryGetValue(
                    packet.TargetPlayerClientId, out InteractionAnimationHandle activeHandle))
            {
                return;
            }

            if (packet.Command == InteractionSyncCommandKind.BeginExit)
            {
                LCInteractionAnimationAPI.TryBeginInteractionExit(activeHandle, out _);
            }
            else if (packet.Command == InteractionSyncCommandKind.Stop)
            {
                RemoteHandlesByPlayer.Remove(packet.TargetPlayerClientId);
                LCInteractionAnimationAPI.TryStopInteraction(activeHandle, packet.StopReason);
            }
        }

        private static PlayerControllerB FindPlayerByClientId(ulong clientId)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null)
                return null;
            for (int i = 0; i < round.allPlayerScripts.Length; i++)
            {
                PlayerControllerB candidate = round.allPlayerScripts[i];
                if (TryGetPlayerClientId(candidate, out ulong candidateClientId) &&
                    candidateClientId == clientId)
                {
                    return candidate;
                }
            }
            return null;
        }

        private readonly struct SyncedLocalRecord
        {
            internal SyncedLocalRecord(ulong targetPlayerClientId, string packId, string interactionId)
            {
                TargetPlayerClientId = targetPlayerClientId;
                PackId = packId ?? string.Empty;
                InteractionId = interactionId ?? string.Empty;
            }

            internal ulong TargetPlayerClientId { get; }
            internal string PackId { get; }
            internal string InteractionId { get; }
        }
    }

    [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
    internal static class InteractionNetworkSyncDisconnectPatch
    {
        [HarmonyPostfix]
        private static void OnDisconnect()
        {
            LCInteractionNetworkSync.Reset();
        }
    }
}
