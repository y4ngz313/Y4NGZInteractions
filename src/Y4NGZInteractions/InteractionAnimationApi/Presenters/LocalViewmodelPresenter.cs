using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;
using Y4NGZInteractions.InteractionAnimationApi.Authoring;
using Object = UnityEngine.Object;

namespace Y4NGZInteractions.InteractionAnimationApi.Presenters
{
    internal sealed class LocalViewmodelPresenter :
        IInteractionPresenter,
        IInteractionPreflightCleanup,
        IInteractionPlaybackSpeedControl,
        IInteractionPresentationAccessors
    {
        private const long SynchronousLoadSizeLimitBytes = 16L * 1024L * 1024L;
        private static readonly HashSet<string> PreloadingBundlePaths =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, AssetBundle> PreloadedBundles =
            new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);

        private readonly List<RendererState> hiddenRenderers = new List<RendererState>();
        private InteractionAnimationContext context;
        private AssetBundle viewmodelBundle;
        private bool ownsViewmodelBundle;
        private GameObject viewmodelRoot;
        private RuntimeAnimatorController viewmodelController;
        private Animator viewmodelAnimator;
        private ActiveCustomSuitSessionState customSuitState;
        private bool retargetingCustomViewModel;
        private bool active;
        private bool exitRequested;

        public InteractionAnimationStopReason? RequestedStopReason => null;

        public bool HasResourceOwnership => active && viewmodelRoot != null;

        public Transform PrimaryPropTransform => null;

        public Transform SecondaryPropTransform => null;

        public Transform ViewmodelRootTransform => viewmodelRoot != null ? viewmodelRoot.transform : null;

        internal static void ShutdownBundleCache()
        {
            foreach (AssetBundle bundle in PreloadedBundles.Values)
            {
                if (bundle != null)
                {
                    try { bundle.Unload(false); } catch { }
                }
            }
            PreloadedBundles.Clear();
            PreloadingBundlePaths.Clear();
        }

        public void AbortPreflight()
        {
            if (active)
                return;
            CleanupFailedStart();
        }

        public bool TrySetPlaybackSpeed(float speed)
        {
            if (!active || viewmodelAnimator == null || float.IsNaN(speed) ||
                float.IsInfinity(speed) || speed < 0f)
            {
                return false;
            }
            try
            {
                viewmodelAnimator.speed = speed;
                return true;
            }
            catch
            {
                return false;
            }
        }


        internal static bool TryBeginPreload(
            InteractionAnimationManifest manifest,
            string assetRootPath,
            ManualLogSource logger,
            out string reason)
        {
            reason = string.Empty;
            if (manifest == null || manifest.localViewmodel == null)
            {
                reason = "missing_viewmodel_manifest";
                return false;
            }

            if (!TryResolveBundlePath(
                    manifest.localViewmodel.bundleFileName,
                    assetRootPath,
                    out string bundlePath,
                    out reason))
            {
                logger?.LogWarning(
                    "[LCInteractionAnimationAPI] viewmodel.bundle_preload_rejected: " +
                    $"file='{manifest.localViewmodel.bundleFileName}' reason='{reason}'.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(bundlePath) || !File.Exists(bundlePath))
            {
                reason = "viewmodel.bundle_preload_missing:" + manifest.localViewmodel.bundleFileName;
                logger?.LogWarning(
                    "[LCInteractionAnimationAPI] viewmodel.bundle_preload_missing: " +
                    $"file='{manifest.localViewmodel.bundleFileName}' resolvedPath='{bundlePath}'.");
                return false;
            }

            string bundleInternalName = manifest.bundleInternalName ?? string.Empty;
            if (FindLoadedBundle(bundleInternalName, bundlePath) != null)
                return true;

            if (PreloadingBundlePaths.Contains(bundlePath))
                return true;

            if (Y4NGZInteractions.Plugin.Host == null)
            {
                logger?.LogWarning(
                    "[LCInteractionAnimationAPI] viewmodel.bundle_preload_unavailable: plugin instance missing.");
                reason = "viewmodel.bundle_preload_unavailable";
                return false;
            }

            PreloadingBundlePaths.Add(bundlePath);
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                logger?.LogInfo(
                    "[LCInteractionAnimationAPI] viewmodel.bundle_preload_started: " +
                    $"path='{bundlePath}' fileBytes={new FileInfo(bundlePath).Length}.");
            }
            Y4NGZInteractions.Plugin.Host.StartCoroutine(
                PreloadBundleCoroutine(bundlePath, bundleInternalName, logger));
            return true;
        }

        public bool TryPreflight(InteractionAnimationContext context, out string reason)
        {
            reason = string.Empty;
            if (context?.Manifest?.localViewmodel == null)
            {
                reason = "missing_viewmodel_manifest";
                return false;
            }

            this.context = context;
            InteractionAnimationManifest.LocalViewmodelManifest viewmodel =
                context.Manifest.localViewmodel;
            if (!TryLoadViewmodelBundle(context.Manifest, out reason))
                return false;
            GameObject prefab = viewmodelBundle.LoadAsset<GameObject>(
                viewmodel.prefabAssetName);
            if (prefab == null)
            {
                reason = "viewmodel.prefab_missing:" + viewmodel.prefabAssetName;
                CleanupFailedStart();
                return false;
            }
            if (viewmodelBundle.LoadAsset<RuntimeAnimatorController>(
                    viewmodel.controllerAssetName) == null)
            {
                reason = "viewmodel.controller_missing:" + viewmodel.controllerAssetName;
                CleanupFailedStart();
                return false;
            }
            Camera camera;
            if (ResolveCameraParent(out camera) == null)
            {
                reason = "viewmodel.camera_missing";
                CleanupFailedStart();
                return false;
            }
            if (prefab.transform.Find(viewmodel.cameraAnchorPath) == null)
            {
                reason = "viewmodel.camera_anchor_missing:" + viewmodel.cameraAnchorPath;
                CleanupFailedStart();
                return false;
            }
            return true;
        }
        public bool TryStart(InteractionAnimationContext context, out string reason)
        {
            reason = string.Empty;

            if (context == null)
            {
                reason = "missing_context";
                return false;
            }

            InteractionAnimationManifest manifest = context.Manifest;
            if (manifest == null || manifest.localViewmodel == null)
            {
                reason = "missing_viewmodel_manifest";
                return false;
            }

            this.context = context;

            if (viewmodelBundle == null && !TryLoadViewmodelBundle(manifest, out reason))
                return false;

            if (!TryInstantiateViewmodel(manifest, out reason))
            {
                CleanupFailedStart();
                return false;
            }

            HideLiveFirstPersonRenderers();
            active = true;
            exitRequested = false;
            UpdateCustomViewmodelRegistration();
            SetBoolIfExists(manifest.localViewmodel.activeBool, true);
            FireTriggerIfExists(manifest.localViewmodel.enterTrigger);
            viewmodelAnimator.Update(0f);
            EvaluateViewmodelRigBuilders();
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                context.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] local_viewmodel.started: " +
                    $"handle={context.Handle} interaction='{manifest.interactionId}' " +
                    $"prefab='{manifest.localViewmodel.prefabAssetName}' controller='{manifest.localViewmodel.controllerAssetName}' " +
                    $"cameraAnchorPath='{manifest.localViewmodel.cameraAnchorPath}'.");
            }
            return true;
        }

        public void Tick(float deltaTime)
        {
            if (!active || context == null)
                return;
            UpdateCustomViewmodelRegistration();
        }

        public float BeginExit()
        {
            InteractionAnimationManifest.LocalViewmodelManifest viewmodel =
                context?.Manifest?.localViewmodel;
            if (!active || viewmodelAnimator == null || viewmodel == null || exitRequested)
                return 0f;

            exitRequested = true;
            SetBoolIfExists(viewmodel.activeBool, false);
            FireTriggerIfExists(viewmodel.exitTrigger);
            float exitSeconds = Mathf.Max(0f, viewmodel.exitSeconds);
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                context.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] local_viewmodel.exit_started: " +
                    $"handle={context.Handle} exitSeconds={exitSeconds:0.###}.");
            }
            return exitSeconds;
        }

        public bool TrySetAnimatorParameter(string parameterName, UnityEngine.AnimatorControllerParameterType parameterType, float value)
        {
            if (!active || viewmodelAnimator == null || string.IsNullOrWhiteSpace(parameterName) ||
                !HasParameter(parameterName, parameterType))
            {
                return false;
            }

            try
            {
                switch (parameterType)
                {
                    case AnimatorControllerParameterType.Bool:
                        viewmodelAnimator.SetBool(parameterName, value != 0f);
                        return true;
                    case AnimatorControllerParameterType.Int:
                        viewmodelAnimator.SetInteger(parameterName, (int)value);
                        return true;
                    case AnimatorControllerParameterType.Float:
                        viewmodelAnimator.SetFloat(parameterName, value);
                        return true;
                    case AnimatorControllerParameterType.Trigger:
                        viewmodelAnimator.ResetTrigger(parameterName);
                        viewmodelAnimator.SetTrigger(parameterName);
                        return true;
                    default:
                        return false;
                }
            }
            catch
            {
                return false;
            }
        }

        public void Stop(InteractionAnimationStopReason stopReason)
        {
            if (!active && viewmodelRoot == null && viewmodelBundle == null)
                return;

            bool playerDead = stopReason == InteractionAnimationStopReason.PlayerDied;
            if (!playerDead)
            {
                try { playerDead = context?.Request?.Player?.isPlayerDead == true; }
                catch { playerDead = false; }
            }

            if (!playerDead)
                RestoreLiveFirstPersonRenderers();
            DestroyViewmodel();
            ReleaseViewmodelBundle();
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] local_viewmodel.stopped: " +
                    $"handle={context.Handle} reason='{stopReason}' restoredRenderers={(playerDead ? 0 : hiddenRenderers.Count)}.");
            }
            hiddenRenderers.Clear();
            ExternalPlayerModelBridge.UnregisterSession(this);
            customSuitState = null;
            retargetingCustomViewModel = false;
            active = false;
            exitRequested = false;
            context = null;
        }

        private void SetBoolIfExists(string parameterName, bool value)
        {
            if (string.IsNullOrWhiteSpace(parameterName) ||
                !HasParameter(parameterName, AnimatorControllerParameterType.Bool))
            {
                return;
            }

            try { viewmodelAnimator.SetBool(parameterName, value); } catch { }
        }

        private void FireTriggerIfExists(string parameterName)
        {
            if (string.IsNullOrWhiteSpace(parameterName) ||
                !HasParameter(parameterName, AnimatorControllerParameterType.Trigger))
            {
                return;
            }

            try
            {
                viewmodelAnimator.ResetTrigger(parameterName);
                viewmodelAnimator.SetTrigger(parameterName);
            }
            catch { }
        }

        private bool HasParameter(
            string parameterName,
            AnimatorControllerParameterType parameterType)
        {
            if (viewmodelAnimator == null)
                return false;

            try
            {
                AnimatorControllerParameter[] parameters = viewmodelAnimator.parameters;
                for (int i = 0; i < parameters.Length; i++)
                {
                    if (parameters[i].type == parameterType &&
                        string.Equals(parameters[i].name, parameterName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            catch { }

            return false;
        }

        // Swapping the controller / Rebind destroys the Animation Rigging playable graph, and the
        // authored viewmodel clips drive IK targets that only move arm bones through that graph.
        // RigBuilder.Build() must run after every Rebind; Evaluate() forces a solve for the frame.
        private void RebuildViewmodelRigBuilders()
        {
            if (viewmodelRoot == null)
                return;

            int rebuilt = 0;
            Behaviour[] behaviours = viewmodelRoot.GetComponentsInChildren<Behaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                Behaviour behaviour = behaviours[i];
                if (behaviour == null || !IsRigBuilderComponent(behaviour))
                    continue;

                try
                {
                    System.Reflection.MethodInfo buildMethod =
                        behaviour.GetType().GetMethod("Build", Type.EmptyTypes);
                    if (buildMethod != null)
                    {
                        buildMethod.Invoke(behaviour, null);
                        rebuilt++;
                    }
                }
                catch (Exception exception)
                {
                    context?.Logger?.LogWarning(
                        "[LCInteractionAnimationAPI] local_viewmodel.rig_rebuild_failed: " +
                        $"handle={context?.Handle} rigBuilder='{behaviour.name}' reason='{exception.Message}'.");
                }
            }

            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] local_viewmodel.rig_rebuilt: " +
                    $"handle={context?.Handle} rigBuilders={rebuilt}.");
            }
        }

        private void EvaluateViewmodelRigBuilders()
        {
            if (viewmodelRoot == null)
                return;

            Behaviour[] behaviours = viewmodelRoot.GetComponentsInChildren<Behaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                Behaviour behaviour = behaviours[i];
                if (behaviour == null || !behaviour.isActiveAndEnabled || !IsRigBuilderComponent(behaviour))
                    continue;

                try
                {
                    System.Reflection.MethodInfo evaluateMethod =
                        behaviour.GetType().GetMethod(
                            "Evaluate",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public,
                            null,
                            new[] { typeof(float) },
                            null);
                    evaluateMethod?.Invoke(behaviour, new object[] { 0f });
                }
                catch
                {
                }
            }
        }

        private static bool IsRigBuilderComponent(Component component)
        {
            Type type = component != null ? component.GetType() : null;
            if (type == null)
                return false;

            return string.Equals(type.Name, "RigBuilder", StringComparison.Ordinal) ||
                   string.Equals(
                       type.FullName,
                       "UnityEngine.Animations.Rigging.RigBuilder",
                       StringComparison.Ordinal);
        }

        private bool TryLoadViewmodelBundle(InteractionAnimationManifest manifest, out string reason)
        {
            reason = string.Empty;

            string bundleInternalName = manifest.bundleInternalName ?? string.Empty;
            if (!TryResolveBundlePath(
                    manifest.localViewmodel.bundleFileName,
                    context.AssetRootPath,
                    out string bundlePath,
                    out reason))
            {
                return false;
            }

            viewmodelBundle = FindLoadedBundle(bundleInternalName, bundlePath);
            if (viewmodelBundle != null)
            {
                ownsViewmodelBundle = false;
                return true;
            }

            if (string.IsNullOrWhiteSpace(bundlePath) || !File.Exists(bundlePath))
            {
                reason = "viewmodel.bundle_missing:" + manifest.localViewmodel.bundleFileName;
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] viewmodel.bundle_missing: " +
                    $"handle={context.Handle} file='{manifest.localViewmodel.bundleFileName}'.");
                return false;
            }

            if (PreloadingBundlePaths.Contains(bundlePath))
            {
                reason = "viewmodel.bundle_preload_in_progress:" + bundlePath;
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] viewmodel.bundle_preload_in_progress: " +
                    $"handle={context.Handle} path='{bundlePath}'.");
                return false;
            }

            long fileBytes = new FileInfo(bundlePath).Length;
            if (fileBytes > SynchronousLoadSizeLimitBytes)
            {
                TryBeginPreload(manifest, context.AssetRootPath, context.Logger, out _);
                reason = "viewmodel.bundle_preload_started:" + bundlePath;
                return false;
            }

            viewmodelBundle = AssetBundle.LoadFromFile(bundlePath);
            if (viewmodelBundle == null)
            {
                reason = "viewmodel.bundle_load_failed:" + bundlePath;
                return false;
            }

            ownsViewmodelBundle = true;
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                context.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] viewmodel.bundle_loaded: " +
                    $"handle={context.Handle} path='{bundlePath}'.");
            }
            return true;
        }

        private static IEnumerator PreloadBundleCoroutine(
            string bundlePath,
            string bundleInternalName,
            ManualLogSource logger)
        {
            AssetBundleCreateRequest request = AssetBundle.LoadFromFileAsync(bundlePath);
            yield return request;

            PreloadingBundlePaths.Remove(bundlePath);
            AssetBundle bundle = request.assetBundle;
            if (bundle == null)
            {
                logger?.LogWarning(
                    "[LCInteractionAnimationAPI] viewmodel.bundle_preload_failed: " +
                    $"path='{bundlePath}'.");
                yield break;
            }

            PreloadedBundles[bundlePath] = bundle;
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                logger?.LogInfo(
                    "[LCInteractionAnimationAPI] viewmodel.bundle_preload_completed: " +
                    $"path='{bundlePath}' internalName='{bundle.name}' expectedInternalName='{bundleInternalName}'.");
            }
        }

        private static AssetBundle FindLoadedBundle(string bundleInternalName, string bundlePath)
        {
            if (!string.IsNullOrWhiteSpace(bundlePath) &&
                PreloadedBundles.TryGetValue(bundlePath, out AssetBundle preloadedBundle) &&
                preloadedBundle != null)
            {
                return preloadedBundle;
            }

            foreach (AssetBundle loadedBundle in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (loadedBundle != null &&
                    !string.IsNullOrWhiteSpace(bundleInternalName) &&
                    string.Equals(loadedBundle.name, bundleInternalName, StringComparison.OrdinalIgnoreCase))
                {
                    return loadedBundle;
                }
            }

            return null;
        }

        private bool TryInstantiateViewmodel(InteractionAnimationManifest manifest, out string reason)
        {
            reason = string.Empty;

            GameObject prefab = viewmodelBundle.LoadAsset<GameObject>(manifest.localViewmodel.prefabAssetName);
            if (prefab == null)
            {
                reason = "viewmodel.prefab_missing:" + manifest.localViewmodel.prefabAssetName;
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] viewmodel.prefab_missing: " +
                    $"handle={context.Handle} prefab='{manifest.localViewmodel.prefabAssetName}'.");
                return false;
            }

            viewmodelController = viewmodelBundle.LoadAsset<RuntimeAnimatorController>(
                manifest.localViewmodel.controllerAssetName);
            if (viewmodelController == null)
            {
                reason = "viewmodel.controller_missing:" + manifest.localViewmodel.controllerAssetName;
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] viewmodel.controller_missing: " +
                    $"handle={context.Handle} controller='{manifest.localViewmodel.controllerAssetName}'.");
                return false;
            }

            Camera resolvedCamera;
            Transform cameraParent = ResolveCameraParent(out resolvedCamera);
            if (cameraParent == null)
            {
                reason = "viewmodel.camera_missing";
                return false;
            }

            viewmodelRoot = Object.Instantiate(prefab, cameraParent);
            StripUnspawnedNetworkingComponents(viewmodelRoot);
            viewmodelRoot.name = "Y4NGZ_Viewmodel_" + SafeObjectName(manifest.interactionId);
            viewmodelRoot.transform.localPosition = Vector3.zero;
            viewmodelRoot.transform.localRotation = Quaternion.identity;
            viewmodelRoot.transform.localScale = manifest.localViewmodel.localScale.ToUnityVector3();

            if (!TryAlignViewmodelToCameraAnchor(manifest, out reason))
                return false;

            viewmodelAnimator = viewmodelRoot.GetComponentInChildren<Animator>(true);
            if (viewmodelAnimator == null)
                viewmodelAnimator = viewmodelRoot.AddComponent<Animator>();

            viewmodelAnimator.runtimeAnimatorController = viewmodelController;
            viewmodelAnimator.applyRootMotion = false;
            viewmodelAnimator.enabled = true;
            viewmodelAnimator.Rebind();
            // Rebind destroyed the Animation Rigging playable graph. The authored viewmodel clips
            // drive IK targets that only move the arm bones through that graph, so rebuild and
            // evaluate the viewmodel's RigBuilder here (mirrors the proven live-body sequence).
            RebuildViewmodelRigBuilders();
            viewmodelAnimator.Update(0f);
            EvaluateViewmodelRigBuilders();

            ApplyViewmodelRendererVisibility(manifest);
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                context.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] local_viewmodel.instantiated: " +
                    $"handle={context.Handle} prefab='{manifest.localViewmodel.prefabAssetName}' " +
                    $"controller='{manifest.localViewmodel.controllerAssetName}' camera='{cameraParent.name}'.");
            }
            return true;
        }

        private Transform ResolveCameraParent(out Camera camera)
        {
            camera = context?.Request?.Player != null
                ? context.Request.Player.gameplayCamera
                : null;
            if (camera != null)
                return camera.transform;

            camera = Camera.main;
            return camera != null ? camera.transform : null;
        }

        private bool TryAlignViewmodelToCameraAnchor(
            InteractionAnimationManifest manifest,
            out string reason)
        {
            reason = string.Empty;
            if (viewmodelRoot == null || manifest?.localViewmodel == null)
            {
                reason = "viewmodel.camera_anchor_context_missing";
                return false;
            }

            string anchorPath = manifest.localViewmodel.cameraAnchorPath ?? string.Empty;
            Transform anchor = viewmodelRoot.transform.Find(anchorPath);
            if (anchor == null)
            {
                reason = "viewmodel.camera_anchor_missing:" + anchorPath;
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] local_viewmodel.anchor_missing: " +
                    $"handle={context.Handle} anchorPath='{anchorPath}'.");
                return false;
            }

            Vector3 anchorRootLocalPosition = viewmodelRoot.transform.InverseTransformPoint(anchor.position);
            Quaternion anchorRootLocalRotation =
                Quaternion.Inverse(viewmodelRoot.transform.rotation) * anchor.rotation;
            Quaternion targetLocalRotation = Quaternion.Euler(
                manifest.localViewmodel.cameraLocalEuler.ToUnityVector3());
            viewmodelRoot.transform.localRotation =
                targetLocalRotation * Quaternion.Inverse(anchorRootLocalRotation);
            Vector3 anchorOffset = viewmodelRoot.transform.localRotation *
                Vector3.Scale(anchorRootLocalPosition, viewmodelRoot.transform.localScale);
            viewmodelRoot.transform.localPosition =
                manifest.localViewmodel.cameraLocalPosition.ToUnityVector3() - anchorOffset;

            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                context.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] local_viewmodel.anchor_aligned: " +
                    $"handle={context.Handle} anchorPath='{anchorPath}' path='{GetTransformPath(anchor)}' " +
                    $"anchorRootLocalPosition={FormatVector(anchorRootLocalPosition)} " +
                    $"anchorRootLocalEuler={FormatVector(anchorRootLocalRotation.eulerAngles)} " +
                    $"targetLocalPosition={FormatVector(manifest.localViewmodel.cameraLocalPosition)} " +
                    $"targetLocalEuler={FormatVector(manifest.localViewmodel.cameraLocalEuler)} " +
                    $"rootLocalPosition={FormatVector(viewmodelRoot.transform.localPosition)} " +
                    $"rootLocalEuler={FormatVector(viewmodelRoot.transform.localEulerAngles)} " +
                    $"rootLocalScale={FormatVector(viewmodelRoot.transform.localScale)}.");
            }
            return true;
        }

        private void ApplyViewmodelRendererVisibility(InteractionAnimationManifest manifest)
        {
            if (viewmodelRoot == null || manifest.localViewmodel == null)
                return;

            Renderer[] renderers = viewmodelRoot.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null)
                    continue;

                string rendererPath = GetRelativeTransformPath(
                    viewmodelRoot.transform, renderer.transform);
                if (ShouldHide(manifest.localViewmodel.prefabRenderersToHide, rendererPath))
                    renderer.enabled = false;

                if (ShouldHide(manifest.localViewmodel.prefabRenderersToShow, rendererPath))
                    renderer.enabled = true;
            }
        }

        private void HideLiveFirstPersonRenderers()
        {
            if (context?.Request?.Player == null || context.Manifest == null)
                return;

            if (!context.Manifest.localViewmodel.hideVanillaFirstPersonArms)
                return;

            GameNetcodeStuff.PlayerControllerB player = context.Request.Player;
            var alreadyHidden = new HashSet<Renderer>();
            HideRendererIfPresent(player.thisPlayerModelArms, alreadyHidden);

            retargetingCustomViewModel = false;
            if (CustomSuitSettings.EnableCompatibility &&
                CustomSuitSettings.RetargetDedicatedViewmodels &&
                ExternalPlayerModelBridge.HasActiveCustomViewModel(player) &&
                TrySuppressPrefabArmRenderersForCustomRetargeting(viewmodelRoot, alreadyHidden))
            {
                retargetingCustomViewModel = true;
                return;
            }

            // Hide ModelReplacementAPI / LethalVRM replacement first-person viewmodel renderers
            // so dedicated local viewmodels never draw four arms alongside custom player models.
            HideExternalReplacementViewmodelRenderers(player, alreadyHidden);
        }

        private void HideRendererIfPresent(Renderer renderer, HashSet<Renderer> alreadyHidden)
        {
            if (renderer == null || !alreadyHidden.Add(renderer))
                return;

            hiddenRenderers.Add(RendererState.Capture(renderer));
            renderer.enabled = false;
            if (InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled)
            {
                context.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] local_viewmodel.renderer_hidden: " +
                    $"handle={context.Handle} renderer='{renderer.name}'.");
            }
        }

        private void HideExternalReplacementViewmodelRenderers(
            GameNetcodeStuff.PlayerControllerB player,
            HashSet<Renderer> alreadyHidden)
        {
            if (player == null)
                return;

            try
            {
                MonoBehaviour[] components = player.GetComponents<MonoBehaviour>();
                for (int i = 0; i < components.Length; i++)
                {
                    MonoBehaviour component = components[i];
                    if (component == null)
                        continue;

                    Type type = component.GetType();
                    if (InheritsFromTypeNamed(type, "ModelReplacement.BodyReplacementBase"))
                    {
                        GameObject replacementViewModel = ReadGameObjectMember(
                            component, type, "replacementViewModel");
                        if (replacementViewModel != null)
                        {
                            Renderer[] renderers =
                                replacementViewModel.GetComponentsInChildren<Renderer>(true);
                            for (int r = 0; r < renderers.Length; r++)
                                HideRendererIfPresent(renderers[r], alreadyHidden);
                        }
                    }
                    else if (type.FullName != null &&
                             type.FullName.IndexOf("LethalVRM", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        GameObject vrmViewModel =
                            ReadGameObjectMember(component, type, "firstPersonModel") ??
                            ReadGameObjectMember(component, type, "viewModel");
                        if (vrmViewModel != null)
                        {
                            Renderer[] renderers =
                                vrmViewModel.GetComponentsInChildren<Renderer>(true);
                            for (int r = 0; r < renderers.Length; r++)
                                HideRendererIfPresent(renderers[r], alreadyHidden);
                        }
                    }
                }
            }
            catch { }
        }

        private static bool InheritsFromTypeNamed(Type type, string fullName)
        {
            for (Type current = type; current != null; current = current.BaseType)
            {
                if (string.Equals(current.FullName, fullName, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static GameObject ReadGameObjectMember(object instance, Type type, string memberName)
        {
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic;
            for (Type current = type; current != null; current = current.BaseType)
            {
                System.Reflection.FieldInfo field = current.GetField(memberName, flags);
                if (field != null && field.GetValue(instance) is GameObject fieldObj)
                    return fieldObj;
                System.Reflection.PropertyInfo prop = current.GetProperty(memberName, flags);
                if (prop != null && prop.GetIndexParameters().Length == 0 &&
                    prop.GetValue(instance, null) is GameObject propObj)
                {
                    return propObj;
                }
            }
            return null;
        }

        private static void StripUnspawnedNetworkingComponents(GameObject root)
        {
            if (root == null)
                return;

            // Dedicated local viewmodels live under gameplayCamera (a child of the spawned player
            // root). Leaving unspawned NetworkObject / NetworkBehaviour components on them corrupts
            // Unity Netcode join synchronization.
            Component[] components = root.GetComponentsInChildren<Component>(true);
            for (int i = components.Length - 1; i >= 0; i--)
            {
                Component component = components[i];
                if (component == null)
                    continue;
                Type type = component.GetType();
                if (InheritsFromTypeNamed(type, "Unity.Netcode.NetworkBehaviour"))
                {
                    try { Object.DestroyImmediate(component); } catch { }
                }
            }
            components = root.GetComponentsInChildren<Component>(true);
            for (int i = components.Length - 1; i >= 0; i--)
            {
                Component component = components[i];
                if (component == null)
                    continue;
                if (string.Equals(component.GetType().FullName, "Unity.Netcode.NetworkObject", StringComparison.Ordinal))
                {
                    try { Object.DestroyImmediate(component); } catch { }
                }
            }
        }

        private void RestoreLiveFirstPersonRenderers()
        {
            for (int i = hiddenRenderers.Count - 1; i >= 0; i--)
                hiddenRenderers[i].Restore();
        }

        private void DestroyViewmodel()
        {
            if (viewmodelRoot != null)
                Object.Destroy(viewmodelRoot);

            viewmodelRoot = null;
            viewmodelAnimator = null;
            viewmodelController = null;
        }

        private void ReleaseViewmodelBundle()
        {
            if (viewmodelBundle != null && ownsViewmodelBundle)
                viewmodelBundle.Unload(false);

            viewmodelBundle = null;
            ownsViewmodelBundle = false;
        }

        private void CleanupFailedStart()
        {
            RestoreLiveFirstPersonRenderers();
            DestroyViewmodel();
            ReleaseViewmodelBundle();
            ExternalPlayerModelBridge.UnregisterSession(this);
            customSuitState = null;
            retargetingCustomViewModel = false;
            context = null;
            active = false;
        }

        private void UpdateCustomViewmodelRegistration()
        {
            if (!retargetingCustomViewModel || !active || viewmodelRoot == null)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || !CustomSuitSettings.EnableCompatibility || !CustomSuitSettings.RetargetDedicatedViewmodels)
                return;

            if (customSuitState == null)
                customSuitState = new ActiveCustomSuitSessionState { Owner = this };

            customSuitState.Player = player;
            customSuitState.FirstPersonArmsWeight = 1f;
            customSuitState.FullBodyWeight = 0f;
            customSuitState.CustomArmsSourceRoot = viewmodelRoot.transform;
            customSuitState.PrimaryProp = null;
            customSuitState.BodyCopyProp = null;
            customSuitState.AttachBonePath = string.Empty;
            ExternalPlayerModelBridge.RegisterOrUpdateSession(customSuitState);
        }

        private bool TrySuppressPrefabArmRenderersForCustomRetargeting(
            GameObject root,
            HashSet<Renderer> alreadyHidden)
        {
            if (root == null)
                return false;

            Transform rootTf = root.transform;
            bool hasLeftHand = TryFindChildRecursive(rootTf, "hand.L", out _);
            bool hasRightHand = TryFindChildRecursive(rootTf, "hand.R", out _);
            bool hasLeftLower = TryFindChildRecursive(rootTf, "arm.L_lower", out _) ||
                TryFindChildRecursive(rootTf, "forearm.L", out _);
            bool hasRightLower = TryFindChildRecursive(rootTf, "arm.R_lower", out _) ||
                TryFindChildRecursive(rootTf, "forearm.R", out _);
            if (!hasLeftHand || !hasRightHand || !hasLeftLower || !hasRightLower)
                return false;

            SkinnedMeshRenderer[] skinned = root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            int hiddenArmMeshes = 0;
            for (int i = 0; i < skinned.Length; i++)
            {
                SkinnedMeshRenderer smr = skinned[i];
                if (smr == null || !smr.enabled)
                    continue;
                if (IsPrimarilyArmSkinnedRenderer(smr))
                {
                    HideRendererIfPresent(smr, alreadyHidden);
                    hiddenArmMeshes++;
                }
            }

            return hiddenArmMeshes > 0;
        }

        private static bool IsPrimarilyArmSkinnedRenderer(SkinnedMeshRenderer smr)
        {
            Transform[] bones = smr.bones;
            if (bones == null || bones.Length == 0)
                return false;

            int armBoneCount = 0;
            int validCount = 0;
            for (int i = 0; i < bones.Length; i++)
            {
                Transform b = bones[i];
                if (b == null)
                    continue;
                validCount++;
                string n = b.name ?? string.Empty;
                if (n.StartsWith("arm.", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("forearm.", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("upper_arm.", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("shoulder.", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("hand.", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("finger", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n, "spine.003", StringComparison.OrdinalIgnoreCase))
                {
                    armBoneCount++;
                }
            }

            return validCount > 0 && armBoneCount * 2 >= validCount;
        }

        private static bool ShouldHide(string[] rendererHints, string value)
        {
            if (rendererHints == null)
                return false;

            for (int i = 0; i < rendererHints.Length; i++)
            {
                if (string.Equals(rendererHints[i], value, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool TryFindChildRecursive(
            Transform root,
            string childName,
            out Transform child)
        {
            child = null;
            if (root == null || string.IsNullOrWhiteSpace(childName))
                return false;

            if (string.Equals(root.name, childName, StringComparison.OrdinalIgnoreCase))
            {
                child = root;
                return true;
            }

            for (int i = 0; i < root.childCount; i++)
            {
                if (TryFindChildRecursive(root.GetChild(i), childName, out child))
                    return true;
            }

            return false;
        }

        private static bool TryResolveBundlePath(
            string bundleFileName,
            string assetRootPath,
            out string resolvedPath,
            out string reason)
        {
            return InteractionAnimationAssetPathResolver.TryResolveBundlePath(
                bundleFileName,
                assetRootPath,
                out resolvedPath,
                out reason);
        }

        private static string SafeObjectName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "interaction";

            char[] chars = value.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (!char.IsLetterOrDigit(chars[i]) && chars[i] != '_' && chars[i] != '-')
                    chars[i] = '_';
            }

            return new string(chars);
        }

        private static string GetRelativeTransformPath(Transform root, Transform transform)
        {
            if (root == null || transform == null)
                return string.Empty;
            if (ReferenceEquals(root, transform))
                return string.Empty;

            var names = new List<string>();
            Transform current = transform;
            while (current != null && !ReferenceEquals(current, root))
            {
                names.Add(current.name);
                current = current.parent;
            }
            if (current == null)
                return string.Empty;
            names.Reverse();
            return string.Join("/", names.ToArray());
        }
        private static string GetTransformPath(Transform transform)
        {
            if (transform == null)
                return "<null>";

            var names = new List<string>();
            Transform current = transform;
            while (current != null && names.Count < 48)
            {
                names.Add(current.name);
                current = current.parent;
            }

            names.Reverse();
            return string.Join("/", names.ToArray());
        }

        private static string FormatVector(Vector3 value)
        {
            return "(" +
                   FormatFloat(value.x) + "," +
                   FormatFloat(value.y) + "," +
                   FormatFloat(value.z) + ")";
        }

        private static string FormatVector(
            InteractionAnimationVector3 value)
        {
            return "(" +
                   FormatFloat(value.x) + "," +
                   FormatFloat(value.y) + "," +
                   FormatFloat(value.z) + ")";
        }

        private static string FormatFloat(float value)
        {
            if (float.IsNaN(value))
                return "NaN";

            if (float.IsPositiveInfinity(value))
                return "Infinity";

            if (float.IsNegativeInfinity(value))
                return "-Infinity";

            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private readonly struct RendererState
        {
            private readonly Renderer renderer;
            private readonly bool enabled;

            private RendererState(Renderer renderer, bool enabled)
            {
                this.renderer = renderer;
                this.enabled = enabled;
            }

            internal static RendererState Capture(Renderer renderer)
            {
                return new RendererState(renderer, renderer != null && renderer.enabled);
            }

            internal void Restore()
            {
                if (renderer != null)
                    renderer.enabled = enabled;
            }
        }
    }
}
