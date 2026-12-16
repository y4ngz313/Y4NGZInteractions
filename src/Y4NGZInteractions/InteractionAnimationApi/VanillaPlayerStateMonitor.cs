using System;
using GameNetcodeStuff;
using HarmonyLib;

namespace Y4NGZInteractions.InteractionAnimationApi
{
    /// <summary>
    /// Snapshot of vanilla <see cref="PlayerControllerB"/> flags that conflict with active
    /// player interaction presentations.
    /// </summary>
    internal readonly struct VanillaPlayerStateSnapshot
    {
        internal VanillaPlayerStateSnapshot(
            bool isPlayerDead,
            bool isClimbingLadder,
            bool inSpecialInteractAnimation,
            bool inVehicleAnimation,
            bool inAnimationWithEnemy,
            bool performingEmote,
            bool inTerminalMenu,
            bool jetpackControls,
            bool isSinking,
            bool inShockingMinigame)
        {
            IsPlayerDead = isPlayerDead;
            IsClimbingLadder = isClimbingLadder;
            InSpecialInteractAnimation = inSpecialInteractAnimation;
            InVehicleAnimation = inVehicleAnimation;
            InAnimationWithEnemy = inAnimationWithEnemy;
            PerformingEmote = performingEmote;
            InTerminalMenu = inTerminalMenu;
            JetpackControls = jetpackControls;
            IsSinking = isSinking;
            InShockingMinigame = inShockingMinigame;
        }

        internal bool IsPlayerDead { get; }
        internal bool IsClimbingLadder { get; }
        internal bool InSpecialInteractAnimation { get; }
        internal bool InVehicleAnimation { get; }
        internal bool InAnimationWithEnemy { get; }
        internal bool PerformingEmote { get; }
        internal bool InTerminalMenu { get; }
        internal bool JetpackControls { get; }
        internal bool IsSinking { get; }
        internal bool InShockingMinigame { get; }
    }

    internal enum VanillaPlayerStateAction
    {
        Continue = 0,
        Suspend = 1,
        StopInterrupted = 2,
        StopPlayerDied = 3
    }

    /// <summary>
    /// Pure decision policy evaluating whether an active interaction should continue, suspend,
    /// or stop given the player's current vanilla state flags.
    /// </summary>
    internal static class VanillaPlayerStatePolicy
    {
        internal static VanillaPlayerStateAction Evaluate(
            VanillaPlayerStateSnapshot state,
            bool stopOnVanillaSpecialAnimation,
            bool suspendWhenPreempted,
            InteractionAnimationPriority sessionPriority,
            out string blocker)
        {
            blocker = string.Empty;
            if (state.IsPlayerDead)
            {
                blocker = "player_dead";
                return VanillaPlayerStateAction.StopPlayerDied;
            }

            // Interactions that intentionally hold vanilla special-animation / terminal flags opt
            // out via stopOnVanillaSpecialAnimation=false; enemy grabs remain gated strictly by
            // EnemyOrCutscene priority so stations still yield when grabbed by an enemy.
            bool exemptSpecial = !stopOnVanillaSpecialAnimation;

            if (state.IsClimbingLadder)
            {
                blocker = "climbing_ladder";
                return suspendWhenPreempted
                    ? VanillaPlayerStateAction.Suspend
                    : VanillaPlayerStateAction.StopInterrupted;
            }

            if (state.InSpecialInteractAnimation && !exemptSpecial)
            {
                blocker = "special_interact_animation";
                return suspendWhenPreempted
                    ? VanillaPlayerStateAction.Suspend
                    : VanillaPlayerStateAction.StopInterrupted;
            }

            if (state.InVehicleAnimation && sessionPriority < InteractionAnimationPriority.EnemyOrCutscene)
            {
                blocker = "vehicle_animation";
                return suspendWhenPreempted
                    ? VanillaPlayerStateAction.Suspend
                    : VanillaPlayerStateAction.StopInterrupted;
            }

            if (state.InAnimationWithEnemy &&
                sessionPriority < InteractionAnimationPriority.EnemyOrCutscene)
            {
                blocker = "animation_with_enemy";
                return suspendWhenPreempted
                    ? VanillaPlayerStateAction.Suspend
                    : VanillaPlayerStateAction.StopInterrupted;
            }

            if (state.InTerminalMenu && !exemptSpecial)
            {
                blocker = "terminal_menu";
                return suspendWhenPreempted
                    ? VanillaPlayerStateAction.Suspend
                    : VanillaPlayerStateAction.StopInterrupted;
            }

            if (state.PerformingEmote && sessionPriority <= InteractionAnimationPriority.HeldItem)
            {
                blocker = "performing_emote";
                return suspendWhenPreempted
                    ? VanillaPlayerStateAction.Suspend
                    : VanillaPlayerStateAction.StopInterrupted;
            }

            if (state.JetpackControls && sessionPriority <= InteractionAnimationPriority.HeldItem)
            {
                blocker = "jetpack_controls";
                return suspendWhenPreempted
                    ? VanillaPlayerStateAction.Suspend
                    : VanillaPlayerStateAction.StopInterrupted;
            }

            if (state.InShockingMinigame && sessionPriority < InteractionAnimationPriority.StationOrMovement)
            {
                blocker = "shocking_minigame";
                return suspendWhenPreempted
                    ? VanillaPlayerStateAction.Suspend
                    : VanillaPlayerStateAction.StopInterrupted;
            }

            if (state.IsSinking && sessionPriority < InteractionAnimationPriority.StationOrMovement)
            {
                blocker = "sinking";
                return suspendWhenPreempted
                    ? VanillaPlayerStateAction.Suspend
                    : VanillaPlayerStateAction.StopInterrupted;
            }

            return VanillaPlayerStateAction.Continue;
        }

        internal static bool TryReadFromPlayer(
            PlayerControllerB player,
            out VanillaPlayerStateSnapshot snapshot)
        {
            snapshot = default;
            if (ReferenceEquals(player, null))
                return false;
            try
            {
                if (player == null)
                    return false;

                bool inEnemyAnim = false;
                try
                {
                    EnemyAI enemy = player.inAnimationWithEnemy;
                    inEnemyAnim = enemy != null && !enemy.isEnemyDead && !(enemy is MouthDogAI);
                }
                catch { }

                snapshot = new VanillaPlayerStateSnapshot(
                    isPlayerDead: player.isPlayerDead,
                    isClimbingLadder: player.isClimbingLadder,
                    inSpecialInteractAnimation: player.inSpecialInteractAnimation,
                    inVehicleAnimation: player.inVehicleAnimation,
                    inAnimationWithEnemy: inEnemyAnim,
                    performingEmote: player.performingEmote,
                    inTerminalMenu: player.inTerminalMenu,
                    jetpackControls: player.jetpackControls,
                    isSinking: player.isSinking,
                    inShockingMinigame: player.inShockingMinigame);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Pre-write Harmony prefixes that suspend or stop yielding interactions synchronously BEFORE
    /// vanilla <see cref="InteractTrigger"/> writes special-animation or ladder triggers into
    /// <c>playerBodyAnimator</c>.
    /// </summary>
    [HarmonyPatch(typeof(InteractTrigger))]
    internal static class VanillaSpecialAnimationPreWritePatches
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch("specialInteractAnimation")]
        private static void BeforeSpecialInteractAnimation(PlayerControllerB playerController)
        {
            if (playerController != null)
                LCInteractionAnimationAPI.NotifyVanillaSpecialAnimationEntering(
                    playerController, isLadder: false);
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch("ladderClimbAnimation")]
        private static void BeforeLadderClimbAnimation(PlayerControllerB playerController)
        {
            if (playerController != null)
                LCInteractionAnimationAPI.NotifyVanillaSpecialAnimationEntering(
                    playerController, isLadder: true);
        }
    }
}
