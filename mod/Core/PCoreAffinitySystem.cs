#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Adamantine.Config;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Hybrid-CPU P-core scheduler integration for Linux, Windows, and macOS:
/// - Linux (e.g. Intel Core Ultra P-cores + E-cores + LP-E cores): pins ONLY the Terraria Main Thread
///   to P-cores and moves sibling/worker threads onto fast E-cores (excluding slow LP-E stragglers).
/// - Windows (Intel 12th+ gen hybrid): pins Main Thread to max EfficiencyClass P-cores via Win32 mask.
/// - macOS (Apple Silicon M1–M4 + Intel): elevates Main Thread to XNU QOS_CLASS_USER_INTERACTIVE
///   (P-core cluster) and drops to QOS_CLASS_USER_INITIATED when spawning background Rayon workers.
/// Works cleanly in balanced power mode with zero extra heat.
/// </summary>
public sealed class PCoreAffinitySystem : ModSystem
{
    private const int CpuSetBytes = 128; // 1024 CPUs (standard glibc cpu_set_t)
    private const int ReclaimBaseTicks = 300; // ~5s at 60 TPS
    private const int ReclaimMaxTicks = 3600; // ~60s backoff when stable

    private static readonly object AffinityLock = new();
    private static volatile bool _loaded;
    private static bool _attempted;
    private static volatile bool _pinned;
    private static int _mainTid;
    private static int _reclaimCountdown;
    private static volatile int _reclaimBackoffTicks = ReclaimBaseTicks;
    private static int _reclaimRunning;
    private static byte[]? _originalMask;
    private static byte[]? _pCoreMask;
    private static byte[]? _workerMask;
    private static byte[]? _probeMask;
    private static byte[]? _reclaimProbeMask;
    private static uint _winMainTid;
    private static nuint _winOriginalMask;
    private static bool _macHasOriginalQos;
    private static uint _macOriginalQos;
    private static int _macOriginalRelPriority;
    private static uint _macWorkerQos = QosClassUserInitiated;
    private static string _status = "Not checked";

    internal static string Status => _status;
    internal static bool IsPinned => _pinned;
    internal static long ReleasedWorkers { get; private set; }

    private static bool IsSupportedOs =>
        OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>
    /// Temporarily applies the fast worker affinity mask (or original mask on 2-tier/homogeneous CPUs)
    /// while running <paramref name="action"/> (e.g. spawning Rayon workers from the pinned Main Thread
    /// so workers never inherit the P-core-only mask).
    /// </summary>
    internal static void RunWithOriginalAffinity(Action action)
    {
        if (!_pinned)
        {
            action();
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            uint workerQos = _macWorkerQos;
            _ = pthread_set_qos_class_self_np(workerQos, 0);
            try
            {
                action();
            }
            finally
            {
                _ = pthread_set_qos_class_self_np(QosClassUserInteractive, 0);
            }
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            nuint orig = _winOriginalMask;
            if (orig == 0)
            {
                action();
                return;
            }
            IntPtr hThread = GetCurrentThread();
            nuint prev = SetThreadAffinityMask(hThread, orig);
            try
            {
                action();
            }
            finally
            {
                if (prev != 0)
                    _ = SetThreadAffinityMask(hThread, prev);
            }
            return;
        }

        byte[]? target = _workerMask ?? _originalMask;
        if (target is null || !OperatingSystem.IsLinux())
        {
            action();
            return;
        }

        byte[] currentMask = new byte[CpuSetBytes];
        bool saved = sched_getaffinity(0, CpuSetBytes, currentMask) == 0;
        if (saved)
        {
            _ = sched_setaffinity(0, CpuSetBytes, target);
        }

        try
        {
            action();
        }
        finally
        {
            if (saved)
            {
                _ = sched_setaffinity(0, CpuSetBytes, currentMask);
            }
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_getaffinity(int pid, nuint cpusetsize, byte[] mask);

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_setaffinity(int pid, nuint cpusetsize, byte[] mask);

    [DllImport("libc")]
    private static extern int gettid();

    private const uint RelationProcessorCore = 0;
    private const uint ThreadSetInformation = 0x0020;
    private const uint ThreadQueryInformation = 0x0040;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(
        uint relationshipType,
        IntPtr buffer,
        ref uint returnedLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint desiredAccess, bool inheritHandle, uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint SetThreadAffinityMask(IntPtr hThread, nuint dwThreadAffinityMask);

    // macOS XNU QoS classes (<pthread/qos.h> in libSystem.B.dylib)
    internal const uint QosClassUserInteractive = 0x21;
    internal const uint QosClassUserInitiated = 0x19;
    internal const uint QosClassDefault = 0x15;
    internal const uint QosClassUtility = 0x11;
    internal const uint QosClassBackground = 0x09;
    internal const uint QosClassUnspecified = 0x00;

    [DllImport("/usr/lib/libSystem.B.dylib")]
    private static extern IntPtr pthread_self();

    [DllImport("/usr/lib/libSystem.B.dylib")]
    private static extern int pthread_get_qos_class_np(IntPtr pthread, out uint qosClass, out int relativePriority);

    [DllImport("/usr/lib/libSystem.B.dylib")]
    private static extern int pthread_set_qos_class_self_np(uint qosClass, int relativePriority);

    public override void Load()
    {
        _loaded = true;
        _attempted = false;
        _pinned = false;
        _mainTid = 0;
        _winMainTid = 0;
        _winOriginalMask = 0;
        _macHasOriginalQos = false;
        _macOriginalQos = 0;
        _macOriginalRelPriority = 0;
        _macWorkerQos = QosClassUserInitiated;
        _reclaimCountdown = 0;
        _reclaimBackoffTicks = ReclaimBaseTicks;
        _reclaimRunning = 0;
        _originalMask = null;
        _pCoreMask = null;
        _workerMask = null;
        _probeMask = OperatingSystem.IsLinux() ? new byte[CpuSetBytes] : null;
        _reclaimProbeMask = OperatingSystem.IsLinux() ? new byte[CpuSetBytes] : null;
        ReleasedWorkers = 0;
        _status = IsSupportedOs ? "Pending main-thread tick" : "Unsupported OS (skipped)";

        // Apply immediately on the Main Thread next frame (works on title screen & right after Reload Mods)
        if (!Main.dedServ && IsSupportedOs)
        {
            Main.QueueMainThreadAction(ApplyOnMainThread);
        }
    }

    public override void OnWorldLoad()
    {
        if (!_loaded || Main.dedServ || !IsSupportedOs)
            return;

        // Re-scan immediately after world load to catch any threads spawned during world generation/loading
        _reclaimBackoffTicks = ReclaimBaseTicks;
        _reclaimCountdown = 0;
        Main.QueueMainThreadAction(ApplyOnMainThread);
    }

    public override void Unload()
    {
        _loaded = false;
        lock (AffinityLock)
        {
            if (_pinned)
            {
                try
                {
                    if (OperatingSystem.IsLinux() && _originalMask is not null)
                    {
                        if (_mainTid != 0)
                            _ = sched_setaffinity(_mainTid, CpuSetBytes, _originalMask);
                        RestoreSiblingThreads();
                    }
                    else if (OperatingSystem.IsWindows() && _winOriginalMask != 0 && _winMainTid != 0)
                    {
                        IntPtr hMain = OpenThread(ThreadSetInformation | ThreadQueryInformation, false, _winMainTid);
                        if (hMain != IntPtr.Zero)
                        {
                            try { _ = SetThreadAffinityMask(hMain, _winOriginalMask); }
                            finally { _ = CloseHandle(hMain); }
                        }
                    }
                    else if (OperatingSystem.IsMacOS() && _macHasOriginalQos)
                    {
                        var (restoreQos, restoreRel, _) = ComputeMacOsQosPlan(_macOriginalQos, _macOriginalRelPriority);
                        Main.QueueMainThreadAction(() =>
                        {
                            try { _ = pthread_set_qos_class_self_np(restoreQos, restoreRel); }
                            catch { /* ignore teardown errors */ }
                        });
                    }
                }
                catch
                {
                    // Ignore teardown errors
                }
            }
            _attempted = false;
            _pinned = false;
            _mainTid = 0;
            _winMainTid = 0;
            _winOriginalMask = 0;
            _macHasOriginalQos = false;
            _macOriginalQos = 0;
            _macOriginalRelPriority = 0;
            _macWorkerQos = QosClassUserInitiated;
            _originalMask = null;
            _pCoreMask = null;
            _workerMask = null;
            _probeMask = null;
            _reclaimProbeMask = null;
            _status = "Unloaded";
        }
    }

    internal static void SyncMasterState(bool shouldPin)
    {
        if (!_loaded || Main.dedServ || !IsSupportedOs)
            return;

        Main.QueueMainThreadAction(() => ApplySyncOnMainThread(shouldPin));
    }

    private static void ApplySyncOnMainThread(bool shouldPin)
    {
        if (!_loaded || Main.dedServ || !IsSupportedOs)
            return;

        if (!shouldPin)
        {
            if (_pinned)
            {
                _pinned = false;
                try
                {
                    if (OperatingSystem.IsLinux())
                    {
                        lock (AffinityLock)
                        {
                            if (_originalMask is not null)
                            {
                                _ = sched_setaffinity(0, CpuSetBytes, _originalMask);
                                RestoreSiblingThreads();
                            }
                        }
                    }
                    else if (OperatingSystem.IsWindows() && _winOriginalMask != 0)
                    {
                        _ = SetThreadAffinityMask(GetCurrentThread(), _winOriginalMask);
                    }
                    else if (OperatingSystem.IsMacOS() && _macHasOriginalQos)
                    {
                        var (restoreQos, restoreRel, _) = ComputeMacOsQosPlan(_macOriginalQos, _macOriginalRelPriority);
                        _ = pthread_set_qos_class_self_np(restoreQos, restoreRel);
                    }
                }
                catch
                {
                    // Ignore restore errors
                }
            }
            _attempted = true;
            _status = AdamantineConfig.MasterEnabled ? "Disabled in config" : "Paused (Adamantine OFF)";
        }
        else if (!_pinned)
        {
            _attempted = false;
            ApplyOnMainThread();
        }
    }

    private static void ApplyOnMainThread()
    {
        if (!_loaded || Main.dedServ || !IsSupportedOs)
            return;

        if (!_attempted)
        {
            _attempted = true;
            var cfg = AdamantineConfig.Instance;
            if (!AdamantineConfig.MasterEnabled || (cfg is not null && !cfg.EnableMainThreadPCorePin))
            {
                _status = AdamantineConfig.MasterEnabled ? "Disabled in config" : "Paused (Adamantine OFF)";
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                TryPinCurrentThreadToPCoresWindows();
                return;
            }

            if (OperatingSystem.IsMacOS())
            {
                TrySetMacOsMainThreadQos();
                return;
            }

            TryPinCurrentThreadToPCores();
            if (_pinned)
            {
                _reclaimBackoffTicks = ReclaimBaseTicks;
                QueueReclaimOnWorker();
                _reclaimCountdown = _reclaimBackoffTicks;
            }
            return;
        }

        if (_pinned && OperatingSystem.IsLinux())
        {
            _reclaimBackoffTicks = ReclaimBaseTicks;
            QueueReclaimOnWorker();
            _reclaimCountdown = _reclaimBackoffTicks;
        }
    }

    public override void PreUpdateEntities()
    {
        if (!_loaded || Main.dedServ || !IsSupportedOs)
            return;

        if (!_attempted)
        {
            if (!AdamantineConfig.MasterEnabled)
                return;
            ApplyOnMainThread();
            return;
        }

        if (_pinned && OperatingSystem.IsLinux() && --_reclaimCountdown <= 0)
        {
            _reclaimCountdown = _reclaimBackoffTicks;
            QueueReclaimOnWorker();
        }
    }

    private static void QueueReclaimOnWorker()
    {
        if (!_loaded || !_pinned || Interlocked.CompareExchange(ref _reclaimRunning, 1, 0) != 0)
            return;

        ThreadPool.UnsafeQueueUserWorkItem(static _ =>
        {
            try
            {
                if (_loaded && _pinned)
                {
                    int moved = ReclaimInheritedWorkerAffinities();
                    if (moved > 0)
                    {
                        _reclaimBackoffTicks = ReclaimBaseTicks;
                    }
                    else
                    {
                        int cur = _reclaimBackoffTicks;
                        _reclaimBackoffTicks = cur < 900 ? 900 : Math.Min(cur * 2, ReclaimMaxTicks);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _reclaimRunning, 0);
            }
        }, null);
    }

    /// <summary>
    /// Moves sibling threads (.NET TP workers, GL, shader, audio, background threads) off the
    /// P-cores AND off slow LP-E cores onto the fast E-core worker mask.
    /// Runs off the Main Thread with exponential backoff and span-based TID parsing.
    /// </summary>
    private static int ReclaimInheritedWorkerAffinities()
    {
        lock (AffinityLock)
        {
            if (!_loaded || !_pinned)
                return 0;

            byte[]? workerTarget = _workerMask ?? _originalMask;
            byte[]? orig = _originalMask;
            byte[]? pMask = _pCoreMask;
            byte[]? probe = _reclaimProbeMask;
            int mainTid = _mainTid;
            if (workerTarget is null || orig is null || pMask is null || probe is null || mainTid == 0)
                return 0;

            bool isolateWorkers = _workerMask is not null && !workerTarget.AsSpan().SequenceEqual(orig);
            int moved = 0;

            try
            {
                foreach (string entry in Directory.EnumerateDirectories("/proc/self/task"))
                {
                    if (!_loaded || !_pinned)
                        break;

                    int slash = entry.LastIndexOf('/');
                    ReadOnlySpan<char> tidSpan = slash >= 0 ? entry.AsSpan(slash + 1) : entry.AsSpan();
                    if (!int.TryParse(tidSpan, out int tid) || tid == mainTid)
                        continue;

                    if (sched_getaffinity(tid, CpuSetBytes, probe) != 0)
                        continue;

                    bool onPCoresOnly = probe.AsSpan().SequenceEqual(pMask);
                    bool onUnrestrictedOrig = isolateWorkers && probe.AsSpan().SequenceEqual(orig);
                    if ((onPCoresOnly || onUnrestrictedOrig) &&
                        sched_setaffinity(tid, CpuSetBytes, workerTarget) == 0)
                    {
                        ReleasedWorkers++;
                        moved++;
                    }
                }
            }
            catch
            {
                // Ignore transient thread exit races
            }

            return moved;
        }
    }

    private static void RestoreSiblingThreads()
    {
        lock (AffinityLock)
        {
            byte[]? orig = _originalMask;
            byte[]? probe = _probeMask;
            byte[]? wMask = _workerMask;
            byte[]? pMask = _pCoreMask;
            if (orig is null || probe is null || _mainTid == 0)
                return;

            try
            {
                foreach (string entry in Directory.EnumerateDirectories("/proc/self/task"))
                {
                    int slash = entry.LastIndexOf('/');
                    ReadOnlySpan<char> tidSpan = slash >= 0 ? entry.AsSpan(slash + 1) : entry.AsSpan();
                    if (!int.TryParse(tidSpan, out int tid) || tid == _mainTid)
                        continue;

                    if (sched_getaffinity(tid, CpuSetBytes, probe) != 0)
                        continue;

                    if ((wMask is not null && probe.AsSpan().SequenceEqual(wMask)) ||
                        (pMask is not null && probe.AsSpan().SequenceEqual(pMask)))
                    {
                        _ = sched_setaffinity(tid, CpuSetBytes, orig);
                    }
                }
            }
            catch
            {
                // Ignore transient thread exit races
            }
        }
    }

    private static void TryPinCurrentThreadToPCores()
    {
        try
        {
            var (pCores, workerCores) = DetectTopology();
            if (pCores.Count == 0)
            {
                _status = "Homogeneous CPU (no pin needed)";
                return;
            }

            byte[] prevMask = new byte[CpuSetBytes];
            if (sched_getaffinity(0, CpuSetBytes, prevMask) != 0)
            {
                _status = "sched_getaffinity failed";
                return;
            }

            // Restrict P-core mask to CPUs originally allowed by OS/cgroup/taskset.
            var effectivePCores = new List<int>(pCores.Count);
            byte[] newPMask = new byte[CpuSetBytes];
            foreach (int cpu in pCores)
            {
                if (cpu >= 0 && cpu < CpuSetBytes * 8 && (prevMask[cpu >> 3] & (1 << (cpu & 7))) != 0)
                {
                    newPMask[cpu >> 3] |= (byte)(1 << (cpu & 7));
                    effectivePCores.Add(cpu);
                }
            }
            if (effectivePCores.Count == 0)
            {
                _status = "No allowed P-core IDs";
                return;
            }

            // Restrict worker mask to CPUs originally allowed by OS/cgroup.
            byte[]? newWorkerMask = null;
            var effectiveWorkers = new List<int>();
            if (workerCores.Count > 0)
            {
                byte[] candidate = new byte[CpuSetBytes];
                foreach (int cpu in workerCores)
                {
                    if (cpu >= 0 && cpu < CpuSetBytes * 8 && (prevMask[cpu >> 3] & (1 << (cpu & 7))) != 0)
                    {
                        candidate[cpu >> 3] |= (byte)(1 << (cpu & 7));
                        effectiveWorkers.Add(cpu);
                    }
                }
                if (effectiveWorkers.Count > 0)
                {
                    newWorkerMask = candidate;
                }
            }

            if (sched_setaffinity(0, CpuSetBytes, newPMask) == 0)
            {
                lock (AffinityLock)
                {
                    _mainTid = gettid();
                    _originalMask ??= prevMask;
                    _pCoreMask = newPMask;
                    _workerMask = newWorkerMask;
                    _pinned = true;
                }

                string pLabel = FormatRange(effectivePCores);
                string wLabel = effectiveWorkers.Count > 0 ? FormatRange(effectiveWorkers) : "all";
                _status = $"Main=P[{pLabel}] Workers=E[{wLabel}]";
                Adamantine.Instance?.Logger.Info($"[Adamantine] {_status}");
            }
            else
            {
                _status = $"sched_setaffinity errno={Marshal.GetLastWin32Error()}";
            }
        }
        catch (Exception ex)
        {
            _status = $"Error: {ex.Message}";
        }
    }

    private static string FormatRange(List<int> cpus)
    {
        if (cpus.Count == 0)
            return string.Empty;

        cpus.Sort();
        var parts = new List<string>();
        int start = cpus[0];
        int end = cpus[0];
        for (int i = 1; i < cpus.Count; i++)
        {
            if (cpus[i] == end + 1)
            {
                end = cpus[i];
            }
            else
            {
                parts.Add(start == end ? start.ToString() : $"{start}-{end}");
                start = end = cpus[i];
            }
        }
        parts.Add(start == end ? start.ToString() : $"{start}-{end}");
        return string.Join(",", parts);
    }

    /// <summary>
    /// Detects up to 3 frequency tiers:
    /// - P-cores: within 100 MHz of global max (e.g. 4.3 GHz)
    /// - Fast E-cores (workers): distinct below P-cores, excluding LP-E straggler tier
    ///   when a 3rd lower-clock tier exists (e.g. 3.6 GHz E vs 2.1 GHz LP-E).
    /// </summary>
    private static (List<int> PCores, List<int> WorkerCores) DetectTopology()
    {
        var freqs = new List<(int Cpu, long MaxKhz)>();
        long globalMax = 0;
        long globalMin = long.MaxValue;

        for (int cpu = 0; cpu < 256; cpu++)
        {
            string path = $"/sys/devices/system/cpu/cpu{cpu}/cpufreq/cpuinfo_max_freq";
            if (!File.Exists(path))
                continue;

            try
            {
                if (long.TryParse(File.ReadAllText(path).Trim(), out long khz) && khz > 0)
                {
                    freqs.Add((cpu, khz));
                    if (khz > globalMax) globalMax = khz;
                    if (khz < globalMin) globalMin = khz;
                }
            }
            catch
            {
                // Ignore offline or unreadable CPU sysfs nodes
            }
        }

        // Only pin if CPU is genuinely hybrid (distinct frequency tiers, even when power-saver lowers cpuinfo_max_freq)
        if (freqs.Count < 4 || globalMax == 0 || (globalMax - globalMin) * 10 < globalMax)
            return (new List<int>(), new List<int>());

        long pThreshold = globalMax - Math.Max(50_000L, globalMax / 20);
        var pCores = new List<int>();
        var nonPCores = new List<(int Cpu, long MaxKhz)>();
        long nonPMax = 0;

        foreach (var entry in freqs)
        {
            if (entry.MaxKhz >= pThreshold)
                pCores.Add(entry.Cpu);
            else
            {
                nonPCores.Add(entry);
                if (entry.MaxKhz > nonPMax) nonPMax = entry.MaxKhz;
            }
        }

        // On 3-tier CPUs (e.g. Meteor Lake: 4.3/3.6/2.1 GHz balanced or 1.3/0.8/0.7 GHz power-saver),
        // detect the LP-E straggler tier by relative gap (>= 10% below fast E-cores) so power-saver
        // never sneaks LP-E cores back into the worker mask.
        var workerCores = new List<int>();
        bool hasThirdTier = nonPMax > 0 && (nonPMax - globalMin) * 10 >= nonPMax;
        long eThreshold = hasThirdTier ? nonPMax - Math.Max(25_000L, nonPMax / 20) : globalMin;
        foreach (var entry in nonPCores)
        {
            if (entry.MaxKhz >= eThreshold)
                workerCores.Add(entry.Cpu);
        }

        return (pCores, workerCores);
    }

    /// <summary>
    /// Pure helper for Windows hybrid CPU EfficiencyClass mask selection (unit-tested on all OSes).
    /// Returns 0 for homogeneous CPUs or multi-group (>64 logical CPU) systems.
    /// </summary>
    internal static ulong ComputeWindowsPCoreMask(
        ReadOnlySpan<(byte EfficiencyClass, ushort Group, ulong Mask)> cores,
        out int pCoreCount,
        out int totalCores)
    {
        pCoreCount = 0;
        totalCores = cores.Length;
        if (cores.Length < 2)
            return 0;

        byte minClass = byte.MaxValue;
        byte maxClass = 0;
        for (int i = 0; i < cores.Length; i++)
        {
            if (cores[i].Group != 0)
                return 0; // Multi-group (>64 CPUs): skip single-group affinity mask
            byte ec = cores[i].EfficiencyClass;
            if (ec < minClass) minClass = ec;
            if (ec > maxClass) maxClass = ec;
        }

        if (minClass == maxClass)
            return 0; // Homogeneous CPU

        ulong pMask = 0;
        for (int i = 0; i < cores.Length; i++)
        {
            if (cores[i].EfficiencyClass == maxClass)
            {
                pMask |= cores[i].Mask;
                pCoreCount++;
            }
        }
        return pMask;
    }

    private static void TryPinCurrentThreadToPCoresWindows()
    {
        try
        {
            uint len = 0;
            _ = GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
            if (len == 0 || len > 1024 * 1024)
            {
                _status = "Win32 topology query unavailable";
                return;
            }

            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buf, ref len))
                {
                    _status = $"Win32 topology err={Marshal.GetLastWin32Error()}";
                    return;
                }

                var cores = new List<(byte EfficiencyClass, ushort Group, ulong Mask)>();
                int offset = 0;
                int ptrSize = IntPtr.Size;
                int minEntrySize = 32 + ptrSize + 2;

                while (offset + 8 <= (int)len)
                {
                    uint rel = (uint)Marshal.ReadInt32(buf, offset);
                    uint size = (uint)Marshal.ReadInt32(buf, offset + 4);
                    if (size < 8 || offset + (int)size > (int)len)
                        break;

                    if (rel == RelationProcessorCore && (int)size >= minEntrySize)
                    {
                        byte effClass = Marshal.ReadByte(buf, offset + 9);
                        ushort groupCount = (ushort)Marshal.ReadInt16(buf, offset + 30);
                        if (groupCount >= 1)
                        {
                            ulong mask = ptrSize == 8
                                ? unchecked((ulong)Marshal.ReadInt64(buf, offset + 32))
                                : unchecked((uint)Marshal.ReadInt32(buf, offset + 32));
                            ushort group = (ushort)Marshal.ReadInt16(buf, offset + 32 + ptrSize);
                            cores.Add((effClass, group, mask));
                        }
                    }

                    offset += (int)size;
                }

                ulong pMask = ComputeWindowsPCoreMask(CollectionsMarshal.AsSpan(cores), out int pCount, out int total);
                if (pMask == 0)
                {
                    _status = "Homogeneous CPU (no pin needed)";
                    return;
                }

                nuint targetMask = unchecked((nuint)pMask);
                nuint prev = SetThreadAffinityMask(GetCurrentThread(), targetMask);
                if (prev != 0)
                {
                    _winMainTid = GetCurrentThreadId();
                    if (_winOriginalMask == 0)
                        _winOriginalMask = prev;
                    _pinned = true;
                    _status = $"Win32 Main=P({pCount}/{total} cores, mask=0x{pMask:X})";
                    Adamantine.Instance?.Logger.Info($"[Adamantine] {_status}");
                }
                else
                {
                    _status = $"SetThreadAffinityMask err={Marshal.GetLastWin32Error()}";
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch (Exception ex)
        {
            _status = $"Win32 affinity error: {ex.Message}";
        }
    }

    /// <summary>
    /// Pure helper for macOS XNU QoS restore &amp; worker class planning (unit-tested on all OSes).
    /// Avoids passing QOS_CLASS_UNSPECIFIED (0) to pthread_set_qos_class_self_np, which returns EINVAL.
    /// </summary>
    internal static (uint RestoreQos, int RestoreRel, uint WorkerQos) ComputeMacOsQosPlan(
        uint originalQos,
        int originalRel)
    {
        uint restoreQos = originalQos == QosClassUnspecified ? QosClassDefault : originalQos;
        int restoreRel = originalQos == QosClassUnspecified ? 0 : Math.Clamp(originalRel, -15, 0);
        uint workerQos = originalQos is QosClassUserInteractive or QosClassUnspecified
            ? QosClassUserInitiated
            : originalQos;
        return (restoreQos, restoreRel, workerQos);
    }

    private static string FormatMacQos(uint qos) => qos switch
    {
        QosClassUserInteractive => "USER_INTERACTIVE",
        QosClassUserInitiated => "USER_INITIATED",
        QosClassDefault => "DEFAULT",
        QosClassUtility => "UTILITY",
        QosClassBackground => "BACKGROUND",
        QosClassUnspecified => "UNSPECIFIED",
        _ => $"0x{qos:X2}",
    };

    private static void TrySetMacOsMainThreadQos()
    {
        try
        {
            uint origQos = QosClassUnspecified;
            int origRel = 0;
            bool gotOrig = pthread_get_qos_class_np(pthread_self(), out origQos, out origRel) == 0;
            int rc = pthread_set_qos_class_self_np(QosClassUserInteractive, 0);
            if (rc == 0)
            {
                lock (AffinityLock)
                {
                    if (!_macHasOriginalQos)
                    {
                        _macOriginalQos = gotOrig ? origQos : QosClassDefault;
                        _macOriginalRelPriority = gotOrig ? origRel : 0;
                        _macHasOriginalQos = true;
                    }
                    var (_, _, workerQos) = ComputeMacOsQosPlan(_macOriginalQos, _macOriginalRelPriority);
                    _macWorkerQos = workerQos;
                    _pinned = true;
                }
                _status = $"macOS Main=P-core QoS(USER_INTERACTIVE, prev={FormatMacQos(_macOriginalQos)})";
                Adamantine.Instance?.Logger.Info($"[Adamantine] {_status}");
            }
            else
            {
                _status = $"macOS pthread_set_qos_class_self_np err={rc}";
            }
        }
        catch (Exception ex)
        {
            _status = $"macOS QoS error: {ex.Message}";
        }
    }
}
