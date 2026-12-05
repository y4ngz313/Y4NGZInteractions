# Sample Consumer

Last updated: 2026-12-01

This buildable BepInEx plugin demonstrates all three Y4NGZInteractions presentation modes:

- **Code-first `PlayableOverlay` + `LCInteractionNetworkSync` (F5)** — works immediately with **zero AssetBundles on disk**, using a procedural clip bound to Lethal Company's verified right-arm bones.
- **Manifest-driven `DedicatedLocalViewmodel` (F6)** and **`BodyWorld` (F7 / F9)** with custom consumer-owned networking (`SampleNetworkBridge`).

## Build

~~~powershell
dotnet build Y4NGZInteractions.SampleConsumer.csproj -c Release
~~~

Copy `Y4NGZInteractions.dll` and `Y4NGZInteractions.SampleConsumer.dll` into `BepInEx/plugins/`.

- **F5** works right away without any AssetBundles.
- To also exercise **F6 / F7 / F9**, build the example bundles in `examples/UnityProject` and place `body-world.manifest.json`, `local-viewmodel.manifest.json`, and the generated bundle directories in an `ExamplePayload` folder beside the sample DLL (or set `Example Asset Root` in config).

## Hotkeys

- **F5**: Plays the code-first `PlayableOverlay` wave on the local player and syncs it to remote clients via the optional `LCInteractionNetworkSync.TryStartSynced` helper.
- **F6**: Broadcasts the `DedicatedLocalViewmodel` example for the initiating player (local-only).
- **F7**: Broadcasts `BodyWorld` with `RejectIfBusy`.
- **F8**: Stops the last local handle (and broadcasts stop if started via `LCInteractionNetworkSync`).
- **F9**: Broadcasts `BodyWorld` with `InterruptExisting`.

The production API has no hotkeys and sends zero network traffic unless a consumer opts into `LCInteractionNetworkSync`.
