# SVPC-NX

Nintendo Switch port of Stardew Valley (PC 1.6.15) with SMAPI (4.5.2) support, running on [mono-nx](https://github.com/exelix11/mono-nx) (.NET 9 Mono runtime, hybrid BCL AOT + ARM64 JIT).

No game files or SMAPI binaries are included. You need your own PC copy of Stardew Valley (Steam) with SMAPI installed.

## Status

**Tested mods**

30 mods have been tested together across Content Patcher, C#, and Harmony mods, including Stardew Valley Expanded, Immersive Farm 2 Remastered, and Automate. See [TESTED_MODS.md](TESTED_MODS.md) for the full list.

>[!NOTE]
>This is not a compatibility list or a mod count limit. It is just the set of mods I have personally tested together, and other mods may work depending on RAM and compatibility.

**Performance**

Tested on a Switch Lite (Mariko) at stock clocks (docked mode is untested).

- General gameplay: ~50 to 60 FPS.
- Cluttered farm (lots of debris and objects): ~40 to 50 FPS.
- Boot: ~1 minute.
- Load save: ~2 minutes.
- Create save: ~2 to 3 minutes.
- End-of-day save: ~2 to 2.5 minutes.

**Known issues**

- `Force 720p When Docked` sets the window to 1280x720, though the game can still see 1920x1080 as the display size (docked mode itself is untested).

**Limitations**

- Switch usable RAM is capped at ~3.1 GB (shared dynamically between Native and Managed heaps, with background music loaded on demand to save ~450 MB). Very large texture-heavy modpacks can still hit Out-of-Memory limits.
- Heavy modpacks can cause longer load times or frame drops in busy areas due to Switch hardware and runtime overhead.
- ARM64 JIT code cache is capped at 64 MB. Modpacks with a very large number of C# assemblies can run out of JIT space.
- Mods that depend on Windows/x64 native DLLs, Steam/Galaxy online multiplayer, or Harmony hooks blocked by Switch HOS memory rules cannot run (unsupported patches are skipped where possible).

## Features

- SMAPI 4.5.2 with Content Patcher, C#, and Harmony mods.
- Native ARM64 PNG decoding via `SDL2_image`.
- `Switch Settings` menu via `SVPC-NX.SwitchHelper`.

## Installation

You will need Stardew Valley 1.6.15 (Steam) with SMAPI 4.5.2 installed (SMAPI is required).

1. Download the latest release zip from [Releases](https://github.com/zxkzxx/SVPC-NX/releases) and extract it to `sdmc:/`.
2. Copy `Content/`, `smapi-internal/`, and these 17 files from your PC Stardew Valley folder into `sdmc:/switch/SVPC-NX/` (do not copy the rest of the folder):
   ```text
   BmFont.dll
   CPExtBmFont.dll
   GalaxyCSharp.dll
   Lidgren.Network.dll
   MonoGame.Framework.dll
   SkiaSharp.dll
   Stardew Valley.deps.json
   Stardew Valley.dll
   StardewModdingAPI.deps.json
   StardewModdingAPI.dll
   StardewValley.GameData.dll
   Steamworks.NET.dll
   System.Data.HashFunction.Core.dll
   System.Data.HashFunction.Interfaces.dll
   System.Data.HashFunction.xxHash.dll
   TextCopy.dll
   xTile.dll
   ```
3. Place your mods inside `sdmc:/switch/SVPC-NX/Mods/` alongside `SVPC-NX.SwitchHelper/`.

```text
sdmc:/
|-- mono/
|   |-- config.ini
|   |-- etc/
|   |   `-- icudt77l.dat
|   `-- framework_net9.0/
`-- switch/
    `-- SVPC-NX/
        |-- SVPC-NX.nro
        |-- SVPC-NX.Launcher.dll
        |-- SVPC-NX.SmapiBridge.dll
        |-- Stardew Valley.dll
        |-- StardewModdingAPI.dll
        |-- (remaining 15 base files)
        |-- Content/
        |-- Mods/
        |   `-- SVPC-NX.SwitchHelper/
        `-- smapi-internal/
```

Launch `SVPC-NX.nro` from the Homebrew Menu using Title Override (hold `R` while starting any game).

Saves and SMAPI logs are stored under `sdmc:/switch/SVPC-NX/saves/StardewValley/` (`Saves/` and `ErrorLogs/`). For runtime logs, uncomment `file_io_redirect = /mono/log.txt` in `sdmc:/mono/config.ini`.

## Switch Settings

Open `Switch Settings` from the title screen or the in-game Options tab. Settings are saved to `sdmc:/switch/SVPC-NX/Mods/SVPC-NX.SwitchHelper/config.json`.

- `On-Screen Keyboard`: use the Switch system keyboard for text fields.
- `Auto CPU Boost (Load / Save)`: boost CPU clocks while loading and saving.
- `Performance & RAM Overlay`: show FPS, RAM, and JIT memory usage.
- `Force 720p When Docked`: limit docked resolution to 720p instead of 1080p.
- `Swap A / B Buttons`: swap A and B buttons.
- `Check for Update`: download and install a newer release from GitHub.

## Updating

From `1.0.0` or later, use `Switch Settings` > `Check for Update` (or extract the new release over `sdmc:/`).

If upgrading from `0.1.0` or `0.2.0`:
1. Back up `sdmc:/switch/SVPC-NX/saves/` and `sdmc:/switch/SVPC-NX/Mods/`.
2. Extract `SVPC-NX-1.1.0.zip` to `sdmc:/`, overwriting existing files.
3. Delete `sdmc:/switch/SVPC-NX/SVPC-NX.XmlSerializers.dll`, `sdmc:/mono/lib_net9.0/`, and (if present) `sdmc:/mono/mono/` and `sdmc:/mono/mono_nx.nro`.
4. Replace `Stardew Valley.dll`, `StardewModdingAPI.dll`, and `smapi-internal/SMAPI.Toolkit.dll` with fresh copies from your PC folder and delete `sdmc:/switch/SVPC-NX/.svpc_patch_stamp.txt` if present.

## Building

You will need:
- Stardew Valley 1.6.15 (Steam) and SMAPI 4.5.2 (for assembly references)
- `.NET 9.0 SDK`
- `devkitPro` (`devkitA64`, `libnx`, `switch-sdl2`, `switch-sdl2_image`, `switch-mesa`, `switch-openal-soft`, `switch-lz4`, `switch-curl`, `switch-zlib`, `switch-tools`)
- [zxkzxx/mono-nx](https://github.com/zxkzxx/mono-nx) (`master`) built for `libnx-arm64` Release (`MONO_NX_ROOT`) and ICU for libnx (`ICU_NX_INSTALL_DIR`)
- [exelix11/mono-nx](https://github.com/exelix11/mono-nx) at commit `285b277` (for `native/shared`)
- Linux x64 or WSL (for `mono-aot-cross`)

1. Clone `exelix11/mono-nx` into `third_party/mono-nx` and apply `native/shared/dl_shim.patch`:
   ```bash
   git clone https://github.com/exelix11/mono-nx.git third_party/mono-nx
   git -C third_party/mono-nx checkout 285b277
   git -C third_party/mono-nx apply ../../native/shared/dl_shim.patch
   ```

2. AOT-compile the 8 .NET 9 Release BCL assemblies into `aot_bcl_obj/` using underscores in place of dots (`System_*.o`): `System.Collections`, `System.Collections.Concurrent`, `System.Collections.Immutable`, `System.Linq`, `System.Private.CoreLib`, `System.Private.Xml`, `System.Text.Json`, and `System.Text.RegularExpressions`.

3. Build `SvpcLauncher`, `SmapiBridge`, and `SwitchHelper`:
   ```bash
   dotnet build tools/SvpcLauncher/SVPC-NX.Launcher.csproj -c Release -p:GamePath="<stardew-valley-dir>"
   dotnet build tools/SmapiBridge/SmapiBridge.csproj -c Release -p:GamePath="<stardew-valley-dir>"
   dotnet build tools/SwitchHelper/SVPC-NX.SwitchHelper.csproj -c Release -p:GamePath="<stardew-valley-dir>"
   ```

4. Export `DEVKITPRO`, `MONO_NX_ROOT`, and `ICU_NX_INSTALL_DIR` (and `AOT_DIR` if not using `aot_bcl_obj/`), then build `SVPC-NX.nro`:
   ```bash
   cd native/interpreter
   make
   ```

Copy `SVPC-NX.nro`, `SVPC-NX.Launcher.dll`, `SVPC-NX.SmapiBridge.dll`, `SVPC-NX.SwitchHelper.dll` (with `tools/SwitchHelper/manifest.json`), `mono/config.ini`, `icudt77l.dat`, and the Release .NET 9 BCL DLLs into the SD card layout above.

## Credits & License

Built on top of [mono-nx](https://github.com/exelix11/mono-nx), [.NET Runtime](https://github.com/dotnet/runtime), and [libnx](https://github.com/switchbrew/libnx). See [CREDITS.md](CREDITS.md) for the full list of third-party libraries and licenses.

This is an unofficial port and is not affiliated with ConcernedApe, Pathoschild, or Nintendo. All trademarks, copyrights, and game assets belong to their respective owners.
