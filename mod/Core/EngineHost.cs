#nullable enable
using System;
using System.Threading;
using Microsoft.Xna.Framework;

namespace Adamantine.Core;

/// <summary>
/// Thread-safe owner of the opaque Rust EngineState pointer.
/// Guarantees that adm_engine_destroy never races with an in-flight FFI call
/// and always runs before NativeLibrary.Free during mod unload.
/// </summary>
internal static unsafe class EngineHost
{
    private static readonly ReaderWriterLockSlim StateLock = new(LockRecursionPolicy.NoRecursion);
    private static IntPtr _engine;
    private static uint _workerThreads;

    internal static bool IsInitialized => _engine != IntPtr.Zero && NativeBridge.IsReady;
    internal static uint WorkerThreads => _workerThreads;

    internal static bool Initialize(uint workerThreads, out string error)
    {
        error = string.Empty;
        if (!NativeBridge.IsReady)
        {
            error = "NativeBridge is not ready.";
            return false;
        }

        StateLock.EnterWriteLock();
        try
        {
            if (_engine != IntPtr.Zero)
            {
                NativeBridge.adm_engine_destroy(_engine);
                _engine = IntPtr.Zero;
                _workerThreads = 0;
            }

            uint clamped = Math.Clamp(workerThreads, 1u, 8u);
            IntPtr created = IntPtr.Zero;
            PCoreAffinitySystem.RunWithOriginalAffinity(() =>
            {
                created = NativeBridge.adm_engine_create(clamped);
            });
            if (created == IntPtr.Zero)
            {
                error = "adm_engine_create returned null.";
                return false;
            }

            _engine = created;
            _workerThreads = clamped;
            return true;
        }
        finally
        {
            StateLock.ExitWriteLock();
        }
    }

    internal static void ReconfigureWorkers(uint workerThreads)
    {
        uint clamped = Math.Clamp(workerThreads, 1u, 8u);
        if (clamped == _workerThreads || !NativeBridge.IsReady)
            return;

        Initialize(clamped, out _);
    }

    internal static bool TryLightBlur(
        Vector3* colors,
        byte* mask,
        Vector3* decays,
        int width,
        int height,
        uint passes,
        float zeroCutoff,
        out int statusCode)
    {
        statusCode = NativeBridge.AdmErrNullPtr;
        if (!NativeBridge.IsReady)
            return false;

        // adm_light_blur mutates EngineState's persistent scratch buffers (&mut EngineState),
        // so it requires exclusive access via write lock to uphold Rust aliasing guarantees.
        StateLock.EnterWriteLock();
        try
        {
            if (_engine == IntPtr.Zero)
                return false;

            statusCode = NativeBridge.adm_light_blur(
                _engine,
                colors,
                mask,
                decays,
                width,
                height,
                passes,
                zeroCutoff);
            return statusCode == NativeBridge.AdmOk;
        }
        finally
        {
            StateLock.ExitWriteLock();
        }
    }

    internal static bool TrySpatialRebuild(
        AdmNpcBounds* npcs,
        uint npcCount,
        float originX,
        float originY,
        float cellSize,
        uint gridW,
        uint gridH,
        ulong* outBitsets,
        uint outU64Len,
        out int statusCode)
    {
        statusCode = NativeBridge.AdmErrNullPtr;
        if (!NativeBridge.IsReady)
            return false;

        StateLock.EnterReadLock();
        try
        {
            if (_engine == IntPtr.Zero)
                return false;

            statusCode = NativeBridge.adm_spatial_rebuild(
                _engine,
                npcs,
                npcCount,
                originX,
                originY,
                cellSize,
                gridW,
                gridH,
                outBitsets,
                outU64Len);
            return statusCode == NativeBridge.AdmOk;
        }
        finally
        {
            StateLock.ExitReadLock();
        }
    }

    internal static bool TryDustCullBatch(
        AdmDustSample* samples,
        uint count,
        float viewMinX,
        float viewMinY,
        float viewMaxX,
        float viewMaxY,
        ulong* protectedTypesBitset,
        uint bitsetWords,
        byte* outShouldCull,
        out int statusCode)
    {
        statusCode = NativeBridge.AdmErrNullPtr;
        if (!NativeBridge.IsReady)
            return false;

        StateLock.EnterReadLock();
        try
        {
            if (_engine == IntPtr.Zero)
                return false;

            statusCode = NativeBridge.adm_dust_cull_batch(
                samples,
                count,
                viewMinX,
                viewMinY,
                viewMaxX,
                viewMaxY,
                protectedTypesBitset,
                bitsetWords,
                outShouldCull);
            return statusCode == NativeBridge.AdmOk;
        }
        finally
        {
            StateLock.ExitReadLock();
        }
    }

    internal static void Shutdown()
    {
        StateLock.EnterWriteLock();
        try
        {
            if (_engine != IntPtr.Zero)
            {
                NativeBridge.adm_engine_destroy(_engine);
                _engine = IntPtr.Zero;
                _workerThreads = 0;
            }
            _workerThreads = 0;
        }
        finally
        {
            StateLock.ExitWriteLock();
        }
    }
}
