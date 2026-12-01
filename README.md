# Y4NGZInteractions

Last updated: 2026-12-01

Y4NGZInteractions is an open-source, consumer-agnostic custom animation library for Lethal Company mods. Play custom player clips (`PlayableOverlay`), full controller overrides (`BodyWorld`), or camera-space first-person rigs (`DedicatedLocalViewmodel`) with automatic rig, camera, visor, prop, and crouch-stance restoration.

## Quick start (5 lines of C#)

Want to play an `AnimationClip` on a player without building a 6-layer `AnimatorController` or writing JSON? Use `TryPlayClip` (`PlayableOverlay` mode):

~~~csharp
using Y4NGZInteractions.InteractionAnimationApi;

var options = new PlayClipOptions
{
    Clip = myWaveClip,
    Mask = InteractionBodyMask.UpperBodyAndFirstPersonArms,
    FadeInSeconds = 0.12f,
    FadeOutSeconds = 0.15f
};

if (LCInteractionAnimationAPI.TryPlayClip(player, options, out InteractionAnimationHandle handle, out string reason))
    activeHandle = handle;
~~~

Want other players in multiplayer to see a registered animation without writing custom Netcode RPCs? Register a code-first pack once and call the optional opt-in `LCInteractionNetworkSync` helper:

~~~csharp
using Y4NGZInteractions.InteractionAnimationApi;
using Y4NGZInteractions.InteractionAnimationApi.Networking;

var pack = new RuntimeInteractionPackBuilder("my.mod.emotes", "1.0.0")
    .AddOverlayClip("wave", myWaveClip, o => o.Mask = InteractionBodyMask.UpperBodyAndFirstPersonArms)
    .Build();

LCInteractionAnimationAPI.TryRegisterRuntimePack(pack, out _);

var request = new InteractionAnimationRequest
{
    Player = localPlayer,
    PackId = "my.mod.emotes",
    InteractionId = "wave",
    Priority = InteractionAnimationPriority.AmbientGesture,
    ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority
};

LCInteractionNetworkSync.TryStartSynced(request, out InteractionAnimationHandle handle, out _);
~~~

`LCInteractionNetworkSync` is completely opt-in: if you never call it, Y4NGZInteractions sends zero network traffic and you remain free to use your own RPCs or networking library.

## Choose a presentation mode

| Presentation | Recommended for | Authoring requirement |
| --- | --- | --- |
| **PlayableOverlay** *(1.1+, recommended)* | One-shot gestures, holds, emotes, carry/grab poses, or blended upper-body overlays | Just an `AnimationClip` authored for the LC player rig — **no AnimatorController or JSON required**, preserves vanilla locomotion and coexists cleanly with other mods |
| **DedicatedLocalViewmodel** | First-person-only tools, custom rigs, or camera-space animations | Any self-contained prefab, controller, rig, and clips |
| **BodyWorld** | Complex multi-state weapon or station controllers that need custom layers, clip packs, and vanilla crouch/sprint layer integration | Schema-2 JSON manifest + AnimatorController authored for the LC player rig |

```mermaid
flowchart TD
    Start["Need a custom player animation?"] --> Q1{"Only the local first-person\ncamera should see it?"}
    Q1 -->|Yes| VM["DedicatedLocalViewmodel\n(self-contained prefab + rig)"]
    Q1 -->|No| Q2{"Need a custom multi-state\nAnimatorController state machine?"}
    Q2 -->|No — just 1+ AnimationClips| PO["PlayableOverlay (Recommended)\nTryPlayClip / RuntimeInteractionPackBuilder"]
    Q2 -->|Yes — custom layers/transitions| BW["BodyWorld\nSchema-2 JSON + Shell Controller"]
```

## Authoring templates & tooling

- **Clean-room Blender player armature:** [templates/README.md](templates/README.md) — ready-to-animate `.blend` rig matching Lethal Company's verified v81 `metarig` and `ScavengerModelArmsOnly/metarig` bone names and hierarchy, with zero extracted game meshes or textures.
- **Unity Editor validator & example builder:** [examples/UnityProject](examples/UnityProject) (exportable as a `.unitypackage` via `scripts/export-unitypackage.ps1`).
- **Manifest JSON Schema:** [schemas/interaction-manifest.v2.schema.json](schemas/interaction-manifest.v2.schema.json) — drop `"$schema"` into your manifest for VS Code / Rider autocomplete and validation.
- **XML IntelliSense docs:** `Y4NGZInteractions.xml` ships beside `Y4NGZInteractions.dll` inside the Thunderstore release archive and NuGet package.

## Documentation

- [Getting Started](docs/GETTING_STARTED.md) — 5-minute code-first tutorial + sample consumer walkthrough
- [API Reference](docs/API_REFERENCE.md) — `TryPlayClip`, `RuntimeInteractionPackBuilder`, priorities, suspend/resume, body claims, optional `LCInteractionNetworkSync`, and `BodyWorld`/`DedicatedLocalViewmodel`
- [Lethal Company Rig Reference](docs/LETHAL_COMPANY_RIG_REFERENCE.md) — verified v81 bone paths (spine, head, arms, fingers, legs, feet, IK targets, item holders)
- [Authoring Guide](docs/AUTHORING_GUIDE.md) — building AssetBundles and validating clips
- [Manifest Reference](docs/MANIFEST_REFERENCE.md) — strict schema-2 JSON fields and schema-1 migration
- [Advanced Prop Recipe](docs/ADVANCED_PROP_RECIPE.md) — prop attachments, `localBodyCopy`, and clip packs
- [Troubleshooting](docs/TROUBLESHOOTING.md) — stable failure codes and restoration diagnostics
- [Architecture](docs/ARCHITECTURE.md) — resource leases, priority preemption, execution order, and [internal deep dives](docs/internals/ARCHITECTURE_INTERNALS.md)
- [1.0 Migration Guide](docs/MIGRATION_1_0.md) — deliberate pre-1.0 contract changes

## Build and verify

A clean build uses public package sources and does not require a local game installation:

~~~powershell
dotnet restore Y4NGZInteractions.slnx
dotnet build Y4NGZInteractions.slnx -c Release --no-restore
dotnet test Y4NGZInteractions.slnx -c Release --no-build
powershell -ExecutionPolicy Bypass -File scripts/test-player-animation-api-static-regressions.ps1
powershell -ExecutionPolicy Bypass -File scripts/test-public-tree.ps1
powershell -ExecutionPolicy Bypass -File scripts/test-markdown-links.ps1
powershell -ExecutionPolicy Bypass -File release/stage-y4ngz-interactions.ps1 -SkipBuild
~~~

To pack a local NuGet package for IDE/CI consumption:

~~~powershell
dotnet pack src/Y4NGZInteractions/Y4NGZInteractions.csproj -c Release -o release/nuget
~~~

## Package contents

The Thunderstore package contains:

- `Y4NGZInteractions.dll`
- `Y4NGZInteractions.xml` (XML documentation for IDE IntelliSense)
- `icon.png`
- `README.md`
- `LICENSE`
- `CHANGELOG.md`
- `manifest.json`

Examples, templates, authoring projects, tests, and generated animation bundles remain repository-only.

## License

Code, templates, and original example assets are available under the [MIT License](LICENSE).
