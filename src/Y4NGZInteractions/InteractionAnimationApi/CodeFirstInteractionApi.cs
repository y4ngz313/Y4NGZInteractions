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
                PropReleaseSeconds);
        }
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
            float propReleaseSeconds = 0f)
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
    }
}
