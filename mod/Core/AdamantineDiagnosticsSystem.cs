#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Structured observability &amp; agent-friendly diagnostics (Pillar 0):
/// - `/adamantine diagnose [frames|now]` captures a deterministic multi-frame (or instant ring-buffer)
///   health snapshot including frametime percentiles, GC/alloc rate, subsystem counters, FNA batch skips,
///   FrameBudgetGovernor state, loaded modpack census, and automated conflict/configuration advisories.
/// - Writes machine-readable JSON (schemaVersion=2) to `&lt;SavePath&gt;/adamantine-diagnose.json` and logs
///   a concise 4-line summary to chat and `client.log`.
/// Zero overhead when inactive.
/// </summary>
public sealed class AdamantineDiagnosticsSystem : ModSystem
{
    internal const int SchemaVersion = 2;

    private static bool _capturing;
    private static int _targetFrames;
    private static int _capturedFrames;
    private static int _gc0Start;
    private static int _gc1Start;
    private static int _gc2Start;
    private static long _allocStart;
    private static long _fnaSkipStart;
    private static long _fnaActiveStart;
    private static long _tileVbStart;
    private static long _solidCullStart;
    private static long _wallCullStart;
    private static long _wmUpStart;
    private static long _wmSkipStart;
    private static long _spatialSkipStart;
    private static long _flameSkipStart;
    private static long _lastTs;
    private static float[]? _samples;

    internal static bool IsCapturing => _capturing;
    internal static string LastReportPath { get; private set; } = string.Empty;

    public override void Load()
    {
        ResetCapture();
    }

    public override void OnWorldUnload()
    {
        ResetCapture();
    }

    public override void Unload()
    {
        ResetCapture();
        LastReportPath = string.Empty;
    }

    private static void ResetCapture()
    {
        _capturing = false;
        _targetFrames = 0;
        _capturedFrames = 0;
        _lastTs = 0;
        _samples = null;
    }

    internal static bool StartCapture(int frames)
    {
        if (Main.dedServ || _capturing)
            return false;

        _targetFrames = Math.Clamp(frames, 60, 1800);
        _capturedFrames = 0;
        _samples = new float[_targetFrames];
        _gc0Start = GC.CollectionCount(0);
        _gc1Start = GC.CollectionCount(1);
        _gc2Start = GC.CollectionCount(2);
        _allocStart = GC.GetTotalAllocatedBytes(false);
        _fnaSkipStart = FastFnaBatchSystem.EmptyBatchSkips;
        _fnaActiveStart = FastFnaBatchSystem.ActiveMainFlushes;
        _tileVbStart = FastFnaBatchSystem.ZeroAllocVertexBufferReads;
        _solidCullStart = FastBlackSolidCullSystem.CulledTiles;
        _wallCullStart = FastAllocHooksSystem.WallCulled;
        _wmUpStart = FastLiquidSystem.WaveMaskUploads;
        _wmSkipStart = FastLiquidSystem.WaveMaskSkipped;
        _spatialSkipStart = SpatialGridSystem.DamageEmptySkips;
        _flameSkipStart = FastModCompatSystem.FargoFlameFieldSkips;
        _lastTs = Stopwatch.GetTimestamp();
        _capturing = true;

        // Also start InGameProfilerSystem if idle so user gets full Update/Draw split alongside diagnose
        if (!InGameProfilerSystem.IsActive)
            _ = InGameProfilerSystem.Start(_targetFrames);

        return true;
    }

    internal static string RunInstantSnapshot()
    {
        var snap = FrameBudgetGovernorSystem.GetSnapshot();
        return EmitReport(
            mode: "instant",
            frames: snap.SampleCount,
            avgMs: snap.AvgMs,
            p50Ms: snap.P50Ms,
            p95Ms: snap.P95Ms,
            p99Ms: snap.P99Ms,
            maxMs: snap.MaxMs,
            spikes: snap.SpikesOver20Ms,
            gc0: 0,
            gc1: 0,
            gc2: 0,
            allocKbPerFrame: 0.0,
            fnaSkips: FastFnaBatchSystem.EmptyBatchSkips,
            fnaActive: FastFnaBatchSystem.ActiveMainFlushes,
            tileVbReads: FastFnaBatchSystem.ZeroAllocVertexBufferReads,
            solidCulled: FastBlackSolidCullSystem.CulledTiles,
            wallCulled: FastAllocHooksSystem.WallCulled,
            wmUploads: FastLiquidSystem.WaveMaskUploads,
            wmSkipped: FastLiquidSystem.WaveMaskSkipped,
            spatialSkips: SpatialGridSystem.DamageEmptySkips,
            flameSkips: FastModCompatSystem.FargoFlameFieldSkips);
    }

    public override void PostDrawInterface(SpriteBatch spriteBatch)
    {
        if (Main.dedServ || !_capturing || _samples is null)
            return;

        if (Main.gameMenu || Main.gamePaused)
        {
            _lastTs = Stopwatch.GetTimestamp();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dtMs = (now - _lastTs) * 1000.0 / Stopwatch.Frequency;
        _lastTs = now;
        if (dtMs <= 0.0 || dtMs > 500.0)
            return;

        _samples[_capturedFrames++] = (float)dtMs;
        if (_capturedFrames >= _targetFrames)
        {
            FinishCapture();
        }
    }

    private static void FinishCapture()
    {
        float[] samples = _samples!;
        int n = Math.Max(1, _capturedFrames);
        int gc0 = GC.CollectionCount(0) - _gc0Start;
        int gc1 = GC.CollectionCount(1) - _gc1Start;
        int gc2 = GC.CollectionCount(2) - _gc2Start;
        long allocBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - _allocStart);
        double allocKbPerFrame = allocBytes / (1024.0 * n);

        long fnaSkips = FastFnaBatchSystem.EmptyBatchSkips - _fnaSkipStart;
        long fnaActive = FastFnaBatchSystem.ActiveMainFlushes - _fnaActiveStart;
        long tileVbReads = FastFnaBatchSystem.ZeroAllocVertexBufferReads - _tileVbStart;
        long solidCulled = FastBlackSolidCullSystem.CulledTiles - _solidCullStart;
        long wallCulled = FastAllocHooksSystem.WallCulled - _wallCullStart;
        long wmUploads = FastLiquidSystem.WaveMaskUploads - _wmUpStart;
        long wmSkipped = FastLiquidSystem.WaveMaskSkipped - _wmSkipStart;
        long spatialSkips = SpatialGridSystem.DamageEmptySkips - _spatialSkipStart;
        long flameSkips = FastModCompatSystem.FargoFlameFieldSkips - _flameSkipStart;

        ResetCapture();

        double sum = 0.0;
        int spikes = 0;
        for (int i = 0; i < n; i++)
        {
            float v = samples[i];
            sum += v;
            if (v > FrameBudgetGovernorSystem.SpikeThresholdMs)
                spikes++;
        }
        Array.Sort(samples, 0, n);
        double avgMs = sum / n;
        double p50Ms = samples[(n - 1) * 50 / 100];
        double p95Ms = samples[(n - 1) * 95 / 100];
        double p99Ms = samples[(n - 1) * 99 / 100];
        double maxMs = samples[n - 1];

        _ = EmitReport(
            mode: "capture",
            frames: n,
            avgMs: avgMs,
            p50Ms: p50Ms,
            p95Ms: p95Ms,
            p99Ms: p99Ms,
            maxMs: maxMs,
            spikes: spikes,
            gc0: gc0,
            gc1: gc1,
            gc2: gc2,
            allocKbPerFrame: allocKbPerFrame,
            fnaSkips: fnaSkips,
            fnaActive: fnaActive,
            tileVbReads: tileVbReads,
            solidCulled: solidCulled,
            wallCulled: wallCulled,
            wmUploads: wmUploads,
            wmSkipped: wmSkipped,
            spatialSkips: spatialSkips,
            flameSkips: flameSkips);
    }

    /// <summary>
    /// Pure deterministic health/conflict advisory evaluator (unit-tested in HeadlessTestSuite).
    /// </summary>
    internal static List<string> EvaluateHealthAdvisories(
        bool masterEnabled,
        bool nativeReady,
        bool parityDebugMode,
        bool lowLatencyGc,
        bool hasNotQuiteNitrate,
        bool hasLightsMod,
        int governorLevel,
        double p99Ms,
        double allocKbPerFrame)
    {
        var advisories = new List<string>();
        if (!masterEnabled)
            advisories.Add("MASTER_OFF: Adamantine is currently disabled (/adamantine on).");
        if (!nativeReady)
            advisories.Add("NATIVE_FALLBACK: Native SIMD library not loaded; running managed fallback for LightMap.Blur.");
        if (parityDebugMode)
            advisories.Add("PARITY_DEBUG_ON: ParityDebugMode halves lighting speed; disable outside debugging.");
        if (lowLatencyGc)
            advisories.Add("LOW_LATENCY_GC: SustainedLowLatency increases RAM footprint; disable on <=16GB machines.");
        if (hasNotQuiteNitrate)
            advisories.Add("CONFLICT_NQN: Not Quite Nitrate duplicates Adamantine hooks; uninstall NQN to avoid double-hook overhead.");
        if (hasLightsMod)
            advisories.Add("HEAVY_MOD_LIGHTS: 'Lights' mod adds heavy GPU/shader post-processing; disable if chasing max FPS/cool thermals.");
        if (governorLevel >= 2)
            advisories.Add("GOVERNOR_HIGH_PRESSURE: FrameBudgetGovernor is at Level 2 (heavy frame pressure detected).");
        if (p99Ms > 25.0)
            advisories.Add($"HIGH_P99_LATENCY: P99 frametime is {p99Ms:F1}ms (>25ms); run /adamantine profile to pinpoint heavy mod hooks.");
        if (allocKbPerFrame > 120.0)
            advisories.Add($"HIGH_GC_ALLOC: Allocating {allocKbPerFrame:F1} KB/frame; inspect loaded mods with dotnet-trace gc-verbose.");
        return advisories;
    }

    internal static string FormatDiagnosticJson(
        string version,
        string osDesc,
        string arch,
        string mode,
        int frames,
        double avgMs,
        double p50Ms,
        double p95Ms,
        double p99Ms,
        double maxMs,
        int spikes,
        int gc0,
        int gc1,
        int gc2,
        double allocKbPerFrame,
        double gcHeapMb,
        bool masterEnabled,
        bool nativeReady,
        string nativeStatus,
        string affinityStatus,
        int governorLevel,
        double governorEmaMs,
        long fnaSkips,
        long fnaActive,
        long tileVbReads,
        long solidCulled,
        long wallCulled,
        long wmUploads,
        long wmSkipped,
        long spatialSkips,
        long flameSkips,
        double blurAvgUs,
        int modsLoaded,
        IReadOnlyList<string> modNames,
        IReadOnlyList<string> advisories)
    {
        var inv = CultureInfo.InvariantCulture;
        double fps = avgMs > 0.001 ? 1000.0 / avgMs : 0.0;
        long wmTot = wmUploads + wmSkipped;
        double wmHitPct = wmTot > 0 ? (100.0 * wmSkipped / wmTot) : 0.0;

        var sb = new StringBuilder(2048);
        sb.Append("{\n");
        sb.Append($"  \"schemaVersion\": {SchemaVersion},\n");
        sb.Append($"  \"timestampUtc\": \"{DateTime.UtcNow.ToString("O", inv)}\",\n");
        sb.Append($"  \"version\": \"{EscapeJson(version)}\",\n");
        sb.Append($"  \"os\": \"{EscapeJson(osDesc)}\",\n");
        sb.Append($"  \"arch\": \"{EscapeJson(arch)}\",\n");
        sb.Append($"  \"mode\": \"{EscapeJson(mode)}\",\n");
        sb.Append($"  \"masterEnabled\": {(masterEnabled ? "true" : "false")},\n");
        sb.Append("  \"frametime\": {\n");
        sb.Append($"    \"frames\": {frames},\n");
        sb.Append($"    \"fps\": {fps.ToString("F2", inv)},\n");
        sb.Append($"    \"avgMs\": {avgMs.ToString("F3", inv)},\n");
        sb.Append($"    \"p50Ms\": {p50Ms.ToString("F3", inv)},\n");
        sb.Append($"    \"p95Ms\": {p95Ms.ToString("F3", inv)},\n");
        sb.Append($"    \"p99Ms\": {p99Ms.ToString("F3", inv)},\n");
        sb.Append($"    \"maxMs\": {maxMs.ToString("F3", inv)},\n");
        sb.Append($"    \"spikesOver20Ms\": {spikes}\n");
        sb.Append("  },\n");
        sb.Append("  \"gc\": {\n");
        sb.Append($"    \"gc0\": {gc0},\n");
        sb.Append($"    \"gc1\": {gc1},\n");
        sb.Append($"    \"gc2\": {gc2},\n");
        sb.Append($"    \"allocKbPerFrame\": {allocKbPerFrame.ToString("F2", inv)},\n");
        sb.Append($"    \"heapMb\": {gcHeapMb.ToString("F1", inv)}\n");
        sb.Append("  },\n");
        sb.Append("  \"subsystems\": {\n");
        sb.Append($"    \"nativeReady\": {(nativeReady ? "true" : "false")},\n");
        sb.Append($"    \"nativeStatus\": \"{EscapeJson(nativeStatus)}\",\n");
        sb.Append($"    \"affinityStatus\": \"{EscapeJson(affinityStatus)}\",\n");
        sb.Append($"    \"blurAvgUs\": {blurAvgUs.ToString("F1", inv)},\n");
        sb.Append($"    \"governorLevel\": {governorLevel},\n");
        sb.Append($"    \"governorEmaMs\": {governorEmaMs.ToString("F2", inv)},\n");
        sb.Append($"    \"fnaEmptyBatchSkips\": {fnaSkips},\n");
        sb.Append($"    \"fnaActiveMainFlushes\": {fnaActive},\n");
        sb.Append($"    \"tileBatchZeroAllocVbReads\": {tileVbReads},\n");
        sb.Append($"    \"solidCulled\": {solidCulled},\n");
        sb.Append($"    \"wallCulled\": {wallCulled},\n");
        sb.Append($"    \"waveMaskUploads\": {wmUploads},\n");
        sb.Append($"    \"waveMaskSkipped\": {wmSkipped},\n");
        sb.Append($"    \"waveMaskHitPct\": {wmHitPct.ToString("F1", inv)},\n");
        sb.Append($"    \"spatialEmptySkips\": {spatialSkips},\n");
        sb.Append($"    \"fargoFlameFieldSkips\": {flameSkips}\n");
        sb.Append("  },\n");
        sb.Append($"  \"modsLoaded\": {modsLoaded},\n");
        sb.Append("  \"mods\": [");
        for (int i = 0; i < modNames.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append('"').Append(EscapeJson(modNames[i])).Append('"');
        }
        sb.Append("],\n");
        sb.Append("  \"advisories\": [");
        for (int i = 0; i < advisories.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append('"').Append(EscapeJson(advisories[i])).Append('"');
        }
        sb.Append("]\n}\n");
        return sb.ToString();
    }

    private static string EmitReport(
        string mode,
        int frames,
        double avgMs,
        double p50Ms,
        double p95Ms,
        double p99Ms,
        double maxMs,
        int spikes,
        int gc0,
        int gc1,
        int gc2,
        double allocKbPerFrame,
        long fnaSkips,
        long fnaActive,
        long tileVbReads,
        long solidCulled,
        long wallCulled,
        long wmUploads,
        long wmSkipped,
        long spatialSkips,
        long flameSkips)
    {
        var cfg = AdamantineConfig.Instance;
        var modNames = new List<string>();
        bool hasNqn = false;
        bool hasLights = false;
        try
        {
            foreach (Mod m in ModLoader.Mods)
            {
                string n = m.Name;
                modNames.Add($"{n}@{m.Version}");
                if (n.Equals("NotQuiteNitrate", StringComparison.OrdinalIgnoreCase))
                    hasNqn = true;
                else if (n.Equals("Lights", StringComparison.OrdinalIgnoreCase))
                    hasLights = true;
            }
        }
        catch
        {
            // Ignore in headless unit tests
        }

        var advisories = EvaluateHealthAdvisories(
            masterEnabled: AdamantineConfig.MasterEnabled,
            nativeReady: NativeBridge.IsReady,
            parityDebugMode: cfg?.ParityDebugMode ?? false,
            lowLatencyGc: cfg?.EnableLowLatencyGc ?? false,
            hasNotQuiteNitrate: hasNqn,
            hasLightsMod: hasLights,
            governorLevel: FrameBudgetGovernorSystem.CurrentLevel,
            p99Ms: p99Ms,
            allocKbPerFrame: allocKbPerFrame);

        double gcHeapMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        string ver = Adamantine.Instance?.Version.ToString() ?? "unknown";
        string osDesc = OperatingSystem.IsLinux() ? "Linux"
                      : OperatingSystem.IsWindows() ? "Windows"
                      : OperatingSystem.IsMacOS() ? "macOS"
                      : RuntimeInformation.OSDescription;

        string json = FormatDiagnosticJson(
            version: ver,
            osDesc: osDesc,
            arch: RuntimeInformation.ProcessArchitecture.ToString(),
            mode: mode,
            frames: frames,
            avgMs: avgMs,
            p50Ms: p50Ms,
            p95Ms: p95Ms,
            p99Ms: p99Ms,
            maxMs: maxMs,
            spikes: spikes,
            gc0: gc0,
            gc1: gc1,
            gc2: gc2,
            allocKbPerFrame: allocKbPerFrame,
            gcHeapMb: gcHeapMb,
            masterEnabled: AdamantineConfig.MasterEnabled,
            nativeReady: NativeBridge.IsReady,
            nativeStatus: NativeBridge.LastStatus,
            affinityStatus: PCoreAffinitySystem.Status,
            governorLevel: FrameBudgetGovernorSystem.CurrentLevel,
            governorEmaMs: FrameBudgetGovernorSystem.CurrentEmaMs,
            fnaSkips: fnaSkips,
            fnaActive: fnaActive,
            tileVbReads: tileVbReads,
            solidCulled: solidCulled,
            wallCulled: wallCulled,
            wmUploads: wmUploads,
            wmSkipped: wmSkipped,
            spatialSkips: spatialSkips,
            flameSkips: flameSkips,
            blurAvgUs: FastLightSystem.AvgBlurUs,
            modsLoaded: modNames.Count,
            modNames: modNames,
            advisories: advisories);

        string outPath = string.Empty;
        try
        {
            if (!string.IsNullOrWhiteSpace(Main.SavePath))
            {
                outPath = Path.Combine(Main.SavePath, "adamantine-diagnose.json");
                File.WriteAllText(outPath, json, Encoding.UTF8);
                LastReportPath = outPath;
            }
        }
        catch (Exception ex)
        {
            Adamantine.Instance?.Logger.Warn($"[Adamantine] Could not write adamantine-diagnose.json: {ex.Message}");
        }

        double fps = avgMs > 0.001 ? 1000.0 / avgMs : 0.0;
        string l1 = $"[Adamantine Diagnose ({mode}, {frames}f)] {fps:F1} FPS | avg={avgMs:F2}ms P50={p50Ms:F2} P95={p95Ms:F2} P99={p99Ms:F2} max={maxMs:F2} spikes={spikes} | Gov=L{FrameBudgetGovernorSystem.CurrentLevel}";
        string l2 = $"[Adamantine Diagnose] GC={gc0}/{gc1}/{gc2} alloc={allocKbPerFrame:F1}KB/f heap={gcHeapMb:F0}MB | FNA(emptySkip={fnaSkips},active={fnaActive},vb0={tileVbReads}) | Blur={FastLightSystem.AvgBlurUs:F0}us | FlameSkip={flameSkips}";
        string l3 = advisories.Count == 0
            ? $"[Adamantine Diagnose] Health: OK (0 advisories, {modNames.Count} mods, {osDesc}/{RuntimeInformation.ProcessArchitecture})."
            : $"[Adamantine Diagnose] Advisories ({advisories.Count}): {string.Join(" | ", advisories)}";
        string l4 = string.IsNullOrEmpty(outPath)
            ? "[Adamantine Diagnose] JSON report ready."
            : $"[Adamantine Diagnose] Saved JSON -> {outPath}";

        Adamantine.Instance?.Logger.Info(l1);
        Adamantine.Instance?.Logger.Info(l2);
        Adamantine.Instance?.Logger.Info(l3);
        Adamantine.Instance?.Logger.Info(l4);

        if (!Main.gameMenu)
        {
            Main.NewText(l1, Color.LightCyan);
            Main.NewText(l2, Color.LightGray);
            Main.NewText(l3, advisories.Count == 0 ? Color.LightGreen : Color.Yellow);
            Main.NewText(l4, Color.LightGray);
        }

        return outPath;
    }

    private static string EscapeJson(string s)
    {
        if (string.IsNullOrEmpty(s))
            return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 32) sb.Append($"\\u{(int)ch:X4}");
                    else sb.Append(ch);
                    break;
            }
        }
        return sb.ToString();
    }
}
