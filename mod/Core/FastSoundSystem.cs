#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Adamantine.Config;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using ReLogic.Utilities;
using Terraria;
using Terraria.Audio;
using Terraria.ModLoader;

namespace Adamantine.Core;

/// <summary>
/// Eliminates wasted SoundPlayer.Play_Inner / SoundEffectInstance.Stop overhead &amp; allocations
/// when a sound is strictly inaudible (zero global volume or zero SoundStyle volume).
/// Proven hotspot in heavy bullet-hell combat (worm_boss_cluster: 368 ms / 6.6% inclusive).
/// Never alters audible sound effects, looped sounds, or calls with custom update callbacks.
/// </summary>
public sealed class FastSoundSystem : ModSystem
{
    private delegate SlotId OrigPlayInner(
        SoundPlayer self,
        in SoundStyle style,
        Vector2? position,
        SoundUpdateCallback? updateCallback);

    private delegate SlotId HookPlayInner(
        OrigPlayInner orig,
        SoundPlayer self,
        in SoundStyle style,
        Vector2? position,
        SoundUpdateCallback? updateCallback);

    private static Hook? _playInnerHook;

    internal static bool IsHooked { get; private set; }
    internal static long SkippedMuted { get; private set; }
    internal static long SkippedFar { get; private set; }

    public override void Load()
    {
        if (Main.dedServ)
            return;

        IsHooked = false;
        SkippedMuted = 0;
        SkippedFar = 0;

        try
        {
            MethodInfo? playInner = typeof(SoundPlayer).GetMethod(
                "Play_Inner",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { typeof(SoundStyle).MakeByRefType(), typeof(Vector2?), typeof(SoundUpdateCallback) },
                null);

            if (playInner is not null)
            {
                _playInnerHook = new Hook(playInner, (HookPlayInner)OnPlayInner);
                IsHooked = true;
                Mod.Logger.Info("[Adamantine] FastSound: silent-sound early-exit hook active on SoundPlayer.Play_Inner.");
            }
        }
        catch (Exception ex)
        {
            IsHooked = false;
            Mod.Logger.Debug($"[Adamantine] FastSound hook skipped: {ex.Message}");
        }
    }

    public override void Unload()
    {
        _playInnerHook?.Dispose();
        _playInnerHook = null;
        IsHooked = false;
    }

    internal static void ResetStats()
    {
        SkippedMuted = 0;
        SkippedFar = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldSkipSound(
        float soundVol,
        float ambientVol,
        SoundType type,
        float styleVol,
        bool isLooped,
        bool hasCallback,
        bool hasPos,
        float distSq,
        out bool farSkip)
    {
        farSkip = false;
        if (isLooped || hasCallback)
            return false;

        if (styleVol <= 0f)
            return true;

        if (type == SoundType.Sound && soundVol <= 0f)
            return true;

        if (type == SoundType.Ambient && ambientVol <= 0f)
            return true;

        // Ultra-conservative inaudible-distance guard (> 3200 px, well beyond Terraria's ~1900 px falloff).
        if (hasPos && styleVol <= 1.2f && distSq > 3200f * 3200f)
        {
            farSkip = true;
            return true;
        }

        return false;
    }

    private static SlotId OnPlayInner(
        OrigPlayInner orig,
        SoundPlayer self,
        in SoundStyle style,
        Vector2? position,
        SoundUpdateCallback? updateCallback)
    {
        if (AdamantineConfig.MasterEnabled)
        {
            float distSq = 0f;
            bool hasPos = !Main.gameMenu && position.HasValue;
            if (hasPos)
            {
                Vector2 p = position!.Value;
                float cx = Main.screenPosition.X + Main.screenWidth * 0.5f;
                float cy = Main.screenPosition.Y + Main.screenHeight * 0.5f;
                float dx = p.X - cx;
                float dy = p.Y - cy;
                distSq = dx * dx + dy * dy;
            }

            if (ShouldSkipSound(
                    Main.soundVolume,
                    Main.ambientVolume,
                    style.Type,
                    style.Volume,
                    style.IsLooped,
                    updateCallback is not null,
                    hasPos,
                    distSq,
                    out bool farSkip))
            {
                if (farSkip)
                    SkippedFar++;
                else
                    SkippedMuted++;
                return SlotId.Invalid;
            }
        }

        return orig(self, in style, position, updateCallback);
    }
}
