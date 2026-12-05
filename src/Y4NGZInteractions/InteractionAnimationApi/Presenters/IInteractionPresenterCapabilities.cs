using UnityEngine;

namespace Y4NGZInteractions.InteractionAnimationApi.Presenters
{
    /// <summary>
    /// Optional cleanup hook for presenters that allocate resources during <see cref="IInteractionPresenter.TryPreflight"/>
    /// and need to release them when start fails before <see cref="IInteractionPresenter.TryStart"/>.
    /// </summary>
    internal interface IInteractionPreflightCleanup
    {
        void AbortPreflight();
    }

    /// <summary>
    /// Optional playback-speed hook implemented by presenters supporting runtime speed changes.
    /// </summary>
    internal interface IInteractionPlaybackSpeedControl
    {
        bool TrySetPlaybackSpeed(float speed);
    }

    /// <summary>
    /// Optional runtime transform accessors for spawned props and dedicated viewmodels.
    /// </summary>
    internal interface IInteractionPresentationAccessors
    {
        Transform PrimaryPropTransform { get; }
        Transform SecondaryPropTransform { get; }
        Transform ViewmodelRootTransform { get; }
    }
}
