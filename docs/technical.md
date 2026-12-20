# SyncStat: technical notes

Formerly SyncPerfProbe (`/syncperf`). The first time SyncStat loads, it copies the old settings (including the salt, so player keys still match) and samples from `~/.xlcore/pluginConfigs/SyncPerfProbe*`; the old files are left in place.

A local Dalamud dev plugin. It reads the per-pair **VRAM and triangle numbers that PlayerSync and Lightless already compute**, which are the same figures their own UIs and auto-pause use, and writes anonymised JSONL samples. `scripts/summarize.py` turns those into distributions, on-screen totals and frame time per player count, which is what you need to pick auto-pause caps and a player limit.

It also has three tools:
- a **Duplicates** tab that can pause people synced by both plugins in Lightless;
- a **Me** tab that breaks down your own VRAM and triangles by item, mod, texture and model;
- a **Compress** tab that converts uncompressed mod textures to BC7, keeping the originals.

Reading is passive. The only action on the sync plugins is the opt-in duplicate pause (off by default), which goes through Lightless's own pause message and its list of timed auto-pauses, and a PlayerSync re-apply of data it already holds. SyncStat never calls `LoadMcdf` and never touches anything else of theirs. The Compress tab is the one part that writes files: it replaces textures in Penumbra's mod folder, only when you start it or switch on its automatic mode, and then has Penumbra reload those mods and redraw. It is published only in goober's own repo (`https://raw.githubusercontent.com/fakegoober/dalamud-plugins/main/repo.json`), never the official one: reading another plugin's internals is not allowed there.

## Window

`/syncstat` opens SyncStat as a game window, built from the game's own UI nodes with [KamiToolKit](https://github.com/MidoriKami/KamiToolKit) like OC Swapper. It uses the game's frame, fonts and theme, drags and scales like any game window, and closes with Esc.

There are four tabs: **Live**, **Duplicates**, **Me** and **Compress**. The Me tab has sub-tabs By item / By mod / Textures / Models; hover the first column for file paths. **ImGui** (top right) switches to the ImGui window, which has the same content plus expandable item rows; **Game window** in its tab bar switches back. The choice is saved as `UseGameUi`.

Every node in the game window is created once, when the window is built: tables have a fixed number of rows plus a pager. After that, updates only change text, colours and visibility, twice a second. Adding or removing nodes on a live window is what crashed OC Swapper's dropdowns.

## Duplicates tab: pause people synced by both plugins

the toggle **Pause players synced by both plugins in Lightless** is off by default. up to 0.5.0 it was the other way around and paused them in PlayerSync. that setting isn't carried over.

SyncHook can do the same. while it's on there, SyncStat's toggle is greyed out, SyncStat hands over the pauses it made and says so once. it asks SyncHook over IPC: `SyncHook.HandlesDuplicates` (`bool`) and `SyncHook.TakeOverPause` (your Lightless uid, their Lightless uid, their PlayerSync uid, when it ends in UTC; true if SyncHook took it). turn it off in SyncHook and SyncStat goes on with its own setting.

with it on, SyncStat checks every 5 s.

**when it pauses.** someone is on screen in both plugins, through any pairing, and PlayerSync is showing them: visible, not paused by either of you, and with mod data applied. they've been seen like that on two checks in a row. SyncStat then sends Lightless the same message as its pause button. at most 3 people per check.

**the timer.** once Lightless shows the pause, SyncStat adds the person to Lightless's own list of timed auto-pauses with the time the 30 minutes are up. Lightless resumes them by itself then, even if SyncStat is off. it only tries once though, and that gets lost if it isn't connected. so SyncStat keeps its own list in its config, written before the pause is sent. an entry goes away only when Lightless shows the person unpaused. until then the resume is sent again, after a restart too.

**while they're paused:**
- **applied again.** Lightless puts the character back to normal when it lets go, so PlayerSync is asked to apply them again (`Pair.ReapplyCachedData(true)`), once per pause.
- **renewed.** while PlayerSync still syncs them, the time is moved on 5 min before it's up. nothing is unpaused for that.
- **given back.** if they're still around but PlayerSync stops syncing them, Lightless is resumed after 30 s, or after 2 min if PlayerSync is still loading them. they're then left alone for 30 min, so two tools can't keep pausing each other. the first 2 min after login don't count.
- **left to run out.** if they leave the area, the pause just ends.
- **your choice wins.** if you resume someone in Lightless, or with the **Resume** button, SyncStat leaves them alone until it reloads.

turning it off stops new pauses and renewals. anyone already paused is still given back early, or left to run out.

the pauses belong to a Lightless account. if your characters use different ones, each list waits until that account is connected.

a Lightless pause is stored on its server, so the other person can see it. Lightless lists these people under its timed auto-pauses. the config keeps their sync uids, no names. actions are logged as `dedupe` records (hashed keys) and in `dalamud.log` as `[dedupe]`.

## Me tab: what your character costs

Penumbra's resource tree for you and anything you own (minion, mount, pet) is read through IPC, then each file is measured. It counts the way the sync plugins count you: **modded files only**, because vanilla gear is shared game data.

**What gets measured:**
- **VRAM:** the data size of each modded `.tex` (file size minus the 80-byte header; loose textures are stored raw). Its resolution and format are read from the header.
- **Triangles, all:** every triangle in the first non-empty LOD. This is PlayerSync's count.
- **Triangles, shown:** only the submeshes whose attributes are all enabled on the live model (`Model.EnabledAttributeIndexMask`). This is Lightless's count. The difference is what mod options hide but PlayerSync still counts.
- **BC7 saves:** for uncompressed 32-bit textures (`B8G8R8A8`, `B8G8R8X8`, `A8R8G8B8`), the 75% that BC7 would save. The Compress tab does that conversion.

**What the tab shows.** Your caps from both plugins' `playerperformance.json` and your position among the synced players around you. Four views: **By item** (expand a row to see its files), **By mod**, **Textures** and **Models**.

It refreshes every 15 s while the tab is open; parsed files are cached by size and mtime. When your totals change, a `self` record is written.

## Compress tab: BC7 for uncompressed mod textures

Many mods ship their textures as uncompressed 32-bit BGRA. Saved as BC7 they take a quarter of the VRAM and disk space. The Compress tab finds those textures in Penumbra's mod folder and converts them while the game runs.

- **Scan** counts what is left. **Compress All** converts every mod that still has uncompressed textures. **Stop** ends a run at once; a texture that is not finished stays as it was. **Undo Last Run** puts the originals back.
- In chat, `/syncstat compress` does all mods and `/syncstat compress <mod folder>` one. `/syncstat undo <mod folder>` puts back every original of a mod, and `/syncstat undo all` those of all mods.
- **Compress new mods automatically** (settings window, off by default) looks a minute after the plugin loads, every ten minutes after that, and half a minute after Penumbra adds a mod. It waits while you are in a duty or a fight, and a run it started stops when one begins; the rest is done at a later look.
- A mod you put back with undo is left alone, by Compress All too, until you compress it by name.
- Only one run at a time writes to the mod folder. If the terminal tool is at work there, the plugin waits for its next look.
- After a run, Penumbra reloads the changed mods and redraws, so the new files are in use at once. The redraw can be switched off.

**Backups.** Before a texture is replaced, the original is copied to the backup folder and the copy is compared with it. A log in that folder (`manifest.jsonl`) records every change. The folder is `PenumbraTextureOriginals` next to the mod folder; **Browse** in the settings window picks another, and **Default** goes back. On Linux a path like `/home/me/Backups` can be typed, and folders are shown that way. Backups made before a change stay in the old folder, so to undo an older run, choose that folder again. Models, UI textures and textures that are already compressed are never touched, and a texture that would lose too much as BC7 (under 30 dB PSNR) stays as it is.

**With the terminal tool.** penumbra-compress does the same work from a terminal. It is a separate program that the plugin does not need. Where it is in use, the plugin takes over its settings (backup folder, quality, excluded mods), and since both keep the same folders and log, either one can undo what the other did. This also works between the plugin under Wine and the tool's Linux build.

**How it runs.** Everything happens inside the game's process, on Windows and under Wine alike; no other program is started.
- All file and encoder work is on threads of the plugin's own, below normal priority: half of the processor's threads for a run you start, a quarter for an automatic one. The game's thread only starts and stops runs, and asks Penumbra to reload one mod per frame afterwards.
- Texture data is kept outside the garbage collector's memory. As ordinary arrays, buffers of this size would set off collections that pause the whole game.
- The encoder is `ffxiv-bc7.dll`, built from penumbra-compress (`make dll`). It is loaded for a run and unloaded after it.
- A scan reads the option files of the mods to learn which textures exist, rather than walking the folders. Penumbra loads nothing else, and under Wine it is about ten times faster. Files that have not changed since the last scan are not opened again.
- An original is only replaced when its backup is checked, the new file is complete on the disk and the log has its entry. If the game dies at any point, each texture is either the original or the finished new one.

## Use

1. Get the BC7 encoder, then build:
   ```
   scripts/get-encoder.sh <unpacked ffxiv-bc7-dll>
   cd SyncStat
   dotnet build -c Release
   ```
   It is `dist/ffxiv-bc7-dll` after `make dll` in its source. Without it the plugin builds, with a warning, and cannot compress.
2. Install from `https://raw.githubusercontent.com/fakegoober/dalamud-plugins/main/repo.json` (`/xlsettings` → Experimental → Custom Plugin Repositories), or for development open `/xlsettings` → Experimental → Dev Plugin Locations and add
   `SyncStat/bin/Release/SyncStat.dll` in your checkout.
   Then enable it in `/xlplugins` → Dev Tools.
3. Run `/syncstat` to open the window. It shows binding status per plugin, live totals and the visible pairs sorted by VRAM. Names appear only in the window and are never written to disk.
4. Get the numbers:
   ```
   python3 -I scripts/summarize.py                 # all samples
   python3 -I scripts/summarize.py --since 2026-12-14
   ```

Samples are written to `~/.xlcore/pluginConfigs/SyncStat/samples/YYYY-MM-DD.jsonl`, roughly 1–5 MB per hour in crowds. The window has these settings: record on/off, interval (default 5 s), and skip in duties (on by default).

## What gets recorded

One JSON object per line, with a `t` field giving the record type:

| `t` | When | Fields |
|---|---|---|
| `session` | plugin load | `probe` version, `interval`, the tested version for each source |
| `status` | a source's binding status changes | `src`, `ver` (loaded version), `bound`, `status` (on failure this names the missing member) |
| `pair` | first sight of a pair, or when its numbers or state change | `src`, `pk`, `vis`, `paused`, `direct`, `vram`, `vramEff` (Lightless only), `tris`, `trisPre` (Lightless, before decimation), `bytes` |
| `dedupe` | the Duplicates tab acted | `act` (`pause`, `renew`, `release-playersync-lost`, `release-timer-missed`, `release-retry`, `released`, `expired`, `user-resumed`, `resume-manual`, `pause-not-applied`, `forget-unpaired`, `playersync-reapply`, `left-to-synchook`; up to 0.5.0 also `release-lightless-lost`, `release-timer-missing`, `lightless-reapply`), `pk` |
| `self` | your own totals changed (Me tab) | `vram`, `trisAll`, `trisDrawn`, `vanillaTris`, `bc7Save`, `tex`, `mdl`, `mods` |
| `tick` | every interval | `terr` (territory id), `zone` (place name), `combat`, `players` (other players in the object table), `focus` (share of frames with the game window focused; under 1 means the background fps limiter was active), `ft` (frame ms: `n`, `avg`, `p95`, `max` since the last tick), `gpu` (the game's real video memory from the D3D11 driver, i.e. DXVK: `used`, `budget`, `nonLocal` = spilled into system RAM), `all` (synced characters counted once across both plugins: `chars`, `both`, `vram`, `tris`, taking the larger value when both plugins report a character), `src.<name>` with `vis`, `applied`, `paused`, `vram`, `vramEff`, `tris` |

- **`pk`** is HMAC-SHA256(local salt, sync UID), truncated to 16 hex characters. The salt lives only in the plugin config. Names, content IDs and file paths are never stored.
- **Byte values** are bytes. **`-1`** means not known yet, i.e. data not applied.
- **Tick totals** add up visible, unpaused pairs that have applied data. Per-plugin totals double-count characters paired in both plugins; use `all` for anything on-screen. Version 0.1 ticks have no `all`, so `summarize.py` leaves their combined totals out.
- **`gpu.used`** is the game's actual allocation as DXVK reports it through `IDXGIAdapter3::QueryVideoMemoryInfo`. That covers everything, including vanilla assets and render targets, not only mods. `summarize.py` fits `used ≈ base + k × synced characters` to estimate the real per-character cost.
- **PlayerSync keeps its numbers on the pair**, so auto-paused players keep their last values. That is why pair records cover players below the caps as well as above them.
- **Lightless numbers read `-1` once a pair is paused**, because they come from the live handler. Its `playerperformance.json` → `AutoPauseHistory` still has the values for paused players.
- **What the numbers mean:**
  - PlayerSync `vram` is the summed on-disk size of the distinct modded textures.
  - Lightless `vram` is the original size. Its pause check uses this value, not `vramEff`, which is the size after its downscaling.
  - The two plugins count triangles differently: PlayerSync takes the first non-empty LOD of every modded model in the data, while Lightless takes the active triangles of the loaded models.

## Binding map: what to look for when PlayerSync or Lightless update

Run this first. It decompiles the installed DLLs, needs no game, and lists every member the probe reads:

```
scripts/check-bindings.sh
```

If something says `MISSING`, decompile that type and find the new name:
```
~/.dotnet/tools/ilspycmd -t <Type.Full.Name> <dll> | less
```
Fix the name in `SyncStat/Bindings/MareFamilySources.cs` (or `PluginLocator.cs` for Dalamud), in `scripts/check-bindings.sh` and in the table below. Then bump `TestedVersion` and rebuild. In game, a broken binding shows as orange `binding broken: field X.Y not found` in `/syncstat` and in `/xllog`. The probe then stops reading that plugin and retries every 30 s. It never throws into the game.

**Dalamud** (`~/.xlcore/dalamud/Hooks/dev/Dalamud.dll`):

| Member | Use |
|---|---|
| `Dalamud.Service<T>.Get()` with `T = Dalamud.Plugin.Internal.PluginManager` | get the plugin manager |
| `PluginManager.InstalledPlugins` → `LocalPlugin` | find the plugin by `InternalName`, check `IsLoaded`, read `EffectiveVersion` |
| `LocalPlugin.instance` (private field) | the other plugin's `IDalamudPlugin` object |

**PlayerSync**: InternalName `MareSempiterne`, `MareSempiterne.dll`, verified on **1.15.6.4**:

| Path | Notes |
|---|---|
| `MareSynchronos.Plugin._host` (IHost) → `.Services` | DI container |
| `GetService(MareSynchronos.PlayerData.Pairs.PairManager)` | singleton |
| `PairManager._allClientPairs` | `ConcurrentDictionary<UserData, Pair>`, enumerated read-only |
| `Pair.LastAppliedApproximateVRAMBytes` / `LastAppliedDataTris` / `LastAppliedDataBytes` | set by `PlayerPerformanceService` before the pause check |
| `Pair.IsVisible` / `IsPaused` / `IsDirectlyPaired` / `PlayerName` / `UserData.UID` | `UserData` is in `MareSynchronos.API.dll` |
| `Pair.Address` (nint) | game object address, only used to match characters across plugins |
| `Pair.UserPair.OtherPermissions` with `UserPermissions.Paused` | did the other person pause you |
| `Pair.ReapplyCachedData(bool forced)` | Duplicates tab only: re-apply after Lightless let go |

**Lightless**: InternalName `LightlessSync`, `LightlessSync.dll`, verified on **3.3.3.0**:

| Path | Notes |
|---|---|
| `LightlessSync.Plugin._lifecycle` (PluginLifecycle) → `._host` (IHost?) → `.Services` | `_host` is null while starting; the probe waits for it |
| `GetService(LightlessSync.PlayerData.Pairs.PairManager)` | singleton |
| `PairManager.EnumeratePairs()` (internal) | lock-free snapshot of `PairsByUid.Values` |
| `Pair.LastAppliedApproximateVRAMBytes` / `LastAppliedApproximateEffectiveVRAMBytes` / `LastAppliedDataBytes` | read through the pair's handler lease; `-1` with no handler |
| `Pair.Triangles` → `PairTriangleMetrics(long Active, long? BeforeDecimation)` | |
| `Pair.IsVisible` / `IsPaused` / `IsDirectlyPaired` / `PlayerName` / `UserData.UID` | `UserData` is in `LightlessSync.API.dll` |
| `Pair.PlayerCharacter` (nint) | game object address, only used to match characters across plugins |
| `LightlessSync.Services.Mediator.LightlessMediator.Publish<T>(T)` with `PauseMessage(UserData)` / `UnpauseMessage(UserData)` | Duplicates tab: pause and resume |
| `PlayerPerformanceConfigService.Current.AutoPausedPlayers` (`ConcurrentDictionary<string, DateTime>`) and `.Save()` | Duplicates tab: Lightless's own timers, uid to the time it resumes them |
| `LightlessSync.WebAPI.ApiController.IsConnected` / `UID` | Duplicates tab: your own account, only trusted while connected |

**Game and Dalamud libraries.** These are compile-time references, so a break shows up as a build error rather than at runtime:
- `FFXIVClientStructs`: `Framework.Instance()->WindowInactive` (focus), and `CharacterBase.Models[i]->EnabledAttributeIndexMask` / `ModelResourceHandle` (shown triangles).
- `TerraFX`: `IDXGIAdapter3.QueryVideoMemoryInfo` (GPU memory).
- Lumina: `TerritoryType.PlaceName` (zone names), `MdlFile` and `TexFile.TextureFormat` (Me tab).

**Penumbra IPC** (public API, by label): `Penumbra.GetGameObjectResourceTrees.V5`, `Penumbra.GetModDirectory`, `Penumbra.GetModList`, and for the Compress tab `Penumbra.ReloadMod.V5`, `Penumbra.RedrawAll.V5` and `Penumbra.ModAdded`.

To see what moved after an update, decompile the old and the new version of the plugin and compare them. The names above were read from the versions in `TestedVersion` on 2026-12-13.

## Layout

```
SyncStat/
  Plugin.cs                 services, /syncstat, wiring
  Configuration.cs          Enabled, IntervalSeconds, SkipInDuty, PauseDuplicatesInLightless, LightlessPauses, Salt
  Sampler.cs                Framework.Update → read sources → pair/tick records
  DuplicateGuard.cs         Duplicates tab: pause / renew / give back people synced by both
  LightlessPause.cs         one saved pause
  SelfAnalyzer.cs           Me tab: Penumbra resource tree + file headers + live attribute masks
  PenumbraIpc.cs            the Penumbra IPC calls used
  TextureCompressor.cs      Compress tab: runs, automatic looks, reload and redraw afterwards
  Textures/                 the work itself, without any use of Dalamud:
    ModLook.cs              finds uncompressed textures from the mods' option files
    ModCompressor.cs        encode, back up, swap in; the lock on the mod folder
    Originals.cs            backup folder, its log, undo; file helpers
    CompressOptions.cs      folders and limits, shared with the terminal tool
    HostPath.cs             Linux folder names under Wine, shorter forms of long paths
    TexFile.cs              .tex header and conversion to BC7
    Bc7Encoder.cs           ffxiv-bc7.dll and the threads that run it
  SampleWriter.cs           background JSONL writer (shared-read, daily files)
  GpuMemory.cs              D3D11 device → IDXGIAdapter3 → QueryVideoMemoryInfo (local / non-local)
  Bindings/Reflect.cs       field/property lookup, compiled getters, BindingException
  Bindings/PluginLocator.cs Dalamud PluginManager → plugin instance, IHost → IServiceProvider
  Bindings/SyncSource.cs    bind/rebind/fail-closed logic, PairReading
  Bindings/MareFamilySources.cs  PlayerSync + Lightless binding maps
  Ui/StatAddon.cs           game window (KamiToolKit NativeAddon): tabs Live, Duplicates, Me
  Ui/NativeTable.cs         fixed-row table with pager, made of game text nodes
  Ui/Views.cs               formatting and row builders for the game window
  Ui/CompressView.cs        Compress tab in the game window
  Ui/SettingsAddon.cs       settings window, opened by the cog
  Ui/Native.cs              labels, buttons and so on; measures whether their texts fit
  Windows/MainWindow.cs     ImGui window (same tabs)
  Windows/CompressImGui.cs  Compress tab in the ImGui window
Data/
  icon.png                  512x512 plugin icon (shipped as bin/.../images/icon.png, where Dalamud looks for dev plugins)
  icon-source.png           full-size original (1254x1254), the source for icon.png
  encoder/                  ffxiv-bc7.dll and its licence notices (not in git)
scripts/
  get-encoder.sh            copies the encoder into Data/encoder/
  check-text.sh             in the running game: does every fixed text fit its place?
  check-bindings.sh         offline check of every member above (reads and actions)
  summarize.py              distributions, cap → % paused, on-screen totals, frame time by player count
```

## Not yet

- **Players without sync.** Penumbra `GetGameObjectResourcePaths` would cover them.
- **Players actually drawn vs. present in the object table.** The character display limit means these differ.
- **A cross-check of `gpu.used` against `nvidia-smi`**, done once to confirm DXVK's numbers: `nvidia-smi --query-compute-apps=pid,process_name,used_memory --format=csv,noheader -lms 5000`.

## Credits

- Game-style window: [KamiToolKit](https://github.com/MidoriKami/KamiToolKit) (AGPL-3.0).
- Texture compression: bc7e from [bc7enc_rdo](https://github.com/richgel999/bc7enc_rdo), built by penumbra-compress. Its notices ship as `ffxiv-bc7.LICENSES.txt`.
