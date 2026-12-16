using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZInteractions.InteractionAnimationApi.Authoring;
using Y4NGZInteractions.InteractionAnimationApi.Presenters;

namespace Y4NGZInteractions.InteractionAnimationApi
{
    internal delegate bool InteractionAnimationBodyOwnershipValidator(
        PlayerControllerB player,
        InteractionAnimationPresentationKind presentationKind,
        InteractionAnimationHandle[] conflicts,
        out string reason);

    internal sealed class InteractionAnimationCoordinator
    {
        private readonly ManualLogSource logger;
        private readonly Func<InteractionAnimationPresentationKind, IInteractionPresenter>
            presenterFactory;
        private readonly Func<PlayerControllerB> localPlayerResolver;
        private readonly InteractionAnimationBodyOwnershipValidator
            bodyOwnershipValidator;
        private readonly Func<InteractionAnimationContext, IInteractionPresenter,
            InteractionAnimationSession> sessionFactory;
        private readonly Func<PlayerControllerB, VanillaPlayerStateSnapshot?> vanillaStateReader;
        private readonly Func<PlayerControllerB, bool> playerAliveValidator;
        private readonly Dictionary<string, RegisteredPackSnapshot> packs =
            new Dictionary<string, RegisteredPackSnapshot>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<InteractionAnimationHandle, InteractionAnimationSession>
            activeSessions =
                new Dictionary<InteractionAnimationHandle, InteractionAnimationSession>();
        private readonly Dictionary<InteractionAnimationHandle, ParkedSessionEntry>
            parkedSessions =
                new Dictionary<InteractionAnimationHandle, ParkedSessionEntry>();
        private readonly Dictionary<InteractionBodyClaimHandle, BodyClaimRecord>
            bodyClaims =
                new Dictionary<InteractionBodyClaimHandle, BodyClaimRecord>();
        private readonly List<InteractionAnimationHandle> tickHandleBuffer =
            new List<InteractionAnimationHandle>();
        private readonly List<InteractionAnimationHandle> parkedHandleBuffer =
            new List<InteractionAnimationHandle>();
        private readonly List<InteractionBodyClaimHandle> bodyClaimPruneBuffer =
            new List<InteractionBodyClaimHandle>();
        private readonly List<InteractionAnimationSession> postAnimationSessionBuffer =
            new List<InteractionAnimationSession>();
        private readonly Action<bool> postAnimationRunnerSwitch;
        private readonly InteractionAnimationResourceLeaseRegistry leases =
            new InteractionAnimationResourceLeaseRegistry();
        private long nextStartSequence;
        private bool postAnimationRunnerRunning;

        internal int ActiveBodyClaimCount => bodyClaims.Count;

        internal InteractionAnimationCoordinator(
            ManualLogSource logger,
            Func<InteractionAnimationPresentationKind, IInteractionPresenter> presenterFactory = null,
            Func<PlayerControllerB> localPlayerResolver = null,
            InteractionAnimationBodyOwnershipValidator bodyOwnershipValidator = null,
            Func<InteractionAnimationContext, IInteractionPresenter,
                InteractionAnimationSession> sessionFactory = null,
            Action<bool> postAnimationRunnerSwitch = null,
            Func<PlayerControllerB, VanillaPlayerStateSnapshot?> vanillaStateReader = null,
            Func<PlayerControllerB, bool> playerAliveValidator = null)
        {
            this.logger = logger;
            this.presenterFactory = presenterFactory ?? CreateDefaultPresenter;
            this.localPlayerResolver = localPlayerResolver ?? ResolveDefaultLocalPlayer;
            this.bodyOwnershipValidator =
                bodyOwnershipValidator ?? TryValidateBodyAnimatorOwnership;
            this.sessionFactory = sessionFactory ??
                ((context, presenter) => new InteractionAnimationSession(context, presenter));
            this.postAnimationRunnerSwitch =
                postAnimationRunnerSwitch ?? PostAnimationCallbackRunner.SetRunning;
            this.vanillaStateReader = vanillaStateReader;
            this.playerAliveValidator = playerAliveValidator;
        }

        internal bool TryRegisterInteractionPack(
            InteractionAnimationPackDefinition pack,
            out string reason)
        {
            InteractionAnimationValidationReport report =
                InteractionAnimationPackValidator.Validate(pack, out RegisteredPackSnapshot snapshot);
            reason = InteractionAnimationManifestValidator.GetFirstErrorCode(report);
            if (!report.IsValid)
                return false;
            if (packs.ContainsKey(snapshot.PackId))
            {
                reason = "pack_already_registered";
                return false;
            }

            packs.Add(snapshot.PackId, snapshot);
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                logger?.LogInfo(
                    "[LCInteractionAnimationAPI] pack.registered: " +
                    $"pack='{snapshot.PackId}' version='{snapshot.Version}' " +
                    $"interactions={snapshot.InteractionCount}.");
            }
            return true;
        }

        internal bool TryRegisterRuntimePack(
            RuntimeInteractionPackDefinition pack,
            out string reason)
        {
            reason = string.Empty;
            if (pack == null)
            {
                reason = "pack_null";
                return false;
            }
            if (string.IsNullOrWhiteSpace(pack.PackId))
            {
                reason = "pack_id_empty";
                return false;
            }
            if (string.IsNullOrWhiteSpace(pack.Version))
            {
                reason = "pack_version_empty";
                return false;
            }
            if (packs.ContainsKey(pack.PackId))
            {
                reason = "pack_already_registered";
                return false;
            }
            if (pack.Entries == null || pack.Entries.Length == 0)
            {
                reason = "pack_interactions_empty";
                return false;
            }

            var interactions = new Dictionary<string, RegisteredInteractionSnapshot>(
                StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < pack.Entries.Length; i++)
            {
                RuntimeInteractionEntry entry = pack.Entries[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.InteractionId))
                {
                    reason = "interaction_id_empty";
                    return false;
                }
                if (interactions.ContainsKey(entry.InteractionId))
                {
                    reason = "interaction_id_duplicate";
                    return false;
                }
                if (entry.PresentationKind != InteractionAnimationPresentationKind.PlayableOverlay ||
                    entry.OverlayPayload == null)
                {
                    reason = "runtime_pack_overlay_payload_missing";
                    return false;
                }

                var syntheticManifest = new InteractionAnimationManifest
                {
                    schemaVersion = 2,
                    interactionId = entry.InteractionId,
                    durationSeconds = entry.OverlayPayload.DurationSeconds
                };
                interactions.Add(
                    entry.InteractionId,
                    new RegisteredInteractionSnapshot(
                        entry.InteractionId,
                        entry.PresentationKind,
                        string.Empty,
                        syntheticManifest,
                        entry.OverlayPayload));
            }

            packs.Add(pack.PackId, new RegisteredPackSnapshot(
                pack.PackId, pack.Version, string.Empty, interactions));
            return true;
        }

        internal bool TryPlayClip(
            PlayerControllerB player,
            PlayClipOptions options,
            out InteractionAnimationHandle handle,
            out string reason)
        {
            handle = InteractionAnimationHandle.Empty;
            reason = string.Empty;
            if (ReferenceEquals(player, null))
            {
                reason = "request_player_missing";
                return false;
            }
            if (options == null)
            {
                reason = "play_clip_options_null";
                return false;
            }
            RuntimeOverlayPayload payload = options.ToPayload();
            if (payload.Clips == null || payload.Clips.Length == 0)
            {
                reason = "playable_overlay.clips_missing";
                return false;
            }

            string inlinePackId = "y4ngz.inline.clip";
            string inlineInteractionId = "clip";
            var requestSnapshot = new InteractionAnimationRequest
            {
                Player = player,
                PackId = inlinePackId,
                InteractionId = inlineInteractionId,
                ConflictPolicy = options.ConflictPolicy,
                Priority = options.Priority,
                SuspendWhenPreempted = options.SuspendWhenPreempted,
                ResumeSettleSeconds = options.ResumeSettleSeconds
            };
            var syntheticManifest = new InteractionAnimationManifest
            {
                schemaVersion = 2,
                interactionId = inlineInteractionId,
                durationSeconds = payload.DurationSeconds
            };
            var definition = new RegisteredInteractionSnapshot(
                inlineInteractionId,
                InteractionAnimationPresentationKind.PlayableOverlay,
                string.Empty,
                syntheticManifest,
                payload);
            return TryStartResolvedInteraction(
                requestSnapshot,
                inlinePackId,
                string.Empty,
                definition,
                out handle,
                out reason);
        }

        internal bool TryStartInteraction(
            InteractionAnimationRequest request,
            out InteractionAnimationHandle handle,
            out string reason)
        {
            handle = InteractionAnimationHandle.Empty;
            if (!TryResolveRequest(request, out RegisteredPackSnapshot pack,
                    out RegisteredInteractionSnapshot definition, out reason))
                return false;

            return TryStartResolvedInteraction(
                request,
                pack.PackId,
                pack.AssetRootPath,
                definition,
                out handle,
                out reason);
        }

        private bool TryStartResolvedInteraction(
            InteractionAnimationRequest request,
            string packId,
            string assetRootPath,
            RegisteredInteractionSnapshot definition,
            out InteractionAnimationHandle handle,
            out string reason)
        {
            handle = InteractionAnimationHandle.Empty;

            PlayerControllerB localPlayer = ResolveLocalPlayer();
            bool isLocal = ReferenceEquals(request.Player, localPlayer);
            if (definition.PresentationKind ==
                    InteractionAnimationPresentationKind.DedicatedLocalViewmodel && !isLocal)
            {
                reason = "dedicated_viewmodel_requires_local_player";
                return false;
            }

            if (TryGetBlockingBodyClaim(
                    request.Player,
                    request.Priority,
                    request.ConflictPolicy,
                    out string claimOwner))
            {
                reason = "player_body_claimed:" + claimOwner;
                return false;
            }

            InteractionAnimationResourceClaim[] claims = BuildClaims(
                request.Player,
                definition.PresentationKind,
                isLocal,
                request.Priority,
                definition.RuntimeOverlay?.SpecialStation != null);
            InteractionAnimationConflictPolicy leasePolicy =
                request.ConflictPolicy == InteractionAnimationConflictPolicy.RejectIfBusy
                    ? InteractionAnimationConflictPolicy.RejectIfBusy
                    : InteractionAnimationConflictPolicy.InterruptExisting;
            if (!leases.TryPlanAcquisition(
                    claims, leasePolicy,
                    out InteractionAnimationHandle[] conflicts, out reason))
                return false;
            if (request.ConflictPolicy == InteractionAnimationConflictPolicy.PreemptByPriority &&
                HasHigherPriorityConflict(conflicts, request.Priority))
            {
                reason = "interaction_resource_busy";
                return false;
            }
            if (!bodyOwnershipValidator(
                    request.Player, definition.PresentationKind, conflicts, out reason))
                return false;

            handle = InteractionAnimationHandle.NewHandle();
            var requestSnapshot = new InteractionAnimationRequest
            {
                Player = request.Player,
                PackId = packId,
                InteractionId = definition.InteractionId,
                ConflictPolicy = request.ConflictPolicy,
                Priority = request.Priority,
                SuspendWhenPreempted = request.SuspendWhenPreempted,
                ResumeSettleSeconds = request.ResumeSettleSeconds
            };
            var context = new InteractionAnimationContext(
                handle,
                requestSnapshot,
                definition.CreateDefinition(),
                definition.Manifest,
                assetRootPath,
                logger,
                definition.RuntimeOverlay);
            IInteractionPresenter presenter = CreatePresenter(definition.PresentationKind);
            InteractionAnimationSession session = sessionFactory(context, presenter);
            if (!session.TryPreflight(out reason))
            {
                handle = InteractionAnimationHandle.Empty;
                return false;
            }

            InteractionAnimationSession[] suspended = Array.Empty<InteractionAnimationSession>();
            if (conflicts.Length > 0 &&
                !TrySuspendConflicts(conflicts, out suspended, out reason))
            {
                session.AbortPreflight();
                handle = InteractionAnimationHandle.Empty;
                return false;
            }

            if (!leases.TryAcquire(handle, claims, out reason))
            {
                session.AbortPreflight();
                ResumeConflicts(suspended);
                handle = InteractionAnimationHandle.Empty;
                return false;
            }
            if (!session.TryStart(out reason))
            {
                session.AbortPreflight();
                leases.Release(handle);
                ResumeConflicts(suspended);
                handle = InteractionAnimationHandle.Empty;
                return false;
            }

            // Register the challenger BEFORE firing InteractionEnded on finalized incumbents so
            // any re-entrant subscriber inspecting active sessions sees consistent state.
            session.StartSequence = ++nextStartSequence;
            activeSessions.Add(handle, session);
            FinalizeOrParkConflicts(
                suspended,
                allowParking: request.ConflictPolicy == InteractionAnimationConflictPolicy.PreemptByPriority,
                challengerPriority: request.Priority);
            EvictSamePriorityParkedSessions(
                request.Player,
                definition.PresentationKind,
                request.Priority);
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                logger?.LogInfo(
                    "[LCInteractionAnimationAPI] interaction.started: " +
                    $"handle={handle} pack='{packId}' interaction='{definition.InteractionId}' " +
                    $"presentation='{definition.PresentationKind}'.");
            }
            return true;
        }

        internal bool TryPreloadInteractionAssets(
            string packId,
            string interactionId,
            out string reason)
        {
            reason = string.Empty;
            if (string.IsNullOrWhiteSpace(packId) || string.IsNullOrWhiteSpace(interactionId))
            {
                reason = "preload_invalid_identity";
                return false;
            }
            if (!packs.TryGetValue(packId, out RegisteredPackSnapshot pack))
            {
                reason = "pack_not_registered";
                return false;
            }
            if (!pack.TryGetInteraction(interactionId, out RegisteredInteractionSnapshot definition))
            {
                reason = "interaction_not_registered";
                return false;
            }

            if (definition.PresentationKind == InteractionAnimationPresentationKind.BodyWorld)
                return LiveBodyAnimatorPresenter.TryPreloadBundles(
                    definition.Manifest, pack.AssetRootPath, logger, out reason);
            return LocalViewmodelPresenter.TryBeginPreload(
                definition.Manifest, pack.AssetRootPath, logger, out reason);
        }

        internal bool TryStopInteraction(
            InteractionAnimationHandle handle,
            InteractionAnimationStopReason reason)
        {
            if (parkedSessions.TryGetValue(handle, out ParkedSessionEntry parked))
            {
                parkedSessions.Remove(handle);
                if (parked.Session.TryFinalizeSuspended())
                    NotifyEnded(parked.Session, reason);
                return true;
            }

            if (!activeSessions.TryGetValue(handle, out InteractionAnimationSession session))
                return false;
            if (!session.TryStopAndRestore(reason))
                return false;

            leases.Release(handle);
            RemoveActiveSession(handle);
            NotifyEnded(session, reason);
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                logger?.LogInfo(
                    "[LCInteractionAnimationAPI] interaction.stopped: " +
                    $"handle={handle} reason='{reason}'.");
            }
            return true;
        }

        internal bool TryGetInteractionInfo(
            InteractionAnimationHandle handle,
            out InteractionAnimationSessionInfo info)
        {
            if (activeSessions.TryGetValue(handle, out InteractionAnimationSession active))
            {
                info = active.CreateSessionInfo();
                return true;
            }
            if (parkedSessions.TryGetValue(handle, out ParkedSessionEntry parked))
            {
                info = parked.Session.CreateSessionInfo();
                return true;
            }
            info = default;
            return false;
        }

        internal bool TryStopInteractionsForPlayer(
            PlayerControllerB player,
            InteractionAnimationStopReason reason,
            InteractionAnimationPriority maxPriorityToStop)
        {
            if (ReferenceEquals(player, null))
                return false;

            var toStop = new List<InteractionAnimationHandle>();
            foreach (KeyValuePair<InteractionAnimationHandle, InteractionAnimationSession> pair
                     in activeSessions)
            {
                if (ReferenceEquals(pair.Value.Player, player) &&
                    pair.Value.Priority <= maxPriorityToStop)
                {
                    toStop.Add(pair.Key);
                }
            }
            foreach (KeyValuePair<InteractionAnimationHandle, ParkedSessionEntry> pair
                     in parkedSessions)
            {
                if (ReferenceEquals(pair.Value.Session.Player, player) &&
                    pair.Value.Session.Priority <= maxPriorityToStop)
                {
                    toStop.Add(pair.Key);
                }
            }

            bool stoppedAny = false;
            for (int i = 0; i < toStop.Count; i++)
            {
                if (TryStopInteraction(toStop[i], reason))
                    stoppedAny = true;
            }
            return stoppedAny;
        }

        internal bool TryClaimPlayerBody(
            PlayerControllerB player,
            string ownerId,
            InteractionAnimationPriority priority,
            out InteractionBodyClaimHandle claimHandle,
            out string reason)
        {
            claimHandle = InteractionBodyClaimHandle.Empty;
            reason = string.Empty;
            if (ReferenceEquals(player, null))
            {
                reason = "claim_player_missing";
                return false;
            }
            if (string.IsNullOrWhiteSpace(ownerId))
            {
                reason = "claim_owner_id_empty";
                return false;
            }

            var toPreempt = new List<InteractionAnimationSession>();
            foreach (InteractionAnimationSession session in activeSessions.Values)
            {
                if (!session.IsActive || !ReferenceEquals(session.Player, player))
                    continue;
                if (session.Priority > priority)
                {
                    reason = "player_body_owned_higher_priority";
                    return false;
                }
                toPreempt.Add(session);
            }

            for (int i = 0; i < toPreempt.Count; i++)
            {
                InteractionAnimationSession session = toPreempt[i];
                if (session.SuspendWhenPreempted)
                    ParkActiveSession(session);
                else
                    TryStopInteraction(session.Handle, InteractionAnimationStopReason.Interrupted);
            }

            StartOfRound owningRound;
            try { owningRound = StartOfRound.Instance; }
            catch { owningRound = null; }

            claimHandle = InteractionBodyClaimHandle.NewHandle();
            bodyClaims.Add(
                claimHandle,
                new BodyClaimRecord(claimHandle, player, ownerId.Trim(), priority, owningRound));
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                logger?.LogInfo(
                    "[LCInteractionAnimationAPI] body.claimed: " +
                    $"claim={claimHandle} owner='{ownerId.Trim()}' priority='{priority}' preempted={toPreempt.Count}.");
            }
            return true;
        }

        internal bool TryReleasePlayerBody(InteractionBodyClaimHandle claimHandle)
        {
            if (!claimHandle.IsValid || !bodyClaims.TryGetValue(claimHandle, out BodyClaimRecord record))
                return false;
            bodyClaims.Remove(claimHandle);
            ResetParkedSettleForPlayer(record.Player);
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                logger?.LogInfo(
                    "[LCInteractionAnimationAPI] body.released: " +
                    $"claim={claimHandle} owner='{record.OwnerId}'.");
            }
            return true;
        }

        internal bool IsPlayerBodyClaimed(PlayerControllerB player, out string ownerId)
        {
            ownerId = string.Empty;
            if (ReferenceEquals(player, null))
                return false;
            InteractionAnimationPriority highest = (InteractionAnimationPriority)(-1);
            bool found = false;
            foreach (BodyClaimRecord claim in bodyClaims.Values)
            {
                if (!ReferenceEquals(claim.Player, player))
                    continue;
                if (!found || claim.Priority > highest)
                {
                    highest = claim.Priority;
                    ownerId = claim.OwnerId;
                    found = true;
                }
            }
            return found;
        }

        internal bool TrySetOverlayClipTime(
            InteractionAnimationHandle handle,
            int layerIndex,
            float clipSeconds)
        {
            return activeSessions.TryGetValue(handle, out InteractionAnimationSession session) &&
                session.TrySetOverlayClipTime(layerIndex, clipSeconds);
        }

        internal bool TrySetOverlayLayerWeight(
            InteractionAnimationHandle handle,
            int layerIndex,
            float weight)
        {
            return activeSessions.TryGetValue(handle, out InteractionAnimationSession session) &&
                session.TrySetOverlayLayerWeight(layerIndex, weight);
        }

        internal bool TryRestartOverlayLayer(
            InteractionAnimationHandle handle,
            int layerIndex)
        {
            return activeSessions.TryGetValue(handle, out InteractionAnimationSession session) &&
                session.TryRestartOverlayLayer(layerIndex);
        }

        internal bool TrySetInteractionPlaybackSpeed(InteractionAnimationHandle handle, float speed)
        {
            return activeSessions.TryGetValue(handle, out InteractionAnimationSession session) &&
                session.TrySetPlaybackSpeed(speed);
        }

        internal bool TryGetSpawnedProp(
            InteractionAnimationHandle handle,
            out Transform firstPersonProp,
            out Transform bodyProp)
        {
            firstPersonProp = null;
            bodyProp = null;
            return activeSessions.TryGetValue(handle, out InteractionAnimationSession session) &&
                session.TryGetSpawnedProp(out firstPersonProp, out bodyProp);
        }

        internal bool TryGetViewmodelRoot(
            InteractionAnimationHandle handle,
            out Transform viewmodelRoot)
        {
            viewmodelRoot = null;
            return activeSessions.TryGetValue(handle, out InteractionAnimationSession session) &&
                session.TryGetViewmodelRoot(out viewmodelRoot);
        }

        internal void NotifyVanillaSpecialAnimationEntering(PlayerControllerB player, bool isLadder)
        {
            if (ReferenceEquals(player, null) || activeSessions.Count == 0)
                return;

            var toYield = new List<InteractionAnimationSession>();
            foreach (InteractionAnimationSession session in activeSessions.Values)
            {
                if (!session.IsActive || !ReferenceEquals(session.Player, player))
                    continue;
                if (!isLadder && !session.StopOnVanillaSpecialAnimation)
                    continue;
                if (!isLadder && session.Priority >= InteractionAnimationPriority.EnemyOrCutscene)
                    continue;
                toYield.Add(session);
            }

            for (int i = 0; i < toYield.Count; i++)
            {
                InteractionAnimationSession session = toYield[i];
                if (session.SuspendWhenPreempted)
                    ParkActiveSession(session);
                else
                    TryStopInteraction(session.Handle, InteractionAnimationStopReason.Interrupted);
            }
        }

        internal bool IsInteractionActive(InteractionAnimationHandle handle)
        {
            return activeSessions.TryGetValue(handle, out InteractionAnimationSession session) &&
                session.IsActive;
        }

        internal bool TryGetActiveInteraction(
            PlayerControllerB player,
            InteractionAnimationPresentationKind presentationKind,
            out InteractionAnimationHandle handle)
        {
            handle = InteractionAnimationHandle.Empty;
            if (ReferenceEquals(player, null))
                return false;
            foreach (KeyValuePair<InteractionAnimationHandle, InteractionAnimationSession> pair
                     in activeSessions)
            {
                if (pair.Value.IsActive && ReferenceEquals(pair.Value.Player, player) &&
                    pair.Value.PresentationKind == presentationKind)
                {
                    handle = pair.Key;
                    return true;
                }
            }
            return false;
        }

        internal bool TrySetInteractionAnimatorParameter(
            InteractionAnimationHandle handle,
            string parameterName,
            AnimatorControllerParameterType parameterType,
            float value)
        {
            return activeSessions.TryGetValue(handle, out InteractionAnimationSession session) &&
                session.TrySetAnimatorParameter(parameterName, parameterType, value);
        }

        internal bool TryBeginInteractionExit(
            InteractionAnimationHandle handle,
            out string reason)
        {
            reason = string.Empty;
            if (!activeSessions.TryGetValue(handle, out InteractionAnimationSession session) ||
                !session.IsActive)
            {
                reason = "interaction_not_active";
                return false;
            }
            float seconds = session.BeginExit();
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                logger?.LogInfo(
                    "[LCInteractionAnimationAPI] interaction.exit_begun: " +
                    $"handle={handle} exitSeconds={seconds:0.###}.");
            }
            return true;
        }

        internal bool TrySetPostAnimationCallback(
            InteractionAnimationHandle handle,
            Action<InteractionAnimationFrame> callback)
        {
            if (!activeSessions.TryGetValue(handle, out InteractionAnimationSession session) ||
                !session.IsActive ||
                (session.PresentationKind != InteractionAnimationPresentationKind.BodyWorld &&
                 session.PresentationKind != InteractionAnimationPresentationKind.PlayableOverlay))
                return false;
            session.PostAnimationCallback = callback;
            RefreshPostAnimationRunner();
            return true;
        }

        // Not re-entrant: only PostAnimationCallbackRunner.LateUpdate calls it. Callbacks may stop
        // or start sessions; the reused buffer, not the dictionary, is iterated.
        internal void RunPostAnimationCallbacks(float deltaTime)
        {
            postAnimationSessionBuffer.Clear();
            foreach (InteractionAnimationSession session in activeSessions.Values)
            {
                if (session.PostAnimationCallback != null)
                    InsertByStartSequence(postAnimationSessionBuffer, session);
            }

            try
            {
                for (int i = 0; i < postAnimationSessionBuffer.Count; i++)
                {
                    InteractionAnimationSession session = postAnimationSessionBuffer[i];
                    Action<InteractionAnimationFrame> callback = session.PostAnimationCallback;
                    if (callback == null || !session.IsActive ||
                        !activeSessions.TryGetValue(session.Handle, out InteractionAnimationSession current) ||
                        !ReferenceEquals(current, session))
                        continue;

                    try
                    {
                        callback(session.CreatePostAnimationFrame(deltaTime));
                    }
                    catch (Exception exception)
                    {
                        if (ReferenceEquals(session.PostAnimationCallback, callback))
                            session.PostAnimationCallback = null;
                        logger?.LogWarning(
                            "[LCInteractionAnimationAPI] post_animation_callback_failed: " +
                            $"handle={session.Handle} exception={exception}");
                    }
                }
            }
            finally
            {
                postAnimationSessionBuffer.Clear();
                RefreshPostAnimationRunner();
            }
        }

        internal void Tick(float deltaTime)
        {
            PruneInvalidBodyClaims();

            // Not re-entrant: Tick is only called from InteractionRuntimeHost.LateUpdate; a nested Tick would clear this buffer.
            if (activeSessions.Count > 0)
            {
                tickHandleBuffer.Clear();
                foreach (InteractionAnimationHandle key in activeSessions.Keys)
                    tickHandleBuffer.Add(key);
                try
                {
                    for (int i = 0; i < tickHandleBuffer.Count; i++)
                    {
                        InteractionAnimationHandle handle = tickHandleBuffer[i];
                        if (!activeSessions.TryGetValue(handle, out InteractionAnimationSession session))
                            continue;

                        if (TryReadVanillaPlayerState(session.Player, out VanillaPlayerStateSnapshot vanillaState))
                        {
                            VanillaPlayerStateAction action = VanillaPlayerStatePolicy.Evaluate(
                                vanillaState,
                                session.StopOnVanillaSpecialAnimation,
                                session.SuspendWhenPreempted,
                                session.Priority,
                                out _);
                            if (action == VanillaPlayerStateAction.StopPlayerDied)
                            {
                                TryStopInteraction(handle, InteractionAnimationStopReason.PlayerDied);
                                continue;
                            }
                            if (action == VanillaPlayerStateAction.StopInterrupted)
                            {
                                TryStopInteraction(handle, InteractionAnimationStopReason.Interrupted);
                                continue;
                            }
                            if (action == VanillaPlayerStateAction.Suspend)
                            {
                                ParkActiveSession(session);
                                continue;
                            }
                        }

                        InteractionAnimationStopReason? reason = session.Tick(deltaTime);
                        if (reason.HasValue)
                            TryStopInteraction(handle, reason.Value);
                    }
                }
                finally
                {
                    tickHandleBuffer.Clear();
                }
            }

            TickParkedSessions(deltaTime);
        }

        internal void Shutdown()
        {
            InteractionAnimationHandle[] handles = activeSessions.Keys.ToArray();
            for (int i = 0; i < handles.Length; i++)
                TryStopInteraction(handles[i], InteractionAnimationStopReason.Shutdown);
            InteractionAnimationHandle[] parkedHandles = parkedSessions.Keys.ToArray();
            for (int i = 0; i < parkedHandles.Length; i++)
                TryStopInteraction(parkedHandles[i], InteractionAnimationStopReason.Shutdown);
            foreach (InteractionAnimationSession session in activeSessions.Values)
                session.PostAnimationCallback = null;
            RefreshPostAnimationRunner();
            bodyClaims.Clear();
            parkedSessions.Clear();
            leases.Clear();
            packs.Clear();
        }

        private bool TryResolveRequest(
            InteractionAnimationRequest request,
            out RegisteredPackSnapshot pack,
            out RegisteredInteractionSnapshot interaction,
            out string reason)
        {
            pack = null;
            interaction = null;
            reason = string.Empty;
            if (request == null)
            {
                reason = "request_null";
                return false;
            }
            if (ReferenceEquals(request.Player, null))
            {
                reason = "request_player_missing";
                return false;
            }
            if (string.IsNullOrWhiteSpace(request.PackId))
            {
                reason = "request_pack_id_empty";
                return false;
            }
            if (string.IsNullOrWhiteSpace(request.InteractionId))
            {
                reason = "request_interaction_id_empty";
                return false;
            }
            if (!Enum.IsDefined(typeof(InteractionAnimationConflictPolicy), request.ConflictPolicy))
            {
                reason = "request_conflict_policy_invalid";
                return false;
            }
            if (!packs.TryGetValue(request.PackId, out pack))
            {
                reason = "pack_not_registered";
                return false;
            }
            if (!pack.TryGetInteraction(request.InteractionId, out interaction))
            {
                reason = "interaction_not_registered";
                return false;
            }
            return true;
        }

        private bool TryValidateBodyAnimatorOwnership(
            PlayerControllerB player,
            InteractionAnimationPresentationKind presentationKind,
            InteractionAnimationHandle[] conflicts,
            out string reason)
        {
            reason = string.Empty;
            if (presentationKind != InteractionAnimationPresentationKind.BodyWorld)
                return true;
            Animator animator = player != null ? player.playerBodyAnimator : null;
            if (animator == null)
            {
                reason = "missing_body_animator";
                return false;
            }

            for (int i = 0; i < conflicts.Length; i++)
            {
                if (activeSessions.TryGetValue(conflicts[i], out InteractionAnimationSession session) &&
                    ReferenceEquals(session.Player, player) &&
                    session.PresentationKind == InteractionAnimationPresentationKind.BodyWorld &&
                    session.HasResourceOwnership)
                    return true;
            }

            RuntimeAnimatorController expected = ResolveExpectedVanillaController(player);
            if (expected == null)
            {
                reason = "expected_player_animator_controller_missing";
                return false;
            }
            if (!ControllerMatchesExpectedVanilla(animator.runtimeAnimatorController, expected))
            {
                reason = "player_animator_owned_externally";
                return false;
            }
            return true;
        }

        internal static bool ControllerMatchesExpectedVanilla(
            RuntimeAnimatorController current,
            RuntimeAnimatorController expected)
        {
            if (current == expected)
                return true;
            // Accept third-party AnimatorOverrideControllers wrapping vanilla's controller
            // (e.g. TooManyEmotes / MoreEmotes) so BodyWorld is not permanently blocked.
            if (current is AnimatorOverrideController overrideController &&
                overrideController.runtimeAnimatorController == expected)
            {
                return true;
            }
            return false;
        }

        private bool TrySuspendConflicts(
            InteractionAnimationHandle[] handles,
            out InteractionAnimationSession[] suspended,
            out string reason)
        {
            reason = string.Empty;
            var sessions = new List<InteractionAnimationSession>();
            for (int i = 0; i < handles.Length; i++)
            {
                if (!activeSessions.TryGetValue(handles[i], out InteractionAnimationSession session))
                    continue;
                if (!session.TrySuspend(out reason))
                {
                    for (int resumeIndex = 0; resumeIndex < sessions.Count; resumeIndex++)
                    {
                        InteractionAnimationSession suspendedSession = sessions[resumeIndex];
                        if (suspendedSession.TryResume(out _))
                            continue;
                        leases.Release(suspendedSession.Handle);
                        RemoveActiveSession(suspendedSession.Handle);
                        suspendedSession.TryStopAndRestore(
                            InteractionAnimationStopReason.PresenterFailure);
                        NotifyEnded(suspendedSession,
                            InteractionAnimationStopReason.PresenterFailure);
                    }
                    if (session.IsEnded)
                    {
                        leases.Release(session.Handle);
                        RemoveActiveSession(session.Handle);
                        NotifyEnded(session, InteractionAnimationStopReason.PresenterFailure);
                    }
                    suspended = Array.Empty<InteractionAnimationSession>();
                    return false;
                }
                sessions.Add(session);
            }
            suspended = sessions.ToArray();
            for (int i = 0; i < suspended.Length; i++)
                leases.Release(suspended[i].Handle);
            return true;
        }

        private void ResumeConflicts(InteractionAnimationSession[] sessions)
        {
            for (int i = 0; i < sessions.Length; i++)
            {
                InteractionAnimationSession session = sessions[i];
                bool isLocal = ReferenceEquals(session.Player, ResolveLocalPlayer());
                InteractionAnimationResourceClaim[] claims = BuildClaims(
                    session.Player,
                    session.PresentationKind,
                    isLocal,
                    session.Priority,
                    session.IsSpecialStationOverlay);
                if (leases.TryAcquire(session.Handle, claims, out _) &&
                    session.TryResume(out _))
                    continue;

                leases.Release(session.Handle);
                RemoveActiveSession(session.Handle);
                session.TryStopAndRestore(InteractionAnimationStopReason.PresenterFailure);
                NotifyEnded(session, InteractionAnimationStopReason.PresenterFailure);
            }
        }

        private void FinalizeOrParkConflicts(
            InteractionAnimationSession[] sessions,
            bool allowParking,
            InteractionAnimationPriority challengerPriority)
        {
            for (int i = 0; i < sessions.Length; i++)
            {
                InteractionAnimationSession session = sessions[i];
                RemoveActiveSession(session.Handle);
                if (allowParking &&
                    session.SuspendWhenPreempted &&
                    session.IsSuspended &&
                    challengerPriority > session.Priority)
                {
                    parkedSessions[session.Handle] = new ParkedSessionEntry(
                        session, session.ResumeSettleSeconds);
                    continue;
                }
                if (session.TryFinalizeSuspended())
                    NotifyEnded(session, InteractionAnimationStopReason.Interrupted);
            }
        }

        private void EvictSamePriorityParkedSessions(
            GameNetcodeStuff.PlayerControllerB player,
            InteractionAnimationPresentationKind presentationKind,
            InteractionAnimationPriority challengerPriority)
        {
            if (parkedSessions.Count == 0 || ReferenceEquals(player, null))
                return;

            var toEvict = new List<InteractionAnimationHandle>();
            foreach (KeyValuePair<InteractionAnimationHandle, ParkedSessionEntry> pair in parkedSessions)
            {
                InteractionAnimationSession parked = pair.Value.Session;
                if (ReferenceEquals(parked.Player, player) &&
                    parked.PresentationKind == presentationKind &&
                    parked.Priority == challengerPriority)
                {
                    toEvict.Add(pair.Key);
                }
            }

            for (int i = 0; i < toEvict.Count; i++)
            {
                InteractionAnimationHandle handle = toEvict[i];
                if (!parkedSessions.TryGetValue(handle, out ParkedSessionEntry entry))
                    continue;
                parkedSessions.Remove(handle);
                if (entry.Session.TryFinalizeSuspended())
                    NotifyEnded(entry.Session, InteractionAnimationStopReason.Interrupted);
            }
        }

        private void ParkActiveSession(InteractionAnimationSession session)
        {
            if (session == null || !activeSessions.ContainsKey(session.Handle))
                return;

            if (!session.TrySuspend(out _))
            {
                leases.Release(session.Handle);
                RemoveActiveSession(session.Handle);
                session.TryStopAndRestore(InteractionAnimationStopReason.PresenterFailure);
                NotifyEnded(session, InteractionAnimationStopReason.PresenterFailure);
                return;
            }

            leases.Release(session.Handle);
            RemoveActiveSession(session.Handle);
            parkedSessions[session.Handle] = new ParkedSessionEntry(
                session, session.ResumeSettleSeconds);
        }

        private void TickParkedSessions(float deltaTime)
        {
            if (parkedSessions.Count == 0)
                return;

            float step = deltaTime > 0f && !float.IsNaN(deltaTime) && !float.IsInfinity(deltaTime)
                ? deltaTime
                : 0f;
            parkedHandleBuffer.Clear();
            foreach (InteractionAnimationHandle key in parkedSessions.Keys)
                parkedHandleBuffer.Add(key);

            try
            {
                for (int i = 0; i < parkedHandleBuffer.Count; i++)
                {
                    InteractionAnimationHandle handle = parkedHandleBuffer[i];
                    if (!parkedSessions.TryGetValue(handle, out ParkedSessionEntry entry))
                        continue;
                    InteractionAnimationSession session = entry.Session;

                    InteractionAnimationStopReason? invalidation = session.CheckInvalidation();
                    if (invalidation.HasValue)
                    {
                        parkedSessions.Remove(handle);
                        if (session.TryFinalizeSuspended())
                            NotifyEnded(session, invalidation.Value);
                        continue;
                    }

                    bool blockedByVanilla = false;
                    if (TryReadVanillaPlayerState(session.Player, out VanillaPlayerStateSnapshot vanillaState))
                    {
                        VanillaPlayerStateAction action = VanillaPlayerStatePolicy.Evaluate(
                            vanillaState,
                            session.StopOnVanillaSpecialAnimation,
                            suspendWhenPreempted: true,
                            session.Priority,
                            out _);
                        if (action == VanillaPlayerStateAction.StopPlayerDied)
                        {
                            parkedSessions.Remove(handle);
                            if (session.TryFinalizeSuspended())
                                NotifyEnded(session, InteractionAnimationStopReason.PlayerDied);
                            continue;
                        }
                        blockedByVanilla = action != VanillaPlayerStateAction.Continue;
                    }

                    bool isLocal = ReferenceEquals(session.Player, ResolveLocalPlayer());
                    InteractionAnimationResourceClaim[] claims = BuildClaims(
                        session.Player,
                        session.PresentationKind,
                        isLocal,
                        session.Priority,
                        session.IsSpecialStationOverlay);
                    bool blockedByClaim = TryGetBlockingBodyClaim(
                        session.Player,
                        session.Priority,
                        InteractionAnimationConflictPolicy.RejectIfBusy,
                        out _);
                    bool blockedByLease = !leases.TryPlanAcquisition(
                        claims,
                        InteractionAnimationConflictPolicy.RejectIfBusy,
                        out _,
                        out _);

                    if (blockedByVanilla || blockedByClaim || blockedByLease)
                    {
                        entry.SettleRemainingSeconds = session.ResumeSettleSeconds;
                        continue;
                    }

                    entry.SettleRemainingSeconds -= step;
                    if (entry.SettleRemainingSeconds > 0f)
                        continue;

                    if (!bodyOwnershipValidator(
                            session.Player,
                            session.PresentationKind,
                            Array.Empty<InteractionAnimationHandle>(),
                            out _))
                    {
                        entry.SettleRemainingSeconds = session.ResumeSettleSeconds;
                        continue;
                    }

                    if (!leases.TryAcquire(handle, claims, out _))
                    {
                        entry.SettleRemainingSeconds = session.ResumeSettleSeconds;
                        continue;
                    }

                    if (session.TryResume(out _))
                    {
                        parkedSessions.Remove(handle);
                        session.StartSequence = ++nextStartSequence;
                        activeSessions.Add(handle, session);
                    }
                    else
                    {
                        leases.Release(handle);
                        parkedSessions.Remove(handle);
                        session.TryStopAndRestore(InteractionAnimationStopReason.PresenterFailure);
                        NotifyEnded(session, InteractionAnimationStopReason.PresenterFailure);
                    }
                }
            }
            finally
            {
                parkedHandleBuffer.Clear();
            }
        }

        private void ResetParkedSettleForPlayer(PlayerControllerB player)
        {
            if (ReferenceEquals(player, null) || parkedSessions.Count == 0)
                return;
            foreach (ParkedSessionEntry entry in parkedSessions.Values)
            {
                if (ReferenceEquals(entry.Session.Player, player))
                    entry.SettleRemainingSeconds = entry.Session.ResumeSettleSeconds;
            }
        }

        private bool TryGetBlockingBodyClaim(
            PlayerControllerB player,
            InteractionAnimationPriority requestPriority,
            InteractionAnimationConflictPolicy policy,
            out string ownerId)
        {
            ownerId = string.Empty;
            if (ReferenceEquals(player, null) || bodyClaims.Count == 0)
                return false;
            foreach (BodyClaimRecord claim in bodyClaims.Values)
            {
                if (!ReferenceEquals(claim.Player, player))
                    continue;
                bool blocks = policy == InteractionAnimationConflictPolicy.PreemptByPriority
                    ? claim.Priority > requestPriority
                    : true;
                if (blocks)
                {
                    ownerId = claim.OwnerId;
                    return true;
                }
            }
            return false;
        }

        private bool HasHigherPriorityConflict(
            InteractionAnimationHandle[] conflicts,
            InteractionAnimationPriority requestPriority)
        {
            if (conflicts == null || conflicts.Length == 0)
                return false;
            for (int i = 0; i < conflicts.Length; i++)
            {
                if (activeSessions.TryGetValue(conflicts[i], out InteractionAnimationSession session) &&
                    session.Priority > requestPriority)
                {
                    return true;
                }
            }
            return false;
        }

        private bool TryReadVanillaPlayerState(
            PlayerControllerB player,
            out VanillaPlayerStateSnapshot snapshot)
        {
            if (vanillaStateReader != null)
            {
                VanillaPlayerStateSnapshot? injected = vanillaStateReader(player);
                if (injected.HasValue)
                {
                    snapshot = injected.Value;
                    return true;
                }
                snapshot = default;
                return false;
            }

            return VanillaPlayerStatePolicy.TryReadFromPlayer(player, out snapshot);
        }

        private sealed class ParkedSessionEntry
        {
            internal ParkedSessionEntry(InteractionAnimationSession session, float settleSeconds)
            {
                Session = session;
                SettleRemainingSeconds = settleSeconds;
            }

            internal InteractionAnimationSession Session { get; }
            internal float SettleRemainingSeconds { get; set; }
        }

        private void PruneInvalidBodyClaims()
        {
            if (bodyClaims.Count == 0)
                return;

            bodyClaimPruneBuffer.Clear();
            foreach (KeyValuePair<InteractionBodyClaimHandle, BodyClaimRecord> pair in bodyClaims)
            {
                if (!IsBodyClaimValid(pair.Value))
                    bodyClaimPruneBuffer.Add(pair.Key);
            }

            if (bodyClaimPruneBuffer.Count == 0)
                return;

            try
            {
                for (int i = 0; i < bodyClaimPruneBuffer.Count; i++)
                {
                    InteractionBodyClaimHandle handle = bodyClaimPruneBuffer[i];
                    if (bodyClaims.TryGetValue(handle, out BodyClaimRecord removed))
                    {
                        bodyClaims.Remove(handle);
                        if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
                        {
                            logger?.LogInfo(
                                "[LCInteractionAnimationAPI] body.claim_pruned: " +
                                $"claim={handle} owner='{removed.OwnerId}'.");
                        }
                    }
                }
            }
            finally
            {
                bodyClaimPruneBuffer.Clear();
            }
        }

        private bool IsBodyClaimValid(BodyClaimRecord claim)
        {
            if (playerAliveValidator != null)
                return playerAliveValidator(claim.Player);

            PlayerControllerB player = claim.Player;
            if (ReferenceEquals(player, null))
                return false;
            try
            {
                return IsUnityPlayerAndRoundAlive(player, claim.OwningRound);
            }
            catch
            {
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsUnityPlayerAndRoundAlive(
            PlayerControllerB player,
            StartOfRound owningRound)
        {
            if (player == null || player.gameObject == null || !player.gameObject.scene.IsValid())
                return false;
            if (!ReferenceEquals(owningRound, null) &&
                !ReferenceEquals(StartOfRound.Instance, owningRound))
            {
                return false;
            }
            return true;
        }

        private readonly struct BodyClaimRecord
        {
            internal BodyClaimRecord(
                InteractionBodyClaimHandle handle,
                PlayerControllerB player,
                string ownerId,
                InteractionAnimationPriority priority,
                StartOfRound owningRound)
            {
                Handle = handle;
                Player = player;
                OwnerId = ownerId;
                Priority = priority;
                OwningRound = owningRound;
            }

            internal InteractionBodyClaimHandle Handle { get; }
            internal PlayerControllerB Player { get; }
            internal string OwnerId { get; }
            internal InteractionAnimationPriority Priority { get; }
            internal StartOfRound OwningRound { get; }
        }

        // Every removal from activeSessions goes through here so a removed session's callback
        // never runs again and the callback runner stops with the last callback.
        private void RemoveActiveSession(InteractionAnimationHandle handle)
        {
            if (!activeSessions.Remove(handle, out InteractionAnimationSession session) ||
                session.PostAnimationCallback == null)
                return;
            session.PostAnimationCallback = null;
            RefreshPostAnimationRunner();
        }

        private void RefreshPostAnimationRunner()
        {
            bool running = false;
            foreach (InteractionAnimationSession session in activeSessions.Values)
            {
                if (session.PostAnimationCallback != null)
                {
                    running = true;
                    break;
                }
            }

            if (running == postAnimationRunnerRunning)
                return;
            postAnimationRunnerRunning = running;
            postAnimationRunnerSwitch(running);
        }

        private static void InsertByStartSequence(
            List<InteractionAnimationSession> sessions,
            InteractionAnimationSession session)
        {
            int index = sessions.Count;
            while (index > 0 && sessions[index - 1].StartSequence > session.StartSequence)
                index--;
            sessions.Insert(index, session);
        }

        private void NotifyEnded(
            InteractionAnimationSession session,
            InteractionAnimationStopReason reason)
        {
            LCInteractionAnimationAPI.NotifyInteractionEnded(session.CreateEndedEvent(reason));
        }

        private static InteractionAnimationResourceClaim[] BuildClaims(
            PlayerControllerB player,
            InteractionAnimationPresentationKind presentationKind,
            bool isLocal,
            InteractionAnimationPriority priority,
            bool isSpecialStation = false)
        {
            if (presentationKind == InteractionAnimationPresentationKind.DedicatedLocalViewmodel)
            {
                return new[]
                {
                    new InteractionAnimationResourceClaim(
                        InteractionAnimationResourceKind.LocalCameraAndArms, player)
                };
            }
            if (presentationKind == InteractionAnimationPresentationKind.PlayableOverlay)
            {
                if (isSpecialStation)
                {
                    if (isLocal)
                    {
                        return new[]
                        {
                            new InteractionAnimationResourceClaim(
                                InteractionAnimationResourceKind.BodyAnimator, player),
                            new InteractionAnimationResourceClaim(
                                InteractionAnimationResourceKind.BodyOverlay, player),
                            new InteractionAnimationResourceClaim(
                                InteractionAnimationResourceKind.LocalCameraAndArms, player)
                        };
                    }
                    return new[]
                    {
                        new InteractionAnimationResourceClaim(
                            InteractionAnimationResourceKind.BodyAnimator, player),
                        new InteractionAnimationResourceClaim(
                            InteractionAnimationResourceKind.BodyOverlay, player)
                    };
                }
                return new[]
                {
                    new InteractionAnimationResourceClaim(
                        InteractionAnimationResourceKind.BodyOverlay, player)
                };
            }

            // BodyWorld sessions at or below HeldItem (e.g., weapon holds) leave BodyOverlay free
            // so masked PlayableOverlay gestures (such as left-arm Ping) can blend cleanly over the
            // held weapon without tearing down or stowing it. Higher-priority BodyWorld sessions
            // (abilities, stations, movement, enemy cutscenes) still claim BodyOverlay.
            bool claimOverlay = priority > InteractionAnimationPriority.HeldItem;
            if (isLocal)
            {
                if (claimOverlay)
                {
                    return new[]
                    {
                        new InteractionAnimationResourceClaim(
                            InteractionAnimationResourceKind.BodyAnimator, player),
                        new InteractionAnimationResourceClaim(
                            InteractionAnimationResourceKind.BodyOverlay, player),
                        new InteractionAnimationResourceClaim(
                            InteractionAnimationResourceKind.LocalCameraAndArms, player)
                    };
                }
                return new[]
                {
                    new InteractionAnimationResourceClaim(
                        InteractionAnimationResourceKind.BodyAnimator, player),
                    new InteractionAnimationResourceClaim(
                        InteractionAnimationResourceKind.LocalCameraAndArms, player)
                };
            }
            if (claimOverlay)
            {
                return new[]
                {
                    new InteractionAnimationResourceClaim(
                        InteractionAnimationResourceKind.BodyAnimator, player),
                    new InteractionAnimationResourceClaim(
                        InteractionAnimationResourceKind.BodyOverlay, player)
                };
            }
            return new[]
            {
                new InteractionAnimationResourceClaim(
                    InteractionAnimationResourceKind.BodyAnimator, player)
            };
        }

        private PlayerControllerB ResolveLocalPlayer()
        {
            return localPlayerResolver();
        }

        private static PlayerControllerB ResolveDefaultLocalPlayer()
        {
            try
            {
                return GameNetworkManager.Instance?.localPlayerController ??
                    StartOfRound.Instance?.localPlayerController;
            }
            catch
            {
                return null;
            }
        }

        private RuntimeAnimatorController ResolveExpectedVanillaController(
            PlayerControllerB player)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || ReferenceEquals(player, null))
                return null;
            return ReferenceEquals(player, ResolveLocalPlayer())
                ? round.localClientAnimatorController
                : round.otherClientsAnimatorController;
        }

        private IInteractionPresenter CreatePresenter(
            InteractionAnimationPresentationKind presentationKind)
        {
            return presenterFactory(presentationKind);
        }

        private static IInteractionPresenter CreateDefaultPresenter(
            InteractionAnimationPresentationKind presentationKind)
        {
            if (presentationKind == InteractionAnimationPresentationKind.DedicatedLocalViewmodel)
                return new LocalViewmodelPresenter();
            if (presentationKind == InteractionAnimationPresentationKind.BodyWorld)
                return new LiveBodyAnimatorPresenter();
            if (presentationKind == InteractionAnimationPresentationKind.PlayableOverlay)
                return new PlayableOverlayPresenter();
            return null;
        }
    }
}
