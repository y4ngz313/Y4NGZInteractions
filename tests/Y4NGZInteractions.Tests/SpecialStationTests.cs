using Xunit;
using Y4NGZInteractions.InteractionAnimationApi.Presenters;

namespace Y4NGZInteractions.Tests
{
    public sealed class SpecialStationTests
    {
        [Fact]
        public void SpecialStationMath_ComputeLerpFactor_ClampsAndHandlesInvalidInputs()
        {
            Assert.Equal(0f, SpecialStationMath.ComputeLerpFactor(0f, 0.016f));
            Assert.Equal(0f, SpecialStationMath.ComputeLerpFactor(20f, 0f));
            Assert.Equal(0f, SpecialStationMath.ComputeLerpFactor(float.NaN, 0.016f));
            Assert.Equal(0f, SpecialStationMath.ComputeLerpFactor(20f, float.PositiveInfinity));
            Assert.Equal(0.32f, SpecialStationMath.ComputeLerpFactor(20f, 0.016f), 4);
            Assert.Equal(1f, SpecialStationMath.ComputeLerpFactor(20f, 0.5f));
        }

        [Fact]
        public void SpecialStationMath_StepScalar_DecaysPitchTowardTargetLikeVanilla()
        {
            float pitch = 35f;
            // 30 frames at 60fps (~0.5s) with vanilla rate 5f decays ~92% toward 0
            for (int i = 0; i < 30; i++)
                pitch = SpecialStationMath.StepScalar(pitch, 0f, SpecialStationMath.DefaultCameraPitchLerpRate, 1f / 60f);

            Assert.True(pitch > 0f && pitch < 4f, $"Expected pitch near 0 after 0.5s, got {pitch}");
        }

        [Fact]
        public void PlayableOverlayCore_InitialLayerWeights_RespectsZeroAndClamps()
        {
            var core = new PlayableOverlayCore(
                layerCount: 4,
                naturalDurationSeconds: 0f,
                loop: true,
                fadeInSeconds: 0f,
                fadeOutSeconds: 0.24f,
                playbackSpeed: 1f,
                smoothFade: true,
                initialLayerWeights: new[] { 1f, 0f, 0.5f, 2f });

            Assert.Equal(1f, core.GetEffectiveLayerWeight(0), 4);
            Assert.Equal(0f, core.GetEffectiveLayerWeight(1), 4);
            Assert.Equal(0.5f, core.GetEffectiveLayerWeight(2), 4);
            Assert.Equal(1f, core.GetEffectiveLayerWeight(3), 4);
        }

        [Fact]
        public void PlayableOverlayCore_DedicatedExitClip_CrossfadesThenFadesOutCleanly()
        {
            var core = new PlayableOverlayCore(
                layerCount: 3, // [0]=Enter, [1]=Idle, [2]=ExitClip
                naturalDurationSeconds: 0f,
                loop: true,
                fadeInSeconds: 0f,
                fadeOutSeconds: 0.24f,
                playbackSpeed: 1f,
                smoothFade: true,
                initialLayerWeights: new[] { 0f, 1f, 0f },
                exitClipLayerIndex: 2,
                exitClipDurationSeconds: 0.42f,
                exitBlendInSeconds: 0.10f,
                exitFadeOutSeconds: 0.18f);

            // Before exit: idle active, exit clip silent
            Assert.Equal(1f, core.GetEffectiveLayerWeight(1), 4);
            Assert.Equal(0f, core.GetEffectiveLayerWeight(2), 4);

            float exitLen = core.BeginExit();
            Assert.Equal(0.42f, exitLen, 4);
            Assert.True(core.ConsumeLayerRestart(2));
            Assert.False(core.ConsumeLayerRestart(2));

            // Halfway through exit blend-in (0.05s): both idle and exit clip partially weighted
            core.Step(0.05f);
            Assert.False(core.IsFinished);
            Assert.True(core.GetEffectiveLayerWeight(1) > 0.3f && core.GetEffectiveLayerWeight(1) < 0.7f);
            Assert.True(core.GetEffectiveLayerWeight(2) > 0.3f && core.GetEffectiveLayerWeight(2) < 0.7f);

            // Middle of exit clip (0.18s): active layers silent, exit clip full weight
            core.Step(0.13f);
            Assert.False(core.IsFinished);
            Assert.Equal(0f, core.GetEffectiveLayerWeight(1), 4);
            Assert.Equal(1f, core.GetEffectiveLayerWeight(2), 4);

            // Inside final fade-out window (0.33s -> 0.09s remaining of 0.18s fade-out)
            core.Step(0.15f);
            Assert.False(core.IsFinished);
            Assert.True(core.SessionWeight > 0.3f && core.SessionWeight < 0.7f);
            Assert.Equal(core.SessionWeight, core.GetEffectiveLayerWeight(2), 4);

            // Past exit duration (0.43s): cleanly finished at weight 0
            core.Step(0.10f);
            Assert.True(core.IsFinished);
            Assert.Equal(0f, core.SessionWeight, 4);
            Assert.Equal(0f, core.GetEffectiveLayerWeight(2), 4);
        }

        [Fact]
        public void PlayableOverlayCore_TryRestartLayer_ClearsManualTimeAndSetsRestartFlag()
        {
            var core = new PlayableOverlayCore(
                layerCount: 2,
                naturalDurationSeconds: 0f,
                loop: true,
                fadeInSeconds: 0f,
                fadeOutSeconds: 0.15f,
                playbackSpeed: 1f,
                smoothFade: true);

            Assert.True(core.TrySetClipTime(1, 0.75f));
            Assert.True(core.TryGetManualClipTime(1, out float t));
            Assert.Equal(0.75f, t, 4);

            Assert.True(core.TryRestartLayer(1));
            Assert.False(core.TryGetManualClipTime(1, out _));
            Assert.True(core.ConsumeLayerRestart(1));
            Assert.False(core.ConsumeLayerRestart(1));
        }
    }
}
