#nullable enable
using System;
using System.Runtime;
using Adamantine.Config;
using Adamantine.Core;
using Terraria.ModLoader;

namespace Adamantine;

public sealed class Adamantine : Mod
{
    public static Adamantine? Instance { get; private set; }
    private static GCLatencyMode _previousGcMode = GCLatencyMode.Interactive;
    private static bool _gcModeModified;

    public override void Load()
    {
        Instance = this;

        if (!NativeBridge.TryInit(this, out string reason))
        {
            Logger.Warn($"[Adamantine] Native acceleration disabled (fallback to vanilla C#): {reason}");
            return;
        }

        int requestedThreads = Math.Clamp(AdamantineConfig.Instance?.WorkerThreads ?? 1, 1, 8);
        if (!EngineHost.Initialize((uint)requestedThreads, out string hostError))
        {
            Logger.Warn($"[Adamantine] Failed to initialize native EngineState: {hostError}");
            NativeBridge.Shutdown();
            return;
        }

        Logger.Info(
            $"[Adamantine] Native engine ready (ABI v{NativeBridge.LoadedAbiVersion}, workers={requestedThreads}).");

        bool useLowLatencyGc = AdamantineConfig.Instance?.EnableLowLatencyGc ?? false;
        if (useLowLatencyGc && GCSettings.IsServerGC == false)
        {
            try
            {
                _previousGcMode = GCSettings.LatencyMode;
                GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
                _gcModeModified = true;
                Logger.Info($"[Adamantine] GC latency mode set to SustainedLowLatency (was {_previousGcMode}).");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Adamantine] Could not set SustainedLowLatency GC mode: {ex.Message}");
            }
        }

        if (Environment.GetEnvironmentVariable("ADAMANTINE_RUN_HEADLESS_TESTS") == "1")
        {
            int exitCode = HeadlessTestSuite.RunAll();
            EngineHost.Shutdown();
            NativeBridge.Shutdown();
            Environment.Exit(exitCode);
        }
    }

    public override void Unload()
    {
        // Strict teardown order to prevent use-after-free on tModLoader mod reload:
        // 1. Detours already unhooked by ModSystem.Unload(), and EngineHost write-locks before destroy.
        // 2. Destroy EngineState (joins and drops dedicated Rayon worker pool).
        // 3. Free native shared library handle.
        EngineHost.Shutdown();
        NativeBridge.Shutdown();
        LightMapAccess.Clear();
        AdamantineConfig.ClearInstance();
        if (_gcModeModified)
        {
            try { GCSettings.LatencyMode = _previousGcMode; } catch { /* ignore */ }
            _gcModeModified = false;
        }
        Instance = null;
    }
}
