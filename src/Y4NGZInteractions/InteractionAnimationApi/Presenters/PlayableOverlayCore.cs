using System;

namespace Y4NGZInteractions.InteractionAnimationApi.Presenters
{
    /// <summary>
    /// Pure timing, fade, and weight state machine for <see cref="PlayableOverlayPresenter"/>.
    /// Free of Unity runtime dependencies so every transition can be unit-tested headlessly.
    /// </summary>
    internal sealed class PlayableOverlayCore
    {
        private readonly float fadeInSeconds;
        private readonly float fadeOutSeconds;
        private readonly float naturalDurationSeconds;
        private readonly bool loop;
        private readonly bool smoothFade;
        private readonly int exitClipLayerIndex;
        private readonly float exitClipDurationSeconds;
        private readonly float exitBlendInSeconds;
        private readonly float exitFadeOutSeconds;
        private readonly float[] layerTargetWeights;
        private readonly float[] layerClipTimes;
        private readonly bool[] layerManualTime;
        private readonly bool[] layerRestartPending;

        private float elapsedSeconds;
        private float playbackSpeed;
        private bool exitRequested;
        private float exitElapsedSeconds;
        private float exitStartWeight;
        private float activeLayersExitScale = 1f;
        private float exitClipLayerWeight;
        private float currentWeight;
        private bool finished;

        internal PlayableOverlayCore(
            int layerCount,
            float naturalDurationSeconds,
            bool loop,
            float fadeInSeconds,
            float fadeOutSeconds,
            float playbackSpeed,
            bool smoothFade,
            float[] initialLayerWeights = null,
            int exitClipLayerIndex = -1,
            float exitClipDurationSeconds = 0f,
            float exitBlendInSeconds = 0f,
            float exitFadeOutSeconds = 0f)
        {
            int count = Math.Max(1, layerCount);
            layerTargetWeights = new float[count];
            layerClipTimes = new float[count];
            layerManualTime = new bool[count];
            layerRestartPending = new bool[count];
            for (int i = 0; i < count; i++)
            {
                if (initialLayerWeights != null && i < initialLayerWeights.Length &&
                    !float.IsNaN(initialLayerWeights[i]) && !float.IsInfinity(initialLayerWeights[i]))
                {
                    layerTargetWeights[i] = Clamp01(initialLayerWeights[i]);
                }
                else
                {
                    layerTargetWeights[i] = 1f;
                }
            }

            this.exitClipLayerIndex = exitClipLayerIndex >= 0 && exitClipLayerIndex < count
                ? exitClipLayerIndex
                : -1;
            this.exitClipDurationSeconds = Math.Max(0f, exitClipDurationSeconds);
            this.exitBlendInSeconds = Math.Max(0f, exitBlendInSeconds);
            this.exitFadeOutSeconds = Math.Max(0f, exitFadeOutSeconds);
            if (this.exitClipLayerIndex >= 0)
                layerTargetWeights[this.exitClipLayerIndex] = 0f;

            this.naturalDurationSeconds = Math.Max(0f, naturalDurationSeconds);
            this.loop = loop;
            this.fadeInSeconds = Math.Max(0f, fadeInSeconds);
            this.fadeOutSeconds = Math.Max(0f, fadeOutSeconds);
            this.playbackSpeed = SanitizeSpeed(playbackSpeed);
            this.smoothFade = smoothFade;
            currentWeight = this.fadeInSeconds <= 0f ? 1f : 0f;
        }

        internal int LayerCount => layerTargetWeights.Length;
        internal int ExitClipLayerIndex => exitClipLayerIndex;
        internal float SessionWeight => currentWeight;
        internal float ElapsedSeconds => elapsedSeconds;
        internal float PlaybackSpeed => playbackSpeed;
        internal bool IsExitRequested => exitRequested;
        internal bool IsFinished => finished;

        internal bool TrySetPlaybackSpeed(float speed)
        {
            if (float.IsNaN(speed) || float.IsInfinity(speed) || speed < 0f)
                return false;
            playbackSpeed = speed;
            return true;
        }

        internal bool TrySetLayerWeight(int layerIndex, float weight)
        {
            if (layerIndex < 0 || layerIndex >= layerTargetWeights.Length ||
                float.IsNaN(weight) || float.IsInfinity(weight))
            {
                return false;
            }
            layerTargetWeights[layerIndex] = Clamp01(weight);
            return true;
        }

        internal float GetEffectiveLayerWeight(int layerIndex)
        {
            if (layerIndex < 0 || layerIndex >= layerTargetWeights.Length)
                return 0f;
            if (layerIndex == exitClipLayerIndex)
                return currentWeight * exitClipLayerWeight;
            return currentWeight * activeLayersExitScale * layerTargetWeights[layerIndex];
        }

        internal bool TryRestartLayer(int layerIndex)
        {
            if (layerIndex < 0 || layerIndex >= layerTargetWeights.Length)
                return false;
            layerManualTime[layerIndex] = false;
            layerClipTimes[layerIndex] = 0f;
            layerRestartPending[layerIndex] = true;
            return true;
        }

        internal bool ConsumeLayerRestart(int layerIndex)
        {
            if (layerIndex < 0 || layerIndex >= layerRestartPending.Length || !layerRestartPending[layerIndex])
                return false;
            layerRestartPending[layerIndex] = false;
            return true;
        }

        internal bool TrySetClipTime(int layerIndex, float seconds)
        {
            if (layerIndex < 0 || layerIndex >= layerClipTimes.Length ||
                float.IsNaN(seconds) || float.IsInfinity(seconds))
            {
                return false;
            }
            layerClipTimes[layerIndex] = Math.Max(0f, seconds);
            layerManualTime[layerIndex] = true;
            return true;
        }

        internal bool TryGetManualClipTime(int layerIndex, out float seconds)
        {
            if (layerIndex < 0 || layerIndex >= layerClipTimes.Length || !layerManualTime[layerIndex])
            {
                seconds = 0f;
                return false;
            }
            seconds = layerClipTimes[layerIndex];
            return true;
        }

        internal float BeginExit()
        {
            if (finished)
                return 0f;
            if (!exitRequested)
            {
                exitRequested = true;
                exitElapsedSeconds = 0f;
                exitStartWeight = currentWeight;
                if (exitClipLayerIndex >= 0 && exitClipDurationSeconds > 0f)
                    layerRestartPending[exitClipLayerIndex] = true;
            }
            return exitClipLayerIndex >= 0 && exitClipDurationSeconds > 0f
                ? exitClipDurationSeconds
                : fadeOutSeconds;
        }

        internal void Step(float deltaTime)
        {
            if (finished)
                return;

            float dt = deltaTime > 0f && !float.IsNaN(deltaTime) && !float.IsInfinity(deltaTime)
                ? deltaTime
                : 0f;
            elapsedSeconds += dt * playbackSpeed;

            if (exitRequested)
            {
                exitElapsedSeconds += dt;
                if (exitClipLayerIndex >= 0 && exitClipDurationSeconds > 0f)
                {
                    SpecialStationMath.ExitClipBlend blend = SpecialStationMath.EvaluateExitClip(
                        exitElapsedSeconds,
                        exitClipDurationSeconds,
                        exitStartWeight,
                        exitBlendInSeconds,
                        exitFadeOutSeconds,
                        smoothFade);
                    activeLayersExitScale = blend.ActiveLayersScale;
                    exitClipLayerWeight = blend.ExitClipWeight;
                    currentWeight = blend.SessionWeight;
                    finished = blend.Finished;
                    return;
                }

                if (fadeOutSeconds <= 0f || exitElapsedSeconds >= fadeOutSeconds)
                {
                    currentWeight = 0f;
                    finished = true;
                    return;
                }
                float t = Clamp01(exitElapsedSeconds / fadeOutSeconds);
                float eased = Ease(1f - t, smoothFade);
                currentWeight = exitStartWeight * eased;
                return;
            }

            // Compute fade-in factor.
            float fadeIn = fadeInSeconds <= 0f
                ? 1f
                : Ease(Clamp01(elapsedSeconds / fadeInSeconds), smoothFade);

            // Compute natural-end fade-out for non-looping or bounded clips.
            float naturalFadeOut = 1f;
            if (!loop && naturalDurationSeconds > 0f)
            {
                if (elapsedSeconds >= naturalDurationSeconds)
                {
                    currentWeight = 0f;
                    finished = true;
                    return;
                }

                float remaining = naturalDurationSeconds - elapsedSeconds;
                if (fadeOutSeconds > 0f && remaining < fadeOutSeconds)
                {
                    float denom = Math.Min(fadeOutSeconds, naturalDurationSeconds);
                    naturalFadeOut = denom > 0f
                        ? Ease(Clamp01(remaining / denom), smoothFade)
                        : 0f;
                }
            }

            currentWeight = Math.Min(fadeIn, naturalFadeOut);
        }

        internal static float Ease(float t, bool smooth)
        {
            t = Clamp01(t);
            return smooth ? t * t * (3f - 2f * t) : t;
        }

        private static float Clamp01(float value)
        {
            if (value <= 0f)
                return 0f;
            if (value >= 1f)
                return 1f;
            return value;
        }

        private static float SanitizeSpeed(float speed)
        {
            if (float.IsNaN(speed) || float.IsInfinity(speed) || speed < 0f)
                return 1f;
            return speed;
        }
    }
}
