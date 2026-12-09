#!/usr/bin/env bash
# Build trophy_unlocker.prx on Ubuntu / WSL.
#
# Usage:
#   bash build-ubuntu.sh
#
# The first run downloads the OpenOrbis toolchain (about 100MB) and clones the GoldHEN Plugin SDK; subsequent builds can be incremental.

set -euo pipefail
cd "$(dirname "$0")"

echo "[1/4] Install dependencies"
sudo apt-get update -qq
sudo apt-get install -y -qq llvm lld curl git build-essential

echo "[2/4] Prepare OpenOrbis toolchain"
if [ ! -d OpenOrbis/PS4Toolchain ]; then
    # GoldHEN's official CI uses this packaged toolchain.tar.gz.
    curl -sL https://github.com/illusion0001/OpenOrbis-PS4-Toolchain/releases/latest/download/toolchain.tar.gz | tar xz -C .
fi
export OO_PS4_TOOLCHAIN="$PWD/OpenOrbis/PS4Toolchain"
echo "    OO_PS4_TOOLCHAIN=$OO_PS4_TOOLCHAIN"

echo "[3/4] Build GoldHEN Plugin SDK (requires crtprx.o and libGoldHEN_Hook.a)"
if [ ! -d SDK ]; then
    git clone --depth 1 https://github.com/GoldHEN/GoldHEN_Plugins_SDK.git SDK
fi
export GOLDHEN_SDK="$PWD/SDK"
make -C SDK PRINTF=1
echo "    GOLDHEN_SDK=$GOLDHEN_SDK"

echo "[4/4] Build plugin"
make clean
make

echo
if [ -f trophy_unlocker.prx ]; then
    ls -l trophy_unlocker.prx
    echo
    echo "Installation:"
    echo "  1) Copy trophy_unlocker.prx to /data/GoldHEN/plugins/ on the PS4."
    echo "  2) Add a line to /data/GoldHEN/plugins.ini: trophy_unlocker"
    echo "  3) Restart GoldHEN, launch a game, and press L3+R3 to open."
else
    echo "Build failed: trophy_unlocker.prx was not generated" >&2
    exit 1
fi
