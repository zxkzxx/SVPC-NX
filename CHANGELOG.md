# Changelog

## 1.1.1

- Fixed white backgrounds on wooden fences and other transparent textures (#11)

## 1.1.0

- Replaced the fixed 62/38 heap split with a dynamic shared heap so Native and Managed memory can grow into available RAM as needed
- Loaded background music tracks on demand instead of keeping all music in RAM, freeing ~450 MB of memory
- Reduced memory spikes during heavy day-start asset reloads (such as rainy days with large modpacks)
## 1.0.2a

- Fixed startup crash (DllNotFoundException: /usr/lib/libSystem.dylib) introduced in 1.0.2 (#5)

## 1.0.2

- Fixed saving freezes and out-of-memory crashes after multiple days or mine runs (#3)
- Fixed memory leak in mod configuration menus
- Fixed SpaceCore compatibility and on-device auto-patching for Steam PC mod libraries
- Kept the performance overlay always on top of in-game menus
- Adjusted heap split to 62% Native / 38% Managed
## 1.0.1

- Fixed Day 2+ save overwrite failing with `IO_FileExists_Name` (`EEXIST`) on libnx `fsdev` (#2).
- Fixed deleting saves from the in-game Load menu on Switch.
- Adjusted heap split to 66% Native / 34% Managed and switched native memory tracking to O(1) to prevent Native OOM on heavy modpacks.
- Fixed recurring 217 ms stutter when Performance Overlay is enabled by replacing `GC.GetTotalMemory(false)` with O(1) `GC.GetGCMemoryInfo().HeapSizeBytes`.

## 1.0.0

- Switched from full game AOT to a hybrid runtime (8 AOT-compiled .NET 9 Release BCL assemblies + 64 MB ARM64 JIT pool built against `zxkzxx/mono-nx`).
- Added Harmony (`0Harmony`) mod support with fallback handling for unsupported hooks.
- Added on-device patching in `SVPC-NX.Launcher` on first launch, plus a Switch error dialog when required files are missing.
- SMAPI (`StardewModdingAPI.dll` and `smapi-internal/`) is now required; vanilla-only launch is disabled.
- Added `SVPC-NX.SwitchHelper` with the `Switch Settings` menu, on-screen keyboard, auto CPU boost during load/save, performance and RAM overlay, A/B button swap, `Force 720p When Docked`, `Exit to HOME`, and in-app updater.
- Updated `mono/config.ini` to use `/mono/framework_net9.0` and enable `force_full_application = true`.
- Removed the old PC patcher and full-AOT tools (`SvpcPatcher`, `SdvXmlGen`, `SdvXmlLib`, `SdvLauncher`, `scripts/build_aot.sh`).

Known issues:
- Docked mode is untested. `Force 720p When Docked` sets the window to 1280x720, though the game can still see 1920x1080 as the display size.
- Heavy modpacks can cause slow loading, frame drops, or hit the 64 MB JIT limit.

## 0.2.0

- Added portable `SdvXmlGen` and `SdvXmlLib` to generate `SVPC-NX.XmlSerializers.dll` locally from user game files.
- Added `scripts/build_aot.sh` to AOT-compile all 7 core assemblies in one command.
- Updated `SvpcPatcher` with `--launcher`, `--xml`, `--copy-content`, automatic `mono/config.ini` generation, and a self-copy guard.

## 0.1.0

Initial source release.

- Added `SvpcPatcher` to copy and patch Stardew Valley 1.6.15 and SMAPI 4.5.2 files for Switch.
- Added `SVPC-NX.SmapiBridge` with native `SDL2_image` PNG decoding, file hashing, and frame-pacing fixes.
- Added standalone `SVPC-NX.nro` build setup and icon.
- Verified vanilla gameplay and non-Harmony SMAPI / Content Patcher mods on Switch.

Known issues:
- Harmony mods are not supported yet.
- Initial boot and save loading are slow when many mods are installed.
- Heavy per-tick C# mods can cause frame spikes.
