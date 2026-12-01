# Architecture Internals

Last updated: 2026-12-01

This document preserves the low-level Unity Animator, write-defaults, camera-chain seam, and exit-blend engineering invariants behind `Y4NGZInteractions`'s `BodyWorld` restoration runtime. Most mod authors do not need these details — start with [Architecture](../ARCHITECTURE.md) and [Getting Started](../GETTING_STARTED.md).

## Mid-session stance invariant

The swapped live-body controller carries a faithful copy of vanilla's `Base Layer`, so it inherits vanilla's one-way crouch cluster: the `crouching` Bool gates only exits out of `CrouchDown`/`CrouchIdle`/`CrouchWalk`, and the sole edge back in is the `startCrouching` trigger fired from vanilla crouch input. An AnyState edge taken mid-session can therefore strand a still-crouched session in the standing cluster, where the standing clip keys the camera chain to standing height while the first-person arms stay crouched.

Every tick, a live-body session compares the player's stance against the Base Layer's settled state and re-fires `startCrouching` when a crouched player is observed outside the crouch cluster. That rule fires on observed state desync only, never on input, so it never doubles up with vanilla's own edge.

## Camera displacement guard & container-only repair

The camera displacement guard has two halves with disjoint ownership:

1. **Instantaneous rest envelope:** measures the viewpoint against both stance rest heights and stops only for a reading beyond the displacement threshold from both. It never stops for a stance mismatch at `t = 0` of a legitimate crouch/stand transition.
2. **Debounced stance viewpoint invariant:** requires a stance mismatch to persist past vanilla's crouch-glide window before stopping the session.

Every stop-time camera-chain correction is applied at the **camera-container level**, never on `gameplayCamera.localPosition`. Vanilla derives the chain from `CameraContainer` every frame, so a container write is transient and self-healing while a camera write is permanent. `teardown_residue_check` asserts at warn level if residue survives either `phase='camera_chain_snap'` or `phase='post_pin_release'`.

## External camera local owners & XR

- **First Person View (`ExternalCameraLocalOwner`):** pushes `gameplayCamera.localPosition` every LateUpdate based on look pitch. When detected from the chainloader, seam restores, rest-baseline refines, and residue checks skip `gameplayCamera.localPosition` and measure from the pristine offset instead.
- **XR / LCVR (`XRSettings.isDeviceActive`):** camera-pin stabilizers skip overriding head-tracked camera position/rotation when an active XR device is detected.

## Per-frame write-defaults ownership

Unity re-captures write-defaults values on the first natural evaluation after any controller swap, in whatever stance the player holds. On Lethal Company's player rig:

- The first-person arms metarig position is keyed only by `Idle1` and the crouch cluster.
- The metarig root position is keyed only by the walk family, `JumpLand`, `FallNoJump`, and the crouch cluster.

After a crouched controller swap, unkeyed standing states (`Idle1`, `Sprint`, `Jump`) would otherwise write back the captured crouch pose. `ArmsMetarigWriteBackOwner` and `MetarigRootWriteBackOwner` classify the Base Layer state, model the authored value per state, and write only when deviation exceeds a 2 cm gate (so healthy captures are a no-op). Both run at execution order `-32000` (ahead of `PlayerControllerB.LateUpdate`, which positions the visor against the camera chain) and inside start/stop seams.

Healthy standing camera rest in player-local space is `(0, 2.351, +0.0135)`.

## Exit pose blend internals

When `[Blending] Smooth Blending` is enabled (default true), `BodyWorld` stops transition smoothly over 0.2 s using smoothstep `3t² - 2t³`:

1. `Stop` captures `P0` (last rendered pose) before locomotion sync, restores vanilla state, captures `R` (restored pose) after the visor seam, and registers the blend.
2. At the head of `PreLateUpdate` (ahead of `DirectorUpdateAnimationBegin`), `ExitPoseBlendPlayerLoop` restores `R` on channels still holding the blend's last write so the upcoming animation pass never reads `P0`.
3. At `LateUpdate` order `-31000`, the blend runner reads each bone channel's live value (using `R` if undriven, or the animator/other writer's value if driven) and blends from `P0` to target via `nlerp` / `lerp`.
4. Any new live-body session, death, controller swap, or shutdown cancels the blend cleanly before the next pass.

## Multiplayer animation sync guard

Vanilla's `PlayerControllerB` syncs `Animator` state hashes per layer over Netcode. `PlayerAnimationSyncStateGuardPatch`:

1. Appends missing slots to vanilla's state-hash arrays so controllers with extra custom layers (`>= 6`) never throw `IndexOutOfRangeException`.
2. Silences outbound state-sync RPC broadcasts for custom layers (`layerIndex >= 6`) whose hashes do not exist on clients running vanilla controllers.
