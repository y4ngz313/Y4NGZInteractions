using BepInEx.Configuration;
using BepInEx.Logging;

namespace Y4NGZInteractions.InteractionAnimationApi
{
    /// <summary>
    /// Configuration switches under <c>[CustomSuits]</c> controlling compatibility with third-party
    /// 3D player model frameworks (such as <c>ModelReplacementAPI</c> and <c>BetterLethalVRM</c>).
    /// </summary>
    internal static class CustomSuitSettings
    {
        internal const string Section = "CustomSuits";

        internal const string EnableCompatibilityKey = "Enable Custom Suit Compatibility";
        internal const string EnableCompatibilityDescription =
            "Synchronizes interaction animations, procedural post-animation callbacks, smooth exit blends, and viewer detection with third-party 3D player model replacements (ModelReplacementAPI, BetterLethalVRM, etc.).";

        internal const string StabilizeFirstPersonArmsKey = "Stabilize First Person Custom Arms";
        internal const string StabilizeFirstPersonArmsDescription =
            "Locks custom first-person viewmodel hands onto interaction prop grips and retracts bulky custom shoulders/upper-arms behind the camera sightline so pauldrons or wide sleeves never block the crosshair.";

        internal const string ProportionalThirdPersonPropsKey = "Proportional Third Person Props";
        internal const string ProportionalThirdPersonPropsDescription =
            "Automatically spawns and anchors third-person interaction props to the custom avatar's hand position with two-handed off-hand IK alignment.";

        internal const string ScalePropsWithAvatarKey = "Scale Third Person Props With Avatar";
        internal const string ScalePropsWithAvatarDescription =
            "When true, scales third-person interaction props by the custom avatar's height ratio relative to the vanilla player. False keeps props at 1.0x world scale like vanilla held items.";

        internal const string RetargetDedicatedViewmodelsKey = "Retarget Dedicated Viewmodels";
        internal const string RetargetDedicatedViewmodelsDescription =
            "When a DedicatedLocalViewmodel prefab contains standard arm bone chains, hides the prefab's default scavenger arms and drives the player's active custom viewmodel arms instead.";

        private static ConfigEntry<bool> enableCompatibility;
        private static ConfigEntry<bool> stabilizeFirstPersonArms;
        private static ConfigEntry<bool> proportionalThirdPersonProps;
        private static ConfigEntry<bool> scalePropsWithAvatar;
        private static ConfigEntry<bool> retargetDedicatedViewmodels;

        private static bool unboundEnableCompatibility = true;
        private static bool unboundStabilizeFirstPersonArms = true;
        private static bool unboundProportionalThirdPersonProps = true;
        private static bool unboundScalePropsWithAvatar;
        private static bool unboundRetargetDedicatedViewmodels = true;

        internal static bool EnableCompatibility
        {
            get => enableCompatibility != null ? enableCompatibility.Value : unboundEnableCompatibility;
            set
            {
                if (enableCompatibility != null)
                    enableCompatibility.Value = value;
                else
                    unboundEnableCompatibility = value;
            }
        }

        internal static bool StabilizeFirstPersonArms
        {
            get => stabilizeFirstPersonArms != null ? stabilizeFirstPersonArms.Value : unboundStabilizeFirstPersonArms;
            set
            {
                if (stabilizeFirstPersonArms != null)
                    stabilizeFirstPersonArms.Value = value;
                else
                    unboundStabilizeFirstPersonArms = value;
            }
        }

        internal static bool ProportionalThirdPersonProps
        {
            get => proportionalThirdPersonProps != null ? proportionalThirdPersonProps.Value : unboundProportionalThirdPersonProps;
            set
            {
                if (proportionalThirdPersonProps != null)
                    proportionalThirdPersonProps.Value = value;
                else
                    unboundProportionalThirdPersonProps = value;
            }
        }

        internal static bool ScalePropsWithAvatar
        {
            get => scalePropsWithAvatar != null ? scalePropsWithAvatar.Value : unboundScalePropsWithAvatar;
            set
            {
                if (scalePropsWithAvatar != null)
                    scalePropsWithAvatar.Value = value;
                else
                    unboundScalePropsWithAvatar = value;
            }
        }

        internal static bool RetargetDedicatedViewmodels
        {
            get => retargetDedicatedViewmodels != null ? retargetDedicatedViewmodels.Value : unboundRetargetDedicatedViewmodels;
            set
            {
                if (retargetDedicatedViewmodels != null)
                    retargetDedicatedViewmodels.Value = value;
                else
                    unboundRetargetDedicatedViewmodels = value;
            }
        }

        internal static void Initialize(ConfigFile config, ManualLogSource log)
        {
            if (config == null)
                return;

            enableCompatibility = config.Bind(
                Section, EnableCompatibilityKey, true, EnableCompatibilityDescription);
            stabilizeFirstPersonArms = config.Bind(
                Section, StabilizeFirstPersonArmsKey, true, StabilizeFirstPersonArmsDescription);
            proportionalThirdPersonProps = config.Bind(
                Section, ProportionalThirdPersonPropsKey, true, ProportionalThirdPersonPropsDescription);
            scalePropsWithAvatar = config.Bind(
                Section, ScalePropsWithAvatarKey, false, ScalePropsWithAvatarDescription);
            retargetDedicatedViewmodels = config.Bind(
                Section, RetargetDedicatedViewmodelsKey, true, RetargetDedicatedViewmodelsDescription);
        }

        internal static void Shutdown()
        {
            enableCompatibility = null;
            stabilizeFirstPersonArms = null;
            proportionalThirdPersonProps = null;
            scalePropsWithAvatar = null;
            retargetDedicatedViewmodels = null;
        }
    }
}
