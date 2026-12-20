#nullable enable
using System;
using Adamantine.Config;
using Steamworks;
using Terraria;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.Social;

namespace Adamantine.Core;

/// <summary>
/// Works around Steam RichPresence / dual-AppID ("open Terraria first") glitches on Linux
/// and Steam Family Sharing by explicitly keeping the standard Steamworks "connect"
/// (+connect_lobby &lt;id&gt;) and "status" RichPresence keys fresh while in a Steam lobby.
/// Zero per-frame cost: updates once every ~15 seconds or when lobby ID changes.
/// </summary>
public sealed class SteamPresenceSystem : ModSystem
{
    private const int RefreshIntervalTicks = 900; // ~15s at 60 TPS

    private static ulong _lastLobbyId;
    private static int _countdown;
    internal static string Status { get; private set; } = "Idle";

    public override void Load()
    {
        _lastLobbyId = 0;
        _countdown = 60;
        Status = Main.dedServ ? "Dedicated server" : "Idle";
    }

    public override void Unload()
    {
        if (!Main.dedServ && _lastLobbyId != 0)
        {
            try
            {
                SteamFriends.SetRichPresence("connect", null);
            }
            catch
            {
                // Ignore if Steam API already shut down
            }
        }
        _lastLobbyId = 0;
        _countdown = 0;
    }

    public override void OnWorldLoad()
    {
        _countdown = 0;
    }

    public override void OnWorldUnload()
    {
        if (Main.dedServ || _lastLobbyId == 0)
            return;

        try
        {
            SteamFriends.SetRichPresence("connect", null);
        }
        catch
        {
            // Ignore shutdown errors
        }
        _lastLobbyId = 0;
        Status = "Cleared on world unload";
    }

    public override void PostUpdateEverything()
    {
        if (Main.dedServ)
            return;

        var cfg = AdamantineConfig.Instance;
        if (!AdamantineConfig.MasterEnabled || (cfg is not null && !cfg.EnableSteamPresenceFix))
        {
            Status = "Disabled";
            return;
        }

        if (--_countdown > 0)
            return;

        _countdown = RefreshIntervalTicks;
        RefreshPresence();
    }

    private static void RefreshPresence()
    {
        try
        {
            if (SocialAPI.Network is null || Main.netMode == Terraria.ID.NetmodeID.SinglePlayer)
            {
                if (_lastLobbyId != 0)
                {
                    SteamFriends.SetRichPresence("connect", null);
                    _lastLobbyId = 0;
                }
                Status = "Singleplayer";
                return;
            }

            ulong lobbyId = SocialAPI.Network.GetLobbyId();
            if (lobbyId == 0)
            {
                Status = "Multiplayer (IP / no lobby)";
                return;
            }

            string connectStr = $"+connect_lobby {lobbyId}";
            bool okConnect = SteamFriends.SetRichPresence("connect", connectStr);
            string statusText = Language.GetTextValue("Social.StatusInGame");
            if (!string.IsNullOrEmpty(statusText))
            {
                _ = SteamFriends.SetRichPresence("status", statusText);
            }

            _lastLobbyId = lobbyId;
            Status = okConnect ? $"Lobby {lobbyId} synced" : $"Lobby {lobbyId} failed";
        }
        catch (Exception ex)
        {
            Status = $"Unavailable ({ex.GetType().Name})";
            _countdown = RefreshIntervalTicks * 4;
        }
    }
}
