using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZInteractions.InteractionAnimationApi
{
    [HarmonyPatch(typeof(PlayerControllerB), "UpdatePlayerAnimationsToOtherClients")]
    internal static class PlayerAnimationSyncStateGuardPatch
    {
        private const int VanillaAnimatorLayerCount = 6;

        [HarmonyPrefix]
        private static void EnsureAnimationStateHashCounts(
            PlayerControllerB __instance,
            ref List<int> ___currentAnimationStateHash,
            ref List<int> ___previousAnimationStateHash)
        {
            int requiredCount = __instance?.playerBodyAnimator?.layerCount ?? 0;
            bool currentExpanded = EnsureCount(
                ref ___currentAnimationStateHash,
                requiredCount);
            bool previousExpanded = EnsureCount(
                ref ___previousAnimationStateHash,
                requiredCount);

            // Prevent vanilla UpdatePlayerAnimationsToOtherClients from broadcasting RPCs for
            // custom layers (>= 6) that remote vanilla clients do not have: pre-matching
            // previousAnimationStateHash to the live hash keeps vanilla's base 6 layers intact
            // while silencing invalid custom-layer RPCs.
            if (requiredCount > VanillaAnimatorLayerCount &&
                __instance != null &&
                __instance.playerBodyAnimator != null &&
                ___previousAnimationStateHash != null)
            {
                try
                {
                    Animator animator = __instance.playerBodyAnimator;
                    for (int i = VanillaAnimatorLayerCount; i < requiredCount; i++)
                    {
                        ___previousAnimationStateHash[i] =
                            animator.GetCurrentAnimatorStateInfo(i).fullPathHash;
                    }
                }
                catch { }
            }

            if ((currentExpanded || previousExpanded) &&
                InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                Plugin.Log?.LogInfo(
                    "[LCInteractionAnimationAPI] " +
                    "live_body.sync_state_capacity_expanded: " +
                    $"player={__instance.playerClientId}, layers={requiredCount}.");
            }
        }

        internal static bool EnsureCount(ref List<int> states, int requiredCount)
        {
            if (requiredCount <= 0 || states?.Count >= requiredCount)
                return false;

            if (states == null)
                states = new List<int>(requiredCount);

            while (states.Count < requiredCount)
                states.Add(0);

            return true;
        }
    }
}
