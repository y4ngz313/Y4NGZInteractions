using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.Rendering;

namespace Y4NGZInteractions.InteractionAnimationApi.Presenters
{
    /// <summary>
    /// Describes an active presenter's interaction state for custom player model synchronization.
    /// </summary>
    internal sealed class ActiveCustomSuitSessionState
    {
        internal object Owner;
        internal PlayerControllerB Player;
        internal float FirstPersonArmsWeight;
        internal float FullBodyWeight;
        internal Transform CustomArmsSourceRoot;
        internal GameObject PrimaryProp;
        internal GameObject BodyCopyProp;
        internal Transform VanillaBodyAttachBone;
        internal Transform VanillaArmsAttachBone;
        internal string AttachBonePath;
        internal Vector3 PropLocalPosition;
        internal Quaternion PropLocalRotation = CustomSuitKinematicsMath.Quat(0f, 0f, 0f, 1f);
        internal Vector3 PropBaseLocalScale = CustomSuitKinematicsMath.Vec3(1f, 1f, 1f);
    }

    /// <summary>
    /// Zero-dependency runtime adapter for third-party 3D player model frameworks
    /// (<c>ModelReplacementAPI</c>, <c>BetterLethalVRM</c>/<c>LethalVRM</c>, and generic
    /// Humanoid child rigs). Keeps reflection metadata cached once and synchronizes custom rigs,
    /// camera-safe first-person arms, third-person two-handed props, viewer resolution, and
    /// culling checks after all animation and post-animation passes complete.
    /// </summary>
    internal static class ExternalPlayerModelBridge
    {
        private const BindingFlags AllInstanceFlags =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AllStaticFlags =
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        // Standard LC bone names -> Unity HumanBodyBones (matches ModelReplacementAPI & BetterLethalVRM).
        private static readonly (string lcName, HumanBodyBones humanBone)[] BodyBoneMap =
        {
            ("spine", HumanBodyBones.Hips),
            ("spine.001", HumanBodyBones.Spine),
            ("spine.002", HumanBodyBones.Chest),
            ("spine.003", HumanBodyBones.UpperChest),
            ("spine.004", HumanBodyBones.Head),

            ("shoulder.L", HumanBodyBones.LeftShoulder),
            ("arm.L_upper", HumanBodyBones.LeftUpperArm),
            ("arm.L_lower", HumanBodyBones.LeftLowerArm),
            ("hand.L", HumanBodyBones.LeftHand),
            ("finger1.L", HumanBodyBones.LeftThumbProximal),
            ("finger1.L.001", HumanBodyBones.LeftThumbDistal),
            ("finger2.L", HumanBodyBones.LeftIndexProximal),
            ("finger2.L.001", HumanBodyBones.LeftIndexIntermediate),
            ("finger3.L", HumanBodyBones.LeftMiddleProximal),
            ("finger3.L.001", HumanBodyBones.LeftMiddleIntermediate),
            ("finger4.L", HumanBodyBones.LeftRingProximal),
            ("finger4.L.001", HumanBodyBones.LeftRingIntermediate),
            ("finger5.L", HumanBodyBones.LeftLittleProximal),
            ("finger5.L.001", HumanBodyBones.LeftLittleIntermediate),

            ("shoulder.R", HumanBodyBones.RightShoulder),
            ("arm.R_upper", HumanBodyBones.RightUpperArm),
            ("arm.R_lower", HumanBodyBones.RightLowerArm),
            ("hand.R", HumanBodyBones.RightHand),
            ("finger1.R", HumanBodyBones.RightThumbProximal),
            ("finger1.R.001", HumanBodyBones.RightThumbDistal),
            ("finger2.R", HumanBodyBones.RightIndexProximal),
            ("finger2.R.001", HumanBodyBones.RightIndexIntermediate),
            ("finger3.R", HumanBodyBones.RightMiddleProximal),
            ("finger3.R.001", HumanBodyBones.RightMiddleIntermediate),
            ("finger4.R", HumanBodyBones.RightRingProximal),
            ("finger4.R.001", HumanBodyBones.RightRingIntermediate),
            ("finger5.R", HumanBodyBones.RightLittleProximal),
            ("finger5.R.001", HumanBodyBones.RightLittleIntermediate),

            ("thigh.L", HumanBodyBones.LeftUpperLeg),
            ("shin.L", HumanBodyBones.LeftLowerLeg),
            ("foot.L", HumanBodyBones.LeftFoot),
            ("toe.L", HumanBodyBones.LeftToes),
            ("thigh.R", HumanBodyBones.RightUpperLeg),
            ("shin.R", HumanBodyBones.RightLowerLeg),
            ("foot.R", HumanBodyBones.RightFoot),
            ("toe.R", HumanBodyBones.RightToes)
        };

        private static readonly string[] ArmChainBoneNames =
        {
            "shoulder.L", "arm.L_upper", "arm.L_lower", "hand.L",
            "finger1.L", "finger1.L.001", "finger2.L", "finger2.L.001",
            "finger3.L", "finger3.L.001", "finger4.L", "finger4.L.001",
            "finger5.L", "finger5.L.001",
            "shoulder.R", "arm.R_upper", "arm.R_lower", "hand.R",
            "finger1.R", "finger1.R.001", "finger2.R", "finger2.R.001",
            "finger3.R", "finger3.R.001", "finger4.R", "finger4.R.001",
            "finger5.R", "finger5.R.001"
        };

        private static readonly string[] SubUpperArmChainBoneNames =
        {
            "arm.L_lower", "hand.L",
            "finger1.L", "finger1.L.001", "finger2.L", "finger2.L.001",
            "finger3.L", "finger3.L.001", "finger4.L", "finger4.L.001",
            "finger5.L", "finger5.L.001",
            "arm.R_lower", "hand.R",
            "finger1.R", "finger1.R.001", "finger2.R", "finger2.R.001",
            "finger3.R", "finger3.R.001", "finger4.R", "finger4.R.001",
            "finger5.R", "finger5.R.001"
        };

        private static readonly string[] FingerBoneNames =
        {
            "finger1.L", "finger1.L.001", "finger2.L", "finger2.L.001",
            "finger3.L", "finger3.L.001", "finger4.L", "finger4.L.001",
            "finger5.L", "finger5.L.001",
            "finger1.R", "finger1.R.001", "finger2.R", "finger2.R.001",
            "finger3.R", "finger3.R.001", "finger4.R", "finger4.R.001",
            "finger5.R", "finger5.R.001"
        };

        private static readonly List<ActiveCustomSuitSessionState> ActiveStates =
            new List<ActiveCustomSuitSessionState>();
        private static readonly Dictionary<PlayerControllerB, PlayerCustomModelTracker> Trackers =
            new Dictionary<PlayerControllerB, PlayerCustomModelTracker>();
        private static readonly List<PlayerControllerB> DeadTrackerKeys =
            new List<PlayerControllerB>();

        private const int MrapiArmsLayer = 4;
        private const int MrapiInvisibleLayer = 31;

        // Cached reflection handles for ModelReplacementAPI & BetterLethalVRM.
        private static bool reflectionResolved;
        private static Type mrBodyReplacementBaseType;
        private static Type mrViewStateManagerType;
        private static Type mrRotationOffsetType;
        private static FieldInfo mrReplacementModelField;
        private static FieldInfo mrReplacementShadowField;
        private static FieldInfo mrReplacementViewModelField;
        private static FieldInfo mrIsActiveField;
        private static PropertyInfo mrAvatarProp;
        private static PropertyInfo mrShadowAvatarProp;
        private static PropertyInfo mrViewModelAvatarProp;
        private static FieldInfo mrCosmeticManagerField;
        private static MethodInfo mrAvatarUpdateMethod;
        private static MethodInfo mrViewModelUpdateMethod;
        private static MethodInfo mrViewModelUpdateDirectMethod;
        private static MethodInfo mrCosmeticUpdateMethod;
        private static MethodInfo mrGetViewStateMethod;
        private static FieldInfo mrRotationOffsetQuatField;

        private static Type betterVrmManagerType;
        private static FieldInfo betterVrmInstancesField;
        private static FieldInfo betterVrmInstanceObjField;
        private static FieldInfo betterVrmRenderersField;
        private static MethodInfo betterVrmAnimateMethod;

        internal static int ActiveSessionCount => ActiveStates.Count;

        internal static void RegisterOrUpdateSession(ActiveCustomSuitSessionState state)
        {
            if (state?.Owner == null)
                return;

            for (int i = 0; i < ActiveStates.Count; i++)
            {
                if (ReferenceEquals(ActiveStates[i].Owner, state.Owner))
                {
                    ActiveStates[i] = state;
                    RefreshRunnerState();
                    return;
                }
            }

            ActiveStates.Add(state);
            RefreshRunnerState();
        }

        internal static void UnregisterSession(object owner)
        {
            if (owner == null)
                return;

            PlayerControllerB releasedPlayer = null;
            for (int i = ActiveStates.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(ActiveStates[i].Owner, owner))
                {
                    if (ReferenceEquals(releasedPlayer, null))
                        releasedPlayer = ActiveStates[i].Player;
                    ActiveStates.RemoveAt(i);
                }
            }

            if (!ReferenceEquals(releasedPlayer, null) &&
                !HasActiveSessionForPlayer(releasedPlayer) &&
                Trackers.TryGetValue(releasedPlayer, out PlayerCustomModelTracker tracker) &&
                tracker != null)
            {
                try
                {
                    tracker.RestoreOnSessionEnd();
                }
                catch
                {
                }
            }

            RefreshRunnerState();
        }

        internal static void RefreshRunnerState()
        {
            bool shouldRun = CustomSuitSettings.EnableCompatibility &&
                (ActiveStates.Count > 0 || ExitPoseBlend.LiveCount > 0);
            ExternalModelSyncRunner.SetRunning(shouldRun);
        }

        internal static void Shutdown()
        {
            foreach (KeyValuePair<PlayerControllerB, PlayerCustomModelTracker> kvp in Trackers)
            {
                try
                {
                    kvp.Value?.RestoreAllBindLocalPositions();
                }
                catch
                {
                }
            }

            ActiveStates.Clear();
            Trackers.Clear();
            DeadTrackerKeys.Clear();
            ExternalModelSyncRunner.SetRunning(false);
        }

        internal static bool HasActiveCustomModel(PlayerControllerB player)
        {
            if (!CustomSuitSettings.EnableCompatibility || ReferenceEquals(player, null))
                return false;

            try
            {
                if (player == null)
                    return false;
                PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
                return tracker != null && tracker.HasActiveBodyModel;
            }
            catch
            {
                return false;
            }
        }

        internal static bool HasActiveCustomViewModel(PlayerControllerB player)
        {
            if (!CustomSuitSettings.EnableCompatibility || ReferenceEquals(player, null))
                return false;

            try
            {
                if (player == null)
                    return false;
                PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
                return tracker != null && tracker.HasActiveViewModel;
            }
            catch
            {
                return false;
            }
        }

        internal static void EnforceCustomViewModelHidesVanillaArms(PlayerControllerB player)
        {
            if (!CustomSuitSettings.EnableCompatibility || ReferenceEquals(player, null))
                return;

            try
            {
                if (player == null)
                    return;
                PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
                tracker?.EnforceVanillaArmsHiddenForCustomViewModel();
            }
            catch
            {
            }
        }

        internal static int ResolveFirstPersonPropLayer(PlayerControllerB player, int fallbackLayer)
        {
            if (!CustomSuitSettings.EnableCompatibility || ReferenceEquals(player, null))
                return fallbackLayer;

            try
            {
                if (player == null)
                    return fallbackLayer;
                PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
                if (tracker == null || !tracker.HasActiveViewModel)
                    return fallbackLayer;

                tracker.EnforceVanillaArmsHiddenForCustomViewModel();
                if (fallbackLayer != MrapiInvisibleLayer)
                    return fallbackLayer;

                return tracker.ResolveViewModelVisibleLayer(MrapiArmsLayer);
            }
            catch
            {
                return fallbackLayer;
            }
        }

        /// <summary>
        /// Immediately synchronizes an active custom first-person viewmodel (<c>replacementViewModel</c>)
        /// from <paramref name="player"/>'s live <c>thisPlayerModelArms</c> / <c>playerModelArmsMetarig</c>
        /// (invoking <c>ViewModelUpdater.UpdateViewModel</c> and re-copying all 20 finger bones) so
        /// live-body weapon poses and post-animator finger grips land on the very same frame.
        /// </summary>
        internal static bool SyncCustomViewModelFromVanillaArms(PlayerControllerB player)
        {
            if (!CustomSuitSettings.EnableCompatibility || ReferenceEquals(player, null))
                return false;

            try
            {
                if (player == null || player.isPlayerDead)
                    return false;

                PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
                if (tracker == null || !tracker.HasActiveViewModel)
                    return false;

                ActiveCustomSuitSessionState activeState = FindActiveSessionForPlayer(player);
                tracker.SyncViewModelFromVanillaArmsNow(activeState);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Synchronizes the external custom avatar (and all 20 mapped finger bones) from
        /// <paramref name="player"/>'s current <c>ScavengerModel/metarig</c> body pose.
        /// </summary>
        internal static bool TrySyncExternalAvatar(PlayerControllerB player)
        {
            if (!CustomSuitSettings.EnableCompatibility || ReferenceEquals(player, null))
                return false;

            try
            {
                if (player == null || player.isPlayerDead)
                    return false;

                PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
                if (tracker == null || (!tracker.HasActiveBodyModel && !tracker.HasActiveViewModel))
                    return false;

                tracker.SyncFromVanillaSkeleton();
                ActiveCustomSuitSessionState activeState = FindActiveSessionForPlayer(player);
                if (activeState != null)
                    tracker.ApplySessionAdaptations(activeState);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryResolveViewer(
            PlayerControllerB player,
            out InteractionAnimationViewer viewer)
        {
            viewer = InteractionAnimationViewer.LocalFirstPerson;
            if (!CustomSuitSettings.EnableCompatibility || player == null)
                return false;

            bool isLocal = IsLocalPlayer(player);
            if (!isLocal)
            {
                viewer = InteractionAnimationViewer.Remote;
                return true;
            }

            PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
            if (tracker == null || !tracker.HasActiveBodyModel)
                return false;

            viewer = tracker.IsLocalThirdPerson()
                ? InteractionAnimationViewer.LocalThirdPerson
                : InteractionAnimationViewer.LocalFirstPerson;
            return true;
        }

        internal static bool IsAnyCustomBodyRendererVisible(PlayerControllerB player)
        {
            if (!CustomSuitSettings.EnableCompatibility || player == null)
                return false;

            PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
            return tracker != null && tracker.HasActiveBodyModel && tracker.IsAnyBodyRendererVisible();
        }

        internal static bool TryEvaluateBodyRenderedForCamera(
            PlayerControllerB player,
            Camera camera,
            out bool rendered,
            out int activeLayer)
        {
            rendered = false;
            activeLayer = 0;
            if (!CustomSuitSettings.EnableCompatibility || player == null || camera == null)
                return false;

            PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
            if (tracker == null || !tracker.HasActiveBodyModel)
                return false;

            rendered = tracker.IsRenderedByCamera(camera, out activeLayer);
            return true;
        }

        /// <summary>
        /// Runs at <c>LateUpdate</c> order <c>31500</c> after all animators, default LateUpdates,
        /// and <see cref="PostAnimationCallbackRunner"/> (<c>31000</c>) have completed.
        /// </summary>
        internal static void SyncAllActivePlayers()
        {
            if (!CustomSuitSettings.EnableCompatibility)
                return;

            PruneDeadTrackers();

            // 1. Sync active interaction sessions.
            for (int i = 0; i < ActiveStates.Count; i++)
            {
                ActiveCustomSuitSessionState state = ActiveStates[i];
                if (state?.Player == null || state.Player.isPlayerDead)
                    continue;

                try
                {
                    PlayerCustomModelTracker tracker = GetOrUpdateTracker(state.Player);
                    if (tracker == null || (!tracker.HasActiveBodyModel && !tracker.HasActiveViewModel))
                        continue;

                    tracker.SyncFromVanillaSkeleton();
                    tracker.ApplySessionAdaptations(state);
                }
                catch
                {
                }
            }

            // 2. Also keep custom models synced during post-stop 0.2s smooth exit pose blends for
            //    players who no longer have an active session entry.
            if (ExitPoseBlend.LiveCount > 0 && StartOfRound.Instance?.allPlayerScripts != null)
            {
                PlayerControllerB[] allPlayers = StartOfRound.Instance.allPlayerScripts;
                for (int p = 0; p < allPlayers.Length; p++)
                {
                    PlayerControllerB player = allPlayers[p];
                    if (player == null || !player.isPlayerControlled || HasActiveSessionForPlayer(player))
                        continue;

                    try
                    {
                        PlayerCustomModelTracker tracker = GetOrUpdateTracker(player);
                        if (tracker != null && (tracker.HasActiveBodyModel || tracker.HasActiveViewModel))
                            tracker.SyncFromVanillaSkeleton();
                    }
                    catch
                    {
                    }
                }
            }
        }

        /// <summary>
        /// Re-copies finger bone rotations in <c>Application.onBeforeRender</c> so consumers that
        /// enforce grip finger poses in <c>onBeforeRender</c> (such as weapon finger-pose tables)
        /// carry cleanly onto both first-person custom viewmodels and third-person custom bodies.
        /// </summary>
        internal static void SyncBeforeRenderFingers()
        {
            if (!CustomSuitSettings.EnableCompatibility || ActiveStates.Count == 0)
                return;

            for (int i = 0; i < ActiveStates.Count; i++)
            {
                ActiveCustomSuitSessionState state = ActiveStates[i];
                if (state?.Player == null || state.Player.isPlayerDead)
                    continue;

                try
                {
                    if (Trackers.TryGetValue(state.Player, out PlayerCustomModelTracker tracker) && tracker != null)
                        tracker.SyncFingersOnly(state);
                }
                catch
                {
                }
            }
        }

        private static ActiveCustomSuitSessionState FindActiveSessionForPlayer(PlayerControllerB player)
        {
            for (int i = ActiveStates.Count - 1; i >= 0; i--)
            {
                ActiveCustomSuitSessionState candidate = ActiveStates[i];
                if (ReferenceEquals(candidate?.Player, player))
                    return candidate;
            }
            return null;
        }

        private static bool HasActiveSessionForPlayer(PlayerControllerB player)
        {
            return FindActiveSessionForPlayer(player) != null;
        }

        private static void PruneDeadTrackers()
        {
            if (Trackers.Count == 0)
                return;

            DeadTrackerKeys.Clear();
            foreach (KeyValuePair<PlayerControllerB, PlayerCustomModelTracker> kvp in Trackers)
            {
                if (kvp.Key == null)
                    DeadTrackerKeys.Add(kvp.Key);
            }

            for (int i = 0; i < DeadTrackerKeys.Count; i++)
                Trackers.Remove(DeadTrackerKeys[i]);
            DeadTrackerKeys.Clear();
        }

        private static PlayerCustomModelTracker GetOrUpdateTracker(PlayerControllerB player)
        {
            if (player == null)
                return null;

            EnsureReflectionResolved();

            if (!Trackers.TryGetValue(player, out PlayerCustomModelTracker tracker))
            {
                tracker = new PlayerCustomModelTracker(player);
                Trackers[player] = tracker;
            }

            tracker.Refresh();
            return tracker;
        }

        private static void EnsureReflectionResolved()
        {
            if (reflectionResolved)
                return;
            reflectionResolved = true;

            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    Assembly asm = assemblies[i];
                    string asmName = asm.GetName().Name ?? string.Empty;

                    if (mrBodyReplacementBaseType == null &&
                        asmName.IndexOf("ModelReplacementAPI", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        mrBodyReplacementBaseType = asm.GetType("ModelReplacement.BodyReplacementBase", false);
                        mrViewStateManagerType = asm.GetType("ModelReplacement.ViewStateManager", false);
                        mrRotationOffsetType =
                            asm.GetType("ModelReplacement.AvatarBodyUpdater.RotationOffset", false) ??
                            asm.GetType("ModelReplacement.Scripts.RotationOffset", false);

                        if (mrBodyReplacementBaseType != null)
                        {
                            mrReplacementModelField = mrBodyReplacementBaseType.GetField("replacementModel", AllInstanceFlags);
                            mrReplacementShadowField = mrBodyReplacementBaseType.GetField("replacementModelShadow", AllInstanceFlags);
                            mrReplacementViewModelField = mrBodyReplacementBaseType.GetField("replacementViewModel", AllInstanceFlags);
                            mrIsActiveField = mrBodyReplacementBaseType.GetField("IsActive", AllInstanceFlags);
                            mrAvatarProp = mrBodyReplacementBaseType.GetProperty("avatar", AllInstanceFlags);
                            mrShadowAvatarProp = mrBodyReplacementBaseType.GetProperty("shadowAvatar", AllInstanceFlags);
                            mrViewModelAvatarProp = mrBodyReplacementBaseType.GetProperty("viewModelAvatar", AllInstanceFlags);
                            mrCosmeticManagerField = mrBodyReplacementBaseType.GetField("cosmeticManager", AllInstanceFlags);

                            Type avatarUpdaterType = asm.GetType("ModelReplacement.AvatarBodyUpdater.AvatarUpdater", false);
                            mrAvatarUpdateMethod = avatarUpdaterType?.GetMethod("Update", AllInstanceFlags, null, Type.EmptyTypes, null);

                            Type vmUpdaterType = asm.GetType("ModelReplacement.Scripts.Player.ViewModelUpdater", false);
                            mrViewModelUpdateMethod = vmUpdaterType?.GetMethod("Update", AllInstanceFlags, null, Type.EmptyTypes, null);
                            mrViewModelUpdateDirectMethod = vmUpdaterType?.GetMethod("UpdateViewModel", AllInstanceFlags, null, Type.EmptyTypes, null);

                            Type cosmeticMgrType = asm.GetType("ModelReplacement.Monobehaviors.MoreCompanyCosmeticManager", false);
                            mrCosmeticUpdateMethod = cosmeticMgrType?.GetMethod("UpdateModelReplacement", AllInstanceFlags, null, Type.EmptyTypes, null);
                        }

                        if (mrViewStateManagerType != null)
                        {
                            mrGetViewStateMethod = mrViewStateManagerType.GetMethod("GetViewState", AllInstanceFlags, null, Type.EmptyTypes, null);
                        }

                        if (mrRotationOffsetType != null)
                        {
                            mrRotationOffsetQuatField = mrRotationOffsetType.GetField("offset", AllInstanceFlags);
                        }
                    }

                    if (betterVrmManagerType == null &&
                        asmName.IndexOf("BetterLethalVRM", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        betterVrmManagerType = asm.GetType("OomJan.BetterLethalVRM.BetterLethalVRMManager", false);
                        Type vrmInstanceType = asm.GetType("OomJan.BetterLethalVRM.BetterLethalVRMInstance", false);
                        if (betterVrmManagerType != null)
                        {
                            betterVrmInstancesField = betterVrmManagerType.GetField("Instances", AllInstanceFlags);
                            betterVrmAnimateMethod = betterVrmManagerType.GetMethod("AnimateBonePairs", AllInstanceFlags, null, Type.EmptyTypes, null);
                        }
                        if (vrmInstanceType != null)
                        {
                            betterVrmInstanceObjField = vrmInstanceType.GetField("Vrm10Instance", AllInstanceFlags);
                            betterVrmRenderersField = vrmInstanceType.GetField("Renderers", AllInstanceFlags);
                        }
                    }
                }
            }
            catch
            {
            }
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

        internal static bool TryMapBoneNameToHumanBone(string boneNameOrPath, out HumanBodyBones humanBone, out bool isLeftHand, out bool isRightHand)
        {
            humanBone = HumanBodyBones.LastBone;
            isLeftHand = false;
            isRightHand = false;
            if (string.IsNullOrWhiteSpace(boneNameOrPath))
                return false;

            string leaf = boneNameOrPath;
            int slash = leaf.LastIndexOf('/');
            if (slash >= 0 && slash + 1 < leaf.Length)
                leaf = leaf.Substring(slash + 1);

            if (string.Equals(leaf, "ServerItemHolder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(leaf, "LocalItemHolder", StringComparison.OrdinalIgnoreCase))
            {
                humanBone = HumanBodyBones.RightHand;
                isRightHand = true;
                return true;
            }

            for (int i = 0; i < BodyBoneMap.Length; i++)
            {
                if (string.Equals(BodyBoneMap[i].lcName, leaf, StringComparison.OrdinalIgnoreCase))
                {
                    humanBone = BodyBoneMap[i].humanBone;
                    isLeftHand = humanBone == HumanBodyBones.LeftHand;
                    isRightHand = humanBone == HumanBodyBones.RightHand;
                    return true;
                }
            }

            return false;
        }

        private sealed class CustomAvatarRigCache
        {
            internal readonly GameObject Root;
            internal readonly Animator Animator;
            internal readonly Renderer[] Renderers;
            internal readonly Dictionary<string, (Transform bone, Quaternion rotOffset, Vector3 bindLocalPos)> BonesByLcName =
                new Dictionary<string, (Transform bone, Quaternion rotOffset, Vector3 bindLocalPos)>(StringComparer.Ordinal);
            internal readonly Dictionary<HumanBodyBones, (Transform bone, Quaternion rotOffset, Vector3 bindLocalPos)> BonesByHuman =
                new Dictionary<HumanBodyBones, (Transform bone, Quaternion rotOffset, Vector3 bindLocalPos)>();
            internal readonly List<(Transform interBone, Transform distalBone, Quaternion distalRestLocal, Vector3 distalBindLocalPos, bool isLeft)> DistalFingerLinks =
                new List<(Transform interBone, Transform distalBone, Quaternion distalRestLocal, Vector3 distalBindLocalPos, bool isLeft)>();
            internal readonly float HeightScaleRatio;

            private readonly bool hasLeftWristBind;
            private readonly Vector3 leftLocalLowerToHandAxis;
            private readonly Quaternion leftHandInLowerBindRot;
            private readonly bool hasRightWristBind;
            private readonly Vector3 rightLocalLowerToHandAxis;
            private readonly Quaternion rightHandInLowerBindRot;

            internal CustomAvatarRigCache(
                GameObject root,
                Transform firstPersonSpine003 = null,
                Dictionary<string, Transform> firstPersonArmsBones = null)
            {
                Root = root;
                Animator = root != null ? root.GetComponentInChildren<Animator>(true) : null;
                Renderers = root != null ? root.GetComponentsInChildren<Renderer>(true) : Array.Empty<Renderer>();
                HeightScaleRatio = 1f;

                for (int i = 0; i < Renderers.Length; i++)
                {
                    if (Renderers[i] is SkinnedMeshRenderer smr)
                        smr.updateWhenOffscreen = true;
                }

                if (Animator == null || !Animator.isHuman)
                    return;

                bool hasUpperChest = Animator.GetBoneTransform(HumanBodyBones.UpperChest) != null;
                for (int i = 0; i < BodyBoneMap.Length; i++)
                {
                    string lcName = BodyBoneMap[i].lcName;
                    HumanBodyBones human = BodyBoneMap[i].humanBone;
                    Transform mapped = null;

                    if (lcName == "spine.002")
                    {
                        mapped = hasUpperChest ? Animator.GetBoneTransform(HumanBodyBones.Chest) : null;
                    }
                    else if (lcName == "spine.003")
                    {
                        mapped = hasUpperChest
                            ? Animator.GetBoneTransform(HumanBodyBones.UpperChest)
                            : Animator.GetBoneTransform(HumanBodyBones.Chest);
                    }
                    else
                    {
                        mapped = Animator.GetBoneTransform(human);
                        if (mapped == null && lcName == "spine.004")
                            mapped = Animator.GetBoneTransform(HumanBodyBones.Neck);
                    }

                    if (mapped == null)
                        continue;

                    Quaternion rotOffset = ReadRotationOffset(mapped);
                    Vector3 bindLocalPos = mapped.localPosition;
                    BonesByLcName[lcName] = (mapped, rotOffset, bindLocalPos);
                    if (!BonesByHuman.ContainsKey(human))
                        BonesByHuman[human] = (mapped, rotOffset, bindLocalPos);
                }

                RegisterDistalFingerLink(Animator, HumanBodyBones.LeftIndexIntermediate, HumanBodyBones.LeftIndexDistal, isLeft: true);
                RegisterDistalFingerLink(Animator, HumanBodyBones.LeftMiddleIntermediate, HumanBodyBones.LeftMiddleDistal, isLeft: true);
                RegisterDistalFingerLink(Animator, HumanBodyBones.LeftRingIntermediate, HumanBodyBones.LeftRingDistal, isLeft: true);
                RegisterDistalFingerLink(Animator, HumanBodyBones.LeftLittleIntermediate, HumanBodyBones.LeftLittleDistal, isLeft: true);
                RegisterDistalFingerLink(Animator, HumanBodyBones.RightIndexIntermediate, HumanBodyBones.RightIndexDistal, isLeft: false);
                RegisterDistalFingerLink(Animator, HumanBodyBones.RightMiddleIntermediate, HumanBodyBones.RightMiddleDistal, isLeft: false);
                RegisterDistalFingerLink(Animator, HumanBodyBones.RightRingIntermediate, HumanBodyBones.RightRingDistal, isLeft: false);
                RegisterDistalFingerLink(Animator, HumanBodyBones.RightLittleIntermediate, HumanBodyBones.RightLittleDistal, isLeft: false);

                Transform head = Animator.GetBoneTransform(HumanBodyBones.Head);
                Transform footL = Animator.GetBoneTransform(HumanBodyBones.LeftFoot);
                if (head != null && footL != null)
                {
                    float avatarH = Mathf.Abs(head.position.y - footL.position.y);
                    if (avatarH > 0.15f)
                        HeightScaleRatio = Mathf.Clamp(avatarH / 1.75f, 0.35f, 2.5f);
                }

                hasLeftWristBind = TryCaptureWristTwistBind(
                    "arm.L_lower",
                    "hand.L",
                    out leftLocalLowerToHandAxis,
                    out leftHandInLowerBindRot);
                hasRightWristBind = TryCaptureWristTwistBind(
                    "arm.R_lower",
                    "hand.R",
                    out rightLocalLowerToHandAxis,
                    out rightHandInLowerBindRot);

                if (firstPersonSpine003 != null && firstPersonArmsBones != null)
                {
                    CalibrateFirstPersonShoulder("shoulder.L", HumanBodyBones.LeftShoulder, firstPersonSpine003, firstPersonArmsBones);
                    CalibrateFirstPersonShoulder("shoulder.R", HumanBodyBones.RightShoulder, firstPersonSpine003, firstPersonArmsBones);
                }
            }

            internal bool TryGetWristTwistBind(
                bool isLeft,
                out Vector3 localLowerToHandAxis,
                out Quaternion handInLowerBindRot)
            {
                if (isLeft)
                {
                    localLowerToHandAxis = leftLocalLowerToHandAxis;
                    handInLowerBindRot = leftHandInLowerBindRot;
                    return hasLeftWristBind;
                }

                localLowerToHandAxis = rightLocalLowerToHandAxis;
                handInLowerBindRot = rightHandInLowerBindRot;
                return hasRightWristBind;
            }

            private bool TryCaptureWristTwistBind(
                string lowerKey,
                string handKey,
                out Vector3 localLowerToHandAxis,
                out Quaternion handInLowerBindRot)
            {
                localLowerToHandAxis = Vector3.zero;
                handInLowerBindRot = Quaternion.identity;

                if (!BonesByLcName.TryGetValue(lowerKey, out var lower) || lower.bone == null ||
                    !BonesByLcName.TryGetValue(handKey, out var hand) || hand.bone == null)
                {
                    return false;
                }

                if (hand.bindLocalPos.sqrMagnitude <= 1e-8f)
                    return false;

                localLowerToHandAxis = hand.bindLocalPos.normalized;
                if (!TryExtractRelativeBindRotationFromMesh(lower.bone, hand.bone, out handInLowerBindRot))
                    handInLowerBindRot = Quaternion.Inverse(lower.rotOffset) * hand.rotOffset;

                return true;
            }

            private void CalibrateFirstPersonShoulder(
                string shoulderKey,
                HumanBodyBones humanShoulder,
                Transform firstPersonSpine003,
                Dictionary<string, Transform> firstPersonArmsBones)
            {
                if (!BonesByLcName.TryGetValue("spine.003", out var uc) || uc.bone == null ||
                    !BonesByLcName.TryGetValue(shoulderKey, out var sh) || sh.bone == null ||
                    !firstPersonArmsBones.TryGetValue(shoulderKey, out Transform srcSh) || srcSh == null)
                {
                    return;
                }

                if (!TryExtractRelativeBindRotationFromMesh(uc.bone, sh.bone, out Quaternion shInUcBind))
                    shInUcBind = Quaternion.Inverse(uc.rotOffset) * sh.rotOffset;

                Quaternion calibrated = CustomSuitKinematicsMath.CalibrateFirstPersonShoulderOffset(
                    firstPersonSpine003.rotation,
                    uc.rotOffset,
                    srcSh.rotation,
                    sh.rotOffset,
                    shInUcBind);

                BonesByLcName[shoulderKey] = (sh.bone, calibrated, sh.bindLocalPos);
                BonesByHuman[humanShoulder] = (sh.bone, calibrated, sh.bindLocalPos);
            }

            private bool TryExtractRelativeBindRotationFromMesh(
                Transform parentBone,
                Transform childBone,
                out Quaternion childInParentBindRot)
            {
                childInParentBindRot = Quaternion.identity;
                if (Renderers == null || parentBone == null || childBone == null)
                    return false;

                for (int r = 0; r < Renderers.Length; r++)
                {
                    if (!(Renderers[r] is SkinnedMeshRenderer smr) || smr == null)
                        continue;

                    Mesh mesh = smr.sharedMesh;
                    Transform[] bones = smr.bones;
                    if (mesh == null || bones == null || bones.Length == 0)
                        continue;

                    int pIdx = -1;
                    int cIdx = -1;
                    for (int b = 0; b < bones.Length; b++)
                    {
                        if (pIdx < 0 && ReferenceEquals(bones[b], parentBone))
                            pIdx = b;
                        if (cIdx < 0 && ReferenceEquals(bones[b], childBone))
                            cIdx = b;
                        if (pIdx >= 0 && cIdx >= 0)
                            break;
                    }

                    if (pIdx < 0 || cIdx < 0)
                        continue;

                    Matrix4x4[] bindposes = mesh.bindposes;
                    if (bindposes == null || pIdx >= bindposes.Length || cIdx >= bindposes.Length)
                        continue;

                    // bindposes[i] = bone_i_bind.worldToLocal * meshRoot_bind.localToWorld,
                    // so bindposes[parent] * bindposes[child].inverse == parent_bind^-1 * child_bind.
                    Matrix4x4 rel = bindposes[pIdx] * bindposes[cIdx].inverse;
                    Vector3 fwd = new Vector3(rel.m02, rel.m12, rel.m22);
                    Vector3 up = new Vector3(rel.m01, rel.m11, rel.m21);
                    if (fwd.sqrMagnitude <= 1e-8f || up.sqrMagnitude <= 1e-8f)
                        continue;

                    childInParentBindRot = Quaternion.LookRotation(fwd.normalized, up.normalized);
                    return true;
                }

                return false;
            }

            internal void RestoreArmChainBindLocalPositions()
            {
                RestoreNamedBindLocalPositions(ArmChainBoneNames);
                RestoreDistalFingerBindLocalPositions();
            }

            internal void RestoreSubUpperArmBindLocalPositions()
            {
                RestoreNamedBindLocalPositions(SubUpperArmChainBoneNames);
                RestoreDistalFingerBindLocalPositions();
            }

            private void RestoreNamedBindLocalPositions(string[] lcNames)
            {
                if (Root == null || BonesByLcName.Count == 0)
                    return;

                for (int i = 0; i < lcNames.Length; i++)
                {
                    if (BonesByLcName.TryGetValue(lcNames[i], out var entry) && entry.bone != null)
                        entry.bone.localPosition = entry.bindLocalPos;
                }
            }

            private void RestoreDistalFingerBindLocalPositions()
            {
                for (int i = 0; i < DistalFingerLinks.Count; i++)
                {
                    var link = DistalFingerLinks[i];
                    if (link.distalBone != null)
                        link.distalBone.localPosition = link.distalBindLocalPos;
                }
            }

            private void RegisterDistalFingerLink(
                Animator animator,
                HumanBodyBones interHuman,
                HumanBodyBones distalHuman,
                bool isLeft)
            {
                Transform interBone = animator.GetBoneTransform(interHuman);
                Transform distalBone = animator.GetBoneTransform(distalHuman);
                if (interBone != null && distalBone != null && ReferenceEquals(distalBone.parent, interBone))
                    DistalFingerLinks.Add((interBone, distalBone, distalBone.localRotation, distalBone.localPosition, isLeft));
            }

            private static Quaternion ReadRotationOffset(Transform bone)
            {
                if (bone == null || mrRotationOffsetType == null || mrRotationOffsetQuatField == null)
                    return Quaternion.identity;

                try
                {
                    Component comp = bone.GetComponent(mrRotationOffsetType);
                    if (comp != null && mrRotationOffsetQuatField.GetValue(comp) is Quaternion q)
                        return q;
                }
                catch
                {
                }
                return Quaternion.identity;
            }
        }

        private sealed class PlayerCustomModelTracker
        {
            private readonly PlayerControllerB player;
            private readonly Dictionary<string, Transform> vanillaBodyBones =
                new Dictionary<string, Transform>(StringComparer.Ordinal);
            private readonly Dictionary<string, Transform> vanillaArmsBones =
                new Dictionary<string, Transform>(StringComparer.Ordinal);

            private Transform cachedBodyRoot;
            private Transform cachedArmsRoot;
            private Transform bodySpine003;
            private Transform armsSpine003;

            private Component mrBodyComponent;
            private Component mrViewStateComponent;
            private Component betterVrmManager;
            private object betterVrmEntry;

            private CustomAvatarRigCache bodyRig;
            private CustomAvatarRigCache shadowRig;
            private CustomAvatarRigCache viewModelRig;
            private int lastRefreshFrame = -1;

            // Reusable lookup cache when driving from a DedicatedLocalViewmodel root.
            private Transform cachedDedicatedRoot;
            private readonly Dictionary<string, Transform> dedicatedArmsBones =
                new Dictionary<string, Transform>(StringComparer.Ordinal);

            internal PlayerCustomModelTracker(PlayerControllerB player)
            {
                this.player = player;
            }

            internal bool HasActiveBodyModel => bodyRig != null && bodyRig.Root != null;

            internal bool HasActiveViewModel => viewModelRig != null && viewModelRig.Root != null;

            internal void EnforceVanillaArmsHiddenForCustomViewModel()
            {
                if (!HasActiveViewModel || mrBodyComponent == null || !IsLocalPlayer(player))
                    return;

                try
                {
                    SkinnedMeshRenderer vanillaArms = player.thisPlayerModelArms;
                    if (vanillaArms != null && vanillaArms.gameObject.layer != MrapiInvisibleLayer)
                        vanillaArms.gameObject.layer = MrapiInvisibleLayer;
                }
                catch
                {
                }
            }

            internal int ResolveViewModelVisibleLayer(int defaultLayer)
            {
                Renderer[] renderers = viewModelRig?.Renderers;
                if (renderers != null)
                {
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        Renderer r = renderers[i];
                        if (r != null && r.gameObject.layer != MrapiInvisibleLayer)
                            return r.gameObject.layer;
                    }
                }
                return defaultLayer;
            }

            internal void RestoreAllBindLocalPositions()
            {
                bodyRig?.RestoreArmChainBindLocalPositions();
                shadowRig?.RestoreArmChainBindLocalPositions();
                viewModelRig?.RestoreArmChainBindLocalPositions();
            }

            internal void RestoreOnSessionEnd()
            {
                RestoreAllBindLocalPositions();
                if (player != null && !player.isPlayerDead)
                    SyncFromVanillaSkeleton();
            }

            internal void SyncViewModelFromVanillaArmsNow(ActiveCustomSuitSessionState state)
            {
                if (!HasActiveViewModel || !IsLocalPlayer(player))
                    return;

                EnforceVanillaArmsHiddenForCustomViewModel();
                viewModelRig.RestoreArmChainBindLocalPositions();

                if (mrBodyComponent != null)
                {
                    try
                    {
                        object vmAvatar = mrViewModelAvatarProp?.GetValue(mrBodyComponent, null);
                        if (vmAvatar != null)
                        {
                            MethodInfo updateMethod = mrViewModelUpdateDirectMethod ?? mrViewModelUpdateMethod;
                            updateMethod?.Invoke(vmAvatar, null);
                        }
                    }
                    catch
                    {
                    }
                }

                Transform dedicatedRoot = state?.CustomArmsSourceRoot;
                Dictionary<string, Transform> fpSourceMap = ResolveActiveArmsBoneMap(dedicatedRoot);
                if (fpSourceMap.Count == 0)
                {
                    viewModelRig.RestoreSubUpperArmBindLocalPositions();
                    return;
                }

                if (dedicatedRoot != null)
                {
                    CopyArmRotationsToViewModel(viewModelRig, fpSourceMap);
                }
                else
                {
                    CopyHandFingerRotations(viewModelRig, fpSourceMap, isLeft: true);
                    CopyHandFingerRotations(viewModelRig, fpSourceMap, isLeft: false);
                }

                float fpWeight = state != null ? Mathf.Clamp01(state.FirstPersonArmsWeight) : 0f;
                if (CustomSuitKinematicsMath.ShouldStabilizeFirstPersonArms(CustomSuitSettings.StabilizeFirstPersonArms, fpWeight) &&
                    player.gameplayCamera != null)
                {
                    bool lockHandToVanilla = state?.PrimaryProp != null;
                    StabilizeFirstPersonViewModelArm(
                        viewModelRig,
                        fpSourceMap,
                        player.gameplayCamera.transform,
                        isLeft: true,
                        fpWeight,
                        lockHandToVanilla);
                    StabilizeFirstPersonViewModelArm(
                        viewModelRig,
                        fpSourceMap,
                        player.gameplayCamera.transform,
                        isLeft: false,
                        fpWeight,
                        lockHandToVanilla);
                }
                else
                {
                    if (mrBodyComponent == null)
                        viewModelRig.RestoreArmChainBindLocalPositions();
                    else
                        viewModelRig.RestoreSubUpperArmBindLocalPositions();
                }
            }

            internal void Refresh()
            {
                int frame = Time.frameCount;
                if (frame == lastRefreshFrame)
                    return;
                lastRefreshFrame = frame;

                RefreshVanillaBoneLookup();
                RefreshModelReplacementApi();
                if (!HasActiveBodyModel)
                    RefreshBetterLethalVrm();
            }

            internal bool IsLocalThirdPerson()
            {
                if (mrViewStateComponent != null && mrGetViewStateMethod != null)
                {
                    try
                    {
                        object stateVal = mrGetViewStateMethod.Invoke(mrViewStateComponent, null);
                        if (stateVal != null && Convert.ToInt32(stateVal) == 1) // ViewState.ThirdPerson == 1
                            return true;
                    }
                    catch
                    {
                    }
                }

                // Fallback: if the custom body model is on layer 0 (Visible) or 27 (NoPostVisible)
                // and gameplayCamera renders that layer, the local player is in third person.
                if (bodyRig?.Renderers != null && player.gameplayCamera != null)
                {
                    int mask = player.gameplayCamera.cullingMask;
                    for (int i = 0; i < bodyRig.Renderers.Length; i++)
                    {
                        Renderer r = bodyRig.Renderers[i];
                        if (r != null && r.enabled && r.gameObject.activeInHierarchy &&
                            r.shadowCastingMode != ShadowCastingMode.ShadowsOnly &&
                            (mask & (1 << r.gameObject.layer)) != 0)
                        {
                            return true;
                        }
                    }
                }

                return false;
            }

            internal bool IsAnyBodyRendererVisible()
            {
                Renderer[] renderers = bodyRig?.Renderers;
                if (renderers == null)
                    return false;

                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer r = renderers[i];
                    if (r != null && r.enabled && r.isVisible)
                        return true;
                }
                return false;
            }

            internal bool IsRenderedByCamera(Camera camera, out int activeLayer)
            {
                activeLayer = 0;
                Renderer[] renderers = bodyRig?.Renderers;
                if (renderers == null || camera == null)
                    return false;

                int cullingMask = camera.cullingMask;
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer r = renderers[i];
                    if (r == null)
                        continue;

                    GameObject go = r.gameObject;
                    int layer = go.layer;
                    if (LocalBodyPropCopy.IsBodyRenderedForCamera(
                            r.enabled,
                            go.activeInHierarchy,
                            r.forceRenderingOff,
                            r.shadowCastingMode == ShadowCastingMode.ShadowsOnly,
                            cullingMask,
                            layer))
                    {
                        activeLayer = layer;
                        return true;
                    }
                }

                return false;
            }

            internal void SyncFromVanillaSkeleton()
            {
                RestoreAllBindLocalPositions();

                if (mrBodyComponent != null)
                {
                    try
                    {
                        object avatar = mrAvatarProp?.GetValue(mrBodyComponent, null);
                        if (avatar != null)
                            mrAvatarUpdateMethod?.Invoke(avatar, null);

                        object shadowAvatar = mrShadowAvatarProp?.GetValue(mrBodyComponent, null);
                        if (shadowAvatar != null)
                            mrAvatarUpdateMethod?.Invoke(shadowAvatar, null);

                        object vmAvatar = mrViewModelAvatarProp?.GetValue(mrBodyComponent, null);
                        if (vmAvatar != null)
                        {
                            MethodInfo vmUpdate = mrViewModelUpdateDirectMethod ?? mrViewModelUpdateMethod;
                            vmUpdate?.Invoke(vmAvatar, null);
                        }
                        EnforceVanillaArmsHiddenForCustomViewModel();

                        object cosmeticMgr = mrCosmeticManagerField?.GetValue(mrBodyComponent);
                        if (cosmeticMgr != null)
                            mrCosmeticUpdateMethod?.Invoke(cosmeticMgr, null);
                    }
                    catch
                    {
                    }

                    SyncBodyFingersFromVanillaMetarig(bodyRig, 1f);
                    SyncBodyFingersFromVanillaMetarig(shadowRig, 1f);
                    if (HasActiveViewModel && vanillaArmsBones.Count > 0)
                    {
                        CopyHandFingerRotations(viewModelRig, vanillaArmsBones, isLeft: true);
                        CopyHandFingerRotations(viewModelRig, vanillaArmsBones, isLeft: false);
                    }
                    return;
                }

                if (betterVrmManager != null && betterVrmAnimateMethod != null)
                {
                    try
                    {
                        betterVrmAnimateMethod.Invoke(betterVrmManager, null);
                    }
                    catch
                    {
                    }
                }

                SyncBodyFingersFromVanillaMetarig(bodyRig, 1f);
                SyncBodyFingersFromVanillaMetarig(shadowRig, 1f);
            }

            internal void ApplySessionAdaptations(ActiveCustomSuitSessionState state)
            {
                bool isLocal = IsLocalPlayer(player);
                float fpWeight = Mathf.Clamp01(state.FirstPersonArmsWeight);
                float tpWeight = Mathf.Clamp01(state.FullBodyWeight);

                // 1. Transfer first-person weapon/gadget arm poses onto the 3rd-person custom avatar
                //    when the consumer session only drives first-person arms (e.g. BetterArmory /
                //    Drone Tablet on local player with fullBodyLayerWeight == 0).
                bool transferredFpArmsToBody = false;
                Quaternion transferredRightHandWorldRot = Quaternion.identity;
                Quaternion transferredLeftHandWorldRot = Quaternion.identity;

                if (isLocal && HasActiveBodyModel && tpWeight <= 0.001f && fpWeight > 0.001f)
                {
                    Dictionary<string, Transform> fpArmMap = ResolveActiveArmsBoneMap(state.CustomArmsSourceRoot);
                    Transform sourceSpine003 = state.CustomArmsSourceRoot != null
                        ? FindSpine003(state.CustomArmsSourceRoot)
                        : armsSpine003;

                    if (fpArmMap.Count > 0)
                    {
                        Quaternion armCarryFrame = ComputeFpToTpFrameRotation(player, extraPitchDownDeg: 18f);
                        Quaternion handAimFrame = ComputeFpToTpFrameRotation(player, extraPitchDownDeg: 4f);

                        TransferArmsPoseToCustomBody(
                            bodyRig,
                            fpArmMap,
                            armCarryFrame,
                            handAimFrame,
                            fpWeight,
                            out transferredLeftHandWorldRot,
                            out transferredRightHandWorldRot);

                        if (shadowRig != null && shadowRig.Root != null)
                        {
                            TransferArmsPoseToCustomBody(
                                shadowRig,
                                fpArmMap,
                                armCarryFrame,
                                handAimFrame,
                                fpWeight,
                                out _,
                                out _);
                        }
                        transferredFpArmsToBody = true;
                    }
                }

                else if (HasActiveBodyModel && tpWeight > 0.001f)
                {
                    SyncBodyFingersFromVanillaMetarig(bodyRig, tpWeight);
                    SyncBodyFingersFromVanillaMetarig(shadowRig, tpWeight);
                }

                // 2. Proportional 3rd-person prop anchoring + two-handed off-hand IK.
                if (CustomSuitSettings.ProportionalThirdPersonProps && HasActiveBodyModel)
                {
                    GameObject tpProp = isLocal ? state.BodyCopyProp : state.PrimaryProp;
                    if (tpProp != null && !string.IsNullOrWhiteSpace(state.AttachBonePath))
                    {
                        ApplyThirdPersonPropAndOffHandIk(
                            state,
                            tpProp,
                            isLocal,
                            fpWeight,
                            tpWeight,
                            transferredFpArmsToBody,
                            transferredLeftHandWorldRot,
                            transferredRightHandWorldRot);
                    }
                }

                // 3. First-person custom viewmodel retargeting & camera sightline stabilization.
                if (isLocal && HasActiveViewModel)
                {
                    EnforceVanillaArmsHiddenForCustomViewModel();
                    Dictionary<string, Transform> fpSourceMap = ResolveActiveArmsBoneMap(state.CustomArmsSourceRoot);
                    if (state.CustomArmsSourceRoot != null && fpSourceMap.Count > 0)
                    {
                        CopyArmRotationsToViewModel(viewModelRig, fpSourceMap);
                    }
                    else if (fpSourceMap.Count > 0)
                    {
                        CopyHandFingerRotations(viewModelRig, fpSourceMap, isLeft: true);
                        CopyHandFingerRotations(viewModelRig, fpSourceMap, isLeft: false);
                    }

                    if (CustomSuitKinematicsMath.ShouldStabilizeFirstPersonArms(CustomSuitSettings.StabilizeFirstPersonArms, fpWeight) &&
                        player.gameplayCamera != null && fpSourceMap.Count > 0)
                    {
                        bool lockHandToVanilla = state.PrimaryProp != null;
                        StabilizeFirstPersonViewModelArm(viewModelRig, fpSourceMap, player.gameplayCamera.transform, isLeft: true, fpWeight, lockHandToVanilla);
                        StabilizeFirstPersonViewModelArm(viewModelRig, fpSourceMap, player.gameplayCamera.transform, isLeft: false, fpWeight, lockHandToVanilla);
                    }
                    else
                    {
                        if (mrBodyComponent == null)
                            viewModelRig.RestoreArmChainBindLocalPositions();
                        else
                            viewModelRig.RestoreSubUpperArmBindLocalPositions();
                    }
                }
            }

            private void ApplyThirdPersonPropAndOffHandIk(
                ActiveCustomSuitSessionState state,
                GameObject tpProp,
                bool isLocal,
                float fpWeight,
                float tpWeight,
                bool transferredFpArmsToBody,
                Quaternion transferredLeftHandRot,
                Quaternion transferredRightHandRot)
            {
                if (!TryMapBoneNameToHumanBone(
                        state.AttachBonePath,
                        out HumanBodyBones attachHumanBone,
                        out bool attachedToLeftHand,
                        out bool attachedToRightHand))
                {
                    return;
                }

                if (!bodyRig.BonesByHuman.TryGetValue(attachHumanBone, out var customAttach) ||
                    customAttach.bone == null)
                {
                    return;
                }

                Transform vanillaAttach = state.VanillaBodyAttachBone;
                if (vanillaAttach == null)
                    return;

                Quaternion effectiveVanillaRot = vanillaAttach.rotation;
                if (transferredFpArmsToBody)
                {
                    if (attachedToRightHand && transferredRightHandRot != Quaternion.identity)
                        effectiveVanillaRot = transferredRightHandRot;
                    else if (attachedToLeftHand && transferredLeftHandRot != Quaternion.identity)
                        effectiveVanillaRot = transferredLeftHandRot;
                }

                float avatarScale = CustomSuitSettings.ScalePropsWithAvatar ? bodyRig.HeightScaleRatio : 1f;
                Vector3 parentLossyScale = vanillaAttach.lossyScale;
                Vector3 scaledOffsetLocal = Vector3.Scale(state.PropLocalPosition, parentLossyScale * avatarScale);
                Vector3 worldPos = customAttach.bone.position + (effectiveVanillaRot * scaledOffsetLocal);
                Quaternion worldRot = effectiveVanillaRot * state.PropLocalRotation;

                tpProp.transform.SetPositionAndRotation(worldPos, worldRot);
                tpProp.transform.localScale = state.PropBaseLocalScale * avatarScale;

                // Two-handed off-hand analytical IK when holding a prop in either hand.
                if (!attachedToLeftHand && !attachedToRightHand)
                    return;

                bool offHandIsLeft = attachedToRightHand;
                GameObject referenceProp = isLocal && state.PrimaryProp != null ? state.PrimaryProp : tpProp;
                Dictionary<string, Transform> sourceArmMap = isLocal
                    ? ResolveActiveArmsBoneMap(state.CustomArmsSourceRoot)
                    : vanillaBodyBones;

                string offHandLcName = offHandIsLeft ? "hand.L" : "hand.R";
                if (!sourceArmMap.TryGetValue(offHandLcName, out Transform sourceOffHand) || sourceOffHand == null)
                    return;

                float distToProp = ComputeClosestDistanceToProp(sourceOffHand.position, referenceProp);
                float sessionWeight = isLocal ? Mathf.Max(fpWeight, tpWeight) : Mathf.Max(0.01f, tpWeight > 0f ? tpWeight : 1f);
                float ikWeight = CustomSuitKinematicsMath.ComputeOffHandIkWeight(distToProp, sessionWeight);
                if (ikWeight <= 0.001f)
                    return;

                Vector3 offHandInPropLocal = referenceProp.transform.InverseTransformPoint(sourceOffHand.position);
                Vector3 targetOffHandWorld = tpProp.transform.TransformPoint(offHandInPropLocal);

                ApplyOffHandTwoBoneIk(bodyRig, offHandIsLeft, targetOffHandWorld, ikWeight);
                if (shadowRig != null && shadowRig.Root != null)
                    ApplyOffHandTwoBoneIk(shadowRig, offHandIsLeft, targetOffHandWorld, ikWeight);
            }

            private static void ApplyOffHandTwoBoneIk(
                CustomAvatarRigCache rig,
                bool isLeftArm,
                Vector3 targetHandWorldPos,
                float weight)
            {
                HumanBodyBones upperKey = isLeftArm ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm;
                HumanBodyBones lowerKey = isLeftArm ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm;
                HumanBodyBones handKey = isLeftArm ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand;

                if (!rig.BonesByHuman.TryGetValue(upperKey, out var upper) || upper.bone == null ||
                    !rig.BonesByHuman.TryGetValue(lowerKey, out var lower) || lower.bone == null ||
                    !rig.BonesByHuman.TryGetValue(handKey, out var hand) || hand.bone == null)
                {
                    return;
                }

                Quaternion preservedHandRot = hand.bone.rotation;
                Vector3 rootPos = upper.bone.position;
                Vector3 midPos = lower.bone.position;
                Vector3 tipPos = hand.bone.position;

                Vector3 currentAxis = tipPos - rootPos;
                Vector3 bendHint = Vector3.zero;
                if (currentAxis.sqrMagnitude > 1e-6f)
                {
                    Vector3 axisNorm = currentAxis.normalized;
                    Vector3 rootToMid = midPos - rootPos;
                    bendHint = rootToMid - Vector3.Dot(rootToMid, axisNorm) * axisNorm;
                }

                if (!CustomSuitKinematicsMath.SolveTwoBoneIkPositions(
                        rootPos,
                        midPos,
                        tipPos,
                        targetHandWorldPos,
                        bendHint,
                        out Vector3 solvedMidPos,
                        out Vector3 solvedTipPos))
                {
                    return;
                }

                Quaternion solvedUpperRot = CustomSuitKinematicsMath.AimBoneSwing(
                    upper.bone.rotation,
                    midPos - rootPos,
                    solvedMidPos - rootPos);
                upper.bone.rotation = Quaternion.Slerp(upper.bone.rotation, solvedUpperRot, weight);

                Vector3 newMidPos = lower.bone.position;
                Vector3 newTipPos = hand.bone.position;
                Quaternion solvedLowerRot = CustomSuitKinematicsMath.AimBoneSwing(
                    lower.bone.rotation,
                    newTipPos - newMidPos,
                    solvedTipPos - newMidPos);
                lower.bone.rotation = Quaternion.Slerp(lower.bone.rotation, solvedLowerRot, weight);
                hand.bone.rotation = preservedHandRot;
            }

            private static Quaternion ComputeFpToTpFrameRotation(
                PlayerControllerB player,
                float extraPitchDownDeg)
            {
                if (player == null)
                    return Quaternion.identity;

                Transform fpView = player.gameplayCamera != null
                    ? player.gameplayCamera.transform
                    : player.cameraContainerTransform;
                if (fpView == null)
                    return Quaternion.identity;

                Quaternion fpViewRot = fpView.rotation;
                Vector3 fwd = fpView.forward;
                float lookPitch = Mathf.Asin(Mathf.Clamp(-fwd.y, -0.85f, 0.85f)) * Mathf.Rad2Deg;
                float clampedTpPitch = Mathf.Clamp(lookPitch, -35f, 35f) + extraPitchDownDeg;
                Quaternion tpAimRot = Quaternion.Euler(clampedTpPitch, player.transform.eulerAngles.y, 0f);
                return tpAimRot * Quaternion.Inverse(fpViewRot);
            }

            private static void TransferArmsPoseToCustomBody(
                CustomAvatarRigCache rig,
                Dictionary<string, Transform> fpArmMap,
                Quaternion armCarryFrame,
                Quaternion handAimFrame,
                float weight,
                out Quaternion transferredLeftHandVanillaWorldRot,
                out Quaternion transferredRightHandVanillaWorldRot)
            {
                transferredLeftHandVanillaWorldRot = Quaternion.identity;
                transferredRightHandVanillaWorldRot = Quaternion.identity;

                for (int i = 0; i < ArmChainBoneNames.Length; i++)
                {
                    string lcName = ArmChainBoneNames[i];
                    if (!fpArmMap.TryGetValue(lcName, out Transform fpBone) || fpBone == null)
                        continue;

                    bool isHandOrFinger = lcName.StartsWith("hand.", StringComparison.Ordinal) ||
                                          lcName.StartsWith("finger", StringComparison.Ordinal);
                    Quaternion frameRot = isHandOrFinger ? handAimFrame : armCarryFrame;
                    Quaternion bodySpaceVanillaWorldRot = frameRot * fpBone.rotation;

                    if (lcName == "hand.L")
                        transferredLeftHandVanillaWorldRot = bodySpaceVanillaWorldRot;
                    else if (lcName == "hand.R")
                        transferredRightHandVanillaWorldRot = bodySpaceVanillaWorldRot;

                    if (!rig.BonesByLcName.TryGetValue(lcName, out var customEntry) || customEntry.bone == null)
                        continue;

                    Quaternion targetCustomRot = bodySpaceVanillaWorldRot * customEntry.rotOffset;
                    if ((lcName == "arm.L_lower" || lcName == "arm.R_lower") &&
                        rig.TryGetWristTwistBind(lcName == "arm.L_lower", out Vector3 localLowerAxis, out Quaternion handInLowerBind))
                    {
                        string handKey = lcName == "arm.L_lower" ? "hand.L" : "hand.R";
                        if (fpArmMap.TryGetValue(handKey, out Transform fpHand) && fpHand != null &&
                            rig.BonesByLcName.TryGetValue(handKey, out var customHand) && customHand.bone != null)
                        {
                            Quaternion targetHandRot = (handAimFrame * fpHand.rotation) * customHand.rotOffset;
                            targetCustomRot = CustomSuitKinematicsMath.DistributeForearmTwist(
                                targetCustomRot,
                                targetHandRot,
                                handInLowerBind,
                                localLowerAxis);
                        }
                    }

                    customEntry.bone.rotation = weight >= 0.999f
                        ? targetCustomRot
                        : Quaternion.Slerp(customEntry.bone.rotation, targetCustomRot, weight);
                }
            }

            private static void CopyArmRotationsToViewModel(
                CustomAvatarRigCache vmRig,
                Dictionary<string, Transform> sourceArmMap)
            {
                for (int i = 0; i < ArmChainBoneNames.Length; i++)
                {
                    string lcName = ArmChainBoneNames[i];
                    if (!sourceArmMap.TryGetValue(lcName, out Transform srcBone) || srcBone == null)
                        continue;
                    if (!vmRig.BonesByLcName.TryGetValue(lcName, out var vmEntry) || vmEntry.bone == null)
                        continue;

                    vmEntry.bone.rotation = srcBone.rotation * vmEntry.rotOffset;
                }

                ApplyViewModelWristTwist(vmRig, isLeft: true);
                ApplyViewModelWristTwist(vmRig, isLeft: false);
            }

            private static void ApplyViewModelWristTwist(CustomAvatarRigCache vmRig, bool isLeft)
            {
                string lowerKey = isLeft ? "arm.L_lower" : "arm.R_lower";
                string handKey = isLeft ? "hand.L" : "hand.R";
                if (!vmRig.TryGetWristTwistBind(isLeft, out Vector3 localLowerAxis, out Quaternion handInLowerBind) ||
                    !vmRig.BonesByLcName.TryGetValue(lowerKey, out var vmLower) || vmLower.bone == null ||
                    !vmRig.BonesByLcName.TryGetValue(handKey, out var vmHand) || vmHand.bone == null)
                {
                    return;
                }

                Quaternion preservedHandRot = vmHand.bone.rotation;
                vmLower.bone.rotation = CustomSuitKinematicsMath.DistributeForearmTwist(
                    vmLower.bone.rotation,
                    preservedHandRot,
                    handInLowerBind,
                    localLowerAxis);
                vmHand.bone.localPosition = vmHand.bindLocalPos;
                vmHand.bone.rotation = preservedHandRot;
            }

            private static void StabilizeFirstPersonViewModelArm(
                CustomAvatarRigCache vmRig,
                Dictionary<string, Transform> sourceArmMap,
                Transform cameraTransform,
                bool isLeft,
                float weight,
                bool lockHandToVanilla = false)
            {
                string shoulderKey = isLeft ? "shoulder.L" : "shoulder.R";
                string upperKey = isLeft ? "arm.L_upper" : "arm.R_upper";
                string lowerKey = isLeft ? "arm.L_lower" : "arm.R_lower";
                string handKey = isLeft ? "hand.L" : "hand.R";

                if (!sourceArmMap.TryGetValue(handKey, out Transform srcHand) || srcHand == null ||
                    !sourceArmMap.TryGetValue(lowerKey, out Transform srcLower) || srcLower == null ||
                    !vmRig.BonesByLcName.TryGetValue(upperKey, out var vmUpper) || vmUpper.bone == null ||
                    !vmRig.BonesByLcName.TryGetValue(lowerKey, out var vmLower) || vmLower.bone == null ||
                    !vmRig.BonesByLcName.TryGetValue(handKey, out var vmHand) || vmHand.bone == null)
                {
                    return;
                }

                vmRig.BonesByLcName.TryGetValue(shoulderKey, out var vmShoulder);

                // Ensure ForeArm and Hand start from pristine bind localPositions before measuring
                // limb segment lengths or solving world-space targets.
                vmLower.bone.localPosition = vmLower.bindLocalPos;
                vmHand.bone.localPosition = vmHand.bindLocalPos;

                float upperLen = Mathf.Clamp(Vector3.Distance(vmUpper.bone.position, vmLower.bone.position), 0.16f, 0.44f);
                float forearmLen = Mathf.Clamp(Vector3.Distance(vmLower.bone.position, vmHand.bone.position), 0.16f, 0.42f);

                Vector3 vanillaHandCam = cameraTransform.InverseTransformPoint(srcHand.position);
                Vector3 vanillaElbowCam = cameraTransform.InverseTransformPoint(srcLower.position);

                CustomSuitKinematicsMath.FirstPersonArmTargets targets =
                    CustomSuitKinematicsMath.ComputeFirstPersonArmTargets(
                        vanillaHandCam,
                        vanillaElbowCam,
                        isLeft,
                        forearmLen,
                        upperLen,
                        lockHandToVanilla);

                Vector3 targetShoulderWorld = cameraTransform.TransformPoint(targets.ShoulderCamPos);
                Vector3 targetUpperWorld = cameraTransform.TransformPoint(targets.UpperArmCamPos);
                Vector3 targetElbowWorld = cameraTransform.TransformPoint(targets.ElbowCamPos);
                Vector3 targetHandWorld = cameraTransform.TransformPoint(targets.HandCamPos);

                Quaternion desiredHandRot = srcHand.rotation * vmHand.rotOffset;
                bool hasShoulder = vmShoulder.bone != null;
                Vector3 origShoulderPos = hasShoulder ? vmShoulder.bone.position : Vector3.zero;
                Quaternion origShoulderRot = hasShoulder ? vmShoulder.bone.rotation : Quaternion.identity;
                Vector3 origUpperPos = vmUpper.bone.position;
                Vector3 origLowerPos = vmLower.bone.position;
                Vector3 origHandPos = vmHand.bone.position;
                Quaternion origUpperRot = vmUpper.bone.rotation;
                Quaternion origLowerRot = vmLower.bone.rotation;
                Quaternion origHandRot = vmHand.bone.rotation;

                sourceArmMap.TryGetValue(upperKey, out Transform srcUpper);
                Quaternion desiredUpperBaseRot = srcUpper != null
                    ? srcUpper.rotation * vmUpper.rotOffset
                    : origUpperRot;
                Quaternion desiredLowerBaseRot = srcLower.rotation * vmLower.rotOffset;
                if (vmRig.TryGetWristTwistBind(isLeft, out Vector3 localLowerAxis, out Quaternion handInLowerBind))
                {
                    Quaternion aimedDesiredLower = CustomSuitKinematicsMath.AimBoneSwingFromBase(
                        desiredLowerBaseRot,
                        localLowerAxis,
                        targetHandWorld - targetElbowWorld);
                    desiredLowerBaseRot = CustomSuitKinematicsMath.DistributeForearmTwist(
                        aimedDesiredLower,
                        desiredHandRot,
                        handInLowerBind,
                        localLowerAxis);
                }

                CustomSuitKinematicsMath.StabilizedFirstPersonArmPose solved =
                    CustomSuitKinematicsMath.SolveStabilizedFirstPersonArmPose(
                        hasShoulder,
                        origShoulderPos,
                        origShoulderRot,
                        origUpperPos,
                        origUpperRot,
                        origLowerPos,
                        origLowerRot,
                        origHandPos,
                        origHandRot,
                        desiredUpperBaseRot,
                        desiredLowerBaseRot,
                        desiredHandRot,
                        targetShoulderWorld,
                        targetUpperWorld,
                        targetElbowWorld,
                        targetHandWorld,
                        weight);

                if (hasShoulder)
                    vmShoulder.bone.SetPositionAndRotation(solved.ShoulderWorldPos, solved.ShoulderWorldRot);

                vmUpper.bone.SetPositionAndRotation(solved.UpperWorldPos, solved.UpperWorldRot);

                // Drive ForeArm and Hand purely through parent rotations while keeping their local
                // positions locked to pristine bind values so partial-weight exit blends never inject
                // permanent lateral/outboard localPosition offsets.
                vmLower.bone.localPosition = vmLower.bindLocalPos;
                vmLower.bone.rotation = solved.LowerWorldRot;

                vmHand.bone.localPosition = vmHand.bindLocalPos;
                vmHand.bone.rotation = solved.HandWorldRot;

                CopyHandFingerRotations(vmRig, sourceArmMap, isLeft);
            }

            internal void SyncFingersOnly(ActiveCustomSuitSessionState state)
            {
                bool isLocal = IsLocalPlayer(player);
                float fpWeight = Mathf.Clamp01(state.FirstPersonArmsWeight);
                float tpWeight = Mathf.Clamp01(state.FullBodyWeight);

                if (isLocal && fpWeight > 0.001f)
                {
                    EnforceVanillaArmsHiddenForCustomViewModel();
                    Dictionary<string, Transform> fpSourceMap = ResolveActiveArmsBoneMap(state.CustomArmsSourceRoot);
                    if (fpSourceMap.Count > 0)
                    {
                        if (HasActiveViewModel)
                        {
                            CopyHandFingerRotations(viewModelRig, fpSourceMap, isLeft: true);
                            CopyHandFingerRotations(viewModelRig, fpSourceMap, isLeft: false);
                        }

                        if (HasActiveBodyModel && tpWeight <= 0.001f)
                        {
                            Quaternion handAimFrame = ComputeFpToTpFrameRotation(player, extraPitchDownDeg: 4f);
                            TransferFingersWithAimFrame(bodyRig, fpSourceMap, handAimFrame, fpWeight);
                            if (shadowRig != null && shadowRig.Root != null)
                                TransferFingersWithAimFrame(shadowRig, fpSourceMap, handAimFrame, fpWeight);
                        }
                    }
                }

                if (HasActiveBodyModel && tpWeight > 0.001f)
                {
                    SyncBodyFingersFromVanillaMetarig(bodyRig, tpWeight);
                    SyncBodyFingersFromVanillaMetarig(shadowRig, tpWeight);
                }
            }

            private void SyncBodyFingersFromVanillaMetarig(CustomAvatarRigCache rig, float weight = 1f)
            {
                if (rig == null || rig.Root == null || vanillaBodyBones.Count == 0)
                    return;

                float w = Mathf.Clamp01(weight);
                if (w <= 0.001f)
                    return;

                for (int i = 0; i < FingerBoneNames.Length; i++)
                {
                    string lcName = FingerBoneNames[i];
                    if (!vanillaBodyBones.TryGetValue(lcName, out Transform bodyFinger) || bodyFinger == null)
                        continue;
                    if (!rig.BonesByLcName.TryGetValue(lcName, out var customEntry) || customEntry.bone == null)
                        continue;

                    Quaternion targetRot = bodyFinger.rotation * customEntry.rotOffset;
                    customEntry.bone.rotation = w >= 0.999f
                        ? targetRot
                        : Quaternion.Slerp(customEntry.bone.rotation, targetRot, w);
                }

                PropagateDistalFingerCurls(rig, filterHand: false, isLeft: false, weight: w);
            }

            private static void TransferFingersWithAimFrame(
                CustomAvatarRigCache rig,
                Dictionary<string, Transform> fpSourceMap,
                Quaternion handAimFrame,
                float weight)
            {
                for (int i = 0; i < FingerBoneNames.Length; i++)
                {
                    string lcName = FingerBoneNames[i];
                    if (!fpSourceMap.TryGetValue(lcName, out Transform fpFinger) || fpFinger == null)
                        continue;
                    if (!rig.BonesByLcName.TryGetValue(lcName, out var customEntry) || customEntry.bone == null)
                        continue;

                    Quaternion targetRot = (handAimFrame * fpFinger.rotation) * customEntry.rotOffset;
                    customEntry.bone.rotation = weight >= 0.999f
                        ? targetRot
                        : Quaternion.Slerp(customEntry.bone.rotation, targetRot, weight);
                }

                PropagateDistalFingerCurls(rig, filterHand: false, isLeft: false, weight: weight);
            }

            private static void CopyHandFingerRotations(
                CustomAvatarRigCache targetRig,
                Dictionary<string, Transform> sourceArmMap,
                bool isLeft)
            {
                int start = isLeft ? 0 : 10;
                int end = start + 10;
                for (int i = start; i < end; i++)
                {
                    string lcName = FingerBoneNames[i];
                    if (!sourceArmMap.TryGetValue(lcName, out Transform srcFinger) || srcFinger == null)
                        continue;
                    if (!targetRig.BonesByLcName.TryGetValue(lcName, out var vmEntry) || vmEntry.bone == null)
                        continue;

                    vmEntry.bone.localPosition = vmEntry.bindLocalPos;
                    vmEntry.bone.rotation = srcFinger.rotation * vmEntry.rotOffset;
                }

                PropagateDistalFingerCurls(targetRig, filterHand: true, isLeft: isLeft, weight: 1f);
            }

            private static void PropagateDistalFingerCurls(
                CustomAvatarRigCache rig,
                bool filterHand,
                bool isLeft,
                float weight)
            {
                if (rig == null || rig.DistalFingerLinks.Count == 0 || weight <= 0.001f)
                    return;

                for (int i = 0; i < rig.DistalFingerLinks.Count; i++)
                {
                    var link = rig.DistalFingerLinks[i];
                    if (filterHand && link.isLeft != isLeft)
                        continue;
                    if (link.interBone == null || link.distalBone == null)
                        continue;

                    link.distalBone.localPosition = link.distalBindLocalPos;
                    Quaternion targetLocal = CustomSuitKinematicsMath.ComputeDistalCurlLocalRotation(
                        link.interBone.localRotation,
                        link.distalRestLocal);
                    link.distalBone.localRotation = weight >= 0.999f
                        ? targetLocal
                        : Quaternion.Slerp(link.distalBone.localRotation, targetLocal, weight);
                }
            }

            private static float ComputeClosestDistanceToProp(Vector3 handPos, GameObject propRoot)
            {
                if (propRoot == null)
                    return float.MaxValue;

                float best = Vector3.Distance(handPos, propRoot.transform.position);
                Renderer[] renderers = propRoot.GetComponentsInChildren<Renderer>(false);
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer r = renderers[i];
                    if (r == null || !r.enabled)
                        continue;

                    Vector3 closest = r.bounds.ClosestPoint(handPos);
                    float d = Vector3.Distance(handPos, closest);
                    if (d < best)
                        best = d;
                }
                return best;
            }

            private Dictionary<string, Transform> ResolveActiveArmsBoneMap(Transform dedicatedSourceRoot)
            {
                if (dedicatedSourceRoot == null)
                    return vanillaArmsBones;

                if (!ReferenceEquals(dedicatedSourceRoot, cachedDedicatedRoot))
                {
                    cachedDedicatedRoot = dedicatedSourceRoot;
                    dedicatedArmsBones.Clear();
                    PopulateArmBonesRecursive(dedicatedSourceRoot, dedicatedArmsBones);
                }
                return dedicatedArmsBones;
            }

            private void RefreshVanillaBoneLookup()
            {
                Transform bodyRoot = player.playerBodyAnimator != null ? player.playerBodyAnimator.transform : null;
                if (!ReferenceEquals(bodyRoot, cachedBodyRoot))
                {
                    cachedBodyRoot = bodyRoot;
                    vanillaBodyBones.Clear();
                    bodySpine003 = null;
                    if (bodyRoot != null)
                    {
                        bodySpine003 = bodyRoot.Find("spine/spine.001/spine.002/spine.003");
                        PopulateAllBonesByName(bodyRoot, player.playerModelArmsMetarig, vanillaBodyBones);
                    }
                }

                Transform armsRoot = player.playerModelArmsMetarig;
                if (!ReferenceEquals(armsRoot, cachedArmsRoot))
                {
                    cachedArmsRoot = armsRoot;
                    vanillaArmsBones.Clear();
                    armsSpine003 = null;
                    if (armsRoot != null)
                    {
                        armsSpine003 = armsRoot.Find("spine.003") ?? FindSpine003(armsRoot);
                        PopulateArmBonesRecursive(armsRoot, vanillaArmsBones);
                    }
                }
            }

            private void RefreshModelReplacementApi()
            {
                if (mrBodyReplacementBaseType == null)
                    return;

                if (mrBodyComponent != null && mrIsActiveField != null)
                {
                    try
                    {
                        if (mrIsActiveField.GetValue(mrBodyComponent) is bool isActive && !isActive)
                            mrBodyComponent = null;
                    }
                    catch
                    {
                        mrBodyComponent = null;
                    }
                }

                if (mrBodyComponent == null)
                {
                    Component[] candidates = player.GetComponents(mrBodyReplacementBaseType);
                    for (int i = 0; i < candidates.Length; i++)
                    {
                        Component c = candidates[i];
                        if (c == null)
                            continue;
                        if (mrIsActiveField != null && mrIsActiveField.GetValue(c) is bool activeFlag && !activeFlag)
                            continue;
                        mrBodyComponent = c;
                        break;
                    }
                }
                if (mrViewStateComponent == null && mrViewStateManagerType != null)
                    mrViewStateComponent = player.GetComponent(mrViewStateManagerType);

                if (mrBodyComponent == null)
                {
                    RestoreAllBindLocalPositions();
                    bodyRig = null;
                    shadowRig = null;
                    viewModelRig = null;
                    return;
                }

                GameObject repModel = mrReplacementModelField?.GetValue(mrBodyComponent) as GameObject;
                GameObject repShadow = mrReplacementShadowField?.GetValue(mrBodyComponent) as GameObject;
                GameObject repViewModel = mrReplacementViewModelField?.GetValue(mrBodyComponent) as GameObject;

                if (!ReferenceEquals(bodyRig?.Root, repModel))
                {
                    bodyRig?.RestoreArmChainBindLocalPositions();
                    bodyRig = repModel != null ? new CustomAvatarRigCache(repModel) : null;
                }
                if (!ReferenceEquals(shadowRig?.Root, repShadow))
                {
                    shadowRig?.RestoreArmChainBindLocalPositions();
                    shadowRig = repShadow != null ? new CustomAvatarRigCache(repShadow) : null;
                }
                if (!ReferenceEquals(viewModelRig?.Root, repViewModel))
                {
                    viewModelRig?.RestoreArmChainBindLocalPositions();
                    viewModelRig = repViewModel != null
                        ? new CustomAvatarRigCache(repViewModel, armsSpine003, vanillaArmsBones)
                        : null;
                }
            }

            private void RefreshBetterLethalVrm()
            {
                if (betterVrmManagerType == null || betterVrmInstancesField == null)
                    return;

                if (betterVrmManager == null)
                    betterVrmManager = UnityEngine.Object.FindObjectOfType(betterVrmManagerType) as Component;
                if (betterVrmManager == null)
                    return;

                try
                {
                    if (betterVrmInstancesField.GetValue(betterVrmManager) is IDictionary dict &&
                        dict.Contains(player.playerSteamId))
                    {
                        betterVrmEntry = dict[player.playerSteamId];
                        Component vrm10 = betterVrmEntry != null
                            ? betterVrmInstanceObjField?.GetValue(betterVrmEntry) as Component
                            : null;
                        GameObject vrmRoot = vrm10 != null ? vrm10.gameObject : null;
                        if (!ReferenceEquals(bodyRig?.Root, vrmRoot))
                        {
                            bodyRig?.RestoreArmChainBindLocalPositions();
                            bodyRig = vrmRoot != null ? new CustomAvatarRigCache(vrmRoot) : null;
                        }
                    }
                }
                catch
                {
                }
            }

            private static Transform FindSpine003(Transform root)
            {
                if (root == null)
                    return null;
                if (string.Equals(root.name, "spine.003", StringComparison.Ordinal))
                    return root;
                for (int i = 0; i < root.childCount; i++)
                {
                    Transform found = FindSpine003(root.GetChild(i));
                    if (found != null)
                        return found;
                }
                return null;
            }

            private static void PopulateAllBonesByName(
                Transform current,
                Transform excludedBranch,
                Dictionary<string, Transform> target)
            {
                if (current == null || ReferenceEquals(current, excludedBranch))
                    return;
                if (!target.ContainsKey(current.name))
                    target[current.name] = current;
                for (int i = 0; i < current.childCount; i++)
                    PopulateAllBonesByName(current.GetChild(i), excludedBranch, target);
            }

            private static void PopulateArmBonesRecursive(
                Transform current,
                Dictionary<string, Transform> target)
            {
                if (current == null)
                    return;

                string mappedName = NormalizeArmBoneAlias(current.name);
                if (!target.ContainsKey(mappedName))
                    target[mappedName] = current;

                for (int i = 0; i < current.childCount; i++)
                    PopulateArmBonesRecursive(current.GetChild(i), target);
            }

            private static string NormalizeArmBoneAlias(string rawName)
            {
                if (string.IsNullOrEmpty(rawName))
                    return string.Empty;

                switch (rawName)
                {
                    case "upper_arm.L":
                    case "arm.L":
                        return "arm.L_upper";
                    case "forearm.L":
                        return "arm.L_lower";
                    case "upper_arm.R":
                    case "arm.R":
                        return "arm.R_upper";
                    case "forearm.R":
                        return "arm.R_lower";
                    default:
                        return rawName;
                }
            }
        }
    }
}
