# Troubleshooting & Verified System Fixes

## 1. Noctalia `Screenshot failed: screencopy frame timed out`

- **Symptom**: Pressing `Print` (`noctalia msg screenshot-fullscreen`) shows `screencopy frame timed out` while tModLoader is fullscreen/borderless (`class=dotnet`, `xwayland=True`, `fs=2`).
- **Verified cause**: Hyprland has `render.direct_scanout = 1` and `misc.vrr = 2` in `/home/arthur/nixos-config/home/dotfiles/hyprland.lua`. Fullscreen XWayland buffers bypass the compositor during direct scanout, causing `wlr-screencopy` to time out waiting for a composited frame.
- **Live fix (immediate, no restart)**:
  ```bash
  hyprctl eval 'hl.config({ render = { direct_scanout = 0 } })'
  ```
- **Persistent fix (Home Manager / NixOS — applied in source, run rebuild to activate)**:
  In `/home/arthur/nixos-config/home/dotfiles/hyprland.lua`:
  - `direct_scanout = 0` (under `render = { ... }`) so `wlr-screencopy` never times out on fullscreen XWayland games.
  - Extended the Steam games window rule to `^(steam_app_\\d+|gamescope|dotnet)$` so borderless tModLoader gets `no_shadow`, `no_blur`, `no_anim`, `rounding = 0`, and `idle_inhibit = "focus"`.
  - Workaround without changing Hyprland: `Super+Print` (`screenshot-region` via `grim` + `slurp`).

## 2. Steam Bug: "Have to Open Terraria First for Friends to See tModLoader"

- **Verified root cause (`tModLoader.dll` IL + `terrariasteamclient.log` + `Natives.log`)**:
  1. `TerrariaSteamClient.Launch()` strips all `steam*` env vars and spawns a child process (`dotnet tModLoader.dll -terrariasteamclient <pipe>`).
  2. That child calls `Steam.SetAppId(105600)` (Terraria) → writes/deletes `steam_appid.txt` → calls `SteamAPI.Init()`.
  3. Meanwhile the main process calls `Steam.SetAppId(1281930)` (tModLoader) → calls `SteamAPI.Init()`.
  4. On Linux (`SteamLinuxRuntime_sniper`), combined with `start-tModLoader.sh` backgrounding `ScriptCaller.sh &`, `ScriptCaller.sh` reaper handling, and Steam Family Sharing (`MsgFamilyShared`), Steam's friends UI can miss the joinable lobby presence for AppID `1281930`.
  5. Additionally, vanilla `NetServerSocialModule.OnLobbyCreated` sets RichPresence `"status"` only — it never sets `"connect"` (`+connect_lobby <lobbyId>`).
- **Fixes applied & workarounds**:
  1. **Built-in mod fix (`SteamPresenceSystem.cs`)**: Every ~15s while in a Steam lobby (`SocialAPI.Network.GetLobbyId() != 0`), refreshes `SteamFriends.SetRichPresence("connect", "+connect_lobby <id>")` and `"status"`, clearing `"connect"` on world unload/mod unload. Works directly with `NetClientSocialModule`'s existing `+connect_lobby` handler. Toggle via `EnableSteamPresenceFix` in `AdamantineConfig`.
  2. **Guaranteed instant bypass (no need to open Terraria)**:
     - **Steam Chat → Right-click friend → Invite to Game** (triggers `GameLobbyJoinRequested_t` directly for `1281930`).
     - Or **Join via IP** (LAN / Tailscale / ZeroTier, port `7777`) — also bypasses Steam P2P relay hops and reduces multiplayer jitter.
  3. **Optional Steam Launch Option**: `STEAM_APPID=1281930 %command%` in tModLoader → Properties → General.
  4. Note: `start-tModLoader-FamilyShare.sh` exists in the tModLoader directory and exports `SteamClientLaunch=1` before running `start-tModLoader.sh`.

## 3. Hybrid 3-Tier CPU Contention (Intel Core Ultra 5 125U)

- **Verified topology**:
  - `cpu0–3` (2 physical P-cores, SMT): **`4.3 GHz`**
  - `cpu4–11` (8 fast E-cores): **`3.6 GHz`**
  - `cpu12–13` (2 LP-E cores): **`2.1 GHz`** (half P-core clock!)
- **Observed bug**: Before Adamantine's 3-tier `PCoreAffinitySystem`, all 11 `.NET TP Worker` threads were landing on **`psr=0`** (same physical core as the Main Thread) during `FastParallel.For` or risking scheduling on `cpu12–13` (`2.1 GHz`), stalling `CountdownEvent` barriers in `Lighting Phase #1` and `Phase #3`.
- **Fix (`mod/Core/PCoreAffinitySystem.cs`)**:
  - Pins Main Thread **exclusively** to P-cores `[0-3]`.
  - Pins sibling/worker threads (`.NET TP Worker`, `dotnet:gl0`, `dotnet:sh0`, Rayon workers) to fast E-cores `[4-11]`, excluding both P-cores (zero preemption) and LP-E cores (zero straggler stalls).
  - Verify live with `/adamantine status` → `Affinity: Main=P[0-3] Workers=E[4-11] (moved=N)`.

## 4. Frame Spikes (`Render #1: 61 ms`, `Render #3: 48 ms`, `Update: 25 ms`)

- **Verified cause**:
  - `DOTNET_GCConserveMemory=3` (aggressive heap squeezing) combined with `EnableLowLatencyGc=false` causes frequent mid-tier Gen2 compacting pauses under modpack RAM pressure (`CalamityMod` alone uses ~2.1 GB virtual/managed).
  - `VmSwap` (`zram0`) dropped from `1,011 MB → 281–378 MB` once `GCRetainVM=0` was set, so aggressive `ConserveMemory=3` was hurting P99 latency unnecessarily.
- **Fix (`scripts/configure-graphics.sh opengl`)**:
  - Tuned `DOTNET_GCConserveMemory=1` (Microsoft's mild-conservation sweet spot: keeps automatic LOH compaction & low swap without hyperactive Gen2 jitter).
  - Kept `mesa_glthread=true` and `DOTNET_GCRetainVM=0`.
  - Revert anytime via `./scripts/configure-graphics.sh vanilla`.

## 5. Network & Input Latency Findings (Verified in `tModLoader.dll`)

- **TCP / Direct IP**: `TcpSocket` already sets `TcpClient.NoDelay = true` (Nagle disabled) and this Linux host uses `bbr`. No TCP fix needed.
- **Steam P2P Co-op**: `SteamP2PWriter.QueueSend` flushes on `CoreSocialModule.OnTick` (once per frame). Maintaining steady 60 FPS directly reduces multiplayer packet delay (`16.7 ms` vs `33+ ms`).
- **Input Latency**: tModLoader's bundled SDL2 runs over `x11` (XWayland on Hyprland). Keeping frames `< 16.67 ms` with `mesa_glthread=true`, `FrameSkipMode: 2` (`Subtle`), and P-core isolation is the primary lever.
