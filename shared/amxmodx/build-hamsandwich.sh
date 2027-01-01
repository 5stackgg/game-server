#!/bin/bash
# Builds AMX Mod X's Ham Sandwich module with alliedmodders/amxmodx#1177, which is
# not released yet: a map change before the first bot joins leaves it with freed
# hooks, and the server crashes some time after a bot does join. Delete this and
# the patch once a 1.9 build has the fix.
set -euo pipefail

out="$1"
patch="$(cd "$(dirname "$0")" && pwd)/hamsandwich-clear-queued-hooks.patch"
src="$(mktemp -d)"
trap 'rm -rf "$src"' EXIT

# The same commit as the release in AMXMODX_URL (1.9.0-git5303).
AMXMODX_COMMIT=b88b763a63bc7165f48e326c226eb05f9db0e54a
AMTL_COMMIT=bee3fc51a95a6aab4143779316353ed64531fbf3
METAMOD_COMMIT=18a10db686702e8ae9e0fcb5b5febf8881dc9c2d
HLSDK_COMMIT=a0edb7792a96998d349325bebab8ea41ec5cb239

fetch() {
  git init -q "$src/$1"
  git -C "$src/$1" fetch -q --depth 1 "https://github.com/alliedmodders/$2" "$3"
  git -C "$src/$1" checkout -q FETCH_HEAD
}

fetch amxmodx amxmodx "$AMXMODX_COMMIT"
fetch amxmodx/public/amtl amtl "$AMTL_COMMIT"
fetch metamod metamod-hl1 "$METAMOD_COMMIT"
fetch hlsdk hlsdk "$HLSDK_COMMIT"

git -C "$src/amxmodx" apply "$patch"

mkdir -p "$(dirname "$out")"
cd "$src/amxmodx/modules/hamsandwich"
# AMX Mod X's own flags, plus the Linux names of a few Windows functions.
g++ -m32 -shared -fPIC -O2 -pipe -std=c++11 -w \
  -fno-strict-aliasing -fno-exceptions -fno-rtti \
  -fvisibility=hidden -fvisibility-inlines-hidden \
  -DNDEBUG -DHAVE_STDINT_H -DHAVE_STRING_H -DAMX_NOPROPLIST -DPAWN_CELL_SIZE=32 \
  -DAMXMODX_BUILD -D_LINUX -DPOSIX -DLINUX \
  -Dstricmp=strcasecmp -D_stricmp=strcasecmp -D_snprintf=snprintf -D_vsnprintf=vsnprintf \
  -I. -I../../public -I../../public/sdk -I../../public/amtl -I../../public/amtl/amtl \
  -I"$src/metamod/metamod" \
  -I"$src/hlsdk/common" -I"$src/hlsdk/dlls" -I"$src/hlsdk/engine" \
  -I"$src/hlsdk/game_shared" -I"$src/hlsdk/public" -I"$src/hlsdk/pm_shared" \
  ../../public/sdk/amxxmodule.cpp ../../public/memtools/MemoryUtils.cpp \
  amxx_api.cpp config_parser.cpp hook_callbacks.cpp hook_native.cpp srvcmd.cpp \
  call_funcs.cpp hook_create.cpp DataHandler.cpp pdata.cpp hook_specialbot.cpp \
  -o "$out" -static-libgcc -Wl,--no-undefined -ldl -lm
