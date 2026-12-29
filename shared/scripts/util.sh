#!/bin/bash

create_directories() {
  local base_dir="$1"
  shift

  for dir in "$@"; do
    mkdir -p "$base_dir/$dir"
  done
}

# A dedicated server mounts the node's game files read-only. [ -w ] reports a
# read-only mount even to root, who would pass it on a chmod'd directory.
base_server_writable() {
  [ -w "$BASE_SERVER_DIR" ]
}

create_symlinks() {
  local source_path="$1"
  local destination_path="$2"

  for file in "$source_path"/*; do
    local relative_path="${file#$source_path/}"
    local destination_file="$destination_path/$relative_path"

    if [ -f "$file" ]; then
      if [ ! -e "$destination_file" ]; then
        ln -s "$file" "$destination_file"
      fi
    elif [ -d "$file" ]; then
      if [ ! -e "$destination_file" ]; then
        ln -s "$file" "$destination_file"
      fi

      # Descending into a link writes through it. On a read-only base a link
      # back to the base already holds everything, and one onto the node's
      # read-only plugins becomes a real directory of links first.
      if ! base_server_writable; then
        if [ "$destination_file" -ef "$file" ]; then
          continue
        fi

        if node_plugins_link "$destination_file"; then
          local node_dir
          node_dir="$(readlink -f "$destination_file")"
          rm "$destination_file"
          mkdir "$destination_file"
          link_tree "$node_dir" "$destination_file"
        fi
      fi

      create_symlinks "$file" "$destination_file"
    fi
  done
}

node_plugins_link() {
  local dir="$1"
  local node="${NODE_PLUGINS_DIR:-/opt/node-plugins}"

  if [ ! -L "$dir" ] || [ ! -d "$dir" ] || [ ! -d "$node" ]; then
    return 1
  fi

  case "$(readlink -f "$dir")/" in
    "$(readlink -f "$node")/"*) return 0 ;;
  esac

  return 1
}

# Workshop maps download into steamapps, so a server on a read-only base keeps
# its own, in its own folder when it has one so they survive a restart.
private_steamapps() {
  local steamapps="$1"
  local own="${CUSTOM_PLUGINS_DIR:-/opt/custom-plugins}"

  if base_server_writable; then
    return 0
  fi

  if [ -L "$steamapps" ]; then
    rm "$steamapps"
  fi

  if [ -d "$own" ] && mkdir -p "$own/.steamapps"; then
    ln -s "$own/.steamapps" "$steamapps"
    return 0
  fi

  mkdir -p "$steamapps"
}


# Mirrors directories as real directories and symlinks only leaf files.
# create_symlinks symlinks whole directories, which is correct for the read-only
# game files but not here: composing several plugin sources into one tree makes a
# later pass descend through an earlier directory symlink and write into whatever
# it points at -- the node-wide custom-plugins volume itself. Keeping every
# directory real keeps every write inside the instance.
# True when any gated path lives beneath this directory, or when every
# directory has to be a real one (LINK_TREE_SPLIT).
subtree_has_skips() {
  if [ "${LINK_TREE_SPLIT:-}" = true ]; then
    return 0
  fi

  case "${LINK_TREE_SKIP:-}" in
    *"|$1/"*) return 0 ;;
  esac

  return 1
}

# LINK_TREE_SKIP is "|a/b|c/d|" -- paths relative to the ROOT of this walk that
# must not be linked. A directory named in it is skipped whole.
link_tree() {
  local source_path="$1"
  local destination_path="$2"
  local prefix="${3:-}"

  local file
  for file in "$source_path"/* "$source_path"/.[!.]*; do
    if [ ! -e "$file" ]; then
      continue
    fi

    local relative_path="${file#$source_path/}"
    local rooted_path="${prefix:+$prefix/}$relative_path"
    local destination_file="$destination_path/$relative_path"

    if [ -n "${LINK_TREE_SKIP:-}" ]; then
      case "$LINK_TREE_SKIP" in
        *"|$rooted_path|"*) continue ;;
      esac
    fi

    # An old link to the game's own files. The base is linked in last anyway.
    if [ "${LINK_TREE_SPLIT:-}" = true ] && [ -L "$file" ]; then
      case "$(readlink -f "$file")/" in
        "$(readlink -f "$BASE_SERVER_DIR")"/*) continue ;;
      esac
    fi

    if [ -d "$file" ]; then
      # Nothing under here is gated, so the directory can stay a symlink. That
      # is what lets a plugin write a config at runtime and have it land on the
      # node volume instead of dying with the pod -- the behaviour this
      # directory has always had. Only split one into a real directory when
      # something inside it has to be left out.
      if ! subtree_has_skips "$rooted_path"; then
        if [ ! -e "$destination_file" ]; then
          ln -s "$file" "$destination_file"
          continue
        fi

        # Already points out of the instance. Leaving it alone keeps the
        # write-through; descending into it is what used to corrupt the shared
        # volume.
        if [ -L "$destination_file" ]; then
          continue
        fi
      fi

      local created_here=false
      if [ -L "$destination_file" ]; then
        materialize_dir "$destination_file"
      elif [ ! -d "$destination_file" ]; then
        mkdir -p "$destination_file"
        created_here=true
      fi

      link_tree "$file" "$destination_file" "$rooted_path"

      # A directory whose every entry was gated out leaves an empty shell the
      # runtime would scan and complain about. rmdir only succeeds when it is
      # genuinely empty, and only a directory this pass created is a candidate.
      if [ "$created_here" = true ]; then
        rmdir "$destination_file" 2>/dev/null || true
      fi
    elif [ ! -e "$destination_file" ]; then
      ln -s "$file" "$destination_file"
    fi
  done
}


# A directory reached through custom-plugins is a symlink onto the node-wide
# volume, so writing under it leaks into every other server on the node and
# survives this match. Swap it for a real directory seeded from the same
# contents before writing.
materialize_dir() {
  local dir="$1"

  if [ ! -L "$dir" ]; then
    mkdir -p "$dir"
    return 0
  fi

  local target
  target="$(readlink -f "$dir")"

  rm "$dir"
  mkdir -p "$dir"

  if [ -d "$target" ]; then
    cp -R "$target/." "$dir/"
  fi
}

# A dedicated server mounts the node-wide volume at /opt/node-plugins and its
# own directory at /opt/custom-plugins, so a link into the latter is that one
# server's disk. Writing through it keeps the file on the server's Files tab,
# and keeps whatever plugins write at runtime there too; copying it out left
# both inside the container, gone on the next restart.
server_owned_link() {
  local dir="$1"

  if [ ! -L "$dir" ] || [ ! -d "${NODE_PLUGINS_DIR:-/opt/node-plugins}" ]; then
    return 1
  fi

  local own
  own="$(readlink -f "${CUSTOM_PLUGINS_DIR:-/opt/custom-plugins}")"

  if [ -z "$own" ]; then
    return 1
  fi

  case "$(readlink -f "$dir")/" in
    "$own/"*) return 0 ;;
  esac

  return 1
}

materialize_for_write() {
  local root="$1"
  local relative="$2"
  local current="$root"
  local directory
  directory="$(dirname "$relative")"

  if [ "$directory" != "." ]; then
    local remaining="$directory"

    while [ -n "$remaining" ]; do
      local segment="${remaining%%/*}"

      current="$current/$segment"

      if ! server_owned_link "$current"; then
        materialize_dir "$current"
      fi

      if [ "$remaining" = "$segment" ]; then
        remaining=""
      else
        remaining="${remaining#*/}"
      fi
    done
  fi

  printf '%s/%s\n' "$current" "$(basename "$relative")"
}

# A plugin database's password reaches the server as an env var from a k8s
# Secret, and its place in the file as ${PLUGIN_DATABASE_PASSWORD_<NAME>}.
# The value lands inside a JSON string, so it is escaped. Any other ${...} in a
# config is the plugin's own and stays as written.
PLUGIN_DATABASE_PASSWORD_RE='\$\{(?<name>PLUGIN_DATABASE_PASSWORD_[A-Z][A-Z0-9_]{1,29})\}'

# PLUGIN_CONFIGS is base64 JSON mapping a game/csgo-relative path to its contents.
write_plugin_configs() {
  local root="$1"

  if [ -z "$PLUGIN_CONFIGS" ]; then
    return 0
  fi

  local decoded
  if ! decoded="$(printf '%s' "$PLUGIN_CONFIGS" | base64 -d 2>/dev/null)"; then
    echo "---Plugin Configs: PLUGIN_CONFIGS is not valid base64---" >&2
    return 0
  fi

  local paths
  if ! paths="$(printf '%s' "$decoded" | jq -r 'keys[]' 2>/dev/null)"; then
    echo "---Plugin Configs: PLUGIN_CONFIGS is not a valid JSON object---" >&2
    return 0
  fi

  local relative
  while IFS= read -r relative; do
    if [ -z "$relative" ]; then
      continue
    fi

    case "$relative" in
      /*|*..*)
        echo "---Plugin Configs: refusing unsafe path ${relative}---" >&2
        continue
        ;;
    esac

    local destination
    destination="$(materialize_for_write "$root" "$relative")"

    # A file linked in from a plugin's own release is the node's copy; writing
    # through the link would hand this server's file to every server there.
    if [ -L "$destination" ]; then
      rm -f "$destination"
    fi

    local unset_name
    while IFS= read -r unset_name; do
      if [ -n "$unset_name" ]; then
        echo "---Plugin Configs: ${relative} needs ${unset_name}, which is not set---" >&2
      fi
    done < <(printf '%s' "$decoded" | jq -r --arg key "$relative" --arg re "$PLUGIN_DATABASE_PASSWORD_RE" '
      .[$key]
      | if type == "string" then [scan($re) | .[0]] else [] end
      | unique[]
      | select(($ENV[.] // "") == "")' 2>/dev/null)

    printf '%s' "$decoded" | jq -r --arg key "$relative" --arg re "$PLUGIN_DATABASE_PASSWORD_RE" '
      .[$key]
      | if type == "string" and test($re) then
          gsub($re; if ($ENV[.name] // "") == "" then "${" + .name + "}"
                    else $ENV[.name] | tojson | .[1:-1] end)
        else . end' > "$destination"
    echo "---Plugin Configs: wrote ${relative}---"
  done <<< "$paths"
}

# CS2 has no server-to-client file transfer, so anything a plugin shows or plays
# that the game does not ship -- models, sounds, Panorama layouts -- reaches
# players as a workshop addon, which AddonsManager names to each connecting
# client for Steam to deliver.
#
# Prints each workshop id in its arguments once, in order, one per line. An
# argument may be a comma-separated list. AddonsManager reads its config with
# optional:false and validates it on start, so one entry that is not a bare
# numeric id -- a pasted quote, a URL, a trailing comma -- takes it down along
# with every addon it serves. Those are dropped with a warning instead.
workshop_addon_ids() {
  local seen="," list id
  local -a ids

  for list in "$@"; do
    if [ -z "$list" ]; then
      continue
    fi

    IFS="," read -r -a ids <<< "$list"

    for id in "${ids[@]}"; do
      case "$id" in
        "")
          continue
          ;;
        *[!0-9]*)
          echo "---Workshop Addons: '${id}' is not a workshop id, skipping it---" >&2
          continue
          ;;
      esac

      case "$seen" in
        *",$id,"*) continue ;;
      esac

      seen="${seen}${id},"
      printf '%s\n' "$id"
    done
  done
}

# Links the AddonsManager the SwiftlyS2 image ships into this server and has it
# serve exactly these workshop ids, which must already be bare numbers.
#
# The config is rewritten every boot: the ids belong to this server, and a
# stale copy from an older boot would silently serve the wrong addons.
#
# RedownloadAddonOnMount because addons change -- unlike a map, which is
# published once. AddonsManager only checks that an item is installed, not that
# it is current, so without it a server that cached an older copy serves it
# forever and never picks up a republish.
#
# Through materialize_for_write because configs is a symlink onto the node-wide
# volume: written straight through it, one server's addons land in front of
# every other server on the node -- and AddonsManager watches the file, so a
# running server swaps to them live.
enable_addons_manager() {
  local root="$1"
  shift

  local source="${ADDONS_MANAGER_DIR:-/opt/addons-manager/AddonsManager}"

  if [ ! -d "$source" ]; then
    echo "---Workshop Addons: this image has no AddonsManager, players will not get $*---" >&2
    return 0
  fi

  local plugin_dir="$root/addons/swiftlys2/plugins/AddonsManager"

  if [ ! -e "$plugin_dir" ]; then
    mkdir -p "$(dirname "$plugin_dir")"
    ln -s "$source" "$plugin_dir"
  fi

  local config
  config="$(materialize_for_write "$root" "addons/swiftlys2/configs/plugins/AddonsManager/config.jsonc")"

  # A link here is a copy shared with other servers; replace it, never write
  # through it.
  if [ -L "$config" ]; then
    rm -f "$config"
  fi

  if ! jq -n '{Main: {Addons: $ARGS.positional, RedownloadAddonOnMount: true}}' \
    --args "$@" > "$config"; then
    echo "---Workshop Addons: could not write ${config}---" >&2
    return 0
  fi

  echo "---Workshop Addons: serving $* via AddonsManager---"
}

# Valve keeps the server's SteamAppId 730 in this file, so the relay settings are
# added to it rather than replacing it. The instance copy is a symlink onto the
# node's game files, so the result is moved over the link, never written through.
enable_steam_relay() {
  local file="$1"

  awk '
    convars && /{/ { print; print "\t\t\"net_p2p_listen_dedicated\" \"1\""; convars = 0; next }
    /^[[:space:]]*ConVars[[:space:]]*$/ { convars = 1; seen = 1 }
    /^}/ {
      if (!seen) { print "\tConVars\n\t{\n\t\t\"net_p2p_listen_dedicated\" \"1\"\n\t}" }
      print "\tNetworkSystem\n\t{\n\t\t\"CreateListenSocketP2P\" \"2\"\n\t}"
    }
    { print }
  ' "$file" > "$file.relay"

  mv -f "$file.relay" "$file"
}

# The public server.cfg is only seeded when missing, so an older one never gets
# this line from the seed. Any line naming the option is left as the admin's.
ensure_p2p_ice_disabled() {
  local file="$1"

  if [ ! -f "$file" ] || grep -q 'P2P_Transport_ICE_Enable' "$file"; then
    return 0
  fi

  if [ -s "$file" ] && [ -n "$(tail -c 1 "$file")" ]; then
    printf '\n' >> "$file"
  fi

  printf 'net_option P2P_Transport_ICE_Enable 0\n' >> "$file"
}

# CS:S and CS 1.6 get the cvars set in the panel as 5stack.cfg, from
# write_plugin_configs. Their server.cfg has to run it, also one the server
# brought itself, and it has to exist when the panel sets none.
ensure_panel_cfg() {
  local server_cfg="$1"
  local panel_cfg="$2"

  if [ ! -e "$panel_cfg" ]; then
    : > "$panel_cfg"
  fi

  if grep -Eq '^[[:space:]]*exec[[:space:]]+"?5stack\.cfg' "$server_cfg"; then
    return 0
  fi

  if [ -s "$server_cfg" ] && [ -n "$(tail -c 1 "$server_cfg")" ]; then
    printf '\n' >> "$server_cfg"
  fi

  printf 'exec 5stack.cfg\n' >> "$server_cfg"
}

# The engine loads only the first libserver.so on the search path. With
# Metamod's directly above SwiftlyS2's, Metamod loads and then takes SwiftlyS2's
# as the game; the other way round Metamod never loads at all. So the line is
# moved there wherever it was. A server that doesn't want Metamod is left alone.
place_metamod_loader() {
  local gameinfo="$1"
  local swiftlys2_line="$2"
  local wanted="$3"
  local metamod_line="                        Game    csgo/addons/metamod"

  if [ "$wanted" != "true" ]; then
    return 0
  fi

  local metamod_at swiftlys2_at
  metamod_at=$(grep -nFx "$metamod_line" "$gameinfo" | cut -d: -f1 | head -n 1)
  swiftlys2_at=$(grep -nFx "$swiftlys2_line" "$gameinfo" | cut -d: -f1 | head -n 1)

  if [ -z "$swiftlys2_at" ]; then
    echo "---Metamod: no SwiftlyS2 loader in ${gameinfo}, leaving Metamod off---" >&2
    return 1
  fi

  if [ -n "$metamod_at" ] && [ "$metamod_at" -eq $((swiftlys2_at - 1)) ] &&
    [ "$(grep -c 'csgo/addons/metamod' "$gameinfo")" -eq 1 ]; then
    return 0
  fi

  echo "---Adding Metamod Loader above SwiftlyS2---"
  sed -i '/^[[:space:]]*Game[[:space:]]\+csgo\/addons\/metamod[[:space:]]*\r\?$/d' "$gameinfo"
  swiftlys2_at=$(grep -nFx "$swiftlys2_line" "$gameinfo" | cut -d: -f1 | head -n 1)
  sed -i "${swiftlys2_at}i\\$metamod_line" "$gameinfo"
}

# Only whole-line // comments are stripped; a trailing // may be inside a URL.
ensure_command_prefix() {
  local file="$1"
  local key="$2"
  local prefix="$3"
  shift 3

  if [ ! -f "$file" ]; then
    return 0
  fi

  local current
  if ! current="$(grep -v '^[[:space:]]*//' "$file" | jq -e 'objects' 2>/dev/null)"; then
    echo "---Command Prefixes: ${file} is not plain JSON, leaving ${key} as it is---" >&2
    return 0
  fi

  if printf '%s' "$current" | jq -e --arg key "$key" --arg prefix "$prefix" \
    '.[$key] | arrays | any(.[]; . == $prefix)' > /dev/null 2>&1; then
    return 0
  fi

  local updated
  if ! updated="$(printf '%s' "$current" | jq --arg key "$key" --arg prefix "$prefix" \
    '.[$key] = [$prefix] + ((.[$key] | arrays // $ARGS.positional) - [$prefix])' --args "$@")"; then
    echo "---Command Prefixes: could not add ${prefix} to ${key} in ${file}---" >&2
    return 0
  fi

  # Every server on the node reads this file through the configs symlink, so it is
  # swapped in whole rather than truncated and rewritten under a booting server.
  local staged
  if ! staged="$(mktemp "$(dirname "$file")/.$(basename "$file").XXXXXX")"; then
    echo "---Command Prefixes: could not stage ${file}---" >&2
    return 0
  fi

  if ! { cp -p "$file" "$staged" && printf '%s\n' "$updated" > "$staged" && mv -f "$staged" "$file"; }; then
    rm -f "$staged"
    echo "---Command Prefixes: could not write ${file}---" >&2
    return 0
  fi

  echo "---Command Prefixes: added ${prefix} to ${key}---"
}


# Links a plugins directory into a server instance, leaving out managed plugins
# the match's mode did not ask for. Managed and hand-placed files share this
# directory, so the index written at install time is the only way to tell them
# apart -- anything absent from it is hand-placed and always links, which is
# exactly how this directory behaved before plugins were managed at all.
plugin_skip_list() {
  local plugins_root="$1"
  local index="$plugins_root/.5stack-plugins/index"

  if [ ! -f "$index" ]; then
    return 0
  fi

  # Matched on the slug alone. A dedicated server keeps the list it was built
  # with while its node auto-updates plugins underneath it, and the node only
  # ever holds one version of each, so a version mismatch only ever meant the
  # plugin silently stopped loading on the next restart.
  local enabled=",$(printf '%s' "$ENABLED_PLUGINS" | sed 's/@[^,]*//g'),"
  # Two plugins can ship the same file, so it is left out only when no enabled
  # plugin ships it.
  awk -F'\t' -v enabled="$enabled" '
    NR == FNR { if (index(enabled, "," $1 ",")) wanted[$3]; next }
    $3 != "" && !($3 in wanted) && !listed[$3]++ { print $3 }
  ' "$index" "$index"
}

# Neither the index nor a dedicated server's workshop maps are plugin files.
plugin_link_skips() {
  local plugins_root="$1"

  LINK_TREE_SKIP="|.5stack-plugins|.steamapps|"

  local file
  while IFS= read -r file; do
    if [ -n "$file" ]; then
      LINK_TREE_SKIP="${LINK_TREE_SKIP}${file}|"
      echo "---Plugin not selected by this mode, skipping: ${file}---"
    fi
  done <<EOF
$(plugin_skip_list "$plugins_root")
EOF
}

link_plugins() {
  local plugins_root="$1"
  local destination="$2"

  if [ ! -d "$plugins_root" ]; then
    return 0
  fi

  plugin_link_skips "$plugins_root"

  link_tree "$plugins_root" "$destination"

  LINK_TREE_SKIP=""
}

# The functions below serve the games with a single plugin framework: SourceMod,
# or AMX Mod X on CS 1.6. GAME_MOD (game.sh) is its folder.

# Gives a server its own copy of the configs its SourceMod plugins ship with.
# Only what is missing is copied, so the server's edits survive a restart.
copy_sourcemod_configs() {
  local plugins_root="$1"
  local own_root="$2"
  local index="$plugins_root/.5stack-plugins/index"
  local mod="${GAME_MOD:-addons/sourcemod}"

  if [ ! -f "$index" ]; then
    return 0
  fi

  local enabled=",$(printf '%s' "$ENABLED_PLUGINS" | sed 's/@[^,]*//g'),"
  local slug version file
  while IFS="$(printf '\t')" read -r slug version file; do
    case "$file" in
      # setup-cs16.sh lists the plugins to load itself.
      addons/amxmodx/configs/plugins-*.ini) continue ;;
      "$mod"/configs/*) ;;
      # link_sourcemod_plugins links this one.
      cfg/"${mod#addons/}"/*) continue ;;
      # A folder of the plugin's own, such as cfg/cssdm.
      cfg/*/*) ;;
      *) continue ;;
    esac

    case "$enabled" in
      *",$slug,"*) ;;
      *) continue ;;
    esac

    if [ -f "$plugins_root/$file" ] && [ ! -e "$own_root/$file" ]; then
      mkdir -p "$(dirname "$own_root/$file")"
      # Never half a file: one that exists is not copied again.
      if ! cp "$plugins_root/$file" "$own_root/$file.copying" ||
        ! mv -f "$own_root/$file.copying" "$own_root/$file"; then
        rm -f "$own_root/$file.copying"
        echo "---Plugin Configs: could not copy ${file}---" >&2
      fi
    fi
  done < "$index"
}

# The panel's plugin settings land in the server's own configs folder,
# which outlives the pod. Each file it writes is listed here, and an edited one
# is set aside, so clearing the settings brings the server's own file back.
PANEL_CONFIGS_LIST=".5stack-panel-configs"

panel_config_path() {
  case "$1" in
    *..*) return 1 ;;
    "${GAME_MOD:-addons/sourcemod}"/configs/?*) return 0 ;;
    # A plugin's cfg folder can be the server's own, linked in whole.
    cfg/?*) return 0 ;;
  esac

  return 1
}

# A cfg file written into a folder of the pod never touches the server's own
# copy, so only a folder linked in whole from the server's directory counts.
panel_config_lands_in_own() {
  local game_root="$1" own_root="$2" file="$3"

  case "$file" in
    cfg/?*) ;;
    *) return 0 ;;
  esac

  local folder own
  folder="$(realpath -m "$game_root/$(dirname "$file")")"
  own="$(realpath -m "$own_root")"
  case "$folder/" in
    "$own"/*) return 0 ;;
  esac

  return 1
}

leave_out_of_plugin_configs() {
  echo "---Plugin Configs: could not set aside the server's own $1, so the panel's settings are not used---" >&2
  PLUGIN_CONFIGS="$(printf '%s' "$PLUGIN_CONFIGS" | base64 -d | jq -c --arg key "$1" 'del(.[$key])' | base64 -w0)"
}

restore_sourcemod_configs() {
  local own_root="$1"
  local list="$own_root/$PANEL_CONFIGS_LIST"

  if [ ! -f "$list" ]; then
    return 0
  fi

  local files=() file
  while IFS= read -r file; do
    if panel_config_path "$file"; then
      files+=("$file")
    fi
  done < "$list"

  # The copies go last: a boot cut short in here starts over with them intact.
  local restored=() failed=()
  for file in "${files[@]}"; do
    if [ ! -e "$own_root/$file.before-panel" ]; then
      rm -f "$own_root/$file"
    elif ! cp "$own_root/$file.before-panel" "$own_root/$file.restoring" ||
      ! mv -f "$own_root/$file.restoring" "$own_root/$file"; then
      rm -f "$own_root/$file.restoring"
      echo "---Plugin Configs: could not put back the server's own ${file}---" >&2
      failed+=("$file")
      continue
    fi
    restored+=("$file")
  done

  # Only what failed stays listed, for the next boot to try again. A copy goes
  # only once its file is off the list.
  if [ "${#failed[@]}" -gt 0 ]; then
    if ! printf '%s\n' "${failed[@]}" > "$list.new" || ! mv -f "$list.new" "$list"; then
      rm -f "$list.new"
      return 0
    fi
  elif ! rm -f "$list"; then
    return 0
  fi

  for file in "${restored[@]}"; do
    rm -f "$own_root/$file.before-panel"
  done
}

# Run right before write_plugin_configs, on files restore_sourcemod_configs
# already put back. A file that cannot be set aside is taken out of
# PLUGIN_CONFIGS, so the panel never overwrites the only copy of it.
set_aside_sourcemod_configs() {
  local plugins_root="$1"
  local own_root="$2"
  local game_root="$3"

  if [ -z "$PLUGIN_CONFIGS" ]; then
    return 0
  fi

  local list="$own_root/$PANEL_CONFIGS_LIST" file
  while IFS= read -r file; do
    if ! panel_config_path "$file" || ! panel_config_lands_in_own "$game_root" "$own_root" "$file"; then
      continue
    fi

    # Listed means it could not be put back: its copy is the server's own file.
    if grep -qxF -- "$file" "$list" 2>/dev/null; then
      continue
    fi

    # A file that is still the plugin's own needs no copy, and would go stale.
    rm -f "$own_root/$file.before-panel"
    if [ -f "$own_root/$file" ] && ! cmp -s "$plugins_root/$file" "$own_root/$file"; then
      if ! cp "$own_root/$file" "$own_root/$file.before-panel"; then
        rm -f "$own_root/$file.before-panel"
        leave_out_of_plugin_configs "$file"
        continue
      fi
    fi

    # Listed only once its copy exists, or a boot cut short would lose the file.
    if ! printf '%s\n' "$file" >> "$list"; then
      leave_out_of_plugin_configs "$file"
    fi
  done < <(printf '%s' "$PLUGIN_CONFIGS" | base64 -d 2>/dev/null | jq -r 'keys[]' 2>/dev/null)
}

# The panel writes the config the server's mode runs last. A server that has its
# own copy of that file keeps it, run first so the panel's values stand.
keep_own_mode_cfgs() {
  local game_dir="$1"
  local own_dir="$2"

  local path file own
  while IFS= read -r path; do
    file="$game_dir/$path"
    own="$own_dir/$path"
    if [ -f "$file" ] && [ ! -L "$file" ] && [ -f "$own" ] && [ ! "$file" -ef "$own" ]; then
      { cat "$own"; echo; cat "$file"; } > "$file.own" && mv "$file.own" "$file"
    fi
  done < <(printf '%s' "$PLUGIN_CONFIGS" | base64 -d 2>/dev/null \
    | jq -r 'keys[] | select(test("^cfg/gamemode_[a-z0-9]+_server\\.cfg$"))' 2>/dev/null)
}

# These games load plugins of their own framework only, and the node's store
# holds CS2 plugins too, so only that framework's folders are linked, and the
# materials a SourceMod plugin sends to its players. Its
# configs folder is left out: the server's own configs folder is linked there,
# and splitting it would stop the server's edits from landing in its own
# directory. See
# copy_sourcemod_configs for how plugin configs get there.
link_sourcemod_plugins() {
  local plugins_root="$1"
  local destination="$2"

  if [ ! -d "$plugins_root" ]; then
    return 0
  fi

  local mod="${GAME_MOD:-addons/sourcemod}"
  local materials="$destination/materials"

  # The game has a materials folder too, and its files are linked in last. Only
  # real directories keep them out of the server's own folder and the store.
  if [ "$mod" = "addons/sourcemod" ] && [ -d "$plugins_root/materials" ] && [ -L "$materials" ]; then
    local own_materials
    own_materials="$(readlink -f "$materials")"
    rm "$materials"
    mkdir "$materials"
    LINK_TREE_SKIP=""
    LINK_TREE_SPLIT=true link_tree "$own_materials" "$materials"
  fi

  plugin_link_skips "$plugins_root"
  LINK_TREE_SKIP="${LINK_TREE_SKIP}${mod}/configs|"

  local dir
  for dir in "$mod" "cfg/${mod#addons/}"; do
    if [ -d "$plugins_root/$dir" ]; then
      mkdir -p "$destination/$dir"
      link_tree "$plugins_root/$dir" "$destination/$dir" "$dir"
    fi
  done

  if [ "$mod" = "addons/sourcemod" ] && [ -d "$plugins_root/materials" ]; then
    mkdir -p "$materials"
    LINK_TREE_SPLIT=true link_tree "$plugins_root/materials" "$materials" "materials"
  fi

  LINK_TREE_SKIP=""
}

# The panel's maps for the older games. GAME_MAPS is the rotation in play
# order, GAME_MAPS_FILES the ones to download as base64 lines of
# "<sha256> <size> <path>" under GAME_MAPS_URL. Players download the same
# files, so a server has to run exactly them.
#
# Each map this puts in the server's folder is listed as
# "<sha256> <size of the .bsp> <path>". Any other file is the server's own and is
# never removed, only set aside as .own when the panel has a map of that name.
GAME_MAPS_LIST=".5stack-maps"
GAME_MAP_PATH_RE='^maps/[A-Za-z0-9_-]+\.bsp(\.bz2)?$'

fetch_game_map() {
  local sha="$1" path="$2" file="$3"

  if ! curl -fsSL --retry 3 --connect-timeout 15 --speed-limit 1024 --speed-time 60 \
    -o "$file.get" "${GAME_MAPS_URL}/${path}?v=${sha}"; then
    echo "---Maps: could not download ${path}---" >&2
  elif [ "$(sha256sum < "$file.get" | cut -d' ' -f1)" != "$sha" ]; then
    echo "---Maps: ${path} did not arrive whole---" >&2
  elif [ "${path%.bz2}" = "$path" ]; then
    mv -f "$file.get" "$file.new"
  elif ! bunzip2 -c < "$file.get" > "$file.new"; then
    echo "---Maps: could not unpack ${path}---" >&2
    rm -f "$file.new"
  fi

  rm -f "$file.get"
}

sync_game_maps() {
  local own_root="$1"
  local list="$own_root/$GAME_MAPS_LIST"
  local wanted sha size path file

  if [ -z "$GAME_MAPS_FILES" ] && [ ! -f "$list" ]; then
    return 0
  fi

  if ! wanted="$(printf '%s' "$GAME_MAPS_FILES" | base64 -d 2>/dev/null)"; then
    echo "---Maps: GAME_MAPS_FILES is not valid base64---" >&2
    return 0
  fi

  mkdir -p "$own_root/maps"
  rm -f "$own_root/maps"/*.bsp.get "$own_root/maps"/*.bsp.new
  touch "$list"

  # What left the rotation or changed in the panel goes. A file of another size
  # was put there by hand, so it is the server's own from now on.
  local kept=()
  while read -r sha size path; do
    if [[ ! "$path" =~ $GAME_MAP_PATH_RE ]]; then
      continue
    fi

    file="$own_root/${path%.bz2}"
    if [ "$(stat -c %s "$file" 2>/dev/null)" != "$size" ]; then
      continue
    fi
    if grep -q "^$sha [0-9]* $path\$" <<< "$wanted"; then
      kept+=("$sha $size $path")
    else
      rm -f "$file"
    fi
  done < "$list"
  printf '%s\n' ${kept[@]+"${kept[@]}"} > "$list.new" && mv -f "$list.new" "$list"

  local missing=()
  while read -r sha size path; do
    if [[ ! "$path" =~ $GAME_MAP_PATH_RE ]] || grep -q " $path\$" "$list"; then
      continue
    fi

    file="$own_root/${path%.bz2}"
    while [ "$(jobs -rp | wc -l)" -ge 4 ]; do
      wait -n
    done
    fetch_game_map "$sha" "$path" "$file" &
    missing+=("$sha $path")
  done <<< "$wanted"
  wait

  local entry
  for entry in ${missing[@]+"${missing[@]}"}; do
    read -r sha path <<< "$entry"
    file="$own_root/${path%.bz2}"

    if [ -f "$file.new" ] && [ -e "$file" ] && ! cmp -s "$file.new" "$file"; then
      echo "---Maps: the server's own ${path%.bz2} is set aside as ${file##*/}.own---"
      mv --backup=numbered "$file" "$file.own" || continue
    fi

    # Listed first: a file that is there but not listed counts as the server's own.
    if [ -f "$file.new" ] &&
      printf '%s\n' "$sha $(stat -c %s "$file.new") $path" >> "$list" &&
      mv -f "$file.new" "$file"; then
      echo "---Maps: downloaded ${path%.bz2}---"
    fi
  done
}

# The rotation's maps this server has, one per line, in play order.
playable_game_maps() {
  local own_root="$1"
  local map maps

  read -ra maps <<< "$GAME_MAPS"
  for map in ${maps[@]+"${maps[@]}"}; do
    if [ -e "$own_root/maps/$map.bsp" ] || [ -e "$BASE_SERVER_DIR/$GAME_DIR/maps/$map.bsp" ]; then
      printf '%s\n' "$map"
    fi
  done
}

# server.sh starts this map in place of one the server doesn't have: with no
# map loaded nobody can join, and nothing says why.
START_MAP_FILE=".5stack-start-map"

set_start_map() {
  local own_root="$1"
  local playable="$2"
  local wanted=""
  local map_re=' \+map ([^ ]+) '

  rm -f "$INSTANCE_SERVER_DIR/$START_MAP_FILE"
  if [[ " $EXTRA_GAME_PARAMS " =~ $map_re ]]; then
    wanted="${BASH_REMATCH[1]}"
  fi

  # A workshop path is the engine's to download.
  if [ -z "$wanted" ] || [[ "$wanted" == */* ]] || [ -e "$own_root/maps/$wanted.bsp" ] ||
    [ -e "$BASE_SERVER_DIR/$GAME_DIR/maps/$wanted.bsp" ]; then
    return 0
  fi

  playable="${playable%%$'\n'*}"
  echo "---Maps: ${wanted} is missing, starting on ${playable:-de_dust2}---" >&2
  printf '%s\n' "${playable:-de_dust2}" > "$INSTANCE_SERVER_DIR/$START_MAP_FILE"
}
