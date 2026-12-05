# Authoring Templates

Last updated: 2026-12-01

This directory provides clean-room authoring templates so mod authors can animate Lethal Company players without reverse-engineering bone paths or extracting game assets.

## Blender Clean-Room Player Armature

- File: `blender/lc-player-armature-cleanroom.blend`
- Generator script: `blender/build_cleanroom_armature.py`

Contains two original procedural armatures matching the verified Lethal Company v81 transform hierarchy:

1. `metarig` — full third-person skeleton (`spine` -> `spine.001` -> `spine.002` -> `spine.003` -> `spine.004`, left/right `shoulder` -> `arm_*_upper` -> `arm_*_lower` -> `hand` + `finger1`..`finger5`, and `thigh` -> `shin` -> `foot` -> `toe`/`heel.02`).
2. `ScavengerModelArmsOnly/metarig` — first-person arms subtree (`spine.003` + left/right arms and fingers).

No game meshes, textures, or clips are included.

### Exporting a clip to Unity (`PlayableOverlay` workflow)

1. Open `templates/blender/lc-player-armature-cleanroom.blend` in Blender.
2. Animate `metarig` (third-person) and/or `ScavengerModelArmsOnly/metarig` (first-person arms) in Pose Mode.
3. Export FBX (`File > Export > FBX`):
   - **Object Types:** Armature
   - **Bake Animation:** enabled (`Force Start/End Keying` on, `Simplify` = 0)
   - **Armature:** disable `Add Leaf Bones`
4. Drop the FBX into Unity, set Rig to **Generic**, duplicate the `AnimationClip` out of the FBX if you want to edit curves, and pack it into an AssetBundle.
5. In your mod, load the `AnimationClip` from your AssetBundle and pass it directly to `LCInteractionAnimationAPI.TryPlayClip(player, new PlayClipOptions { Clip = myClip, Mask = InteractionBodyMask.UpperBodyAndFirstPersonArms }, out var handle, out _)`.

### Regenerating the `.blend` template

~~~powershell
blender --background --python templates/blender/build_cleanroom_armature.py
~~~

## Unity Authoring Tools `.unitypackage`

The Unity validator and clean-room example builder live in `examples/UnityProject/Assets/Editor/`. To export them as a portable `.unitypackage` for your own Unity project, run:

~~~powershell
powershell -ExecutionPolicy Bypass -File scripts/export-unitypackage.ps1
~~~

This creates `templates/unity/Y4NGZInteractions.AuthoringTools.unitypackage`, which you can drag directly into any Unity 2022.3+ project.
