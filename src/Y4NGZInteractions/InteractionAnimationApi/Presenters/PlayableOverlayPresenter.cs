using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Experimental.Animations;
using UnityEngine.Playables;
using Y4NGZInteractions.InteractionAnimationApi.Authoring;
using Object = UnityEngine.Object;

namespace Y4NGZInteractions.InteractionAnimationApi.Presenters
{
    /// <summary>
    /// Non-swapping player-body overlay presenter built on Unity's <see cref="PlayableGraph"/>.
    /// Layers one or more clips directly over <c>PlayerControllerB.playerBodyAnimator</c> using
    /// <see cref="AnimationStreamSource.PreviousInputs"/> at <c>SortingOrder = 500</c> (before
    /// Animation Rigging at 1000). Never replaces <c>runtimeAnimatorController</c>, so crouching,
    /// locomotion, leg IK, and third-party emote controllers remain intact.
    /// </summary>
    internal sealed class PlayableOverlayPresenter :
        IInteractionPresenter,
        IInteractionPostAnimationFrameSource,
        IInteractionPreflightCleanup,
        IInteractionPlaybackSpeedControl,
        IInteractionPresentationAccessors
    {
        // Animation Rigging outputs sort at 1000; lower orders evaluate before them.
        private const ushort OverlaySortingOrder = 500;

        private readonly List<RigWeightEntry> dampenedRigs = new List<RigWeightEntry>();
        private readonly List<BoneDefaultEntry> boneDefaults = new List<BoneDefaultEntry>();
        private readonly LocalBodyPropCopy propBodyCopy = new LocalBodyPropCopy();

        private InteractionAnimationContext context;
        private RuntimeOverlayPayload payload;
        private Animator bodyAnimator;
        private PlayableGraph graph;
        private AnimationLayerMixerPlayable mixer;
        private bool usingMixer;
        private AnimationClipPlayable[] clipPlayables = Array.Empty<AnimationClipPlayable>();
        private AnimationPlayableOutput output;
        private AvatarMask generatedMask;
        private PlayableOverlayCore core;
        private GameObject propInstance;
        private InteractionAnimationViewer viewer;
        private InteractionAnimationStopReason? requestedStopReason;
        private bool active;

        public InteractionAnimationStopReason? RequestedStopReason => requestedStopReason;

        public bool HasResourceOwnership => active && bodyAnimator != null && graph.IsValid();

        InteractionAnimationViewer IInteractionPostAnimationFrameSource.Viewer => viewer;

        float IInteractionPostAnimationFrameSource.SessionWeight =>
            core != null ? core.SessionWeight : 0f;

        public Transform PrimaryPropTransform => propInstance != null ? propInstance.transform : null;

        public Transform SecondaryPropTransform =>
            propBodyCopy.CopyObject != null ? propBodyCopy.CopyObject.transform : null;

        public Transform ViewmodelRootTransform => null;

        public void AbortPreflight()
        {
            if (active)
                return;
            payload = null;
            context = null;
        }

        public bool TryPreflight(InteractionAnimationContext context, out string reason)
        {
            reason = string.Empty;
            if (context == null)
            {
                reason = "missing_context";
                return false;
            }
            if (context.Request?.Player == null || context.Request.Player.playerBodyAnimator == null)
            {
                reason = "missing_body_animator";
                return false;
            }

            RuntimeOverlayPayload resolved = context.RuntimeOverlay;
            if (resolved == null || resolved.Clips == null || resolved.Clips.Length == 0)
            {
                reason = "playable_overlay.clips_missing";
                return false;
            }

            bool anyClip = false;
            for (int i = 0; i < resolved.Clips.Length; i++)
            {
                if (resolved.Clips[i] != null)
                {
                    anyClip = true;
                    break;
                }
            }
            if (!anyClip)
            {
                reason = "playable_overlay.clips_null";
                return false;
            }

            this.context = context;
            payload = resolved;
            return true;
        }

        public bool TryStart(InteractionAnimationContext context, out string reason)
        {
            reason = string.Empty;
            if (payload == null && !TryPreflight(context, out reason))
                return false;

            PlayerControllerB player = context.Request.Player;
            bodyAnimator = player.playerBodyAnimator;
            if (bodyAnimator == null)
            {
                reason = "missing_body_animator";
                return false;
            }

            List<AnimationClip> clips = new List<AnimationClip>(payload.Clips.Length + 1);
            for (int i = 0; i < payload.Clips.Length; i++)
            {
                if (payload.Clips[i] != null)
                    clips.Add(payload.Clips[i]);
            }
            if (payload.FirstPersonArmsClip != null)
                clips.Add(payload.FirstPersonArmsClip);

            if (clips.Count == 0)
            {
                reason = "playable_overlay.clips_null";
                return false;
            }

            float maxClipLength = 0f;
            for (int i = 0; i < clips.Count; i++)
                maxClipLength = Mathf.Max(maxClipLength, clips[i].length);

            float naturalDuration = payload.DurationSeconds > 0f
                ? payload.DurationSeconds
                : (payload.Loop ? 0f : maxClipLength);

            try
            {
                // Never call bodyAnimator.WriteDefaultValues() here: on a live/moving player it
                // snaps every transform bound by the Animator (including CameraContainer, localArms,
                // spine, and visor) back to prefab bind pose for 1 frame, producing a visible camera
                // and viewmodel flicker on overlay start. AnimationStreamSource.PreviousInputs blends
                // smoothly from weight 0 over the live controller without resetting defaults.
                CaptureBoneDefaults(bodyAnimator.transform, payload.CustomBonePaths);

                string graphName = "Y4NGZ_Overlay_" + (context.Definition?.InteractionId ?? "clip");
                graph = PlayableGraph.Create(graphName);
                graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);

                clipPlayables = new AnimationClipPlayable[clips.Count];
                generatedMask = BuildAvatarMaskIfNeeded(
                    bodyAnimator.transform, payload.Mask, payload.CustomBonePaths);

                usingMixer = clips.Count > 1 || generatedMask != null;
                for (int i = 0; i < clips.Count; i++)
                {
                    AnimationClipPlayable playable = AnimationClipPlayable.Create(graph, clips[i]);
                    playable.SetApplyFootIK(false);
                    playable.SetSpeed(payload.PlaybackSpeed);
                    clipPlayables[i] = playable;
                }

                output = AnimationPlayableOutput.Create(graph, graphName, bodyAnimator);
                output.SetAnimationStreamSource(AnimationStreamSource.PreviousInputs);
                output.SetSortingOrder(OverlaySortingOrder);

                if (usingMixer)
                {
                    // Port 0 stays unconnected so AnimationStreamSource.PreviousInputs passes through
                    // untouched at weight 1.0, allowing every clip on ports 1..N to blend independently
                    // from 0..1 over the live AnimatorController without mutating layer 0 base weight.
                    mixer = AnimationLayerMixerPlayable.Create(graph, clips.Count + 1);
                    mixer.SetInputWeight(0, 1f);
                    for (int i = 0; i < clips.Count; i++)
                    {
                        int port = i + 1;
                        graph.Connect(clipPlayables[i], 0, mixer, port);
                        mixer.SetLayerAdditive((uint)port, false);
                        mixer.SetInputWeight(port, 0f);
                        if (generatedMask != null)
                            mixer.SetLayerMaskFromAvatarMask((uint)port, generatedMask);
                    }
                    output.SetSourcePlayable(mixer);
                }
                else
                {
                    output.SetSourcePlayable(clipPlayables[0]);
                }

                core = new PlayableOverlayCore(
                    clips.Count,
                    naturalDuration,
                    payload.Loop,
                    payload.FadeInSeconds,
                    payload.FadeOutSeconds,
                    payload.PlaybackSpeed,
                    BlendingSettings.SmoothBlending);

                ApplyWeights();
                graph.Play();

                if (payload.DampenAnimationRigging)
                    CaptureDampenedRigs(player);

                TrySpawnProp(player);
                viewer = ResolveViewer(player);
                requestedStopReason = null;
                active = true;
                ApplyRigDampening();
                return true;
            }
            catch (Exception exception)
            {
                reason = "playable_overlay.start_exception:" + exception.GetType().Name;
                context.Logger?.LogWarning(
                    "[LCInteractionAnimationAPI] playable_overlay.start_failed: " + exception);
                Stop(InteractionAnimationStopReason.PresenterFailure);
                return false;
            }
        }

        public void Tick(float deltaTime)
        {
            if (!active || core == null || !graph.IsValid() || bodyAnimator == null)
            {
                if (active)
                    requestedStopReason = InteractionAnimationStopReason.PresenterFailure;
                return;
            }

            viewer = ResolveViewer(context?.Request?.Player);
            core.Step(deltaTime);

            ApplyWeights();
            for (int i = 0; i < clipPlayables.Length; i++)
            {
                if (!clipPlayables[i].IsValid())
                    continue;
                if (core.TryGetManualClipTime(i, out float manualTime))
                {
                    clipPlayables[i].SetSpeed(0d);
                    clipPlayables[i].SetTime(manualTime);
                }
                else
                {
                    clipPlayables[i].SetSpeed(core.PlaybackSpeed);
                }
            }

            ApplyRigDampening();

            if (payload != null &&
                payload.PropReleaseSeconds > 0f &&
                (propInstance != null || propBodyCopy.CopyObject != null) &&
                core.ElapsedSeconds >= payload.PropReleaseSeconds)
            {
                DestroyProp();
            }

            if (core.IsFinished)
                requestedStopReason = InteractionAnimationStopReason.NaturalEnd;
        }

        public float BeginExit()
        {
            if (!active || core == null)
                return 0f;
            return core.BeginExit();
        }

        public void Stop(InteractionAnimationStopReason stopReason)
        {
            if (!active && !graph.IsValid() && propInstance == null && generatedMask == null)
                return;

            DestroyProp();
            RestoreDampenedRigs();

            if (graph.IsValid())
            {
                // Never call bodyAnimator.WriteDefaultValues() on stop: the overlay has already
                // blended down to weight 0 over PreviousInputs, and WriteDefaultValues() snaps
                // un-keyed live transforms (CameraContainer, localArms, locomotion bones) to bind
                // pose for 1 frame on exit while moving.
                try { graph.Destroy(); } catch { }
            }

            RestoreBoneDefaults();

            if (generatedMask != null)
            {
                try { Object.Destroy(generatedMask); } catch { }
                generatedMask = null;
            }

            clipPlayables = Array.Empty<AnimationClipPlayable>();
            usingMixer = false;
            core = null;
            bodyAnimator = null;
            requestedStopReason = null;
            active = false;
        }

        public bool TrySetAnimatorParameter(
            string parameterName,
            AnimatorControllerParameterType parameterType,
            float value)
        {
            if (!active || core == null || string.IsNullOrWhiteSpace(parameterName))
                return false;

            if (parameterType == AnimatorControllerParameterType.Float)
            {
                if (string.Equals(parameterName, "OverlayWeight", StringComparison.OrdinalIgnoreCase))
                    return core.TrySetLayerWeight(0, value);
                if (string.Equals(parameterName, "ClipTime", StringComparison.OrdinalIgnoreCase))
                    return core.TrySetClipTime(0, value);
                if (string.Equals(parameterName, "PlaybackSpeed", StringComparison.OrdinalIgnoreCase))
                    return TrySetPlaybackSpeed(value);
            }
            return false;
        }

        public bool TrySetPlaybackSpeed(float speed)
        {
            if (!active || core == null || !core.TrySetPlaybackSpeed(speed))
                return false;
            for (int i = 0; i < clipPlayables.Length; i++)
            {
                if (clipPlayables[i].IsValid() && !core.TryGetManualClipTime(i, out _))
                    clipPlayables[i].SetSpeed(speed);
            }
            return true;
        }

        internal bool TrySetClipTime(int layerIndex, float seconds)
        {
            if (!active || core == null || !core.TrySetClipTime(layerIndex, seconds))
                return false;
            if (layerIndex >= 0 && layerIndex < clipPlayables.Length && clipPlayables[layerIndex].IsValid())
            {
                clipPlayables[layerIndex].SetSpeed(0d);
                clipPlayables[layerIndex].SetTime(Math.Max(0f, seconds));
            }
            return true;
        }

        internal bool TrySetLayerWeight(int layerIndex, float weight)
        {
            if (!active || core == null || !core.TrySetLayerWeight(layerIndex, weight))
                return false;
            ApplyWeights();
            return true;
        }

        private void ApplyWeights()
        {
            if (core == null || !graph.IsValid())
                return;

            if (!usingMixer)
            {
                float w0 = clipPlayables.Length > 0 ? core.GetEffectiveLayerWeight(0) : 0f;
                output.SetWeight(w0);
                return;
            }

            float maxWeight = 0f;
            for (int i = 0; i < clipPlayables.Length; i++)
            {
                float w = core.GetEffectiveLayerWeight(i);
                mixer.SetInputWeight(i + 1, w);
                if (w > maxWeight)
                    maxWeight = w;
            }
            output.SetWeight(maxWeight > 0f ? 1f : 0f);
        }

        private void TrySpawnProp(PlayerControllerB player)
        {
            if (payload?.PropPrefab == null || player == null)
                return;

            string bonePath = payload.PropAttachBonePath ?? string.Empty;
            bool isLocal = IsLocalPlayer(player);
            Transform primaryRoot = isLocal && player.playerModelArmsMetarig != null
                ? player.playerModelArmsMetarig
                : bodyAnimator.transform;
            Transform attachBone = ResolveBone(primaryRoot, bonePath);
            if (attachBone == null && !ReferenceEquals(primaryRoot, bodyAnimator.transform))
                attachBone = ResolveBone(bodyAnimator.transform, bonePath);
            if (attachBone == null)
                return;

            propInstance = Object.Instantiate(payload.PropPrefab, attachBone);
            propInstance.transform.localPosition = payload.PropLocalPosition;
            propInstance.transform.localRotation = Quaternion.Euler(payload.PropLocalEuler);
            propInstance.transform.localScale = payload.PropLocalScale;
            SetLayerRecursive(propInstance, attachBone.gameObject.layer);

            if (isLocal && payload.PropLocalBodyCopy && player.thisPlayerModel != null)
            {
                Transform bodyBone = ResolveBone(bodyAnimator.transform, bonePath);
                if (bodyBone != null && !ReferenceEquals(bodyBone, attachBone))
                {
                    GameObject copy = Object.Instantiate(payload.PropPrefab, bodyBone);
                    copy.transform.localPosition = payload.PropLocalPosition;
                    copy.transform.localRotation = Quaternion.Euler(payload.PropLocalEuler);
                    copy.transform.localScale = payload.PropLocalScale;
                    LocalBodyPropCopy.StripToVisual(copy);
                    propBodyCopy.Begin(
                        copy,
                        propInstance,
                        player.thisPlayerModel,
                        player.gameplayCamera,
                        context?.Logger,
                        context?.Handle.ToString());
                }
            }
        }

        private void DestroyProp()
        {
            propBodyCopy.Destroy();
            if (propInstance != null)
            {
                try { Object.Destroy(propInstance); } catch { }
                propInstance = null;
            }
        }

        private void CaptureDampenedRigs(PlayerControllerB player)
        {
            dampenedRigs.Clear();
            Transform bodyRoot = bodyAnimator != null ? bodyAnimator.transform : null;
            if (bodyRoot == null)
                return;

            Component[] components = bodyRoot.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < components.Length; i++)
            {
                Component c = components[i];
                if (c == null)
                    continue;
                if (string.Equals(c.GetType().FullName, "UnityEngine.Animations.Rigging.Rig", StringComparison.Ordinal))
                {
                    System.Reflection.PropertyInfo prop = c.GetType().GetProperty("weight");
                    if (prop != null && prop.CanRead && prop.CanWrite && prop.PropertyType == typeof(float))
                    {
                        try
                        {
                            float initial = (float)prop.GetValue(c, null);
                            dampenedRigs.Add(new RigWeightEntry(c, prop, initial));
                        }
                        catch { }
                    }
                }
            }
        }

        private void ApplyRigDampening()
        {
            if (dampenedRigs.Count == 0 || core == null)
                return;
            float scale = Mathf.Clamp01(1f - core.SessionWeight);
            for (int i = 0; i < dampenedRigs.Count; i++)
                dampenedRigs[i].ApplyScale(scale);
        }

        private void RestoreDampenedRigs()
        {
            for (int i = 0; i < dampenedRigs.Count; i++)
                dampenedRigs[i].Restore();
            dampenedRigs.Clear();
        }

        private void CaptureBoneDefaults(Transform animatorRoot, string[] customPaths)
        {
            boneDefaults.Clear();
            if (animatorRoot == null || customPaths == null || customPaths.Length == 0)
                return;
            for (int i = 0; i < customPaths.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(customPaths[i]))
                    continue;
                Transform bone = animatorRoot.Find(customPaths[i]);
                if (bone != null)
                    boneDefaults.Add(new BoneDefaultEntry(bone, bone.localPosition, bone.localRotation));
            }
        }

        private void RestoreBoneDefaults()
        {
            for (int i = 0; i < boneDefaults.Count; i++)
                boneDefaults[i].Restore();
            boneDefaults.Clear();
        }

        internal static string[] ResolveMaskPrefixes(
            InteractionBodyMask mask,
            string[] customBonePaths)
        {
            if (customBonePaths != null && customBonePaths.Length > 0)
                return customBonePaths;

            switch (mask)
            {
                case InteractionBodyMask.UpperBody:
                    return new[] { "spine/spine.001" };
                case InteractionBodyMask.FullBody:
                    return new[] { "spine" };
                case InteractionBodyMask.FirstPersonArms:
                    return new[] { "ScavengerModelArmsOnly/metarig" };
                case InteractionBodyMask.UpperBodyAndFirstPersonArms:
                    return new[] { "spine/spine.001", "ScavengerModelArmsOnly/metarig" };
                case InteractionBodyMask.RightArmOnly:
                    return new[]
                    {
                        "spine/spine.001/spine.002/spine.003/shoulder.R",
                        "ScavengerModelArmsOnly/metarig/spine.003/shoulder.R"
                    };
                case InteractionBodyMask.LeftArmOnly:
                    return new[]
                    {
                        "spine/spine.001/spine.002/spine.003/shoulder.L",
                        "ScavengerModelArmsOnly/metarig/spine.003/shoulder.L"
                    };
                default:
                    return Array.Empty<string>();
            }
        }

        private static AvatarMask BuildAvatarMaskIfNeeded(
            Transform animatorRoot,
            InteractionBodyMask mask,
            string[] customBonePaths)
        {
            string[] prefixes = ResolveMaskPrefixes(mask, customBonePaths);
            if (prefixes.Length == 0 || animatorRoot == null)
                return null;

            var paths = new List<string>();
            var activeFlags = new List<bool>();
            CollectTransformMaskEntries(animatorRoot, string.Empty, prefixes, paths, activeFlags);
            if (paths.Count == 0)
                return null;

            var avatarMask = new AvatarMask { transformCount = paths.Count };
            for (int i = 0; i < paths.Count; i++)
            {
                avatarMask.SetTransformPath(i, paths[i]);
                avatarMask.SetTransformActive(i, activeFlags[i]);
            }
            return avatarMask;
        }

        private static void CollectTransformMaskEntries(
            Transform current,
            string relativePath,
            string[] activePrefixes,
            List<string> paths,
            List<bool> activeFlags)
        {
            for (int i = 0; i < current.childCount; i++)
            {
                Transform child = current.GetChild(i);
                string childPath = string.IsNullOrEmpty(relativePath)
                    ? child.name
                    : relativePath + "/" + child.name;
                bool included = MatchesAnyPrefix(childPath, activePrefixes);
                paths.Add(childPath);
                activeFlags.Add(included);
                CollectTransformMaskEntries(child, childPath, activePrefixes, paths, activeFlags);
            }
        }

        internal static bool MatchesAnyPrefix(string path, string[] prefixes)
        {
            for (int i = 0; i < prefixes.Length; i++)
            {
                string prefix = prefixes[i];
                if (string.IsNullOrWhiteSpace(prefix))
                    continue;
                if (string.Equals(path, prefix, StringComparison.Ordinal) ||
                    path.StartsWith(prefix + "/", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static Transform ResolveBone(Transform root, string path)
        {
            if (root == null || string.IsNullOrWhiteSpace(path))
                return null;
            Transform found = root.Find(path);
            if (found != null)
                return found;
            string leaf = path;
            int slash = path.LastIndexOf('/');
            if (slash >= 0 && slash + 1 < path.Length)
                leaf = path.Substring(slash + 1);
            return FindChildByName(root, leaf);
        }

        private static Transform FindChildByName(Transform root, string name)
        {
            if (root == null)
                return null;
            if (string.Equals(root.name, name, StringComparison.Ordinal))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform hit = FindChildByName(root.GetChild(i), name);
                if (hit != null)
                    return hit;
            }
            return null;
        }

        private static void SetLayerRecursive(GameObject root, int layer)
        {
            if (root == null)
                return;
            root.layer = layer;
            for (int i = 0; i < root.transform.childCount; i++)
                SetLayerRecursive(root.transform.GetChild(i).gameObject, layer);
        }

        private static bool IsLocalPlayer(PlayerControllerB player)
        {
            try
            {
                PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController
                    ?? StartOfRound.Instance?.localPlayerController;
                return ReferenceEquals(player, local);
            }
            catch
            {
                return false;
            }
        }

        private static InteractionAnimationViewer ResolveViewer(PlayerControllerB player)
        {
            if (!IsLocalPlayer(player))
                return InteractionAnimationViewer.Remote;
            try
            {
                Renderer body = player?.thisPlayerModel;
                if (body != null && body.enabled &&
                    body.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly)
                {
                    return InteractionAnimationViewer.LocalThirdPerson;
                }
            }
            catch { }
            return InteractionAnimationViewer.LocalFirstPerson;
        }

        private readonly struct RigWeightEntry
        {
            private readonly Component rig;
            private readonly System.Reflection.PropertyInfo weightProperty;
            private readonly float initialWeight;

            internal RigWeightEntry(Component rig, System.Reflection.PropertyInfo weightProperty, float initialWeight)
            {
                this.rig = rig;
                this.weightProperty = weightProperty;
                this.initialWeight = initialWeight;
            }

            internal void ApplyScale(float scale)
            {
                if (rig == null)
                    return;
                try { weightProperty.SetValue(rig, initialWeight * scale, null); } catch { }
            }

            internal void Restore()
            {
                if (rig == null)
                    return;
                try { weightProperty.SetValue(rig, initialWeight, null); } catch { }
            }
        }

        private readonly struct BoneDefaultEntry
        {
            private readonly Transform bone;
            private readonly Vector3 localPosition;
            private readonly Quaternion localRotation;

            internal BoneDefaultEntry(Transform bone, Vector3 localPosition, Quaternion localRotation)
            {
                this.bone = bone;
                this.localPosition = localPosition;
                this.localRotation = localRotation;
            }

            internal void Restore()
            {
                if (bone == null)
                    return;
                bone.localPosition = localPosition;
                bone.localRotation = localRotation;
            }
        }
    }
}
