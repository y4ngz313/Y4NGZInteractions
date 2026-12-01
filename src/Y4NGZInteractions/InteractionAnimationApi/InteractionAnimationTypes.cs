using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using BepInEx.Logging;
using GameNetcodeStuff;
using Y4NGZInteractions.InteractionAnimationApi.Authoring;

namespace Y4NGZInteractions.InteractionAnimationApi
{
    /// <summary>Identifies the local presentation path used by an interaction.</summary>
    public enum InteractionAnimationPresentationKind
    {
        /// <summary>Instantiates a consumer-authored rig under the local gameplay camera.</summary>
        DedicatedLocalViewmodel,

        /// <summary>Plays an authored controller on a player's Lethal Company body animator.</summary>
        BodyWorld,

        /// <summary>
        /// Layers one or more clips directly onto <c>playerBodyAnimator</c> via a Unity
        /// <c>PlayableGraph</c> without replacing <c>runtimeAnimatorController</c>. Can coexist
        /// with a <see cref="DedicatedLocalViewmodel"/> on the local player.
        /// </summary>
        PlayableOverlay
    }

    /// <summary>Controls how a start request handles an occupied presentation resource.</summary>
    public enum InteractionAnimationConflictPolicy
    {
        /// <summary>Rejects the new request without changing the running interaction.</summary>
        RejectIfBusy,

        /// <summary>Replaces conflicting interactions after the new request passes preflight.</summary>
        InterruptExisting,

        /// <summary>
        /// Preempts conflicting interactions whose priority is less than or equal to the new
        /// request's priority, suspending incumbents that opted into
        /// <see cref="InteractionAnimationRequest.SuspendWhenPreempted"/> so they resume
        /// automatically when the preemptor finishes. Rejects if any conflict has strictly
        /// higher priority.
        /// </summary>
        PreemptByPriority
    }

    /// <summary>
    /// Priority tier used by <see cref="InteractionAnimationConflictPolicy.PreemptByPriority"/>
    /// and external body claims (<see cref="LCInteractionAnimationAPI.TryClaimPlayerBody"/>).
    /// Higher values preempt lower values.
    /// </summary>
    public enum InteractionAnimationPriority
    {
        /// <summary>Low-priority ambient gestures, pings, or walkie poses.</summary>
        AmbientGesture = 100,

        /// <summary>Persistent held-item / weapon poses that yield to stations, movement, and actions.</summary>
        HeldItem = 200,

        /// <summary>Short active item or ability actions (throws, tablets, punches).</summary>
        AbilityAction = 300,

        /// <summary>Interactive stations, vehicles, slides, mantles, and ladders.</summary>
        StationOrMovement = 400,

        /// <summary>Enemy grabs, finishers, possession, and cutscenes.</summary>
        EnemyOrCutscene = 500
    }

    /// <summary>Describes why an interaction session ended.</summary>
    public enum InteractionAnimationStopReason
    {
        /// <summary>A consumer explicitly stopped the session.</summary>
        Requested,

        /// <summary>The manifest duration elapsed.</summary>
        NaturalEnd,

        /// <summary>A preflighted request replaced the session.</summary>
        Interrupted,

        /// <summary>The target player was destroyed, disconnected, or otherwise became invalid.</summary>
        PlayerInvalidated,

        /// <summary>The target player died.</summary>
        PlayerDied,

        /// <summary>The round that owned the target player unloaded.</summary>
        RoundUnloaded,

        /// <summary>The presenter failed or lost the resource it owned.</summary>
        PresenterFailure,

        /// <summary>The plugin is shutting down.</summary>
        Shutdown
    }

    /// <summary>An opaque identifier for one interaction session.</summary>
    public readonly struct InteractionAnimationHandle : IEquatable<InteractionAnimationHandle>
    {
        private readonly Guid value;

        private InteractionAnimationHandle(Guid value)
        {
            this.value = value;
        }

        /// <summary>Gets the invalid handle value.</summary>
        public static InteractionAnimationHandle Empty =>
            new InteractionAnimationHandle(Guid.Empty);

        internal static InteractionAnimationHandle NewHandle()
        {
            return new InteractionAnimationHandle(Guid.NewGuid());
        }

        /// <summary>Gets whether this value identifies a session.</summary>
        public bool IsValid => value != Guid.Empty;

        /// <inheritdoc />
        public bool Equals(InteractionAnimationHandle other)
        {
            return value.Equals(other.value);
        }

        /// <inheritdoc />
        public override bool Equals(object obj)
        {
            return obj is InteractionAnimationHandle other && Equals(other);
        }

        /// <inheritdoc />
        public override int GetHashCode()
        {
            return value.GetHashCode();
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return value.ToString();
        }

        /// <summary>Compares two handles for equality.</summary>
        public static bool operator ==(
            InteractionAnimationHandle left,
            InteractionAnimationHandle right)
        {
            return left.Equals(right);
        }

        /// <summary>Compares two handles for inequality.</summary>
        public static bool operator !=(
            InteractionAnimationHandle left,
            InteractionAnimationHandle right)
        {
            return !left.Equals(right);
        }
    }

    /// <summary>An opaque identifier for an external player-body ownership claim.</summary>
    public readonly struct InteractionBodyClaimHandle : IEquatable<InteractionBodyClaimHandle>
    {
        private readonly Guid value;

        private InteractionBodyClaimHandle(Guid value)
        {
            this.value = value;
        }

        /// <summary>Gets the invalid claim handle value.</summary>
        public static InteractionBodyClaimHandle Empty =>
            new InteractionBodyClaimHandle(Guid.Empty);

        internal static InteractionBodyClaimHandle NewHandle()
        {
            return new InteractionBodyClaimHandle(Guid.NewGuid());
        }

        /// <summary>Gets whether this value identifies a live or previously issued claim.</summary>
        public bool IsValid => value != Guid.Empty;

        /// <inheritdoc />
        public bool Equals(InteractionBodyClaimHandle other) => value.Equals(other.value);

        /// <inheritdoc />
        public override bool Equals(object obj) =>
            obj is InteractionBodyClaimHandle other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => value.GetHashCode();

        /// <inheritdoc />
        public override string ToString() => value.ToString();

        /// <summary>Compares two claim handles for equality.</summary>
        public static bool operator ==(
            InteractionBodyClaimHandle left,
            InteractionBodyClaimHandle right) => left.Equals(right);

        /// <summary>Compares two claim handles for inequality.</summary>
        public static bool operator !=(
            InteractionBodyClaimHandle left,
            InteractionBodyClaimHandle right) => !left.Equals(right);
    }

    /// <summary>Read-only metadata describing an active or suspended interaction session.</summary>
    public readonly struct InteractionAnimationSessionInfo
    {
        internal InteractionAnimationSessionInfo(
            InteractionAnimationHandle handle,
            PlayerControllerB player,
            string packId,
            string interactionId,
            InteractionAnimationPresentationKind presentationKind,
            InteractionAnimationPriority priority,
            bool isSuspended)
        {
            Handle = handle;
            Player = player;
            PackId = packId ?? string.Empty;
            InteractionId = interactionId ?? string.Empty;
            PresentationKind = presentationKind;
            Priority = priority;
            IsSuspended = isSuspended;
        }

        /// <summary>Gets the session handle.</summary>
        public InteractionAnimationHandle Handle { get; }

        /// <summary>Gets the player presented by this session.</summary>
        public PlayerControllerB Player { get; }

        /// <summary>Gets the owning pack identifier.</summary>
        public string PackId { get; }

        /// <summary>Gets the interaction identifier within its pack.</summary>
        public string InteractionId { get; }

        /// <summary>Gets the presentation kind of the session.</summary>
        public InteractionAnimationPresentationKind PresentationKind { get; }

        /// <summary>Gets the priority tier assigned to the session.</summary>
        public InteractionAnimationPriority Priority { get; }

        /// <summary>
        /// Gets whether the session is currently suspended (waiting for a preemptor, body claim,
        /// or vanilla blocker to clear before resuming automatically).
        /// </summary>
        public bool IsSuspended { get; }
    }

    /// <summary>Describes a versioned set of consumer-owned interactions.</summary>
    public sealed class InteractionAnimationPackDefinition
    {
        /// <summary>Gets or sets the stable pack identifier and session-owner identity.</summary>
        public string PackId { get; set; } = string.Empty;

        /// <summary>Gets or sets the pack version.</summary>
        public string Version { get; set; } = string.Empty;

        /// <summary>Gets or sets the directory that confines every relative bundle path.</summary>
        public string AssetRootPath { get; set; } = string.Empty;

        /// <summary>Gets or sets the interactions registered by the pack.</summary>
        public InteractionAnimationDefinition[] Interactions { get; set; } =
            Array.Empty<InteractionAnimationDefinition>();
    }

    /// <summary>Associates an interaction id and presentation kind with a manifest.</summary>
    public sealed class InteractionAnimationDefinition
    {
        /// <summary>Gets or sets the stable interaction identifier within its pack.</summary>
        public string InteractionId { get; set; } = string.Empty;

        /// <summary>Gets or sets the local presentation path.</summary>
        public InteractionAnimationPresentationKind PresentationKind { get; set; } =
            InteractionAnimationPresentationKind.DedicatedLocalViewmodel;

        /// <summary>Gets or sets strict schema-2 JSON, or schema-1 JSON accepted by migration.</summary>
        public string ManifestJson { get; set; } = string.Empty;
    }

    /// <summary>Requests a locally presented interaction for one player.</summary>
    public sealed class InteractionAnimationRequest
    {
        /// <summary>Gets or sets the player presented by this client.</summary>
        public PlayerControllerB Player { get; set; }

        /// <summary>Gets or sets the registered pack id, which is also the owner identity.</summary>
        public string PackId { get; set; } = string.Empty;

        /// <summary>Gets or sets the interaction id within the pack.</summary>
        public string InteractionId { get; set; } = string.Empty;

        /// <summary>Gets or sets the busy-resource policy. The default is rejection.</summary>
        public InteractionAnimationConflictPolicy ConflictPolicy { get; set; } =
            InteractionAnimationConflictPolicy.RejectIfBusy;

        /// <summary>
        /// Gets or sets the session's priority tier for
        /// <see cref="InteractionAnimationConflictPolicy.PreemptByPriority"/> and external body
        /// claims. Defaults to <see cref="InteractionAnimationPriority.AbilityAction"/>.
        /// </summary>
        public InteractionAnimationPriority Priority { get; set; } =
            InteractionAnimationPriority.AbilityAction;

        /// <summary>
        /// When true, preempting this session via a higher-priority session, external body claim,
        /// or temporary vanilla state (ladder, special animation, vehicle, emote) suspends it and
        /// resumes it automatically after <see cref="ResumeSettleSeconds"/> instead of terminating it.
        /// </summary>
        public bool SuspendWhenPreempted { get; set; }

        /// <summary>
        /// Seconds to wait after a preemptor or vanilla blocker clears before resuming a suspended
        /// session. Defaults to 0.25 seconds.
        /// </summary>
        public float ResumeSettleSeconds { get; set; } = 0.25f;
    }

    /// <summary>Identifies the severity of one validation issue.</summary>
    public enum InteractionAnimationValidationSeverity
    {
        /// <summary>The input is accepted, but the author should review a migration or risk.</summary>
        Warning,

        /// <summary>The input violates the public contract and is rejected.</summary>
        Error
    }

    /// <summary>Provides a stable code, JSON path, message, and severity for one issue.</summary>
    public sealed class InteractionAnimationValidationIssue
    {
        internal InteractionAnimationValidationIssue(
            string code,
            string jsonPath,
            string message,
            InteractionAnimationValidationSeverity severity)
        {
            Code = code ?? string.Empty;
            JsonPath = jsonPath ?? "$";
            Message = message ?? string.Empty;
            Severity = severity;
        }

        /// <summary>Gets the stable machine-readable issue code.</summary>
        public string Code { get; }

        /// <summary>Gets the JSON-style path to the invalid value.</summary>
        public string JsonPath { get; }

        /// <summary>Gets the human-readable explanation.</summary>
        public string Message { get; }

        /// <summary>Gets whether the issue is a warning or error.</summary>
        public InteractionAnimationValidationSeverity Severity { get; }
    }

    /// <summary>Contains immutable validation results for a pack or manifest.</summary>
    public sealed class InteractionAnimationValidationReport
    {
        private readonly ReadOnlyCollection<InteractionAnimationValidationIssue> issues;

        internal InteractionAnimationValidationReport(
            IList<InteractionAnimationValidationIssue> issues)
        {
            this.issues = new ReadOnlyCollection<InteractionAnimationValidationIssue>(
                new List<InteractionAnimationValidationIssue>(
                    issues ?? Array.Empty<InteractionAnimationValidationIssue>()));
        }

        /// <summary>Gets whether the report contains no errors.</summary>
        public bool IsValid
        {
            get
            {
                for (int i = 0; i < issues.Count; i++)
                {
                    if (issues[i].Severity == InteractionAnimationValidationSeverity.Error)
                        return false;
                }

                return true;
            }
        }

        /// <summary>Gets the immutable ordered validation issues.</summary>
        public IReadOnlyList<InteractionAnimationValidationIssue> Issues => issues;
    }

    /// <summary>Immutable data raised after a session has fully restored its resources.</summary>
    public sealed class InteractionAnimationEndedEventArgs : EventArgs
    {
        internal InteractionAnimationEndedEventArgs(
            InteractionAnimationHandle handle,
            PlayerControllerB player,
            string packId,
            string interactionId,
            InteractionAnimationPresentationKind presentationKind,
            InteractionAnimationStopReason stopReason)
        {
            Handle = handle;
            Player = player;
            PackId = packId ?? string.Empty;
            InteractionId = interactionId ?? string.Empty;
            PresentationKind = presentationKind;
            StopReason = stopReason;
        }

        /// <summary>Gets the ended session handle.</summary>
        public InteractionAnimationHandle Handle { get; }

        /// <summary>Gets the player the session presented.</summary>
        public PlayerControllerB Player { get; }

        /// <summary>Gets the pack id that owned the session.</summary>
        public string PackId { get; }

        /// <summary>Gets the interaction id within the pack.</summary>
        public string InteractionId { get; }

        /// <summary>Gets the session presentation kind.</summary>
        public InteractionAnimationPresentationKind PresentationKind { get; }

        /// <summary>Gets the reason the session ended.</summary>
        public InteractionAnimationStopReason StopReason { get; }
    }

    /// <summary>Identifies who sees an interaction's body this frame.</summary>
    public enum InteractionAnimationViewer
    {
        /// <summary>The local player in first person.</summary>
        LocalFirstPerson = 0,

        /// <summary>The local player with its own body visible, such as a third-person camera.</summary>
        LocalThirdPerson = 1,

        /// <summary>Another client's player.</summary>
        Remote = 2
    }

    /// <summary>
    /// Per-frame data passed to a post-animation callback, after the animator and every
    /// default-order LateUpdate have run for the frame.
    /// </summary>
    public readonly struct InteractionAnimationFrame
    {
        internal InteractionAnimationFrame(
            InteractionAnimationHandle handle,
            PlayerControllerB player,
            InteractionAnimationViewer viewer,
            float weight,
            float deltaTime)
        {
            Handle = handle;
            Player = player;
            Viewer = viewer;
            Weight = weight;
            DeltaTime = deltaTime;
        }

        /// <summary>Gets the session handle.</summary>
        public InteractionAnimationHandle Handle { get; }

        /// <summary>Gets the player the session presents.</summary>
        public PlayerControllerB Player { get; }

        /// <summary>Gets who sees the session's body this frame.</summary>
        public InteractionAnimationViewer Viewer { get; }

        /// <summary>
        /// Gets the session's eased base weight, 0 to 1: its ramp, enter, natural-end and exit
        /// fades, before viewer and yield factors.
        /// </summary>
        public float Weight { get; }

        /// <summary>Gets the frame's delta time in seconds.</summary>
        public float DeltaTime { get; }
    }

    internal sealed class InteractionAnimationContext
    {
        internal InteractionAnimationContext(
            InteractionAnimationHandle handle,
            InteractionAnimationRequest request,
            InteractionAnimationDefinition definition,
            InteractionAnimationManifest manifest,
            string assetRootPath,
            ManualLogSource logger,
            RuntimeOverlayPayload runtimeOverlay = null)
        {
            Handle = handle;
            Request = request;
            Definition = definition;
            Manifest = manifest;
            AssetRootPath = assetRootPath ?? string.Empty;
            Logger = logger;
            RuntimeOverlay = runtimeOverlay;
        }

        internal InteractionAnimationHandle Handle { get; }
        internal InteractionAnimationRequest Request { get; }
        internal InteractionAnimationDefinition Definition { get; }
        internal InteractionAnimationManifest Manifest { get; }
        internal string AssetRootPath { get; }
        internal ManualLogSource Logger { get; }
        internal RuntimeOverlayPayload RuntimeOverlay { get; }
    }
}
