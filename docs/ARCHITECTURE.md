# Architecture

Last updated: 2026-12-01

This document describes the high-level architecture, resource model, priority preemption, and frame execution order of `Y4NGZInteractions` (1.1+). For low-level Unity write-defaults, camera-chain seam, and exit-blend engineering details, see [Architecture Internals](internals/ARCHITECTURE_INTERNALS.md).

## Scope

`Y4NGZInteractions` is a local presentation, resource-lease, priority, and restoration runtime. Consumer mods own gameplay logic and authoring; optional multiplayer replication is available via `LCInteractionNetworkSync`.

## Resource lease model

A lease is a `(ResourceKind, PlayerIdentity)` pair:

| Presentation Mode | Local Player Leases | Remote Player Leases |
| --- | --- | --- |
| **PlayableOverlay** | `BodyOverlay` | `BodyOverlay` |
| **DedicatedLocalViewmodel** | `LocalCameraAndArms` | *(rejected — local only)* |
| **BodyWorld** | `BodyAnimator` + `LocalCameraAndArms` | `BodyAnimator` |

- Different remote players never conflict with each other.
- `BodyOverlay` and `BodyAnimator` are separate leases so a `PlayableOverlay` can compose cleanly alongside vanilla or existing controllers, while priority rules prevent conflicting sessions from fighting over the same player.
- Cooperative external claims (`TryClaimPlayerBody`) record an external owner on the player and suspend any lower-priority sessions marked `SuspendWhenPreempted = true`.

## Conflict & suspend/resume pipeline

```mermaid
flowchart LR
    Req["TryStartInteraction"] --> Val["Validate & Preflight\n(Assets / Ownership)"]
    Val --> Check{"Conflicting\nLease?"}
    Check -->|No| Acquire["Acquire Leases\n& Start Presenter"]
    Check -->|Yes| Policy{"ConflictPolicy"}
    Policy -->|RejectIfBusy| Fail["Return false\n(incumbent untouched)"]
    Policy -->|PreemptByPriority| Prio{"req.Priority >=\nincumbent.Priority?"}
    Prio -->|No| FailPrio["Reject\n(lower priority)"]
    Prio -->|Yes| Preempt["Suspend or Interrupt\nIncumbent"]
    Policy -->|InterruptExisting| Preempt
    Preempt --> Acquire
    Acquire -->|Start fails| Rollback["Reacquire & Resume\nIncumbent"]
    Acquire -->|Start succeeds| Done["Active Handle\n(Suspended resumes on end)"]
```

## Session lifecycle

1. A successful start returns a unique `InteractionAnimationHandle`.
2. The coordinator ticks every active session on a monotonic scaled clock (`Time.deltaTime`) and stops sessions automatically for natural duration, graceful exit, player invalidation, death, round unload, vanilla special animations (ladders, terminals, enemy grabs), presenter failure, explicit stop, interruption, or shutdown.
3. Before `InteractionEnded` fires: presenter state is restored, active lookup entries are removed, and leases are released (allowing handlers to safely start a follow-up animation re-entrantly).
4. When a preempting session or external body claim ends, any suspended session waits `ResumeSettleSeconds` and automatically re-acquires its leases if the player is still alive and idle.

## External animator ownership & third-party compatibility

- `BodyWorld` unwraps `AnimatorOverrideController` wrappers (such as emote mods) before validating vanilla ownership and refuses to overwrite unrecognized third-party controllers.
- `PlayableOverlay` attaches a `PlayableGraph` output without replacing `runtimeAnimatorController`, avoiding controller conflicts altogether.
- Third-party 3D player model frameworks (`ModelReplacementAPI`, `BetterLethalVRM`/`LethalVRM`, and custom Humanoid avatar rigs) are synchronized automatically at `LateUpdate` order `31500` (`ExternalModelSyncRunner`):
  - Re-evaluates custom body avatars after post-animation callbacks and exit blends, transferring first-person arm poses onto the local custom body rig when `fullBodyLayerWeight == 0` so third-person/mirror cameras see live weapon and gadget poses.
  - Auto-spawns and anchors third-person prop copies onto custom hand bones with analytical two-bone off-hand IK for two-handed grips (keeping world prop scale at `1.0x` by default via `[CustomSuits]`).
  - Stabilizes `ModelReplacementAPI` first-person viewmodel arms in camera space so bulky shoulders/pauldrons stay behind the camera sightline while hands lock onto weapon grips.
  - Retargets `DedicatedLocalViewmodel` custom arm rigs onto active `replacementViewModel` arms when `[CustomSuits] Retarget Dedicated Viewmodels = true`, falling back cleanly to proxy suppression otherwise.
- Camera stabilizers automatically stand down for known external camera owners (`First Person View`, active XR/LCVR headsets) as well as pre-session `gameplayCamera.localPosition` owners (such as `PlayerDogModel`).

## Frame execution order

| Order | Component | Pass | Responsibility |
| --- | --- | --- | --- |
| head | `ExitPoseBlendPlayerLoop` | `PreLateUpdate` (ahead of animation) | Restores `R` on channels holding exit-blend output so animation passes never sample `P0` |
| `-32000` | `MetarigRootWriteBackOwner` & `ArmsMetarigWriteBackOwner` | `LateUpdate` | Prevents unkeyed standing states from writing back crouched write-defaults before visor placement |
| `-31000` | `ExitPoseBlendRunner` | `LateUpdate` | Blends post-stop `BodyWorld` skin bones smoothly into live vanilla pose over `0.2 s` |
| `0` | `PlayerControllerB.LateUpdate` | `LateUpdate` | Vanilla layer weights, ground follow, arms shift |
| `0` | `InteractionRuntimeHost` | `LateUpdate` | Coordinator tick, `PlayableOverlay` & `BodyWorld` updates, auto-stops, suspend/resume settle |
| `31000` | `PostAnimationCallbackRunner` | `LateUpdate` | Consumer per-frame `BodyWorld` post-animation callbacks |
| `31500` | `ExternalModelSyncRunner` | `LateUpdate` | Custom 3D suit rig sync, first-person sightline stabilization, and third-person prop + off-hand IK |
| `32000` | Camera stabilizers & diagnostics | `LateUpdate` | Camera continuity pins and teardown residue verification |
| render | Visor glue | `onBeforeRender` | Keeps HUD visor locked to the final camera pose |

For deep implementation details of write-defaults ownership, container-only camera repair, and exit-blend channel tracking, read [Architecture Internals](internals/ARCHITECTURE_INTERNALS.md).

## Distribution

- Public NuGet compile packages only — no local game installation required to build or test.
- Binary-compatible additive 1.x surface (`AssemblyVersion` stays `1.0.0.0`, enforced by `Microsoft.CodeAnalysis.PublicApiAnalyzers`).
- Thunderstore release archive ships `Y4NGZInteractions.dll`, `Y4NGZInteractions.xml`, `icon.png`, `README.md`, `LICENSE`, `CHANGELOG.md`, and `manifest.json`.
