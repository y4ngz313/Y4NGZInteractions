using System.Runtime.CompilerServices;
using UnityEngine;

namespace Y4NGZInteractions.InteractionAnimationApi.Presenters
{
    /// <summary>
    /// Synchronizes third-party custom player models at <c>LateUpdate</c> order <c>31500</c> —
    /// after <see cref="PostAnimationCallbackRunner"/> (<c>31000</c>), default-order LateUpdates
    /// (vanilla, <see cref="InteractionRuntimeHost"/>, <c>ModelReplacementAPI</c>, <c>BetterLethalVRM</c>),
    /// and <see cref="ExitPoseBlendRunner"/> (<c>-31000</c>), and before order-<c>32000</c> camera
    /// stabilizers. Enabled only while an interaction session or exit pose blend is live.
    /// </summary>
    [DefaultExecutionOrder(31500)]
    internal sealed class ExternalModelSyncRunner : MonoBehaviour
    {
        private static Behaviour instance;
        private static bool running;
        private static bool beforeRenderHooked;

        internal static void Attach(Behaviour runner)
        {
            instance = runner;
            Apply();
        }

        internal static void Detach()
        {
            running = false;
            Apply();
            instance = null;
        }

        internal static void SetRunning(bool value)
        {
            running = value;
            Apply();
        }

        internal static bool ShouldHookBeforeRender(bool instanceAlive, bool isRunning, bool alreadyHooked) =>
            instanceAlive && isRunning && !alreadyHooked;

        internal static bool ShouldUnhookBeforeRender(bool instanceAlive, bool isRunning, bool alreadyHooked) =>
            alreadyHooked && (!instanceAlive || !isRunning);

        private static void Apply()
        {
            bool alive = !(instance is null) && IsInstanceAlive();
            if (alive)
            {
                SyncInstanceEnabled();
                if (ShouldHookBeforeRender(true, running, beforeRenderHooked))
                    TryHookBeforeRender();
                else if (ShouldUnhookBeforeRender(true, running, beforeRenderHooked))
                    TryUnhookBeforeRender();
            }
            else
            {
                instance = null;
                if (ShouldUnhookBeforeRender(false, running, beforeRenderHooked))
                    TryUnhookBeforeRender();
                else
                    beforeRenderHooked = false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsInstanceAlive()
        {
            try
            {
                return instance != null;
            }
            catch
            {
                return !(instance is null);
            }
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(instance, this))
                Detach();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncInstanceEnabled()
        {
            if (instance != null && instance.enabled != running)
                instance.enabled = running;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TryHookBeforeRender()
        {
            try
            {
                Application.onBeforeRender += OnBeforeRenderSyncFingers;
                beforeRenderHooked = true;
            }
            catch
            {
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TryUnhookBeforeRender()
        {
            try
            {
                Application.onBeforeRender -= OnBeforeRenderSyncFingers;
            }
            catch
            {
            }
            beforeRenderHooked = false;
        }

        private static void OnBeforeRenderSyncFingers()
        {
            ExternalPlayerModelBridge.SyncBeforeRenderFingers();
        }

        private void LateUpdate()
        {
            ExternalPlayerModelBridge.SyncAllActivePlayers();
        }
    }
}
