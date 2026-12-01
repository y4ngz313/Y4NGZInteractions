# Documentation

Last updated: 2026-12-01

Living authoring and integration documentation for **Y4NGZInteractions**.

## For Mod Authors

- [Getting Started](GETTING_STARTED.md): 5-minute code-first `TryPlayClip` quick start, plus the Unity sample walkthrough.
- [API Reference](API_REFERENCE.md): `PlayableOverlay`, `TryPlayClip`, priorities, suspend/resume, body claims, optional `LCInteractionNetworkSync`, `BodyWorld`, `DedicatedLocalViewmodel`, parameters, and events.
- [Lethal Company Rig Reference](LETHAL_COMPANY_RIG_REFERENCE.md): verified v81 player transform hierarchy (spine, head, arms, fingers, legs, feet, IK targets, item holders).
- [Authoring Guide](AUTHORING_GUIDE.md): building AssetBundles and validating clips in Unity.
- [Manifest Reference](MANIFEST_REFERENCE.md): strict schema-2 JSON format and schema-1 migration.
- [Advanced Prop Recipe](ADVANCED_PROP_RECIPE.md): prop attachments, `localBodyCopy`, and clip packs.
- [Troubleshooting](TROUBLESHOOTING.md): stable failure codes and restoration diagnostics.
- [Templates](../templates/README.md): clean-room Blender player armature (`.blend`) and Unity Editor `.unitypackage` export script.
- [Manifest JSON Schema](../schemas/interaction-manifest.v2.schema.json): editor autocomplete for schema-2 manifests.

## Architecture & History

- [Architecture](ARCHITECTURE.md): resource leases, priority preemption, fade/blend model, and LateUpdate execution order.
- [Architecture Internals](internals/ARCHITECTURE_INTERNALS.md): low-level Unity write-defaults, camera-chain seam, and exit-blend engineering notes.
- [1.0 Migration Guide](MIGRATION_1_0.md): deliberate pre-1.0 contract changes.
