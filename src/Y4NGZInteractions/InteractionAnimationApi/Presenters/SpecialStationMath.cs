using System;

namespace Y4NGZInteractions.InteractionAnimationApi.Presenters
{
    /// <summary>
    /// Pure vanilla-faithful math for <see cref="PlayableOverlayPresenter"/> special-station
    /// sessions (body anchor convergence, camera pitch decay, camera-look rig fade, and exit-clip
    /// crossfade). Free of Unity runtime dependencies so every transition can be unit-tested.
    /// </summary>
    internal static class SpecialStationMath
    {
        internal const float DefaultAnchorLerpRate = 20f;
        internal const float DefaultCameraPitchLerpRate = 5f;
        internal const float DefaultCameraLookRigFadeRate = 25f;
        internal const float DefaultExitBlendInSeconds = 0.10f;
        internal const float DefaultExitFadeOutSeconds = 0.24f;

        internal static float ComputeLerpFactor(float rate, float deltaTime)
        {
            if (rate <= 0f || deltaTime <= 0f ||
                float.IsNaN(rate) || float.IsInfinity(rate) ||
                float.IsNaN(deltaTime) || float.IsInfinity(deltaTime))
            {
                return 0f;
            }
            float raw = rate * deltaTime;
            if (raw >= 1f)
                return 1f;
            return raw;
        }

        internal static float StepScalar(float current, float target, float rate, float deltaTime)
        {
            float t = ComputeLerpFactor(rate, deltaTime);
            return current + (target - current) * t;
        }

        internal readonly struct ExitClipBlend
        {
            internal ExitClipBlend(
                float activeLayersScale,
                float exitClipWeight,
                float sessionWeight,
                bool finished)
            {
                ActiveLayersScale = activeLayersScale;
                ExitClipWeight = exitClipWeight;
                SessionWeight = sessionWeight;
                Finished = finished;
            }

            internal float ActiveLayersScale { get; }
            internal float ExitClipWeight { get; }
            internal float SessionWeight { get; }
            internal bool Finished { get; }
        }

        /// <summary>
        /// Evaluates layer and session weights during a dedicated exit-clip wind-down.
        /// Active station layers crossfade smoothly into the exit clip over
        /// <paramref name="blendInSeconds"/>, then the whole session fades out over the final
        /// <paramref name="fadeOutSeconds"/> back to vanilla standing idle.
        /// </summary>
        internal static ExitClipBlend EvaluateExitClip(
            float exitElapsedSeconds,
            float exitDurationSeconds,
            float exitStartWeight,
            float blendInSeconds,
            float fadeOutSeconds,
            bool smoothFade)
        {
            float duration = Math.Max(0f, exitDurationSeconds);
            if (duration <= 0f || exitElapsedSeconds >= duration)
                return new ExitClipBlend(0f, 0f, 0f, true);

            float elapsed = Math.Max(0f, exitElapsedSeconds);
            float blendIn = Math.Max(0f, Math.Min(blendInSeconds, duration));
            float inFactor = blendIn <= 0f
                ? 1f
                : PlayableOverlayCore.Ease(elapsed / blendIn, smoothFade);

            float activeScale = 1f - inFactor;
            float exitWeight = inFactor;

            float fadeOut = Math.Max(0f, Math.Min(fadeOutSeconds, duration));
            float remaining = duration - elapsed;
            float outFactor = fadeOut <= 0f || remaining >= fadeOut
                ? 1f
                : PlayableOverlayCore.Ease(remaining / fadeOut, smoothFade);

            float sessionWeight = Math.Max(0f, Math.Min(1f, exitStartWeight)) * outFactor;
            return new ExitClipBlend(activeScale, exitWeight, sessionWeight, false);
        }
    }
}
