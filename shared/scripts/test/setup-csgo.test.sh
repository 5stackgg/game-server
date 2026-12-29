#!/bin/bash
# Tests for the addons setup-csgo.sh puts in a CS:GO server.
# Run: bash shared/scripts/test/setup-csgo.test.sh

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "${SCRIPT_DIR}/../../.." && pwd)"

failures=0

fail() {
  echo "  FAIL: $1" >&2
  failures=$((failures + 1))
}

workdir="$(mktemp -d)"
trap 'rm -rf "$workdir"' EXIT

# The script reads its addons from fixed paths under /opt; the copy reads them
# from the sandbox instead.
sed "s#/opt/#${workdir}/opt/#g" "$REPO_DIR/shared/scripts/setup-csgo.sh" > "$workdir/setup-csgo.sh"
cp "$REPO_DIR/shared/scripts/util.sh" "$REPO_DIR/shared/scripts/game.sh" "$workdir/"

mkdir -p \
  "$workdir/base/csgo/cfg" \
  "$workdir/base/bin/linuxsteamrt64" \
  "$workdir/instance" \
  "$workdir/opt/csgo-sourcemod/cfg/sourcemod" \
  "$workdir/opt/csgo-sourcemod/addons/sourcemod/configs" \
  "$workdir/opt/csgo-metamod/addons/metamod/bin/linux64" \
  "$workdir/opt/csgo-no-lobby-reservation/addons/sourcemod/plugins" \
  "$workdir/opt/custom-plugins/addons" \
  "$workdir/opt/server-cfg"

echo "appID=730" > "$workdir/base/csgo/steam.inf"
echo "stock" > "$workdir/opt/csgo-sourcemod/addons/sourcemod/configs/admins_simple.ini"
echo "stock" > "$workdir/opt/csgo-sourcemod/addons/sourcemod/configs/core.cfg"
mkdir -p "$workdir/opt/csgo-sourcemod/addons/sourcemod/plugins" "$workdir/opt/access-sourcemod" "$workdir/opt/community-sourcemod"
echo "stock" > "$workdir/opt/csgo-sourcemod/addons/sourcemod/plugins/basebans.smx"
echo "access" > "$workdir/opt/access-sourcemod/fivestack_access.smx"
mkdir -p "$workdir/opt/teams-sourcemod"
echo "teams" > "$workdir/opt/teams-sourcemod/fivestack_teams.smx"
echo "community" > "$workdir/opt/community-sourcemod/fivestack_community.smx"
touch \
  "$workdir/opt/csgo-metamod/addons/metamod.vdf" \
  "$workdir/opt/csgo-metamod/addons/metamod_x64.vdf" \
  "$workdir/opt/csgo-metamod/addons/metamod/bin/server.so" \
  "$workdir/opt/csgo-metamod/addons/metamod/bin/linux64/server.so" \
  "$workdir/opt/custom-plugins/addons/metamod_x64.vdf" \
  "$workdir/opt/server-cfg/mg_public.txt" \
  "$workdir/opt/server-cfg/public.server.cfg" \
  "$workdir/opt/server-cfg/ranked.server.cfg"

# The node's store: one SourceMod plugin the mode asked for, one it did not,
# a CS2 plugin, and a hand-placed SourceMod file with no index entry.
node="$workdir/opt/node-plugins"
mkdir -p \
  "$node/.5stack-plugins" \
  "$node/addons/sourcemod/plugins" \
  "$node/addons/sourcemod/translations" \
  "$node/addons/sourcemod/configs/wanted/spawns" \
  "$node/addons/sourcemod/configs/unwanted" \
  "$node/addons/swiftlys2/plugins/cs2-plugin" \
  "$node/cfg/sourcemod"
touch \
  "$node/addons/sourcemod/plugins/wanted.smx" \
  "$node/addons/sourcemod/translations/wanted.phrases.txt" \
  "$node/addons/sourcemod/plugins/unwanted.smx" \
  "$node/addons/sourcemod/plugins/handplaced.smx" \
  "$node/addons/sourcemod/configs/node-only.cfg" \
  "$node/addons/swiftlys2/plugins/cs2-plugin/cs2-plugin.dll" \
  "$node/cfg/sourcemod/wanted.cfg"
echo "shipped" > "$node/addons/sourcemod/configs/wanted/wanted.ini"
echo "shipped" > "$node/addons/sourcemod/configs/wanted/spawns/de_dust2.txt"
echo "shipped" > "$node/addons/sourcemod/configs/unwanted/unwanted.ini"
tab="$(printf '\t')"
cat > "$node/.5stack-plugins/index" <<EOF
wanted${tab}1.0.0${tab}addons/sourcemod/plugins/wanted.smx
wanted${tab}1.0.0${tab}addons/sourcemod/translations/wanted.phrases.txt
wanted${tab}1.0.0${tab}cfg/sourcemod/wanted.cfg
wanted${tab}1.0.0${tab}addons/sourcemod/configs/wanted/wanted.ini
wanted${tab}1.0.0${tab}addons/sourcemod/configs/wanted/spawns/de_dust2.txt
unwanted${tab}1.0.0${tab}addons/sourcemod/configs/unwanted/unwanted.ini
unwanted${tab}1.0.0${tab}addons/sourcemod/plugins/unwanted.smx
cs2-plugin${tab}1.0.0${tab}addons/swiftlys2/plugins/cs2-plugin/cs2-plugin.dll
EOF

run_setup() {
  rm -rf "$workdir/instance"
  mkdir -p "$workdir/instance"
  env -i PATH="$PATH" \
    BASE_SERVER_DIR="$workdir/base" \
    INSTANCE_SERVER_DIR="$workdir/instance" \
    ENABLED_PLUGINS="wanted@1.0.0,cs2-plugin@1.0.0" \
    OLDER_GAMES="true" \
    "$@" \
    bash "$workdir/setup-csgo.sh" > /dev/null 2>&1
}

run_setup SERVER_TYPE=Casual

addons="$workdir/instance/csgo/addons"

echo "setup-csgo.sh loads Metamod through its 32-bit loader"
if [ ! -e "$addons/metamod.vdf" ]; then
  fail "metamod.vdf is missing from the CS:GO server"
fi

# srcds_linux is 32-bit, so this loader can only fail, and its "wrong ELF
# class" line in every boot log reads like the reason a server is broken.
# The server's own folder holds one too, as after an admin uploads the whole
# Metamod package through Files.
echo "setup-csgo.sh leaves out Metamod's 64-bit loader"
if [ -e "$addons/metamod_x64.vdf" ] || [ -L "$addons/metamod_x64.vdf" ]; then
  fail "metamod_x64.vdf is in the CS:GO server's addons"
fi

echo "setup-csgo.sh leaves the server's own files alone"
if [ ! -e "$workdir/opt/custom-plugins/addons/metamod_x64.vdf" ]; then
  fail "the server's own metamod_x64.vdf was deleted"
fi

sm="$addons/sourcemod"

echo "setup-csgo.sh lets the panel say who may join and moderate a community server"
if [ "$(cat "$sm/plugins/fivestack_access.smx")" != "access" ]; then
  fail "the access plugin is missing"
fi
if [ "$(cat "$sm/plugins/fivestack_community.smx")" != "community" ]; then
  fail "the community plugin is missing"
fi
if [ -e "$sm/plugins/basebans.smx" ]; then
  fail "bans can be made in the game"
fi

echo "setup-csgo.sh links the node's SourceMod plugins the server asked for"
if [ ! -e "$sm/plugins/wanted.smx" ]; then
  fail "wanted.smx is not in the CS:GO server"
fi
if [ ! -e "$sm/translations/wanted.phrases.txt" ]; then
  fail "wanted's translations are not in the CS:GO server"
fi
if [ ! -e "$workdir/instance/csgo/cfg/sourcemod/wanted.cfg" ]; then
  fail "wanted's cfg is not in the CS:GO server"
fi
if [ ! -e "$sm/plugins/handplaced.smx" ]; then
  fail "a hand-placed SourceMod plugin on the node is not linked"
fi

echo "setup-csgo.sh leaves out SourceMod plugins the server did not ask for"
if [ -e "$sm/plugins/unwanted.smx" ] || [ -L "$sm/plugins/unwanted.smx" ]; then
  fail "unwanted.smx is in the CS:GO server"
fi

echo "setup-csgo.sh links none of the node's CS2 plugins"
if [ -e "$addons/swiftlys2" ] || [ -L "$addons/swiftlys2" ]; then
  fail "the node's CS2 plugins are in the CS:GO server"
fi

echo "setup-csgo.sh keeps SourceMod configs in the server's own directory"
if [ ! -L "$sm/configs" ]; then
  fail "addons/sourcemod/configs is no longer a link to the server's directory"
fi
if [ -e "$workdir/opt/custom-plugins/addons/sourcemod/configs/node-only.cfg" ]; then
  fail "a node config was written into the server's directory"
fi

own_configs="$workdir/opt/custom-plugins/addons/sourcemod/configs"

echo "setup-csgo.sh keeps SourceMod's local databases across restarts"
echo "records" > "$sm/data/sqlite/timer.sq3"
run_setup "${as_dedicated[@]}"
if [ "$(cat "$sm/data/sqlite/timer.sq3" 2> /dev/null)" != "records" ]; then
  fail "a restart lost a SourceMod database"
fi

echo "setup-csgo.sh gives the server the default configs of its plugins"
if [ "$(cat "$sm/configs/wanted/wanted.ini" 2> /dev/null)" != "shipped" ] ||
  [ "$(cat "$sm/configs/wanted/spawns/de_dust2.txt" 2> /dev/null)" != "shipped" ]; then
  fail "wanted's configs are not in the CS:GO server"
fi
if [ -L "$own_configs/wanted/wanted.ini" ]; then
  fail "wanted's config is a link, so an edit would change it for every server"
fi
if [ -e "$own_configs/unwanted" ]; then
  fail "the configs of a plugin the server did not ask for were copied"
fi

echo "setup-csgo.sh keeps the server's edits to a plugin config"
echo "edited" > "$own_configs/wanted/wanted.ini"
rm "$own_configs/wanted/spawns/de_dust2.txt"
run_setup SERVER_TYPE=Casual
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "edited" ]; then
  fail "a restart overwrote the server's edited plugin config"
fi
if [ ! -e "$own_configs/wanted/spawns/de_dust2.txt" ]; then
  fail "a missing default config did not come back"
fi

echo "setup-csgo.sh keeps the server's edits to SourceMod's own configs"
echo "edited" > "$own_configs/admins_simple.ini"
rm "$own_configs/core.cfg"
run_setup SERVER_TYPE=Casual
if [ "$(cat "$sm/configs/admins_simple.ini")" != "edited" ]; then
  fail "a restart overwrote the server's edited SourceMod config"
fi
if [ "$(cat "$sm/configs/core.cfg" 2> /dev/null)" != "stock" ]; then
  fail "a missing SourceMod config did not come back"
fi

echo "setup-csgo.sh turns SourceMod's server guidelines off only when the panel says so"
guidelines() {
  grep -o '"FollowCSGOServerGuidelines".*' "$sm/configs/core.cfg"
}
printf '"Core"\n{\n\t"Other"\t"no"\n\t"FollowCSGOServerGuidelines"\t"yes"\n}\n' > "$own_configs/core.cfg"
run_setup SERVER_TYPE=Casual DISABLE_SERVER_GUIDELINES=true
if [ "$(guidelines)" != "$(printf '"FollowCSGOServerGuidelines"\t"no"')" ]; then
  fail "the guidelines stayed on for a server that had them turned off"
fi
run_setup SERVER_TYPE=Casual
if [ "$(guidelines)" != "$(printf '"FollowCSGOServerGuidelines"\t"yes"')" ]; then
  fail "the guidelines did not come back on"
fi
run_setup SERVER_TYPE=Ranked DISABLE_SERVER_GUIDELINES=true
if [ "$(guidelines)" != "$(printf '"FollowCSGOServerGuidelines"\t"yes"')" ]; then
  fail "a Ranked server turned the guidelines off"
fi
for after in "SERVER_TYPE=Ranked" "SERVER_TYPE=Casual OLDER_GAMES="; do
  run_setup SERVER_TYPE=Casual DISABLE_SERVER_GUIDELINES=true
  # shellcheck disable=SC2086
  run_setup $after DISABLE_SERVER_GUIDELINES=true
  if [ "$(guidelines)" != "$(printf '"FollowCSGOServerGuidelines"\t"yes"')" ]; then
    fail "the panel's own line stayed after: $after"
  fi
done
for line in 'followcsgoserverguidelines no' '"FollowCSGOServerGuidelines""no"'; do
  printf '"Core"\n{\n\t"Other"\t"no"\n\t%s\n}\n' "$line" > "$own_configs/core.cfg"
  run_setup SERVER_TYPE=Casual
  if [ "$(grep -ic guidelines "$sm/configs/core.cfg")" != 1 ] ||
    [ "$(guidelines)" != "$(printf '"FollowCSGOServerGuidelines"\t"yes"')" ]; then
    fail "a hand-edited line kept the guidelines off: $line"
  fi
done

echo "setup-csgo.sh links the materials of the chosen plugins only"
as_dedicated=(
  SERVER_TYPE=Casual
  NODE_PLUGINS_DIR="$node"
  CUSTOM_PLUGINS_DIR="$workdir/opt/custom-plugins"
)
materials="$workdir/instance/csgo/materials"
mkdir -p "$node/materials/wanted" "$node/materials/unwanted" "$workdir/base/csgo/materials/models"
touch "$node/materials/wanted/one.vmt" "$node/materials/unwanted/two.vmt" "$workdir/base/csgo/materials/allow1024.txt"
cp "$node/.5stack-plugins/index" "$workdir/index.before-materials"
printf 'wanted\t1.0.0\tmaterials/wanted/one.vmt\nunwanted\t1.0.0\tmaterials/unwanted/two.vmt\n' >> "$node/.5stack-plugins/index"
run_setup "${as_dedicated[@]}"
[ -f "$materials/wanted/one.vmt" ] || fail "a chosen plugin's materials are not on the server"
[ -e "$materials/unwanted" ] && fail "a plugin that was not chosen left its materials on the server"
[ -f "$materials/allow1024.txt" ] && [ -d "$materials/models" ] || fail "the game's own materials are gone"
[ -e "$workdir/base/csgo/materials/wanted" ] && fail "a plugin's materials were written into the game's files"

echo "setup-csgo.sh keeps the server's own materials next to a plugin's"
mkdir -p "$workdir/opt/custom-plugins/materials/wanted"
echo "own" > "$workdir/opt/custom-plugins/materials/own.vmt"
run_setup "${as_dedicated[@]}"
[ "$(cat "$materials/own.vmt" 2> /dev/null)" = "own" ] || fail "the server's own materials are gone"
[ -f "$materials/allow1024.txt" ] || fail "the game's own materials are gone next to the server's own"
[ -e "$workdir/opt/custom-plugins/materials/wanted/one.vmt" ] && fail "a plugin's materials were written into the server's own directory"

echo "setup-csgo.sh shares no materials folder between the game, a plugin and the server"
own_materials="$workdir/opt/custom-plugins/materials"
mkdir -p "$workdir/base/csgo/materials/models/game" "$node/materials/models/plugin" "$own_materials/models" "$own_materials/wanted"
touch "$workdir/base/csgo/materials/models/game/a.vmt" "$workdir/base/csgo/materials/models/top.vmt"
touch "$node/materials/models/plugin/b.vmt" "$own_materials/models/c.vmt"
# What an earlier start left in the server's own folder.
ln -s "$workdir/base/csgo/materials/models/game" "$own_materials/models/game"
printf 'wanted\t1.0.0\tmaterials/models/plugin/b.vmt\n' >> "$node/.5stack-plugins/index"
before="$(cd "$workdir" && find "$node/materials" "$own_materials" base/csgo/materials | sort)"
run_setup "${as_dedicated[@]}"
for file in models/game/a.vmt models/top.vmt models/plugin/b.vmt models/c.vmt wanted/one.vmt; do
  [ -f "$materials/$file" ] || fail "the server has no $file"
done
[ "$(cd "$workdir" && find "$node/materials" "$own_materials" base/csgo/materials | sort)" = "$before" ] ||
  fail "a start wrote into a folder it only reads from"
rm -rf "$workdir/opt/custom-plugins/materials" "$node/materials"
mv "$workdir/index.before-materials" "$node/.5stack-plugins/index"

echo "setup-csgo.sh writes the panel's settings over a plugin's config"
panel_configs() {
  jq -nc --arg text "$1" '{
    "addons/sourcemod/configs/wanted/wanted.ini": $text,
    "addons/sourcemod/configs/fresh/fresh.ini": $text,
    "cfg/gamemode_custom_server.cfg": "mp_timelimit 10"
  }' | base64 -w0
}
echo "edited" > "$own_configs/wanted/wanted.ini"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$(panel_configs first)"
if [ "$(cat "$sm/configs/wanted/wanted.ini")" != "first" ] ||
  [ "$(cat "$own_configs/wanted/wanted.ini")" != "first" ]; then
  fail "the panel's settings are not in the server's own config"
fi
if [ "$(cat "$workdir/instance/csgo/cfg/gamemode_custom_server.cfg" 2> /dev/null)" != "mp_timelimit 10" ]; then
  fail "the panel's server config is not in the server"
fi
if [ -e "$workdir/opt/custom-plugins/cfg/gamemode_custom_server.cfg" ]; then
  fail "the panel's server config was left in the server's own directory"
fi

echo "setup-csgo.sh runs the server's own mode config before the panel's"
mkdir -p "$workdir/opt/custom-plugins/cfg"
printf 'sv_own 1' > "$workdir/opt/custom-plugins/cfg/gamemode_custom_server.cfg"
for _ in 1 2; do
  run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$(panel_configs first)"
  if [ "$(cat "$workdir/instance/csgo/cfg/gamemode_custom_server.cfg")" != "$(printf 'sv_own 1\nmp_timelimit 10')" ]; then
    fail "the server's own mode config is not run next to the panel's"
  fi
done
if [ "$(cat "$workdir/opt/custom-plugins/cfg/gamemode_custom_server.cfg")" != "sv_own 1" ]; then
  fail "the panel's server config was written into the server's own file"
fi
rm -r "$workdir/opt/custom-plugins/cfg"
if [ "$(cat "$node/addons/sourcemod/configs/wanted/wanted.ini")" != "shipped" ]; then
  fail "the panel's settings were written into the node's store"
fi

echo "setup-csgo.sh keeps the server's own config through every change in the panel"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$(panel_configs second)"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "second" ]; then
  fail "a change in the panel did not reach the server"
fi

echo "setup-csgo.sh goes back to the server's own config when the panel's is cleared"
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "edited" ]; then
  fail "the server's edited config did not come back"
fi
if [ -e "$own_configs/fresh/fresh.ini" ]; then
  fail "a config only the panel wrote is still there"
fi
if [ -n "$(find "$workdir/opt/custom-plugins" -name '*before-panel*' -o -name '.5stack-panel-configs')" ]; then
  fail "the panel's bookkeeping was left behind"
fi
echo "edited again" > "$own_configs/wanted/wanted.ini"
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "edited again" ]; then
  fail "an edit made after the panel's settings were cleared was lost"
fi

echo "setup-csgo.sh keeps the server's own file in a plugin's cfg folder"
own_cfg="$workdir/opt/custom-plugins/cfg/sourcemod/own-plugin"
mkdir -p "$own_cfg"
echo "edited" > "$own_cfg/own.cfg"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$(jq -nc '{"cfg/sourcemod/own-plugin/own.cfg": "panel"}' | base64 -w0)"
if [ "$(cat "$workdir/instance/csgo/cfg/sourcemod/own-plugin/own.cfg" 2> /dev/null)" != "panel" ]; then
  fail "the panel's settings are not in the plugin's cfg folder"
fi
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_cfg/own.cfg" 2> /dev/null)" != "edited" ]; then
  fail "the server's own cfg file did not come back"
fi
if [ -n "$(find "$workdir/opt/custom-plugins" -name '*before-panel*' -o -name '.5stack-panel-configs')" ]; then
  fail "the panel's bookkeeping was left behind"
fi
rm -rf "$own_cfg"

echo "setup-csgo.sh leaves the server's own cfg file alone when the panel's copy stays in the pod"
own_file="$workdir/opt/custom-plugins/cfg/own.cfg"
in_pod="$(jq -nc '{"cfg/own.cfg": "panel"}' | base64 -w0)"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$in_pod"
echo "owner v1" > "$own_file"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$in_pod"
if [ "$(cat "$workdir/instance/csgo/cfg/own.cfg" 2> /dev/null)" != "panel" ]; then
  fail "the panel's settings are not in the cfg folder"
fi
echo "owner v2" > "$own_file"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$in_pod"
if [ "$(cat "$own_file" 2> /dev/null)" != "owner v2" ]; then
  fail "the server's own cfg file was changed"
fi
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_file" 2> /dev/null)" != "owner v2" ]; then
  fail "the server's own cfg file did not survive clearing the settings"
fi
if [ -n "$(find "$workdir/opt/custom-plugins" -name '*before-panel*' -o -name '.5stack-panel-configs')" ]; then
  fail "the panel's bookkeeping was left behind"
fi
rm -f "$own_file"

echo "setup-csgo.sh keeps the server's config when a boot was cut short"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$(panel_configs first)"
cp "$own_configs/wanted/wanted.ini.before-panel" "$own_configs/wanted/wanted.ini"
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "edited again" ]; then
  fail "a restart after a half-finished restore lost the server's config"
fi

echo "setup-csgo.sh goes back to the shipped config when the server never edited it"
cp "$node/addons/sourcemod/configs/wanted/wanted.ini" "$own_configs/wanted/wanted.ini"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$(panel_configs first)"
echo "shipped v2" > "$node/addons/sourcemod/configs/wanted/wanted.ini"
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "shipped v2" ]; then
  fail "the plugin's current shipped config did not come back"
fi
echo "shipped" > "$node/addons/sourcemod/configs/wanted/wanted.ini"

# A cp that fails like a full disk does, after emptying what it writes to.
mkdir -p "$workdir/full-disk"
cat > "$workdir/full-disk/cp" <<EOF
#!/bin/bash
target="\${@: -1}"
case "\$*" in
  *.before-panel*) : > "\$target"; exit 1 ;;
esac
exec $(command -v cp) "\$@"
EOF
chmod +x "$workdir/full-disk/cp"

echo "setup-csgo.sh leaves a config it cannot set aside alone"
echo "precious" > "$own_configs/wanted/wanted.ini"
run_setup "${as_dedicated[@]}" PATH="$workdir/full-disk:$PATH" PLUGIN_CONFIGS="$(panel_configs first)"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "precious" ]; then
  fail "the panel overwrote a config that has no copy"
fi
if [ "$(cat "$own_configs/fresh/fresh.ini" 2> /dev/null)" != "first" ]; then
  fail "the panel's other settings were not written"
fi
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "precious" ]; then
  fail "clearing the panel's settings lost a config that was never set aside"
fi

echo "setup-csgo.sh keeps the copy of a config it could not put back"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$(panel_configs first)"
run_setup "${as_dedicated[@]}" PATH="$workdir/full-disk:$PATH" PLUGIN_CONFIGS="$(panel_configs second)"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "second" ]; then
  fail "a failed restore kept the panel's new settings out"
fi
run_setup "${as_dedicated[@]}" PATH="$workdir/full-disk:$PATH"
if [ "$(cat "$workdir/opt/custom-plugins/.5stack-panel-configs")" != "addons/sourcemod/configs/wanted/wanted.ini" ]; then
  fail "a config that was put back is still listed after another one failed"
fi
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "precious" ]; then
  fail "a failed restore lost the server's own config"
fi
if [ -n "$(find "$workdir/opt/custom-plugins" -name '*before-panel*' -o -name '*.restoring' -o -name '.5stack-panel-configs')" ]; then
  fail "the panel's bookkeeping was left behind after a failed restore"
fi

echo "setup-csgo.sh keeps the copies while their list cannot be removed"
mkdir -p "$workdir/stuck-list"
cat > "$workdir/stuck-list/rm" <<EOF
#!/bin/bash
case "\$*" in *.5stack-panel-configs) exit 1 ;; esac
exec $(command -v rm) "\$@"
EOF
chmod +x "$workdir/stuck-list/rm"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$(panel_configs first)"
run_setup "${as_dedicated[@]}" PATH="$workdir/stuck-list:$PATH"
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "precious" ]; then
  fail "a list that could not be removed lost the server's own config"
fi

echo "setup-csgo.sh copies a shipped config again after a failed copy"
cat > "$workdir/full-disk/cp" <<EOF
#!/bin/bash
target="\${@: -1}"
case "\$*" in
  *wanted.ini*) : > "\$target"; exit 1 ;;
esac
exec $(command -v cp) "\$@"
EOF
mv "$own_configs/wanted/wanted.ini" "$workdir/precious.ini"
run_setup "${as_dedicated[@]}" PATH="$workdir/full-disk:$PATH"
run_setup "${as_dedicated[@]}"
if [ "$(cat "$own_configs/wanted/wanted.ini")" != "shipped" ]; then
  fail "a failed copy left the plugin with half a config"
fi
mv "$workdir/precious.ini" "$own_configs/wanted/wanted.ini"

echo "setup-csgo.sh writes no panel settings on a Ranked server"
run_setup "${as_dedicated[@]}" SERVER_TYPE=Ranked PLUGIN_CONFIGS="$(panel_configs ranked)"
if [ "$(cat "$own_configs/wanted/wanted.ini")" = "ranked" ]; then
  fail "a Ranked CS:GO server got the panel's plugin settings"
fi

echo "setup-csgo.sh ignores a panel path that leaves the configs folder"
echo "keep" > "$workdir/opt/custom-plugins/keep.txt"
printf '%s\n' "../keep.txt" "addons/sourcemod/configs/../../../keep.txt" \
  > "$workdir/opt/custom-plugins/.5stack-panel-configs"
run_setup "${as_dedicated[@]}"
if [ ! -e "$workdir/opt/custom-plugins/keep.txt" ]; then
  fail "a path in the list removed a file outside the configs folder"
fi

echo "setup-csgo.sh still loads SourceMod's own plugins"
if [ ! -d "$sm/plugins" ] || [ -L "$sm/plugins" ]; then
  fail "addons/sourcemod/plugins is not a real directory"
fi

echo "setup-csgo.sh puts players on their team on a Ranked server only"
run_setup SERVER_TYPE=Custom
if [ -e "$sm/plugins/fivestack_teams.smx" ]; then
  fail "a community CS:GO server has the teams plugin"
fi
run_setup SERVER_TYPE=Ranked
if [ "$(cat "$sm/plugins/fivestack_teams.smx" 2> /dev/null)" != "teams" ]; then
  fail "a Ranked CS:GO server lacks the teams plugin"
fi

echo "setup-csgo.sh links no node plugins on a Ranked server"
run_setup SERVER_TYPE=Ranked
if [ -e "$sm/plugins/wanted.smx" ] || [ -e "$sm/plugins/handplaced.smx" ]; then
  fail "a Ranked CS:GO server linked the node's plugins"
fi

echo "setup-csgo.sh starts a restricted server closed, and only that one"
marker="$sm/data/5stack-restricted"
mkdir -p "$workdir/opt/custom-plugins/addons/sourcemod/data"
touch "$workdir/opt/custom-plugins/addons/sourcemod/data/5stack-restricted"
run_setup SERVER_TYPE=Casual ACCESS_RESTRICTED=true
[ -f "$marker" ] && [ ! -L "$marker" ] || fail "a restricted server starts open"
run_setup SERVER_TYPE=Casual
if [ -e "$marker" ] || [ -L "$marker" ]; then
  fail "an open server starts closed"
fi
grep -q '"data/5stack-restricted"' "$REPO_DIR/apps/access-sourcemod/fivestack_access.sp" ||
  fail "the access plugin reads another file"
rm -rf "$workdir/opt/custom-plugins/addons/sourcemod/data"

echo "setup-csgo.sh adds nothing of the panel's while its older games are off"
run_setup SERVER_TYPE=Casual
cp "$own_configs/wanted/wanted.ini" "$workdir/before-off.ini"
run_setup "${as_dedicated[@]}" PLUGIN_CONFIGS="$(panel_configs first)"
printf '"Core"\n{\n\t"FollowCSGOServerGuidelines"\t"no"\n}\n' > "$own_configs/core.cfg"
run_setup "${as_dedicated[@]}" OLDER_GAMES= GAME_MAPS="surf_mesa" PLUGIN_CONFIGS="$(panel_configs second)"
for added in \
  "$sm/plugins/fivestack_access.smx" \
  "$sm/plugins/fivestack_community.smx" \
  "$sm/plugins/wanted.smx" \
  "$sm/plugins/handplaced.smx" \
  "$sm/data/sqlite" \
  "$own_configs/fresh/fresh.ini" \
  "$workdir/instance/csgo/cfg/mapcycle.txt" \
  "$workdir/instance/csgo/cfg/gamemode_custom_server.cfg"; do
  if [ -L "$added" ] || { [ -e "$added" ] && [ "$added" != "$sm/data/sqlite" ]; }; then
    fail "${added#"$workdir"/} is in the CS:GO server"
  fi
done
if [ ! -e "$sm/plugins/basebans.smx" ]; then
  fail "SourceMod's own bans are gone"
fi
if ! grep -q '"no"' "$sm/configs/core.cfg"; then
  fail "the server's own guidelines line was written over"
fi
if ! cmp -s "$own_configs/wanted/wanted.ini" "$workdir/before-off.ini"; then
  fail "the server's own config did not come back"
fi

echo "setup-csgo.sh copies no plugin configs on a Ranked server"
rm -rf "$own_configs/wanted"
run_setup SERVER_TYPE=Ranked
if [ -e "$own_configs/wanted" ]; then
  fail "a Ranked CS:GO server got the configs of the node's plugins"
fi

if [ "$failures" -gt 0 ]; then
  echo "$failures failure(s)" >&2
  exit 1
fi

echo "all passed"
