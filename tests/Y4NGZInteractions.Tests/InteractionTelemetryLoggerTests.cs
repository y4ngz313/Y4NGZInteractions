using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using BepInEx.Logging;
using GameNetcodeStuff;
using Xunit;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZInteractions.Tests;

public sealed class InteractionTelemetryLoggerTests : IDisposable
{
    private const string Key = "Enable Interaction Telemetry Logger";

    private readonly string directory = Path.Combine(
        Path.GetTempPath(), "Y4NGZInteractions.TelemetryLoggerTests", Guid.NewGuid().ToString("N"));
    private readonly string assetRoot;
    private readonly ManualLogSource source = new ManualLogSource("TelemetryLoggerTests");
    private readonly List<LogEventArgs> events = new List<LogEventArgs>();
    private InteractionAnimationCoordinator coordinator;

    public InteractionTelemetryLoggerTests()
    {
        assetRoot = Path.Combine(directory, "assets");
        Directory.CreateDirectory(assetRoot);
        source.LogEvent += (_, args) => events.Add(args);
    }

    public void Dispose()
    {
        coordinator?.Shutdown();
        InteractionAnimationApiRestoreDiagnostics.Shutdown();
        if (Directory.Exists(directory))
            Directory.Delete(directory, true);
    }

    [Fact]
    public void DefaultConfigWritesTheKeyOffAndPackRegistrationLogsNothing()
    {
        string path = Path.Combine(directory, "default.cfg");
        InteractionAnimationApiRestoreDiagnostics.Initialize(new ConfigFile(path, true), null);

        Assert.False(InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled);
        Assert.Contains(Key + " = false", File.ReadAllText(path));

        RegisterPack();

        Assert.Empty(events);
    }

    [Fact]
    public void EnabledConfigLogsOnePackRegisteredInfoLine()
    {
        string path = Path.Combine(directory, "enabled.cfg");
        File.WriteAllText(
            path,
            "[" + InteractionAnimationApiRestoreDiagnostics.ConfigSection + "]\n" +
            "\n" +
            Key + " = true\n" +
            "\n");
        InteractionAnimationApiRestoreDiagnostics.Initialize(new ConfigFile(path, true), null);

        Assert.True(InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled);

        RegisterPack();

        LogEventArgs logged = Assert.Single(events);
        Assert.Equal(LogLevel.Info, logged.Level);
        Assert.StartsWith(
            "[LCInteractionAnimationAPI] pack.registered:", logged.Data.ToString());
    }

    [Fact]
    public void ShutdownTurnsTheSwitchOffAgain()
    {
        string path = Path.Combine(directory, "shutdown.cfg");
        File.WriteAllText(
            path,
            "[" + InteractionAnimationApiRestoreDiagnostics.ConfigSection + "]\n" +
            "\n" +
            Key + " = true\n" +
            "\n");
        InteractionAnimationApiRestoreDiagnostics.Initialize(new ConfigFile(path, true), null);
        Assert.True(InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled);

        InteractionAnimationApiRestoreDiagnostics.Shutdown();

        Assert.False(InteractionAnimationApiRestoreDiagnostics.InteractionTelemetryLoggerEnabled);
    }

    [Fact]
    public void SyncObservedPlayerClearsDestroyedObservedPlayerCachesOnMenuReturn()
    {
        var destroyedPlayer =
            (PlayerControllerB)RuntimeHelpers.GetUninitializedObject(typeof(PlayerControllerB));
        Assert.False(ReferenceEquals(destroyedPlayer, null));

        InteractionAnimationApiRestoreDiagnostics.ObservePlayer(destroyedPlayer);
        Assert.True(ReferenceEquals(InteractionAnimationApiRestoreDiagnostics.ObservedPlayer, destroyedPlayer));

        FieldInfo renderPlayerField = typeof(InteractionAnimationApiRestoreDiagnostics)
            .GetField("renderSessionPlayer", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo ikBakePlayerField = typeof(InteractionAnimationApiRestoreDiagnostics)
            .GetField("ikBakeProbePlayer", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo customAnimField = typeof(InteractionAnimationApiRestoreDiagnostics)
            .GetField("customAnimationHasRun", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(renderPlayerField);
        Assert.NotNull(ikBakePlayerField);
        Assert.NotNull(customAnimField);
        renderPlayerField.SetValue(null, destroyedPlayer);
        ikBakePlayerField.SetValue(null, destroyedPlayer);
        customAnimField.SetValue(null, true);

        // Returning to Main Menu resolves null local player; SyncObservedPlayer must reset
        // observedPlayer and caches via ReferenceEquals rather than Unity's overloaded operator!=.
        Assert.False(InteractionAnimationApiRestoreDiagnostics.SyncObservedPlayer(null));
        Assert.True(ReferenceEquals(InteractionAnimationApiRestoreDiagnostics.ObservedPlayer, null));
        Assert.Null(renderPlayerField.GetValue(null));
        Assert.Null(ikBakePlayerField.GetValue(null));
        Assert.False((bool)customAnimField.GetValue(null)!);
    }

    private void RegisterPack()
    {
        coordinator = new InteractionAnimationCoordinator(source);
        var pack = new InteractionAnimationPackDefinition
        {
            PackId = "sample.pack",
            Version = "1.0.0",
            AssetRootPath = assetRoot,
            Interactions = new[]
            {
                new InteractionAnimationDefinition
                {
                    InteractionId = "first",
                    PresentationKind =
                        InteractionAnimationPresentationKind.DedicatedLocalViewmodel,
                    ManifestJson = """
                    {
                      "schemaVersion": 2,
                      "interactionId": "first",
                      "durationSeconds": 0,
                      "localViewmodel": {
                        "bundleFileName": "sample.bundle",
                        "prefabAssetName": "SampleRig",
                        "controllerAssetName": "SampleController",
                        "cameraAnchorPath": "Rig/CameraAnchor"
                      }
                    }
                    """
                }
            }
        };

        Assert.True(coordinator.TryRegisterInteractionPack(pack, out string reason), reason);
    }
}
