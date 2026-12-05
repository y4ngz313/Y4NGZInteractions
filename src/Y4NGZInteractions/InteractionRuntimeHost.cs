using System;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Y4NGZInteractions.InteractionAnimationApi;
using Y4NGZInteractions.InteractionAnimationApi.Presenters;

namespace Y4NGZInteractions
{
    /// <summary>
    /// Runtime lifecycle owner for the plugin: the per-frame API tick, the host for coroutines
    /// and diagnostics components, and the sole place teardown happens.
    /// </summary>
    /// <remarks>
    /// #31: this used to live on <see cref="Plugin"/> itself, which BepInEx instantiates as a
    /// component on its shared "BepInEx_Manager" GameObject. With the BepInEx default
    /// Chainloader/HideManagerGameObject=false that object carries no hide flags, so anything
    /// doing <c>GameObject.Find</c>-based cleanup can destroy it right after chainloader startup
    /// — taking every plugin component riding on it down at once. When that happened here the
    /// plugin's OnDestroy ran <c>Shutdown()</c> plus <c>Harmony.UnpatchSelf()</c> at frame 0 and
    /// the animation API was dead for the whole session (dependants such as LethalCCTV then fell
    /// back to legacy playback). Owning the host object is the fix: DontDestroyOnLoad gives it
    /// persistence and HideFlags.HideAndDontSave keeps it out of <c>GameObject.Find</c>, so
    /// nothing external can reach it by name. Standing convention across the Y4NGZ plugins —
    /// do not move these responsibilities back onto BepInEx_Manager.
    /// </remarks>
    internal sealed class InteractionRuntimeHost : MonoBehaviour
    {
        private Harmony harmony;
        private ManualLogSource log;
        private bool applicationQuitting;
        private bool tornDown;

        internal void Initialize(Harmony harmony, ManualLogSource log)
        {
            this.harmony = harmony;
            this.log = log;
            Application.quitting += OnApplicationQuitting;

            // #37 round 18b: early-ordered LateUpdate pass of the metarig-root owner (see
            // MetarigRootWriteBackOwnerRunner). Lives on this hidden DDOL object so nothing
            // external can reach it (#31).
            try
            {
                gameObject.AddComponent<MetarigRootWriteBackOwnerRunner>();
            }
            catch (Exception exception)
            {
                log?.LogWarning(
                    "[RestoreSeam.metarigroot] early_runner_failed: " + exception.Message +
                    " (the late host pass still runs).");
            }

            // #660: drains the one-shot leg bind-pose normalization right before the animation
            // pass that follows a live-body rig rebuild (see PreAnimationPassRunner).
            try
            {
                gameObject.AddComponent<PreAnimationPassRunner>();
            }
            catch (Exception exception)
            {
                log?.LogWarning(
                    "[RestoreSeam.legbind] pre_animation_runner_failed: " + exception.Message +
                    " (rebuilt leg rigs keep the shin pose the rebuild left).");
            }

            // Exit pose blend passes; enabled only while a blend is live (see ExitPoseBlendRunner).
            try
            {
                ExitPoseBlend.AttachRunner(gameObject.AddComponent<ExitPoseBlendRunner>());
            }
            catch (Exception exception)
            {
                log?.LogWarning(
                    "[LCInteractionAnimationAPI] exit_pose_blend_runner_failed: " + exception.Message +
                    " (stops return to vanilla in one frame).");
            }

            // Puts the restored pose back on blended channels right before each animation pass
            // (see ExitPoseBlendPlayerLoop); a blend arms only while this system is installed.
            try
            {
                if (!ExitPoseBlendPlayerLoop.Install())
                {
                    log?.LogWarning(
                        "[LCInteractionAnimationAPI] exit_pose_blend_pre_pass_unavailable: the player loop " +
                        "has no PreLateUpdate phase (stops return to vanilla in one frame).");
                }
            }
            catch (Exception exception)
            {
                log?.LogWarning(
                    "[LCInteractionAnimationAPI] exit_pose_blend_pre_pass_failed: " + exception.Message +
                    " (stops return to vanilla in one frame).");
            }

            // Post-animation callbacks; enabled only while a session has one (see
            // PostAnimationCallbackRunner).
            try
            {
                PostAnimationCallbackRunner.Attach(gameObject.AddComponent<PostAnimationCallbackRunner>());
            }
            catch (Exception exception)
            {
                log?.LogWarning(
                    "[LCInteractionAnimationAPI] post_animation_runner_failed: " + exception.Message +
                    " (post-animation callbacks do not run).");
            }

            // Custom player model sync pass (order 31500, after post-animation callbacks); enabled
            // only while an interaction session or exit pose blend is live.
            try
            {
                ExternalModelSyncRunner.Attach(gameObject.AddComponent<ExternalModelSyncRunner>());
            }
            catch (Exception exception)
            {
                log?.LogWarning(
                    "[LCInteractionAnimationAPI] external_model_sync_runner_failed: " + exception.Message +
                    " (custom player model sync pass disabled).");
            }
        }

        private void LateUpdate()
        {
            InteractionAnimationApiRestoreDiagnostics.BeginCoordinatorLateUpdateTick();
            try
            {
                InteractionAnimationApiPlugin.Tick(Time.deltaTime);
            }
            finally
            {
                InteractionAnimationApiRestoreDiagnostics.EndCoordinatorLateUpdateTick();
            }

            // #37: the arms-metarig write-back owner runs after the coordinator tick so its
            // correction is the frame's last word on the binding, and it runs out of session
            // too — the post-drop poisoned capture lives on the vanilla graph.
            ArmsMetarigWriteBackOwner.LateUpdateTick();
            // #37 round 18: the metarig ROOT owner, the binding the round-17b probe proved
            // carries the movement-start stall, runs next and before the probe so the probe
            // reads the corrected value.
            // Round 18b: the EARLY pass lives on MetarigRootWriteBackOwnerRunner (execution
            // order -32000) so the correction lands before vanilla places the visor; this
            // late pass is the no-op safety net.
            MetarigRootWriteBackOwner.LateUpdateTick("late");
            // #37 round 17: movement-start probe (config-gated, off by default).
            MovementStartProbe.LateUpdateTick();
        }

        private void OnApplicationQuit()
        {
            applicationQuitting = true;
        }

        private void OnApplicationQuitting()
        {
            applicationQuitting = true;
            TearDown();
        }

        private void OnDestroy()
        {
            Application.quitting -= OnApplicationQuitting;

            // A destroy outside process shutdown means something reached this object deliberately.
            // Restoration still has to run, but it is a fault worth naming in the log rather than
            // a silent session-wide loss of the API (#31).
            if (!applicationQuitting)
            {
                log?.LogError(
                    $"{Plugin.Name} runtime host destroyed outside application shutdown " +
                    $"(frame={Time.frameCount}, host='{(gameObject != null ? gameObject.name : "<null>")}'). " +
                    "The interaction animation API and all Harmony patches are going down with it.");
            }

            TearDown();
        }

        private void TearDown()
        {
            if (tornDown)
                return;
            tornDown = true;

            try
            {
                InteractionAnimationApiPlugin.Shutdown();
                InteractionAnimationApiRestoreDiagnostics.Shutdown();
            }
            catch (Exception exception)
            {
                log?.LogWarning($"{Plugin.Name} shutdown warning: {exception.Message}");
            }

            // Each blending teardown step runs even when an earlier one throws.
            RunShutdownStep("exit_pose_blend", ExitPoseBlend.Shutdown);
            RunShutdownStep("exit_pose_blend_pre_pass", ExitPoseBlendPlayerLoop.Uninstall);
            RunShutdownStep("post_animation_runner", PostAnimationCallbackRunner.Detach);
            RunShutdownStep("external_model_bridge", ExternalPlayerModelBridge.Shutdown);
            RunShutdownStep("external_model_sync_runner", ExternalModelSyncRunner.Detach);
            RunShutdownStep("blending_settings", BlendingSettings.Shutdown);
            RunShutdownStep("custom_suit_settings", CustomSuitSettings.Shutdown);

            // After the API shutdown: its stops rebuild rigs and schedule normalizations that
            // no frame will drain.
            LegBindPoseNormalizer.Clear();

            harmony?.UnpatchSelf();
        }

        private void RunShutdownStep(string step, Action shutdown)
        {
            try
            {
                shutdown();
            }
            catch (Exception exception)
            {
                log?.LogWarning($"{Plugin.Name} shutdown warning ({step}): {exception.Message}");
            }
        }
    }
}
