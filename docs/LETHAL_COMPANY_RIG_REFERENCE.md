# Lethal Company Rig Reference

Last updated: 2026-12-01

Both `PlayableOverlay` and `BodyWorld` animate the live `PlayerControllerB` body animator. Clips must therefore bind to the exact transform paths of the player hierarchy. No particular retargeting tool is required — you can animate directly on our clean-room Blender template ([templates/blender/lc-player-armature-cleanroom.blend](../templates/README.md)) or retarget from any rig using the verified paths below.

Paths below were verified directly against Lethal Company **v81** (`Player.prefab`). The player rig is game scene data owned by Lethal Company and can change in future game updates; see **Re-verifying after a game update** below.

## How clip paths resolve

- **Body clips** resolve relative to `playerBodyAnimator.transform`, which lives on `ScavengerModel/metarig`. A curve bound to `spine/spine.001` animates `ScavengerModel/metarig/spine/spine.001`.
- **First-person arms** are a separate arms-only skeleton nested inside the same animator hierarchy at `ScavengerModelArmsOnly/metarig/...` relative to `metarig`.
- **Prop attachment bones** (`attachBonePath` in a schema-2 manifest or `PropAttachBonePath` in `PlayClipOptions`) resolve against the presenter's arms metarig. Either a canonical path (such as `spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R`) or a bare leaf bone name (such as `hand.R`) works.
- **Silent mismatch warning:** Bindings that do not resolve are not hard errors at runtime — Unity silently skips the curve and the bone does not move. Always double-check spelling (`arm.R_upper`, not `upper_arm.R`).

## Visual hierarchy overview

```mermaid
flowchart TD
    M["ScavengerModel/metarig (Animator root)"] --> S["spine"]
    M --> FP["ScavengerModelArmsOnly/metarig"]
    M --> CAM["CameraContainer/MainCamera"]
    M --> RIG["Rig 1 (Leg & Body IK)"]

    S --> S1["spine.001 -> spine.002 -> spine.003"]
    S1 --> HEAD["spine.004 (Head)"]
    S1 --> ARM_L["shoulder.L -> arm.L_upper -> arm.L_lower -> hand.L"]
    S1 --> ARM_R["shoulder.R -> arm.R_upper -> arm.R_lower -> hand.R"]
    ARM_R --> SH["ServerItemHolder"]

    S --> LEG_L["thigh.L -> shin.L -> foot.L -> toe.L / heel.02.L"]
    S --> LEG_R["thigh.R -> shin.R -> foot.R -> toe.R / heel.02.R"]

    FP --> FPS3["spine.003"]
    FPS3 --> FPA_L["shoulder.L -> arm.L_upper -> arm.L_lower -> hand.L"]
    FPS3 --> FPA_R["shoulder.R -> arm.R_upper -> arm.R_lower -> hand.R"]
    FPA_R --> LH["LocalItemHolder"]
```

## Supported transform paths (body animator root: `metarig`)

### Spine, head, and arms chain

~~~text
spine
spine/spine.001
spine/spine.001/spine.002
spine/spine.001/spine.002/spine.003
spine/spine.001/spine.002/spine.003/spine.004
spine/spine.001/spine.002/spine.003/spine.004/spine.004_end
spine/spine.001/spine.002/spine.003/shoulder.L
spine/spine.001/spine.002/spine.003/shoulder.L/arm.L_upper
spine/spine.001/spine.002/spine.003/shoulder.L/arm.L_upper/arm.L_lower
spine/spine.001/spine.002/spine.003/shoulder.L/arm.L_upper/arm.L_lower/hand.L
spine/spine.001/spine.002/spine.003/shoulder.R
spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper
spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper/arm.R_lower
spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R
spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R/ServerItemHolder
~~~

Note the segment names: `arm.L_upper` / `arm.L_lower` (not `upper_arm.L` or `forearm.L`), and the head/neck bone is `spine.004` (not `head`). Exact spelling is contract data.

### Fingers

Each hand has five finger chains, `finger1` (thumb) through `finger5`, each with one `.001` child segment (and `_end` leaf):

~~~text
.../hand.L/finger1.L
.../hand.L/finger1.L/finger1.L.001
.../hand.L/finger2.L
.../hand.L/finger2.L/finger2.L.001
... (finger3.L, finger4.L, finger5.L follow the same pattern)
.../hand.R/finger1.R
.../hand.R/finger1.R/finger1.R.001
... (finger2.R through finger5.R follow the same pattern)
~~~

### Legs and feet

~~~text
spine/thigh.L
spine/thigh.L/shin.L
spine/thigh.L/shin.L/foot.L
spine/thigh.L/shin.L/foot.L/toe.L
spine/thigh.L/shin.L/foot.L/heel.02.L
spine/thigh.R
spine/thigh.R/shin.R
spine/thigh.R/shin.R/foot.R
spine/thigh.R/shin.R/foot.R/toe.R
spine/thigh.R/shin.R/foot.R/heel.02.R
~~~

The thighs parent directly to `spine`, not to a separate pelvis bone.

### Animation Rigging control transforms (body)

The base game drives leg and arm IK with Unity Animation Rigging constraints. These control transforms exist under `metarig` and are captured/restored by the API around live-body sessions:

~~~text
spine/spine.001/spine.002/spine.003/LeftArm_target
spine/spine.001/spine.002/spine.003/RightArm_target
Rig 1/LeftLeg/LeftLeg_target
Rig 1/LeftLeg/LeftLeg_hint
Rig 1/RightLeg/RightLeg_target
Rig 1/RightLeg/RightLeg_hint
~~~

In `PlayableOverlay`, set `DampenAnimationRigging = true` on `PlayClipOptions` if your clip drives legs or arms directly and you want vanilla IK constraints to yield cleanly while the clip plays.

### First-person arms rig

The local player's camera-space arms are a second metarig nested inside the same animator hierarchy:

~~~text
ScavengerModelArmsOnly/metarig
ScavengerModelArmsOnly/metarig/spine.003
ScavengerModelArmsOnly/metarig/spine.003/shoulder.L
ScavengerModelArmsOnly/metarig/spine.003/shoulder.L/arm.L_upper
ScavengerModelArmsOnly/metarig/spine.003/shoulder.L/arm.L_upper/arm.L_lower
ScavengerModelArmsOnly/metarig/spine.003/shoulder.L/arm.L_upper/arm.L_lower/hand.L
ScavengerModelArmsOnly/metarig/spine.003/shoulder.R
ScavengerModelArmsOnly/metarig/spine.003/shoulder.R/arm.R_upper
ScavengerModelArmsOnly/metarig/spine.003/shoulder.R/arm.R_upper/arm.R_lower
ScavengerModelArmsOnly/metarig/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R
ScavengerModelArmsOnly/metarig/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R/LocalItemHolder
~~~

Hands carry the same `finger1`..`finger5` chains as the body rig. First-person arms IK control transforms:

~~~text
ScavengerModelArmsOnly/metarig/spine.003/RigArms/LeftArm/ArmsLeftArm_target
ScavengerModelArmsOnly/metarig/spine.003/RigArms/RightArm/ArmsRightArm_target
ScavengerModelArmsOnly/metarig/spine.003/RigArms/RightArmClipboard/ArmsRightArm_target
~~~

### Camera

The gameplay camera container also lives under `metarig`:

~~~text
CameraContainer
CameraContainer/MainCamera
~~~

Avoid binding `CameraContainer` in custom clips unless you explicitly intend to animate the viewpoint.

## Clean-room authoring templates

Both `templates/blender/lc-player-armature-cleanroom.blend` and `examples/UnityProject`'s `BodyWorldProxy` use the exact verified v81 bone names and hierarchy above with clean-room primitive geometry/armatures (zero extracted game meshes or textures). Clips authored against them play directly on the live player in-game.

## Re-verifying after a game update

The hierarchy above is game scene data owned by Lethal Company. To confirm it against a future game version:

1. Install a runtime inspector such as UnityExplorer in a test profile, open the scene graph, and expand `Player/ScavengerModel/metarig`.
2. Or author a probe clip binding a suspect path; if the path is wrong, Unity logs `Could not resolve '<path>' because it is not a child Transform in the Animator hierarchy`.

## Binding best practices

- Use forward slashes in manifest paths (`/`), never backslashes (`\`).
- Do not add leading or trailing slashes or `.` / `..` segments.
- Keep controller parameter types exact for `BodyWorld` manifests.
- Validate clip bindings in Unity using `Y4NGZ Interactions > Validate Selected Payload` before exporting AssetBundles, and verify at least once in-game.
