# Getting Started

Last updated: 2026-12-01

This guide gets your first custom Lethal Company player animation playing in under 5 minutes using the 1.1+ code-first `PlayableOverlay` API, then walks through building AssetBundles and running the full sample consumer.

## Plain-language glossary

- **Consumer**: your BepInEx mod — the code that registers and starts animations.
- **PlayableOverlay** *(recommended)*: plays one or more `AnimationClip`s on top of vanilla's Animator via Unity `PlayableGraph`. No `AnimatorController` or JSON manifest required; vanilla locomotion and other mods keep working cleanly.
- **DedicatedLocalViewmodel**: spawns a self-contained first-person rig prefab under the local player's camera (local player only).
- **BodyWorld**: swaps the player's `RuntimeAnimatorController` to a consumer-authored controller described by a schema-2 JSON manifest (use when you need multi-layer state machines, clip packs, or complex weapon holds).
- **Priority & suspend/resume**: sessions declare a priority tier (`AmbientGesture`, `HeldItem`, `AbilityAction`, `StationOrMovement`, `EnemyOrCutscene`) so higher-priority actions suspend and cleanly resume held-item poses.
- **Arms metarig**: Lethal Company's separate first-person arms skeleton nested at `ScavengerModelArmsOnly/metarig` inside the player animator.

## Part 1: Play your first animation in 5 minutes (no JSON, no AnimatorController)

### 1. Add the dependency

In your Thunderstore `manifest.json`:

~~~json
"dependencies": [
  "BepInEx-BepInExPack-5.4.2305",
  "y4ngz313-Y4NGZInteractions-1.1.0"
]
~~~

In your plugin class:

~~~csharp
using BepInEx;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZInteractions.InteractionAnimationApi;
using Y4NGZInteractions.InteractionAnimationApi.Networking;

[BepInDependency("com.y4ngz.interactions", BepInDependency.DependencyFlags.HardDependency)]
[BepInPlugin("your.mod.guid", "YourMod", "1.0.0")]
public sealed class YourPlugin : BaseUnityPlugin
{
    private const string PackId = "your.mod.emotes";
    private bool registered;
    private InteractionAnimationHandle activeHandle;

    private void Update()
    {
        if (!registered && LCInteractionAnimationAPI.IsInitialized)
        {
            // Load your AnimationClip from an AssetBundle (or author one in Blender
            // using templates/blender/lc-player-armature-cleanroom.blend).
            AnimationClip waveClip = LoadMyWaveClip();

            var pack = new RuntimeInteractionPackBuilder(PackId, "1.0.0")
                .AddOverlayClip("wave", waveClip, options =>
                {
                    options.Mask = InteractionBodyMask.UpperBodyAndFirstPersonArms;
                    options.FadeInSeconds = 0.12f;
                    options.FadeOutSeconds = 0.15f;
                })
                .Build();

            registered = LCInteractionAnimationAPI.TryRegisterRuntimePack(pack, out _);
        }

        PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
        if (registered && localPlayer != null && Input.GetKeyDown(KeyCode.H))
        {
            var request = new InteractionAnimationRequest
            {
                Player = localPlayer,
                PackId = PackId,
                InteractionId = "wave",
                Priority = InteractionAnimationPriority.AmbientGesture,
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority
            };

            // Plays locally AND replicates to all connected clients automatically:
            LCInteractionNetworkSync.TryStartSynced(request, out activeHandle, out _);
        }
    }
}
~~~

### 2. Reference the DLL (with IntelliSense)

Download the Thunderstore package (or build from source) and reference `Y4NGZInteractions.dll` in your `.csproj` with `Private="false"` so your build does not ship a duplicate copy of the DLL. Keep `Y4NGZInteractions.xml` beside the DLL for full XML IntelliSense documentation in Visual Studio, Rider, and VS Code.

~~~xml
<ItemGroup>
  <Reference Include="Y4NGZInteractions">
    <HintPath>lib\Y4NGZInteractions.dll</HintPath>
    <Private>false</Private>
  </Reference>
</ItemGroup>
~~~

### 3. Authoring clips for the player rig

Open the clean-room Blender template at [templates/blender/lc-player-armature-cleanroom.blend](../templates/README.md), animate `metarig` and/or `ScavengerModelArmsOnly/metarig`, export FBX to Unity, and pack the resulting `AnimationClip` into an AssetBundle. See [Lethal Company Rig Reference](LETHAL_COMPANY_RIG_REFERENCE.md) for every verified v81 bone path.

## How priority & suspend/resume work

```mermaid
sequenceDiagram
    participant Weapon as Held Weapon (Priority: HeldItem, SuspendWhenPreempted=true)
    participant API as Y4NGZInteractions
    participant Slide as Slide / Station (Priority: StationOrMovement)

    Weapon->>API: TryStartInteraction()
    Note over API: Weapon active on player
    Slide->>API: TryStartInteraction(PreemptByPriority)
    API->>Weapon: Suspend (clean restore, handle stays valid)
    Note over API: Slide / Station active
    Slide->>API: TryStopInteraction()
    Note over API: Wait ResumeSettleSeconds (e.g. 0.35s)
    API->>Weapon: Auto-resume held weapon pose
```

## Part 2: Building from source & running the full sample

### Prerequisites

- .NET SDK 8 or newer
- Unity 2022.3.62f1+ (only needed if you want to build the example `BodyWorld` / `DedicatedLocalViewmodel` AssetBundles)
- A BepInEx 5 Lethal Company profile for in-game testing

### 1. Build and test the API

No local game installation is required — compile references come from public NuGet packages:

~~~powershell
dotnet restore Y4NGZInteractions.slnx
dotnet build Y4NGZInteractions.slnx -c Release --no-restore
dotnet test Y4NGZInteractions.slnx -c Release --no-build
~~~

### 2. Build the sample consumer

~~~powershell
dotnet build examples/SampleConsumer/Y4NGZInteractions.SampleConsumer.csproj -c Release
~~~

Copy `src/Y4NGZInteractions/bin/Release/Y4NGZInteractions.dll` and `examples/SampleConsumer/bin/Release/Y4NGZInteractions.SampleConsumer.dll` into `BepInEx/plugins/`.

- Press **F5** in-game to immediately test the code-first `PlayableOverlay` wave (zero AssetBundles needed!).
- Press **F8** to stop the active interaction.

### 3. (Optional) Build the Unity example bundles for F6 / F7 / F9

1. Open `examples/UnityProject` in Unity 2022.3.
2. Run **Y4NGZ Interactions > Build All Examples** to generate `body/example_body`, `viewmodel/example_viewmodel`, and their schema-2 manifests under `examples/GeneratedBundles`.
3. Copy `examples/GeneratedBundles` into an `ExamplePayload` folder beside `Y4NGZInteractions.SampleConsumer.dll`.
4. Test **F6** (`DedicatedLocalViewmodel`), **F7** (`BodyWorld` with `RejectIfBusy`), and **F9** (`BodyWorld` with `InterruptExisting`).

Next: [API Reference](API_REFERENCE.md) or [Authoring Guide](AUTHORING_GUIDE.md).
