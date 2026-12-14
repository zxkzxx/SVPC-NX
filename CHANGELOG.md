# Changelog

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
