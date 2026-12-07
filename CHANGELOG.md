# Changelog

Last updated: 2026-12-07

## 1.1.1

- Added universal 3D custom-suit compatibility (`ModelReplacementAPI`, `LethalVRM`, and humanoid body replacements) across `PlayableOverlay`, `LiveBodyAnimator`, and `DedicatedLocalViewmodel` presenters.
- Synced custom first-person viewmodels on the same frame as live-body weapon overlays, keeping shoulders behind the camera while preserving side-entry forearm roll and distal finger curl.
- Propagated all 20 third-person finger phalanx poses onto custom humanoid body and shadow rigs, and anchored held props and off-hand IK onto active replacement hands.
- Fixed custom-suit first-person viewmodel forearms and hands retaining outward `localPosition` offsets after partial-weight exit pose blends, keeping limb segment local positions locked to bind values across fade-outs and session teardown so sprint arms stay aligned.
- Preserved natural clavicle bind lengths on stabilized custom first-person viewmodels, distributed forearm-to-hand axial pronation roll (`55% / 45%`) while preserving exact final hand pose, and calibrated first-person left/right shoulder rest offsets against the chest frame.

## 1.1.0

### New features (additive 1.x API — binary compatible with 1.0.x consumers)

- **`PlayableOverlay` presentation mode & code-first C# API:** Play one or more `AnimationClip`s on a player without authoring a 6-layer shell `AnimatorController` or JSON manifest (`TryPlayClip`, `PlayClipOptions`, `InteractionBodyMask`, `RuntimeInteractionPackBuilder`, `TryRegisterRuntimePack`, `TrySetOverlayClipTime`, `TrySetOverlayLayerWeight`). Built on Unity `PlayableGraph`, preserving vanilla locomotion and coexisting cleanly with third-party animation mods.
- **Priority preemption & suspend/resume:** Added `InteractionAnimationPriority` (`AmbientGesture`, `HeldItem`, `AbilityAction`, `StationOrMovement`, `EnemyOrCutscene`), `InteractionAnimationConflictPolicy.PreemptByPriority`, `SuspendWhenPreempted`, and `ResumeSettleSeconds` so temporary stations, slides, ladders, and enemy grabs suspend and automatically resume held-item poses.
- **Cooperative body claims & inspection:** Added `TryClaimPlayerBody`, `TryReleasePlayerBody`, `IsPlayerBodyClaimed`, `TryGetInteractionInfo`, `TryStopInteractionsForPlayer`, `TrySetInteractionPlaybackSpeed`, `TryGetSpawnedProp`, and `TryGetViewmodelRoot` so mods that animate the player outside the API can coordinate cleanly with active sessions.
- **Opt-in multiplayer sync helper:** Added `LCInteractionNetworkSync` (`EnsureRegistered`, `TryStartSynced`, `TryStopSynced`, `TryBeginExitSynced`) over Unity Netcode `CustomMessagingManager`. Sends zero messages unless explicitly called.
- **Mod-author ergonomics & templates:** Shipped `Y4NGZInteractions.xml` inside the Thunderstore package for IDE IntelliSense, added NuGet `.nupkg` packaging metadata, added a schema-2 JSON Schema (`schemas/interaction-manifest.v2.schema.json`), added a clean-room Blender player armature template (`templates/blender/`), updated the Unity example to animate verified v81 player bone paths, and overhauled the developer documentation.

### Stability & compatibility fixes

- Fixed camera rotation and position stabilizer teardown lifecycle so stabilizers stop safely on death, ladder climbing, vanilla special animations, or failed animator restore, and never latch a stale baseline across repeated crouches.
- Hardened `VanillaPlayerStateMonitor` and added `VanillaSpecialAnimationPreWritePatches` so active sessions yield cleanly before vanilla enters ladders, terminals, or special animations (without false-blocking on non-grabbing enemies).
- Improved third-party compatibility: unwrapped `AnimatorOverrideController` instances (such as TooManyEmotes) before controller ownership checks, hid `ModelReplacementAPI` / `LethalVRM` viewmodel proxies cleanly during `DedicatedLocalViewmodel` sessions, skipped camera-pin fighting when XR / LCVR is active, silenced Netcode layer-sync RPC noise on custom layers `>= 6`, and stripped `NetworkObject`/script/particle side effects on local viewmodels and `localBodyCopy` prop clones.
- Fixed bundle retention when `bundleInternalName` is omitted, destroyed temporary `AnimatorOverrideController` clones on stop, used monotonic scaled delta time for session clocks, preserved live animator parameters/layer weights across snapshots, ensured `ExitPoseBlendPlayerLoop` re-installs cleanly, and pruned destroyed players from `RestoreDiagnostics`.

## 1.0.7

- Layer fades ease in and out instead of moving in a straight line
  (y4ngz313 Upgrades issue 848).
- Interactions blend back into the player's live vanilla pose over 0.2 s when they finish or are cancelled, instead of snapping to it.
- The `Smooth Blending` config entry (default on) controls both the
  eased fades and the 0.2 s return; off gives straight-line fades and the
  instant return. It replaces the `Restore State Mode` entry, which is gone
  and is deleted from existing config files on first launch.
- Schema-2 manifests can list `body.layers`: any number of named controller
  layers (up to 8), each limited to the viewers that should see it, and
  yielding to vanilla's sprint arms and hands-on-wall pose.
- A post-animation callback runs a consumer's code after vanilla has posed
  the player each frame (`TrySetInteractionPostAnimationCallback`).
- Schema-1 manifests that omit a key now get its documented default instead
  of the type's zero value.
- A schema-1 manifest that omits `suppressRigBuilders` now suppresses rig
  builder rebuilds, as documented (default true); it read false before.
- With First Person View installed, ending an interaction while looking down
  no longer shows a frame from inside the body: the library leaves the camera
  offset that First Person View sets alone (#59).
- Routine interaction telemetry no longer goes to the log; a new
  `Enable Interaction Telemetry Logger` config entry (default off) turns it
  back on at Info (y4ngz313 Company issue 2128).

## 1.0.6

- Props can opt in to `localBodyCopy`: the local player's own body then holds
  a visual copy of the prop, seen by other cameras that render that body
  (such as a drone camera); the player's own view keeps the first-person prop
  as before (y4ngz313 Upgrades issue 806).

## 1.0.5

- Crouched item pickup and drop no longer stand the body up for a frame:
  live-body sessions enter the crouched pose instantly at start and stop, and
  a base layer captured mid-transition replays its destination state. The
  session tick no longer allocates per frame (y4ngz313 Upgrades issue 680).

## 1.0.4

- Fixed a player's knee staying bent backwards after a live-body interaction
  ended mid-stride (the rig now re-captures vanilla's leg bind pose).
- Fixed a single black frame on drop, pocket or weapon switch after a first-person
  live-body interaction: the helmet visor now follows the camera through the
  restore-seam camera pin instead of being left where the interaction's last pose
  put it (y4ngz313 Upgrades issue 660).

## 1.0.3

- Rewrote the Thunderstore page on the shared Y4NGZ template (About Y4NGZ, Requirements, Compatibility, GitHub and Bugs sections). No code changes (#47).

## 1.0.2

- Fixed picking up or dropping an item while crouched breaking the player
  animation, camera, and movement.
- Fixed equipping or dropping a weapon while crouched leaving the first-person
  arms below the camera while moving, and movement stalling and snapping on
  every walk start afterwards.
- Fixed the top edge of the visor clipping for one frame on every weapon
  pickup and drop.
- Fixed the camera jumping for one frame, and briefly jerking up and back down,
  on a crouched drop.
- Fixed a crouched drop leaving the next interaction's viewpoint below the
  floor.
- Fixed the first-person arms showing one stale frame at the start of an
  interaction.
- Fixed crouched walking with a live-body weapon detaching the arms from the
  camera after a jump or a fall.
- Fixed crouch-walking playing the sprint arms animation.
- Fixed crouching sometimes playing twice during live-body interactions.
- A second `Y4NGZInteractions.dll` anywhere in the plugins tree is now reported
  at startup with its path, and the startup log names the loaded version and
  location.
- New config keys `Own Arms Metarig Write-Back` and `Own Metarig Root
  Write-Back`, both on by default.

## 1.0.1

- Survive BepInEx `HideManagerGameObject=false`: the runtime host owns its
  lifecycle on a `DontDestroyOnLoad` object, and teardown only runs on a real
  application quit. Fixes the API dying immediately after chainloader in some
  mod-manager profiles.
- Added IK bake telemetry and a degenerate-input warning to `IkBakeProbe`.

## 1.0.0

- Finalized the standalone local presentation, ownership, and restoration
  contract for BodyWorld and DedicatedLocalViewmodel interactions.
- Added reject-if-busy and transactional interrupt-existing conflict policies,
  per-player resource leases, immutable registration snapshots, and exactly-once
  completion events after restoration.
- Added strict, path-specific schema-2 validation while retaining schema-1 JSON
  migration for the 1.x line, including legacy prop-bone lookup compatibility.
- Added deterministic stop handling for invalidation, death, round unload,
  presenter failure, interruption, requested stop, natural end, and shutdown.
- Decoupled live-body camera semantics, preserved crouch and stance continuity
  across swaps, and drove locomotion parameters for remote-player sessions.
- Made first-person camera pinning stance-relative and reduced routine interaction
  log noise.
- Removed the unused backend abstraction, production hotkey probe, and Input
  System dependency.
- Made profile deployment opt-in and centralized version 1.0.0 for the assembly,
  plugin metadata, and package stager.
- Added behavioral tests, public API analysis, clean-room examples, authoring
  validators, Markdown checks, Windows CI, and deterministic package verification.
- Restricted the release archive to the DLL, icon, README, license, changelog,
  and manifest.

Clean-profile gameplay, multiplayer ownership/restoration, crouch/viewpoint
behavior, downstream consumer rebuilds, and final package inspection remain
required before publication.
