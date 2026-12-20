#nullable enable
using System;
using System.Runtime.CompilerServices;
using Adamantine.Config;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Replaces Terraria.Utils.PlotTileArea's O(N^2) List.Remove(item) + heap-allocating BFS
/// with a zero-allocation O(V) queue + generation-stamped open-addressing visited set
/// (inspired by Not Quite Nitrate's FasterBfsPlotTile).
/// Marks tiles visited on enqueue so every reachable tile invokes the delegate strictly once.
/// Used heavily by Fairy Glowsticks, Dirt Bombs, and held light items.
/// </summary>
public sealed class FastPlotTileSystem : ModSystem
{
    private const int InitialQueueCapacity = 256;
    private const int InitialTableCapacity = 512; // Power of 2

    private static long[] _queue = Array.Empty<long>();
    private static long[] _keys = Array.Empty<long>();
    private static int[] _stamps = Array.Empty<int>();
    private static int _currentStamp;
    private static int _visitedCount;
    private static int _inUse;

    internal static long PlotCalls { get; private set; }
    internal static long PlotTilesVisited { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        EnsureAllocated();
        ResetStats();
        System.Threading.Volatile.Write(ref _inUse, 0);
        On_Utils.PlotTileArea += OnPlotTileArea;
    }

    public override void OnWorldUnload()
    {
        if (Main.dedServ)
            return;

        if (System.Threading.Interlocked.CompareExchange(ref _inUse, 1, 0) == 0)
        {
            try
            {
                if (_queue.Length > InitialQueueCapacity * 16)
                    _queue = new long[InitialQueueCapacity];
                if (_keys.Length > InitialTableCapacity * 16)
                {
                    _keys = new long[InitialTableCapacity];
                    _stamps = new int[InitialTableCapacity];
                    _currentStamp = 0;
                }
            }
            finally
            {
                System.Threading.Volatile.Write(ref _inUse, 0);
            }
        }
    }

    public override void Unload()
    {
        if (Main.dedServ)
            return;

        On_Utils.PlotTileArea -= OnPlotTileArea;
        System.Threading.Volatile.Write(ref _inUse, 0);
        _queue = Array.Empty<long>();
        _keys = Array.Empty<long>();
        _stamps = Array.Empty<int>();
        _currentStamp = 0;
        _visitedCount = 0;
    }

    private static void EnsureAllocated()
    {
        if (_queue.Length == 0)
            _queue = new long[InitialQueueCapacity];
        if (_keys.Length == 0)
        {
            _keys = new long[InitialTableCapacity];
            _stamps = new int[InitialTableCapacity];
            _currentStamp = 0;
        }
    }

    internal static void ResetStats()
    {
        PlotCalls = 0;
        PlotTilesVisited = 0;
    }

    private static bool OnPlotTileArea(
        On_Utils.orig_PlotTileArea orig,
        int x,
        int y,
        Utils.TileActionAttempt plot)
    {
        if (!AdamantineConfig.FastPlotTileEnabled || plot is null || System.Threading.Volatile.Read(ref _inUse) != 0)
            return orig(x, y, plot);

        if (System.Threading.Interlocked.CompareExchange(ref _inUse, 1, 0) != 0)
            return orig(x, y, plot);

        try
        {
            return PlotTileAreaCoreUnlocked(x, y, plot, Main.maxTilesX, Main.maxTilesY);
        }
        finally
        {
            System.Threading.Volatile.Write(ref _inUse, 0);
        }
    }

    internal static bool PlotTileAreaCore(
        int startX,
        int startY,
        Utils.TileActionAttempt plot,
        int maxTilesX,
        int maxTilesY)
    {
        if (System.Threading.Interlocked.CompareExchange(ref _inUse, 1, 0) != 0)
            return false;

        try
        {
            return PlotTileAreaCoreUnlocked(startX, startY, plot, maxTilesX, maxTilesY);
        }
        finally
        {
            System.Threading.Volatile.Write(ref _inUse, 0);
        }
    }

    private static bool PlotTileAreaCoreUnlocked(
        int startX,
        int startY,
        Utils.TileActionAttempt plot,
        int maxTilesX,
        int maxTilesY)
    {
        // Matches WorldGen.InWorld(startX, startY, 0)
        if ((uint)startX >= (uint)maxTilesX || (uint)startY >= (uint)maxTilesY)
            return false;

        int maxX1 = maxTilesX - 1;
        int maxY1 = maxTilesY - 1;

        {
            EnsureAllocated();
            BeginVisitSet();
            int head = 0;
            int tail = 0;
            long startKey = Pack(startX, startY);
            TryMarkVisited(startKey);
            Enqueue(startKey, ref tail);

            int visitedThisCall = 0;
            while (head < tail)
            {
                long packed = _queue[head++];
                int px = (int)(packed >> 32);
                int py = (int)packed;

                // Matches WorldGen.InWorld(px, py, 1)
                if (px < 1 || px >= maxX1 || py < 1 || py >= maxY1)
                    continue;

                visitedThisCall++;
                if (!plot(px, py))
                    continue;

                // Exact BFS neighbor order: left, right, up, down
                long kLeft = Pack(px - 1, py);
                if (TryMarkVisited(kLeft)) Enqueue(kLeft, ref tail);

                long kRight = Pack(px + 1, py);
                if (TryMarkVisited(kRight)) Enqueue(kRight, ref tail);

                long kUp = Pack(px, py - 1);
                if (TryMarkVisited(kUp)) Enqueue(kUp, ref tail);

                long kDown = Pack(px, py + 1);
                if (TryMarkVisited(kDown)) Enqueue(kDown, ref tail);
            }

            PlotCalls++;
            PlotTilesVisited += visitedThisCall;
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Pack(int x, int y) => ((long)x << 32) | (uint)y;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BeginVisitSet()
    {
        _visitedCount = 0;
        if (++_currentStamp == int.MaxValue || _currentStamp <= 0)
        {
            Array.Clear(_stamps, 0, _stamps.Length);
            _currentStamp = 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Enqueue(long key, ref int tail)
    {
        long[] q = _queue;
        if (tail == q.Length)
        {
            Array.Resize(ref _queue, q.Length * 2);
            q = _queue;
        }
        q[tail++] = key;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashKey(long key)
    {
        ulong x = (ulong)key;
        x ^= x >> 30;
        x *= 0xbf58476d1ce4e5b9UL;
        x ^= x >> 27;
        return (int)(x ^ (x >> 31));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryMarkVisited(long key)
    {
        // Keep load factor <= 0.70 for guaranteed O(1) probing
        if (_visitedCount * 10 >= _keys.Length * 7)
            GrowTable();

        long[] keys = _keys;
        int[] stamps = _stamps;
        int mask = keys.Length - 1;
        int stamp = _currentStamp;
        int idx = HashKey(key) & mask;

        while (true)
        {
            if (stamps[idx] != stamp)
            {
                stamps[idx] = stamp;
                keys[idx] = key;
                _visitedCount++;
                return true;
            }
            if (keys[idx] == key)
                return false;
            idx = (idx + 1) & mask;
        }
    }

    private static void GrowTable()
    {
        long[] oldKeys = _keys;
        int[] oldStamps = _stamps;
        int oldStamp = _currentStamp;

        int newCap = oldKeys.Length * 2;
        long[] newKeys = new long[newCap];
        int[] newStamps = new int[newCap];
        int newMask = newCap - 1;

        for (int i = 0; i < oldKeys.Length; i++)
        {
            if (oldStamps[i] != oldStamp)
                continue;
            long k = oldKeys[i];
            int idx = HashKey(k) & newMask;
            while (newStamps[idx] == 1)
                idx = (idx + 1) & newMask;
            newStamps[idx] = 1;
            newKeys[idx] = k;
        }

        _keys = newKeys;
        _stamps = newStamps;
        _currentStamp = 1;
    }
}
