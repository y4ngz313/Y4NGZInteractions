# Y4NGZ Interactions

![About Y4NGZ](https://raw.githubusercontent.com/y4ngz313/Y4NGZMedia/main/shared/about-y4ngz.png)

<p align="center"><a href="https://soundcloud.com/y4ngz"><img src="https://img.shields.io/badge/SoundCloud-FF5500?style=for-the-badge&amp;logo=soundcloud&amp;logoColor=white" alt="Y4NGZ on SoundCloud"></a>&nbsp;&nbsp;&nbsp;<a href="https://www.youtube.com/@marylandcollective3007"><img src="https://img.shields.io/badge/YouTube-FF0000?style=for-the-badge&amp;logo=youtube&amp;logoColor=white" alt="Y4NGZ on YouTube"></a>&nbsp;&nbsp;&nbsp;<a href="https://www.instagram.com/officialy4ngz/"><img src="https://img.shields.io/badge/Instagram-E4405F?style=for-the-badge&amp;logo=instagram&amp;logoColor=white" alt="Y4NGZ on Instagram"></a>&nbsp;&nbsp;&nbsp;<a href="https://x.com/TheKiddY4ngz"><img src="https://img.shields.io/badge/X-000000?style=for-the-badge&amp;logo=x&amp;logoColor=white" alt="Y4NGZ on X"></a></p>

I am **Y4NGZ**, an up and coming rapper out of NYC/Detroit. All of my mods are inspired by the music I write. I want to thank all of you in the Lethal Company Modding Community for your kind words and support of all of my music. Without you I would never have been able to accomplish my dream of becoming a full time musician. I will be touring across the global southern hemisphere in Summer 2027. Dates and cities TBA. If there is somewhere you want me to visit please contact me on my [Soundcloud](https://soundcloud.com/y4ngz).

## Generative AI usage

The entire code base of this mod was created with generative AI. Assets are  
free, licensed, paid for, or generated with AI tools. If you do not wish to play  
with AI-generated content, do not install this mod.

## What Y4NGZ Interactions does

Y4NGZ Interactions is a custom player and first-person animation library for Lethal Company mods. It adds nothing on its own — install it when required by another mod, or reference it from your own mod to play custom animations cleanly with automatic rig, camera, visor, prop, and crouch-stance restoration.

Code, templates, and original example assets are licensed under the MIT License.

## For Mod Authors

Any Lethal Company mod can use Y4NGZ Interactions to play custom animations on the player body or in first person without touching `RuntimeAnimatorController` internals:

```csharp
using Y4NGZInteractions.InteractionAnimationApi;

var options = new PlayClipOptions
{
    Clip = myWaveClip,
    Mask = InteractionBodyMask.UpperBodyAndFirstPersonArms,
    FadeInSeconds = 0.12f,
    FadeOutSeconds = 0.15f
};

LCInteractionAnimationAPI.TryPlayClip(player, options, out var handle, out var reason);
```

- **Three playback modes:** `PlayableOverlay` (play any `AnimationClip` with zero AnimatorController boilerplate), `DedicatedLocalViewmodel` (self-contained first-person rig), and `BodyWorld` (full controller replacement with schema-2 manifests).
- **Priority & suspend/resume:** Interactions declare a `Priority` tier (`AmbientGesture`, `HeldItem`, `AbilityAction`, `StationOrMovement`, `EnemyOrCutscene`) so higher-priority actions suspend and cleanly resume held-item poses.
- **Optional multiplayer sync:** Call `LCInteractionNetworkSync.TryStartSynced` if you want built-in Netcode replication, or bring your own RPCs.
- **Full IntelliSense & authoring templates:** `Y4NGZInteractions.xml` ships beside the DLL in this package. Documentation, clean-room Blender player rig templates, Unity validator tools, and JSON Schema live at https://github.com/y4ngz313/Y4NGZInteractions.

## Compatibility

Requires **BepInExPack**. These Y4NGZ mods use it:

| Mod | What it adds |
| --- | --- |
| **Y4NGZ Upgrades** | Fists, tablet, Worklight Beacon and Lucky-8 animations. |
| **Better Armory** | Weapon and grenade animations. |
| **LethalCCTV** | Camera operator animations. |
| **Contracted** | Pest Control lever and Bundy finisher animations. |

## Bugs

Report bugs at https://github.com/y4ngz313/Y4NGZInteractions/issues.
