#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace Adamantine.Core;

[StructLayout(LayoutKind.Sequential)]
internal struct AdmNpcBounds
{
    public float MinX;
    public float MinY;
    public float MaxX;
    public float MaxY;
    public uint NpcIndex;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AdmDustSample
{
    public float X;
    public float Y;
    public ushort DustType;
    public byte Active;
    public byte Pad;
    public uint Index;
}

/// <summary>
/// Zero-overhead unmanaged Cdecl function-pointer bridge to libadamantine.so / adamantine.dll /
/// libadamantine.dylib (macOS Universal2 arm64 + x86_64).
/// Uses NativeLibrary.GetExport + C# unmanaged function pointers so it compiles cleanly
/// both under dotnet SDK and tModLoader's built-in Roslyn compiler without source generators.
/// </summary>
internal static unsafe class NativeBridge
{
    internal const string LibName = "adamantine";
    internal const uint ExpectedAbiVersion = 1;

    internal const int AdmOk = 0;
    internal const int AdmErrNullPtr = -1;
    internal const int AdmErrInvalidDim = -2;
    internal const int AdmErrPanic = -3;

    private static IntPtr _libHandle;

    private static delegate* unmanaged[Cdecl]<uint> _fnAbiVersion;
    private static delegate* unmanaged[Cdecl]<uint, IntPtr> _fnEngineCreate;
    private static delegate* unmanaged[Cdecl]<IntPtr, void> _fnEngineDestroy;
    private static delegate* unmanaged[Cdecl]<IntPtr, Vector3*, byte*, Vector3*, int, int, uint, float, int> _fnLightBlur;
    private static delegate* unmanaged[Cdecl]<IntPtr, AdmNpcBounds*, uint, float, float, float, uint, uint, ulong*, uint, int> _fnSpatialRebuild;
    private static delegate* unmanaged[Cdecl]<AdmDustSample*, uint, float, float, float, float, ulong*, uint, byte*, int> _fnDustCullBatch;

    internal static bool IsReady => _libHandle != IntPtr.Zero && LoadedAbiVersion == ExpectedAbiVersion;
    internal static uint LoadedAbiVersion { get; private set; }
    internal static string LastStatus { get; private set; } = "Not initialized";

    internal static uint adm_abi_version() => _fnAbiVersion();
    internal static IntPtr adm_engine_create(uint workerThreads) => _fnEngineCreate(workerThreads);
    internal static void adm_engine_destroy(IntPtr state) => _fnEngineDestroy(state);

    internal static int adm_light_blur(
        IntPtr state,
        Vector3* colors,
        byte* mask,
        Vector3* decays,
        int width,
        int height,
        uint passes,
        float zeroCutoff) =>
        _fnLightBlur(state, colors, mask, decays, width, height, passes, zeroCutoff);

    internal static int adm_spatial_rebuild(
        IntPtr state,
        AdmNpcBounds* npcs,
        uint npcCount,
        float originX,
        float originY,
        float cellSize,
        uint gridW,
        uint gridH,
        ulong* outBitsets,
        uint outU64Len) =>
        _fnSpatialRebuild(state, npcs, npcCount, originX, originY, cellSize, gridW, gridH, outBitsets, outU64Len);

    internal static int adm_dust_cull_batch(
        AdmDustSample* samples,
        uint count,
        float viewMinX,
        float viewMinY,
        float viewMaxX,
        float viewMaxY,
        ulong* protectedTypesBitset,
        uint bitsetWords,
        byte* outShouldCull) =>
        _fnDustCullBatch(samples, count, viewMinX, viewMinY, viewMaxX, viewMaxY, protectedTypesBitset, bitsetWords, outShouldCull);

    internal static bool TryInit(Mod mod, out string error)
    {
        error = string.Empty;
        string fileName = OperatingSystem.IsWindows() ? "adamantine.dll"
                        : OperatingSystem.IsLinux()   ? "libadamantine.so"
                        : "libadamantine.dylib";

        string assetPath = $"Native/{fileName}";
        if (!mod.FileExists(assetPath))
        {
            error = $"Embedded native library '{assetPath}' not found inside .tmod.";
            LastStatus = error;
            return false;
        }

        try
        {
            byte[] payload;
            using (Stream src = mod.GetFileStream(assetPath))
            using (var ms = new MemoryStream())
            {
                src.CopyTo(ms);
                payload = ms.ToArray();
            }

            string hashHex = Convert.ToHexString(SHA256.HashData(payload))[..12].ToLowerInvariant();
            string outDir = Path.Combine(Main.SavePath, "AdamantineNative", mod.Version.ToString(), hashHex);
            Directory.CreateDirectory(outDir);
            string outPath = Path.Combine(outDir, fileName);

            bool needsWrite = !File.Exists(outPath);
            if (!needsWrite)
            {
                try
                {
                    needsWrite = new FileInfo(outPath).Length != payload.Length;
                }
                catch
                {
                    needsWrite = true;
                }
            }

            if (needsWrite)
            {
                string tmpPath = Path.Combine(outDir, $"{fileName}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllBytes(tmpPath, payload);
                    if (!OperatingSystem.IsWindows())
                    {
                        try
                        {
                            File.SetUnixFileMode(
                                tmpPath,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                        }
                        catch
                        {
                            // Best-effort: some filesystems do not support chmod.
                        }
                    }
                    File.Move(tmpPath, outPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(outPath))
                {
                    // Another concurrent tModLoader instance won the atomic rename race.
                }
                finally
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
                }
            }

            return TryLoadFromPath(outPath, fileName, out error);
        }
        catch (Exception ex)
        {
            error = $"Native init exception: {ex.Message}";
            LastStatus = error;
            Shutdown();
            return false;
        }
    }

    internal static bool TryLoadFromPath(string libraryPath, string displayName, out string error)
    {
        error = string.Empty;
        try
        {
            if (!NativeLibrary.TryLoad(libraryPath, out _libHandle))
            {
                error = $"NativeLibrary.TryLoad failed for '{libraryPath}' (arch={RuntimeInformation.ProcessArchitecture}).";
                LastStatus = error;
                return false;
            }

            _fnAbiVersion = (delegate* unmanaged[Cdecl]<uint>)NativeLibrary.GetExport(_libHandle, "adm_abi_version");
            _fnEngineCreate = (delegate* unmanaged[Cdecl]<uint, IntPtr>)NativeLibrary.GetExport(_libHandle, "adm_engine_create");
            _fnEngineDestroy = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(_libHandle, "adm_engine_destroy");
            _fnLightBlur = (delegate* unmanaged[Cdecl]<IntPtr, Vector3*, byte*, Vector3*, int, int, uint, float, int>)
                NativeLibrary.GetExport(_libHandle, "adm_light_blur");
            _fnSpatialRebuild = (delegate* unmanaged[Cdecl]<IntPtr, AdmNpcBounds*, uint, float, float, float, uint, uint, ulong*, uint, int>)
                NativeLibrary.GetExport(_libHandle, "adm_spatial_rebuild");
            _fnDustCullBatch = (delegate* unmanaged[Cdecl]<AdmDustSample*, uint, float, float, float, float, ulong*, uint, byte*, int>)
                NativeLibrary.GetExport(_libHandle, "adm_dust_cull_batch");

            LoadedAbiVersion = _fnAbiVersion();
            if (LoadedAbiVersion != ExpectedAbiVersion)
            {
                error = $"ABI version mismatch: native={LoadedAbiVersion}, expected={ExpectedAbiVersion}.";
                LastStatus = error;
                Shutdown();
                return false;
            }

            LastStatus = $"Loaded ({displayName}, ABI v{LoadedAbiVersion})";
            return true;
        }
        catch (Exception ex)
        {
            error = $"Native export/load error: {ex.Message}";
            LastStatus = error;
            Shutdown();
            return false;
        }
    }

    internal static void Shutdown()
    {
        LoadedAbiVersion = 0;
        _fnAbiVersion = null;
        _fnEngineCreate = null;
        _fnEngineDestroy = null;
        _fnLightBlur = null;
        _fnSpatialRebuild = null;
        _fnDustCullBatch = null;

        if (_libHandle != IntPtr.Zero)
        {
            NativeLibrary.Free(_libHandle);
            _libHandle = IntPtr.Zero;
        }
        LastStatus = "Unloaded";
    }
}
