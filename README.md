# SVPC-NX

Nintendo Switch port of Stardew Valley (PC 1.6.15) with SMAPI (4.5.2) support, running on [mono-nx](https://github.com/exelix11/mono-nx) (.NET 9 Mono runtime).

No game files, SMAPI binaries, or prebuilt `.nro` are included in this repository. Because the game assemblies are ahead-of-time compiled into the executable, you must supply your own legally owned copy of Stardew Valley and build `SVPC-NX.nro` yourself.

## Status

This is an early release (`0.1.0`) and is not fully stable yet. Expect bugs, slow initial loading with mods, and occasional frame drops. Back up your saves before using it.

What works:
- Vanilla Stardew Valley PC 1.6.15 gameplay, saves, audio, and controller input.
- SMAPI 4.5.2 with Content Patcher packs and non-Harmony C# mods.
- Native ARM64 PNG decoding via `SDL2_image`.

What does not work:
- Mods that require Harmony (`0Harmony`). Runtime IL patching is not available without ARM64 JIT.
- Heavy per-tick C# mods can cause noticeable stutters under the Mono interpreter. Overclocking CPU/RAM with `sys-clk` helps with load times and mod-heavy saves.

## Building

You will need:
- A PC copy of Stardew Valley 1.6.15 (Steam) and SMAPI 4.5.2
- `.NET 9.0 SDK`
- `devkitPro` (`devkitA64`, `libnx`, `switch-sdl2`, `switch-sdl2_image`, `switch-mesa`, `switch-openal-soft`, `switch-lz4`, `switch-tools`)
- Linux x64 or WSL (for `mono-aot-cross`)

1. Build `SmapiBridge`, `SdvLauncher`, and `SvpcPatcher`:
   ```bash
   dotnet build tools/SmapiBridge/SmapiBridge.csproj -c Release -p:GamePath="<stardew-valley-dir>"
   dotnet build tools/SdvLauncher/SdvLauncher.csproj -c Release
   dotnet build tools/SvpcPatcher/SvpcPatcher.csproj -c Release
   ```

2. Run `SvpcPatcher` to copy and patch the game and SMAPI files from your Steam folder:
   ```bash
   dotnet tools/SvpcPatcher/bin/Release/net9.0/SvpcPatcher.dll "<stardew-valley-dir>" "<output-dir>" --bridge tools/SmapiBridge/bin/Release/net9.0/SVPC-NX.SmapiBridge.dll
   ```

3. Build `mono-nx` for `libnx-arm64`, then AOT-compile `System.Private.CoreLib`, `System.Private.Xml`, `MonoGame.Framework`, `Stardew Valley`, `StardewValley.GameData`, `xTile`, and `BmFont` into `.o` files. Keep `StardewModdingAPI.dll` un-AOT.

4. Copy `native/interpreter/` into your `mono-nx/native/interpreter/` directory and build `SVPC-NX.nro`:
   ```bash
   make TARGET=SVPC-NX APP_TITLE="SVPC-NX" APP_AUTHOR="zxkzxx" APP_VERSION="0.1.0" ICON=svpc_icon.jpg
   ```

## Installation

Copy `Content/` from your Steam Stardew Valley folder into `sdmc:/switch/SVPC-NX/Content/`, then place `SVPC-NX.nro`, `mono/config.ini`, and the patched files on your SD card:

```text
sdmc:/
笏懌楳笏 mono/
笏・  笏披楳笏 config.ini
笏披楳笏 switch/
    笏披楳笏 SVPC-NX/
        笏懌楳笏 SVPC-NX.nro
        笏懌楳笏 SVPC-NX.Launcher.dll
        笏懌楳笏 SVPC-NX.SmapiBridge.dll
        笏懌楳笏 SVPC-NX.XmlSerializers.dll
        笏懌楳笏 Stardew Valley.dll
        笏懌楳笏 StardewModdingAPI.dll
        笏懌楳笏 Content/
        笏懌楳笏 Mods/
        笏披楳笏 smapi-internal/
```

Launch `SVPC-NX.nro` from the Homebrew Menu using Title Override (hold `R` while starting any game).

## Credits & License

Built on top of [mono-nx](https://github.com/exelix11/mono-nx), [.NET Runtime](https://github.com/dotnet/runtime), and [libnx](https://github.com/switchbrew/libnx). See [CREDITS.md](CREDITS.md) for the full list of third-party libraries and licenses.

This is an unofficial port and is not affiliated with ConcernedApe, Pathoschild, or Nintendo. All trademarks, copyrights, and game assets belong to their respective owners.
