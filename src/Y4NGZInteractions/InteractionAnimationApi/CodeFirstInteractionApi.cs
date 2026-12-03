using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZInteractions.InteractionAnimationApi
{
    /// <summary>
    /// Built-in Lethal Company body masks for <see cref="InteractionAnimationPresentationKind.PlayableOverlay"/>.
    /// </summary>
    public enum InteractionBodyMask
    {
        /// <summary>No AvatarMask: every curve authored in the clip drives its target transform.</summary>
        None = 0,

        /// <summary>Upper body from <c>spine/spine.001</c> upward (preserves vanilla leg locomotion).</summary>
        UpperBody = 1,

        /// <summary>Full third-person skeleton under <c>spine</c>.</summary>
        FullBody = 2,

        /// <summary>First-person arms subtree under <c>ScavengerModelArmsOnly/metarig</c>.</summary>
        FirstPersonArms = 3,

        /// <summary>Both <see cref="UpperBody"/> and <see cref="FirstPersonArms"/>.</summary>
        UpperBodyAndFirstPersonArms = 4,

        /// <summary>Right shoulder and arm on both body and first-person arms rigs.</summary>
        RightArmOnly = 5,

        /// <summary>Left shoulder and arm on both body and first-person arms rigs.</summary>
        LeftArmOnly = 6
    }

    /// <summary>
    /// Code-first options for playing one or more <see cref="AnimationClip"/>s on a player via
    /// <see cref="InteractionAnimationPresentationKind.PlayableOverlay"/> without a JSON manifest
    /// or a 6-layer shell AnimatorController.
    /// </summary>
    public sealed class PlayClipOptions
    {
        /// <summary>Gets or sets the primary animation clip.</summary>
        public AnimationClip Clip { get; set; }

        /// <summary>
        /// Gets or sets an optional additional clip targeting <c>ScavengerModelArmsOnly/metarig</c>
        /// for first-person arms.
        /// </summary>
        public AnimationClip FirstPersonArmsClip { get; set; }

        /// <summary>
        /// Gets or sets optional multi-clip inputs for mixer overlays. When populated, takes
        /// precedence over <see cref="Clip"/>.
        /// </summary>
        public AnimationClip[] Clips { get; set; }

        /// <summary>Gets or sets the body mask applied to the overlay.</summary>
        public InteractionBodyMask Mask { get; set; } = InteractionBodyMask.None;

        /// <summary>
        /// Gets or sets optional custom bone paths (relative to <c>playerBodyAnimator.transform</c>)
        /// to include in the overlay mask and restore on stop.
        /// </summary>
        public string[] CustomBonePaths { get; set; }

        /// <summary>Gets or sets whether the clip loops until explicitly stopped or exited.</summary>
        public bool Loop { get; set; }

        /// <summary>
        /// Gets or sets an explicit duration in seconds. Zero uses the clip length when
        /// <see cref="Loop"/> is false, or runs indefinitely when <see cref="Loop"/> is true.
        /// </summary>
        public float DurationSeconds { get; set; }

        /// <summary>Gets or sets the blend-in duration in seconds.</summary>
        public float FadeInSeconds { get; set; } = 0.12f;

        /// <summary>Gets or sets the blend-out duration in seconds.</summary>
        public float FadeOutSeconds { get; set; } = 0.15f;

        /// <summary>Gets or sets the playback speed multiplier.</summary>
        public float PlaybackSpeed { get; set; } = 1f;

        /// <summary>
        /// When true, smoothly dampens vanilla Animation Rigging <c>Rig.weight</c> while the
        /// overlay is active (useful for full-body carry/grab poses).
        /// </summary>
        public bool DampenAnimationRigging { get; set; }

        /// <summary>
        /// Gets or sets whether the overlay yields automatically when vanilla enters a special
        /// animation. Defaults to true.
        /// </summary>
        public bool StopOnVanillaSpecialAnimation { get; set; } = true;

        /// <summary>Gets or sets the session priority tier.</summary>
        public InteractionAnimationPriority Priority { get; set; } =
            InteractionAnimationPriority.AbilityAction;

        /// <summary>Gets or sets the conflict policy when starting the overlay.</summary>
        public InteractionAnimationConflictPolicy ConflictPolicy { get; set; } =
            InteractionAnimationConflictPolicy.PreemptByPriority;

        /// <summary>
        /// When true, preempting this overlay suspends and auto-resumes it after
        /// <see cref="ResumeSettleSeconds"/>.
        /// </summary>
        public bool SuspendWhenPreempted { get; set; }

        /// <summary>Seconds to wait after a blocker clears before resuming.</summary>
        public float ResumeSettleSeconds { get; set; } = 0.25f;

        /// <summary>Optional in-memory prop prefab attached during the overlay.</summary>
        public GameObject PropPrefab { get; set; }

        /// <summary>Bone path (or leaf bone name such as <c>hand.R</c>) where <see cref="PropPrefab"/> attaches.</summary>
        public string PropAttachBonePath { get; set; } = string.Empty;

        /// <summary>Local position offset of <see cref="PropPrefab"/> relative to the attach bone.</summary>
        public Vector3 PropLocalPosition { get; set; }

        /// <summary>Local Euler rotation of <see cref="PropPrefab"/> relative to the attach bone.</summary>
        public Vector3 PropLocalEuler { get; set; }

        /// <summary>Local scale of <see cref="PropPrefab"/> relative to the attach bone.</summary>
        public Vector3 PropLocalScale { get; set; } = new Vector3 { x = 1f, y = 1f, z = 1f };

        /// <summary>When true, spawns a visual body-side prop copy for mirrors, bodycams, and third-person cameras.</summary>
        public bool PropLocalBodyCopy { get; set; }

        /// <summary>
        /// Optional time in seconds (in clip elapsed time) when <see cref="PropPrefab"/> is released
        /// and destroyed early (for example, the frame a thrown object leaves the hand). Zero keeps
        /// the prop attached until the overlay stops.
        /// </summary>
        public float PropReleaseSeconds { get; set; }

        /// <summary>
        /// Optional per-clip initial layer weights (0..1) aligned with <see cref="Clips"/>.
        /// Layers beyond this array default to 1.0.
        /// </summary>
        public float[] InitialLayerWeights { get; set; }

        /// <summary>
        /// Optional per-clip additive flags aligned with <see cref="Clips"/>.
        /// Layers beyond this array default to false (override).
        /// </summary>
        public bool[] LayerAdditive { get; set; }

        /// <summary>
        /// Optional vanilla-style special station configuration (anchor lerp, pitch leveling,
        /// selective cameraLookRig dampening, arms metarig alignment, held-item hiding, and
        /// dedicated exit clip) for <see cref="AnimationClip"/>s that keyframe
        /// <c>CameraContainer</c>, <c>ScavengerModelArmsOnly</c>, and the body rig together.
        /// </summary>
        public SpecialStationOptions SpecialStation { get; set; }

        internal RuntimeOverlayPayload ToPayload()
        {
            AnimationClip[] resolvedClips = Clips != null && Clips.Length > 0
                ? (AnimationClip[])Clips.Clone()
                : (!ReferenceEquals(Clip, null) ? new[] { Clip } : Array.Empty<AnimationClip>());

            return new RuntimeOverlayPayload(
                resolvedClips,
                FirstPersonArmsClip,
                Mask,
                CustomBonePaths != null ? (string[])CustomBonePaths.Clone() : Array.Empty<string>(),
                Loop,
                DurationSeconds,
                FadeInSeconds,
                FadeOutSeconds,
                PlaybackSpeed,
                DampenAnimationRigging,
                StopOnVanillaSpecialAnimation,
                PropPrefab,
                PropAttachBonePath,
                PropLocalPosition,
                PropLocalEuler,
                PropLocalScale,
                PropLocalBodyCopy,
                PropReleaseSeconds,
                InitialLayerWeights != null ? (float[])InitialLayerWeights.Clone() : Array.Empty<float>(),
                LayerAdditive != null ? (bool[])LayerAdditive.Clone() : Array.Empty<bool>(),
                SpecialStation?.ToConfig());
        }
    }

    /// <summary>
    /// Vanilla-faithful station behavior options for <see cref="PlayClipOptions.SpecialStation"/>.
    /// Mirrors <c>InteractTrigger.specialInteractAnimation</c> + <c>PlayerControllerB</c> without
    /// replacing <c>runtimeAnimatorController</c> or detaching <c>gameplayCamera</c>.
    /// </summary>
    public sealed class SpecialStationOptions
    {
        /// <summary>Optional station anchor transform the player root lerps toward.</summary>
        public Transform AnchorTransform { get; set; }

        /// <summary>Exponential lerp rate for root anchor convergence (vanilla InteractTrigger = 20).</summary>
        public float AnchorLerpRate { get; set; } = Presenters.SpecialStationMath.DefaultAnchorLerpRate;

        /// <summary>When true, lerps player position toward <see cref="AnchorTransform"/>.</summary>
        public bool LockAnchorPosition { get; set; } = true;

        /// <summary>When true, lerps player rotation toward <see cref="AnchorTransform"/>.</summary>
        public bool LockAnchorRotation { get; set; } = true;

        /// <summary>When true, decays <c>PlayerControllerB.cameraUp</c> toward <see cref="TargetCameraPitch"/>.</summary>
        public bool LevelCameraPitch { get; set; } = true;

        /// <summary>Exponential decay rate for <c>cameraUp</c> (vanilla PlayerControllerB = 5).</summary>
        public float CameraPitchLerpRate { get; set; } = Presenters.SpecialStationMath.DefaultCameraPitchLerpRate;

        /// <summary>Target <c>cameraUp</c> pitch in degrees while stationed (vanilla = 0).</summary>
        public float TargetCameraPitch { get; set; }

        /// <summary>
        /// When true, smoothly fades <c>cameraLookRig1</c> and <c>cameraLookRig2</c> to 0 while
        /// leaving arm/leg IK rigs active so clip-authored IK targets drive the limbs.
        /// </summary>
        public bool DampenCameraLookRigs { get; set; } = true;

        /// <summary>Fade rate for <c>cameraLookRig1/2</c> (vanilla PlayerControllerB = 25).</summary>
        public float CameraLookRigFadeRate { get; set; } = Presenters.SpecialStationMath.DefaultCameraLookRigFadeRate;

        /// <summary>
        /// When true, aligns <c>playerModelArmsMetarig</c> to body space (-90, 0, 0) and pauses
        /// <c>localArmsMatchCamera</c> during the session (matching vanilla special animations).
        /// </summary>
        public bool AlignArmsMetarigToBody { get; set; } = true;

        /// <summary>When true, uncrouches the local player on station entry.</summary>
        public bool UncrouchPlayer { get; set; } = true;

        /// <summary>When true, hides held item meshes while stationed and restores them on stop.</summary>
        public bool HideHeldItem { get; set; } = true;

        /// <summary>Optional authored exit clip played cleanly on <c>TryBeginExit</c>.</summary>
        public AnimationClip ExitClip { get; set; }

        /// <summary>Crossfade time from active station layers into <see cref="ExitClip"/>.</summary>
        public float ExitBlendInSeconds { get; set; } = Presenters.SpecialStationMath.DefaultExitBlendInSeconds;

        /// <summary>Final blend-out time back to vanilla standing idle at the end of <see cref="ExitClip"/>.</summary>
        public float ExitFadeOutSeconds { get; set; } = Presenters.SpecialStationMath.DefaultExitFadeOutSeconds;

        internal RuntimeSpecialStationConfig ToConfig()
        {
            return new RuntimeSpecialStationConfig(
                AnchorTransform,
                AnchorLerpRate,
                LockAnchorPosition,
                LockAnchorRotation,
                LevelCameraPitch,
                CameraPitchLerpRate,
                TargetCameraPitch,
                DampenCameraLookRigs,
                CameraLookRigFadeRate,
                AlignArmsMetarigToBody,
                UncrouchPlayer,
                HideHeldItem,
                ExitClip,
                ExitBlendInSeconds,
                ExitFadeOutSeconds);
        }
    }

    internal sealed class RuntimeSpecialStationConfig
    {
        internal RuntimeSpecialStationConfig(
            Transform anchorTransform,
            float anchorLerpRate,
            bool lockAnchorPosition,
            bool lockAnchorRotation,
            bool levelCameraPitch,
            float cameraPitchLerpRate,
            float targetCameraPitch,
            bool dampenCameraLookRigs,
            float cameraLookRigFadeRate,
            bool alignArmsMetarigToBody,
            bool uncrouchPlayer,
            bool hideHeldItem,
            AnimationClip exitClip,
            float exitBlendInSeconds,
            float exitFadeOutSeconds)
        {
            AnchorTransform = anchorTransform;
            AnchorLerpRate = Math.Max(0f, anchorLerpRate);
            LockAnchorPosition = lockAnchorPosition;
            LockAnchorRotation = lockAnchorRotation;
            LevelCameraPitch = levelCameraPitch;
            CameraPitchLerpRate = Math.Max(0f, cameraPitchLerpRate);
            TargetCameraPitch = targetCameraPitch;
            DampenCameraLookRigs = dampenCameraLookRigs;
            CameraLookRigFadeRate = Math.Max(0f, cameraLookRigFadeRate);
            AlignArmsMetarigToBody = alignArmsMetarigToBody;
            UncrouchPlayer = uncrouchPlayer;
            HideHeldItem = hideHeldItem;
            ExitClip = exitClip;
            ExitBlendInSeconds = Math.Max(0f, exitBlendInSeconds);
            ExitFadeOutSeconds = Math.Max(0f, exitFadeOutSeconds);
        }

        internal Transform AnchorTransform { get; }
        internal float AnchorLerpRate { get; }
        internal bool LockAnchorPosition { get; }
        internal bool LockAnchorRotation { get; }
        internal bool LevelCameraPitch { get; }
        internal float CameraPitchLerpRate { get; }
        internal float TargetCameraPitch { get; }
        internal bool DampenCameraLookRigs { get; }
        internal float CameraLookRigFadeRate { get; }
        internal bool AlignArmsMetarigToBody { get; }
        internal bool UncrouchPlayer { get; }
        internal bool HideHeldItem { get; }
        internal AnimationClip ExitClip { get; }
        internal float ExitBlendInSeconds { get; }
        internal float ExitFadeOutSeconds { get; }
    }

    /// <summary>Code-first registration definition for an in-memory interaction pack.</summary>
    public sealed class RuntimeInteractionPackDefinition
    {
        internal RuntimeInteractionPackDefinition(
            string packId,
            string version,
            RuntimeInteractionEntry[] entries)
        {
            PackId = packId ?? string.Empty;
            Version = version ?? string.Empty;
            Entries = entries ?? Array.Empty<RuntimeInteractionEntry>();
        }

        /// <summary>Gets the pack identifier.</summary>
        public string PackId { get; }

        /// <summary>Gets the pack version string.</summary>
        public string Version { get; }

        /// <summary>Gets the number of registered interactions in this runtime pack.</summary>
        public int InteractionCount => Entries.Length;

        internal RuntimeInteractionEntry[] Entries { get; }
    }

    /// <summary>Fluent builder for code-first, in-memory interaction packs (no JSON or disk paths required).</summary>
    public sealed class RuntimeInteractionPackBuilder
    {
        private readonly string packId;
        private readonly string version;
        private readonly List<RuntimeInteractionEntry> entries = new List<RuntimeInteractionEntry>();

        /// <summary>Creates a new builder for the given pack id and version.</summary>
        public RuntimeInteractionPackBuilder(string packId, string version = "1.0.0")
        {
            this.packId = packId ?? string.Empty;
            this.version = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version;
        }

        /// <summary>Adds a <see cref="InteractionAnimationPresentationKind.PlayableOverlay"/> clip interaction.</summary>
        public RuntimeInteractionPackBuilder AddOverlayClip(
            string interactionId,
            AnimationClip clip,
            Action<PlayClipOptions> configure = null)
        {
            var options = new PlayClipOptions { Clip = clip };
            configure?.Invoke(options);
            return AddOverlay(interactionId, options);
        }

        /// <summary>Adds a multi-clip <see cref="InteractionAnimationPresentationKind.PlayableOverlay"/> interaction.</summary>
        public RuntimeInteractionPackBuilder AddOverlayClips(
            string interactionId,
            AnimationClip[] clips,
            Action<PlayClipOptions> configure = null)
        {
            var options = new PlayClipOptions { Clips = clips };
            configure?.Invoke(options);
            return AddOverlay(interactionId, options);
        }

        /// <summary>Adds a <see cref="InteractionAnimationPresentationKind.PlayableOverlay"/> interaction from options.</summary>
        public RuntimeInteractionPackBuilder AddOverlay(string interactionId, PlayClipOptions options)
        {
            if (options == null)
                options = new PlayClipOptions();
            entries.Add(new RuntimeInteractionEntry(
                interactionId ?? string.Empty,
                InteractionAnimationPresentationKind.PlayableOverlay,
                options.ToPayload()));
            return this;
        }

        /// <summary>Builds an immutable runtime pack definition ready for registration.</summary>
        public RuntimeInteractionPackDefinition Build()
        {
            return new RuntimeInteractionPackDefinition(packId, version, entries.ToArray());
        }
    }

    internal sealed class RuntimeInteractionEntry
    {
        internal RuntimeInteractionEntry(
            string interactionId,
            InteractionAnimationPresentationKind presentationKind,
            RuntimeOverlayPayload overlayPayload)
        {
            InteractionId = interactionId;
            PresentationKind = presentationKind;
            OverlayPayload = overlayPayload;
        }

        internal string InteractionId { get; }
        internal InteractionAnimationPresentationKind PresentationKind { get; }
        internal RuntimeOverlayPayload OverlayPayload { get; }
    }

    internal sealed class RuntimeOverlayPayload
    {
        internal RuntimeOverlayPayload(
            AnimationClip[] clips,
            AnimationClip firstPersonArmsClip,
            InteractionBodyMask mask,
            string[] customBonePaths,
            bool loop,
            float durationSeconds,
            float fadeInSeconds,
            float fadeOutSeconds,
            float playbackSpeed,
            bool dampenAnimationRigging,
            bool stopOnVanillaSpecialAnimation,
            GameObject propPrefab,
            string propAttachBonePath,
            Vector3 propLocalPosition,
            Vector3 propLocalEuler,
            Vector3 propLocalScale,
            bool propLocalBodyCopy,
            float propReleaseSeconds = 0f,
            float[] initialLayerWeights = null,
            bool[] layerAdditive = null,
            RuntimeSpecialStationConfig specialStation = null)
        {
            Clips = clips ?? Array.Empty<AnimationClip>();
            FirstPersonArmsClip = firstPersonArmsClip;
            Mask = mask;
            CustomBonePaths = customBonePaths ?? Array.Empty<string>();
            Loop = loop;
            DurationSeconds = Math.Max(0f, durationSeconds);
            FadeInSeconds = Math.Max(0f, fadeInSeconds);
            FadeOutSeconds = Math.Max(0f, fadeOutSeconds);
            PlaybackSpeed = playbackSpeed;
            DampenAnimationRigging = dampenAnimationRigging;
            StopOnVanillaSpecialAnimation = stopOnVanillaSpecialAnimation;
            PropPrefab = propPrefab;
            PropAttachBonePath = propAttachBonePath ?? string.Empty;
            PropLocalPosition = propLocalPosition;
            PropLocalEuler = propLocalEuler;
            PropLocalScale = propLocalScale;
            PropLocalBodyCopy = propLocalBodyCopy;
            PropReleaseSeconds = Math.Max(0f, propReleaseSeconds);
            InitialLayerWeights = initialLayerWeights ?? Array.Empty<float>();
            LayerAdditive = layerAdditive ?? Array.Empty<bool>();
            SpecialStation = specialStation;
        }

        internal AnimationClip[] Clips { get; }
        internal AnimationClip FirstPersonArmsClip { get; }
        internal InteractionBodyMask Mask { get; }
        internal string[] CustomBonePaths { get; }
        internal bool Loop { get; }
        internal float DurationSeconds { get; }
        internal float FadeInSeconds { get; }
        internal float FadeOutSeconds { get; }
        internal float PlaybackSpeed { get; }
        internal bool DampenAnimationRigging { get; }
        internal bool StopOnVanillaSpecialAnimation { get; }
        internal GameObject PropPrefab { get; }
        internal string PropAttachBonePath { get; }
        internal Vector3 PropLocalPosition { get; }
        internal Vector3 PropLocalEuler { get; }
        internal Vector3 PropLocalScale { get; }
        internal bool PropLocalBodyCopy { get; }
        internal float PropReleaseSeconds { get; }
        internal float[] InitialLayerWeights { get; }
        internal bool[] LayerAdditive { get; }
        internal RuntimeSpecialStationConfig SpecialStation { get; }
    }
}
