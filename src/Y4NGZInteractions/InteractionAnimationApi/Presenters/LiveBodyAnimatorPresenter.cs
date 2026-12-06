using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Stopwatch = System.Diagnostics.Stopwatch;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;
using Y4NGZInteractions.InteractionAnimationApi.Authoring;

namespace Y4NGZInteractions.InteractionAnimationApi.Presenters
{
    /// <summary>
    /// LC-native first-person presenter: plays an authored LC-metarig controller directly on
    /// <c>PlayerControllerB.playerBodyAnimator</c>, the same animator vanilla uses for held-item
    /// and emote animations. The visible arms stay LC's real <c>thisPlayerModelArms</c>, kept
    /// camera-matched by vanilla code. No duplicate rig, no per-frame transform copying.
    /// </summary>
    internal sealed class LiveBodyAnimatorPresenter :
        IInteractionPresenter,
        IInteractionPostAnimationFrameSource,
        IInteractionPreflightCleanup,
        IInteractionPlaybackSpeedControl,
        IInteractionPresentationAccessors
    {
        private const float CameraDisplacementGuardThreshold = 1.25f;
        private const float CameraRotationResidueThresholdDegrees = 0.02f;
        private const float CameraDriftHealThresholdMeters = 0.02f;
        private const float CameraHorizontalRestToleranceMeters = 0.15f;
        // Vanilla crouched viewpoint: player-local camera Y ~1.17 versus the standing rest
        // height carried in VanillaCameraPlayerLocalRestExpectation.y (2.351).
        private const float VanillaCameraCrouchedPlayerLocalRestHeight = 1.17f;
        private const float StanceViewpointHeightToleranceMeters = 0.15f;
        // Residue tolerance for the gameplay camera's own local position. It is a CHILD of the
        // camera container and vanilla never rewrites its local position, so anything this
        // controller leaves there is permanent. 1 mm is well inside float noise on the chain.
        private const float CameraChainLocalResidueToleranceMeters = 0.001f;
        private const double PlaybackRateSampleIntervalSeconds = 1d;
        private const double PlaybackRateMinimumSampleSeconds = 0.05d;
        // Vanilla glides the camera between the stand and crouch heights over roughly a
        // quarter second after isCrouching flips, so the mismatch must persist in WALL TIME
        // past that glide before it is treated as a desynced viewpoint. A tick count made the
        // guard fire after only ~0.2 seconds on high-refresh-rate clients.
        private const float StanceViewpointMismatchSecondsRequired = 0.5f;
        // Max wall-time window the baseline capture may wait for an in-flight crouch glide to land.
        // Vanilla's glide runs ~0.25-0.30s regardless of FPS; using seconds avoids exhausting a
        // 4-frame counter in 33 ms on 120+ FPS clients.
        private const float CameraBaselineDeferralMaxSeconds = 0.35f;
        private const float RemoteTeleportDeltaClampMeters = 2.0f;
        // Remote-player locomotion thresholds. Vanilla never replicates isWalking/isSprinting
        // (both are written only inside the owner-gated block of PlayerControllerB.Update), and
        // a remote body is moved by assigning transform.localPosition — CharacterController
        // .velocity therefore stays zero on observers. Speed is measured from the replicated
        // localPosition delta instead. Vanilla walk lands near 3.6-4 m/s, crouch-walk near
        // 2.4 m/s (movementSpeed / 1.5), and sprint approaches 8 m/s (sprintMultiplier lerps
        // to 2.25), so the sprint gate sits clear of a loaded walk on either side. Enter/exit
        // pairs give hysteresis: a single noisy sample must not chatter an animator Bool.
        private const float RemoteWalkEnterSpeed = 0.35f;
        private const float RemoteWalkExitSpeed = 0.15f;
        private const float RemoteSprintEnterSpeed = 5.5f;
        private const float RemoteSprintExitSpeed = 4.5f;
        private const float RemoteSpeedSmoothingPerSecond = 12f;
        private const string VanillaStartCrouchingTrigger = "startCrouching";
        private const string VanillaCrouchingBool = "crouching";
        private const string CameraDisplacementGuardBaselineSource =
            "try_start_pre_controller";
        // Vanilla standing rest, measured in the PLAYER-LOCAL frame every guard reading uses
        // (player.transform.InverseTransformPoint(gameplayCamera.position)). #41: the earlier
        // value (0, 2.351, -0.3545) was measured while the metarig root carried the poisoned
        // crouch capture (#37, -0.184 in metarig-parent z = -0.368 here); the round-17b probe
        // and the round-18c seam logger both read (0, 2.351, +0.0135) at a healthy idle. The old
        // value made the start-side drift heal fire on every healthy session (displacement
        // 0.368) and the crouched-exit horizontal fallback shove the camera 0.37 m back.
        private static readonly Vector3 VanillaCameraPlayerLocalRestExpectation =
            new Vector3(0f, 2.351f, 0.0135f);
        private static readonly Vector3 VanillaCameraContainerLocalRestEuler =
            new Vector3(90f, 359.8182f, 0f);

        // The arms metarig's standing rest is NOT a constant here: the authored parent-local
        // height is 2.103999 (Idle1/CrouchDown t=0 key it; the prefab default matches), and the
        // 2.3599 rounds 5-7 measured was the same pose read PLAYER-locally through the 1.1216
        // parent scale. The metarig stance enforcement reads the parent-local rest from the
        // per-player pristine camera-chain baseline instead of hardcoding either number.

        // Base Layer state hashes on the swapped (faithful vanilla copy) controller. The crouch
        // cluster is the set the "crouching" Bool can exit but only the "startCrouching" trigger
        // can enter, so the resync policy needs to recognise it by hash every tick.
        private static readonly int VanillaCrouchDownStateHash =
            Animator.StringToHash("CrouchDown");
        private static readonly int VanillaCrouchIdleStateHash =
            Animator.StringToHash("CrouchIdle");
        private static readonly int VanillaCrouchWalkStateHash =
            Animator.StringToHash("CrouchWalk");

        // Pre-hashed so the base-layer state-change log can name the state that ejected the
        // session from the crouch cluster instead of printing a bare hash.
        private static readonly Dictionary<int, string> VanillaBaseLayerStateNames =
            BuildVanillaBaseLayerStateNames();

        private static Dictionary<int, string> BuildVanillaBaseLayerStateNames()
        {
            // All 15 Base Layer states read from the vanilla metarig.controller asset (the
            // swapped shell's base layer is a byte-identical copy). "WalkSideways" is the state
            // earlier rounds logged as the bare hash 951932154 and misread as an item-grab
            // state. "Jumping"/"ShortFallLanding" are trigger PARAMETERS, not states, but stay
            // mapped in case a third-party controller uses them as state names.
            string[] names =
            {
                "Idle1",
                "Walk",
                "Walk 0",
                "WalkSideways",
                "WalkHindered",
                "LimpWalk",
                "Sprint",
                "CrouchDown",
                "CrouchIdle",
                "CrouchWalk",
                "Jump",
                "Jumping",
                "FallNoJump",
                "JumpLand",
                "ShortFallLanding",
                "ClimbLadder",
                "PushLever"
            };
            Dictionary<int, string> map = new Dictionary<int, string>(names.Length);
            foreach (string name in names)
                map[Animator.StringToHash(name)] = name;
            return map;
        }

        // Keep animation bundles resident after their first use. Re-loading and decompressing
        // the gun controller + clip pack synchronously in EquipItem measured 378-398 ms in the
        // game log. AssetBundle.GetAllLoadedAssetBundles lets later sessions reuse these; this
        // set gives plugin shutdown one explicit owner for unloading them.
        private static readonly HashSet<AssetBundle> RetainedBundles = new HashSet<AssetBundle>();
        private static readonly Dictionary<string, AssetBundle> RetainedBundlesByPath =
            new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
        private static bool xrActiveResolved;
        private static Func<bool> xrDeviceActiveReader;
        private static bool visorHierarchyLogged;
        private readonly List<RigBuilderState> suppressedRigBuilders = new List<RigBuilderState>();
        private readonly List<ExternalCameraRendererProbe> externalCameraRendererProbes =
            new List<ExternalCameraRendererProbe>();

        private InteractionAnimationContext context;
        private Animator bodyAnimator;
        private AssetBundle bundle;
        private string bundleResolvedPath;
        private bool ownsBundle;
        private AssetBundle clipPackBundle;
        private string clipPackBundleResolvedPath;
        private bool ownsClipPackBundle;
        private RuntimeAnimatorController appliedController;
        private AnimatorOverrideController ownedOverrideController;
        private AnimatorStateSnapshot snapshot;
        private TransformPoseSnapshot rigControlPoseSnapshot;
        private Transform rigControlRoot;
        private InteractionAnimationApiRestoreDiagnostics.ThirdPersonRigPoseSnapshot
            thirdPersonRigControlPoseSnapshot;
        private TransformPoseSnapshot scopedThirdPersonPoseSnapshot;
        private TransformPoseSnapshot scopedFirstPersonPoseSnapshot;
        private bool rigEvaluateMethodMissingLogged;
        private int fullBodyLayerIndex = -1;
        private int firstPersonLayerIndex = -1;
        private float elapsedSeconds;
        private MidSessionSampleTargets midSessionTargets;
        private float nextMidSessionSampleAtSeconds;
        private float nextDiagnosticsAtSeconds;
        private float nextTransformChainDiagnosticsAtSeconds;
        private int lastTransformChainDiagnosticsFrame = -1;
        private bool transformChainDiagnosticsSubscribed;
        private bool externalCameraPresentationDiagnosticsSubscribed;
        private int lastExternalCameraPresentationFrame = -1;
        private int lastExternalCameraPresentationSignature;
        private bool hasExternalCameraPresentationSignature;
        private bool externalCameraPresentationSampleFailureLogged;
        private bool visorHardGlueSubscribed;
        private Transform visorHardGlueVisor;
        private Transform visorHardGlueTarget;
        private bool visorHardGlueAppliedLogged;
        private bool visorHardGlueParkedLogged;
        private Transform rightArmIkTarget;
        private Transform leftArmIkTarget;
        private Transform rightHandBone;
        private Transform rightShoulderBone;
        private GameObject propInstance;
        private GameObject propLoadedPrefab;
        private Transform propBodyAttachBone;
        private Transform propArmsAttachBone;
        private readonly LocalBodyPropCopy propBodyCopy = new LocalBodyPropCopy();
        private ActiveCustomSuitSessionState customSuitState;
        private AnimatorCullingMode? savedCustomSuitCullingMode;
        private bool propReleased;
        private bool exitRequested;
        private float exitElapsedSeconds;
        private float exitDurationSeconds;
        private InteractionLayerWeights layerWeights;
        private InteractionAnimationViewer viewer;
        private int lastMovementValue = -1;
        private CrouchStateResyncDebounce crouchStateResyncDebounce;
        private int lastBaseLayerStateHash;
        private bool hasLastBaseLayerStateHash;
        private int crouchStateResyncCount;
        private bool playbackRateHasBaseline;
        private int playbackRateLayerIndex = -1;
        private int playbackRateFullPathHash;
        private int playbackRateShortNameHash;
        private float playbackRateBaselineNormalizedTime;
        private long playbackRateBaselineTimestamp;
        private int playbackRateStateSegments;
        private double playbackRateMeasuredWallSeconds;
        private double playbackRateNormalizedCycles;
        private double playbackRateClipSeconds;
        private int playbackRateCompletedCycles;
        private bool playbackRateFailureLogged;
        private Vector3 cameraPlayerLocalPositionAtStart;
        private bool hasCameraPlayerLocalBaseline;
        private float gameplayCameraLocalYawAtStart;
        private float gameplayCameraLocalRollAtStart;
        private bool hasGameplayCameraLocalRotationBaseline;
        private float cameraBaselineDisplacementFromVanillaRest;
        private bool cameraGuardPreExistingDisplacementDetected;
        private bool cameraGuardBaselineContaminated;
        private bool consumerOwnedCameraLogged;
        private bool cameraGuardPreExistingSuppressionLogged;
        private bool cameraGuardVanillaRestEnvelopeSuppressionLogged;
        private bool cameraGuardEvaluationUnavailableLogged;
        private float stanceViewpointMismatchSeconds;
        private bool stanceViewpointLastCrouchState;
        private bool hasStanceViewpointLastCrouchState;
        private bool stanceViewpointGuardExemptLogged;
        // Set when the displacement guard (magnitude or stance-mismatch half) is what ended the
        // session. The restore seam reads it: a guard stop means the camera is already at a
        // wrong height, so the "legitimately displaced" skip must not preserve that height.
        private bool cameraGuardRequestedStop;
        // Baseline capture deferral: a capture taken mid crouch-glide memorizes an intermediate
        // height that then becomes the next session's starting point.
        private float cameraBaselineDeferredSecondsRemaining;
        private bool cameraBaselineDeferralLogged;
        private bool hasLastSyncedCrouchState;
        private bool lastSyncedCrouchState;
        private int lastLocomotionSyncSignature = -1;
        private int locomotionStateFrame = -1;
        private LocomotionState locomotionStateCache;
        private Vector3 remoteLocomotionLastLocalPosition;
        private float remoteLocomotionLastSampleTime;
        private bool hasRemoteLocomotionSample;
        private float remoteLocomotionSmoothedSpeed;
        private bool remoteLocomotionWalking;
        private bool remoteLocomotionSprinting;
        private LocalCameraPositionStabilizer cameraPositionStabilizer;
        // Survive the context teardown so the pin's deferred release can still log its tripwire.
        private BepInEx.Logging.ManualLogSource pinReleaseLogger;
        private string pinReleaseHandle;
        private LocalCameraRotationStabilizer cameraRotationStabilizer;
        private bool specialAnimationAutoStopExemptLogged;
        private InteractionAnimationStopReason? requestedStopReason;
        private bool active;
        // True only while StopForSuspend runs Stop.
        private bool stoppingForSuspend;

        public InteractionAnimationStopReason? RequestedStopReason => requestedStopReason;

        public bool HasResourceOwnership => active && bodyAnimator != null &&
            appliedController != null &&
            bodyAnimator.runtimeAnimatorController == appliedController;

        InteractionAnimationViewer IInteractionPostAnimationFrameSource.Viewer => viewer;

        float IInteractionPostAnimationFrameSource.SessionWeight =>
            layerWeights != null ? layerWeights.SessionWeight : 0f;

        public Transform PrimaryPropTransform => propInstance != null ? propInstance.transform : null;

        public Transform SecondaryPropTransform =>
            propBodyCopy.CopyObject != null ? propBodyCopy.CopyObject.transform : null;

        public Transform ViewmodelRootTransform => null;

        public void AbortPreflight()
        {
            if (active)
                return;
            CleanupFailedStart();
        }

        public bool TrySetPlaybackSpeed(float speed)
        {
            if (!active || bodyAnimator == null || float.IsNaN(speed) ||
                float.IsInfinity(speed) || speed < 0f)
            {
                return false;
            }
            try
            {
                bodyAnimator.speed = speed;
                if (propInstance != null)
                {
                    Animator propAnimator = propInstance.GetComponentInChildren<Animator>(true);
                    if (propAnimator != null)
                        propAnimator.speed = speed;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private ManualLogSource RestoreLogger =>
            context?.Logger ?? InteractionAnimationApiRestoreDiagnostics.StaticLogger;

        private static bool TelemetryLoggingEnabled =>
            InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled;

        private static bool SeamLoggingEnabled =>
            InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled;

        internal static bool TryPreloadBundles(
            InteractionAnimationManifest manifest,
            string assetRootPath,
            ManualLogSource logger,
            out string reason)
        {
            reason = string.Empty;
            InteractionAnimationManifest.BodyManifest body = manifest?.body;
            if (body == null || !body.enabled)
                return true;

            if (!TryPreloadBundle(manifest.bundleInternalName, body.bundleFileName, assetRootPath,
                    "controller", out AssetBundle controllerBundle, out reason))
                return false;

            RuntimeAnimatorController controller = null;
            if (!string.IsNullOrWhiteSpace(body.controllerAssetName))
                controller = controllerBundle.LoadAsset<RuntimeAnimatorController>(body.controllerAssetName);
            if (controller == null)
            {
                reason = "live_body.preload_controller_missing:" + body.controllerAssetName;
                return false;
            }

            InteractionAnimationManifest.ClipPackManifest pack = body.clipPack;
            AssetBundle propBundle = controllerBundle;
            if (pack != null && pack.enabled)
            {
                if (!TryPreloadBundle(pack.bundleInternalName, pack.bundleFileName, assetRootPath,
                        "clip_pack", out AssetBundle clipBundle, out reason))
                    return false;
                propBundle = clipBundle;

                if (pack.overrides != null)
                {
                    for (int i = 0; i < pack.overrides.Length; i++)
                    {
                        string clipName = pack.overrides[i]?.clip;
                        if (string.IsNullOrWhiteSpace(clipName))
                            continue;
                        if (clipBundle.LoadAsset<AnimationClip>(clipName) == null)
                        {
                            reason = "live_body.preload_clip_missing:" + clipName;
                            return false;
                        }
                    }
                }

            }

            if (body.prop != null && body.prop.enabled &&
                !string.IsNullOrWhiteSpace(body.prop.prefabAssetName) &&
                propBundle.LoadAsset<GameObject>(body.prop.prefabAssetName) == null)
            {
                reason = "live_body.preload_prop_missing:" + body.prop.prefabAssetName;
                return false;
            }

            if (TelemetryLoggingEnabled) logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.preloaded: " +
                $"interaction='{manifest.interactionId}' controller='{controller.name}'.");
            return true;
        }

        private static bool TryPreloadBundle(
            string internalName,
            string fileName,
            string assetRootPath,
            string role,
            out AssetBundle loaded,
            out string reason)
        {
            loaded = null;
            reason = string.Empty;

            // Validate consumer-root confinement before considering a same-name loaded bundle.
            // Cache reuse must never let an escaping manifest path bypass the root contract.
            if (!TryResolveBundlePath(fileName, assetRootPath, out string path, out reason))
            {
                reason = "live_body.preload_" + role + "_bundle_rejected:" + reason;
                return false;
            }

            if (!string.IsNullOrWhiteSpace(path) &&
                RetainedBundlesByPath.TryGetValue(path, out AssetBundle cachedByPath) &&
                cachedByPath != null)
            {
                loaded = cachedByPath;
                return true;
            }

            if (!string.IsNullOrWhiteSpace(internalName))
            {
                foreach (AssetBundle candidate in AssetBundle.GetAllLoadedAssetBundles())
                {
                    if (candidate != null &&
                        string.Equals(candidate.name, internalName, StringComparison.OrdinalIgnoreCase))
                    {
                        loaded = candidate;
                        if (!string.IsNullOrWhiteSpace(path))
                            RetainedBundlesByPath[path] = candidate;
                        return true;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                reason = "live_body.preload_" + role + "_bundle_missing:" + fileName;
                return false;
            }

            loaded = AssetBundle.LoadFromFile(path);
            if (loaded == null)
            {
                reason = "live_body.preload_" + role + "_bundle_load_failed:" + path;
                return false;
            }

            RetainedBundles.Add(loaded);
            RetainedBundlesByPath[path] = loaded;
            return true;
        }

        public bool TryPreflight(InteractionAnimationContext context, out string reason)
        {
            reason = string.Empty;
            InteractionAnimationManifest.BodyManifest body = context?.Manifest?.body;
            if (body == null || !body.enabled)
            {
                reason = "missing_body_manifest";
                return false;
            }
            if (context.Request?.Player == null ||
                context.Request.Player.playerBodyAnimator == null)
            {
                reason = "missing_body_animator";
                return false;
            }
            if (!TryPreloadBundles(
                    context.Manifest,
                    context.AssetRootPath,
                    context.Logger,
                    out reason))
            {
                return false;
            }
            if (body.prop != null && body.prop.enabled)
            {
                Transform root = context.Request.Player.playerModelArmsMetarig != null
                    ? context.Request.Player.playerModelArmsMetarig
                    : context.Request.Player.playerBodyAnimator.transform;
                if (ResolvePropAttachBone(root, body.prop) == null)
                {
                    reason = "live_body.prop_attach_bone_missing:" +
                        body.prop.attachBonePath;
                    return false;
                }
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
            InteractionAnimationManifest.BodyManifest body = manifest?.body;
            if (body == null || !body.enabled)
            {
                reason = "missing_body_manifest";
                return false;
            }

            if (context.Request?.Player == null || context.Request.Player.playerBodyAnimator == null)
            {
                reason = "missing_body_animator";
                return false;
            }

            // A blend still carrying the last stop's pose ends before any capture below.
            ExitPoseBlend.CancelForNewSession(context.Request.Player);

            this.context = context;
            bodyAnimator = context.Request.Player.playerBodyAnimator;
            // #660: Cancel any lingering deferred restore pin from a prior session on this camera
            // before capturing the baseline so Session B never stacks stabilizers or gets pulled by
            // Session A's 2-LateUpdate release window.
            if (IsLocalPlayer(context.Request.Player))
            {
                if (LocalCameraOwnedExternally)
                    LocalCameraPositionStabilizer.RelinquishVisorFollows();
                LocalCameraPositionStabilizer.CancelExistingPins(context.Request.Player.gameplayCamera);
            }
            // A new session supersedes any empty-hands watch still running from the last Stop.
            DisarmPostSessionWatcher();
            // This must be the first session-state capture: the guard reference represents the
            // camera before diagnostics, bundle work, or the authored controller can touch it.
            CaptureLocalCameraBaseline();
            CaptureScopedThirdPersonPose();
            SeamPhaseStopwatch seamTiming =
                InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled
                    ? new SeamPhaseStopwatch()
                    : null;
            InteractionAnimationApiRestoreDiagnostics.PrepareForLiveBodyStart(
                context.Request.Player);
            CaptureRigControlPose();
            CaptureThirdPersonRigControlPose();
            CaptureScopedFirstPersonPose(body);
            StartLocalCameraPositionStabilizer(body);
            StartLocalCameraRotationStabilizer();
            exitRequested = false;
            exitElapsedSeconds = 0f;
            exitDurationSeconds = 0f;
            layerWeights = null;
            double setupMs = LapMilliseconds(seamTiming);

            if (!TryLoadBundle(manifest, body, out reason))
            {
                CleanupFailedStart();
                return false;
            }
            double bundleLoadMs = LapMilliseconds(seamTiming);

            InteractionAnimationApiRestoreDiagnostics.NotifyRemoteRigProbeSessionBegin(
                context.Request.Player);
            CameraRotationSnapshot startCameraRotation = CaptureSeamCameraRotation("start");
            double cameraCaptureMs = LapMilliseconds(seamTiming);
            VisorPoseSnapshot startVisorPose = CaptureSeamVisorPose("start");
            double visorCaptureMs = LapMilliseconds(seamTiming);
            if (!TryApplyController(body, out reason))
            {
                CleanupFailedStart();
                return false;
            }
            double controllerSwapMs = LapMilliseconds(seamTiming);

            InteractionAnimationApiRestoreDiagnostics.NotifyLiveBodyAnimationRan(
                context.Request.Player);
            double ikProbeMs = 0d;
            if (!body.rebuildRigBuilders)
            {
                SuppressLiveRigBuilders();
            }
            else
            {
                // Build() bakes world-space IK link lengths and target offsets permanently. Sample
                // what it is about to read while the pre-build pose is still observable. The probe
                // is lapped separately so rigBuildMs stays a pure rig-build measurement.
                InteractionAnimationApiRestoreDiagnostics.LogIkBakeProbe(
                    context.Request.Player,
                    InteractionAnimationApiRestoreDiagnostics.IkBakeProbePhasePreStartBuild);
                ikProbeMs = LapMilliseconds(seamTiming);
                RebuildRigBuilders("start");
            }
            double rigBuildMs = LapMilliseconds(seamTiming);

            ReapplySeamCameraRotation(startCameraRotation, "start", animatorRestored: true);
            double cameraReapplyMs = LapMilliseconds(seamTiming);
            ReapplySeamVisorPose(startVisorPose, "start", animatorRestored: true);
            double visorReapplyMs = LapMilliseconds(seamTiming);

            // Controller evaluation above happens before a live RigBuilder rebuild. Evaluate
            // once more after the graph exists so no rendered frame observes uninitialized IK.
            try { bodyAnimator.Update(0f); } catch { }
            double animatorUpdateMs = LapMilliseconds(seamTiming);
            if (body.rebuildRigBuilders)
                EvaluateRigBuilders("start");
            double rigEvaluateMs = LapMilliseconds(seamTiming);
            ApplyLocalCameraPositionStabilizerNow();
            // #41: Start runs synchronously inside the consumer's Update, after vanilla's
            // Update-phase arms placement read the PRE-swap metarig. The swap, rig rebuild and
            // evaluations above moved the metarig; without this the arms container renders one
            // frame stale (Stop has always had this glue, Start never did). Owners first so the
            // glue reads a healthy chain.
            ApplySeamOwnersAndArmsGlue("start");

            if (InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                ResolveDiagnosticTransforms();
            double diagnosticsMs = LapMilliseconds(seamTiming);
            AttachPropIfConfigured();
            double propInstantiateMs = LapMilliseconds(seamTiming);
            InteractionAnimationApiRestoreDiagnostics.NotifyLiveBodyStarted(
                context.Request.Player,
                propInstance);
            elapsedSeconds = 0f;
            nextDiagnosticsAtSeconds = 0f;
            exitRequested = false;
            lastMovementValue = -1;
            ResetLocomotionStateResolution();
            ResetPlaybackRateProbe();
            requestedStopReason = null;
            active = true;
            UpdateCustomSuitSessionRegistration();
            if (IsLocalPlayer(context.Request.Player))
                ExternalPlayerModelBridge.SyncCustomViewModelFromVanillaArms(context.Request.Player);
            StartTransformChainDiagnostics();
            StartExternalCameraPresentationDiagnostics();
            StartLocalVisorHardGlue();
            double finalizeMs = LapMilliseconds(seamTiming);
            if (seamTiming != null)
            {
                context.Logger?.LogInfo(
                    "[RestoreSeam.timing] " +
                    $"phase='start' frame={Time.frameCount} handle={context.Handle} " +
                    $"totalMs={seamTiming.TotalMilliseconds:0.###} setupMs={setupMs:0.###} " +
                    $"bundleLoadMs={bundleLoadMs:0.###} cameraCaptureMs={cameraCaptureMs:0.###} " +
                    $"visorCaptureMs={visorCaptureMs:0.###} " +
                    $"controllerSwapMs={controllerSwapMs:0.###} ikProbeMs={ikProbeMs:0.###} " +
                    $"rigBuildMs={rigBuildMs:0.###} " +
                    $"cameraReapplyMs={cameraReapplyMs:0.###} visorReapplyMs={visorReapplyMs:0.###} " +
                    $"animatorUpdateMs={animatorUpdateMs:0.###} " +
                    $"rigEvaluateMs={rigEvaluateMs:0.###} diagnosticsMs={diagnosticsMs:0.###} " +
                    $"propInstantiateMs={propInstantiateMs:0.###} finalizeMs={finalizeMs:0.###}.");
            }
            if (TelemetryLoggingEnabled) context.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.started: " +
                $"handle={context.Handle} interaction='{manifest.interactionId}' " +
                $"controller='{appliedController.name}' animator='{bodyAnimator.name}' " +
                $"fullBodyLayer={fullBodyLayerIndex} firstPersonArmsLayer={firstPersonLayerIndex} " +
                $"rigBuildersSuppressed={suppressedRigBuilders.Count} " +
                $"preserveGameplayCamera={body.preserveGameplayCamera} " +
                $"stopOnGameplayCameraDisplacement={body.stopOnGameplayCameraDisplacement} " +
                $"stabilizeLocalCameraPosition={body.stabilizeLocalCameraPosition} " +
                $"localCameraOwnedExternally={body.localCameraOwnedExternally}.");
            // Session-start sample: the first mid-session frame, after every setup step above.
            StartMidSessionSampler();
            LogMidSessionSample("session_start");
            return true;
        }

        public void Tick(float deltaTime)
        {
            if (!active || bodyAnimator == null)
                return;

            // Another animation system took ownership after this session started. Yield on the
            // same frame and let Stop's expected-controller guard avoid restoring over it.
            if (appliedController != null && bodyAnimator.runtimeAnimatorController != appliedController)
            {
                requestedStopReason = InteractionAnimationStopReason.PresenterFailure;
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.ownership_lost: " +
                    $"handle={context.Handle} currentController='" +
                    $"{bodyAnimator.runtimeAnimatorController?.name ?? "<none>"}'.");
                return;
            }

            RetryDeferredCameraBaselineCapture(deltaTime);
            DetectUnsafeCameraDisplacement(deltaTime);
            if (requestedStopReason.HasValue)
                return;

            elapsedSeconds += deltaTime;
            ReleasePropIfDue();
            if (exitRequested)
                exitElapsedSeconds += Mathf.Max(0f, deltaTime);
            ApplyLayerWeights(deltaTime);
            EnsureDynamicCustomSuitBodyPropCopy();
            UpdateCustomSuitSessionRegistration();
            if (context?.Request?.Player != null && IsLocalPlayer(context.Request.Player))
                ExternalPlayerModelBridge.EnforceCustomViewModelHidesVanillaArms(context.Request.Player);
            // Vanilla writes "Walking"/"crouching"/"Jumping" only on state transitions, and it
            // enters crouch via the "startCrouching" trigger — which the snapshot machinery
            // never captures. Re-assert them every tick from live player state so a crouch or
            // stand during the session cannot leave the session animator (and the viewpoint it
            // drives) in the stale stance.
            //
            // This runs for remote players' sessions too. Vanilla drives a remote body by
            // CrossFading replicated animator STATE HASHES (UpdatePlayerAnimationClientRpc),
            // never by parameters — and those hashes belong to the owner's controller, so
            // Animator.HasState fails against a swapped session controller and nothing moves.
            // Parameters are the only path left, so a third-person session must drive them
            // itself or the swapped controller's locomotion never leaves idle.
            SyncVanillaLocomotionParameters("tick");
            // Parameters alone cannot get back into the crouch cluster: "crouching" only gates
            // the exits. Watch the Base Layer's actual state and re-fire "startCrouching" when
            // an AnyState edge has ejected a crouched session into the standing cluster.
            EvaluateBaseLayerStanceSync();
            DriveMovementParameter();
            SamplePlaybackRateProgression();
            DetectAutoStopConditions();
            LogFrameDiagnostics();
            LogPeriodicMidSessionSample();
        }

        // Live-body sessions yield to death, ladders, and foreign special animations. Configured
        // interactions may legitimately own the special-animation flag for the whole session.
        private void DetectAutoStopConditions()
        {
            if (requestedStopReason.HasValue)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null)
                return;

            try
            {
                if (player.inSpecialInteractAnimation || player.isPlayerDead || player.isClimbingLadder)
                {
                    string interactionId = context?.Manifest?.interactionId;
                    if (player.inSpecialInteractAnimation &&
                        !player.isPlayerDead &&
                        !player.isClimbingLadder &&
                        context?.Manifest?.body?.stopOnVanillaSpecialAnimation == false)
                    {
                        if (!specialAnimationAutoStopExemptLogged)
                        {
                            specialAnimationAutoStopExemptLogged = true;
                            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                                "[LCInteractionAnimationAPI] live_body.auto_stop_exempt: " +
                                $"handle={context.Handle} interaction='{interactionId}' " +
                                $"specialAnim={player.inSpecialInteractAnimation} " +
                                "action='continue_exempt'.");
                        }
                        return;
                    }

                    requestedStopReason = player.isPlayerDead
                        ? InteractionAnimationStopReason.PlayerDied
                        : InteractionAnimationStopReason.Interrupted;
                    if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                        "[LCInteractionAnimationAPI] live_body.auto_stop_requested: " +
                        $"handle={context.Handle} specialAnim={player.inSpecialInteractAnimation} " +
                        $"dead={player.isPlayerDead} ladder={player.isClimbingLadder}.");
                }
            }
            catch { }
        }

        /// <summary>
        /// True when the manifest declares that something outside this session owns the local
        /// camera — the session is itself a third-person presentation. Every camera-ownership
        /// behavior in this presenter exists to keep a first-person camera at rest, so all of
        /// them must stand down rather than fight the external owner for the same transform.
        /// </summary>
        private bool LocalCameraOwnedExternally =>
            context?.Manifest?.body?.localCameraOwnedExternally == true || IsXrDeviceActive();

        private static bool IsXrDeviceActive()
        {
            if (!xrActiveResolved)
            {
                xrActiveResolved = true;
                try
                {
                    Type xrSettingsType = Type.GetType(
                        "UnityEngine.XR.XRSettings, UnityEngine.XRModule");
                    System.Reflection.PropertyInfo prop = xrSettingsType?.GetProperty(
                        "isDeviceActive",
                        System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.Static);
                    if (prop != null && prop.PropertyType == typeof(bool))
                    {
                        xrDeviceActiveReader = (Func<bool>)Delegate.CreateDelegate(
                            typeof(Func<bool>), prop.GetGetMethod());
                    }
                }
                catch { }
            }

            try { return xrDeviceActiveReader != null && xrDeviceActiveReader(); }
            catch { return false; }
        }

        private bool PreserveGameplayCamera =>
            context?.Manifest?.body?.preserveGameplayCamera != false;

        private bool StopOnGameplayCameraDisplacement =>
            context?.Manifest?.body?.stopOnGameplayCameraDisplacement != false;

        private void CaptureLocalCameraBaseline()
        {
            CaptureLocalCameraBaseline(deferredRetry: false);
        }

        private void CaptureLocalCameraBaseline(bool deferredRetry)
        {
            if (!deferredRetry)
                ResetCameraDisplacementGuardState();
            if (LocalCameraOwnedExternally)
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.baseline_unavailable: " +
                    $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                    "reason='local_camera_owned_externally' " +
                    "action='guard_disabled_for_session'.");
                return;
            }

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            bool localPlayer = IsLocalPlayer(player);
            if (player == null || player.transform == null || !localPlayer ||
                player.gameplayCamera == null)
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.baseline_unavailable: " +
                    $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                    $"playerPresent={player != null} playerTransformPresent={player?.transform != null} " +
                    $"localPlayer={localPlayer} gameplayCameraPresent={player?.gameplayCamera != null} " +
                    "rotation_residue_available=False pre_existing_rotation_residue=False " +
                    "action='guard_disabled_for_session'.");
                return;
            }

            // Session-entry heal runs once per session, not on each deferred retry.
            if (!deferredRetry)
                ExternalCameraLocalOwner.ObservePreSessionCameraLocal(player);
            if (PreserveGameplayCamera && !deferredRetry)
                TryHealCameraDriftAtSessionEntry(player);

            Transform gameplayCameraTransform = player.gameplayCamera.transform;
            Vector3 candidateBaseline = player.transform.InverseTransformPoint(
                ExternalCameraLocalOwner.ChainWorldPosition(player));

            // A capture taken while vanilla is gliding the camera between the crouch and stand
            // heights memorizes an intermediate height that belongs to no stance. Wait a few
            // frames for the glide to land; if it has not landed by then, capture anyway but
            // flag the baseline so the stabilizer refuses to pin it.
            bool stanceTransitionInProgress =
                IsStanceTransitionInProgress(player, candidateBaseline);
            if (stanceTransitionInProgress)
            {
                if (!deferredRetry)
                    cameraBaselineDeferredSecondsRemaining = CameraBaselineDeferralMaxSeconds;
                if (cameraBaselineDeferredSecondsRemaining > 0f)
                {
                    if (!cameraBaselineDeferralLogged)
                    {
                        cameraBaselineDeferralLogged = true;
                        if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                            "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.baseline_deferred: " +
                            $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                            $"candidate_baseline={DescribeVector(candidateBaseline)} " +
                            $"maxSeconds={cameraBaselineDeferredSecondsRemaining:0.###} " +
                            "reason='stance_transition_in_progress' " +
                            "action='defer_baseline_capture'.");
                    }
                    return;
                }
            }

            cameraPlayerLocalPositionAtStart = candidateBaseline;
            hasCameraPlayerLocalBaseline = true;
            Vector3 gameplayCameraLocalEuler = gameplayCameraTransform.localEulerAngles;
            gameplayCameraLocalYawAtStart =
                Mathf.DeltaAngle(0f, gameplayCameraLocalEuler.y);
            gameplayCameraLocalRollAtStart =
                Mathf.DeltaAngle(0f, gameplayCameraLocalEuler.z);
            hasGameplayCameraLocalRotationBaseline = true;
            Transform cameraContainer = player.cameraContainerTransform;
            bool cameraContainerAvailable = cameraContainer != null;
            Vector3 cameraContainerLocalEuler = cameraContainerAvailable
                ? cameraContainer.localEulerAngles
                : Vector3.zero;
            Vector3 cameraContainerRestDeviation = cameraContainerAvailable
                ? DescribeEulerDeviation(
                    cameraContainerLocalEuler,
                    VanillaCameraContainerLocalRestEuler)
                : Vector3.zero;
            bool preExistingRotationResidue =
                Mathf.Abs(gameplayCameraLocalYawAtStart) >
                    CameraRotationResidueThresholdDegrees ||
                Mathf.Abs(gameplayCameraLocalRollAtStart) >
                    CameraRotationResidueThresholdDegrees ||
                (cameraContainerAvailable &&
                 (Mathf.Abs(cameraContainerRestDeviation.x) >
                      CameraRotationResidueThresholdDegrees ||
                  Mathf.Abs(cameraContainerRestDeviation.y) >
                      CameraRotationResidueThresholdDegrees ||
                  Mathf.Abs(cameraContainerRestDeviation.z) >
                      CameraRotationResidueThresholdDegrees));
            cameraBaselineDisplacementFromVanillaRest = Vector3.Distance(
                cameraPlayerLocalPositionAtStart,
                VanillaCameraPlayerLocalRestExpectation);
            cameraGuardPreExistingDisplacementDetected =
                cameraBaselineDisplacementFromVanillaRest > CameraDisplacementGuardThreshold;
            // A baseline captured after the deferral budget ran out is still mid-glide: treat it
            // as contaminated so the stabilizer refuses to pin it.
            cameraGuardBaselineContaminated =
                cameraGuardPreExistingDisplacementDetected || stanceTransitionInProgress;
            bool baselineCrouching = false;
            try { baselineCrouching = player.isCrouching; } catch { }

            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.baseline_captured: " +
                $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                $"baseline={DescribeVector(cameraPlayerLocalPositionAtStart)} " +
                $"vanilla_rest_expectation={DescribeVector(VanillaCameraPlayerLocalRestExpectation)} " +
                $"displacement_from_vanilla_rest={cameraBaselineDisplacementFromVanillaRest:0.###} " +
                $"threshold={CameraDisplacementGuardThreshold:0.###} " +
                $"baseline_source='{CameraDisplacementGuardBaselineSource}' " +
                $"pre_existing_displacement={cameraGuardPreExistingDisplacementDetected} " +
                $"baseline_contaminated={cameraGuardBaselineContaminated} " +
                "rotation_residue_available=True " +
                $"gameplay_camera_local_yaw={gameplayCameraLocalYawAtStart:0.######} " +
                $"gameplay_camera_local_roll={gameplayCameraLocalRollAtStart:0.######} " +
                $"gameplay_camera_yaw_deviation_from_rest={gameplayCameraLocalYawAtStart:0.######} " +
                $"gameplay_camera_roll_deviation_from_rest={gameplayCameraLocalRollAtStart:0.######} " +
                $"camera_container_local_euler={(cameraContainerAvailable ? DescribeEuler(cameraContainerLocalEuler) : "<unavailable>")} " +
                $"camera_container_rest_euler={DescribeEuler(VanillaCameraContainerLocalRestEuler)} " +
                $"camera_container_deviation_from_rest={(cameraContainerAvailable ? DescribeEuler(cameraContainerRestDeviation) : "<unavailable>")} " +
                $"rotation_residue_threshold_degrees={CameraRotationResidueThresholdDegrees:0.###} " +
                $"pre_existing_rotation_residue={preExistingRotationResidue} " +
                $"baseline_crouching={baselineCrouching} " +
                $"localCameraOwnedExternally={LocalCameraOwnedExternally} " +
                $"preserveGameplayCamera={PreserveGameplayCamera} " +
                $"stopOnGameplayCameraDisplacement={StopOnGameplayCameraDisplacement}.");

            if (cameraGuardPreExistingDisplacementDetected)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.pre_existing_displacement: " +
                    $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                    "phase='try_start' " +
                    $"displacement_from_vanilla_rest={cameraBaselineDisplacementFromVanillaRest:0.###} " +
                    $"threshold={CameraDisplacementGuardThreshold:0.###} " +
                    $"baseline={DescribeVector(cameraPlayerLocalPositionAtStart)} " +
                    $"vanilla_rest_expectation={DescribeVector(VanillaCameraPlayerLocalRestExpectation)} " +
                    $"baseline_source='{CameraDisplacementGuardBaselineSource}' " +
                    "pre_existing_displacement=True baseline_contaminated=True " +
                    "action='continue_new_displacement_only'.");
            }
        }

        /// <summary>
        /// Session-start drift heal: earlier live-body sessions (or other mods) can leave the
        /// camera chain with small positional residue that vanilla never rewrites — it derives
        /// container/arms positions from each other every frame, so an injected offset persists
        /// for the rest of the game and every subsequent restore adopts it as the "correct"
        /// baseline. Before capturing this session's baseline, snap the chain back to the
        /// authored defaults when the camera deviates from vanilla rest by more than the heal
        /// threshold. Displacements beyond the guard threshold are left to the displacement
        /// guard's own machinery, and legitimately-displaced states (crouch, special interact
        /// animations) are never healed.
        /// </summary>
        private void TryHealCameraDriftAtSessionEntry(
            GameNetcodeStuff.PlayerControllerB player)
        {
            if (!InteractionAnimationApiRestoreDiagnostics.HealCameraDriftAtSessionStartEnabled)
                return;

            try
            {
                Vector3 cameraPlayerLocal = player.transform.InverseTransformPoint(
                    ExternalCameraLocalOwner.ChainWorldPosition(player));
                float displacement = Vector3.Distance(
                    cameraPlayerLocal,
                    VanillaCameraPlayerLocalRestExpectation);
                if (displacement <= CameraDriftHealThresholdMeters)
                {
                    // Verified-clean entry: upgrade the rest baseline from the authored prefab
                    // pose to the runtime-settled pose so later heals and stop snaps target
                    // vanilla's true rest instead of breathing a few millimeters against it.
                    TryRefineCameraChainRestBaselineAtCleanEntry(player, displacement);
                    // Same verified-clean idle gate: replace an Awake-time third-person rig
                    // baseline that was flagged implausible with a runtime-settled recapture.
                    if (TryGetVerifiedCleanIdleState(
                            player,
                            out _,
                            out _,
                            out _))
                    {
                        InteractionAnimationApiRestoreDiagnostics
                            .TryRecapturePristineThirdPersonRigPoseIfImplausible(
                                player,
                                out _);
                    }
                    return;
                }

                if (displacement > CameraDisplacementGuardThreshold)
                {
                    if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                        "[RestoreSeam.camerachain] heal_skipped: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"displacement={displacement:0.###} " +
                        $"threshold={CameraDriftHealThresholdMeters:0.###} " +
                        $"guardThreshold={CameraDisplacementGuardThreshold:0.###} " +
                        "reason='beyond_guard_threshold' action='defer_to_displacement_guard'.");
                    return;
                }

                bool crouching = false;
                bool specialAnimation = false;
                try
                {
                    crouching = player.isCrouching;
                    specialAnimation = player.inSpecialInteractAnimation;
                }
                catch { }
                if (crouching || specialAnimation)
                {
                    if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                        "[RestoreSeam.camerachain] heal_skipped: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"displacement={displacement:0.###} crouching={crouching} " +
                        $"specialAnimation={specialAnimation} " +
                        "reason='legitimately_displaced_state' action='leave_camera_chain'.");
                    return;
                }

                if (!InteractionAnimationApiRestoreDiagnostics
                        .TryRestorePristineCameraChainPositions(
                            player,
                            out int restored,
                            out string reason,
                            out string baselineSource))
                {
                    if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                        "[RestoreSeam.camerachain] heal_skipped: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"displacement={displacement:0.###} " +
                        $"reason='{reason}' action='leave_camera_chain'.");
                    return;
                }

                Vector3 healedPlayerLocal = player.transform.InverseTransformPoint(
                    ExternalCameraLocalOwner.ChainWorldPosition(player));
                float healedDisplacement = Vector3.Distance(
                    healedPlayerLocal,
                    VanillaCameraPlayerLocalRestExpectation);
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerachain] heal_applied: " +
                    $"frame={Time.frameCount} handle={context.Handle} " +
                    $"interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                    $"restoredTransforms={restored} " +
                    $"beforePlayerLocal={DescribeVector(cameraPlayerLocal)} " +
                    $"afterPlayerLocal={DescribeVector(healedPlayerLocal)} " +
                    $"displacementBefore={displacement:0.###} " +
                    $"displacementAfter={healedDisplacement:0.###} " +
                    $"source='{baselineSource}'.");
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.camerachain] heal_failed: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"error='{exception.Message}'.");
            }
        }

        /// <summary>
        /// One-time rest-baseline upgrade, attempted only at a verified-clean session entry.
        /// Gated to an idle, standing, non-special-animation state so head-bob phase, crouch
        /// height, or scripted poses can never be baked into the rest target. Movement is
        /// checked horizontally: vanilla's grounding logic keeps a small vertical component in
        /// CharacterController.velocity even when the player stands still.
        /// </summary>
        private void TryRefineCameraChainRestBaselineAtCleanEntry(
            GameNetcodeStuff.PlayerControllerB player,
            float displacement)
        {
            if (!TryGetVerifiedCleanIdleState(
                    player,
                    out _,
                    out _,
                    out float horizontalSpeed))
            {
                return;
            }

            if (!InteractionAnimationApiRestoreDiagnostics.TryRefineCameraChainRestBaseline(
                    player,
                    out string reason))
            {
                if (!string.Equals(reason, "already_refined", StringComparison.Ordinal))
                {
                    if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                        "[RestoreSeam.camerachain] rest_baseline_refine_skipped: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"displacement={displacement:0.###} reason='{reason}' " +
                        "action='keep_authored_default'.");
                }
                return;
            }

            if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                "[RestoreSeam.camerachain] rest_baseline_refine_accepted: " +
                $"frame={Time.frameCount} handle={context.Handle} " +
                $"interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                $"displacement={displacement:0.###} horizontalSpeed={horizontalSpeed:0.###} " +
                "action='snap_targets_now_runtime_settled'.");
        }

        /// <summary>
        /// Verified-clean idle gate shared by the session-entry rest-baseline upgrades: true
        /// only when the player is standing, not in a special animation, and effectively
        /// stationary (horizontal speed at or below 0.1 m/s). Movement is checked horizontally
        /// because vanilla's grounding logic keeps a small vertical component in
        /// CharacterController.velocity even when the player stands still.
        /// </summary>
        private static bool TryGetVerifiedCleanIdleState(
            GameNetcodeStuff.PlayerControllerB player,
            out bool crouching,
            out bool specialAnimation,
            out float horizontalSpeed)
        {
            crouching = false;
            specialAnimation = false;
            horizontalSpeed = -1f;
            try
            {
                crouching = player.isCrouching;
                specialAnimation = player.inSpecialInteractAnimation;
            }
            catch { }
            try
            {
                if (player.thisController != null)
                {
                    Vector3 velocity = player.thisController.velocity;
                    horizontalSpeed = new Vector3(velocity.x, 0f, velocity.z).magnitude;
                }
            }
            catch { }

            return !crouching && !specialAnimation &&
                horizontalSpeed >= 0f && horizontalSpeed <= 0.1f;
        }

        private void ResetCameraDisplacementGuardState()
        {
            hasCameraPlayerLocalBaseline = false;
            cameraPlayerLocalPositionAtStart = Vector3.zero;
            gameplayCameraLocalYawAtStart = 0f;
            gameplayCameraLocalRollAtStart = 0f;
            hasGameplayCameraLocalRotationBaseline = false;
            cameraBaselineDisplacementFromVanillaRest = 0f;
            cameraGuardPreExistingDisplacementDetected = false;
            cameraGuardBaselineContaminated = false;
            consumerOwnedCameraLogged = false;
            cameraGuardPreExistingSuppressionLogged = false;
            cameraGuardVanillaRestEnvelopeSuppressionLogged = false;
            cameraGuardEvaluationUnavailableLogged = false;
            stanceViewpointMismatchSeconds = 0f;
            stanceViewpointLastCrouchState = false;
            hasStanceViewpointLastCrouchState = false;
            stanceViewpointGuardExemptLogged = false;
            cameraGuardRequestedStop = false;
            cameraBaselineDeferredSecondsRemaining = 0f;
            cameraBaselineDeferralLogged = false;
        }

        /// <summary>
        /// Player-local camera Y that vanilla settles on for the player's current stance.
        /// </summary>
        private static float StanceRestHeight(bool crouching)
        {
            return crouching
                ? VanillaCameraCrouchedPlayerLocalRestHeight
                : VanillaCameraPlayerLocalRestExpectation.y;
        }

        private static bool TryReadCrouching(
            GameNetcodeStuff.PlayerControllerB player,
            out bool crouching)
        {
            crouching = false;
            if (player == null)
                return false;
            try
            {
                crouching = player.isCrouching;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True while the camera sits between the two stance rest heights rather than at either
        /// of them — vanilla's crouch glide is in flight. Capturing a baseline here memorizes an
        /// intermediate height (the 1.60 seen in the reported cascade) that belongs to no stance.
        /// </summary>
        private static bool IsStanceTransitionInProgress(
            GameNetcodeStuff.PlayerControllerB player,
            Vector3 cameraPlayerLocal)
        {
            if (!TryReadCrouching(player, out bool crouching))
                return false;

            float deviationFromCurrentStance =
                Mathf.Abs(cameraPlayerLocal.y - StanceRestHeight(crouching));
            float deviationFromOtherStance =
                Mathf.Abs(cameraPlayerLocal.y - StanceRestHeight(!crouching));
            // Only treat it as an in-flight glide, not as arbitrary displacement: the height has
            // to be off the current stance yet still no further out than the opposite stance.
            return deviationFromCurrentStance > StanceViewpointHeightToleranceMeters &&
                deviationFromCurrentStance < Mathf.Abs(
                    VanillaCameraPlayerLocalRestExpectation.y -
                    VanillaCameraCrouchedPlayerLocalRestHeight) &&
                deviationFromOtherStance <= deviationFromCurrentStance +
                    StanceViewpointHeightToleranceMeters;
        }

        private void StartLocalCameraPositionStabilizer(
            InteractionAnimationManifest.BodyManifest body)
        {
            cameraPositionStabilizer = null;
            if (body == null || !body.stabilizeLocalCameraPosition ||
                !hasCameraPlayerLocalBaseline ||
                LocalCameraOwnedExternally)
            {
                return;
            }

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || player.transform == null || player.gameplayCamera == null)
                return;

            // Refuse to pin a baseline that is already known bad. Pinning contaminated residue
            // holds the wrong height for the whole session, the stance guard then stops the
            // session, and the stop leaves that height behind for the next capture to adopt.
            bool crouchingKnown = TryReadCrouching(player, out bool crouchingAtCapture);
            float stanceRest = StanceRestHeight(crouchingAtCapture);
            float stanceDeviation =
                Mathf.Abs(cameraPlayerLocalPositionAtStart.y - stanceRest);
            bool stanceDeviationExcessive =
                crouchingKnown && stanceDeviation > StanceViewpointHeightToleranceMeters;
            if (cameraGuardBaselineContaminated || stanceDeviationExcessive)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.local_camera_stabilizer_skipped: " +
                    $"handle={context.Handle} " +
                    $"baseline={DescribeVector(cameraPlayerLocalPositionAtStart)} " +
                    $"baselineContaminated={cameraGuardBaselineContaminated} " +
                    $"crouching={crouchingAtCapture} crouchingKnown={crouchingKnown} " +
                    $"stanceRestHeight={stanceRest:0.###} " +
                    $"stanceHeightDeviation={stanceDeviation:0.###} " +
                    $"tolerance={StanceViewpointHeightToleranceMeters:0.###} " +
                    "reason='contaminated_baseline' action='run_unpinned'.");
                return;
            }

            try
            {
                cameraPositionStabilizer =
                    LocalCameraPositionStabilizer.GetOrCreate(player.gameplayCamera.gameObject);
                cameraPositionStabilizer.InitializeStanceRelative(
                    player.transform,
                    player.gameplayCamera.transform,
                    cameraPlayerLocalPositionAtStart,
                    crouchingKnown ? player : null,
                    crouchingAtCapture,
                    VanillaCameraCrouchedPlayerLocalRestHeight,
                    VanillaCameraPlayerLocalRestExpectation.y);
                cameraPositionStabilizer.HoldAtContainerLevel(
                    SafeCameraContainerTransform(player));
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.local_camera_stabilizer_started: " +
                    $"handle={context.Handle} playerLocalPosition={cameraPlayerLocalPositionAtStart} " +
                    $"mode='{(crouchingKnown ? "session_stance_relative_pin" : "session_position_pin")}' " +
                    $"crouchingAtCapture={crouchingAtCapture} " +
                    $"stanceRestHeight={stanceRest:0.###} " +
                    $"stanceRelativeHeightOffset={cameraPositionStabilizer.StanceRelativeHeightOffset:0.###} " +
                    "explicitOptIn=True.");
            }
            catch (Exception exception)
            {
                cameraPositionStabilizer = null;
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.local_camera_stabilizer_failed: " +
                    $"handle={context.Handle} error='{exception.Message}'.");
            }
        }

        private void ApplyLocalCameraPositionStabilizerNow()
        {
            try { cameraPositionStabilizer?.ApplyNow(); } catch { }
        }

        private void StartLocalCameraRotationStabilizer()
        {
            cameraRotationStabilizer = null;
            if (LocalCameraOwnedExternally)
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_rotation_stabilizer_skipped: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "enabled=True reason='local_camera_owned_externally' " +
                    "action='leave_rotation_unpinned'.");
                return;
            }

            if (!PreserveGameplayCamera)
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_rotation_stabilizer_skipped: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "enabled=False reason='manifest_preservation_disabled' " +
                    "action='leave_rotation_unpinned'.");
                return;
            }

            if (!InteractionAnimationApiRestoreDiagnostics
                    .StabilizeCameraRotationDuringSessionEnabled)
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_rotation_stabilizer_skipped: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "enabled=False reason='kill_switch_disabled' action='leave_rotation_unpinned'.");
                return;
            }

            if (!hasGameplayCameraLocalRotationBaseline)
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_rotation_stabilizer_skipped: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "enabled=True reason='session_entry_rotation_unavailable' " +
                    "action='leave_rotation_unpinned'.");
                return;
            }

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            Transform gameplayCameraTransform =
                player != null && player.gameplayCamera != null
                    ? player.gameplayCamera.transform
                    : null;
            if (gameplayCameraTransform == null)
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_rotation_stabilizer_skipped: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "enabled=True reason='gameplay_camera_missing' " +
                    "action='leave_rotation_unpinned'.");
                return;
            }

            try
            {
                cameraRotationStabilizer =
                    gameplayCameraTransform.GetComponent<LocalCameraRotationStabilizer>();
                if (cameraRotationStabilizer == null)
                {
                    cameraRotationStabilizer =
                        gameplayCameraTransform.gameObject
                            .AddComponent<LocalCameraRotationStabilizer>();
                }

                cameraRotationStabilizer.Initialize(
                    gameplayCameraTransform,
                    gameplayCameraLocalYawAtStart,
                    gameplayCameraLocalRollAtStart);
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_rotation_stabilizer_started: " +
                    $"handle={context.Handle} enabled=True " +
                    $"sessionEntryLocalYaw={gameplayCameraLocalYawAtStart:0.######} " +
                    $"sessionEntryLocalRoll={gameplayCameraLocalRollAtStart:0.######} " +
                    "pitchOwner='vanilla_live_x' yZSource='session_entry_absolute'.");
            }
            catch (Exception exception)
            {
                cameraRotationStabilizer = null;
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_rotation_stabilizer_skipped: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"enabled=True reason='start_failed:{exception.Message}' " +
                    "action='leave_rotation_unpinned'.");
            }
        }

        private void StopLocalCameraRotationStabilizer(bool restoreSessionEntryRotation)
        {
            LocalCameraRotationStabilizer stabilizer = cameraRotationStabilizer;
            cameraRotationStabilizer = null;
            if (stabilizer == null)
                return;

            try
            {
                if (restoreSessionEntryRotation)
                    stabilizer.ApplyNow();
                // Keep the component alive and disabled rather than calling Object.Destroy:
                // same-frame weapon swaps / InterruptExisting call GetComponent<LocalCameraRotationStabilizer>()
                // and would otherwise grab a pending-destroy component that Unity destroys at end-of-frame.
                stabilizer.Deactivate();
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_rotation_stabilizer_stopped: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"restoredSessionEntryRotation={restoreSessionEntryRotation}.");
            }
            catch (Exception exception)
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.camera_rotation_stabilizer_stop_failed: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"error='{exception.Message}'.");
            }
        }

        private void StartRestoreScopedCameraPositionStabilizer()
        {
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreScopedCameraPinEnabled)
                return;

            if (!PreserveGameplayCamera)
                return;

            if (LocalCameraOwnedExternally)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerapin] pin_skipped: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='local_camera_owned_externally' action='leave_camera_unpinned'.");
                return;
            }

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || player.transform == null || player.gameplayCamera == null)
                return;

            try
            {
                GameNetcodeStuff.PlayerControllerB localPlayer =
                    GameNetworkManager.Instance != null
                        ? GameNetworkManager.Instance.localPlayerController
                        : null;
                if (localPlayer == null && StartOfRound.Instance != null)
                    localPlayer = StartOfRound.Instance.localPlayerController;
                if (!ReferenceEquals(player, localPlayer))
                    return;

                Vector3 stopEntryPlayerLocalPosition =
                    player.transform.InverseTransformPoint(
                        ExternalCameraLocalOwner.ChainWorldPosition(player));
                bool cameraLocalOwnedExternally =
                    ExternalCameraLocalOwner.TryGetPristineCameraLocal(
                        player,
                        out Vector3 pristineCameraLocal);
                if (cameraPositionStabilizer == null)
                {
                    cameraPositionStabilizer =
                        LocalCameraPositionStabilizer.GetOrCreate(player.gameplayCamera.gameObject);
                }

                cameraPositionStabilizer.Initialize(
                    player.transform,
                    player.gameplayCamera.transform,
                    stopEntryPlayerLocalPosition,
                    cameraLocalOwnedExternally ? pristineCameraLocal : (Vector3?)null);
                // The pin outlives teardown by two LateUpdates, during which vanilla re-authors the
                // container from its locomotion clips. Holding the pose with a world-space write on
                // the camera therefore baked (pinTarget - containerPose) into
                // gameplayCamera.localPosition after the teardown tripwire had already passed:
                // a crouched drop pinned ~1.17 against a ~2.35 standing container and left a
                // permanent -1.18 camera-local offset. Hold the container instead.
                cameraPositionStabilizer.HoldAtContainerLevel(
                    SafeCameraContainerTransform(player));
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.pin] pin_started: " +
                    $"frame={Time.frameCount} handle={context.Handle} " +
                    $"playerLocalPosition={stopEntryPlayerLocalPosition} " +
                    $"holdTarget='{(cameraPositionStabilizer.HoldsAtContainerLevel ? "camera_container" : "unavailable_no_container")}' " +
                    $"cameraLocalOwnedExternally={cameraLocalOwnedExternally}.");
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.pin] pin_failed: " +
                    $"frame={Time.frameCount} handle=" +
                    $"{(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"error='{exception.Message}'.");
            }
        }

        private void StopLocalCameraPositionStabilizer(bool restorePosition, bool deferRelease)
        {
            LocalCameraPositionStabilizer stabilizer = cameraPositionStabilizer;
            cameraPositionStabilizer = null;
            if (stabilizer == null)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            // Stop() clears the context before the deferred release runs, so the seam logger and
            // handle have to be captured here or the post-release tripwire would log nothing.
            pinReleaseLogger = context?.Logger;
            pinReleaseHandle = context != null ? context.Handle.ToString() : null;
            try
            {
                if (restorePosition)
                    stabilizer.ApplyNow();
                if (deferRelease)
                {
                    if (TryResolveSeamVisorFollow(player, out Transform visor, out Transform target))
                    {
                        stabilizer.FollowVisorAfterCameraWrites(
                            visor,
                            target,
                            InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled
                                ? pinReleaseLogger
                                : null,
                            pinReleaseHandle);
                    }
                    // The deferred window is the one stretch of teardown the residue tripwire did
                    // not cover: it runs inside the camera-chain snap, while these LateUpdates
                    // happen after Stop returns. Close the loop at the pin's final release.
                    stabilizer.SetReleaseCallback(
                        () => CompleteCameraPinRelease(player, "deferred"));
                    stabilizer.ReleaseAfterLateUpdates(
                        CameraPinReleasePolicy.DeferredReleaseLateUpdates);
                }
                else
                {
                    stabilizer.enabled = false;
                    UnityEngine.Object.Destroy(stabilizer);
                    CompleteCameraPinRelease(player, "immediate");
                }
            }
            catch { }
        }

        /// <summary>
        /// Final stand-down of the restore-scoped camera pin. Whatever the pin wrote, the gameplay
        /// camera's own local position must end the teardown pristine, so it is restored here
        /// (unless another mod owns it) and the teardown tripwire is re-run over the deferred
        /// window that previously escaped it.
        /// </summary>
        private void CompleteCameraPinRelease(
            GameNetcodeStuff.PlayerControllerB player,
            string mode)
        {
            try
            {
                string cameraLocalRestore = RestorePristineGameplayCameraLocalPosition(player);
                if (SeamLoggingEnabled) SeamLogger?.LogInfo(
                    "[RestoreSeam.pin] pin_released: " +
                    $"frame={Time.frameCount} handle={SeamHandle} " +
                    $"mode='{mode}' cameraLocalRestore='{cameraLocalRestore}'.");
                LogCameraChainTeardownResidueCheck(player, "post_pin_release");
            }
            catch { }
            finally
            {
                pinReleaseLogger = null;
                pinReleaseHandle = null;
            }
        }

        private bool TryResolveSeamVisorFollow(
            GameNetcodeStuff.PlayerControllerB player,
            out Transform visor,
            out Transform target)
        {
            visor = null;
            target = null;
            if (player == null || !IsLocalPlayer(player) || LocalCameraOwnedExternally ||
                !InteractionAnimationApiRestoreDiagnostics.RestoreVisorPoseEnabled)
            {
                return false;
            }

            try
            {
                visor = player.localVisor;
                target = player.localVisorTargetPoint;
                return visor != null && target != null;
            }
            catch
            {
                visor = null;
                target = null;
                return false;
            }
        }

        private void GlueSeamVisorToFinalCameraPose(
            GameNetcodeStuff.PlayerControllerB player,
            string step)
        {
            if (!TryResolveSeamVisorFollow(player, out Transform visor, out Transform target))
                return;

            try
            {
                Vector3 targetPosition = target.position;
                float distance = Vector3.Distance(visor.position, targetPosition);
                if (!CameraPinReleasePolicy.ShouldGlueVisor(distance))
                    return;

                visor.position = targetPosition;
                if (InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                {
                    SeamLogger?.LogInfo(
                        "[RestoreSeam.visor] follow: " +
                        $"frame={Time.frameCount} handle={SeamHandle} step='{step}' " +
                        $"correction={distance:0.####}m.");
                }
            }
            catch { }
        }

        private CameraRotationSnapshot CaptureSeamCameraRotation(string phase)
        {
            if (LocalCameraOwnedExternally || !PreserveGameplayCamera)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"reason='{(LocalCameraOwnedExternally ? "local_camera_owned_externally" : "manifest_preservation_disabled")}'.");
                return default;
            }

            bool stopSnapToRest =
                string.Equals(phase, "stop", StringComparison.Ordinal) &&
                InteractionAnimationApiRestoreDiagnostics.RestoreCameraRotationSnapToRestEnabled;
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreCameraRotationEnabled &&
                !stopSnapToRest)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='disabled'.");
                return default;
            }

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='missing_player'.");
                return default;
            }

            if (!IsLocalPlayer(player))
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='not_local_player'.");
                return default;
            }

            Transform gameplayCameraTransform = null;
            Transform cameraContainerTransform = null;
            Quaternion gameplayCameraLocalRotation = Quaternion.identity;
            Quaternion cameraContainerLocalRotation = Quaternion.identity;
            bool gameplayCameraCaptured = false;
            bool cameraContainerCaptured = false;

            try
            {
                gameplayCameraTransform = player.gameplayCamera != null
                    ? player.gameplayCamera.transform
                    : null;
                if (gameplayCameraTransform != null)
                {
                    gameplayCameraLocalRotation = gameplayCameraTransform.localRotation;
                    gameplayCameraCaptured = true;
                }
                else
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.camerarotation] capture_target_missing: " +
                        $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                        "target='gameplayCamera'.");
                }
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.camerarotation] capture_target_failed: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='gameplayCamera' error='{exception.Message}'.");
            }

            try
            {
                cameraContainerTransform = player.cameraContainerTransform;
                if (cameraContainerTransform != null)
                {
                    cameraContainerLocalRotation = cameraContainerTransform.localRotation;
                    cameraContainerCaptured = true;
                }
                else
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.camerarotation] capture_target_missing: " +
                        $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                        "target='cameraContainerTransform'.");
                }
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.camerarotation] capture_target_failed: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='cameraContainerTransform' error='{exception.Message}'.");
            }

            if (!gameplayCameraCaptured && !cameraContainerCaptured)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    "reason='no_rotation_targets'.");
                return default;
            }

            if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                "[RestoreSeam.camerarotation] captured: " +
                $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                $"gameplayCameraLocalEuler={DescribeCapturedEuler(gameplayCameraCaptured, gameplayCameraLocalRotation)} " +
                $"cameraContainerLocalEuler={DescribeCapturedEuler(cameraContainerCaptured, cameraContainerLocalRotation)}.");
            return new CameraRotationSnapshot(
                gameplayCameraTransform,
                gameplayCameraLocalRotation,
                gameplayCameraCaptured,
                cameraContainerTransform,
                cameraContainerLocalRotation,
                cameraContainerCaptured);
        }

        private void ReapplySeamCameraRotation(
            CameraRotationSnapshot captured,
            string phase,
            bool animatorRestored)
        {
            if (LocalCameraOwnedExternally || !PreserveGameplayCamera)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"reason='{(LocalCameraOwnedExternally ? "local_camera_owned_externally" : "manifest_preservation_disabled")}'.");
                return;
            }

            bool stopPhase = string.Equals(phase, "stop", StringComparison.Ordinal);
            bool stopSnapToRest =
                stopPhase &&
                InteractionAnimationApiRestoreDiagnostics.RestoreCameraRotationSnapToRestEnabled;
            if (!animatorRestored)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='animator_not_restored'.");
                return;
            }

            if (!InteractionAnimationApiRestoreDiagnostics.RestoreCameraRotationEnabled &&
                !stopSnapToRest)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='disabled'.");
                return;
            }

            if (!captured.HasAnyRotation)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='capture_unavailable'.");
                return;
            }

            bool gameplayCameraApplied = false;
            bool cameraContainerApplied = false;
            string gameplayCameraEuler = captured.GameplayCameraCaptured ? "<target_missing>" : "<not_captured>";
            string cameraContainerEuler = captured.CameraContainerCaptured ? "<target_missing>" : "<not_captured>";
            Vector3 capturedGameplayCameraEuler = captured.GameplayCameraCaptured
                ? captured.GameplayCameraLocalRotation.eulerAngles
                : Vector3.zero;
            float discardedGameplayCameraYaw = captured.GameplayCameraCaptured
                ? Mathf.DeltaAngle(0f, capturedGameplayCameraEuler.y)
                : 0f;
            float discardedGameplayCameraRoll = captured.GameplayCameraCaptured
                ? Mathf.DeltaAngle(0f, capturedGameplayCameraEuler.z)
                : 0f;
            Vector3 capturedCameraContainerEuler = captured.CameraContainerCaptured
                ? captured.CameraContainerLocalRotation.eulerAngles
                : Vector3.zero;
            Vector3 discardedCameraContainerDeviation = captured.CameraContainerCaptured
                ? DescribeEulerDeviation(
                    capturedCameraContainerEuler,
                    VanillaCameraContainerLocalRestEuler)
                : Vector3.zero;

            if (stopPhase)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerarotation] stop_restore_gate: " +
                    $"phase='stop' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"restoreCameraRotation={InteractionAnimationApiRestoreDiagnostics.RestoreCameraRotationEnabled} " +
                    $"snapToRest={stopSnapToRest} " +
                    $"gameplayCameraCaptured={captured.GameplayCameraCaptured} " +
                    $"discardedGameplayCameraLocalYaw={discardedGameplayCameraYaw:0.######} " +
                    $"discardedGameplayCameraLocalRoll={discardedGameplayCameraRoll:0.######} " +
                    $"cameraContainerCaptured={captured.CameraContainerCaptured} " +
                    $"discardedCameraContainerDeviationFromRest=" +
                    $"{(captured.CameraContainerCaptured ? DescribeEuler(discardedCameraContainerDeviation) : "<not_captured>")} " +
                    $"cameraContainerRestEuler={DescribeEuler(VanillaCameraContainerLocalRestEuler)} " +
                    $"action='{(stopSnapToRest ? "preserve_pitch_snap_yaw_roll_and_container_to_rest" : "reapply_stop_entry_rotation")}'.");
            }

            if (captured.GameplayCameraCaptured)
            {
                if (captured.GameplayCameraTransform == null)
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.camerarotation] reapply_target_missing: " +
                        $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                        "target='gameplayCamera'.");
                }
                else
                {
                    try
                    {
                        captured.GameplayCameraTransform.localRotation = stopSnapToRest
                            ? Quaternion.Euler(capturedGameplayCameraEuler.x, 0f, 0f)
                            : captured.GameplayCameraLocalRotation;
                        if (SeamLoggingEnabled)
                        {
                            gameplayCameraEuler =
                                DescribeEuler(captured.GameplayCameraTransform.localEulerAngles);
                        }
                        gameplayCameraApplied = true;
                    }
                    catch (Exception exception)
                    {
                        context?.Logger?.LogWarning(
                            "[RestoreSeam.camerarotation] reapply_target_failed: " +
                            $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                            $"target='gameplayCamera' error='{exception.Message}'.");
                    }
                }
            }

            if (captured.CameraContainerCaptured)
            {
                if (captured.CameraContainerTransform == null)
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.camerarotation] reapply_target_missing: " +
                        $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                        "target='cameraContainerTransform'.");
                }
                else
                {
                    try
                    {
                        if (stopSnapToRest)
                        {
                            captured.CameraContainerTransform.localEulerAngles =
                                VanillaCameraContainerLocalRestEuler;
                        }
                        else
                        {
                            captured.CameraContainerTransform.localRotation =
                                captured.CameraContainerLocalRotation;
                        }
                        if (SeamLoggingEnabled)
                        {
                            cameraContainerEuler =
                                DescribeEuler(captured.CameraContainerTransform.localEulerAngles);
                        }
                        cameraContainerApplied = true;
                    }
                    catch (Exception exception)
                    {
                        context?.Logger?.LogWarning(
                            "[RestoreSeam.camerarotation] reapply_target_failed: " +
                            $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                            $"target='cameraContainerTransform' error='{exception.Message}'.");
                    }
                }
            }

            if (!gameplayCameraApplied && !cameraContainerApplied)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.camerarotation] reapply_failed: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    "reason='no_rotation_targets_applied'.");
                return;
            }

            if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                "[RestoreSeam.camerarotation] reapplied: " +
                $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                $"snapToRest={stopSnapToRest} " +
                $"gameplayCameraApplied={gameplayCameraApplied} gameplayCameraLocalEuler={gameplayCameraEuler} " +
                $"cameraContainerApplied={cameraContainerApplied} cameraContainerLocalEuler={cameraContainerEuler}.");
        }

        private VisorPoseSnapshot CaptureSeamVisorPose(string phase)
        {
            if (LocalCameraOwnedExternally)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='local_camera_owned_externally' action='leave_visor_to_external_owner'.");
                return default;
            }

            if (!InteractionAnimationApiRestoreDiagnostics.RestoreVisorPoseEnabled)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='disabled'.");
                return default;
            }

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='missing_player'.");
                return default;
            }

            if (!IsLocalPlayer(player))
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='not_local_player'.");
                return default;
            }

            Transform animatorRoot = bodyAnimator != null
                ? bodyAnimator.transform
                : player.playerBodyAnimator != null
                    ? player.playerBodyAnimator.transform
                    : null;
            Transform localVisor = null;
            Transform localVisorTargetPoint = null;
            bool localVisorReadFailed = false;
            bool targetPointReadFailed = false;

            try { localVisor = player.localVisor; }
            catch (Exception exception)
            {
                localVisorReadFailed = true;
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='localVisor' reason='field_read_failed' error='{exception.Message}'.");
            }

            try { localVisorTargetPoint = player.localVisorTargetPoint; }
            catch (Exception exception)
            {
                targetPointReadFailed = true;
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='localVisorTargetPoint' reason='field_read_failed' error='{exception.Message}'.");
            }

            LogVisorHierarchyOnce(
                animatorRoot,
                localVisor,
                localVisorTargetPoint,
                phase);

            SeamTransformPose localVisorPose = default;
            SeamTransformPose targetPointPose = default;
            if (!localVisorReadFailed)
            {
                TryCaptureSeamVisorTarget(
                    localVisor,
                    animatorRoot,
                    "localVisor",
                    phase,
                    out localVisorPose);
            }
            if (!targetPointReadFailed)
            {
                TryCaptureSeamVisorTarget(
                    localVisorTargetPoint,
                    animatorRoot,
                    "localVisorTargetPoint",
                    phase,
                    out targetPointPose);
            }

            var captured = new VisorPoseSnapshot(localVisorPose, targetPointPose);
            if (!captured.HasAnyPose)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    "reason='no_pose_targets'.");
                return default;
            }

            if (!captured.HasAnyRestoreEligiblePose)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    "reason='no_targets_under_animator_hierarchy'.");
                return default;
            }

            if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                "[RestoreSeam.visor] captured: " +
                $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                $"localVisor={DescribeCapturedSeamPose(captured.LocalVisor)} " +
                $"localVisorTargetPoint={DescribeCapturedSeamPose(captured.LocalVisorTargetPoint)}.");
            return captured;
        }

        private bool TryCaptureSeamVisorTarget(
            Transform target,
            Transform animatorRoot,
            string targetName,
            string phase,
            out SeamTransformPose captured)
        {
            captured = default;
            if (target == null)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='{targetName}' reason='missing_transform'.");
                return false;
            }

            try
            {
                bool underAnimatorHierarchy =
                    animatorRoot != null &&
                    (ReferenceEquals(target, animatorRoot) || target.IsChildOf(animatorRoot));
                captured = new SeamTransformPose(target, underAnimatorHierarchy);
                return true;
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] capture_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='{targetName}' reason='capture_failed' error='{exception.Message}'.");
                return false;
            }
        }

        private void ReapplySeamVisorPose(
            VisorPoseSnapshot captured,
            string phase,
            bool animatorRestored)
        {
            if (LocalCameraOwnedExternally)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='local_camera_owned_externally' action='leave_visor_to_external_owner'.");
                return;
            }

            if (!animatorRestored)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='animator_not_restored'.");
                return;
            }

            if (!InteractionAnimationApiRestoreDiagnostics.RestoreVisorPoseEnabled)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='disabled'.");
                return;
            }

            if (!captured.HasAnyPose)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='capture_unavailable'.");
                return;
            }

            bool targetPointApplied = TryReapplySeamVisorTarget(
                captured.LocalVisorTargetPoint,
                "localVisorTargetPoint",
                phase,
                restoreWorldPose: false);
            bool localVisorApplied = TryReapplySeamVisorTarget(
                captured.LocalVisor,
                "localVisor",
                phase,
                restoreWorldPose: true);
            bool vanillaGlueApplied = false;

            if (captured.LocalVisor.Captured && captured.LocalVisorTargetPoint.Captured &&
                captured.LocalVisor.Transform != null &&
                captured.LocalVisorTargetPoint.Transform != null)
            {
                try
                {
                    // Vanilla snaps visor position every LateUpdate, but rotation deliberately
                    // trails the target through a Lerp. Preserve that pre-seam trailing rotation
                    // exactly instead of advancing it an extra step or snapping to the target.
                    captured.LocalVisor.Transform.position =
                        captured.LocalVisorTargetPoint.Transform.position;
                    captured.LocalVisor.Transform.rotation =
                        captured.LocalVisor.WorldRotation;
                    vanillaGlueApplied = true;
                }
                catch (Exception exception)
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.visor] reapply_skipped: " +
                        $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                        $"target='vanillaVisorGlue' reason='apply_failed' error='{exception.Message}'.");
                }
            }
            else
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    "target='vanillaVisorGlue' reason='missing_captured_transform'.");
            }

            if (!targetPointApplied && !localVisorApplied && !vanillaGlueApplied)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    "reason='no_targets_applied'.");
                return;
            }

            if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                "[RestoreSeam.visor] reapplied: " +
                $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                $"localVisorApplied={localVisorApplied} " +
                $"localVisor={DescribeCurrentSeamPose(captured.LocalVisor.Transform)} " +
                $"localVisorTargetPointApplied={targetPointApplied} " +
                $"localVisorTargetPoint={DescribeCurrentSeamPose(captured.LocalVisorTargetPoint.Transform)} " +
                $"vanillaGlueApplied={vanillaGlueApplied} " +
                $"preservedVisorWorldEuler={DescribeEuler(captured.LocalVisor.WorldRotation.eulerAngles)}.");
        }

        private bool TryReapplySeamVisorTarget(
            SeamTransformPose captured,
            string targetName,
            string phase,
            bool restoreWorldPose)
        {
            if (!captured.Captured)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='{targetName}' reason='capture_unavailable'.");
                return false;
            }

            if (!captured.UnderAnimatorHierarchy)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='{targetName}' reason='not_under_animator_hierarchy'.");
                return false;
            }

            if (captured.Transform == null)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='{targetName}' reason='target_missing'.");
                return false;
            }

            try
            {
                captured.Transform.localPosition = captured.LocalPosition;
                captured.Transform.localRotation = captured.LocalRotation;
                captured.Transform.localScale = captured.LocalScale;
                if (restoreWorldPose)
                {
                    captured.Transform.SetPositionAndRotation(
                        captured.WorldPosition,
                        captured.WorldRotation);
                }
                return true;
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] reapply_skipped: " +
                    $"phase='{phase}' frame={Time.frameCount} handle={context.Handle} " +
                    $"target='{targetName}' reason='apply_failed' error='{exception.Message}'.");
                return false;
            }
        }

        private void LogVisorHierarchyOnce(
            Transform animatorRoot,
            Transform localVisor,
            Transform localVisorTargetPoint,
            string phase)
        {
            if (visorHierarchyLogged)
                return;

            visorHierarchyLogged = true;
            try
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.visor] hierarchy: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"animatorRootPath='{DescribeHierarchyPath(animatorRoot)}' " +
                    $"localVisorPath='{DescribeHierarchyPath(localVisor)}' " +
                    $"localVisorUnderAnimatorHierarchy={IsUnderHierarchy(localVisor, animatorRoot)} " +
                    $"localVisorTargetPointPath='{DescribeHierarchyPath(localVisorTargetPoint)}' " +
                    $"localVisorTargetPointUnderAnimatorHierarchy={IsUnderHierarchy(localVisorTargetPoint, animatorRoot)}.");
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.visor] hierarchy_failed: " +
                    $"phase='{phase}' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"error='{exception.Message}'.");
            }
        }

        private static bool IsUnderHierarchy(Transform target, Transform root)
        {
            try
            {
                return target != null && root != null &&
                    (ReferenceEquals(target, root) || target.IsChildOf(root));
            }
            catch
            {
                return false;
            }
        }

        private static string DescribeHierarchyPath(Transform transform)
        {
            if (transform == null)
                return "<missing>";

            try
            {
                var names = new List<string>();
                Transform current = transform;
                while (current != null)
                {
                    names.Add(current.name ?? "<unnamed>");
                    current = current.parent;
                }
                names.Reverse();
                return string.Join("/", names.ToArray())
                    .Replace('\r', ' ')
                    .Replace('\n', ' ')
                    .Replace('\'', '"');
            }
            catch (Exception exception)
            {
                return "<read_failed:" + exception.GetType().Name + ">";
            }
        }

        private static string DescribeCapturedSeamPose(SeamTransformPose captured)
        {
            if (!captured.Captured)
                return "[captured=False]";

            return
                $"[captured=True underAnimatorHierarchy={captured.UnderAnimatorHierarchy} " +
                $"localPos={DescribeVector(captured.LocalPosition)} " +
                $"localEuler={DescribeEuler(captured.LocalRotation.eulerAngles)} " +
                $"localScale={DescribeVector(captured.LocalScale)} " +
                $"worldPos={DescribeVector(captured.WorldPosition)} " +
                $"worldEuler={DescribeEuler(captured.WorldRotation.eulerAngles)} " +
                $"worldScale={DescribeVector(captured.WorldScale)}]";
        }

        private static string DescribeCurrentSeamPose(Transform transform)
        {
            if (transform == null)
                return "<target_missing>";

            try
            {
                return
                    $"[localPos={DescribeVector(transform.localPosition)} " +
                    $"localEuler={DescribeEuler(transform.localEulerAngles)} " +
                    $"localScale={DescribeVector(transform.localScale)} " +
                    $"worldPos={DescribeVector(transform.position)} " +
                    $"worldEuler={DescribeEuler(transform.rotation.eulerAngles)} " +
                    $"worldScale={DescribeVector(transform.lossyScale)}]";
            }
            catch (Exception exception)
            {
                return "<read_failed:" + exception.GetType().Name + ">";
            }
        }

        private static string DescribeCapturedEuler(bool captured, Quaternion rotation)
        {
            return captured ? DescribeEuler(rotation.eulerAngles) : "<not_captured>";
        }

        private static string DescribeEuler(Vector3 euler)
        {
            return $"({euler.x:0.######},{euler.y:0.######},{euler.z:0.######})";
        }

        private static Vector3 DescribeEulerDeviation(Vector3 current, Vector3 rest)
        {
            return new Vector3(
                Mathf.DeltaAngle(rest.x, current.x),
                Mathf.DeltaAngle(rest.y, current.y),
                Mathf.DeltaAngle(rest.z, current.z));
        }

        private static string DescribeVector(Vector3 value)
        {
            return $"({value.x:0.######},{value.y:0.######},{value.z:0.######})";
        }

        private static double LapMilliseconds(SeamPhaseStopwatch stopwatch)
        {
            return stopwatch != null ? stopwatch.LapMilliseconds() : 0d;
        }

        /// <summary>
        /// Completes a baseline capture that was deferred at session start because a crouch
        /// glide was in flight. Runs for at most <see cref="CameraBaselineDeferralMaxSeconds"/>;
        /// the final attempt captures unconditionally (flagging the baseline when the glide is
        /// somehow still running) so the displacement guard never stays disabled for a session.
        /// </summary>
        private void RetryDeferredCameraBaselineCapture(float deltaTime)
        {
            if (hasCameraPlayerLocalBaseline || cameraBaselineDeferredSecondsRemaining <= 0f)
                return;

            float step = deltaTime > 0f && !float.IsNaN(deltaTime) && !float.IsInfinity(deltaTime)
                ? deltaTime
                : 0.016f;
            cameraBaselineDeferredSecondsRemaining =
                Mathf.Max(0f, cameraBaselineDeferredSecondsRemaining - step);
            CaptureLocalCameraBaseline(deferredRetry: true);
            if (hasCameraPlayerLocalBaseline)
            {
                StartLocalCameraPositionStabilizer(context?.Manifest?.body);
                if (cameraRotationStabilizer == null)
                    StartLocalCameraRotationStabilizer();
            }
        }

        private void DetectUnsafeCameraDisplacement(float deltaTime)
        {
            if (!StopOnGameplayCameraDisplacement ||
                !hasCameraPlayerLocalBaseline ||
                requestedStopReason.HasValue)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || player.transform == null || player.gameplayCamera == null)
            {
                if (!cameraGuardEvaluationUnavailableLogged)
                {
                    cameraGuardEvaluationUnavailableLogged = true;
                    context?.Logger?.LogWarning(
                        "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.evaluation_unavailable: " +
                        $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                        $"playerPresent={player != null} playerTransformPresent={player?.transform != null} " +
                        $"gameplayCameraPresent={player?.gameplayCamera != null} " +
                        "action='continue_without_guard_evaluation'.");
                }
                return;
            }

            Vector3 current = player.transform.InverseTransformPoint(
                ExternalCameraLocalOwner.ChainWorldPosition(player));

            // Stance-aware viewpoint invariant: a crouch-pose sink (~1.18 m) sits inside both
            // the displacement threshold and the crouch<->stand envelope whitelist below, so
            // the magnitude checks alone let a viewpoint stuck at crouch height while the
            // player stands (or vice versa) run indefinitely. Evaluate it before the early
            // return so the whitelist can no longer mask a stance-mismatched height.
            if (EvaluateStanceViewpointInvariant(player, current, deltaTime))
                return;

            float displacement = Vector3.Distance(current, cameraPlayerLocalPositionAtStart);
            if (displacement <= CameraDisplacementGuardThreshold)
                return;

            float currentDisplacementFromVanillaRest = Vector3.Distance(
                current,
                VanillaCameraPlayerLocalRestExpectation);
            // Built lazily: once the baseline threshold trips every tick reaches this point,
            // but the suppression branches below log at most once per session, so eagerly
            // formatting ~10 fields per tick would be a hot-path allocation for nothing.
            string BuildMeasurements() =>
                $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                $"displacement={displacement:0.###} threshold={CameraDisplacementGuardThreshold:0.###} " +
                $"baseline={DescribeVector(cameraPlayerLocalPositionAtStart)} " +
                $"current={DescribeVector(current)} " +
                $"vanilla_rest_expectation={DescribeVector(VanillaCameraPlayerLocalRestExpectation)} " +
                $"baseline_displacement_from_vanilla_rest={cameraBaselineDisplacementFromVanillaRest:0.###} " +
                $"current_displacement_from_vanilla_rest={currentDisplacementFromVanillaRest:0.###} " +
                $"baseline_source='{CameraDisplacementGuardBaselineSource}' " +
                $"pre_existing_displacement={cameraGuardPreExistingDisplacementDetected} " +
                $"baseline_contaminated={cameraGuardBaselineContaminated}";

            if (LocalCameraOwnedExternally)
            {
                if (!consumerOwnedCameraLogged)
                {
                    consumerOwnedCameraLogged = true;
                    if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                        "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.guard_exempt: " +
                        BuildMeasurements() + " action='continue_exempt'.");
                }
                return;
            }

            // A contaminated reference is never treated as authored damage merely because a
            // later frame is far from it. Movement back toward vanilla rest is evidence that
            // the pre-existing displacement is unwinding, not that this controller worsened it.
            if (cameraGuardPreExistingDisplacementDetected &&
                currentDisplacementFromVanillaRest <= cameraBaselineDisplacementFromVanillaRest)
            {
                if (!cameraGuardPreExistingSuppressionLogged)
                {
                    cameraGuardPreExistingSuppressionLogged = true;
                    context?.Logger?.LogWarning(
                        "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.pre_existing_displacement: " +
                        BuildMeasurements() + " phase='tick' action='continue_pre_existing_not_worsened'.");
                }
                return;
            }

            // Crouch<->stand transitions move the camera well beyond the try_start baseline
            // (crouched baseline ~1.17 vs standing rest 2.351) while staying inside the
            // vanilla-rest envelope. Genuine displacement — teleport, turret grab — exceeds
            // the threshold from both the baseline AND vanilla rest, so a camera still within
            // the envelope is never authored damage worth killing the session over.
            //
            // The envelope is magnitude-only and instantaneous: it measures against BOTH stance
            // rests and never stops for a stance mismatch on its own. A mismatch is true at t=0
            // of every legitimate crouch/stand transition, so stopping there killed legitimate
            // transitions and produced stop/snap/restart churn with the consumer's self-heal.
            // Stance damage is owned solely by EvaluateStanceViewpointInvariant above, which
            // requires the mismatch to persist past vanilla's crouch-glide window.
            bool guardCrouchingKnown = TryReadCrouching(player, out bool guardCrouching);
            CameraRestEnvelopeDecision envelope = CameraRestEnvelopePolicy.Evaluate(
                current.x,
                current.y,
                current.z,
                VanillaCameraPlayerLocalRestExpectation.x,
                VanillaCameraPlayerLocalRestExpectation.z,
                VanillaCameraPlayerLocalRestExpectation.y,
                VanillaCameraCrouchedPlayerLocalRestHeight,
                guardCrouchingKnown,
                guardCrouching,
                CameraDisplacementGuardThreshold,
                StanceViewpointHeightToleranceMeters);
            string BuildEnvelopeMeasurements() =>
                $"crouching={guardCrouching} crouchingKnown={guardCrouchingKnown} " +
                $"stance_rest_height={envelope.StanceRestHeight:0.###} " +
                $"distance_from_stance_rest={envelope.DistanceFromStanceRest:0.###} " +
                $"distance_from_opposite_stance_rest=" +
                $"{envelope.DistanceFromOppositeStanceRest:0.###} " +
                $"stance_height_deviation={envelope.HeightDeviationFromStanceRest:0.###} " +
                $"envelope_basis='{envelope.Basis}'";
            if (envelope.Whitelisted)
            {
                if (!cameraGuardVanillaRestEnvelopeSuppressionLogged)
                {
                    cameraGuardVanillaRestEnvelopeSuppressionLogged = true;
                    if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                        "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.continue: " +
                        BuildMeasurements() + " " + BuildEnvelopeMeasurements() +
                        " action='continue_within_stance_rest_envelope'.");
                }
                return;
            }

            requestedStopReason = InteractionAnimationStopReason.PresenterFailure;
            cameraGuardRequestedStop = true;
            context?.Logger?.LogError(
                "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.stop: " +
                BuildMeasurements() + " " + BuildEnvelopeMeasurements() +
                " action='stop_genuinely_new_displacement'.");
        }

        /// <summary>
        /// Stance-aware half of the camera displacement guard: compares the camera's
        /// player-local height against the expected height for the player's CURRENT stance
        /// (standing rest 2.351 vs crouched rest ~1.17). A mismatch sustained past the vanilla
        /// crouch-glide window trips the same auto-stop recovery path as the magnitude guard.
        /// Returns true when it requested the stop (caller should bail out).
        /// </summary>
        private bool EvaluateStanceViewpointInvariant(
            GameNetcodeStuff.PlayerControllerB player,
            Vector3 cameraPlayerLocal,
            float deltaTime)
        {
            bool crouching;
            bool specialAnimation;
            try
            {
                crouching = player.isCrouching;
                specialAnimation = player.inSpecialInteractAnimation;
            }
            catch
            {
                return false;
            }

            // Special interact animations legitimately move the viewpoint outside both stance
            // heights; vanilla owns the camera there and the auto-stop machinery already
            // yields the session.
            if (specialAnimation)
            {
                stanceViewpointMismatchSeconds = 0f;
                return false;
            }

            // A stance flip restarts the debounce: vanilla glides the camera between the two
            // heights after isCrouching changes, so the frames right after a flip always
            // mismatch legitimately.
            bool stanceChanged =
                !hasStanceViewpointLastCrouchState ||
                stanceViewpointLastCrouchState != crouching;
            if (stanceChanged)
            {
                hasStanceViewpointLastCrouchState = true;
                stanceViewpointLastCrouchState = crouching;
            }

            float expectedHeight = crouching
                ? VanillaCameraCrouchedPlayerLocalRestHeight
                : VanillaCameraPlayerLocalRestExpectation.y;
            float heightDeviation = Mathf.Abs(cameraPlayerLocal.y - expectedHeight);
            if (!StanceViewpointGuardMath.HasSustainedMismatch(
                    stanceChanged,
                    exempt: false,
                    heightDeviation,
                    StanceViewpointHeightToleranceMeters,
                    deltaTime,
                    StanceViewpointMismatchSecondsRequired,
                    ref stanceViewpointMismatchSeconds))
                return false;

            string BuildMeasurements() =>
                $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                $"crouching={crouching} camera_player_local_y={cameraPlayerLocal.y:0.###} " +
                $"expected_height={expectedHeight:0.###} height_deviation={heightDeviation:0.###} " +
                $"tolerance={StanceViewpointHeightToleranceMeters:0.###} " +
                $"sustained_seconds={stanceViewpointMismatchSeconds:0.###} " +
                $"required_seconds={StanceViewpointMismatchSecondsRequired:0.###}";

            if (LocalCameraOwnedExternally)
            {
                if (!stanceViewpointGuardExemptLogged)
                {
                    stanceViewpointGuardExemptLogged = true;
                    if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                        "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.stance_mismatch_exempt: " +
                        BuildMeasurements() + " action='continue_exempt'.");
                }
                return false;
            }

            requestedStopReason = InteractionAnimationStopReason.PresenterFailure;
            cameraGuardRequestedStop = true;
            context?.Logger?.LogError(
                "[LCInteractionAnimationAPI] live_body.camera_displacement_guard.stop: " +
                BuildMeasurements() + " action='stop_stance_mismatched_viewpoint_height'.");
            return true;
        }

        private void CaptureScopedFirstPersonPose(InteractionAnimationManifest.BodyManifest body)
        {
            scopedFirstPersonPoseSnapshot = null;
            if (body == null)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || player != GameNetworkManager.Instance?.localPlayerController ||
                player.playerModelArmsMetarig == null)
            {
                return;
            }

            // CaptureSubtree, not CaptureDescendants: authored clips can write the metarig
            // ROOT's local position, and vanilla never rewrites it — excluding the root left
            // that residue permanent (accumulating viewpoint drift across sessions).
            scopedFirstPersonPoseSnapshot = TransformPoseSnapshot.CaptureSubtree(
                player.playerModelArmsMetarig);
            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.scoped_fp_pose_captured: " +
                $"handle={context.Handle} transforms={scopedFirstPersonPoseSnapshot.Count} " +
                "includesMetarigRoot=True.");
        }

        private void CaptureScopedThirdPersonPose()
        {
            scopedThirdPersonPoseSnapshot = null;
            Transform animatorRoot = bodyAnimator != null ? bodyAnimator.transform : null;
            if (animatorRoot == null)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            Transform gameplayCamera = player != null && player.gameplayCamera != null
                ? player.gameplayCamera.transform
                : null;
            scopedThirdPersonPoseSnapshot = TransformPoseSnapshot.CaptureDescendantsExceptBranch(
                animatorRoot,
                gameplayCamera,
                out Transform excludedCameraBranch);
            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.scoped_tp_pose_captured: " +
                $"handle={context.Handle} transforms={scopedThirdPersonPoseSnapshot.Count} " +
                $"cameraBranchExcluded='{(excludedCameraBranch != null ? excludedCameraBranch.name : "<none>")}'.");
        }

        private void CaptureRigControlPose()
        {
            rigControlPoseSnapshot = null;
            rigControlRoot = null;
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreRigControlPoseEnabled)
                return;

            try
            {
                GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
                Transform armsMetarig = player != null
                    ? player.playerModelArmsMetarig
                    : null;
                rigControlRoot = FindChildRecursive(armsMetarig, "RigArms");
                if (rigControlRoot == null)
                    return;

                rigControlPoseSnapshot = TransformPoseSnapshot.CaptureSubtree(rigControlRoot);
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.rigpose] captured: " +
                    $"handle={context.Handle} transforms={rigControlPoseSnapshot.Count}.");
            }
            catch (Exception exception)
            {
                rigControlPoseSnapshot = null;
                rigControlRoot = null;
                context?.Logger?.LogWarning(
                    "[RestoreSeam.rigpose] capture_failed: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"error='{exception.Message}'.");
            }
        }

        private void RestoreRigControlPose()
        {
            if (rigControlRoot == null)
                return;

            var pristineRestoredTransforms = new HashSet<Transform>();
            int pristineRestored = 0;
            bool pristineBaselineUsed = false;
            try
            {
                GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
                pristineBaselineUsed =
                    InteractionAnimationApiRestoreDiagnostics.TryRestorePristineRigControlPose(
                        player,
                        rigControlRoot,
                        pristineRestoredTransforms,
                        out pristineRestored);
            }
            catch (Exception exception)
            {
                pristineRestoredTransforms.Clear();
                pristineRestored = 0;
                context?.Logger?.LogWarning(
                    "[RestoreSeam.rigpose] pristine_restore_dispatch_failed: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"error='{exception.Message}'.");
            }

            int equipFallbackRestored = rigControlPoseSnapshot != null
                ? rigControlPoseSnapshot.RestoreExcept(pristineRestoredTransforms)
                : 0;
            if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                "[RestoreSeam.rigpose] restored: " +
                $"handle={context.Handle} pristineBaselineUsed={pristineBaselineUsed} " +
                $"pristineRestored={pristineRestored} " +
                $"equipFallbackRestored={equipFallbackRestored} " +
                $"equipCaptured={(rigControlPoseSnapshot != null ? rigControlPoseSnapshot.Count : 0)}.");
        }

        private void CaptureThirdPersonRigControlPose()
        {
            thirdPersonRigControlPoseSnapshot = null;
            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            bool localPlayer = IsLocalPlayer(player);
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreThirdPersonRigControlPoseEnabled)
            {
                if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                    "[RestoreSeam.tprig] capture_skipped: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"localPlayer={localPlayer} enabled=False " +
                    "reason='kill_switch_disabled' action='leave_third_person_rig_unchanged'.");
                return;
            }

            if (player == null || player.playerBodyAnimator == null)
            {
                if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                    "[RestoreSeam.tprig] capture_skipped: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"localPlayer={localPlayer} enabled=True " +
                    $"playerPresent={player != null} animatorPresent={player?.playerBodyAnimator != null} " +
                    "reason='player_or_animator_missing' action='restore_unavailable'.");
                return;
            }

            try
            {
                thirdPersonRigControlPoseSnapshot =
                    InteractionAnimationApiRestoreDiagnostics
                        .CaptureThirdPersonRigControlPose(player);
                if (thirdPersonRigControlPoseSnapshot == null ||
                    thirdPersonRigControlPoseSnapshot.TotalCount == 0)
                {
                    thirdPersonRigControlPoseSnapshot = null;
                    if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                        "[RestoreSeam.tprig] capture_skipped: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"localPlayer={localPlayer} enabled=True " +
                        "reason='third_person_rig_unavailable' action='restore_unavailable'.");
                    return;
                }

                if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                    "[RestoreSeam.tprig] captured: " +
                    $"frame={Time.frameCount} handle={context.Handle} " +
                    $"localPlayer={localPlayer} enabled=True " +
                    $"complete={thirdPersonRigControlPoseSnapshot.IsComplete} " +
                    $"missing='{thirdPersonRigControlPoseSnapshot.MissingTargets}' " +
                    $"fullPoseTransforms={thirdPersonRigControlPoseSnapshot.FullPoseCount} " +
                    $"rotationOnlyTransforms={thirdPersonRigControlPoseSnapshot.RotationOnlyCount} " +
                    "source='session_entry_equip_fallback'.");
            }
            catch (Exception exception)
            {
                thirdPersonRigControlPoseSnapshot = null;
                if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                    "[RestoreSeam.tprig] capture_skipped: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"localPlayer={localPlayer} enabled=True " +
                    $"reason='capture_failed:{exception.Message}' action='restore_unavailable'.");
            }
        }

        private void RestoreThirdPersonRigControlPose(bool animatorRestored)
        {
            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            bool localPlayer = IsLocalPlayer(player);
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreThirdPersonRigControlPoseEnabled)
            {
                if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                    "[RestoreSeam.tprig] restore_skipped: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"localPlayer={localPlayer} enabled=False " +
                    "reason='kill_switch_disabled' action='leave_third_person_rig_unchanged'.");
                return;
            }

            if (!animatorRestored)
            {
                if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                    "[RestoreSeam.tprig] restore_skipped: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"localPlayer={localPlayer} enabled=True " +
                    "reason='animator_ownership_restore_rejected' action='respect_external_owner'.");
                return;
            }

            if (thirdPersonRigControlPoseSnapshot == null)
            {
                if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                    "[RestoreSeam.tprig] restore_skipped: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"localPlayer={localPlayer} enabled=True " +
                    "reason='session_entry_snapshot_unavailable' action='leave_third_person_rig_unchanged'.");
                return;
            }

            var pristineRestoredTransforms = new HashSet<Transform>();
            int pristineFullPoseRestored = 0;
            int pristineRotationOnlyRestored = 0;
            bool pristineBaselineUsed = false;
            string pristineGateReason;
            try
            {
                pristineBaselineUsed =
                    InteractionAnimationApiRestoreDiagnostics
                        .TryRestorePristineThirdPersonRigControlPose(
                            player,
                            pristineRestoredTransforms,
                            out pristineFullPoseRestored,
                            out pristineRotationOnlyRestored,
                            out pristineGateReason);
            }
            catch (Exception exception)
            {
                pristineRestoredTransforms.Clear();
                pristineFullPoseRestored = 0;
                pristineRotationOnlyRestored = 0;
                pristineGateReason = "dispatch_failed:" + exception.Message;
            }

            if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                "[RestoreSeam.tprig] pristine_restore_gate: " +
                $"frame={Time.frameCount} handle={context.Handle} " +
                $"localPlayer={localPlayer} " +
                $"enabled={InteractionAnimationApiRestoreDiagnostics.RestorePristineThirdPersonRigControlPoseEnabled} " +
                $"baselineUsed={pristineBaselineUsed} reason='{pristineGateReason}' " +
                $"fullPoseRestored={pristineFullPoseRestored} " +
                $"rotationOnlyRestored={pristineRotationOnlyRestored}.");

            int equipFallbackFullPoseRestored;
            int equipFallbackRotationOnlyRestored;
            try
            {
                thirdPersonRigControlPoseSnapshot.RestoreExcept(
                    pristineRestoredTransforms,
                    null,
                    out equipFallbackFullPoseRestored,
                    out equipFallbackRotationOnlyRestored);
            }
            catch (Exception exception)
            {
                if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                    "[RestoreSeam.tprig] restore_failed: " +
                    $"frame={Time.frameCount} handle={context.Handle} " +
                    $"localPlayer={localPlayer} enabled=True " +
                    $"reason='equip_fallback_failed:{exception.Message}' action='continue_teardown'.");
                return;
            }
            if (SeamLoggingEnabled) RestoreLogger?.LogInfo(
                "[RestoreSeam.tprig] restored: " +
                $"frame={Time.frameCount} handle={context.Handle} " +
                $"localPlayer={localPlayer} enabled=True " +
                $"pristineBaselineUsed={pristineBaselineUsed} " +
                $"pristineFullPoseRestored={pristineFullPoseRestored} " +
                $"pristineRotationOnlyRestored={pristineRotationOnlyRestored} " +
                $"equipFallbackFullPoseRestored={equipFallbackFullPoseRestored} " +
                $"equipFallbackRotationOnlyRestored={equipFallbackRotationOnlyRestored} " +
                $"equipCaptured={thirdPersonRigControlPoseSnapshot.TotalCount}.");
        }

        /// <summary>
        /// Stop-seam twin of the camera-rotation snap-to-rest: restores the camera chain local
        /// positions (CameraContainer, gameplay camera, arms metarig root, local-arms transform)
        /// to their authored defaults. Authored clips playing on playerBodyAnimator can write
        /// positions on these transforms; vanilla only ever derives them from each other, so
        /// residue left here at Stop otherwise persists for the rest of the game and stacks
        /// across sessions. Positions only — rotation is owned by ReapplySeamCameraRotation.
        /// </summary>
        /// <summary>
        /// Moves the gameplay camera's player-local height onto the rest height of the stance
        /// the player is actually in, by repositioning the CAMERA CONTAINER — never the gameplay
        /// camera itself.
        ///
        /// The gameplay camera is a child of <c>cameraContainerTransform</c>, and the pristine
        /// capture proves its vanilla invariant local position is (0,0,0). Writing the camera's
        /// world position therefore baked a permanent offset into its local position (-1.19 m
        /// after a crouched stop) that nothing ever cleared: the session-start heal skips while
        /// crouched, and consumers' janitors are rotation-only. Baked offset plus the vanilla
        /// CrouchDown container pose put the viewpoint below the floor. Vanilla rewrites the
        /// container's local position every frame, so a container-level correction is transient
        /// and self-healing; a camera-level one is forever.
        /// </summary>
        private void ApplyStanceRestHeightSnap(
            GameNetcodeStuff.PlayerControllerB player,
            bool crouching,
            InteractionAnimationStopReason stopReason,
            string phase,
            string reason)
        {
            if (player == null || player.gameplayCamera == null || player.transform == null)
                return;

            Transform cameraTransform = player.gameplayCamera.transform;
            Vector3 before = player.transform.InverseTransformPoint(
                ExternalCameraLocalOwner.ChainWorldPosition(player));
            float stanceRestHeight = StanceRestHeight(crouching);
            CameraHorizontalRestoreTarget horizontalTarget =
                CameraStanceRestorePolicy.ResolveHorizontalTarget(
                    currentX: before.x,
                    currentZ: before.z,
                    sessionEntryX: cameraPlayerLocalPositionAtStart.x,
                    sessionEntryZ: cameraPlayerLocalPositionAtStart.z,
                    hasSessionEntry: hasCameraPlayerLocalBaseline,
                    vanillaRestX: VanillaCameraPlayerLocalRestExpectation.x,
                    vanillaRestZ: VanillaCameraPlayerLocalRestExpectation.z,
                    horizontalTolerance: CameraHorizontalRestToleranceMeters);
            Vector3 target = new Vector3(
                horizontalTarget.X,
                stanceRestHeight,
                horizontalTarget.Z);

            // Step 1: the camera's own local position goes back to pristine before anything is
            // measured, so the container correction below is computed against a clean chain.
            string cameraLocalRestore = RestorePristineGameplayCameraLocalPosition(player);

            // Step 2: apply the correction on the container, which is what vanilla clips author
            // and what vanilla re-derives every frame.
            Transform container = SafeCameraContainerTransform(player);
            string correctionTarget;
            if (container != null && !ReferenceEquals(container, cameraTransform) &&
                cameraTransform.IsChildOf(container))
            {
                Vector3 desiredWorld = player.transform.TransformPoint(target);
                container.position +=
                    desiredWorld - ExternalCameraLocalOwner.ChainWorldPosition(player);
                correctionTarget = "camera_container";
            }
            else
            {
                // No usable container: leaving the chain alone is strictly better than writing
                // the camera's world position, which is the residue-baking defect itself.
                correctionTarget = "unavailable_no_container";
            }

            Vector3 after = player.transform.InverseTransformPoint(
                ExternalCameraLocalOwner.ChainWorldPosition(player));
            string horizontalSource = horizontalTarget.UsedSessionEntry
                ? "session_entry"
                : "vanilla_rest_fallback";
            if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                "[RestoreSeam.camerachain] stance_rest_snap_applied: " +
                $"frame={Time.frameCount} " +
                $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                $"phase='{phase}' stopReason='{stopReason}' crouching={crouching} " +
                $"beforePlayerLocal={DescribeVector(before)} " +
                $"targetPlayerLocal={DescribeVector(target)} " +
                $"afterPlayerLocal={DescribeVector(after)} " +
                $"sessionEntryPlayerLocal={DescribeVector(cameraPlayerLocalPositionAtStart)} " +
                $"hasSessionEntry={hasCameraPlayerLocalBaseline} " +
                $"horizontalSource='{horizontalSource}' " +
                $"stanceRestHeight={stanceRestHeight:0.###} " +
                $"correctionTarget='{correctionTarget}' " +
                $"cameraLocalRestore='{cameraLocalRestore}' " +
                $"reason='{reason}' action='snap_to_stance_rest_pose'.");
        }

        private static Animator SafePlayerBodyAnimator(
            GameNetcodeStuff.PlayerControllerB player)
        {
            try { return player != null ? player.playerBodyAnimator : null; }
            catch { return null; }
        }

        private static Transform SafeCameraContainerTransform(
            GameNetcodeStuff.PlayerControllerB player)
        {
            try { return player != null ? player.cameraContainerTransform : null; }
            catch { return null; }
        }

        /// <summary>
        /// Seam logging outlives the session context: the camera pin's deferred release runs two
        /// LateUpdates after <c>Stop</c> has already cleared <c>context</c>.
        /// </summary>
        private BepInEx.Logging.ManualLogSource SeamLogger => context?.Logger ?? pinReleaseLogger;

        private string SeamHandle =>
            context != null ? context.Handle.ToString() : (pinReleaseHandle ?? "<none>");

        /// <summary>
        /// Puts <c>gameplayCamera.localPosition</c> back on its pristine value when it has
        /// drifted, unless another mod owns that position. Returns a short outcome token for
        /// the caller's log line.
        /// </summary>
        private string RestorePristineGameplayCameraLocalPosition(
            GameNetcodeStuff.PlayerControllerB player)
        {
            if (player == null || player.gameplayCamera == null)
                return "camera_missing";

            if (ExternalCameraLocalOwner.IsActiveForPlayer(player))
                return "owned_externally";

            if (!InteractionAnimationApiRestoreDiagnostics
                    .TryGetPristineCameraChainLocalPosition(
                        player,
                        "gameplayCamera",
                        out Vector3 pristineLocal,
                        out string source))
            {
                return "pristine_unavailable";
            }

            Transform cameraTransform = player.gameplayCamera.transform;
            Vector3 current = cameraTransform.localPosition;
            Vector3 delta = current - pristineLocal;
            if (!CameraStanceRestorePolicy.ExceedsResidueTolerance(
                    delta.x,
                    delta.y,
                    delta.z,
                    CameraChainLocalResidueToleranceMeters))
            {
                return "already_pristine";
            }

            cameraTransform.localPosition = pristineLocal;
            SeamLogger?.LogWarning(
                "[RestoreSeam.camerachain] camera_local_residue_cleared: " +
                $"frame={Time.frameCount} handle={SeamHandle} " +
                $"beforeLocal={DescribeVector(current)} " +
                $"pristineLocal={DescribeVector(pristineLocal)} " +
                $"source='{source}' action='restore_pristine_camera_local_position'.");
            return "restored";
        }

        /// <summary>
        /// End-of-teardown tripwire. Originally it only measured
        /// <c>gameplayCamera.localPosition</c> — which no code path in this presenter can ever
        /// write, so the check was structurally always 'pristine' and proved nothing. The arms
        /// chain is where authored clips DO leave residue, so localArmsTransform and
        /// playerModelArmsMetarig are now measured against the same pristine capture at the same
        /// 1 mm tolerance. The camera fields are kept verbatim for log continuity.
        /// </summary>
        private void LogCameraChainTeardownResidueCheck(
            GameNetcodeStuff.PlayerControllerB player,
            string phase)
        {
            try
            {
                if (player == null || player.gameplayCamera == null)
                    return;

                if (!InteractionAnimationApiRestoreDiagnostics
                        .TryGetPristineCameraChainLocalPosition(
                            player,
                            "gameplayCamera",
                            out Vector3 pristineLocal,
                            out string source))
                {
                    return;
                }

                Vector3 current = player.gameplayCamera.transform.localPosition;
                Vector3 delta = current - pristineLocal;
                // Another mod's own camera offset is not residue this seam left behind.
                bool cameraLocalOwnedExternally = ExternalCameraLocalOwner.IsActiveForPlayer(player);
                bool residue = !cameraLocalOwnedExternally &&
                    CameraStanceRestorePolicy.ExceedsResidueTolerance(
                        delta.x,
                        delta.y,
                        delta.z,
                        CameraChainLocalResidueToleranceMeters);
                residue = residue ||
                    (!cameraLocalOwnedExternally &&
                     ChainTargetHasResidue(
                         player, "localArmsTransform", SafeLocalArmsTransform(player))) ||
                    ChainTargetHasResidue(
                        player, "playerModelArmsMetarig", SafeArmsMetarigTransform(player));
                if (!residue && !SeamLoggingEnabled)
                    return;

                string measurements =
                    $"frame={Time.frameCount} handle={SeamHandle} " +
                    $"phase='{phase}' " +
                    $"gameplayCameraLocal={DescribeVector(current)} " +
                    $"pristineLocal={DescribeVector(pristineLocal)} " +
                    $"residue={DescribeVector(delta)} " +
                    $"tolerance={CameraChainLocalResidueToleranceMeters:0.####} " +
                    $"source='{source}' " +
                    $"cameraLocalOwnedExternally={cameraLocalOwnedExternally} " +
                    DescribeChainTargetResidue(
                        player, "localArmsTransform", "localArms",
                        SafeLocalArmsTransform(player)) + " " +
                    DescribeChainTargetResidue(
                        player, "playerModelArmsMetarig", "armsMetarig",
                        SafeArmsMetarigTransform(player));
                if (residue)
                {
                    SeamLogger?.LogWarning(
                        "[RestoreSeam.camerachain] teardown_residue_check: " +
                        measurements + " result='residue_left' action='investigate'.");
                    return;
                }

                if (SeamLoggingEnabled) SeamLogger?.LogInfo(
                    "[RestoreSeam.camerachain] teardown_residue_check: " +
                    measurements + " result='pristine' action='none'.");
            }
            catch (Exception exception)
            {
                if (SeamLoggingEnabled) SeamLogger?.LogInfo(
                    "[RestoreSeam.camerachain] teardown_residue_check: " +
                    $"frame={Time.frameCount} phase='{phase}' " +
                    $"error='{exception.Message}' result='unavailable' action='none'.");
            }
        }

        /// <summary>
        /// One camera-chain target's local-position residue, formatted for the teardown tripwire.
        /// <paramref name="targetName"/> is the key inside the pristine
        /// <c>CameraChainPoseSnapshot</c>; <paramref name="label"/> prefixes the log fields.
        /// </summary>
        private string DescribeChainTargetResidue(
            GameNetcodeStuff.PlayerControllerB player,
            string targetName,
            string label,
            Transform target)
        {
            if (target == null)
                return $"{label}Local=<unresolved> {label}Residue=<unresolved>";

            if (!InteractionAnimationApiRestoreDiagnostics
                    .TryGetPristineCameraChainLocalPosition(
                        player,
                        targetName,
                        out Vector3 pristineLocal,
                        out string source))
            {
                return $"{label}Local={DescribeVector(target.localPosition)} " +
                    $"{label}Residue=<pristine_unavailable>";
            }

            Vector3 current = target.localPosition;
            Vector3 delta = current - pristineLocal;
            return $"{label}Local={DescribeVector(current)} " +
                $"{label}PristineLocal={DescribeVector(pristineLocal)} " +
                $"{label}Residue={DescribeVector(delta)} " +
                $"{label}ResidueDetected={ExceedsChainResidue(delta)} " +
                $"{label}Source='{source}'";
        }

        private static bool ChainTargetHasResidue(
            GameNetcodeStuff.PlayerControllerB player,
            string targetName,
            Transform target)
        {
            return target != null &&
                InteractionAnimationApiRestoreDiagnostics
                    .TryGetPristineCameraChainLocalPosition(
                        player,
                        targetName,
                        out Vector3 pristineLocal,
                        out _) &&
                ExceedsChainResidue(target.localPosition - pristineLocal);
        }

        private static bool ExceedsChainResidue(Vector3 delta)
        {
            return CameraStanceRestorePolicy.ExceedsResidueTolerance(
                delta.x,
                delta.y,
                delta.z,
                CameraChainLocalResidueToleranceMeters);
        }

        private static Transform SafeLocalArmsTransform(
            GameNetcodeStuff.PlayerControllerB player)
        {
            try { return player != null ? player.localArmsTransform : null; }
            catch { return null; }
        }

        private static Transform SafeArmsMetarigTransform(
            GameNetcodeStuff.PlayerControllerB player)
        {
            try { return player != null ? player.playerModelArmsMetarig : null; }
            catch { return null; }
        }

        /// <summary>
        /// #37: puts the arms chain back on its pristine local positions immediately before the
        /// controller swap, so the rebind captures canonical rest-pose write-defaults instead of
        /// the player's current stance. See <see cref="ControllerSwapBindPosePolicy"/>.
        /// </summary>
        private void NormalizeBindPoseBeforeControllerSwap()
        {
            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null)
                return;
            NormalizeBindPoseTarget(player, "localArmsTransform", SafeLocalArmsTransform(player));
            NormalizeBindPoseTarget(
                player, "playerModelArmsMetarig", SafeArmsMetarigTransform(player));
        }

        private void NormalizeBindPoseTarget(
            GameNetcodeStuff.PlayerControllerB player,
            string targetName,
            Transform target)
        {
            try
            {
                if (target == null)
                    return;

                bool pristineAvailable = InteractionAnimationApiRestoreDiagnostics
                    .TryGetPristineCameraChainLocalPosition(
                        player, targetName, out Vector3 pristineLocal, out string source);
                Vector3 current = target.localPosition;
                Vector3 delta = current - pristineLocal;
                if (!ControllerSwapBindPosePolicy.ShouldRestoreBeforeSwap(
                        pristineAvailable,
                        delta.x,
                        delta.y,
                        delta.z,
                        CameraChainLocalResidueToleranceMeters))
                    return;

                target.localPosition = pristineLocal;
                if (InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                {
                    context?.Logger?.LogInfo(
                        "[RestoreSeam.bindpose] bind_pose_normalized: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"target='{targetName}' beforeLocal={DescribeVector(current)} " +
                        $"pristineLocal={DescribeVector(pristineLocal)} source='{source}' " +
                        "action='restore_pristine_before_controller_swap'.");
                }
            }
            catch (Exception exception)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.bindpose] bind_pose_normalization_skipped: " +
                    $"frame={Time.frameCount} target='{targetName}' " +
                    $"reason='{exception.Message}'.");
            }
        }

        private void ApplyCameraChainPositionSnapToRest(
            InteractionAnimationStopReason stopReason)
        {
            if (!PreserveGameplayCamera)
                return;

            if (!InteractionAnimationApiRestoreDiagnostics
                    .RestoreCameraChainPositionSnapToRestEnabled)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerachain] snap_skipped: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='kill_switch_disabled' action='leave_camera_chain'.");
                return;
            }

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || !IsLocalPlayer(player))
                return;

            if (LocalCameraOwnedExternally)
            {
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerachain] snap_skipped: " +
                    $"frame={Time.frameCount} handle={context.Handle} " +
                    "reason='local_camera_owned_externally' action='leave_camera_chain'.");
                return;
            }

            try
            {
                bool crouching = false;
                bool specialAnimation = false;
                try
                {
                    crouching = player.isCrouching;
                    specialAnimation = player.inSpecialInteractAnimation;
                }
                catch { }
                // A guard stop means the camera is at a height the guard just rejected. Skipping
                // the snap there leaves that wrong height in place, and the next session's
                // baseline capture adopts it — the observed 1.60 -> 0.43 -> 0.38 cascade. The
                // "legitimately displaced" exemption therefore only applies to ordinary stops.
                bool guardStop = cameraGuardRequestedStop ||
                    stopReason == InteractionAnimationStopReason.PresenterFailure;
                // A crouched stop is legitimately displaced but has a KNOWN rest height, so
                // heal toward the crouched rest instead of leaving session residue in the
                // chain. Special interact animations have no such known target — skipping is
                // still the only safe option there on an ordinary stop.
                bool crouchRestHeal = crouching && !specialAnimation;
                if (specialAnimation && !guardStop)
                {
                    if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                        "[RestoreSeam.camerachain] snap_skipped: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"crouching={crouching} specialAnimation={specialAnimation} " +
                        "reason='legitimately_displaced_state' action='leave_camera_chain'.");
                    return;
                }

                Vector3 beforePlayerLocal = player.gameplayCamera != null
                    ? player.transform.InverseTransformPoint(
                        ExternalCameraLocalOwner.ChainWorldPosition(player))
                    : Vector3.zero;

                // Guard stop: put the viewpoint back on the current stance's rest height before
                // (and independently of) the pristine chain restore, which only knows the
                // authored standing defaults. This is what stops the descending cascade.
                if (guardStop)
                {
                    ApplyStanceRestHeightSnap(
                        player,
                        crouching,
                        stopReason,
                        "pre_pristine",
                        "displacement_guard_stop");
                }

                if (!InteractionAnimationApiRestoreDiagnostics
                        .TryRestorePristineCameraChainPositions(
                            player,
                            out int restored,
                            out string reason,
                            out string baselineSource))
                {
                    // The stance snap above still stands; the stabilizer must adopt it or its
                    // deferred LateUpdates would restore the rejected height.
                    if (guardStop)
                        cameraPositionStabilizer?.RetargetToCurrentPosition();
                    if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                        "[RestoreSeam.camerachain] snap_skipped: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"reason='{reason}' guardStop={guardStop} action='leave_camera_chain'.");
                    return;
                }

                // The pristine chain carries the authored STANDING defaults, so a crouched exit
                // can still legitimately need the crouch rest height re-asserted. It is measured
                // first and only corrected when it actually deviates: an unconditional re-snap
                // re-applied a stop-time write to an already-correct chain, which is how the
                // permanent camera-local offset was baked in the first place.
                if ((guardStop || crouchRestHeal) && crouching)
                {
                    Vector3 postPristinePlayerLocal = player.gameplayCamera != null
                        ? player.transform.InverseTransformPoint(
                            ExternalCameraLocalOwner.ChainWorldPosition(player))
                        : Vector3.zero;
                    CameraHorizontalRestoreTarget postPristineHorizontal =
                        CameraStanceRestorePolicy.ResolveHorizontalTarget(
                            currentX: postPristinePlayerLocal.x,
                            currentZ: postPristinePlayerLocal.z,
                            sessionEntryX: cameraPlayerLocalPositionAtStart.x,
                            sessionEntryZ: cameraPlayerLocalPositionAtStart.z,
                            hasSessionEntry: hasCameraPlayerLocalBaseline,
                            vanillaRestX: VanillaCameraPlayerLocalRestExpectation.x,
                            vanillaRestZ: VanillaCameraPlayerLocalRestExpectation.z,
                            horizontalTolerance: CameraHorizontalRestToleranceMeters);
                    bool needsCorrection = CameraStanceRestorePolicy.NeedsStanceCorrection(
                        currentX: postPristinePlayerLocal.x,
                        currentY: postPristinePlayerLocal.y,
                        currentZ: postPristinePlayerLocal.z,
                        targetX: postPristineHorizontal.X,
                        targetY: StanceRestHeight(true),
                        targetZ: postPristineHorizontal.Z,
                        heightTolerance: StanceViewpointHeightToleranceMeters,
                        horizontalTolerance: CameraHorizontalRestToleranceMeters);
                    if (needsCorrection)
                    {
                        ApplyStanceRestHeightSnap(
                            player,
                            true,
                            stopReason,
                            "post_pristine",
                            guardStop ? "displacement_guard_stop" : "crouch_rest_heal");
                    }
                    else
                    {
                        if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                            "[RestoreSeam.camerachain] stance_rest_snap_skipped: " +
                            $"frame={Time.frameCount} handle={context.Handle} " +
                            $"phase='post_pristine' stopReason='{stopReason}' " +
                            $"playerLocal={DescribeVector(postPristinePlayerLocal)} " +
                            $"stanceRestHeight={StanceRestHeight(true):0.###} " +
                            "reason='chain_already_within_stance_tolerance' " +
                            "action='leave_camera_chain'.");
                    }
                }

                Vector3 afterPlayerLocal = player.gameplayCamera != null
                    ? player.transform.InverseTransformPoint(
                        ExternalCameraLocalOwner.ChainWorldPosition(player))
                    : Vector3.zero;
                // The restore-scoped stabilizer memorized the stop-entry (pre-snap) camera
                // position; without retargeting, its final restore and two deferred LateUpdates
                // would undo this snap and re-accumulate camera-chain residue across sessions.
                bool stabilizerRetargeted = false;
                if (cameraPositionStabilizer != null)
                {
                    cameraPositionStabilizer.RetargetToCurrentPosition();
                    stabilizerRetargeted = true;
                }
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.camerachain] snap_applied: " +
                    $"frame={Time.frameCount} handle={context.Handle} " +
                    $"restoredTransforms={restored} " +
                    $"beforePlayerLocal={DescribeVector(beforePlayerLocal)} " +
                    $"afterPlayerLocal={DescribeVector(afterPlayerLocal)} " +
                    $"source='{baselineSource}' " +
                    $"stabilizerRetargeted={stabilizerRetargeted}.");
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.camerachain] snap_failed: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"error='{exception.Message}'.");
            }
            finally
            {
                // Tripwire for the whole class of defect this seam has produced: whatever path
                // the teardown took, the gameplay camera's own local position must be pristine.
                LogCameraChainTeardownResidueCheck(player, "camera_chain_snap");
            }
        }

        /// <summary>
        /// #41: the seam's last word on the arms chain. Both write-back owners tick on the
        /// final evaluated pose (they are tolerance-gated no-ops when the capture is healthy),
        /// then vanilla's arms glue is reproduced so the frame rendered from this seam matches
        /// the one vanilla produces next frame. Used at Start (which never had a glue step)
        /// and again at Stop after its final animator and rig evaluations.
        /// </summary>
        private void ApplySeamOwnersAndArmsGlue(string phase)
        {
            try
            {
                ArmsMetarigWriteBackOwner.LateUpdateTick();
                MetarigRootWriteBackOwner.LateUpdateTick("seam_" + phase);
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.armsglue] seam_owner_tick_failed: " +
                    $"frame={Time.frameCount} phase={phase} reason='{exception.Message}'.");
            }
            ApplyVanillaLocalArmsGlueBeforeRigEvaluation();
        }

        private void ApplyVanillaLocalArmsGlueBeforeRigEvaluation()
        {
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreVanillaArmsGlueEnabled)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (!IsLocalPlayer(player))
                return;

            try
            {
                bool inSpecialInteractAnimation = player.inSpecialInteractAnimation;
                bool localArmsMatchCamera = player.localArmsMatchCamera;
                string branch = inSpecialInteractAnimation
                    ? "specialanim"
                    : localArmsMatchCamera ? "lateupdate" : "update";
                if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                    "[RestoreSeam.armsglue] gates: " +
                    $"frame={Time.frameCount} handle={context.Handle} " +
                    $"inSpecialInteractAnimation={inSpecialInteractAnimation} " +
                    $"localArmsMatchCamera={localArmsMatchCamera} branch={branch}.");

                Transform armsMetarig = player.playerModelArmsMetarig;
                if (armsMetarig == null)
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.armsglue] required_transform_missing: " +
                        $"frame={Time.frameCount} handle={context.Handle} branch={branch} " +
                        "missing='playerModelArmsMetarig'.");
                    return;
                }

                if (inSpecialInteractAnimation)
                {
                    // Match PlayerControllerB.Update's special-interaction else branch. Vanilla's
                    // head-bob-off camera Y pin is also gated off during special interactions.
                    armsMetarig.localEulerAngles = new Vector3(-90f, 0f, 0f);
                    return;
                }

                bool headBobbingEnabled = true;
                try
                {
                    headBobbingEnabled = IngamePlayerSettings.Instance.settings.headBobbing;
                }
                catch (Exception exception)
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.armsglue] head_bob_read_failed: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"branch={branch} error='{exception.Message}'.");
                }

                Transform cameraContainer = player.cameraContainerTransform;
                if (!headBobbingEnabled && cameraContainer != null && armsMetarig != null)
                {
                    cameraContainer.position = new Vector3(
                        cameraContainer.position.x,
                        armsMetarig.position.y,
                        cameraContainer.position.z);
                }
                else if (!headBobbingEnabled)
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.armsglue] camera_y_pin_transform_missing: " +
                        $"frame={Time.frameCount} handle={context.Handle} branch={branch} " +
                        $"cameraContainerPresent={cameraContainer != null}.");
                }

                Transform localArms = player.localArmsTransform;
                Transform armsRotationTarget = player.localArmsRotationTarget;
                if (localArms == null || armsRotationTarget == null)
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.armsglue] required_transform_missing: " +
                        $"frame={Time.frameCount} handle={context.Handle} branch={branch} " +
                        $"localArmsPresent={localArms != null} " +
                        $"rotationTargetPresent={armsRotationTarget != null}.");
                    return;
                }

                if (localArmsMatchCamera)
                {
                    Camera gameplayCamera = player.gameplayCamera;
                    if (cameraContainer == null || gameplayCamera == null)
                    {
                        context?.Logger?.LogWarning(
                            "[RestoreSeam.armsglue] required_transform_missing: " +
                            $"frame={Time.frameCount} handle={context.Handle} branch={branch} " +
                            $"cameraContainerPresent={cameraContainer != null} " +
                            $"gameplayCameraPresent={gameplayCamera != null}.");
                        return;
                    }

                    // Match PlayerControllerB.LateUpdate: camera Y first, then local-arms
                    // position, then arms-metarig rotation.
                    localArms.position =
                        cameraContainer.position + gameplayCamera.transform.up * -0.5f;
                }
                else
                {
                    // Match PlayerControllerB.Update's exact ordering: compute position from the
                    // metarig's current pre-assignment orientation, then rotate the metarig.
                    localArms.position =
                        armsMetarig.position + armsMetarig.forward * -0.445f;

                    // Vanilla lerps this rotation by 15f * Time.deltaTime. Restore instead snaps
                    // to the converged steady-state target so one stale lerp step cannot survive
                    // into the seam frame evaluated below.
                }

                armsMetarig.rotation = armsRotationTarget.rotation;
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.armsglue] apply_failed: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"error='{exception.Message}'.");
            }
        }

        private void RestoreScopedFirstPersonPose()
        {
            if (scopedFirstPersonPoseSnapshot == null)
                return;

            int restored = scopedFirstPersonPoseSnapshot.Restore();
            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.scoped_fp_pose_restored: " +
                $"handle={context.Handle} restored={restored} " +
                $"captured={scopedFirstPersonPoseSnapshot.Count}.");
        }

        private void RestoreScopedThirdPersonPose()
        {
            if (scopedThirdPersonPoseSnapshot == null)
                return;

            int restored = scopedThirdPersonPoseSnapshot.Restore();
            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.scoped_tp_pose_restored: " +
                $"handle={context.Handle} restored={restored} " +
                $"captured={scopedThirdPersonPoseSnapshot.Count}.");
        }

        public bool TrySetAnimatorParameter(string parameterName, AnimatorControllerParameterType parameterType, float value)
        {
            if (!active || bodyAnimator == null || string.IsNullOrWhiteSpace(parameterName) ||
                !HasParameter(parameterName, parameterType))
            {
                return false;
            }

            try
            {
                switch (parameterType)
                {
                    case AnimatorControllerParameterType.Bool:
                        bodyAnimator.SetBool(parameterName, value != 0f);
                        return true;
                    case AnimatorControllerParameterType.Int:
                        bodyAnimator.SetInteger(parameterName, (int)value);
                        return true;
                    case AnimatorControllerParameterType.Float:
                        bodyAnimator.SetFloat(parameterName, value);
                        return true;
                    case AnimatorControllerParameterType.Trigger:
                        bodyAnimator.ResetTrigger(parameterName);
                        bodyAnimator.SetTrigger(parameterName);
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

        /// <summary>
        /// Fires the controller's exit trigger so the put-away (Hide) state plays, and reports
        /// how long the caller should wait before Stop restores the vanilla controller.
        /// </summary>
        public float BeginExit()
        {
            InteractionAnimationManifest.BodyManifest body = context?.Manifest?.body;
            if (!active || bodyAnimator == null || body == null || exitRequested)
                return 0f;

            exitRequested = true;
            // Exit-begin sample: still fully mid-session, nothing restored yet.
            LogMidSessionSample("exit_begin");
            SetBoolIfExists(body.activeBool, false);
            FireTriggerIfExists(body.exitTrigger);
            float exitSeconds = Mathf.Max(0f, body.exitSeconds);
            exitElapsedSeconds = 0f;
            exitDurationSeconds = exitSeconds;
            layerWeights?.BeginExit();
            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.exit_begun: " +
                $"frame={Time.frameCount} handle={context.Handle} " +
                $"exitSeconds={exitSeconds:0.###} propAttached={propInstance != null}.");
            return exitSeconds;
        }

        // 0 = idle, 1 = walking, 2 = sprinting — matched by the shell controller's movement
        // transitions so the walk/run first-person loops play while moving with the item out.
        // Bound once as ref accessors: a FieldInfo.GetValue per local tick boxed the bool every
        // frame. Null when this game build lacks the field, which keeps the fallbacks below.
        private static readonly HarmonyLib.AccessTools.FieldRef<GameNetcodeStuff.PlayerControllerB, bool>
            VanillaIsWalkingRef = BindVanillaField<bool>("isWalking");

        private static readonly HarmonyLib.AccessTools.FieldRef<GameNetcodeStuff.PlayerControllerB, bool>
            VanillaIsJumpingRef = BindVanillaField<bool>("isJumping");

        // Vanilla's 0 to 1 weight of the hands-on-wall arm pose; layers that yield to it fade by it.
        private static readonly HarmonyLib.AccessTools.FieldRef<GameNetcodeStuff.PlayerControllerB, float>
            VanillaHandsOnWallWeightRef = BindVanillaField<float>("handsOnWallWeight");

        private static HarmonyLib.AccessTools.FieldRef<GameNetcodeStuff.PlayerControllerB, T>
            BindVanillaField<T>(string fieldName)
        {
            try
            {
                System.Reflection.FieldInfo field = typeof(GameNetcodeStuff.PlayerControllerB).GetField(
                    fieldName,
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Public);
                if (field == null || field.FieldType != typeof(T))
                    return null;
                return HarmonyLib.AccessTools.FieldRefAccess<GameNetcodeStuff.PlayerControllerB, T>(field);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Locomotion inputs resolved for one session's own player, from whichever source is
        /// actually populated on that player instance. Never mixes in local input.
        /// </summary>
        private readonly struct LocomotionState
        {
            internal LocomotionState(
                bool walking,
                bool sprinting,
                bool crouching,
                bool jumping,
                bool jumpingKnown,
                float horizontalSpeed,
                string source)
            {
                Walking = walking;
                Sprinting = sprinting;
                Crouching = crouching;
                Jumping = jumping;
                JumpingKnown = jumpingKnown;
                HorizontalSpeed = horizontalSpeed;
                Source = source;
            }

            internal bool Walking { get; }
            internal bool Sprinting { get; }
            internal bool Crouching { get; }
            internal bool Jumping { get; }
            internal bool JumpingKnown { get; }
            internal float HorizontalSpeed { get; }
            internal string Source { get; }
        }

        /// <summary>
        /// Resolves this session's locomotion inputs from the session's OWN player instance —
        /// never from local input — and caches the result for the frame so the remote speed
        /// sampler advances exactly once per frame.
        /// </summary>
        private LocomotionState ResolveLocomotionState()
        {
            if (locomotionStateFrame == Time.frameCount)
                return locomotionStateCache;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            LocomotionState state = IsLocalPlayer(player)
                ? ResolveLocalLocomotionState(player)
                : ResolveRemoteLocomotionState(player);
            locomotionStateFrame = Time.frameCount;
            locomotionStateCache = state;
            return state;
        }

        private static LocomotionState ResolveLocalLocomotionState(
            GameNetcodeStuff.PlayerControllerB player)
        {
            bool sprinting = false;
            bool crouching = false;
            try { sprinting = player.isSprinting; } catch { }
            try { crouching = player.isCrouching; } catch { }

            float horizontalSpeed = 0f;
            try
            {
                if (player.thisController != null)
                {
                    Vector3 velocity = player.thisController.velocity;
                    velocity.y = 0f;
                    horizontalSpeed = velocity.magnitude;
                }
            }
            catch { }

            bool walking;
            string source;
            bool vanillaWalking = false;
            bool vanillaWalkingKnown = false;
            if (VanillaIsWalkingRef != null)
            {
                try
                {
                    vanillaWalking = VanillaIsWalkingRef(player);
                    vanillaWalkingKnown = true;
                }
                catch { }
            }
            if (vanillaWalkingKnown)
            {
                walking = vanillaWalking;
                source = "vanilla_isWalking_field";
            }
            else
            {
                walking = horizontalSpeed > 0.2f;
                source = "horizontal_velocity_fallback";
            }

            bool jumping = false;
            bool jumpingKnown = false;
            if (VanillaIsJumpingRef != null)
            {
                try
                {
                    jumping = VanillaIsJumpingRef(player);
                    jumpingKnown = true;
                }
                catch { }
            }

            return new LocomotionState(
                walking,
                sprinting,
                crouching,
                jumping,
                jumpingKnown,
                horizontalSpeed,
                source);
        }

        /// <summary>
        /// Remote players expose almost none of the owner-side locomotion state: isWalking,
        /// isSprinting, and isJumping are written only inside the owner-gated block of
        /// PlayerControllerB.Update, and the body is moved by assigning transform.localPosition
        /// toward serverPlayerPosition rather than through CharacterController.Move — so
        /// thisController.velocity stays zero on observers. Only isCrouching genuinely
        /// replicates (SyncCrouchingClientRpc). Walking/Sprinting are therefore measured from
        /// the replicated localPosition delta; vanilla itself falls back to a derived signal for
        /// non-owners (it reads the layer-0 "Sprinting" state tag for footstep audio), which is
        /// unavailable here because the session controller replaced that state machine.
        /// Jumping is reported as unknown rather than written as a guessed false.
        /// </summary>
        private LocomotionState ResolveRemoteLocomotionState(
            GameNetcodeStuff.PlayerControllerB player)
        {
            if (player == null)
            {
                hasRemoteLocomotionSample = false;
                return new LocomotionState(
                    false, false, false, false, false, 0f, "remote_player_unavailable");
            }

            bool crouching = false;
            try { crouching = player.isCrouching; } catch { }

            float horizontalSpeed = remoteLocomotionSmoothedSpeed;
            string source = "remote_position_delta";
            try
            {
                Transform playerTransform = player.transform;
                if (playerTransform == null)
                {
                    hasRemoteLocomotionSample = false;
                    source = "remote_transform_unavailable";
                }
                else
                {
                    // Ship-relative local space, matching the space vanilla replicates and
                    // interpolates remote bodies in. World space would read the ship's own
                    // motion as player movement while in flight.
                    Vector3 localPosition = playerTransform.localPosition;
                    float now = Time.time;
                    if (!hasRemoteLocomotionSample)
                    {
                        hasRemoteLocomotionSample = true;
                        remoteLocomotionSmoothedSpeed = 0f;
                        horizontalSpeed = 0f;
                        source = "remote_position_delta_priming";
                    }
                    else
                    {
                        float sampleSeconds = now - remoteLocomotionLastSampleTime;
                        if (sampleSeconds > 1e-4f)
                        {
                            Vector3 delta = localPosition - remoteLocomotionLastLocalPosition;
                            delta.y = 0f;
                            float horizontalDelta = delta.magnitude;
                            if (horizontalDelta > RemoteTeleportDeltaClampMeters)
                            {
                                // Ignore single-frame teleports (ship entrance / spawn snap) so
                                // remote locomotion does not falsely spike into Sprinting.
                                horizontalSpeed = remoteLocomotionSmoothedSpeed;
                            }
                            else
                            {
                                float rawSpeed = horizontalDelta / sampleSeconds;
                                remoteLocomotionSmoothedSpeed = Mathf.Lerp(
                                    remoteLocomotionSmoothedSpeed,
                                    rawSpeed,
                                    Mathf.Clamp01(sampleSeconds * RemoteSpeedSmoothingPerSecond));
                                horizontalSpeed = remoteLocomotionSmoothedSpeed;
                            }
                        }
                    }

                    remoteLocomotionLastLocalPosition = localPosition;
                    remoteLocomotionLastSampleTime = now;
                }
            }
            catch
            {
                hasRemoteLocomotionSample = false;
                source = "remote_position_delta_failed";
            }

            // Hysteresis: the sampled speed is a lerped interpolation of a ~0.1-0.24s position
            // stream, so a single threshold would chatter Walking on and off at a walk.
            remoteLocomotionWalking = remoteLocomotionWalking
                ? horizontalSpeed > RemoteWalkExitSpeed
                : horizontalSpeed > RemoteWalkEnterSpeed;
            remoteLocomotionSprinting = remoteLocomotionSprinting
                ? horizontalSpeed > RemoteSprintExitSpeed
                : horizontalSpeed > RemoteSprintEnterSpeed;

            return new LocomotionState(
                remoteLocomotionWalking,
                remoteLocomotionWalking && remoteLocomotionSprinting,
                crouching,
                false,
                false,
                horizontalSpeed,
                source);
        }

        /// <summary>
        /// Rewrites the transition-gated vanilla locomotion parameters from the player's CURRENT
        /// state. Vanilla re-asserts "Sprinting"/"Sideways"/"animationSpeed" every frame while
        /// its cached isWalking field is true, but writes "Walking", "crouching", and "Jumping"
        /// only on state transitions (decompiled PlayerControllerB.Update) — so a stale animator
        /// value survives indefinitely while the player keeps moving. For a remote player's
        /// session none of that runs at all, so this is the only thing driving the swapped
        /// controller's locomotion states.
        /// </summary>
        private bool SyncVanillaLocomotionParameters(string phase)
        {
            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || bodyAnimator == null)
                return false;

            bool crouchEntryMirrored = false;

            try
            {
                LocomotionState locomotion = ResolveLocomotionState();
                bool walking = locomotion.Walking;
                bool sprinting = locomotion.Sprinting;
                bool crouching = locomotion.Crouching;
                bool jumping = locomotion.Jumping;
                string walkingSource = locomotion.Source;

                SetBoolIfExists("Walking", walking);
                SetBoolIfExists("Sprinting", walking && sprinting);
                SetBoolIfExists(VanillaCrouchingBool, crouching);
                // Never write a guessed value: isJumping is owner-only, so a remote session
                // leaves "Jumping" at whatever the controller swap defaulted it to.
                if (locomotion.JumpingKnown)
                    SetBoolIfExists("Jumping", jumping);
                if (!walking)
                    SetBoolIfExists("Sideways", false);

                // PlayerControllerB.Crouch_performed already owns the trigger for the local
                // player. Re-firing it here on the next tick visibly enters crouch twice. Only
                // remote sessions need a synthesized edge because their owner-side input
                // callback never runs against this swapped controller.
                bool crouchStateChanged =
                    hasLastSyncedCrouchState && crouching != lastSyncedCrouchState;
                CrouchTriggerAction crouchTriggerAction = CrouchTriggerPolicy.ResolveEdgeAction(
                    IsLocalPlayer(player),
                    hasLastSyncedCrouchState,
                    lastSyncedCrouchState,
                    crouching);
                if (crouchTriggerAction == CrouchTriggerAction.Fire)
                {
                    FireTriggerIfExists(VanillaStartCrouchingTrigger);
                    crouchEntryMirrored = true;
                }
                else if (crouchTriggerAction == CrouchTriggerAction.Reset)
                {
                    ResetTriggerIfExists(VanillaStartCrouchingTrigger);
                }
                if (crouchStateChanged &&
                    InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                {
                    string action = crouchTriggerAction == CrouchTriggerAction.Fire
                        ? "fire_startCrouching"
                        : crouchTriggerAction == CrouchTriggerAction.Reset
                            ? "reset_startCrouching"
                            : "skip_local_vanilla_owned_startCrouching";
                    context?.Logger?.LogInfo(
                        "[RestoreSeam.locomotion] crouch_edge_trigger: " +
                        $"frame={Time.frameCount} handle={context.Handle} phase='{phase}' " +
                        $"crouching={crouching} action='{action}'.");
                }
                hasLastSyncedCrouchState = true;
                lastSyncedCrouchState = crouching;

                // Per-tick syncs would otherwise emit this line every frame; log only when a
                // value changed or the caller is a one-shot seam phase.
                int syncSignature =
                    (walking ? 1 : 0) |
                    (sprinting ? 2 : 0) |
                    (crouching ? 4 : 0) |
                    (jumping ? 8 : 0);
                bool perFramePhase = string.Equals(phase, "tick", StringComparison.Ordinal);
                if (InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled &&
                    (!perFramePhase || syncSignature != lastLocomotionSyncSignature))
                {
                    bool localPlayer = IsLocalPlayer(player);
                    string playerId = "<unknown>";
                    try { playerId = player.playerClientId.ToString(); } catch { }
                    context?.Logger?.LogInfo(
                        "[RestoreSeam.locomotion] parameters_synced: " +
                        $"frame={Time.frameCount} handle={context.Handle} phase='{phase}' " +
                        $"playerId={playerId} localPlayer={localPlayer} " +
                        $"walking={walking} walkingSource='{walkingSource}' " +
                        $"horizontalSpeed={locomotion.HorizontalSpeed:0.###} " +
                        $"sprinting={sprinting} crouching={crouching} " +
                        $"jumping={jumping} jumpingKnown={locomotion.JumpingKnown}.");
                }
                lastLocomotionSyncSignature = syncSignature;
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[RestoreSeam.locomotion] parameters_sync_failed: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"phase='{phase}' error='{exception.Message}'.");
            }

            return crouchEntryMirrored;
        }

        private void DriveMovementParameter()
        {
            InteractionAnimationManifest.BodyManifest body = context?.Manifest?.body;
            if (body == null || string.IsNullOrWhiteSpace(body.movementParameter) || exitRequested)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null)
                return;

            // Same resolved state the locomotion parameter sync uses, so a remote session drives
            // the movement Int from its own replicated motion instead of a CharacterController
            // velocity that observers never populate. For the local player this reproduces the
            // previous isSprinting + thisController.velocity reads exactly.
            int movement = MovementParameterPolicy.Idle;
            try
            {
                LocomotionState locomotion = ResolveLocomotionState();
                // Sprint arms are gated strictly on the sprint input state, and never while
                // crouched: vanilla cannot sprint out of a crouch, but isSprinting stays true
                // while the key is held, so a crouch-walk otherwise drove Hold -> Sprint.
                movement = MovementParameterPolicy.Resolve(
                    locomotion.HorizontalSpeed,
                    locomotion.Sprinting,
                    locomotion.Crouching);
            }
            catch
            {
                movement = MovementParameterPolicy.Idle;
            }

            if (movement == lastMovementValue)
                return;

            int previousMovement = lastMovementValue;
            if (previousMovement == 2 && movement != 2)
                FinishPlaybackRateProbe("movement_changed");

            lastMovementValue = movement;
            try { bodyAnimator.SetInteger(body.movementParameter, movement); } catch { }
            if (movement == 2 && previousMovement != 2)
                ResetPlaybackRateProbe();
        }

        private static string DescribeBaseLayerState(int stateHash)
        {
            return VanillaBaseLayerStateNames.TryGetValue(stateHash, out string name)
                ? name
                : stateHash.ToString();
        }

        /// <summary>
        /// Mid-session stance invariant for the swapped Base Layer, and the diagnostic that pins
        /// which AnyState edge broke it. The controller the live-body session installs is a
        /// faithful vanilla copy, so it inherits vanilla's one-way crouch cluster: the
        /// "crouching" Bool gates only the exits out of {CrouchDown, CrouchIdle, CrouchWalk},
        /// and the ONLY edge back in is the "startCrouching" trigger, which vanilla fires from a
        /// crouch input edge that has long since passed. An AnyState edge (Jumping, FallNoJump,
        /// ShortFallLanding) therefore strands a still-crouched session in the standing cluster,
        /// where the standing Walk clip keys CameraContainer to standing height while the
        /// first-person arms metarig stays crouched — the reported arms-below-camera break.
        ///
        /// Firing from observed state desync (never from input) cannot double up with vanilla's
        /// own edge, which fires only on the input transition.
        /// </summary>
        private void EvaluateBaseLayerStanceSync()
        {
            if (bodyAnimator == null || bodyAnimator.layerCount <= 0)
                return;

            int stateHash;
            bool isInTransition;
            try
            {
                stateHash = bodyAnimator.GetCurrentAnimatorStateInfo(0).shortNameHash;
                isInTransition = bodyAnimator.IsInTransition(0);
            }
            catch
            {
                return;
            }

            bool crouchingKnown = TryReadCrouching(context?.Request?.Player, out bool crouching);

            if (!hasLastBaseLayerStateHash || lastBaseLayerStateHash != stateHash)
            {
                if (InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                {
                    string previous = hasLastBaseLayerStateHash
                        ? DescribeBaseLayerState(lastBaseLayerStateHash)
                        : "<none>";
                    context?.Logger?.LogInfo(
                        "[LCInteractionAnimationAPI] live_body.base_layer_state_changed: " +
                        $"frame={Time.frameCount} " +
                        $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                        $"previousState='{previous}' state='{DescribeBaseLayerState(stateHash)}' " +
                        $"stateHash={stateHash} isInTransition={isInTransition} " +
                        $"crouching={crouching} crouchingKnown={crouchingKnown}.");
                }
                hasLastBaseLayerStateHash = true;
                lastBaseLayerStateHash = stateHash;
                LogMidSessionSample("base_state_change");
            }

            bool insideCrouchCluster = CrouchStateResyncPolicy.IsCrouchClusterState(
                stateHash,
                VanillaCrouchDownStateHash,
                VanillaCrouchIdleStateHash,
                VanillaCrouchWalkStateHash);

            EnforceArmsMetarigStandingRest(crouchingKnown, crouching, insideCrouchCluster, stateHash);

            CrouchStateResyncAction action = CrouchStateResyncPolicy.Resolve(
                sessionActive: active,
                crouchingKnown,
                crouching,
                baseLayerStateKnown: true,
                insideCrouchCluster,
                isInTransition,
                stateHash,
                Time.frameCount,
                CrouchStateResyncPolicy.DefaultMinimumFramesBetweenFires,
                ref crouchStateResyncDebounce);
            if (action != CrouchStateResyncAction.FireStartCrouching)
                return;

            FireTriggerIfExists(VanillaStartCrouchingTrigger);
            crouchStateResyncCount++;
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                return;

            context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.crouch_state_resynced: " +
                $"frame={Time.frameCount} " +
                $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                $"ejectedToState='{DescribeBaseLayerState(stateHash)}' stateHash={stateHash} " +
                $"resyncCount={crouchStateResyncCount} " +
                "action='fire_startCrouching_on_observed_stance_desync'.");
        }

        // Hysteretic episode state for the arms-metarig stance enforcement (#37). The animator
        // re-writes the sagged default every frame, so the glide height must persist here — a
        // step applied to the freshly re-sagged sample would never accumulate.
        private bool armsMetarigEnforcementEngaged;
        private int armsMetarigEnforcementFrames;
        private float armsMetarigEnforcementStartHeight;
        private float armsMetarigEnforcementGlideHeight;

        /// <summary>
        /// #37 safety net: while standing outside the crouch cluster, lifts the first-person
        /// arms metarig back to its standing rest if a poisoned write-defaults capture ever
        /// drops it to crouch height again (11 of the 15 vanilla Base Layer states do not key
        /// the metarig and write the captured default back). The write-defaults capture priming
        /// at both controller swap seams is the primary fix, so this should never engage.
        ///
        /// The rest reference is the PARENT-LOCAL pristine baseline (authored 2.104, the value
        /// Idle1 keys), the same space as <c>metarig.localPosition</c> that is compared and
        /// written here. Round 7 hardcoded 2.3599 — the PLAYER-local reading of the same pose
        /// (2.104 x the 1.1216 parent scale) — which declared a phantom 0.256 m sag in every
        /// healthy standing state and lifted the arms above the head. Runs in the coordinator's
        /// LateUpdate tick, after the animator has written the frame's pose and before
        /// rendering. Local player only. See <see cref="ArmsMetarigStanceEnforcementPolicy"/>.
        /// </summary>
        private void EnforceArmsMetarigStandingRest(
            bool crouchingKnown,
            bool crouching,
            bool insideCrouchCluster,
            int stateHash)
        {
            try
            {
                // #37 round 13: the deterministic write-back owner supersedes this safety net
                // (it owns the binding every frame, in and out of session, with the exact
                // authored heights instead of a glide). Keep the net only as the fallback for
                // profiles that disable the owner.
                if (InteractionAnimationApiRestoreDiagnostics.ArmsMetarigWriteBackOwnerEnabled)
                {
                    FinishArmsMetarigEnforcementEpisode("superseded_by_write_back_owner");
                    return;
                }

                if (!ArmsMetarigStanceEnforcementPolicy.IsEligible(
                        active, crouchingKnown, crouching, insideCrouchCluster))
                {
                    FinishArmsMetarigEnforcementEpisode("not_eligible");
                    return;
                }

                GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
                if (player == null || !IsLocalPlayer(player))
                    return;
                Transform metarig = SafeArmsMetarigTransform(player);
                if (metarig == null)
                    return;

                // No pristine baseline means no trustworthy rest reference — guessing one is
                // exactly the round-7 failure mode, so the net stays disarmed.
                if (!InteractionAnimationApiRestoreDiagnostics
                        .TryGetPristineCameraChainLocalPosition(
                            player,
                            "playerModelArmsMetarig",
                            out Vector3 pristineLocal,
                            out string restSource))
                {
                    FinishArmsMetarigEnforcementEpisode("no_pristine_baseline");
                    return;
                }
                float standingRest = pristineLocal.y;

                Vector3 local = metarig.localPosition;
                float animatorSag = standingRest - local.y;
                bool engaged = ArmsMetarigStanceEnforcementPolicy.AdvanceEngagement(
                    armsMetarigEnforcementEngaged,
                    animatorSag,
                    ArmsMetarigStanceEnforcementPolicy.DefaultEngageSagMeters,
                    ArmsMetarigStanceEnforcementPolicy.DefaultReleaseSagMeters);
                if (!engaged)
                {
                    FinishArmsMetarigEnforcementEpisode("sag_cleared");
                    return;
                }

                if (!armsMetarigEnforcementEngaged)
                {
                    armsMetarigEnforcementEngaged = true;
                    armsMetarigEnforcementFrames = 0;
                    armsMetarigEnforcementStartHeight = local.y;
                    // A fresh stand-up glides from the current height; a re-engage while the
                    // player stayed standing (Idle1 hop into an unkeyed state) resumes from the
                    // persisted glide so the arms never dip back down first.
                    armsMetarigEnforcementGlideHeight = Math.Max(
                        local.y, armsMetarigEnforcementGlideHeight);
                    SeamLogger?.LogWarning(
                        "[RestoreSeam.armsmetarig] stance_enforcement_engaged: " +
                        $"frame={Time.frameCount} handle={SeamHandle} " +
                        $"state='{DescribeBaseLayerState(stateHash)}' " +
                        $"metarigLocalY={local.y:0.###} " +
                        $"standingRest={standingRest:0.###} restSource='{restSource}' " +
                        $"sag={animatorSag:0.###} action='lift_toward_standing_rest'.");
                }

                float step = ArmsMetarigStanceEnforcementPolicy.ResolveCorrectionStep(
                    standingRest - armsMetarigEnforcementGlideHeight,
                    Time.deltaTime,
                    ArmsMetarigStanceEnforcementPolicy.DefaultMaxCorrectionMetersPerSecond);
                armsMetarigEnforcementGlideHeight = Math.Min(
                    standingRest,
                    armsMetarigEnforcementGlideHeight + step);

                // Only ever lift: when the animator's own value for this frame is already higher
                // than the glide (a keyed state mid-transition), it stays authoritative.
                if (armsMetarigEnforcementGlideHeight > local.y)
                {
                    local.y = armsMetarigEnforcementGlideHeight;
                    metarig.localPosition = local;
                    armsMetarigEnforcementFrames++;
                }
            }
            catch (Exception exception)
            {
                if (SeamLoggingEnabled) SeamLogger?.LogInfo(
                    "[RestoreSeam.armsmetarig] stance_enforcement_skipped: " +
                    $"frame={Time.frameCount} reason='{exception.Message}'.");
            }
        }

        private void FinishArmsMetarigEnforcementEpisode(string reason)
        {
            // Losing eligibility to a crouch (or session end) invalidates the persisted glide:
            // the next stand-up must glide from the actual height, not snap to the old rest.
            if (string.Equals(reason, "not_eligible", StringComparison.Ordinal))
                armsMetarigEnforcementGlideHeight = 0f;

            if (!armsMetarigEnforcementEngaged)
                return;
            armsMetarigEnforcementEngaged = false;
            if (SeamLoggingEnabled) SeamLogger?.LogInfo(
                "[RestoreSeam.armsmetarig] stance_enforcement_released: " +
                $"frame={Time.frameCount} handle={SeamHandle} " +
                $"framesEnforced={armsMetarigEnforcementFrames} " +
                $"startHeight={armsMetarigEnforcementStartHeight:0.###} " +
                $"reason='{reason}'.");
            armsMetarigEnforcementFrames = 0;
        }

        private void ResetLocomotionStateResolution()
        {
            armsMetarigEnforcementEngaged = false;
            armsMetarigEnforcementFrames = 0;
            armsMetarigEnforcementStartHeight = 0f;
            armsMetarigEnforcementGlideHeight = 0f;
            locomotionStateFrame = -1;
            locomotionStateCache = default;
            hasRemoteLocomotionSample = false;
            remoteLocomotionLastLocalPosition = Vector3.zero;
            remoteLocomotionLastSampleTime = 0f;
            remoteLocomotionSmoothedSpeed = 0f;
            remoteLocomotionWalking = false;
            remoteLocomotionSprinting = false;
            crouchStateResyncDebounce = default;
            lastBaseLayerStateHash = 0;
            hasLastBaseLayerStateHash = false;
            crouchStateResyncCount = 0;
        }

        private void ResetPlaybackRateProbe()
        {
            playbackRateHasBaseline = false;
            playbackRateLayerIndex = -1;
            playbackRateFullPathHash = 0;
            playbackRateShortNameHash = 0;
            playbackRateBaselineNormalizedTime = 0f;
            playbackRateBaselineTimestamp = 0L;
            playbackRateStateSegments = 0;
            playbackRateMeasuredWallSeconds = 0d;
            playbackRateNormalizedCycles = 0d;
            playbackRateClipSeconds = 0d;
            playbackRateCompletedCycles = 0;
            playbackRateFailureLogged = false;
        }

        private int ResolvePlaybackRateLayerIndex()
        {
            if (bodyAnimator == null || bodyAnimator.layerCount <= 0)
                return -1;
            if (firstPersonLayerIndex >= 0 && firstPersonLayerIndex < bodyAnimator.layerCount)
                return firstPersonLayerIndex;
            if (fullBodyLayerIndex >= 0 && fullBodyLayerIndex < bodyAnimator.layerCount)
                return fullBodyLayerIndex;
            return 0;
        }

        private void BeginPlaybackRateSegment(
            int layerIndex,
            AnimatorStateInfo stateInfo,
            long timestamp)
        {
            playbackRateHasBaseline = true;
            playbackRateLayerIndex = layerIndex;
            playbackRateFullPathHash = stateInfo.fullPathHash;
            playbackRateShortNameHash = stateInfo.shortNameHash;
            playbackRateBaselineNormalizedTime = stateInfo.normalizedTime;
            playbackRateBaselineTimestamp = timestamp;
            playbackRateStateSegments++;

            float animatorSpeed = bodyAnimator != null ? bodyAnimator.speed : 0f;
            float expectedSpeedFactor = animatorSpeed * stateInfo.speed * stateInfo.speedMultiplier;
            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.playback_rate_segment_started: " +
                $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                $"movement=2 layer={layerIndex} fullPathHash={stateInfo.fullPathHash} " +
                $"shortNameHash={stateInfo.shortNameHash} normalizedTime={stateInfo.normalizedTime:0.######} " +
                $"stateLengthSeconds={stateInfo.length:0.######} looping={stateInfo.loop} " +
                $"animatorSpeed={animatorSpeed:0.######} stateSpeed={stateInfo.speed:0.######} " +
                $"stateSpeedMultiplier={stateInfo.speedMultiplier:0.######} " +
                $"expectedClipSecondsPerWallSecond={expectedSpeedFactor:0.######}.");
        }

        private void SamplePlaybackRateProgression(bool force = false)
        {
            if (lastMovementValue != 2 || bodyAnimator == null)
                return;

            int layerIndex = ResolvePlaybackRateLayerIndex();
            if (layerIndex < 0)
                return;

            try
            {
                if (bodyAnimator.IsInTransition(layerIndex))
                    return;

                AnimatorStateInfo stateInfo =
                    bodyAnimator.GetCurrentAnimatorStateInfo(layerIndex);
                long timestamp = Stopwatch.GetTimestamp();
                if (!playbackRateHasBaseline ||
                    playbackRateLayerIndex != layerIndex ||
                    playbackRateFullPathHash != stateInfo.fullPathHash)
                {
                    BeginPlaybackRateSegment(layerIndex, stateInfo, timestamp);
                    return;
                }

                double wallSeconds =
                    (timestamp - playbackRateBaselineTimestamp) /
                    (double)Stopwatch.Frequency;
                if (wallSeconds < PlaybackRateMinimumSampleSeconds ||
                    (!force && wallSeconds < PlaybackRateSampleIntervalSeconds))
                {
                    return;
                }

                float animatorSpeed = bodyAnimator.speed;
                if (!AnimatorPlaybackRateMath.TryMeasure(
                        playbackRateBaselineNormalizedTime,
                        stateInfo.normalizedTime,
                        wallSeconds,
                        stateInfo.length,
                        animatorSpeed,
                        stateInfo.speed,
                        stateInfo.speedMultiplier,
                        out AnimatorPlaybackRateMeasurement measurement))
                {
                    BeginPlaybackRateSegment(layerIndex, stateInfo, timestamp);
                    return;
                }

                playbackRateMeasuredWallSeconds += measurement.WallSeconds;
                playbackRateNormalizedCycles += measurement.NormalizedCyclesAdvanced;
                playbackRateClipSeconds += measurement.ClipSecondsAdvanced;
                playbackRateCompletedCycles += measurement.CompletedCycles;

                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.playback_rate_sample: " +
                    $"handle={context.Handle} interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                    $"movement=2 sampleKind='{(force ? "final" : "interval")}' " +
                    $"layer={layerIndex} fullPathHash={playbackRateFullPathHash} " +
                    $"shortNameHash={playbackRateShortNameHash} " +
                    $"wallSeconds={measurement.WallSeconds:0.######} " +
                    $"normalizedCyclesAdvanced={measurement.NormalizedCyclesAdvanced:0.######} " +
                    $"completedCycles={measurement.CompletedCycles} " +
                    $"effectiveCyclesPerSecond={measurement.EffectiveCyclesPerSecond:0.######} " +
                    $"effectiveClipSecondsPerWallSecond={measurement.EffectiveClipSecondsPerWallSecond:0.######} " +
                    $"expectedClipSecondsPerWallSecond={measurement.ExpectedClipSecondsPerWallSecond:0.######} " +
                    $"effectiveToExpectedRatio={measurement.EffectiveToExpectedRatio:0.######} " +
                    $"animatorSpeed={animatorSpeed:0.######} stateSpeed={stateInfo.speed:0.######} " +
                    $"stateSpeedMultiplier={stateInfo.speedMultiplier:0.######}.");

                playbackRateBaselineNormalizedTime = stateInfo.normalizedTime;
                playbackRateBaselineTimestamp = timestamp;
            }
            catch (Exception exception)
            {
                if (!playbackRateFailureLogged)
                {
                    playbackRateFailureLogged = true;
                    context?.Logger?.LogWarning(
                        "[LCInteractionAnimationAPI] live_body.playback_rate_unavailable: " +
                        $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                        $"reason='{exception.Message}'.");
                }
            }
        }

        private void FinishPlaybackRateProbe(string reason)
        {
            if (lastMovementValue == 2)
                SamplePlaybackRateProgression(force: true);

            if (playbackRateMeasuredWallSeconds >= PlaybackRateMinimumSampleSeconds)
            {
                double effectiveClipSecondsPerWallSecond =
                    playbackRateClipSeconds / playbackRateMeasuredWallSeconds;
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.playback_rate_summary: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"interaction='{context?.Manifest?.interactionId ?? "<none>"}' movement=2 " +
                    $"reason='{reason}' stateSegments={playbackRateStateSegments} " +
                    $"measuredWallSeconds={playbackRateMeasuredWallSeconds:0.######} " +
                    $"normalizedCyclesAdvanced={playbackRateNormalizedCycles:0.######} " +
                    $"completedCycles={playbackRateCompletedCycles} " +
                    $"clipSecondsAdvanced={playbackRateClipSeconds:0.######} " +
                    $"effectiveClipSecondsPerWallSecond={effectiveClipSecondsPerWallSecond:0.######}.");
            }

            ResetPlaybackRateProbe();
        }

        // The session's conflict suspend: an interrupted Stop that arms no exit pose blend.
        internal void StopForSuspend()
        {
            stoppingForSuspend = true;
            try
            {
                Stop(InteractionAnimationStopReason.Interrupted);
            }
            finally
            {
                stoppingForSuspend = false;
            }
        }

        public void Stop(InteractionAnimationStopReason stopReason)
        {
            if (!active && bodyAnimator == null && bundle == null)
                return;

            // THE last true mid-session frame. Every restore below — the rotation stabilizer
            // stand-down, RestoreAnimator, the scoped pose restores, the camera-chain snap —
            // rewrites these transforms, so this sample MUST stay the first statement after the
            // early-out and ahead of all of them.
            if (active)
                LogMidSessionSample("stop_begin");
            // P0 for the exit pose blend: the pose the session last rendered, read before any
            // restore below writes a bone. Null when blending is off or the stop does not arm.
            ExitPoseBlendRig exitPoseBlend = active
                ? ExitPoseBlend.CaptureStartPose(
                    context?.Request?.Player, bodyAnimator, stopReason, stoppingForSuspend)
                : null;

            FinishPlaybackRateProbe("session_stop");

            SeamPhaseStopwatch seamTiming =
                InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled
                    ? new SeamPhaseStopwatch()
                    : null;
            StopTransformChainDiagnostics();
            StopExternalCameraPresentationDiagnostics();
            StopLocalVisorHardGlue();
            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            bool playerDeadAtStop = stopReason == InteractionAnimationStopReason.PlayerDied;
            bool playerInSpecialOrLadderAtStop = false;
            if (player != null)
            {
                try
                {
                    if (player.isPlayerDead)
                        playerDeadAtStop = true;
                    playerInSpecialOrLadderAtStop =
                        player.isClimbingLadder ||
                        (player.inSpecialInteractAnimation &&
                         context?.Manifest?.body?.stopOnVanillaSpecialAnimation != false);
                }
                catch { }
            }
            bool skipCameraSeamPinAndSnaps = playerDeadAtStop || playerInSpecialOrLadderAtStop;

            InteractionAnimationApiRestoreDiagnostics.NotifyStop(player, propInstance);
            if (!skipCameraSeamPinAndSnaps)
                StartRestoreScopedCameraPositionStabilizer();
            double setupMs = LapMilliseconds(seamTiming);
            CameraRotationSnapshot stopCameraRotation = CaptureSeamCameraRotation("stop");
            StopLocalCameraRotationStabilizer(restoreSessionEntryRotation: !skipCameraSeamPinAndSnaps);
            double cameraCaptureMs = LapMilliseconds(seamTiming);
            VisorPoseSnapshot stopVisorPose = CaptureSeamVisorPose("stop");
            double visorCaptureMs = LapMilliseconds(seamTiming);
            DestroyProp("stop");
            double propDestroyMs = LapMilliseconds(seamTiming);
            string restoreResult = RestoreAnimator();
            double animatorRestoreMs = LapMilliseconds(seamTiming);
            bool animatorRestored =
                string.Equals(restoreResult, "restored", StringComparison.Ordinal);
            if (animatorRestored)
            {
                // The snapshot just rewrote every parameter with its equip-time value. The
                // player's movement state may have changed during the session, and vanilla only
                // corrects "Walking"/"crouching"/"Jumping" on transitions — a stale value here
                // kills locomotion (sprint animation and camera bob) until the player stops and
                // starts again. Re-sync those from the player's live state.
                SyncVanillaLocomotionParameters("stop");
                // Scoped controller restore deliberately avoids Animator.Rebind so it does not
                // reset camera-owned transforms. Restore the animator's model descendants
                // explicitly so bones written by the outgoing interaction cannot survive into
                // vanilla locomotion.
                RestoreScopedThirdPersonPose();
                RestoreScopedFirstPersonPose();
                RestoreRigControlPose();
            }
            RestoreThirdPersonRigControlPose(animatorRestored);
            double poseRestoreMs = LapMilliseconds(seamTiming);
            // Sampled before the suppressed rig builders are re-enabled: re-enabling implicitly
            // rebuilds, so this is the last point where the restore-phase bake inputs are intact.
            // Lapped separately so rigBuildMs stays a pure rig-build measurement.
            InteractionAnimationApiRestoreDiagnostics.LogIkBakeProbe(
                player,
                InteractionAnimationApiRestoreDiagnostics.IkBakeProbePhasePreRestoreBuild);
            double ikProbeMs = LapMilliseconds(seamTiming);
            RestoreLiveRigBuilders();
            if (animatorRestored && !playerDeadAtStop)
            {
                InteractionAnimationApiRestoreDiagnostics.LogRigAnimatorStates(
                    bodyAnimator,
                    "before_build");
                RebuildRigBuilders("restore");
                InteractionAnimationApiRestoreDiagnostics.LogRigAnimatorStates(
                    bodyAnimator,
                    "after_build");
            }
            double rigBuildMs = LapMilliseconds(seamTiming);
            // #660: Restore seam poses here; final visor position glue follows the pin below.
            if (!skipCameraSeamPinAndSnaps)
            {
                ReapplySeamCameraRotation(stopCameraRotation, "stop", animatorRestored);
                ReapplySeamVisorPose(stopVisorPose, "stop", animatorRestored);
            }
            if (animatorRestored && !skipCameraSeamPinAndSnaps)
            {
                // Position snap must run before the arms glue: the glue derives camera-container
                // and local-arms positions from the arms metarig, so it has to read the healed
                // chain, not the last authored-clip pose.
                ApplyCameraChainPositionSnapToRest(stopReason);
                ApplyVanillaLocalArmsGlueBeforeRigEvaluation();
            }
            double seamGlueMs = LapMilliseconds(seamTiming);
            // Snapshot restoration evaluates before the RigBuilder graph is rebuilt. A second
            // zero-delta evaluation closes the same one-frame hole on teardown.
            if (animatorRestored && !playerDeadAtStop)
                try { bodyAnimator?.Update(0f); } catch { }
            double animatorUpdateMs = LapMilliseconds(seamTiming);
            if (animatorRestored && !playerDeadAtStop)
                EvaluateRigBuilders("restore");
            double rigEvaluateMs = LapMilliseconds(seamTiming);
            // #41: Stop runs from the host LateUpdate, after vanilla's LateUpdate and after the
            // early metarig-root owner pass. The evaluation just above re-applies the restored
            // controller's write-defaults capture (poisoned after a crouched swap), and the glue
            // before it read a chain those evaluations then re-posed. Run both owners on the
            // final pose and glue the arms once more so the rendered restore frame matches what
            // vanilla will produce next frame — no one-frame pop.
            if (animatorRestored && !skipCameraSeamPinAndSnaps)
            {
                ApplySeamOwnersAndArmsGlue("stop");
                // #41 (round-18c seam log): the pristine chain snap above restores the PREFAB
                // authored CameraContainer pose, 9 mm above the runtime rest (2.3599 vs 2.351
                // player-local y); vanilla's idle clips key the container back every
                // evaluation, but the deferred pin memorised the snapped pose and held it for
                // two LateUpdates — the visor's top edge clipped for a frame on every drop.
                // Now that the final evaluation has run, hold what it produced.
                cameraPositionStabilizer?.RetargetToCurrentPosition();
            }
            InteractionAnimationApiRestoreDiagnostics.LogRigAnimatorStates(
                bodyAnimator,
                "after_final_update");
            // Keep the camera pinned through two final LateUpdates. Destroying the guard on the
            // controller-restore frame exposed one small viewpoint snap while the vanilla camera
            // parent settled on the following frame.
            StopLocalCameraPositionStabilizer(
                restorePosition: !skipCameraSeamPinAndSnaps && animatorRestored,
                deferRelease: !skipCameraSeamPinAndSnaps && animatorRestored);
            // #660: Last transform write of Stop: the earlier visor restore preceded the chain
            // snap, evaluations and pin, and Stop entry removed the active onBeforeRender glue.
            if (!skipCameraSeamPinAndSnaps && animatorRestored)
                GlueSeamVisorToFinalCameraPose(player, "stop_final");
            // After the last transform write: R is the finished restore. P0 goes back on the rig
            // now when this frame's animation pass already ran, otherwise at the runner's first
            // pass, and ExitPoseBlendRunner carries it into the live vanilla pose.
            ExitPoseBlend.Arm(exitPoseBlend, animatorRestored);
            DestroyOwnedOverrideController();
            InteractionAnimationApiRestoreDiagnostics.NotifyRestoreCompleted(player);
            ReleaseBundle(retainOwnedBundles: stopReason != InteractionAnimationStopReason.Shutdown);
            double cleanupMs = LapMilliseconds(seamTiming);
            if (seamTiming != null)
            {
                context?.Logger?.LogInfo(
                    "[RestoreSeam.timing] " +
                    $"phase='stop' frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"totalMs={seamTiming.TotalMilliseconds:0.###} setupMs={setupMs:0.###} " +
                    $"cameraCaptureMs={cameraCaptureMs:0.###} visorCaptureMs={visorCaptureMs:0.###} " +
                    $"propDestroyMs={propDestroyMs:0.###} " +
                    $"animatorRestoreMs={animatorRestoreMs:0.###} poseRestoreMs={poseRestoreMs:0.###} " +
                    $"ikProbeMs={ikProbeMs:0.###} rigBuildMs={rigBuildMs:0.###} " +
                    $"seamGlueMs={seamGlueMs:0.###} " +
                    $"animatorUpdateMs={animatorUpdateMs:0.###} rigEvaluateMs={rigEvaluateMs:0.###} " +
                    $"cleanupMs={cleanupMs:0.###}.");
            }
            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.restored: " +
                $"handle={(context != null ? context.Handle.ToString() : "<none>")} reason='{stopReason}' " +
                $"controllerRestore='{restoreResult}'.");
            // Empty-hands jitter tripwire: keep watching the same transforms for ten seconds.
            ArmPostSessionWatcher(
                midSessionTargets,
                SafePlayerBodyAnimator(player),
                fullBodyLayerIndex,
                firstPersonLayerIndex,
                context?.Logger ?? InteractionAnimationApiRestoreDiagnostics.StaticLogger,
                context != null ? context.Handle.ToString() : "<none>");
            midSessionTargets = default;
            nextMidSessionSampleAtSeconds = 0f;
            bodyAnimator = null;
            appliedController = null;
            snapshot = null;
            rigControlPoseSnapshot = null;
            rigControlRoot = null;
            thirdPersonRigControlPoseSnapshot = null;
            scopedThirdPersonPoseSnapshot = null;
            scopedFirstPersonPoseSnapshot = null;
            suppressedRigBuilders.Clear();
            rightArmIkTarget = null;
            leftArmIkTarget = null;
            rightHandBone = null;
            rightShoulderBone = null;
            propReleased = false;
            exitRequested = false;
            exitElapsedSeconds = 0f;
            exitDurationSeconds = 0f;
            layerWeights = null;
            lastMovementValue = -1;
            ResetPlaybackRateProbe();
            hasLastSyncedCrouchState = false;
            lastSyncedCrouchState = false;
            lastLocomotionSyncSignature = -1;
            ResetCameraDisplacementGuardState();
            cameraPositionStabilizer = null;
            cameraRotationStabilizer = null;
            requestedStopReason = null;
            ExternalPlayerModelBridge.UnregisterSession(this);
            customSuitState = null;
            savedCustomSuitCullingMode = null;
            active = false;
            context = null;
        }

        /// <summary>
        /// Instantiates the manifest-configured prop (shipped in the consumer's clip-pack bundle)
        /// and parents it rigidly to the configured hand bone. The attach pose comes from the
        /// baker (anatomical basis-corrected source pose), so the prop follows every clip exactly
        /// like the source prop followed the source hand.
        /// </summary>
        private void AttachPropIfConfigured()
        {
            InteractionAnimationManifest.PropManifest prop = context?.Manifest?.body?.prop;
            if (prop == null || !prop.enabled || string.IsNullOrWhiteSpace(prop.prefabAssetName))
                return;

            AssetBundle propBundle = clipPackBundle != null ? clipPackBundle : bundle;
            if (propBundle == null)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.prop_no_asset_bundle: " +
                    $"handle={context.Handle} prefab='{prop.prefabAssetName}'.");
                return;
            }

            GameObject prefab = propBundle.LoadAsset<GameObject>(prop.prefabAssetName);
            if (prefab == null)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.prop_prefab_missing: " +
                    $"handle={context.Handle} prefab='{prop.prefabAssetName}'.");
                return;
            }

            Transform armsMetarig = null;
            try
            {
                GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
                bool isLocalPlayer = player != null &&
                    player == GameNetworkManager.Instance?.localPlayerController;
                armsMetarig = isLocalPlayer ? player.playerModelArmsMetarig : null;
            }
            catch { }

            Transform searchRoot = armsMetarig != null
                ? armsMetarig
                : (bodyAnimator != null ? bodyAnimator.transform : null);
            Transform attachBone = ResolvePropAttachBone(searchRoot, prop);
            if (attachBone == null)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.prop_attach_bone_missing: " +
                    $"handle={context.Handle} bone='{prop.attachBonePath}'.");
                return;
            }

            propInstance = UnityEngine.Object.Instantiate(prefab, attachBone, false);
            propLoadedPrefab = prefab;
            propArmsAttachBone = armsMetarig != null ? attachBone : null;
            propBodyAttachBone = armsMetarig == null ? attachBone : null;
            propInstance.name = "Y4NGZ_" + prop.prefabAssetName + "_Instance";
            propInstance.transform.localPosition = prop.localPosition.ToUnityVector3();
            propInstance.transform.localEulerAngles = prop.localEulerAngles.ToUnityVector3();
            propInstance.transform.localScale = Vector3.one * (prop.localScale > 0f ? prop.localScale : 1f);
            int propLayer = armsMetarig != null
                ? ExternalPlayerModelBridge.ResolveFirstPersonPropLayer(
                    context?.Request?.Player,
                    attachBone.gameObject.layer)
                : attachBone.gameObject.layer;
            SetLayerRecursive(propInstance, propLayer);
            propReleased = false;

            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.prop_attached: " +
                $"handle={context.Handle} prefab='{prop.prefabAssetName}' bone='{prop.attachBonePath}' " +
                $"localPos=({prop.localPosition.x:0.###},{prop.localPosition.y:0.###},{prop.localPosition.z:0.###}) " +
                $"scale={prop.localScale:0.####}.");

            AttachPropBodyCopyIfConfigured(prefab, prop, armsMetarig);
        }

        /// <summary>
        /// Opt-in (<c>body.prop.localBodyCopy</c>) visual copy of the
        /// local player's prop on the full body's bone, beside the first-person prop on the arms
        /// rig. <see cref="LocalBodyPropCopy"/> shows it, and hides the first-person prop, only for
        /// cameras other than the player's own gameplay camera that render the local body. Never
        /// fails the session start.
        /// </summary>
        private void AttachPropBodyCopyIfConfigured(
            GameObject prefab,
            InteractionAnimationManifest.PropManifest prop,
            Transform armsMetarig)
        {
            // armsMetarig is resolved only for the local player; remote players' props already
            // sit on the full body's bone.
            GameNetcodeStuff.PlayerControllerB ownerPlayer = context?.Request?.Player;
            bool autoCustomSuitCopy = CustomSuitSettings.ProportionalThirdPersonProps &&
                ExternalPlayerModelBridge.HasActiveCustomModel(ownerPlayer);
            if ((!prop.localBodyCopy && !autoCustomSuitCopy) || armsMetarig == null || propInstance == null)
                return;

            Transform bodyBone = ResolveBodyPropAttachBone(
                bodyAnimator != null ? bodyAnimator.transform : null,
                prop,
                armsMetarig,
                ownerPlayer != null ? ownerPlayer.localArmsTransform : null);
            if (bodyBone == null)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.prop_body_copy_bone_missing: " +
                    $"handle={context.Handle} prefab='{prop.prefabAssetName}' bone='{prop.attachBonePath}'.");
                return;
            }
            propBodyAttachBone = bodyBone;

            GameObject bodyCopy = null;
            try
            {
                Renderer localBodyModel = context?.Request?.Player?.thisPlayerModel;
                Camera ownViewCamera = context?.Request?.Player?.gameplayCamera;
                bodyCopy = UnityEngine.Object.Instantiate(prefab, bodyBone, false);
                bodyCopy.name = "Y4NGZ_BodyPropCopy";
                bodyCopy.transform.localPosition = prop.localPosition.ToUnityVector3();
                bodyCopy.transform.localEulerAngles = prop.localEulerAngles.ToUnityVector3();
                bodyCopy.transform.localScale = Vector3.one * (prop.localScale > 0f ? prop.localScale : 1f);
                SetLayerRecursive(bodyCopy, bodyBone.gameObject.layer);
                LocalBodyPropCopy.StripToVisual(bodyCopy);
                propBodyCopy.Begin(
                    bodyCopy,
                    propInstance,
                    localBodyModel,
                    ownViewCamera,
                    context?.Logger,
                    context?.Handle.ToString(),
                    ownerPlayer);
            }
            catch (Exception exception)
            {
                propBodyCopy.Destroy();
                if (bodyCopy != null)
                {
                    try { UnityEngine.Object.Destroy(bodyCopy); } catch { }
                }
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.prop_body_copy_failed: " +
                    $"handle={context.Handle} prefab='{prop.prefabAssetName}' error='{exception.Message}'.");
                return;
            }

            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.prop_body_copy_attached: " +
                $"handle={context.Handle} instance='{bodyCopy.name}' bone='{bodyBone.name}'.");
        }

        private void EnsureDynamicCustomSuitBodyPropCopy()
        {
            if (propInstance == null || propBodyCopy.CopyObject != null || propLoadedPrefab == null || propReleased)
                return;

            InteractionAnimationManifest.PropManifest prop = context?.Manifest?.body?.prop;
            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (prop == null || !prop.enabled || player == null || !IsLocalPlayer(player))
                return;

            if (CustomSuitSettings.ProportionalThirdPersonProps &&
                ExternalPlayerModelBridge.HasActiveCustomModel(player) &&
                player.playerModelArmsMetarig != null)
            {
                AttachPropBodyCopyIfConfigured(propLoadedPrefab, prop, player.playerModelArmsMetarig);
            }
        }

        private void UpdateCustomSuitSessionRegistration()
        {
            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (!active || player == null || !CustomSuitSettings.EnableCompatibility)
                return;

            if (customSuitState == null)
                customSuitState = new ActiveCustomSuitSessionState { Owner = this };

            float sessionW = layerWeights != null ? layerWeights.SessionWeight : 1f;
            float fpWeight = firstPersonLayerIndex >= 0
                ? GetLayerWeight(firstPersonLayerIndex)
                : 0f;
            float tpWeight = fullBodyLayerIndex >= 0
                ? GetLayerWeight(fullBodyLayerIndex)
                : (firstPersonLayerIndex < 0 ? sessionW : 0f);

            InteractionAnimationManifest.PropManifest prop = context?.Manifest?.body?.prop;
            customSuitState.Player = player;
            customSuitState.FirstPersonArmsWeight = fpWeight;
            customSuitState.FullBodyWeight = tpWeight;
            customSuitState.CustomArmsSourceRoot = null;
            customSuitState.PrimaryProp = propInstance;
            customSuitState.BodyCopyProp = propBodyCopy.CopyObject;
            customSuitState.VanillaBodyAttachBone = propBodyAttachBone;
            customSuitState.VanillaArmsAttachBone = propArmsAttachBone;
            if (prop != null && prop.enabled)
            {
                customSuitState.AttachBonePath = prop.attachBonePath ?? string.Empty;
                if (propInstance != null)
                {
                    customSuitState.PropLocalPosition = propInstance.transform.localPosition;
                    customSuitState.PropLocalRotation = propInstance.transform.localRotation;
                    customSuitState.PropBaseLocalScale = propInstance.transform.localScale;
                }
                else
                {
                    customSuitState.PropLocalPosition = prop.localPosition.ToUnityVector3();
                    customSuitState.PropLocalRotation = Quaternion.Euler(prop.localEulerAngles.ToUnityVector3());
                    float s = prop.localScale > 0f ? prop.localScale : 1f;
                    customSuitState.PropBaseLocalScale = Vector3.one * s;
                }
            }
            else
            {
                customSuitState.AttachBonePath = string.Empty;
            }

            ExternalPlayerModelBridge.RegisterOrUpdateSession(customSuitState);
        }

        private void ReleasePropIfDue()
        {
            if (propReleased || propInstance == null)
                return;

            InteractionAnimationManifest.PropManifest prop = context?.Manifest?.body?.prop;
            if (prop == null || prop.releaseSeconds <= 0f || elapsedSeconds < prop.releaseSeconds)
                return;

            propReleased = true;
            DestroyProp("release");
            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.prop_released: " +
                $"handle={context.Handle} elapsed={elapsedSeconds:0.###} releaseSeconds={prop.releaseSeconds:0.###}.");
        }

        private void DestroyProp(string callSite)
        {
            // The body copy goes first and on its own: the first-person instance may already be
            // Unity-null (scene teardown) while the copy and its camera hook still exist.
            if (propBodyCopy.Destroy())
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.prop_body_copy_destroyed: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"callSite='{callSite}'.");
            }

            if (propInstance == null)
            {
                propLoadedPrefab = null;
                propBodyAttachBone = null;
                propArmsAttachBone = null;
                return;
            }

            try { UnityEngine.Object.Destroy(propInstance); } catch { }
            propInstance = null;
            propLoadedPrefab = null;
            propBodyAttachBone = null;
            propArmsAttachBone = null;
            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.prop_destroyed: " +
                $"frame={Time.frameCount} " +
                $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                $"callSite='{callSite}' " +
                $"exitElapsedSeconds={exitElapsedSeconds:0.###} " +
                $"exitDurationSeconds={exitDurationSeconds:0.###}.");
        }

        private static void SetLayerRecursive(GameObject root, int layer)
        {
            if (root == null)
                return;

            root.layer = layer;
            for (int i = 0; i < root.transform.childCount; i++)
                SetLayerRecursive(root.transform.GetChild(i).gameObject, layer);
        }

        private bool TryLoadBundle(
            InteractionAnimationManifest manifest,
            InteractionAnimationManifest.BodyManifest body,
            out string reason)
        {
            reason = string.Empty;

            string bundleInternalName = manifest.bundleInternalName ?? string.Empty;
            // Resolve first so a loaded bundle cannot bypass AssetRootPath confinement.
            if (!TryResolveBundlePath(
                    body.bundleFileName,
                    context.AssetRootPath,
                    out string bundlePath,
                    out reason))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(bundlePath) &&
                RetainedBundlesByPath.TryGetValue(bundlePath, out AssetBundle cachedByPath) &&
                cachedByPath != null)
            {
                bundle = cachedByPath;
                bundleResolvedPath = bundlePath;
                ownsBundle = false;
                return true;
            }

            if (!string.IsNullOrWhiteSpace(bundleInternalName))
            {
                foreach (AssetBundle loadedBundle in AssetBundle.GetAllLoadedAssetBundles())
                {
                    if (loadedBundle != null &&
                        string.Equals(loadedBundle.name, bundleInternalName, StringComparison.OrdinalIgnoreCase))
                    {
                        bundle = loadedBundle;
                        bundleResolvedPath = bundlePath;
                        if (!string.IsNullOrWhiteSpace(bundlePath))
                            RetainedBundlesByPath[bundlePath] = loadedBundle;
                        ownsBundle = false;
                        return true;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(bundlePath) || !File.Exists(bundlePath))
            {
                reason = "live_body.bundle_missing:" + body.bundleFileName;
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.bundle_missing: " +
                    $"handle={context.Handle} file='{body.bundleFileName}' resolvedPath='{bundlePath}'.");
                return false;
            }

            bundle = AssetBundle.LoadFromFile(bundlePath);
            if (bundle == null)
            {
                reason = "live_body.bundle_load_failed:" + bundlePath;
                return false;
            }

            bundleResolvedPath = bundlePath;
            ownsBundle = true;
            if (TelemetryLoggingEnabled) context.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.bundle_loaded: " +
                $"handle={context.Handle} path='{bundlePath}' internalName='{bundle.name}'.");
            return true;
        }

        private bool TryApplyController(
            InteractionAnimationManifest.BodyManifest body,
            out string reason)
        {
            reason = string.Empty;

            RuntimeAnimatorController controller = null;
            if (!string.IsNullOrWhiteSpace(body.controllerAssetName))
                controller = bundle.LoadAsset<RuntimeAnimatorController>(body.controllerAssetName);
            if (controller == null)
            {
                reason = "live_body.controller_missing:" + body.controllerAssetName;
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.controller_missing: " +
                    $"handle={context.Handle} assetName='{body.controllerAssetName}'.");
                return false;
            }

            snapshot = AnimatorStateSnapshot.Capture(bodyAnimator);
            if (snapshot == null)
            {
                reason = "live_body.snapshot_failed";
                return false;
            }

            // Record the equip-time stance so Stop can refuse replaying a stale base-layer
            // state when the player crouched or stood up during the session, and seed the
            // crouch-edge tracker that fires vanilla's "startCrouching" trigger.
            bool captureCrouching = false;
            bool captureCrouchingKnown = false;
            try
            {
                GameNetcodeStuff.PlayerControllerB capturePlayer = context?.Request?.Player;
                if (capturePlayer != null)
                {
                    captureCrouching = capturePlayer.isCrouching;
                    captureCrouchingKnown = true;
                }
            }
            catch { }
            snapshot.CapturedCrouching = captureCrouchingKnown ? captureCrouching : (bool?)null;
            hasLastSyncedCrouchState = captureCrouchingKnown;
            lastSyncedCrouchState = captureCrouching;

            RuntimeAnimatorController controllerToApply = controller;
            if (!TryApplyClipPackOverride(body, controller, ref controllerToApply, out reason))
            {
                snapshot = null;
                return false;
            }

            // #37: clear teardown residue on the arms chain before the swap. The live stance
            // is re-posed in the same frame, so the normalization never renders.
            NormalizeBindPoseBeforeControllerSwap();

            try
            {
                if (ExternalPlayerModelBridge.HasActiveCustomModel(context?.Request?.Player) &&
                    bodyAnimator.cullingMode != AnimatorCullingMode.AlwaysAnimate)
                {
                    savedCustomSuitCullingMode = bodyAnimator.cullingMode;
                    bodyAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                }
                bodyAnimator.runtimeAnimatorController = controllerToApply;
            }
            catch (Exception exception)
            {
                reason = "live_body.controllerAssetName_apply_exception:" + exception.Message;
                snapshot = null;
                return false;
            }

            appliedController = controllerToApply;
            fullBodyLayerIndex = FindLayerIndex(bodyAnimator, body.fullBodyLayer);
            firstPersonLayerIndex = FindLayerIndex(bodyAnimator, body.firstPersonArmsLayer);
            layerWeights = BuildLayerWeights(body);

            // The controller swap reset every parameter to its default. Vanilla only rewrites
            // "Walking"/"crouching"/"Jumping" on state transitions, so carry the equip-time
            // values (captured a moment ago, still accurate) onto the shell controller — else
            // equipping mid-walk kills locomotion (sprint animation and camera bob) until the
            // player happens to stop and start moving again.
            int reappliedParameters = snapshot.ReapplyParameters(bodyAnimator);
            if (InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
            {
                context.Logger?.LogInfo(
                    "[RestoreSeam.locomotion] parameters_reapplied: " +
                    $"frame={Time.frameCount} handle={context.Handle} phase='start' " +
                    $"count={reappliedParameters}.");
            }

            // The shell carries vanilla's base layer, so replay the exact pre-swap state before
            // the first evaluation. This prevents a crouched equip (or a swap during a stance
            // transition) from rendering the shell controller's default standing state once. A
            // capture taken mid-transition replays the transition's destination.
            bool baseLayerStateReplayed = snapshot.TryReapplyLayerState(
                bodyAnimator,
                0,
                out AnimatorLayerReplayTarget baseLayerReplayTarget,
                out int replayedBaseStateHash);
            if (baseLayerStateReplayed &&
                InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
            {
                context.Logger?.LogInfo(
                    "[RestoreSeam.locomotion] base_layer_state_replayed: " +
                    $"frame={Time.frameCount} handle={context.Handle} phase='start' " +
                    $"replayTarget='{FormatReplayTarget(baseLayerReplayTarget)}' " +
                    $"state='{DescribeBaseLayerState(replayedBaseStateHash)}' " +
                    "action='replay_pre_swap_state_on_shell'.");
            }

            // A crouched player whose replay was refused, or landed on a standing state, would
            // otherwise take the Update(0f) below in the shell's standing default (#680). The
            // entry only writes animator state; that Update lands it before anything renders.
            BaseLayerStanceEntryAction stanceEntry = ApplyBaseLayerStanceEntry(
                captureCrouchingKnown,
                captureCrouching,
                baseLayerStateReplayed,
                replayedBaseStateHash);

            SetBoolIfExists(body.activeBool, true);
            FireTriggerIfExists(body.enterTrigger);
            elapsedSeconds = 0f;
            ApplyLayerWeights(0f);
            bodyAnimator.Update(0f);

            if (stanceEntry != BaseLayerStanceEntryAction.None &&
                InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
            {
                string entryAction = stanceEntry == BaseLayerStanceEntryAction.PlayCrouchIdle
                    ? "play_crouch_idle_on_shell_base_layer"
                    : "fire_startCrouching_on_fresh_base_layer";
                context.Logger?.LogInfo(
                    "[RestoreSeam.locomotion] crouch_entry_asserted: " +
                    $"frame={Time.frameCount} handle={context.Handle} phase='start' " +
                    $"reason='{FormatStanceEntryReason(baseLayerStateReplayed)}' " +
                    $"replayedState='{(baseLayerStateReplayed ? DescribeBaseLayerState(replayedBaseStateHash) : "<none>")}' " +
                    $"{DescribeLandedBaseLayerState()} action='{entryAction}'.");
            }

            if (TelemetryLoggingEnabled) context.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.controllerAssetName_applied: " +
                $"handle={context.Handle} controller='{controller.name}' " +
                $"previousController='{snapshot.RuntimeAnimatorController?.name ?? "<null>"}' " +
                $"activeBool='{body.activeBool}' enterTrigger='{body.enterTrigger}' " +
                $"startLayerWeight={body.startLayerWeight:0.###} rampSeconds={body.layerWeightRampSeconds:0.###}.");
            return true;
        }

        // Generic playback path: load a clip-pack bundle (baked IK-target clips) and override
        // the shell controller's slot clips by name. New animations are new clip packs; the
        // shell controller never changes. Fails closed when the pack is enabled but invalid.
        private bool TryApplyClipPackOverride(
            InteractionAnimationManifest.BodyManifest body,
            RuntimeAnimatorController shellController,
            ref RuntimeAnimatorController controllerToApply,
            out string reason)
        {
            reason = string.Empty;

            InteractionAnimationManifest.ClipPackManifest pack = body.clipPack;
            if (pack == null || !pack.enabled)
                return true;

            if (string.IsNullOrWhiteSpace(pack.bundleFileName) ||
                pack.overrides == null || pack.overrides.Length == 0)
            {
                reason = "live_body.clip_pack_invalid_manifest";
                return false;
            }

            // Resolve first so a loaded clip pack cannot bypass AssetRootPath confinement.
            if (!TryResolveBundlePath(
                    pack.bundleFileName,
                    context.AssetRootPath,
                    out string bundlePath,
                    out reason))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(bundlePath) &&
                RetainedBundlesByPath.TryGetValue(bundlePath, out AssetBundle cachedClipBundle) &&
                cachedClipBundle != null)
            {
                clipPackBundle = cachedClipBundle;
                clipPackBundleResolvedPath = bundlePath;
                ownsClipPackBundle = false;
            }

            if (clipPackBundle == null && !string.IsNullOrWhiteSpace(pack.bundleInternalName))
            {
                foreach (AssetBundle loadedBundle in AssetBundle.GetAllLoadedAssetBundles())
                {
                    if (loadedBundle != null &&
                        string.Equals(loadedBundle.name, pack.bundleInternalName, StringComparison.OrdinalIgnoreCase))
                    {
                        clipPackBundle = loadedBundle;
                        clipPackBundleResolvedPath = bundlePath;
                        if (!string.IsNullOrWhiteSpace(bundlePath))
                            RetainedBundlesByPath[bundlePath] = loadedBundle;
                        ownsClipPackBundle = false;
                        break;
                    }
                }
            }

            if (clipPackBundle == null)
            {
                if (string.IsNullOrWhiteSpace(bundlePath) || !File.Exists(bundlePath))
                {
                    reason = "live_body.clip_pack_bundle_missing:" + pack.bundleFileName;
                    context.Logger?.LogWarning(
                        "[LCInteractionAnimationAPI] live_body.clip_pack_bundle_missing: " +
                        $"handle={context.Handle} file='{pack.bundleFileName}' resolvedPath='{bundlePath}'.");
                    return false;
                }

                clipPackBundle = AssetBundle.LoadFromFile(bundlePath);
                if (clipPackBundle == null)
                {
                    reason = "live_body.clip_pack_bundle_load_failed:" + bundlePath;
                    return false;
                }

                clipPackBundleResolvedPath = bundlePath;
                ownsClipPackBundle = true;
            }

            var overrideController = new AnimatorOverrideController(shellController);
            int applied = 0;
            for (int i = 0; i < pack.overrides.Length; i++)
            {
                InteractionAnimationManifest.ClipOverrideManifest entry = pack.overrides[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.slot) || string.IsNullOrWhiteSpace(entry.clip))
                    continue;

                AnimationClip packClip = clipPackBundle.LoadAsset<AnimationClip>(entry.clip);
                if (packClip == null)
                {
                    UnityEngine.Object.Destroy(overrideController);
                    reason = "live_body.clip_pack_clip_missing:" + entry.clip;
                    context.Logger?.LogWarning(
                        "[LCInteractionAnimationAPI] live_body.clip_pack_clip_missing: " +
                        $"handle={context.Handle} clip='{entry.clip}' bundle='{pack.bundleFileName}'.");
                    return false;
                }

                overrideController[entry.slot] = packClip;
                applied++;
                if (TelemetryLoggingEnabled) context.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.clip_pack_slot_overridden: " +
                    $"handle={context.Handle} slot='{entry.slot}' clip='{packClip.name}' clipLength={packClip.length:0.###}.");
            }

            if (applied == 0)
            {
                UnityEngine.Object.Destroy(overrideController);
                reason = "live_body.clip_pack_no_overrides_applied";
                return false;
            }

            ownedOverrideController = overrideController;
            controllerToApply = overrideController;
            if (TelemetryLoggingEnabled) context.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.clip_pack_applied: " +
                $"handle={context.Handle} bundle='{pack.bundleFileName}' overriddenSlots={applied}.");
            return true;
        }

        // Resolves fullBodyLayer, firstPersonArmsLayer and body.layers against the applied
        // controller once per session.
        private InteractionLayerWeights BuildLayerWeights(InteractionAnimationManifest.BodyManifest body)
        {
            InteractionAnimationLayerSpec[] specs = InteractionAnimationLayerSpecs.Resolve(body);
            var indices = new int[specs.Length];
            for (int i = 0; i < specs.Length; i++)
                indices[i] = FindLayerIndex(bodyAnimator, specs[i].Name);

            InteractionLayerWeights weights = InteractionLayerWeights.Build(
                context.Manifest,
                specs,
                indices,
                out string skippedBaseLayer,
                out string skippedDuplicateLayer);
            if (skippedBaseLayer != null)
            {
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.layer_skipped: " +
                    $"handle={context.Handle} layer='{skippedBaseLayer}' reason='base_layer'.");
            }
            if (skippedDuplicateLayer != null)
            {
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.layer_skipped: " +
                    $"handle={context.Handle} layer='{skippedDuplicateLayer}' reason='index_already_driven'.");
            }
            return weights;
        }

        // Every exit fade reaches zero before Stop restores the vanilla controller, so the exit
        // transition never shows the curve-empty Neutral state at full weight.
        private void ApplyLayerWeights(float deltaTime)
        {
            InteractionLayerWeights weights = layerWeights;
            if (weights == null || bodyAnimator == null)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            viewer = ResolveViewer(player);
            bool sprinting = weights.YieldsToSprint && ResolveLocomotionState().Sprinting;
            float handsOnWallWeight = weights.YieldsToHandsOnWall ? ReadHandsOnWallWeight(player) : 0f;
            weights.Update(
                elapsedSeconds,
                exitRequested,
                exitElapsedSeconds,
                exitDurationSeconds,
                viewer,
                sprinting,
                handsOnWallWeight,
                deltaTime);
            for (int i = 0; i < weights.Count; i++)
                SetLayerWeightIfValid(weights.GetLayerIndex(i), weights.GetWeight(i));
        }

        // LocalThirdPerson while the local body renders normally (a third-person camera);
        // LocalFirstPerson while it is hidden or draws only shadows.
        private static InteractionAnimationViewer ResolveViewer(GameNetcodeStuff.PlayerControllerB player)
        {
            if (ExternalPlayerModelBridge.TryResolveViewer(player, out InteractionAnimationViewer externalViewer))
                return externalViewer;

            bool isLocal = IsLocalPlayer(player);
            bool modelEnabled = false;
            bool shadowsOnly = false;
            if (isLocal)
            {
                try
                {
                    SkinnedMeshRenderer model = player.thisPlayerModel;
                    if (model != null)
                    {
                        modelEnabled = model.enabled;
                        shadowsOnly = model.shadowCastingMode == ShadowCastingMode.ShadowsOnly;
                    }
                }
                catch { }
            }
            return InteractionLayerWeightPolicy.ResolveViewer(isLocal, modelEnabled, shadowsOnly);
        }

        private static float ReadHandsOnWallWeight(GameNetcodeStuff.PlayerControllerB player)
        {
            if (VanillaHandsOnWallWeightRef == null || player == null)
                return 0f;
            try { return VanillaHandsOnWallWeightRef(player); }
            catch { return 0f; }
        }

        private string RestoreAnimator()
        {
            if (bodyAnimator == null || snapshot == null)
                return "no_snapshot";

            if (savedCustomSuitCullingMode.HasValue)
            {
                try { bodyAnimator.cullingMode = savedCustomSuitCullingMode.Value; } catch { }
                savedCustomSuitCullingMode = null;
            }

            try
            {
                InteractionAnimationManifest.BodyManifest body = context?.Manifest?.body;
                if (body != null)
                {
                    SetBoolIfExists(body.activeBool, false);
                    FireTriggerIfExists(body.exitTrigger);
                }

                bool scopedRestore = body != null;

                // Equip-while-crouched then stand (or the reverse) makes the captured base-layer
                // state a stale stance pose. The captured state is never replayed: the locomotion
                // parameters, synced to CURRENT player state before the restore evaluates, and
                // the live state replayed below drive layer 0.
                bool currentCrouching = false;
                bool currentCrouchingKnown = false;
                try
                {
                    GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
                    if (player != null)
                    {
                        currentCrouching = player.isCrouching;
                        currentCrouchingKnown = true;
                    }
                }
                catch { }

                bool stanceMismatch =
                    snapshot.CapturedCrouching.HasValue &&
                    currentCrouchingKnown &&
                    currentCrouching != snapshot.CapturedCrouching.Value;
                AnimatorStateSnapshot outgoingSessionState =
                    AnimatorStateSnapshot.Capture(bodyAnimator);
                if (stanceMismatch &&
                    InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                {
                    context?.Logger?.LogInfo(
                        "[RestoreSeam.locomotion] stance_changed_during_session: " +
                        $"frame={Time.frameCount} handle={context.Handle} " +
                        $"capturedCrouching={snapshot.CapturedCrouching} " +
                        "action='skip_base_layer_state_replay'.");
                }

                // The per-tick syncs advanced the crouch-edge tracker to the player's CURRENT
                // stance, so by stop-phase there is no edge left to fire — but the snapshot
                // restore below rewrites "crouching" (and the whole controller) back to the
                // EQUIP-TIME value. Rebase the tracker onto the captured stance so the
                // pre-state-replay sync sees a genuine edge whenever the player's physical
                // crouch differs from the restored animator, and fires/resets
                // "startCrouching" on the freshly restored controller.
                if (snapshot.CapturedCrouching.HasValue)
                {
                    hasLastSyncedCrouchState = true;
                    lastSyncedCrouchState = snapshot.CapturedCrouching.Value;
                    if (stanceMismatch &&
                        InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                    {
                        context?.Logger?.LogInfo(
                            "[RestoreSeam.locomotion] crouch_edge_tracker_rebased: " +
                            $"frame={Time.frameCount} handle={context.Handle} phase='stop' " +
                            $"capturedCrouching={snapshot.CapturedCrouching.Value} " +
                            $"currentCrouching={currentCrouching} " +
                            "action='rebase_tracker_to_restored_state_for_stance_edge'.");
                    }
                }

                bool crouchEntryMirroredDuringRestore = false;
                bool restored = snapshot.Restore(
                    bodyAnimator,
                    appliedController,
                    rebindAnimator: !scopedRestore,
                    syncParametersBeforeStateReplay:
                        () =>
                        {
                            crouchEntryMirroredDuringRestore =
                                SyncVanillaLocomotionParameters("stop_pre_state_replay");
                        },
                    // #37 teardown mirror: clear teardown residue from the arms chain before
                    // the vanilla controller is re-assigned; the state replay and crouch entry
                    // below re-pose the live stance within this same frame.
                    afterControllerAssigned: NormalizeBindPoseBeforeControllerSwap);

                AnimatorLayerReplayTarget liveReplayTarget = AnimatorLayerReplayTarget.None;
                int replayedLiveStateHash = 0;
                bool liveBaseLayerStateReplayed = restored &&
                    outgoingSessionState != null &&
                    outgoingSessionState.TryReapplyLayerState(
                        bodyAnimator,
                        0,
                        out liveReplayTarget,
                        out replayedLiveStateHash);

                // The restored vanilla controller sits in its default (standing) base state
                // whenever the live state was not replayed, and a replayed state can itself be a
                // standing one. Vanilla fires "startCrouching" only on the crouch input edge —
                // already consumed — so a player still crouched at stop would keep a standing
                // base pose, and the next session would snapshot that broken pose as its
                // baseline. #38: the trigger CROSSFADES from the restored standing Idle1 while
                // the camera pin releases mid-blend, so enter CrouchIdle instantly; the trigger
                // is left for a controller that lacks that state.
                BaseLayerStanceEntryAction stanceEntry = restored
                    ? ApplyBaseLayerStanceEntry(
                        currentCrouchingKnown,
                        currentCrouching,
                        liveBaseLayerStateReplayed,
                        replayedLiveStateHash)
                    : BaseLayerStanceEntryAction.None;
                if (liveBaseLayerStateReplayed || stanceEntry != BaseLayerStanceEntryAction.None)
                {
                    try { bodyAnimator.Update(0f); } catch { }
                }

                if (liveBaseLayerStateReplayed &&
                    InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                {
                    context?.Logger?.LogInfo(
                        "[RestoreSeam.locomotion] base_layer_state_replayed: " +
                        $"frame={Time.frameCount} handle={context.Handle} phase='stop' " +
                        $"stanceMismatch={stanceMismatch} " +
                        $"replayTarget='{FormatReplayTarget(liveReplayTarget)}' " +
                        $"state='{DescribeBaseLayerState(replayedLiveStateHash)}' " +
                        "action='replay_live_state_on_restored_controller'.");
                }

                if (stanceEntry != BaseLayerStanceEntryAction.None &&
                    InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                {
                    string entryAction = stanceEntry == BaseLayerStanceEntryAction.PlayCrouchIdle
                        ? "play_crouch_idle_on_restored_base_layer"
                        : "fire_startCrouching_on_restored_base_layer";
                    context?.Logger?.LogInfo(
                        "[RestoreSeam.locomotion] crouch_entry_asserted: " +
                        $"frame={Time.frameCount} handle={context.Handle} phase='stop' " +
                        $"stanceMismatch={stanceMismatch} " +
                        $"preStateReplayEntryMirrored={crouchEntryMirroredDuringRestore} " +
                        $"reason='{FormatStanceEntryReason(liveBaseLayerStateReplayed)}' " +
                        $"replayedState='{(liveBaseLayerStateReplayed ? DescribeBaseLayerState(replayedLiveStateHash) : "<none>")}' " +
                        $"{DescribeLandedBaseLayerState()} action='{entryAction}'.");
                }

                return restored ? "restored" : "controller_changed_externally";
            }
            catch (Exception exception)
            {
                return "restore_exception:" + exception.Message;
            }
        }

        private static string FormatReplayTarget(AnimatorLayerReplayTarget replayTarget)
        {
            switch (replayTarget)
            {
                case AnimatorLayerReplayTarget.Current:
                    return "current";
                case AnimatorLayerReplayTarget.Next:
                    return "next_in_transition";
                default:
                    return "none";
            }
        }

        private static string FormatStanceEntryReason(bool baseStateReplayed)
        {
            return baseStateReplayed
                ? "replayed_state_outside_crouch_cluster"
                : "base_state_not_replayable";
        }

        private string DescribeLandedBaseLayerState()
        {
            try
            {
                return
                    $"landedState='{DescribeBaseLayerState(bodyAnimator.GetCurrentAnimatorStateInfo(0).shortNameHash)}' " +
                    $"landedInTransition={bodyAnimator.IsInTransition(0)}";
            }
            catch
            {
                return "landedState='<unknown>' landedInTransition=<unknown>";
            }
        }

        /// <summary>
        /// Resolves and applies the base-layer stance entry for a controller swap (#680; see
        /// <see cref="BaseLayerStanceEntryPolicy"/>). Writes animator state only and never
        /// evaluates: the caller's next Animator.Update(0f) lands the entry before anything
        /// renders. Stance is the session player's replicated isCrouching, so remote and observer
        /// sessions take the same path as the local player.
        /// </summary>
        private BaseLayerStanceEntryAction ApplyBaseLayerStanceEntry(
            bool crouchingKnown,
            bool crouching,
            bool baseStateReplayed,
            int replayedStateHash)
        {
            bool crouchIdleAvailable = false;
            if (crouchingKnown && crouching)
            {
                try { crouchIdleAvailable = bodyAnimator.HasState(0, VanillaCrouchIdleStateHash); }
                catch { }
            }

            BaseLayerStanceEntryAction action = BaseLayerStanceEntryPolicy.Resolve(
                crouchingKnown,
                crouching,
                baseStateReplayed,
                CrouchStateResyncPolicy.IsCrouchClusterState(
                    replayedStateHash,
                    VanillaCrouchDownStateHash,
                    VanillaCrouchIdleStateHash,
                    VanillaCrouchWalkStateHash),
                crouchIdleAvailable);
            if (crouchingKnown
                && crouching
                && action != BaseLayerStanceEntryAction.FireStartCrouchingTrigger)
            {
                // A "startCrouching" mirrored during restore must not survive into a landed crouch
                // state (PlayCrouchIdle, or None after a crouch-cluster replay): the next Update
                // would crossfade into CrouchDown, whose first key is the standing pose.
                ResetTriggerIfExists(VanillaStartCrouchingTrigger);
            }

            if (action == BaseLayerStanceEntryAction.PlayCrouchIdle)
            {
                // "crouching" must hold so CrouchIdle's exit to Idle1 cannot open on the landing
                // Update.
                SetBoolIfExists(VanillaCrouchingBool, true);
                try { bodyAnimator.Play(VanillaCrouchIdleStateHash, 0, 0f); } catch { }
            }
            else if (action == BaseLayerStanceEntryAction.FireStartCrouchingTrigger)
            {
                FireTriggerIfExists(VanillaStartCrouchingTrigger);
            }

            return action;
        }

        // Collects ONLY vanilla player rig builders (body animator root + FP arms metarig root),
        // leaving third-party replacement models, cosmetics, and VR IK RigBuilders untouched.
        private List<Behaviour> CollectVanillaRigBuilders()
        {
            var result = new List<Behaviour>(2);
            var seen = new HashSet<Behaviour>();
            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            Transform bodyRoot = bodyAnimator != null
                ? bodyAnimator.transform
                : (player?.playerBodyAnimator != null ? player.playerBodyAnimator.transform : null);
            Transform armsRoot = player?.playerModelArmsMetarig;

            if (bodyRoot != null)
                CollectRigBuildersOnBranch(bodyRoot, seen, result);
            if (armsRoot != null)
                CollectRigBuildersOnBranch(armsRoot, seen, result);
            if (result.Count == 0 && player != null && player.transform != null)
            {
                Transform scavengerModel = player.transform.Find("ScavengerModel");
                if (scavengerModel != null)
                    CollectRigBuildersOnBranch(scavengerModel, seen, result);
            }
            return result;
        }

        private static void CollectRigBuildersOnBranch(
            Transform root,
            HashSet<Behaviour> seen,
            List<Behaviour> output)
        {
            if (root == null)
                return;
            Behaviour[] behaviours = root.GetComponentsInChildren<Behaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                Behaviour behaviour = behaviours[i];
                if (behaviour != null && IsRigBuilderComponent(behaviour) && seen.Add(behaviour))
                    output.Add(behaviour);
            }
        }

        private void SuppressLiveRigBuilders()
        {
            List<Behaviour> behaviours = CollectVanillaRigBuilders();
            for (int i = 0; i < behaviours.Count; i++)
            {
                Behaviour behaviour = behaviours[i];
                if (behaviour == null || !behaviour.enabled)
                    continue;

                suppressedRigBuilders.Add(new RigBuilderState(behaviour));
                behaviour.enabled = false;
            }

            if (suppressedRigBuilders.Count > 0)
            {
                if (TelemetryLoggingEnabled) context.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.rig_suppressed: " +
                    $"handle={context.Handle} rigBuilders={suppressedRigBuilders.Count}.");
            }
        }

        private void RestoreLiveRigBuilders()
        {
            if (suppressedRigBuilders.Count == 0)
                return;

            for (int i = suppressedRigBuilders.Count - 1; i >= 0; i--)
                suppressedRigBuilders[i].Restore();

            suppressedRigBuilders.Clear();
        }

        // Swapping runtimeAnimatorController destroys the Animation Rigging playable graph,
        // and the authored clips drive IK targets that only move arms through that graph.
        // RigBuilder.Build() must run after every controller change (apply and restore).
        private void RebuildRigBuilders(string phase)
        {
            List<Behaviour> behaviours = CollectVanillaRigBuilders();
            int rebuilt = 0;
            for (int i = 0; i < behaviours.Count; i++)
            {
                Behaviour behaviour = behaviours[i];
                if (behaviour == null)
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
                        "[LCInteractionAnimationAPI] live_body.rig_rebuild_failed: " +
                        $"phase='{phase}' rigBuilder='{behaviour.name}' reason='{exception.Message}'.");
                }
            }

            if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.rig_rebuilt: " +
                $"handle={(context != null ? context.Handle.ToString() : "<none>")} phase='{phase}' rigBuilders={rebuilt}.");

            // #660: the rebuilt rig captures the stream-only shin write-defaults at the next
            // natural animation pass, not at the seam's forced Update(0)/Evaluate; put the
            // authored rest shin rotation back right before that pass (one-shot per rebuild).
            if (rebuilt > 0)
                LegBindPoseNormalizer.Schedule(context?.Request?.Player, phase, context?.Logger);
        }

        private void EvaluateRigBuilders(string phase)
        {
            List<Behaviour> behaviours = CollectVanillaRigBuilders();
            int evaluated = 0;
            for (int i = 0; i < behaviours.Count; i++)
            {
                Behaviour behaviour = behaviours[i];
                if (behaviour == null || !behaviour.isActiveAndEnabled)
                {
                    continue;
                }

                try
                {
                    System.Reflection.MethodInfo evaluateMethod =
                        behaviour.GetType().GetMethod(
                            "Evaluate",
                            System.Reflection.BindingFlags.Instance |
                            System.Reflection.BindingFlags.Public,
                            null,
                            new[] { typeof(float) },
                            null);
                    if (evaluateMethod == null)
                    {
                        if (!rigEvaluateMethodMissingLogged)
                        {
                            rigEvaluateMethodMissingLogged = true;
                            context?.Logger?.LogWarning(
                                "[RestoreSeam.rigeval] evaluate_method_missing: " +
                                $"phase='{phase}' rigBuilder='{behaviour.name}'.");
                        }
                        continue;
                    }

                    evaluateMethod.Invoke(behaviour, new object[] { 0f });
                    evaluated++;
                }
                catch (Exception exception)
                {
                    context?.Logger?.LogWarning(
                        "[RestoreSeam.rigeval] evaluate_failed: " +
                        $"phase='{phase}' rigBuilder='{behaviour.name}' reason='{exception.Message}'.");
                }
            }

            if (SeamLoggingEnabled) context?.Logger?.LogInfo(
                "[RestoreSeam.rigeval] evaluated: " +
                $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                $"phase='{phase}' rigBuilders={evaluated}.");
        }

        private void ResolveDiagnosticTransforms()
        {
            Transform armsMetarig = null;
            try
            {
                armsMetarig = context?.Request?.Player != null
                    ? context.Request.Player.playerModelArmsMetarig
                    : null;
            }
            catch { }

            Transform searchRoot = armsMetarig != null
                ? armsMetarig
                : (bodyAnimator != null ? bodyAnimator.transform : null);
            if (searchRoot == null)
                return;

            rightArmIkTarget = FindChildRecursive(searchRoot, "ArmsRightArm_target");
            leftArmIkTarget = FindChildRecursive(searchRoot, "ArmsLeftArm_target");
            rightHandBone = FindChildRecursive(searchRoot, "hand.R");
            rightShoulderBone = FindChildRecursive(searchRoot, "shoulder.R");

            bool armsUnderAnimator = bodyAnimator != null && armsMetarig != null &&
                armsMetarig.IsChildOf(bodyAnimator.transform);
            string armsRelativePath = GetRelativePath(
                bodyAnimator != null ? bodyAnimator.transform : null,
                armsMetarig);
            context?.Logger?.LogInfo(
                "[LCInteractionAnimationAPI] live_body.diagnostic_targets: " +
                $"handle={context.Handle} armsMetarig='{(armsMetarig != null ? armsMetarig.name : "<null>")}' " +
                $"armsMetarigUnderAnimator={armsUnderAnimator} armsRelativePath='{armsRelativePath}' " +
                $"rightArmIkTarget={(rightArmIkTarget != null)} leftArmIkTarget={(leftArmIkTarget != null)} " +
                $"rightHandBone={(rightHandBone != null)} rightShoulderBone={(rightShoulderBone != null)}.");
        }

        private static string GetRelativePath(Transform root, Transform target)
        {
            if (root == null || target == null || !target.IsChildOf(root))
                return "<unresolved>";

            var segments = new List<string>();
            Transform current = target;
            while (current != null && current != root && segments.Count < 32)
            {
                segments.Add(current.name);
                current = current.parent;
            }

            segments.Reverse();
            return string.Join("/", segments.ToArray());
        }

        // ---------------------------------------------------------------------------------
        // [RestoreSeam.midsession] / [RestoreSeam.postsession]
        //
        // Every existing probe samples at TEARDOWN — IkBakeProbe 'pre-restore-build' runs after
        // the pose restores have already slammed the transforms — so none of them can show what
        // the player actually sees WHILE a session is live. These two samplers emit one compact,
        // diffable line per sample carrying the whole first-person chain in both the player-local
        // frame (matching every other log here) and world space, so a single user run can localize
        // the broken transform instead of proving the camera chain healthy after the fact.
        // ---------------------------------------------------------------------------------

        // Authored path from ScavengerModelArmsOnly. Resolution falls back to a recursive
        // name search, and to 'unresolved' in the line, rather than throwing.
        private const string RightArmIkTargetLocalArmsPath =
            "metarig/spine.003/RigArms/RightArm/ArmsRightArm_target";
        private const string LeftArmIkTargetLocalArmsPath =
            "metarig/spine.003/RigArms/LeftArm/ArmsLeftArm_target";
        private const string RightArmTipBoneName = "hand.R";
        private const string LeftArmTipBoneName = "hand.L";
        private const float MidSessionSampleIntervalSeconds = 1f;
        private const float PostSessionWatchSeconds = 10f;
        private const float PostSessionSampleIntervalSeconds = 1f;

        private static bool postSessionWatchSubscribed;
        private static MidSessionSampleTargets postSessionTargets;
        private static Animator postSessionAnimator;
        private static int postSessionFullBodyLayerIndex = -1;
        private static int postSessionFirstPersonLayerIndex = -1;
        private static ManualLogSource postSessionLogger;
        private static string postSessionHandle = "<none>";
        private static float postSessionEndsAtTime;
        private static float postSessionNextSampleAtTime;

        /// <summary>
        /// The transforms both samplers read, resolved once per session so no sample pays a
        /// hierarchy search. Every field may be null; the line reports 'unresolved' instead.
        /// </summary>
        private struct MidSessionSampleTargets
        {
            internal bool Armed;
            internal GameNetcodeStuff.PlayerControllerB Player;
            internal Transform PlayerTransform;
            internal Transform GameplayCamera;
            internal Transform CameraContainer;
            internal Transform LocalArms;
            internal Transform ArmsMetarig;
            internal Transform RightArmTarget;
            internal Transform LeftArmTarget;
            internal Transform RightArmTip;
            internal Transform LeftArmTip;
        }

        private static MidSessionSampleTargets ResolveMidSessionSampleTargets(
            GameNetcodeStuff.PlayerControllerB player)
        {
            MidSessionSampleTargets targets = default;
            if (player == null)
                return targets;

            targets.Player = player;
            try { targets.PlayerTransform = player.transform; } catch { }
            try
            {
                targets.GameplayCamera = player.gameplayCamera != null
                    ? player.gameplayCamera.transform
                    : null;
            }
            catch { }
            try { targets.CameraContainer = player.cameraContainerTransform; } catch { }
            try { targets.LocalArms = player.localArmsTransform; } catch { }
            try { targets.ArmsMetarig = player.playerModelArmsMetarig; } catch { }

            Transform ikRoot = targets.LocalArms != null ? targets.LocalArms : targets.ArmsMetarig;
            targets.RightArmTarget = ResolveSampleTransform(
                ikRoot, RightArmIkTargetLocalArmsPath, "ArmsRightArm_target");
            targets.LeftArmTarget = ResolveSampleTransform(
                ikRoot, LeftArmIkTargetLocalArmsPath, "ArmsLeftArm_target");

            Transform tipRoot = targets.ArmsMetarig != null ? targets.ArmsMetarig : targets.LocalArms;
            targets.RightArmTip = ResolveSampleTransform(tipRoot, null, RightArmTipBoneName);
            targets.LeftArmTip = ResolveSampleTransform(tipRoot, null, LeftArmTipBoneName);

            targets.Armed = targets.PlayerTransform != null;
            return targets;
        }

        private static Transform ResolveSampleTransform(
            Transform root,
            string relativePath,
            string boneName)
        {
            if (root == null)
                return null;

            if (!string.IsNullOrEmpty(relativePath))
            {
                try
                {
                    Transform found = root.Find(relativePath);
                    if (found != null)
                        return found;
                }
                catch { }
            }

            try { return FindChildRecursive(root, boneName); }
            catch { return null; }
        }

        private static string DescribeSampleTransform(
            string label,
            Transform playerTransform,
            Transform target)
        {
            if (target == null)
                return label + "[local=<unresolved> world=<unresolved>]";

            Vector3 world;
            try { world = target.position; }
            catch { return label + "[local=<unresolved> world=<unresolved>]"; }

            string local = "<unresolved>";
            if (playerTransform != null)
            {
                try { local = DescribeVector(playerTransform.InverseTransformPoint(world)); }
                catch { }
            }

            return label + "[local=" + local + " world=" + DescribeVector(world) + "]";
        }

        private static float ReadAnimatorLayerWeight(Animator animator, int layerIndex)
        {
            if (animator == null || layerIndex < 0 || layerIndex >= animator.layerCount)
                return -1f;

            try { return animator.GetLayerWeight(layerIndex); }
            catch { return -1f; }
        }

        /// <summary>
        /// One diffable sample line. Deliberately built by a static helper so the mid-session and
        /// post-session samplers can never drift apart in format.
        /// </summary>
        private static string BuildMidSessionSampleLine(
            MidSessionSampleTargets targets,
            Animator animator,
            int fullBodyLayerIndex,
            int firstPersonLayerIndex,
            string handle,
            string phase,
            float elapsedSeconds)
        {
            Transform playerTransform = targets.PlayerTransform;
            bool crouchingKnown = TryReadCrouching(targets.Player, out bool crouching);

            int baseStateHash = 0;
            float baseNormalizedTime = 0f;
            bool baseInTransition = false;
            bool baseStateKnown = false;
            int firstPersonStateHash = 0;
            float firstPersonNormalizedTime = 0f;
            bool firstPersonStateKnown = false;
            if (animator != null && animator.layerCount > 0)
            {
                try
                {
                    AnimatorStateInfo baseState = animator.GetCurrentAnimatorStateInfo(0);
                    baseStateHash = baseState.shortNameHash;
                    baseNormalizedTime = baseState.normalizedTime;
                    baseInTransition = animator.IsInTransition(0);
                    baseStateKnown = true;
                }
                catch { }

                if (firstPersonLayerIndex >= 0 && firstPersonLayerIndex < animator.layerCount)
                {
                    try
                    {
                        AnimatorStateInfo firstPersonState =
                            animator.GetCurrentAnimatorStateInfo(firstPersonLayerIndex);
                        firstPersonStateHash = firstPersonState.shortNameHash;
                        firstPersonNormalizedTime = firstPersonState.normalizedTime;
                        firstPersonStateKnown = true;
                    }
                    catch { }
                }
            }

            return
                $"frame={Time.frameCount} handle={handle} phase='{phase}' " +
                $"elapsed={elapsedSeconds:0.###} " +
                $"crouching={crouching} crouchingKnown={crouchingKnown} " +
                $"baseState='{(baseStateKnown ? DescribeBaseLayerState(baseStateHash) : "<unresolved>")}' " +
                $"baseStateHash={baseStateHash} baseNormalizedTime={baseNormalizedTime:0.###} " +
                $"baseInTransition={baseInTransition} " +
                $"fullBodyLayer={fullBodyLayerIndex} " +
                $"fullBodyWeight={ReadAnimatorLayerWeight(animator, fullBodyLayerIndex):0.###} " +
                $"fpArmsLayer={firstPersonLayerIndex} " +
                $"fpArmsWeight={ReadAnimatorLayerWeight(animator, firstPersonLayerIndex):0.###} " +
                $"fpArmsState='{(firstPersonStateKnown ? DescribeBaseLayerState(firstPersonStateHash) : "<unresolved>")}' " +
                $"fpArmsStateHash={firstPersonStateHash} " +
                $"fpArmsNormalizedTime={firstPersonNormalizedTime:0.###} " +
                DescribeSampleTransform("camera", playerTransform, targets.GameplayCamera) + " " +
                DescribeSampleTransform("cameraContainer", playerTransform, targets.CameraContainer) + " " +
                DescribeSampleTransform("localArms", playerTransform, targets.LocalArms) + " " +
                DescribeSampleTransform("armsMetarig", playerTransform, targets.ArmsMetarig) + " " +
                DescribeSampleTransform("rightArmTarget", playerTransform, targets.RightArmTarget) + " " +
                DescribeSampleTransform("leftArmTarget", playerTransform, targets.LeftArmTarget) + " " +
                DescribeSampleTransform("rightArmTip", playerTransform, targets.RightArmTip) + " " +
                DescribeSampleTransform("leftArmTip", playerTransform, targets.LeftArmTip) + ".";
        }

        /// <summary>
        /// Resolves the sampler targets for a starting session. First-person only: the whole
        /// sample set describes the local viewpoint chain, so a remote session leaves it disarmed
        /// and silent.
        /// </summary>
        private void StartMidSessionSampler()
        {
            midSessionTargets = default;
            nextMidSessionSampleAtSeconds = MidSessionSampleIntervalSeconds;

            // Diagnostics gate: the mid-session sampler (and the post-session watcher, which
            // inherits these targets at Stop) only arms while the restore seam frame logger is
            // enabled. Both ship dormant; a regression hunt turns them on via config.
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || !IsLocalPlayer(player))
                return;

            midSessionTargets = ResolveMidSessionSampleTargets(player);
            if (!midSessionTargets.Armed)
            {
                context?.Logger?.LogInfo(
                    "[RestoreSeam.midsession] sampler_unavailable: " +
                    $"frame={Time.frameCount} " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    "reason='player_transform_unresolved' action='skip_session_sampling'.");
                return;
            }

            context?.Logger?.LogInfo(
                "[RestoreSeam.midsession] sampler_ready: " +
                $"frame={Time.frameCount} " +
                $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                $"camera={(midSessionTargets.GameplayCamera != null)} " +
                $"cameraContainer={(midSessionTargets.CameraContainer != null)} " +
                $"localArms={(midSessionTargets.LocalArms != null)} " +
                $"armsMetarig={(midSessionTargets.ArmsMetarig != null)} " +
                $"rightArmTarget={(midSessionTargets.RightArmTarget != null)} " +
                $"leftArmTarget={(midSessionTargets.LeftArmTarget != null)} " +
                $"rightArmTip={(midSessionTargets.RightArmTip != null)} " +
                $"leftArmTip={(midSessionTargets.LeftArmTip != null)}.");
        }

        private void LogMidSessionSample(string phase)
        {
            if (!midSessionTargets.Armed)
                return;

            ManualLogSource logger = context?.Logger ??
                InteractionAnimationApiRestoreDiagnostics.StaticLogger;
            if (logger == null)
                return;

            try
            {
                logger.LogInfo(
                    "[RestoreSeam.midsession] sample: " +
                    BuildMidSessionSampleLine(
                        midSessionTargets,
                        bodyAnimator,
                        fullBodyLayerIndex,
                        firstPersonLayerIndex,
                        context != null ? context.Handle.ToString() : "<none>",
                        phase,
                        elapsedSeconds));
            }
            catch { }
        }

        private void LogPeriodicMidSessionSample()
        {
            if (!midSessionTargets.Armed || elapsedSeconds < nextMidSessionSampleAtSeconds)
                return;

            nextMidSessionSampleAtSeconds = elapsedSeconds + MidSessionSampleIntervalSeconds;
            LogMidSessionSample("tick");
        }

        /// <summary>
        /// Empty-hands jitter tripwire. The reported jitter starts after the FIRST pickup and
        /// persists with nothing held, so it has to be observable outside a session: this keeps
        /// sampling the exact same line for ten seconds after Stop and then unsubscribes, leaving
        /// no residual per-frame cost.
        /// </summary>
        private static void ArmPostSessionWatcher(
            MidSessionSampleTargets targets,
            Animator animator,
            int fullBodyLayerIndex,
            int firstPersonLayerIndex,
            ManualLogSource logger,
            string handle)
        {
            DisarmPostSessionWatcher();
            if (!targets.Armed || logger == null)
                return;

            postSessionTargets = targets;
            postSessionAnimator = animator;
            postSessionFullBodyLayerIndex = fullBodyLayerIndex;
            postSessionFirstPersonLayerIndex = firstPersonLayerIndex;
            postSessionLogger = logger;
            postSessionHandle = handle ?? "<none>";
            postSessionEndsAtTime = Time.time + PostSessionWatchSeconds;
            postSessionNextSampleAtTime = Time.time;
            try
            {
                Application.onBeforeRender += PostSessionWatcherBeforeRender;
                postSessionWatchSubscribed = true;
            }
            catch
            {
                postSessionWatchSubscribed = false;
            }
        }

        private static void DisarmPostSessionWatcher()
        {
            if (postSessionWatchSubscribed)
            {
                try { Application.onBeforeRender -= PostSessionWatcherBeforeRender; }
                catch { }
                postSessionWatchSubscribed = false;
            }

            postSessionTargets = default;
            postSessionAnimator = null;
            postSessionLogger = null;
            postSessionHandle = "<none>";
            postSessionFullBodyLayerIndex = -1;
            postSessionFirstPersonLayerIndex = -1;
        }

        private static void PostSessionWatcherBeforeRender()
        {
            // The only per-frame cost while armed.
            float now = Time.time;
            if (now < postSessionNextSampleAtTime)
                return;

            if (now > postSessionEndsAtTime || !postSessionTargets.Armed ||
                postSessionTargets.PlayerTransform == null || postSessionLogger == null)
            {
                DisarmPostSessionWatcher();
                return;
            }

            postSessionNextSampleAtTime = now + PostSessionSampleIntervalSeconds;
            try
            {
                postSessionLogger.LogInfo(
                    "[RestoreSeam.postsession] sample: " +
                    BuildMidSessionSampleLine(
                        postSessionTargets,
                        postSessionAnimator,
                        postSessionFullBodyLayerIndex,
                        postSessionFirstPersonLayerIndex,
                        postSessionHandle,
                        "post_session",
                        Mathf.Max(0f, PostSessionWatchSeconds - (postSessionEndsAtTime - now))));
            }
            catch
            {
                DisarmPostSessionWatcher();
            }
        }

        private void LogFrameDiagnostics()
        {
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled ||
                context?.Logger == null ||
                elapsedSeconds < nextDiagnosticsAtSeconds)
                return;

            nextDiagnosticsAtSeconds = elapsedSeconds + 0.25f;
            string fullBodyState = DescribeLayerState(fullBodyLayerIndex);
            string firstPersonState = DescribeLayerState(firstPersonLayerIndex);

            Camera camera = null;
            SkinnedMeshRenderer armsRenderer = null;
            try
            {
                camera = context.Request?.Player != null ? context.Request.Player.gameplayCamera : null;
                armsRenderer = context.Request?.Player != null ? context.Request.Player.thisPlayerModelArms : null;
            }
            catch { }

            string handViewport = "<null>";
            if (rightHandBone != null && camera != null)
            {
                Vector3 viewport = camera.WorldToViewportPoint(rightHandBone.position);
                handViewport = $"({viewport.x:0.##},{viewport.y:0.##},{viewport.z:0.##})";
            }

            context.Logger.LogInfo(
                "[LCInteractionAnimationAPI] live_body.frame: " +
                $"handle={context.Handle} elapsed={elapsedSeconds:0.###} " +
                $"fullBodyLayer={fullBodyLayerIndex} fullBodyWeight={GetLayerWeight(fullBodyLayerIndex):0.###} fullBodyState={fullBodyState} " +
                $"firstPersonArmsLayer={firstPersonLayerIndex} firstPersonArmsWeight={GetLayerWeight(firstPersonLayerIndex):0.###} firstPersonArmsState={firstPersonState} " +
                $"rightTargetLocalPos={DescribeLocalPosition(rightArmIkTarget)} " +
                $"leftTargetLocalPos={DescribeLocalPosition(leftArmIkTarget)} " +
                $"rightShoulderLocalEuler={DescribeLocalEuler(rightShoulderBone)} " +
                $"rightHandLocalEuler={DescribeLocalEuler(rightHandBone)} " +
                $"rightHandViewport={handViewport} " +
                $"armsRendererEnabled={(armsRenderer != null && armsRenderer.enabled)} " +
                $"armsRendererVisible={(armsRenderer != null && armsRenderer.isVisible)}.");

            LogCalibrationSample(camera);
        }

        // Emits paired camera-space / parent-local-space samples for the IK targets.
        // The authoring baker uses these to derive the rigid transform between the
        // gameplay camera and the target parent spaces, so retargeted wrist
        // trajectories can be baked into IK-target curves offline.
        private void LogCalibrationSample(Camera camera)
        {
            if (camera == null || (rightArmIkTarget == null && leftArmIkTarget == null))
                return;

            context.Logger.LogInfo(
                "[LCInteractionAnimationAPI] live_body.calibration: " +
                $"handle={context.Handle} elapsed={elapsedSeconds:0.###} " +
                $"rightTarget={DescribeCalibration(camera, rightArmIkTarget)} " +
                $"leftTarget={DescribeCalibration(camera, leftArmIkTarget)} " +
                $"rightParent={DescribeParentInCameraSpace(camera, rightArmIkTarget)} " +
                $"leftParent={DescribeParentInCameraSpace(camera, leftArmIkTarget)}.");
        }

        private static string DescribeCalibration(Camera camera, Transform target)
        {
            if (target == null)
                return "<null>";

            Vector3 cameraPos = camera.transform.InverseTransformPoint(target.position);
            Vector3 cameraEuler = (Quaternion.Inverse(camera.transform.rotation) * target.rotation).eulerAngles;
            Vector3 localPos = target.localPosition;
            Vector3 localEuler = target.localEulerAngles;
            return $"[camPos=({cameraPos.x:0.####},{cameraPos.y:0.####},{cameraPos.z:0.####}) " +
                   $"camEuler=({cameraEuler.x:0.##},{cameraEuler.y:0.##},{cameraEuler.z:0.##}) " +
                   $"localPos=({localPos.x:0.####},{localPos.y:0.####},{localPos.z:0.####}) " +
                   $"localEuler=({localEuler.x:0.##},{localEuler.y:0.##},{localEuler.z:0.##})]";
        }

        private static string DescribeParentInCameraSpace(Camera camera, Transform target)
        {
            Transform parent = target != null ? target.parent : null;
            if (parent == null)
                return "<null>";

            Vector3 cameraPos = camera.transform.InverseTransformPoint(parent.position);
            Vector3 cameraEuler = (Quaternion.Inverse(camera.transform.rotation) * parent.rotation).eulerAngles;
            Vector3 lossyScale = parent.lossyScale;
            return $"[name='{parent.name}' camPos=({cameraPos.x:0.####},{cameraPos.y:0.####},{cameraPos.z:0.####}) " +
                   $"camEuler=({cameraEuler.x:0.##},{cameraEuler.y:0.##},{cameraEuler.z:0.##}) " +
                   $"lossyScale=({lossyScale.x:0.####},{lossyScale.y:0.####},{lossyScale.z:0.####})]";
        }

        // Coordinator Tick runs in the plugin's LateUpdate. Sampling again from
        // Application.onBeforeRender captures the transform chain after every LateUpdate and
        // any consumer postfixes, which is the pose the player actually sees.
        private void StartTransformChainDiagnostics()
        {
            StopTransformChainDiagnostics();
            if (!InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                return;

            nextTransformChainDiagnosticsAtSeconds = 0f;
            lastTransformChainDiagnosticsFrame = -1;
            try
            {
                Application.onBeforeRender += LogFinalFrameTransformChainDiagnostic;
                transformChainDiagnosticsSubscribed = true;
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.transform_chain_subscribe_failed: " +
                    exception.Message);
            }
        }

        private void StopTransformChainDiagnostics()
        {
            if (!transformChainDiagnosticsSubscribed)
                return;

            try { Application.onBeforeRender -= LogFinalFrameTransformChainDiagnostic; }
            catch { }
            transformChainDiagnosticsSubscribed = false;
        }

        // A consumer-owned camera presentation also owns the rendered local
        // player. Sample after every LateUpdate writer, but emit only the first state and
        // eligibility changes so an intermittent arms/visor leak is diagnosable without the
        // full restore-seam frame logger or per-frame log volume.
        private void StartExternalCameraPresentationDiagnostics()
        {
            StopExternalCameraPresentationDiagnostics();
            if (!LocalCameraOwnedExternally ||
                !InteractionAnimationApiRestoreDiagnostics
                    .ExternalCameraPresentationLoggerEnabled)
            {
                return;
            }

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || !IsLocalPlayer(player))
                return;

            CacheExternalCameraRendererProbes(player);
            lastExternalCameraPresentationFrame = -1;
            lastExternalCameraPresentationSignature = 0;
            hasExternalCameraPresentationSignature = false;
            externalCameraPresentationSampleFailureLogged = false;
            try
            {
                Application.onBeforeRender += LogExternalCameraPresentationState;
                externalCameraPresentationDiagnosticsSubscribed = true;
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] " +
                    "live_body.external_camera_presentation_subscribe_failed: " +
                    $"handle={context.Handle} error='{exception.Message}'.");
                StopExternalCameraPresentationDiagnostics();
            }
        }

        private void StopExternalCameraPresentationDiagnostics()
        {
            if (externalCameraPresentationDiagnosticsSubscribed)
            {
                try
                {
                    Application.onBeforeRender -= LogExternalCameraPresentationState;
                }
                catch { }
            }

            externalCameraPresentationDiagnosticsSubscribed = false;
            externalCameraRendererProbes.Clear();
            lastExternalCameraPresentationFrame = -1;
            lastExternalCameraPresentationSignature = 0;
            hasExternalCameraPresentationSignature = false;
            externalCameraPresentationSampleFailureLogged = false;
        }

        private void CacheExternalCameraRendererProbes(
            GameNetcodeStuff.PlayerControllerB player)
        {
            externalCameraRendererProbes.Clear();
            if (player == null || player.transform == null)
                return;

            var seen = new HashSet<Renderer>();
            Transform playerRoot = player.transform;
            Transform armsRoot = FindChildRecursive(
                playerRoot,
                "ScavengerModelArmsOnly");
            AddExternalCameraRendererSubtree(
                player,
                armsRoot,
                "first_person_arms",
                seen);
            try
            {
                AddExternalCameraRendererProbe(
                    player,
                    player.thisPlayerModelArms,
                    "first_person_arms",
                    seen);
            }
            catch { }

            Transform localVisor = null;
            try { localVisor = player.localVisor; } catch { }
            AddExternalCameraRendererSubtree(
                player,
                localVisor,
                "local_visor",
                seen);

            try
            {
                AddExternalCameraRendererProbe(
                    player,
                    player.thisPlayerModel,
                    "world_body",
                    seen);
                AddExternalCameraRendererProbe(
                    player,
                    player.thisPlayerModelLOD1,
                    "world_body",
                    seen);
                AddExternalCameraRendererProbe(
                    player,
                    player.thisPlayerModelLOD2,
                    "world_body",
                    seen);
            }
            catch { }

            Transform bodyRoot = FindChildRecursive(playerRoot, "ScavengerModel");
            AddExternalCameraRendererSubtree(
                player,
                bodyRoot,
                "world_body",
                seen);
            externalCameraRendererProbes.Sort(CompareExternalCameraRendererProbes);
        }

        private void AddExternalCameraRendererSubtree(
            GameNetcodeStuff.PlayerControllerB player,
            Transform root,
            string role,
            HashSet<Renderer> seen)
        {
            if (root == null)
                return;

            try
            {
                Renderer[] renderers =
                    root.GetComponentsInChildren<Renderer>(includeInactive: true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    AddExternalCameraRendererProbe(
                        player,
                        renderers[i],
                        role,
                        seen);
                }
            }
            catch { }
        }

        private void AddExternalCameraRendererProbe(
            GameNetcodeStuff.PlayerControllerB player,
            Renderer renderer,
            string role,
            HashSet<Renderer> seen)
        {
            if (renderer == null || seen == null || !seen.Add(renderer))
                return;

            string path = GetRelativePath(
                player != null ? player.transform : null,
                renderer.transform);
            externalCameraRendererProbes.Add(
                new ExternalCameraRendererProbe(renderer, role, path));
        }

        private static int CompareExternalCameraRendererProbes(
            ExternalCameraRendererProbe left,
            ExternalCameraRendererProbe right)
        {
            int roleComparison = string.CompareOrdinal(left?.Role, right?.Role);
            return roleComparison != 0
                ? roleComparison
                : string.CompareOrdinal(left?.Path, right?.Path);
        }

        private void LogExternalCameraPresentationState()
        {
            if (!externalCameraPresentationDiagnosticsSubscribed)
                return;

            try
            {
                if (!active || !LocalCameraOwnedExternally ||
                    !InteractionAnimationApiRestoreDiagnostics
                        .ExternalCameraPresentationLoggerEnabled)
                {
                    StopExternalCameraPresentationDiagnostics();
                    return;
                }

                if (Time.frameCount == lastExternalCameraPresentationFrame)
                    return;
                lastExternalCameraPresentationFrame = Time.frameCount;

                GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
                if (player == null)
                    return;

                Camera camera = null;
                try { camera = player.gameplayCamera; } catch { }
                int signature = ComputeExternalCameraPresentationSignature(
                    camera,
                    out int bodyRenderEligible,
                    out int armsRenderEligible,
                    out int visorRenderEligible,
                    out int bodyVisible,
                    out int armsVisible,
                    out int visorVisible,
                    out int rendererReadFailures);
                if (hasExternalCameraPresentationSignature &&
                    signature == lastExternalCameraPresentationSignature)
                {
                    return;
                }

                bool initialSample = !hasExternalCameraPresentationSignature;
                lastExternalCameraPresentationSignature = signature;
                hasExternalCameraPresentationSignature = true;

                int scavengerModelCount = CountNamedTransforms(
                    player.transform,
                    "ScavengerModel");
                int activeScenePlayerCount = CountActiveScenePlayerControllers();
                bool animatorMatchesPlayer = false;
                try
                {
                    animatorMatchesPlayer =
                        ReferenceEquals(player.playerBodyAnimator, bodyAnimator);
                }
                catch { }

                bool invariantPassed =
                    camera != null &&
                    scavengerModelCount == 1 &&
                    animatorMatchesPlayer &&
                    bodyRenderEligible > 0 &&
                    armsRenderEligible == 0 &&
                    visorRenderEligible == 0 &&
                    rendererReadFailures == 0;
                string eventName = invariantPassed
                    ? "live_body.external_camera_presentation_state"
                    : "live_body.external_camera_presentation_invariant_failed";
                string message =
                    "[LCInteractionAnimationAPI] " + eventName + ": " +
                    $"handle={context.Handle} " +
                    $"interaction='{context.Manifest?.interactionId ?? "<none>"}' " +
                    $"frame={Time.frameCount} " +
                    $"sample='{(initialSample ? "initial" : "state_changed")}' " +
                    $"invariantPassed={invariantPassed} " +
                    $"activeScenePlayerCount={activeScenePlayerCount} " +
                    $"scavengerModelCountUnderPlayer={scavengerModelCount} " +
                    $"animatorMatchesPlayer={animatorMatchesPlayer} " +
                    $"camera='{(camera != null ? camera.name : "<null>")}' " +
                    $"cameraCullingMask={(camera != null ? "0x" + camera.cullingMask.ToString("X8") : "<unavailable>")} " +
                    $"bodyRenderEligible={bodyRenderEligible} bodyVisible={bodyVisible} " +
                    $"armsRenderEligible={armsRenderEligible} armsVisible={armsVisible} " +
                    $"visorRenderEligible={visorRenderEligible} visorVisible={visorVisible} " +
                    $"rendererReadFailures={rendererReadFailures} " +
                    $"renderers={DescribeExternalCameraRenderers(player, camera)}.";
                if (invariantPassed)
                {
                    context.Logger?.LogInfo(message);
                }
                else
                {
                    context.Logger?.LogWarning(message);
                }
            }
            catch (Exception exception)
            {
                if (!externalCameraPresentationSampleFailureLogged)
                {
                    externalCameraPresentationSampleFailureLogged = true;
                    context?.Logger?.LogWarning(
                        "[LCInteractionAnimationAPI] " +
                        "live_body.external_camera_presentation_sample_failed: " +
                        $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                        $"error='{exception.Message}'.");
                }
            }
        }

        private int ComputeExternalCameraPresentationSignature(
            Camera camera,
            out int bodyRenderEligible,
            out int armsRenderEligible,
            out int visorRenderEligible,
            out int bodyVisible,
            out int armsVisible,
            out int visorVisible,
            out int rendererReadFailures)
        {
            bodyRenderEligible = 0;
            armsRenderEligible = 0;
            visorRenderEligible = 0;
            bodyVisible = 0;
            armsVisible = 0;
            visorVisible = 0;
            rendererReadFailures = 0;

            unchecked
            {
                int signature = 17;
                signature = signature * 31 + (camera != null ? camera.cullingMask : 0);
                signature = signature * 31 + externalCameraRendererProbes.Count;
                for (int i = 0; i < externalCameraRendererProbes.Count; i++)
                {
                    ExternalCameraRendererProbe probe = externalCameraRendererProbes[i];
                    ExternalCameraRendererState state =
                        CaptureExternalCameraRendererState(probe?.Renderer, camera);
                    signature = signature * 31 + (probe?.InstanceId ?? 0);
                    signature = signature * 31 + state.Signature;
                    if (state.ReadFailed)
                        rendererReadFailures++;

                    if (string.Equals(
                        probe?.Role,
                        "first_person_arms",
                        StringComparison.Ordinal))
                    {
                        if (state.RenderEligible) armsRenderEligible++;
                        if (state.IsVisible) armsVisible++;
                    }
                    else if (string.Equals(
                        probe?.Role,
                        "local_visor",
                        StringComparison.Ordinal))
                    {
                        if (state.RenderEligible) visorRenderEligible++;
                        if (state.IsVisible) visorVisible++;
                    }
                    else
                    {
                        if (state.RenderEligible) bodyRenderEligible++;
                        if (state.IsVisible) bodyVisible++;
                    }
                }

                return signature;
            }
        }

        private static ExternalCameraRendererState
            CaptureExternalCameraRendererState(Renderer renderer, Camera camera)
        {
            var state = new ExternalCameraRendererState();
            if (renderer == null)
                return state;

            try
            {
                state.Present = true;
                state.ActiveInHierarchy = renderer.gameObject.activeInHierarchy;
                state.Enabled = renderer.enabled;
                state.ForceRenderingOff = renderer.forceRenderingOff;
                state.IsVisible = renderer.isVisible;
                state.Layer = renderer.gameObject.layer;
                state.ShadowCastingMode = renderer.shadowCastingMode;
                state.CameraDrawsLayer =
                    camera == null ||
                    (camera.cullingMask & (1 << state.Layer)) != 0;
                state.RenderEligible =
                    state.ActiveInHierarchy &&
                    state.Enabled &&
                    !state.ForceRenderingOff &&
                    state.CameraDrawsLayer &&
                    state.ShadowCastingMode != ShadowCastingMode.ShadowsOnly;
            }
            catch
            {
                state.ReadFailed = true;
            }

            return state;
        }

        private string DescribeExternalCameraRenderers(
            GameNetcodeStuff.PlayerControllerB player,
            Camera camera)
        {
            if (externalCameraRendererProbes.Count == 0)
                return "<none>";

            var description = new StringBuilder(512);
            for (int i = 0; i < externalCameraRendererProbes.Count; i++)
            {
                ExternalCameraRendererProbe probe = externalCameraRendererProbes[i];
                Renderer renderer = probe?.Renderer;
                ExternalCameraRendererState state =
                    CaptureExternalCameraRendererState(renderer, camera);
                if (i > 0)
                    description.Append(" | ");

                description.Append("[role='")
                    .Append(probe?.Role ?? "<null>")
                    .Append("' id=")
                    .Append(probe?.InstanceId ?? 0)
                    .Append(" path='")
                    .Append(SanitizeExternalCameraLogValue(probe?.Path))
                    .Append("' present=")
                    .Append(state.Present)
                    .Append(" active=")
                    .Append(state.ActiveInHierarchy)
                    .Append(" enabled=")
                    .Append(state.Enabled)
                    .Append(" forceOff=")
                    .Append(state.ForceRenderingOff)
                    .Append(" shadow=")
                    .Append(state.ShadowCastingMode)
                    .Append(" isVisible=")
                    .Append(state.IsVisible)
                    .Append(" layer=")
                    .Append(state.Layer)
                    .Append(" cameraDrawsLayer=")
                    .Append(state.CameraDrawsLayer)
                    .Append(" renderEligible=")
                    .Append(state.RenderEligible)
                    .Append(" readFailed=")
                    .Append(state.ReadFailed);

                if (renderer != null)
                {
                    try
                    {
                        Bounds bounds = renderer.bounds;
                        description.Append(" boundsCenter=")
                            .Append(DescribeExternalCameraVector(bounds.center))
                            .Append(" boundsSize=")
                            .Append(DescribeExternalCameraVector(bounds.size));
                        if (renderer is SkinnedMeshRenderer skinned)
                        {
                            description.Append(" rootBone='")
                                .Append(SanitizeExternalCameraLogValue(
                                    GetRelativePath(
                                        player != null ? player.transform : null,
                                        skinned.rootBone)))
                                .Append("'");
                        }
                    }
                    catch { }
                }

                description.Append(']');
            }

            return description.ToString();
        }

        private static int CountNamedTransforms(Transform root, string name)
        {
            if (root == null)
                return 0;

            int count = string.Equals(root.name, name, StringComparison.Ordinal) ? 1 : 0;
            for (int i = 0; i < root.childCount; i++)
                count += CountNamedTransforms(root.GetChild(i), name);
            return count;
        }

        private static int CountActiveScenePlayerControllers()
        {
            int count = 0;
            try
            {
                GameNetcodeStuff.PlayerControllerB[] players =
                    Resources.FindObjectsOfTypeAll<GameNetcodeStuff.PlayerControllerB>();
                for (int i = 0; i < players.Length; i++)
                {
                    GameNetcodeStuff.PlayerControllerB player = players[i];
                    if (player != null && player.gameObject.scene.IsValid())
                        count++;
                }
            }
            catch { }
            return count;
        }

        private static string SanitizeExternalCameraLogValue(string value)
        {
            return string.IsNullOrEmpty(value)
                ? "<empty>"
                : value.Replace('\r', ' ').Replace('\n', ' ').Replace('\'', '"');
        }

        private static string DescribeExternalCameraVector(Vector3 value)
        {
            return $"({value.x:0.###},{value.y:0.###},{value.z:0.###})";
        }

        private sealed class ExternalCameraRendererProbe
        {
            internal ExternalCameraRendererProbe(
                Renderer renderer,
                string role,
                string path)
            {
                Renderer = renderer;
                Role = role;
                Path = path;
                InstanceId = renderer != null ? renderer.GetInstanceID() : 0;
            }

            internal Renderer Renderer { get; }
            internal string Role { get; }
            internal string Path { get; }
            internal int InstanceId { get; }
        }

        private struct ExternalCameraRendererState
        {
            internal bool Present;
            internal bool ActiveInHierarchy;
            internal bool Enabled;
            internal bool ForceRenderingOff;
            internal bool IsVisible;
            internal int Layer;
            internal ShadowCastingMode ShadowCastingMode;
            internal bool CameraDrawsLayer;
            internal bool RenderEligible;
            internal bool ReadFailed;

            internal int Signature
            {
                get
                {
                    unchecked
                    {
                        int signature = Present ? 1 : 0;
                        signature = signature * 31 + (ActiveInHierarchy ? 1 : 0);
                        signature = signature * 31 + (Enabled ? 1 : 0);
                        signature = signature * 31 + (ForceRenderingOff ? 1 : 0);
                        signature = signature * 31 + (IsVisible ? 1 : 0);
                        signature = signature * 31 + Layer;
                        signature = signature * 31 + (int)ShadowCastingMode;
                        signature = signature * 31 + (CameraDrawsLayer ? 1 : 0);
                        signature = signature * 31 + (RenderEligible ? 1 : 0);
                        signature = signature * 31 + (ReadFailed ? 1 : 0);
                        return signature;
                    }
                }
            }
        }

        /// <summary>
        /// Visor parity (2026-07-22): vanilla glues localVisor to
        /// localVisorTargetPoint (a child of the gameplay camera) every owner
        /// LateUpdate — position hard-snap but rotation Lerp at 53 deg/s
        /// (decompiled PlayerControllerB LateUpdate). Fast scripted or
        /// clip-animated camera moves outrun that lerp and the mask edge sweeps
        /// into frame, which is why consumers historically hid the mask during
        /// every custom animation. While a local first-person live-body session is active,
        /// re-glue the visor HARD (position and rotation) from
        /// Application.onBeforeRender — after every LateUpdate writer, i.e. on
        /// the pose that actually renders — so consumers can keep the mask
        /// visible like the vanilla terminal does.
        /// </summary>
        private void StartLocalVisorHardGlue()
        {
            StopLocalVisorHardGlue();
            if (LocalCameraOwnedExternally)
            {
                if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.visor_glue_skipped: " +
                    $"handle={(context != null ? context.Handle.ToString() : "<none>")} " +
                    $"interaction='{context?.Manifest?.interactionId ?? "<none>"}' " +
                    "reason='local_camera_owned_externally' " +
                    "action='leave_visor_to_external_owner'.");
                return;
            }

            if (!InteractionAnimationApiRestoreDiagnostics.HardVisorGlueDuringSessionEnabled)
                return;

            GameNetcodeStuff.PlayerControllerB player = context?.Request?.Player;
            if (player == null || !IsLocalPlayer(player))
                return;

            try
            {
                visorHardGlueVisor = player.localVisor;
                visorHardGlueTarget = player.localVisorTargetPoint;
            }
            catch
            {
                visorHardGlueVisor = null;
                visorHardGlueTarget = null;
            }
            if (visorHardGlueVisor == null || visorHardGlueTarget == null)
                return;

            try
            {
                Application.onBeforeRender += ApplyLocalVisorHardGlue;
                visorHardGlueSubscribed = true;
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.visor_glue_subscribe_failed: " +
                    exception.Message);
            }
        }

        private void StopLocalVisorHardGlue()
        {
            if (visorHardGlueSubscribed)
            {
                try { Application.onBeforeRender -= ApplyLocalVisorHardGlue; }
                catch { }
            }
            visorHardGlueSubscribed = false;
            visorHardGlueVisor = null;
            visorHardGlueTarget = null;
            visorHardGlueAppliedLogged = false;
            visorHardGlueParkedLogged = false;
        }

        private void ApplyLocalVisorHardGlue()
        {
            try
            {
                if (!active || visorHardGlueVisor == null || visorHardGlueTarget == null)
                    return;

                Vector3 targetPosition = visorHardGlueTarget.position;
                float positionDelta =
                    Vector3.Distance(visorHardGlueVisor.position, targetPosition);
                if (!CameraPinReleasePolicy.ShouldGlueVisor(positionDelta))
                {
                    if (!visorHardGlueParkedLogged)
                    {
                        visorHardGlueParkedLogged = true;
                        if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                            "[LCInteractionAnimationAPI] live_body.visor_glue_parked: " +
                            $"handle={context.Handle} positionDelta={positionDelta:0.##}m " +
                            "action='skip_while_parked'.");
                    }
                    return;
                }

                if (!visorHardGlueAppliedLogged)
                {
                    visorHardGlueAppliedLogged = true;
                    if (TelemetryLoggingEnabled) context?.Logger?.LogInfo(
                        "[LCInteractionAnimationAPI] live_body.visor_glue_active: " +
                        $"handle={context.Handle} preGluePositionDelta={positionDelta:0.####}m " +
                        $"preGlueRotationDelta={Quaternion.Angle(visorHardGlueVisor.rotation, visorHardGlueTarget.rotation):0.##}deg.");
                }

                visorHardGlueVisor.SetPositionAndRotation(
                    targetPosition,
                    visorHardGlueTarget.rotation);
            }
            catch { }
        }

        private void LogFinalFrameTransformChainDiagnostic()
        {
            try
            {
                if (!active || context?.Logger == null ||
                    !InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled ||
                    elapsedSeconds < nextTransformChainDiagnosticsAtSeconds ||
                    Time.frameCount == lastTransformChainDiagnosticsFrame)
                    return;

                Camera camera = null;
                try
                {
                    camera = context.Request?.Player != null
                        ? context.Request.Player.gameplayCamera
                        : null;
                }
                catch { }

                if (camera == null || rightArmIkTarget == null || rightHandBone == null)
                    return;

                lastTransformChainDiagnosticsFrame = Time.frameCount;
                nextTransformChainDiagnosticsAtSeconds = elapsedSeconds + 0.25f;

                Transform cameraTransform = camera.transform;
                Transform cameraParent = cameraTransform.parent;
                Rect pixelRect = camera.pixelRect;
                Vector3 targetToHandPosition =
                    rightArmIkTarget.InverseTransformPoint(rightHandBone.position);
                Vector3 targetToHandEuler =
                    (Quaternion.Inverse(rightArmIkTarget.rotation) *
                     rightHandBone.rotation).eulerAngles;
                float targetToHandPositionError =
                    Vector3.Distance(rightArmIkTarget.position, rightHandBone.position);
                float targetToHandRotationError =
                    Quaternion.Angle(rightArmIkTarget.rotation, rightHandBone.rotation);

                context.Logger.LogInfo(
                    "[LCInteractionAnimationAPI] live_body.transform_chain: " +
                    $"handle={context.Handle} phase='before_render' frame={Time.frameCount} " +
                    $"elapsed={elapsedSeconds:0.###} " +
                    $"camera=[name='{camera.name}' parent='{(cameraParent != null ? cameraParent.name : "<null>")}' " +
                    $"fov={camera.fieldOfView:0.####} aspect={camera.aspect:0.######} " +
                    $"pixelWidth={camera.pixelWidth} pixelHeight={camera.pixelHeight} " +
                    $"pixelRect=({pixelRect.x:0.##},{pixelRect.y:0.##},{pixelRect.width:0.##},{pixelRect.height:0.##}) " +
                    $"near={camera.nearClipPlane:0.####}] " +
                    $"rightTarget={DescribeTransformInCamera(camera, rightArmIkTarget)} " +
                    $"rightHand={DescribeTransformInCamera(camera, rightHandBone)} " +
                    $"targetToHand=[position=({targetToHandPosition.x:0.######},{targetToHandPosition.y:0.######},{targetToHandPosition.z:0.######}) " +
                    $"euler=({targetToHandEuler.x:0.####},{targetToHandEuler.y:0.####},{targetToHandEuler.z:0.####}) " +
                    $"positionErrorMeters={targetToHandPositionError:0.######} " +
                    $"rotationErrorDegrees={targetToHandRotationError:0.####}] " +
                    $"prop={DescribePropTransform(camera)} " +
                    $"propBounds={DescribePropBounds(camera)} " +
                    $"propAimAxis={DescribePropAimAxis(camera)}.");
            }
            catch (Exception exception)
            {
                context?.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] live_body.transform_chain_failed: " +
                    exception.Message);
                StopTransformChainDiagnostics();
            }
        }

        private static string DescribeTransformInCamera(Camera camera, Transform transform)
        {
            if (camera == null || transform == null)
                return "<null>";

            Vector3 cameraPosition = camera.transform.InverseTransformPoint(transform.position);
            Vector3 cameraEuler =
                (Quaternion.Inverse(camera.transform.rotation) * transform.rotation).eulerAngles;
            Vector3 localPosition = transform.localPosition;
            Vector3 localEuler = transform.localEulerAngles;
            Vector3 lossyScale = transform.lossyScale;
            return $"[camPos=({cameraPosition.x:0.######},{cameraPosition.y:0.######},{cameraPosition.z:0.######}) " +
                   $"camEuler=({cameraEuler.x:0.####},{cameraEuler.y:0.####},{cameraEuler.z:0.####}) " +
                   $"localPos=({localPosition.x:0.######},{localPosition.y:0.######},{localPosition.z:0.######}) " +
                   $"localEuler=({localEuler.x:0.####},{localEuler.y:0.####},{localEuler.z:0.####}) " +
                   $"lossyScale=({lossyScale.x:0.######},{lossyScale.y:0.######},{lossyScale.z:0.######})]";
        }

        private string DescribePropTransform(Camera camera)
        {
            if (propInstance == null)
                return "<null>";

            Transform prop = propInstance.transform;
            Vector3 cameraPosition = camera.transform.InverseTransformPoint(prop.position);
            Vector3 cameraEuler =
                (Quaternion.Inverse(camera.transform.rotation) * prop.rotation).eulerAngles;
            Vector3 cameraForward =
                camera.transform.InverseTransformDirection(prop.forward).normalized;
            Vector3 localPosition = prop.localPosition;
            Vector3 localEuler = prop.localEulerAngles;
            Vector3 localScale = prop.localScale;
            Vector3 lossyScale = prop.lossyScale;
            return $"[localPos=({localPosition.x:0.######},{localPosition.y:0.######},{localPosition.z:0.######}) " +
                   $"localEuler=({localEuler.x:0.####},{localEuler.y:0.####},{localEuler.z:0.####}) " +
                   $"localScale=({localScale.x:0.######},{localScale.y:0.######},{localScale.z:0.######}) " +
                   $"lossyScale=({lossyScale.x:0.######},{lossyScale.y:0.######},{lossyScale.z:0.######}) " +
                   $"camPos=({cameraPosition.x:0.######},{cameraPosition.y:0.######},{cameraPosition.z:0.######}) " +
                   $"camEuler=({cameraEuler.x:0.####},{cameraEuler.y:0.####},{cameraEuler.z:0.####}) " +
                   $"camForward=({cameraForward.x:0.######},{cameraForward.y:0.######},{cameraForward.z:0.######})]";
        }

        private string DescribePropBounds(Camera camera)
        {
            if (propInstance == null)
                return "<null>";

            bool hasCameraBounds = TryGetRendererBoundsInSpace(
                propInstance, camera.transform, out Bounds cameraBounds);
            bool hasLocalBounds = TryGetRendererBoundsInSpace(
                propInstance, propInstance.transform, out Bounds localBounds);
            return $"[hasCameraBounds={hasCameraBounds} " +
                   $"camMin={DescribeBoundsMin(cameraBounds, hasCameraBounds)} " +
                   $"camMax={DescribeBoundsMax(cameraBounds, hasCameraBounds)} " +
                   $"hasLocalBounds={hasLocalBounds} " +
                   $"localMin={DescribeBoundsMin(localBounds, hasLocalBounds)} " +
                   $"localMax={DescribeBoundsMax(localBounds, hasLocalBounds)}]";
        }

        private string DescribePropAimAxis(Camera camera)
        {
            if (propInstance == null)
                return "<null>";

            bool hasLocalBounds = TryGetRendererBoundsInSpace(
                propInstance, propInstance.transform, out Bounds localBounds);
            float axisLength = hasLocalBounds ? Mathf.Max(0.25f, localBounds.max.z) : 0.5f;
            Vector3 localOrigin = Vector3.zero;
            Vector3 localTip = new Vector3(0f, 0f, axisLength);
            Vector3 worldOrigin = propInstance.transform.TransformPoint(localOrigin);
            Vector3 worldTip = propInstance.transform.TransformPoint(localTip);
            Vector3 cameraOrigin = camera.transform.InverseTransformPoint(worldOrigin);
            Vector3 cameraTip = camera.transform.InverseTransformPoint(worldTip);
            Vector3 viewportOrigin = camera.WorldToViewportPoint(worldOrigin);
            Vector3 viewportTip = camera.WorldToViewportPoint(worldTip);

            int pixelWidth = camera.pixelWidth > 0 ? camera.pixelWidth : Mathf.Max(1, Screen.width);
            int pixelHeight = camera.pixelHeight > 0 ? camera.pixelHeight : Mathf.Max(1, Screen.height);
            Vector2 pixelOrigin = new Vector2(
                viewportOrigin.x * pixelWidth, viewportOrigin.y * pixelHeight);
            Vector2 pixelTip = new Vector2(
                viewportTip.x * pixelWidth, viewportTip.y * pixelHeight);
            Vector2 crosshair = new Vector2(pixelWidth * 0.5f, pixelHeight * 0.5f);
            Vector2 direction = pixelTip - pixelOrigin;
            float denominator = direction.sqrMagnitude;
            float rayParameter = 0f;
            float missPixels = float.MaxValue;
            float missNormalizedHeight = float.MaxValue;
            bool pointsTowardCrosshair = false;
            if (denominator > 1e-8f)
            {
                rayParameter = Vector2.Dot(crosshair - pixelOrigin, direction) / denominator;
                Vector2 closest = pixelOrigin + direction * Mathf.Max(0f, rayParameter);
                missPixels = Vector2.Distance(crosshair, closest);
                missNormalizedHeight = missPixels / pixelHeight;
                pointsTowardCrosshair =
                    rayParameter >= 0f &&
                    viewportOrigin.z > camera.nearClipPlane &&
                    viewportTip.z > camera.nearClipPlane;
            }

            return $"[localOrigin=({localOrigin.x:0.######},{localOrigin.y:0.######},{localOrigin.z:0.######}) " +
                   $"localTip=({localTip.x:0.######},{localTip.y:0.######},{localTip.z:0.######}) " +
                   $"camOrigin=({cameraOrigin.x:0.######},{cameraOrigin.y:0.######},{cameraOrigin.z:0.######}) " +
                   $"camTip=({cameraTip.x:0.######},{cameraTip.y:0.######},{cameraTip.z:0.######}) " +
                   $"viewportOrigin=({viewportOrigin.x:0.######},{viewportOrigin.y:0.######},{viewportOrigin.z:0.######}) " +
                   $"viewportTip=({viewportTip.x:0.######},{viewportTip.y:0.######},{viewportTip.z:0.######}) " +
                   $"closestRayParameter={rayParameter:0.######} missPixels={missPixels:0.###} " +
                   $"missNormalizedHeight={missNormalizedHeight:0.######} " +
                   $"pointsTowardCrosshair={pointsTowardCrosshair}]";
        }

        private static bool TryGetRendererBoundsInSpace(
            GameObject root, Transform space, out Bounds bounds)
        {
            bounds = new Bounds();
            if (root == null || space == null)
                return false;

            bool found = false;
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(false);
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null || !renderer.enabled)
                    continue;

                Vector3 min = renderer.bounds.min;
                Vector3 max = renderer.bounds.max;
                for (int x = 0; x < 2; x++)
                for (int y = 0; y < 2; y++)
                for (int z = 0; z < 2; z++)
                {
                    Vector3 worldCorner = new Vector3(
                        x == 0 ? min.x : max.x,
                        y == 0 ? min.y : max.y,
                        z == 0 ? min.z : max.z);
                    Vector3 point = space.InverseTransformPoint(worldCorner);
                    if (!found)
                    {
                        bounds = new Bounds(point, Vector3.zero);
                        found = true;
                    }
                    else
                    {
                        bounds.Encapsulate(point);
                    }
                }
            }

            return found;
        }

        private static string DescribeBoundsMin(Bounds bounds, bool valid)
        {
            if (!valid)
                return "<null>";
            Vector3 min = bounds.min;
            return $"({min.x:0.######},{min.y:0.######},{min.z:0.######})";
        }

        private static string DescribeBoundsMax(Bounds bounds, bool valid)
        {
            if (!valid)
                return "<null>";
            Vector3 max = bounds.max;
            return $"({max.x:0.######},{max.y:0.######},{max.z:0.######})";
        }

        private string DescribeLayerState(int layerIndex)
        {
            if (bodyAnimator == null || layerIndex < 0 || layerIndex >= bodyAnimator.layerCount)
                return "<invalid_layer>";

            try
            {
                AnimatorStateInfo stateInfo = bodyAnimator.GetCurrentAnimatorStateInfo(layerIndex);
                return $"hash={stateInfo.shortNameHash} normalizedTime={stateInfo.normalizedTime:0.###}";
            }
            catch
            {
                return "<state_unavailable>";
            }
        }

        private float GetLayerWeight(int layerIndex)
        {
            if (bodyAnimator == null || layerIndex < 0 || layerIndex >= bodyAnimator.layerCount)
                return -1f;

            try { return bodyAnimator.GetLayerWeight(layerIndex); } catch { return -1f; }
        }

        private static string DescribeLocalPosition(Transform transform)
        {
            if (transform == null)
                return "<null>";

            Vector3 position = transform.localPosition;
            return $"({position.x:0.###},{position.y:0.###},{position.z:0.###})";
        }

        private static string DescribeLocalEuler(Transform transform)
        {
            if (transform == null)
                return "<null>";

            Vector3 euler = transform.localEulerAngles;
            return $"({euler.x:0.#},{euler.y:0.#},{euler.z:0.#})";
        }

        private static Transform FindChildRecursive(Transform root, string childName)
        {
            if (root == null)
                return null;

            if (string.Equals(root.name, childName, StringComparison.Ordinal))
                return root;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildRecursive(root.GetChild(i), childName);
                if (found != null)
                    return found;
            }

            return null;
        }

        private static Transform ResolvePropAttachBone(
            Transform root,
            InteractionAnimationManifest.PropManifest prop)
        {
            return PropAttachBoneResolver.Resolve(
                root,
                prop,
                (candidate, path) => candidate.Find(path),
                FindChildRecursive);
        }

        private static Transform ResolveBodyPropAttachBone(
            Transform bodyRoot,
            InteractionAnimationManifest.PropManifest prop,
            Transform excludedArmsMetarig,
            Transform excludedLocalArms)
        {
            return PropAttachBoneResolver.Resolve(
                bodyRoot,
                prop,
                (candidate, path) =>
                {
                    Transform found = candidate.Find(path);
                    if (found != null &&
                        ((excludedArmsMetarig != null && found.IsChildOf(excludedArmsMetarig)) ||
                         (excludedLocalArms != null && found.IsChildOf(excludedLocalArms))))
                    {
                        return null;
                    }
                    return found;
                },
                (candidate, childName) => FindChildRecursiveExcluding(
                    candidate,
                    childName,
                    excludedArmsMetarig,
                    excludedLocalArms));
        }

        private static Transform FindChildRecursiveExcluding(
            Transform root,
            string childName,
            Transform excludedA,
            Transform excludedB)
        {
            if (root == null || ReferenceEquals(root, excludedA) || ReferenceEquals(root, excludedB) ||
                string.Equals(root.name, "CameraContainer", StringComparison.Ordinal) ||
                string.Equals(root.name, "ScavengerModelArmsOnly", StringComparison.Ordinal))
            {
                return null;
            }

            if (string.Equals(root.name, childName, StringComparison.Ordinal))
                return root;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildRecursiveExcluding(
                    root.GetChild(i),
                    childName,
                    excludedA,
                    excludedB);
                if (found != null)
                    return found;
            }

            return null;
        }

        private static bool IsRigBuilderComponent(Component component)
        {
            Type type = component != null ? component.GetType() : null;
            if (type == null)
                return false;

            return string.Equals(type.Name, "RigBuilder", StringComparison.Ordinal) ||
                   string.Equals(type.FullName, "UnityEngine.Animations.Rigging.RigBuilder", StringComparison.Ordinal);
        }

        private void SetLayerWeightIfValid(int layerIndex, float weight)
        {
            if (layerIndex < 0 || bodyAnimator == null || layerIndex >= bodyAnimator.layerCount)
                return;

            try { bodyAnimator.SetLayerWeight(layerIndex, Mathf.Clamp01(weight)); } catch { }
        }

        private void SetBoolIfExists(string parameterName, bool value)
        {
            if (string.IsNullOrWhiteSpace(parameterName) || !HasParameter(parameterName, AnimatorControllerParameterType.Bool))
                return;

            try { bodyAnimator.SetBool(parameterName, value); } catch { }
        }

        private void FireTriggerIfExists(string parameterName)
        {
            if (string.IsNullOrWhiteSpace(parameterName) || !HasParameter(parameterName, AnimatorControllerParameterType.Trigger))
                return;

            try
            {
                bodyAnimator.ResetTrigger(parameterName);
                bodyAnimator.SetTrigger(parameterName);
            }
            catch { }
        }

        private void ResetTriggerIfExists(string parameterName)
        {
            if (string.IsNullOrWhiteSpace(parameterName) || !HasParameter(parameterName, AnimatorControllerParameterType.Trigger))
                return;

            try { bodyAnimator.ResetTrigger(parameterName); } catch { }
        }

        // Animator.parameters allocates a fresh managed array on every read, and this
        // lookup runs several times per tick from the locomotion sync plus once per
        // consumer-fired trigger (per shot on automatic weapons). Parameter presence is
        // immutable per controller, so cache it per controller instance.
        private RuntimeAnimatorController parameterCacheController;
        private readonly Dictionary<(string, AnimatorControllerParameterType), bool> parameterPresenceCache =
            new Dictionary<(string, AnimatorControllerParameterType), bool>();

        private bool HasParameter(string parameterName, AnimatorControllerParameterType parameterType)
        {
            if (bodyAnimator == null)
                return false;

            try
            {
                RuntimeAnimatorController controller = bodyAnimator.runtimeAnimatorController;
                if (!ReferenceEquals(controller, parameterCacheController))
                {
                    parameterPresenceCache.Clear();
                    parameterCacheController = controller;
                }

                (string, AnimatorControllerParameterType) key = (parameterName, parameterType);
                if (parameterPresenceCache.TryGetValue(key, out bool cached))
                    return cached;

                bool found = false;
                AnimatorControllerParameter[] parameters = bodyAnimator.parameters;
                for (int i = 0; i < parameters.Length; i++)
                {
                    if (parameters[i].type == parameterType &&
                        string.Equals(parameters[i].name, parameterName, StringComparison.Ordinal))
                    {
                        found = true;
                        break;
                    }
                }

                parameterPresenceCache[key] = found;
                return found;
            }
            catch { }

            return false;
        }

        private static int FindLayerIndex(Animator animator, string layerName)
        {
            if (animator == null || string.IsNullOrWhiteSpace(layerName))
                return -1;

            try
            {
                for (int i = 0; i < animator.layerCount; i++)
                {
                    if (string.Equals(animator.GetLayerName(i), layerName, StringComparison.Ordinal))
                        return i;
                }
            }
            catch { }

            return -1;
        }

        private void DestroyOwnedOverrideController()
        {
            AnimatorOverrideController controller = ownedOverrideController;
            ownedOverrideController = null;
            if (controller != null)
            {
                try { UnityEngine.Object.Destroy(controller); } catch { }
            }
        }

        private void ReleaseBundle(bool retainOwnedBundles = false)
        {
            if (bundle != null && ownsBundle)
            {
                if (retainOwnedBundles)
                {
                    RetainedBundles.Add(bundle);
                    if (!string.IsNullOrWhiteSpace(bundleResolvedPath))
                        RetainedBundlesByPath[bundleResolvedPath] = bundle;
                }
                else
                {
                    bundle.Unload(false);
                }
            }

            bundle = null;
            bundleResolvedPath = null;
            ownsBundle = false;

            if (clipPackBundle != null && ownsClipPackBundle)
            {
                if (retainOwnedBundles)
                {
                    RetainedBundles.Add(clipPackBundle);
                    if (!string.IsNullOrWhiteSpace(clipPackBundleResolvedPath))
                        RetainedBundlesByPath[clipPackBundleResolvedPath] = clipPackBundle;
                }
                else
                {
                    clipPackBundle.Unload(false);
                }
            }

            clipPackBundle = null;
            clipPackBundleResolvedPath = null;
            ownsClipPackBundle = false;
        }

        internal static void ShutdownBundleCache()
        {
            // Plugin teardown must never leave the empty-hands watcher subscribed.
            DisarmPostSessionWatcher();
            foreach (AssetBundle cached in RetainedBundles)
            {
                if (cached == null)
                    continue;

                try { cached.Unload(false); } catch { }
            }

            RetainedBundles.Clear();
            RetainedBundlesByPath.Clear();
        }

        private void CleanupFailedStart()
        {
            StopTransformChainDiagnostics();
            StopExternalCameraPresentationDiagnostics();
            StopLocalVisorHardGlue();
            DestroyProp("failed_start");
            StopLocalCameraRotationStabilizer(restoreSessionEntryRotation: true);
            StopLocalCameraPositionStabilizer(restorePosition: true, deferRelease: false);
            RestoreLiveRigBuilders();
            DestroyOwnedOverrideController();
            ReleaseBundle();
            ExternalPlayerModelBridge.UnregisterSession(this);
            customSuitState = null;
            if (savedCustomSuitCullingMode.HasValue && bodyAnimator != null)
            {
                try { bodyAnimator.cullingMode = savedCustomSuitCullingMode.Value; } catch { }
            }
            savedCustomSuitCullingMode = null;
            bodyAnimator = null;
            appliedController = null;
            snapshot = null;
            rigControlPoseSnapshot = null;
            rigControlRoot = null;
            thirdPersonRigControlPoseSnapshot = null;
            scopedThirdPersonPoseSnapshot = null;
            scopedFirstPersonPoseSnapshot = null;
            ResetCameraDisplacementGuardState();
            context = null;
            active = false;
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

        private sealed class SeamPhaseStopwatch
        {
            private readonly Stopwatch stopwatch = Stopwatch.StartNew();
            private long previousElapsedTicks;

            internal double TotalMilliseconds => stopwatch.Elapsed.TotalMilliseconds;

            internal double LapMilliseconds()
            {
                long elapsedTicks = stopwatch.ElapsedTicks;
                long phaseTicks = elapsedTicks - previousElapsedTicks;
                previousElapsedTicks = elapsedTicks;
                return phaseTicks * 1000d / Stopwatch.Frequency;
            }
        }

        private readonly struct CameraRotationSnapshot
        {
            internal Transform GameplayCameraTransform { get; }
            internal Quaternion GameplayCameraLocalRotation { get; }
            internal bool GameplayCameraCaptured { get; }
            internal Transform CameraContainerTransform { get; }
            internal Quaternion CameraContainerLocalRotation { get; }
            internal bool CameraContainerCaptured { get; }
            internal bool HasAnyRotation => GameplayCameraCaptured || CameraContainerCaptured;

            internal CameraRotationSnapshot(
                Transform gameplayCameraTransform,
                Quaternion gameplayCameraLocalRotation,
                bool gameplayCameraCaptured,
                Transform cameraContainerTransform,
                Quaternion cameraContainerLocalRotation,
                bool cameraContainerCaptured)
            {
                GameplayCameraTransform = gameplayCameraTransform;
                GameplayCameraLocalRotation = gameplayCameraLocalRotation;
                GameplayCameraCaptured = gameplayCameraCaptured;
                CameraContainerTransform = cameraContainerTransform;
                CameraContainerLocalRotation = cameraContainerLocalRotation;
                CameraContainerCaptured = cameraContainerCaptured;
            }
        }

        private readonly struct VisorPoseSnapshot
        {
            internal SeamTransformPose LocalVisor { get; }
            internal SeamTransformPose LocalVisorTargetPoint { get; }
            internal bool HasAnyPose =>
                LocalVisor.Captured || LocalVisorTargetPoint.Captured;
            internal bool HasAnyRestoreEligiblePose =>
                (LocalVisor.Captured && LocalVisor.UnderAnimatorHierarchy) ||
                (LocalVisorTargetPoint.Captured &&
                 LocalVisorTargetPoint.UnderAnimatorHierarchy);

            internal VisorPoseSnapshot(
                SeamTransformPose localVisor,
                SeamTransformPose localVisorTargetPoint)
            {
                LocalVisor = localVisor;
                LocalVisorTargetPoint = localVisorTargetPoint;
            }
        }

        private readonly struct SeamTransformPose
        {
            internal Transform Transform { get; }
            internal Vector3 LocalPosition { get; }
            internal Quaternion LocalRotation { get; }
            internal Vector3 LocalScale { get; }
            internal Vector3 WorldPosition { get; }
            internal Quaternion WorldRotation { get; }
            internal Vector3 WorldScale { get; }
            internal bool UnderAnimatorHierarchy { get; }
            internal bool Captured { get; }

            internal SeamTransformPose(
                Transform transform,
                bool underAnimatorHierarchy)
            {
                Transform = transform;
                LocalPosition = transform.localPosition;
                LocalRotation = transform.localRotation;
                LocalScale = transform.localScale;
                WorldPosition = transform.position;
                WorldRotation = transform.rotation;
                WorldScale = transform.lossyScale;
                UnderAnimatorHierarchy = underAnimatorHierarchy;
                Captured = true;
            }
        }

        private readonly struct RigBuilderState
        {
            private readonly Behaviour behaviour;

            internal RigBuilderState(Behaviour behaviour)
            {
                this.behaviour = behaviour;
            }

            internal void Restore()
            {
                if (behaviour != null)
                    behaviour.enabled = true;
            }
        }

        private sealed class TransformPoseSnapshot
        {
            private readonly TransformPose[] poses;

            internal int Count => poses.Length;

            private TransformPoseSnapshot(TransformPose[] poses)
            {
                this.poses = poses ?? Array.Empty<TransformPose>();
            }

            internal static TransformPoseSnapshot CaptureDescendants(Transform root)
            {
                return Capture(root, includeRoot: false);
            }

            internal static TransformPoseSnapshot CaptureSubtree(Transform root)
            {
                return Capture(root, includeRoot: true);
            }

            internal static TransformPoseSnapshot CaptureDescendantsExceptBranch(
                Transform root,
                Transform excludedDescendant,
                out Transform excludedBranch)
            {
                excludedBranch = ResolveDirectChildBranch(root, excludedDescendant);
                if (root == null)
                    return new TransformPoseSnapshot(Array.Empty<TransformPose>());

                Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
                var captured = new List<TransformPose>(Math.Max(0, transforms.Length - 1));
                for (int i = 0; i < transforms.Length; i++)
                {
                    Transform transform = transforms[i];
                    if (transform == null || transform == root)
                        continue;
                    if (excludedBranch != null &&
                        (transform == excludedBranch || transform.IsChildOf(excludedBranch)))
                    {
                        continue;
                    }
                    captured.Add(new TransformPose(transform));
                }

                return new TransformPoseSnapshot(captured.ToArray());
            }

            private static Transform ResolveDirectChildBranch(
                Transform root,
                Transform descendant)
            {
                if (root == null || descendant == null || descendant == root ||
                    !descendant.IsChildOf(root))
                {
                    return null;
                }

                Transform current = descendant;
                while (current.parent != null && current.parent != root)
                    current = current.parent;
                return current.parent == root ? current : null;
            }

            private static TransformPoseSnapshot Capture(Transform root, bool includeRoot)
            {
                if (root == null)
                    return new TransformPoseSnapshot(Array.Empty<TransformPose>());

                Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
                int capacity = includeRoot ? transforms.Length : Math.Max(0, transforms.Length - 1);
                var captured = new List<TransformPose>(capacity);
                for (int i = 0; i < transforms.Length; i++)
                {
                    Transform transform = transforms[i];
                    if (transform == null || (!includeRoot && transform == root))
                        continue;
                    captured.Add(new TransformPose(transform));
                }

                return new TransformPoseSnapshot(captured.ToArray());
            }

            internal int Restore()
            {
                int restored = 0;
                for (int i = 0; i < poses.Length; i++)
                {
                    if (poses[i].Restore())
                        restored++;
                }
                return restored;
            }

            internal int RestoreExcept(ISet<Transform> excludedTransforms)
            {
                int restored = 0;
                for (int i = 0; i < poses.Length; i++)
                {
                    Transform transform = poses[i].Transform;
                    if (excludedTransforms != null && excludedTransforms.Contains(transform))
                        continue;
                    if (poses[i].Restore())
                        restored++;
                }
                return restored;
            }
        }

        private readonly struct TransformPose
        {
            private readonly Transform transform;
            private readonly Vector3 localPosition;
            private readonly Quaternion localRotation;
            private readonly Vector3 localScale;

            internal Transform Transform => transform;

            internal TransformPose(Transform transform)
            {
                this.transform = transform;
                localPosition = transform.localPosition;
                localRotation = transform.localRotation;
                localScale = transform.localScale;
            }

            internal bool Restore()
            {
                if (transform == null)
                    return false;
                transform.localPosition = localPosition;
                transform.localRotation = localRotation;
                transform.localScale = localScale;
                return true;
            }
        }

        private static bool IsLocalPlayer(GameNetcodeStuff.PlayerControllerB player)
        {
            if (player == null)
                return false;

            try
            {
                GameNetcodeStuff.PlayerControllerB localPlayer =
                    GameNetworkManager.Instance != null
                        ? GameNetworkManager.Instance.localPlayerController
                        : null;
                if (localPlayer == null && StartOfRound.Instance != null)
                    localPlayer = StartOfRound.Instance.localPlayerController;
                return ReferenceEquals(player, localPlayer);
            }
            catch
            {
                return false;
            }
        }
    }

    internal readonly struct AnimatorPlaybackRateMeasurement
    {
        internal AnimatorPlaybackRateMeasurement(
            double wallSeconds,
            double normalizedCyclesAdvanced,
            int completedCycles,
            double clipSecondsAdvanced,
            double effectiveCyclesPerSecond,
            double effectiveClipSecondsPerWallSecond,
            double expectedClipSecondsPerWallSecond,
            double effectiveToExpectedRatio)
        {
            WallSeconds = wallSeconds;
            NormalizedCyclesAdvanced = normalizedCyclesAdvanced;
            CompletedCycles = completedCycles;
            ClipSecondsAdvanced = clipSecondsAdvanced;
            EffectiveCyclesPerSecond = effectiveCyclesPerSecond;
            EffectiveClipSecondsPerWallSecond = effectiveClipSecondsPerWallSecond;
            ExpectedClipSecondsPerWallSecond = expectedClipSecondsPerWallSecond;
            EffectiveToExpectedRatio = effectiveToExpectedRatio;
        }

        internal double WallSeconds { get; }
        internal double NormalizedCyclesAdvanced { get; }
        internal int CompletedCycles { get; }
        internal double ClipSecondsAdvanced { get; }
        internal double EffectiveCyclesPerSecond { get; }
        internal double EffectiveClipSecondsPerWallSecond { get; }
        internal double ExpectedClipSecondsPerWallSecond { get; }
        internal double EffectiveToExpectedRatio { get; }
    }

    internal static class AnimatorPlaybackRateMath
    {
        internal static bool TryMeasure(
            float startNormalizedTime,
            float endNormalizedTime,
            double wallSeconds,
            float stateLengthSeconds,
            float animatorSpeed,
            float stateSpeed,
            float stateSpeedMultiplier,
            out AnimatorPlaybackRateMeasurement measurement)
        {
            measurement = default;
            if (wallSeconds <= 0d || double.IsNaN(wallSeconds) ||
                double.IsInfinity(wallSeconds) ||
                stateLengthSeconds <= 0f || float.IsNaN(stateLengthSeconds) ||
                float.IsInfinity(stateLengthSeconds) ||
                float.IsNaN(startNormalizedTime) || float.IsInfinity(startNormalizedTime) ||
                float.IsNaN(endNormalizedTime) || float.IsInfinity(endNormalizedTime))
            {
                return false;
            }

            double normalizedCyclesAdvanced =
                (double)endNormalizedTime - startNormalizedTime;
            if (normalizedCyclesAdvanced < 0d)
                return false;

            int completedCycles = Math.Max(
                0,
                (int)Math.Floor(endNormalizedTime) -
                (int)Math.Floor(startNormalizedTime));
            double clipSecondsAdvanced =
                normalizedCyclesAdvanced * stateLengthSeconds;
            double effectiveCyclesPerSecond =
                normalizedCyclesAdvanced / wallSeconds;
            double effectiveClipSecondsPerWallSecond =
                clipSecondsAdvanced / wallSeconds;
            double expectedClipSecondsPerWallSecond =
                (double)animatorSpeed * stateSpeed * stateSpeedMultiplier;
            double effectiveToExpectedRatio =
                Math.Abs(expectedClipSecondsPerWallSecond) > 0.000001d
                    ? effectiveClipSecondsPerWallSecond /
                        expectedClipSecondsPerWallSecond
                    : 0d;

            measurement = new AnimatorPlaybackRateMeasurement(
                wallSeconds,
                normalizedCyclesAdvanced,
                completedCycles,
                clipSecondsAdvanced,
                effectiveCyclesPerSecond,
                effectiveClipSecondsPerWallSecond,
                expectedClipSecondsPerWallSecond,
                effectiveToExpectedRatio);
            return true;
        }
    }

    // Runs after vanilla player/camera LateUpdate so an opt-in interaction controller cannot
    // visibly drag the viewpoint through an animated parent. Rotation is intentionally untouched:
    // the player retains normal mouse look while only the camera position is stabilized.
    [DefaultExecutionOrder(32000)]
    internal sealed class LocalCameraPositionStabilizer : MonoBehaviour
    {
        private Transform playerRoot;
        private Transform cameraTransform;
        private Vector3 playerLocalPosition;
        private int releaseLateUpdates = -1;
        // Stance-relative pin. An absolute pin holds the height the baseline happened to carry,
        // so a crouch or stand during the session leaves the viewpoint at the previous stance's
        // height until the stance guard stops the session. Storing the baseline as an offset
        // from the stance rest height in force at capture time preserves whatever displacement
        // the authored clip wanted while letting the pin follow crouch/stand transitions.
        private GameNetcodeStuff.PlayerControllerB stancePlayer;
        private float stanceRelativeHeightOffset;
        private float crouchRestHeight;
        private float standRestHeight;
        private bool stanceRelative;
        // Container-level holding. A world-space write on the gameplay camera bakes the difference
        // between the pin target and the vanilla-authored container pose into the camera's own
        // localPosition, and nothing in vanilla ever rewrites that transform — the permanent
        // "camera below the floor" offset. Translating the container achieves the same held
        // viewpoint while leaving gameplayCamera.localPosition pristine, and vanilla re-authors the
        // container from its clips on the next frame, so the write is transient by construction.
        private Transform cameraContainer;
        // Set while another mod owns gameplayCamera.localPosition (ExternalCameraLocalOwner). The
        // pin then holds the point the camera occupies at this pristine local position, so the
        // other mod's offset is neither measured nor overwritten.
        private Vector3? externallyOwnedCameraPristineLocal;
        private Action releaseCallback;
        private Transform followedVisor;
        private Transform followedVisorTarget;
        private ManualLogSource followLogger;
        private string followHandle;
        private bool followParkedLogged;
        private int followEpoch;
        // #660: Bumped by RelinquishVisorFollows; a follow armed under an older epoch stops
        // writing the visor. Static because the superseding session runs on another presenter.
        private static int visorFollowEpoch;

        internal static LocalCameraPositionStabilizer GetOrCreate(GameObject host)
        {
            if (host == null)
                return null;
            LocalCameraPositionStabilizer[] existing =
                host.GetComponents<LocalCameraPositionStabilizer>();
            LocalCameraPositionStabilizer reusable = null;
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] == null)
                    continue;
                if (reusable == null)
                {
                    reusable = existing[i];
                }
                else
                {
                    existing[i].CancelImmediately();
                }
            }
            if (reusable == null)
                reusable = host.AddComponent<LocalCameraPositionStabilizer>();
            reusable.enabled = true;
            return reusable;
        }

        internal static void CancelExistingPins(Camera camera)
        {
            if (camera == null)
                return;
            LocalCameraPositionStabilizer[] existing =
                camera.gameObject.GetComponents<LocalCameraPositionStabilizer>();
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] != null)
                    existing[i].CancelImmediately();
            }
        }

        internal void CancelImmediately()
        {
            releaseCallback = null;
            releaseLateUpdates = -1;
            ClearVisorFollow();
            enabled = false;
        }

        internal void Initialize(
            Transform playerRoot,
            Transform cameraTransform,
            Vector3 playerLocalPosition,
            Vector3? externallyOwnedCameraPristineLocal)
        {
            this.playerRoot = playerRoot;
            this.cameraTransform = cameraTransform;
            this.playerLocalPosition = playerLocalPosition;
            this.externallyOwnedCameraPristineLocal = externallyOwnedCameraPristineLocal;
            stanceRelative = false;
            stancePlayer = null;
            cameraContainer = null;
            releaseCallback = null;
            releaseLateUpdates = -1;
            ClearVisorFollow();
            ApplyNow();
        }

        /// <summary>
        /// Holds the pin pose by translating <paramref name="container"/> instead of writing the
        /// camera's world position. Must be called before the first post-teardown ApplyNow.
        /// </summary>
        internal void HoldAtContainerLevel(Transform container)
        {
            cameraContainer = CameraPinReleasePolicy.CanCorrectAtContainerLevel(
                hasContainer: container != null,
                containerIsCamera: ReferenceEquals(container, cameraTransform),
                cameraIsChildOfContainer:
                    container != null && cameraTransform != null &&
                    cameraTransform.IsChildOf(container))
                ? container
                : null;
        }

        internal bool HoldsAtContainerLevel => cameraContainer != null;

        /// <summary>
        /// Invoked once, on the LateUpdate that ends the deferred-release window, before the
        /// component is destroyed. The presenter uses it to wipe any camera-local residue the
        /// window could have left and to re-run the teardown tripwire over that window.
        /// </summary>
        internal void SetReleaseCallback(Action callback)
        {
            releaseCallback = callback;
        }

        internal void FollowVisorAfterCameraWrites(
            Transform visor,
            Transform visorTarget,
            ManualLogSource seamLogger,
            string handle)
        {
            followedVisor = visor;
            followedVisorTarget = visorTarget;
            followLogger = seamLogger;
            followHandle = handle;
            followParkedLogged = false;
            followEpoch = visorFollowEpoch;
        }

        /// <summary>
        /// #660: Ends every armed visor follow at its next glue; the pins keep holding the camera.
        /// </summary>
        internal static void RelinquishVisorFollows()
        {
            unchecked { visorFollowEpoch++; }
        }

        private void ClearVisorFollow()
        {
            followedVisor = null;
            followedVisorTarget = null;
            followLogger = null;
            followHandle = null;
            followParkedLogged = false;
        }

        internal void InitializeStanceRelative(
            Transform playerRoot,
            Transform cameraTransform,
            Vector3 playerLocalPosition,
            GameNetcodeStuff.PlayerControllerB player,
            bool crouchingAtCapture,
            float crouchRestHeight,
            float standRestHeight)
        {
            this.playerRoot = playerRoot;
            this.cameraTransform = cameraTransform;
            this.playerLocalPosition = playerLocalPosition;
            this.stancePlayer = player;
            this.crouchRestHeight = crouchRestHeight;
            this.standRestHeight = standRestHeight;
            stanceRelativeHeightOffset = playerLocalPosition.y -
                (crouchingAtCapture ? crouchRestHeight : standRestHeight);
            stanceRelative = player != null;
            cameraContainer = null;
            externallyOwnedCameraPristineLocal = null;
            releaseCallback = null;
            releaseLateUpdates = -1;
            ClearVisorFollow();
            ApplyNow();
        }

        internal float StanceRelativeHeightOffset => stanceRelativeHeightOffset;

        private Vector3 ResolveTargetPlayerLocalPosition()
        {
            if (!stanceRelative || stancePlayer == null)
                return playerLocalPosition;

            bool crouching;
            try { crouching = stancePlayer.isCrouching; }
            catch { return playerLocalPosition; }

            float restHeight = crouching ? crouchRestHeight : standRestHeight;
            return new Vector3(
                playerLocalPosition.x,
                restHeight + stanceRelativeHeightOffset,
                playerLocalPosition.z);
        }

        internal void ReleaseAfterLateUpdates(int lateUpdates)
        {
            releaseLateUpdates =
                CameraPinReleasePolicy.ResolveScheduledLateUpdates(lateUpdates);
        }

        /// <summary>
        /// Re-reads the stored player-local target from the camera's CURRENT world position.
        /// The restore-scoped pin memorizes the stop-entry pose, which is contaminated by the
        /// authored clip's final frame; after the camera-chain snap-to-rest heals the chain,
        /// retargeting makes every later ApplyNow (including the deferred-release LateUpdates)
        /// hold the healed pose instead of re-applying the contaminated one.
        /// </summary>
        internal void RetargetToCurrentPosition()
        {
            if (playerRoot == null || cameraTransform == null)
                return;
            playerLocalPosition = playerRoot.InverseTransformPoint(MeasuredWorldPosition());
            if (!stanceRelative || stancePlayer == null)
                return;
            bool crouching;
            try { crouching = stancePlayer.isCrouching; }
            catch { return; }
            stanceRelativeHeightOffset = playerLocalPosition.y -
                (crouching ? crouchRestHeight : standRestHeight);
        }

        /// <summary>
        /// The world position the pin holds: the camera, or, while another mod owns the camera's
        /// local position, the point the camera occupies at its pristine local position.
        /// </summary>
        private Vector3 MeasuredWorldPosition()
        {
            if (externallyOwnedCameraPristineLocal.HasValue)
            {
                Transform cameraParent = cameraTransform.parent;
                if (cameraParent != null)
                    return cameraParent.TransformPoint(externallyOwnedCameraPristineLocal.Value);
            }

            return cameraTransform.position;
        }

        internal void ApplyNow()
        {
            if (playerRoot == null || cameraTransform == null)
                return;

            Vector3 targetWorld = playerRoot.TransformPoint(ResolveTargetPlayerLocalPosition());
            if (cameraContainer != null)
            {
                // Same correction target as every other stop-time camera repair: move the parent
                // vanilla authors, never the child whose local position vanilla never rewrites.
                cameraContainer.position += targetWorld - MeasuredWorldPosition();
                return;
            }

            // Another mod owns the camera's local position: a world-space write would replace it.
            if (externallyOwnedCameraPristineLocal.HasValue)
                return;

            cameraTransform.position = targetWorld;
        }

        private void GlueFollowedVisor(string step)
        {
            try
            {
                if (followedVisor == null || followedVisorTarget == null)
                    return;

                if (followEpoch != visorFollowEpoch ||
                    !InteractionAnimationApiRestoreDiagnostics.RestoreVisorPoseEnabled)
                {
                    ClearVisorFollow();
                    return;
                }

                Vector3 targetPosition = followedVisorTarget.position;
                float distance = Vector3.Distance(followedVisor.position, targetPosition);
                if (!CameraPinReleasePolicy.ShouldGlueVisor(distance))
                {
                    if (!followParkedLogged && followLogger != null &&
                        InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                    {
                        followParkedLogged = true;
                        followLogger.LogInfo(
                            "[RestoreSeam.visor] follow_skipped: " +
                            $"frame={Time.frameCount} handle={followHandle} step='{step}' " +
                            $"reason='parked' distance={distance:0.####}m.");
                    }
                    return;
                }

                followedVisor.position = targetPosition;
                if (followLogger != null &&
                    InteractionAnimationApiRestoreDiagnostics.RestoreSeamFrameLoggerEnabled)
                {
                    followLogger.LogInfo(
                        "[RestoreSeam.visor] follow: " +
                        $"frame={Time.frameCount} handle={followHandle} step='{step}' " +
                        $"correction={distance:0.####}m.");
                }
            }
            catch { }
        }

        private void LateUpdate()
        {
            CameraPinReleaseStep release = CameraPinReleasePolicy.AdvanceRelease(releaseLateUpdates);
            releaseLateUpdates = release.RemainingLateUpdates;
            IReadOnlyList<CameraPinLateUpdateStep> steps =
                CameraPinReleasePolicy.LateUpdateSteps(release.ReleaseNow);
            for (int i = 0; i < steps.Count; i++)
            {
                switch (steps[i])
                {
                    case CameraPinLateUpdateStep.HoldViewpoint:
                        ApplyNow();
                        break;
                    case CameraPinLateUpdateStep.RunReleaseCallback:
                    {
                        Action callback = releaseCallback;
                        releaseCallback = null;
                        enabled = false;
                        try { callback?.Invoke(); }
                        catch { }
                        break;
                    }
                    case CameraPinLateUpdateStep.GlueVisorToCamera:
                        GlueFollowedVisor(release.ReleaseNow ? "pin_release" : "pin_hold");
                        break;
                    case CameraPinLateUpdateStep.DestroyPin:
                        ClearVisorFollow();
                        releaseCallback = null;
                        releaseLateUpdates = -1;
                        enabled = false;
                        break;
                }
            }
        }
    }

    // Consumer camera effects can run after PlayerControllerB has written the current pitch.
    // Anchor local Y/Z after ordinary LateUpdates and again before render, always from the
    // immutable session-entry values so no previous frame's output can become the next input.
    [DefaultExecutionOrder(32000)]
    internal sealed class LocalCameraRotationStabilizer : MonoBehaviour
    {
        private Transform cameraTransform;
        private float sessionEntryLocalYaw;
        private float sessionEntryLocalRoll;
        private bool beforeRenderSubscribed;

        internal void Initialize(
            Transform cameraTransform,
            float sessionEntryLocalYaw,
            float sessionEntryLocalRoll)
        {
            UnsubscribeBeforeRender();
            this.cameraTransform = cameraTransform;
            this.sessionEntryLocalYaw = sessionEntryLocalYaw;
            this.sessionEntryLocalRoll = sessionEntryLocalRoll;
            enabled = true;
            Application.onBeforeRender += ApplyNow;
            beforeRenderSubscribed = true;
            ApplyNow();
        }

        internal void Deactivate()
        {
            UnsubscribeBeforeRender();
            cameraTransform = null;
            enabled = false;
        }

        internal void ApplyNow()
        {
            if (cameraTransform == null)
                return;

            Vector3 currentLocalEuler = cameraTransform.localEulerAngles;
            cameraTransform.localRotation = Quaternion.Euler(
                currentLocalEuler.x,
                sessionEntryLocalYaw,
                sessionEntryLocalRoll);
        }

        private void LateUpdate()
        {
            ApplyNow();
        }

        private void OnDisable()
        {
            UnsubscribeBeforeRender();
        }

        private void OnDestroy()
        {
            UnsubscribeBeforeRender();
        }

        private void UnsubscribeBeforeRender()
        {
            if (!beforeRenderSubscribed)
                return;

            try { Application.onBeforeRender -= ApplyNow; } catch { }
            beforeRenderSubscribed = false;
        }
    }
}
