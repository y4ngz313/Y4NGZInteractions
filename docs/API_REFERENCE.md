# API Reference

Last updated: 2026-12-01

- Core namespace: `Y4NGZInteractions.InteractionAnimationApi`
- Optional multiplayer sync namespace: `Y4NGZInteractions.InteractionAnimationApi.Networking`

`Y4NGZInteractions` is a local presentation, resource-ownership, priority, and restoration runtime for Lethal Company. Networking is completely opt-in via `LCInteractionNetworkSync`.

## Code-first PlayableOverlay API (1.1+, recommended)

Play any `AnimationClip` (or array of clips) on a player without authoring an `AnimatorController` or JSON manifest. `PlayableOverlay` runs via Unity `PlayableGraph`, keeps vanilla's `RuntimeAnimatorController` untouched, preserves locomotion, and composes cleanly across mods.

### One-shot play

~~~csharp
bool TryPlayClip(
    PlayerControllerB player,
    PlayClipOptions options,
    out InteractionAnimationHandle handle,
    out string reason);
~~~

`PlayClipOptions` key properties:

| Property | Default | Meaning |
| --- | --- | --- |
| `Clip` / `Clips` | `null` | Primary `AnimationClip` (or multi-clip mixer array) targeting the body animator |
| `FirstPersonArmsClip` | `null` | Optional clip targeting `ScavengerModelArmsOnly/metarig` |
| `Mask` | `None` | Built-in `InteractionBodyMask`: `None`, `UpperBody`, `FullBody`, `FirstPersonArms`, `UpperBodyAndFirstPersonArms`, `RightArmOnly`, `LeftArmOnly` |
| `CustomBonePaths` | `null` | Explicit animator-relative bone paths to mask and restore |
| `Loop` | `false` | Loop until stopped or exited |
| `DurationSeconds` | `0` | Explicit lifetime (`0` = clip length when not looping, infinite when looping) |
| `FadeInSeconds` / `FadeOutSeconds` | `0.12` / `0.15` | Smooth blend-in / blend-out durations |
| `PlaybackSpeed` | `1.0` | Speed multiplier |
| `DampenAnimationRigging` | `false` | Smoothly dampens vanilla `Rig.weight` during playback (ideal for full-body grabs/carries) |
| `StopOnVanillaSpecialAnimation` | `true` | Automatically yields when vanilla starts a ladder, terminal, or special animation |
| `Priority` / `ConflictPolicy` | `AbilityAction` / `PreemptByPriority` | Priority tier and conflict resolution rule |
| `SuspendWhenPreempted` / `ResumeSettleSeconds` | `false` / `0.25` | Auto-suspend on preemption and resume after blocker clears |
| `PropPrefab` / `PropAttachBonePath` / `PropLocalBodyCopy` | `null` / `""` / `false` | Optional attached prop during the overlay |

### Runtime pack registration (reusable + network-syncable)

~~~csharp
var pack = new RuntimeInteractionPackBuilder("my.mod.pack", "1.0.0")
    .AddOverlayClip("wave", waveClip, o => o.Mask = InteractionBodyMask.UpperBodyAndFirstPersonArms)
    .AddOverlayClips("carry", new[] { idleClip, walkClip }, o =>
    {
        o.Loop = true;
        o.DampenAnimationRigging = true;
    })
    .Build();

bool TryRegisterRuntimePack(RuntimeInteractionPackDefinition pack, out string reason);
~~~

### Overlay runtime controls

~~~csharp
bool TrySetOverlayClipTime(InteractionAnimationHandle handle, double timeSeconds);
bool TrySetOverlayLayerWeight(InteractionAnimationHandle handle, int clipIndex, float weight);
~~~

Use `TrySetOverlayClipTime` to scrub or synchronize an overlay's playback position (for example, matching a creature's carry cycle), and `TrySetOverlayLayerWeight` to crossfade between clips in a multi-clip `PlayableOverlay`.

## Priority, preemption, and suspend/resume (1.1+)

Every `InteractionAnimationRequest` carries:

- `Priority` (`InteractionAnimationPriority`):
  - `AmbientGesture = 10` (emotes, idle gestures, walkie poses)
  - `HeldItem = 20` (weapons, tools, held item poses)
  - `AbilityAction = 30` (default — swings, throws, active abilities)
  - `StationOrMovement = 40` (slides, CCTV/mainframe stations, levers, ladders)
  - `EnemyOrCutscene = 50` (enemy grabs, carries, finishers, cutscenes)
- `ConflictPolicy` (`InteractionAnimationConflictPolicy`):
  - `RejectIfBusy` (default): fails if the resource is occupied.
  - `InterruptExisting`: transactionally replaces conflicting sessions regardless of priority.
  - `PreemptByPriority` *(1.1+)*: succeeds if `request.Priority >= incumbent.Priority` (rejects with `interaction_lower_priority_rejected` if lower).
- `SuspendWhenPreempted` (bool, default `false`) & `ResumeSettleSeconds` (float, default `0.25f`):
  - When `true`, preempting the session suspends it (restoring the rig cleanly while keeping the handle valid) and automatically resumes it after the preempting session or external body claim ends and `ResumeSettleSeconds` elapses.

## Cooperative body claims (1.1+)

Mods that animate or lock a player outside `Y4NGZInteractions` (such as custom terminals, slides, or monster grabs) can claim the player body cooperatively so lower-priority `HeldItem` sessions suspend and auto-resume cleanly instead of fighting the rig:

~~~csharp
bool TryClaimPlayerBody(
    PlayerControllerB player,
    string ownerId,
    InteractionAnimationPriority priority,
    out InteractionBodyClaimHandle claimHandle,
    out string reason);

bool TryReleasePlayerBody(InteractionBodyClaimHandle claimHandle);
bool IsPlayerBodyClaimed(PlayerControllerB player, out string ownerId);
~~~

## Inspection, playback speed, and spawned objects (1.1+)

~~~csharp
bool TryGetInteractionInfo(
    InteractionAnimationHandle handle,
    out InteractionAnimationSessionInfo info);

int TryStopInteractionsForPlayer(
    PlayerControllerB player,
    InteractionAnimationStopReason stopReason,
    string packIdFilter = null);

bool TrySetInteractionPlaybackSpeed(InteractionAnimationHandle handle, float speed);
bool TryGetSpawnedProp(InteractionAnimationHandle handle, out GameObject propInstance);
bool TryGetViewmodelRoot(InteractionAnimationHandle handle, out GameObject viewmodelRoot);
~~~

`InteractionAnimationSessionInfo` exposes `Handle`, `PackId`, `InteractionId`, `PresentationKind`, `Priority`, `IsSuspended`, `ElapsedSeconds`, `NormalizedProgress`, and `OwnerClientId`.

## Opt-in multiplayer sync helper (1.1+)

Namespace: `Y4NGZInteractions.InteractionAnimationApi.Networking`

~~~csharp
bool LCInteractionNetworkSync.EnsureRegistered();

bool LCInteractionNetworkSync.TryStartSynced(
    InteractionAnimationRequest request,
    out InteractionAnimationHandle localHandle,
    out string reason);

bool LCInteractionNetworkSync.TryStopSynced(
    InteractionAnimationHandle localHandle,
    InteractionAnimationStopReason stopReason);

bool LCInteractionNetworkSync.TryBeginExitSynced(
    InteractionAnimationHandle localHandle,
    out string reason);
~~~

- Built on Unity Netcode's `CustomMessagingManager` (channel `Y4NGZInteractions.Sync.v1`).
- **Zero overhead if unused:** sends no messages and registers no handler unless your mod calls it.
- Server-validated: clients may only request sync for their own `actualClientId`; the host fans out to all other connected clients.

## Manifest-based registration (`BodyWorld` & `DedicatedLocalViewmodel`)

`InteractionAnimationPackDefinition` requires:

- `PackId`: stable pack identifier and canonical session-owner identity.
- `Version`: consumer pack version.
- `AssetRootPath`: existing directory confining every relative bundle path.
- `Interactions`: one or more `InteractionAnimationDefinition` entries (`InteractionId`, `PresentationKind`, `ManifestJson`).

~~~csharp
bool TryRegisterInteractionPack(InteractionAnimationPackDefinition pack, out string reason);

InteractionAnimationValidationReport ValidateInteractionPack(
    InteractionAnimationPackDefinition pack);

InteractionAnimationValidationReport ValidateInteractionManifest(
    string manifestJson,
    string expectedInteractionId,
    InteractionAnimationPresentationKind presentationKind);

bool TryPreloadInteractionAssets(string packId, string interactionId, out string reason);
~~~

## Starting, stopping, and exit pose blending

~~~csharp
bool TryStartInteraction(
    InteractionAnimationRequest request,
    out InteractionAnimationHandle handle,
    out string reason);

bool IsInteractionActive(InteractionAnimationHandle handle);

bool TryGetActiveInteraction(
    PlayerControllerB player,
    InteractionAnimationPresentationKind presentationKind,
    out InteractionAnimationHandle handle);

bool TryStopInteraction(
    InteractionAnimationHandle handle,
    InteractionAnimationStopReason stopReason);

bool TryBeginInteractionExit(InteractionAnimationHandle handle, out string reason);
~~~

### What happens when `TryStopInteraction` returns

`TryStopInteraction` restores the animator and releases leases synchronously before returning. When `[Blending] Smooth Blending` is enabled (the default) and the stop arms an exit blend (`Requested`, `NaturalEnd`, `PresenterFailure`, or `Interrupted` while controlled):

- **If stopped after the frame's animation pass** (`LateUpdate`, post-animation callback, `WaitForEndOfFrame`): skin bones hold the session's last rendered pose (`P0`) on return, then blend smoothly to vanilla over `0.2 s`.
- **If stopped before the frame's animation pass** (`Update`, `FixedUpdate`, `yield return null`): skin bones hold the restored vanilla pose (`R`) on return, and the blend runner writes `P0` right after the animation pass so the stop frame still renders seamlessly.
- **No blend is armed** on conflict-suspend stops (`InterruptExisting` step 4), `Stop` + `Start` in the same call, `PlayerDied`, `PlayerInvalidated`, `RoundUnloaded`, `Shutdown`, physics-step animators, or when `Smooth Blending` is disabled.
- **Consumer bone writes win:** any bone written every frame by another system becomes that channel's live target.

## Parameters (`BodyWorld` & `DedicatedLocalViewmodel`)

~~~csharp
bool TrySetInteractionBool(InteractionAnimationHandle handle, string parameterName, bool value);
bool TrySetInteractionInt(InteractionAnimationHandle handle, string parameterName, int value);
bool TrySetInteractionFloat(InteractionAnimationHandle handle, string parameterName, float value);
bool TryFireInteractionTrigger(InteractionAnimationHandle handle, string parameterName);
~~~

## Post-animation callback (`BodyWorld`)

~~~csharp
bool TrySetInteractionPostAnimationCallback(
    InteractionAnimationHandle handle,
    Action<InteractionAnimationFrame> callback);
~~~

Runs once per active `BodyWorld` session per frame in `LateUpdate` (order `31000`), after vanilla `PlayerControllerB.LateUpdate` and before camera stabilizers and visor glue. Safe to write player bones/IK targets, read the animator, set parameters, or stop/exit the session's own handle. Throwing callbacks are caught, logged once, and cleared without stopping the session.

## Completion event

~~~csharp
event EventHandler<InteractionAnimationEndedEventArgs> InteractionEnded;
~~~

Fires **exactly once** per started session, strictly **after** restoration, lease release, and active-handle removal (re-entrant starts inside a handler are safe). Subscriber exceptions are isolated.
