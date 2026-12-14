#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -lt 4 ]; then
  echo "Usage: $0 <mono-aot-cross> <bcl-dir> <patched-game-dir> <out-obj-dir> [as-bin]"
  exit 1
fi

AOT_CROSS="$1"
BCL_DIR="$2"
GAME_DIR="$3"
OUT_DIR="$4"
AS_BIN="${5:-aarch64-none-elf-as}"

mkdir -p "$OUT_DIR/asm"
export MONO_PATH="$BCL_DIR:$GAME_DIR"

compile_one() {
  local dll="$1"
  local out_name="$2"
  echo "[AOT] $dll -> $out_name.o"
  "$AOT_CROSS" --aot=static,asmonly,full,outfile="$OUT_DIR/asm/$out_name.s" "$dll"
  "$AS_BIN" -o "$OUT_DIR/$out_name.o" "$OUT_DIR/asm/$out_name.s"
}

compile_one "$BCL_DIR/System.Private.CoreLib.dll" "System_Private_CoreLib"
compile_one "$BCL_DIR/System.Private.Xml.dll"     "System_Private_Xml"
compile_one "$GAME_DIR/MonoGame.Framework.dll"    "MonoGame_Framework"
compile_one "$GAME_DIR/Stardew Valley.dll"        "Stardew_Valley"
compile_one "$GAME_DIR/StardewValley.GameData.dll" "StardewValley_GameData"
compile_one "$GAME_DIR/xTile.dll"                 "xTile"
compile_one "$GAME_DIR/BmFont.dll"                "BmFont"

echo "Done. Object files written to: $OUT_DIR"
ls -lh "$OUT_DIR"/*.o
