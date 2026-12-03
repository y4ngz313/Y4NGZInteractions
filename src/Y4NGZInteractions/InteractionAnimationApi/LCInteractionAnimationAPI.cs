using System;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZInteractions.InteractionAnimationApi
{
    /// <summary>Static entry point for local interaction presentation and restoration.</summary>
    public static class LCInteractionAnimationAPI
    {
        private static InteractionAnimationCoordinator coordinator;

        /// <summary>
        /// Raised exactly once after an ended session has restored and released its resources.
        /// </summary>
        public static event EventHandler<InteractionAnimationEndedEventArgs> InteractionEnded;

        /// <summary>Gets whether the plugin has initialized the runtime coordinator.</summary>
        public static bool IsInitialized => coordinator != null;

        /// <summary>Validates and snapshots a pack for registration.</summary>
        /// <param name="pack">Caller-owned pack input.</param>
        /// <returns>An immutable validation report.</returns>
        public static InteractionAnimationValidationReport ValidateInteractionPack(
            InteractionAnimationPackDefinition pack)
        {
            return InteractionAnimationPackValidator.Validate(pack, out _);
        }

        /// <summary>Strictly validates schema-2 JSON or reports schema-1 migration.</summary>
        /// <param name="manifestJson">Manifest JSON.</param>
        /// <param name="expectedInteractionId">Interaction id expected by registration.</param>
        /// <param name="presentationKind">Presentation path the manifest must satisfy.</param>
        /// <returns>An immutable path-specific validation report.</returns>
        public static InteractionAnimationValidationReport ValidateInteractionManifest(
            string manifestJson,
            string expectedInteractionId,
            InteractionAnimationPresentationKind presentationKind)
        {
            return Authoring.InteractionAnimationManifestValidator.Validate(
                manifestJson, expectedInteractionId, presentationKind, out _);
        }

        /// <summary>Registers an immutable snapshot of a versioned interaction pack.</summary>
        /// <param name="pack">Caller-owned pack input.</param>
        /// <param name="reason">The first stable validation or registration error code.</param>
        /// <returns>True when the snapshot was registered.</returns>
        public static bool TryRegisterInteractionPack(
            InteractionAnimationPackDefinition pack,
            out string reason)
        {
            if (coordinator == null)
            {
                reason = "interaction_animation_api_not_initialized";
                return false;
            }
            return coordinator.TryRegisterInteractionPack(pack, out reason);
        }

        /// <summary>Starts a local presentation after complete preflight and lease arbitration.</summary>
        /// <param name="request">Target, pack, interaction, and conflict policy.</param>
        /// <param name="handle">The new handle when the request succeeds.</param>
        /// <param name="reason">A stable rejection code.</param>
        /// <returns>True when presentation started.</returns>
        public static bool TryStartInteraction(
            InteractionAnimationRequest request,
            out InteractionAnimationHandle handle,
            out string reason)
        {
            handle = InteractionAnimationHandle.Empty;
            if (coordinator == null)
            {
                reason = "interaction_animation_api_not_initialized";
                return false;
            }
            return coordinator.TryStartInteraction(request, out handle, out reason);
        }

        /// <summary>Loads and validates registered bundle assets ahead of gameplay.</summary>
        /// <param name="packId">Registered pack id.</param>
        /// <param name="interactionId">Registered interaction id.</param>
        /// <param name="reason">A stable preload error code.</param>
        /// <returns>True when the assets are ready or loading successfully began.</returns>
        public static bool TryPreloadInteractionAssets(
            string packId,
            string interactionId,
            out string reason)
        {
            if (coordinator == null)
            {
                reason = "interaction_animation_api_not_initialized";
                return false;
            }
            return coordinator.TryPreloadInteractionAssets(packId, interactionId, out reason);
        }

        /// <summary>Stops one handle and restores its resources before raising InteractionEnded.</summary>
        /// <param name="handle">Active session handle.</param>
        /// <param name="stopReason">Consumer-supplied stop reason.</param>
        /// <returns>True when an active session was stopped.</returns>
        public static bool TryStopInteraction(
            InteractionAnimationHandle handle,
            InteractionAnimationStopReason stopReason)
        {
            return coordinator != null && coordinator.TryStopInteraction(handle, stopReason);
        }

        /// <summary>Gets whether a handle currently identifies a running session.</summary>
        /// <param name="handle">Session handle.</param>
        /// <returns>True while the session is active.</returns>
        public static bool IsInteractionActive(InteractionAnimationHandle handle)
        {
            return coordinator != null && coordinator.IsInteractionActive(handle);
        }

        /// <summary>Finds the active handle for one player and presentation kind.</summary>
        /// <param name="player">Presented player.</param>
        /// <param name="presentationKind">Body-world or dedicated local viewmodel.</param>
        /// <param name="handle">The matching active handle.</param>
        /// <returns>True when a matching session is active.</returns>
        public static bool TryGetActiveInteraction(
            PlayerControllerB player,
            InteractionAnimationPresentationKind presentationKind,
            out InteractionAnimationHandle handle)
        {
            handle = InteractionAnimationHandle.Empty;
            return coordinator != null && coordinator.TryGetActiveInteraction(
                player, presentationKind, out handle);
        }

        /// <summary>Sets a Bool parameter on the session presenter.</summary>
        public static bool TrySetInteractionBool(
            InteractionAnimationHandle handle,
            string parameterName,
            bool value)
        {
            return coordinator != null && coordinator.TrySetInteractionAnimatorParameter(
                handle, parameterName, AnimatorControllerParameterType.Bool, value ? 1f : 0f);
        }

        /// <summary>Sets an Int parameter on the session presenter.</summary>
        public static bool TrySetInteractionInt(
            InteractionAnimationHandle handle,
            string parameterName,
            int value)
        {
            return coordinator != null && coordinator.TrySetInteractionAnimatorParameter(
                handle, parameterName, AnimatorControllerParameterType.Int, value);
        }

        /// <summary>Sets a Float parameter on the session presenter.</summary>
        public static bool TrySetInteractionFloat(
            InteractionAnimationHandle handle,
            string parameterName,
            float value)
        {
            return coordinator != null && coordinator.TrySetInteractionAnimatorParameter(
                handle, parameterName, AnimatorControllerParameterType.Float, value);
        }

        /// <summary>Fires a Trigger parameter on the session presenter.</summary>
        public static bool TryFireInteractionTrigger(
            InteractionAnimationHandle handle,
            string parameterName)
        {
            return coordinator != null && coordinator.TrySetInteractionAnimatorParameter(
                handle, parameterName, AnimatorControllerParameterType.Trigger, 0f);
        }

        /// <summary>Begins the manifest-authored graceful exit and schedules restoration.</summary>
        /// <param name="handle">Active session handle.</param>
        /// <param name="reason">A stable rejection code.</param>
        /// <returns>True when graceful exit began.</returns>
        public static bool TryBeginInteractionExit(
            InteractionAnimationHandle handle,
            out string reason)
        {
            reason = string.Empty;
            if (coordinator == null)
            {
                reason = "interaction_animation_api_not_initialized";
                return false;
            }
            return coordinator.TryBeginInteractionExit(handle, out reason);
        }

        /// <summary>
        /// Sets or clears the per-frame callback that runs after animation for a body-world session.
        /// It runs in LateUpdate at execution order 31000: after the animator, vanilla
        /// PlayerControllerB.LateUpdate with its Harmony postfixes and every other default-order
        /// LateUpdate, and before the order-32000 camera stabilizers and the pre-render visor glue.
        /// Every active session with a callback gets one call per frame, local and remote alike,
        /// in session start order; a session stopped earlier in the frame gets none.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A callback may write that player's bone and IK target transforms for the frame, read
        /// the animator, call TrySetInteraction* and TryFireInteractionTrigger, and call
        /// TryStopInteraction or TryBeginInteractionExit on its own handle.
        /// </para>
        /// <para>
        /// A callback may not assign the controller, call Animator.Rebind or Animator.Update,
        /// write the weight of a layer the session owns, or write the camera, visor or arms or
        /// metarig roots. Its bone writes last only for the frame: the animator overwrites them.
        /// </para>
        /// <para>
        /// A throwing callback is caught, logged once with the handle and the exception, and
        /// cleared for that session; the session and every other callback keep running.
        /// </para>
        /// <para>
        /// After TryStopInteraction returns, the session is over and the animator is vanilla.
        /// With Smooth Blending on, the player's skin bones hold the session's last rendered pose
        /// if the stop ran after that frame's animation pass (LateUpdate, post-animation
        /// callbacks, end-of-frame coroutines) and the restored vanilla pose if it ran before it
        /// (Update, FixedUpdate, <c>yield return null</c> coroutines). The stop frame renders the
        /// session's last pose either way, and the bones then move to the live vanilla pose over
        /// the next 0.2 seconds. Bone reads in that window see the blended pose, a bone written
        /// every frame by its own writer becomes the blend's target, InteractionEnded handlers see
        /// the same state as code right after the stop, and a stop issued from inside a callback
        /// blends the same way.
        /// </para>
        /// </remarks>
        /// <param name="handle">Active body-world session handle.</param>
        /// <param name="callback">The callback, or null to clear it.</param>
        /// <returns>True when the handle is an active body-world session.</returns>
        public static bool TrySetInteractionPostAnimationCallback(
            InteractionAnimationHandle handle,
            Action<InteractionAnimationFrame> callback)
        {
            return coordinator != null && coordinator.TrySetPostAnimationCallback(handle, callback);
        }

        /// <summary>Gets read-only metadata for an active or suspended interaction handle.</summary>
        public static bool TryGetInteractionInfo(
            InteractionAnimationHandle handle,
            out InteractionAnimationSessionInfo info)
        {
            info = default;
            return coordinator != null && coordinator.TryGetInteractionInfo(handle, out info);
        }

        /// <summary>
        /// Stops every active or suspended interaction on <paramref name="player"/> whose priority
        /// is less than or equal to <paramref name="maxPriorityToStop"/>.
        /// </summary>
        public static bool TryStopInteractionsForPlayer(
            PlayerControllerB player,
            InteractionAnimationStopReason stopReason,
            InteractionAnimationPriority maxPriorityToStop = InteractionAnimationPriority.EnemyOrCutscene)
        {
            return coordinator != null && coordinator.TryStopInteractionsForPlayer(
                player, stopReason, maxPriorityToStop);
        }

        /// <summary>
        /// Synchronously claims <paramref name="player"/>'s body for an external procedural or
        /// vanilla animation owner, suspending or stopping lower-or-equal priority interactions
        /// before returning.
        /// </summary>
        public static bool TryClaimPlayerBody(
            PlayerControllerB player,
            string ownerId,
            InteractionAnimationPriority priority,
            out InteractionBodyClaimHandle claim,
            out string reason)
        {
            claim = InteractionBodyClaimHandle.Empty;
            if (coordinator == null)
            {
                reason = "interaction_animation_api_not_initialized";
                return false;
            }
            return coordinator.TryClaimPlayerBody(player, ownerId, priority, out claim, out reason);
        }

        /// <summary>Releases a previously acquired external player-body claim.</summary>
        public static bool TryReleasePlayerBody(InteractionBodyClaimHandle claim)
        {
            return coordinator != null && coordinator.TryReleasePlayerBody(claim);
        }

        /// <summary>Gets whether <paramref name="player"/> currently has an active external body claim.</summary>
        public static bool IsPlayerBodyClaimed(PlayerControllerB player, out string ownerId)
        {
            ownerId = string.Empty;
            return coordinator != null && coordinator.IsPlayerBodyClaimed(player, out ownerId);
        }

        /// <summary>Registers an in-memory, code-first runtime interaction pack (no JSON or disk paths required).</summary>
        public static bool TryRegisterRuntimePack(
            RuntimeInteractionPackDefinition pack,
            out string reason)
        {
            if (coordinator == null)
            {
                reason = "interaction_animation_api_not_initialized";
                return false;
            }
            return coordinator.TryRegisterRuntimePack(pack, out reason);
        }

        /// <summary>
        /// Immediately plays one or more <see cref="AnimationClip"/>s on <paramref name="player"/>
        /// using <see cref="InteractionAnimationPresentationKind.PlayableOverlay"/> without
        /// replacing <c>playerBodyAnimator.runtimeAnimatorController</c> or requiring a JSON manifest.
        /// </summary>
        public static bool TryPlayClip(
            PlayerControllerB player,
            PlayClipOptions options,
            out InteractionAnimationHandle handle,
            out string reason)
        {
            handle = InteractionAnimationHandle.Empty;
            if (coordinator == null)
            {
                reason = "interaction_animation_api_not_initialized";
                return false;
            }
            return coordinator.TryPlayClip(player, options, out handle, out reason);
        }

        /// <summary>Scrubs a running <see cref="InteractionAnimationPresentationKind.PlayableOverlay"/> layer to an exact clip time.</summary>
        public static bool TrySetOverlayClipTime(
            InteractionAnimationHandle handle,
            float clipSeconds,
            int layerIndex = 0)
        {
            return coordinator != null && coordinator.TrySetOverlayClipTime(handle, layerIndex, clipSeconds);
        }

        /// <summary>Sets the per-layer weight (0..1) of a running <see cref="InteractionAnimationPresentationKind.PlayableOverlay"/> session.</summary>
        public static bool TrySetOverlayLayerWeight(
            InteractionAnimationHandle handle,
            int layerIndex,
            float weight)
        {
            return coordinator != null && coordinator.TrySetOverlayLayerWeight(handle, layerIndex, weight);
        }

        /// <summary>Rewinds a layer of a running <see cref="InteractionAnimationPresentationKind.PlayableOverlay"/> session to time 0 (useful for one-shot sub-layer gestures).</summary>
        public static bool TryRestartOverlayLayer(
            InteractionAnimationHandle handle,
            int layerIndex)
        {
            return coordinator != null && coordinator.TryRestartOverlayLayer(handle, layerIndex);
        }

        /// <summary>Sets the playback speed multiplier for an active interaction session.</summary>
        public static bool TrySetInteractionPlaybackSpeed(
            InteractionAnimationHandle handle,
            float speed)
        {
            return coordinator != null && coordinator.TrySetInteractionPlaybackSpeed(handle, speed);
        }

        /// <summary>Gets the spawned first-person and/or body-copy prop transforms for an active session.</summary>
        public static bool TryGetSpawnedProp(
            InteractionAnimationHandle handle,
            out Transform firstPersonProp,
            out Transform bodyProp)
        {
            firstPersonProp = null;
            bodyProp = null;
            return coordinator != null && coordinator.TryGetSpawnedProp(
                handle, out firstPersonProp, out bodyProp);
        }

        /// <summary>Gets the instantiated local viewmodel root transform for an active viewmodel session.</summary>
        public static bool TryGetViewmodelRoot(
            InteractionAnimationHandle handle,
            out Transform viewmodelRoot)
        {
            viewmodelRoot = null;
            return coordinator != null && coordinator.TryGetViewmodelRoot(handle, out viewmodelRoot);
        }

        internal static void NotifyVanillaSpecialAnimationEntering(
            PlayerControllerB player,
            bool isLadder)
        {
            coordinator?.NotifyVanillaSpecialAnimationEntering(player, isLadder);
        }

        internal static void Initialize(InteractionAnimationCoordinator value)
        {
            coordinator = value;
        }

        internal static void RunPostAnimationCallbacks(float deltaTime)
        {
            coordinator?.RunPostAnimationCallbacks(deltaTime);
        }

        internal static void NotifyInteractionEnded(InteractionAnimationEndedEventArgs args)
        {
            Delegate[] subscribers = InteractionEnded?.GetInvocationList();
            if (subscribers == null)
                return;
            for (int i = 0; i < subscribers.Length; i++)
            {
                try
                {
                    ((EventHandler<InteractionAnimationEndedEventArgs>)subscribers[i])(null, args);
                }
                catch (Exception exception)
                {
                    Plugin.Log?.LogWarning(
                        "[LCInteractionAnimationAPI] interaction_ended_handler_failed: " + exception);
                }
            }
        }

        internal static void Shutdown()
        {
            coordinator = null;
        }
    }
}
