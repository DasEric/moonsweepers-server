#!/bin/bash
# Prepares the game, then runs the server until it is stopped. Everything is kept in /home/container.
#
#   (no argument)   run the server
#   login           sign in to Steam once and download the game (asks for password and Steam Guard code)
#   update          download the newest version of the game
#
# STEAM_USER   Steam account that owns the game; not needed if the game files are in "game" (or mounted to /game)
# AUTO_UPDATE  1 = look for game updates at every start
# CPUS         how many processor cores the server may use (default 6)
# MOON_...     every setting of server.cfg, for example MOON_PASSWORD
set -u
H=/home/container; GAME=$H/game; APP=5335510
export HOME=$H USER=container
say() { echo "[moonserver] $*"; }
fail() { say "ERROR: $*"; exit 1; }
if [ "$(id -u)" = 0 ]; then
  # A folder that Docker created belongs to root. The server itself never runs as root.
  [ "$(stat -c %u "$H")" = "$(id -u container)" ] || chown -R container:container "$H" || fail "$H could not be given to the user \"container\""
  [ -d "$H/import" ] && chown -R container:container "$H/import" # worlds copied in with "docker cp"
  exec setpriv --reuid container --regid container --init-groups "$0" "$@"
fi
cd "$H" 2> /dev/null && [ -w . ] || fail "$H is not writable for user $(id -u)"
[ -s "$H/.machine-id" ] || tr -d - < /proc/sys/kernel/random/uuid > "$H/.machine-id"

# ---- Game files ----

# Steam's own "password:" has no line break, and Pterodactyl only shows complete lines. While Steam waits for the password,
# the terminal doesn't echo what is typed; that is the moment to say so.
ask_for_password() {
  local hidden=0
  while sleep 0.3; do
    case "$(stty -a 2> /dev/null)" in
      *" -echo "*) [ $hidden = 1 ] || { echo; say ">>> Type your Steam password now and press Enter. It will not be shown here. <<<"; }; hidden=1 ;;
      *) hidden=0 ;;
    esac
  done
}
steam() {
  local hint= code
  [ -n "${STEAM_USER:-}" ] || fail "STEAM_USER is not set"
  mkdir -p "$H/steamcmd" "$GAME"
  [ -x "$H/steamcmd/steamcmd.sh" ] || cp -r /opt/steamcmd/. "$H/steamcmd/"
  [ -t 0 ] && { ask_for_password <&0 & hint=$!; }
  "$H/steamcmd/steamcmd.sh" "$@" +@sSteamCmdForcePlatformType windows +force_install_dir "$GAME" +login "$STEAM_USER" +app_update $APP validate +quit
  code=$?
  [ -n "$hint" ] && { kill $hint; wait $hint; } 2> /dev/null
  return $code
}
complete() { [ -f "$1/MoonSweepers.exe" ] && [ -f "$1/GameAssembly.dll" ] && [ -d "$1/MoonSweepers_Data" ]; }

case "${1:-}" in
  login) steam || fail "Steam did not finish. Please try again."; complete "$GAME" || fail "the game was not downloaded"; say "Done. You can start the server now."; exit 0 ;;
  update) steam +@ShutdownOnFailedCommand 1 +@NoPromptForPassword 1 || fail "the update did not work, please sign in again with: login"; exit 0 ;;
esac

if ! complete "$GAME" && complete /game; then
  say "Copying the game from /game ..."
  mkdir -p "$GAME" && cp -r /game/. "$GAME/" || fail "the game could not be copied"
fi
if ! complete "$GAME"; then
  # Password and Steam Guard code are asked by Steam itself, here in the console. They are not stored by this script.
  [ -n "${STEAM_USER:-}" ] || fail "no game files. Set STEAM_USER, or put the game folder \"Moon Sweepers\" into \"game\"."
  say "Downloading the game. Steam will ask for your password and then for Steam Guard (code, or confirm in the Steam app)."
  steam || fail "Steam did not finish. Please check your user name and password and try again."
  complete "$GAME" || fail "the game was not downloaded. Does the account own Moon Sweepers?"
elif [ "${AUTO_UPDATE:-0}" = 1 ] && [ -n "${STEAM_USER:-}" ]; then
  say "Looking for game updates ..."
  steam +@ShutdownOnFailedCommand 1 +@NoPromptForPassword 1 < /dev/null || say "The update did not work, continuing with the installed version."
fi

# ---- Mod and settings ----

want="$(cat /opt/VERSION) $(cksum < /opt/moonserver/BepInEx/plugins/MoonDedicated/MoonDedicated.dll)"
if [ "$(cat "$GAME/.moonserver" 2>/dev/null)" != "$want" ] || [ ! -f "$GAME/winhttp.dll" ]; then
  rm -rf "$GAME/BepInEx/core" "$GAME/BepInEx/plugins" "$GAME/BepInEx/patchers" "$GAME/dotnet"
  cp -r /opt/moonserver/. "$GAME/" && cp /opt/dxvk/x64/d3d11.dll /opt/dxvk/x64/dxgi.dll "$GAME/" || fail "the mod could not be installed (disk full?)"
  echo "$want" > "$GAME/.moonserver"
fi
[ -f server.cfg ] || cp /opt/moonserver.cfg server.cfg
[ -f .pteroignore ] || printf 'game\nsteamcmd\nSteam\n.wine\n.steam\nlogs\n' > .pteroignore
mkdir -p logs data import backups mods
# Further mods. The copy is made anew on every start, so an update of the server doesn't lose them.
rm -rf "$GAME/BepInEx/plugins/mods" && cp -r mods "$GAME/BepInEx/plugins/" || fail "the folder \"mods\" could not be copied (disk full?)"
[ -z "$(ls -A mods)" ] || say "Additional mods: $(ls mods | sed 's/$/,/' | tr '\n' ' ' | sed 's/, $//')"
# Pterodactyl assigns the port.
[ -n "${SERVER_PORT:-}" ] && export MOON_PORT=$SERVER_PORT
export MOON_SYSTEM_LANGUAGE=${MOON_SYSTEM_LANGUAGE:-en}

# ---- Wine ----

export WINEPREFIX=$H/.wine WINEDEBUG=-all WINEDLLOVERRIDES='mscoree=;mshtml=;winemenubuilder.exe=;winhttp=n,b;d3d11,dxgi=n' DISPLAY=:0
export XDG_RUNTIME_DIR=/tmp/run VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.json LP_NUM_THREADS=2 DXVK_LOG_LEVEL=none
[ -f "$VK_DRIVER_FILES" ] || VK_DRIVER_FILES=$(ls /usr/share/vulkan/icd.d/lvp_icd*.json | head -1)
mkdir -p -m 700 $XDG_RUNTIME_DIR; mkdir -p -m 1777 /tmp/.X11-unix; rm -f /tmp/.X0-lock
Xvfb :0 -screen 0 640x480x24 -nolisten tcp > /dev/null 2>&1 & xvfb=$!
# With many cores Unity and .NET start more threads than Pterodactyl allows.
first_cores() { # "0-3,8" 2 -> 0,1
  local IFS=, range i n=0 out=
  for range in $1; do for ((i=${range%-*}; i<=${range#*-} && n<$2; i++, n++)); do out+=,$i; done; done
  echo "${out#,}"
}
keep=$(first_cores "$(taskset -cp $$ | sed 's/.*: //')" "${CPUS:-6}")
taskset -cp "$keep" $$ > /dev/null
if [ ! -f "$WINEPREFIX/.ready" ]; then
  say "Setting up Wine, this happens only once ..."
  rm -rf "$WINEPREFIX"
  timeout 300 wineboot -u > /dev/null 2>&1; wineserver -w
  [ -f "$WINEPREFIX/system.reg" ] || fail "Wine could not be set up"
  touch "$WINEPREFIX/.ready"
fi

# ---- Run ----

pipe=/tmp/console; rm -f $pipe; mkfifo $pipe; exec 3<> $pipe
stopping=0; server=
stop() { stopping=1; say "Stopping, the world is being saved ..."; echo stop >&3; }
trap stop TERM INT
# The console of the container goes to the server. "stop" also ends this script.
( while IFS= read -r line; do printf '%s\n' "$line" >&3; case "${line#/}" in stop|stopp|exit|quit|beenden) touch /tmp/stopping ;; esac; done ) <&0 &
reader=$!
finish() { kill $reader $xvfb 2> /dev/null; timeout 10 wineserver -k 2> /dev/null; exit "$1"; }

killed() { sed -n 's/^oom_kill //p' /sys/fs/cgroup/memory.events 2> /dev/null; } # how often Linux ended something here because the memory was full
fails=0; again=0; workers=$(( $(nproc) - 1 )); [ $workers -lt 1 ] && workers=1; export MOON_CAN_RESTART=1
while :; do
  rm -f /tmp/stopping; began=$SECONDS; before=$(killed)
  # Both logs start over with the server. The previous ones stay, they show why it crashed.
  [ -s logs/unity.log ] && mv -f logs/unity.log logs/unity-previous.log
  [ -s "$GAME/BepInEx/LogOutput.log" ] && cp "$GAME/BepInEx/LogOutput.log" logs/LogOutput-previous.log
  say "Starting, this usually takes one to two minutes (longer the first time) ..."
  ( cd "$GAME" && exec wine MoonSweepers.exe -batchmode -force-d3d11 -screen-width 320 -screen-height 180 -screen-fullscreen 0 -job-worker-count $workers \
      -logFile 'Z:\home\container\logs\unity.log' -moondedicated 'Z:\home\container\server.cfg' ) <&3 > >(exec sed -u -e 's/\r$//' -e '/^\[UnityMemory\]/d' -e '/^ *"memorysetup-/d') 2> /dev/null & # the pipe also keeps Wine from taking over the terminal
  server=$!
  while kill -0 $server 2> /dev/null; do
    wait $server 2> /dev/null; code=$?
    if [ $stopping = 1 ]; then
      for i in $(seq 80); do kill -0 $server 2> /dev/null || break; sleep 1; done
      kill -9 $server 2> /dev/null; wait $server 2> /dev/null; code=0; break
    fi
  done
  [ $stopping = 1 ] || [ -f /tmp/stopping ] || [ "$code" = 0 ] && { say "Stopped."; finish 0; }
  [ "$code" = 45 ] && { say "ERROR: the port is already in use"; finish 45; }
  [ "$code" = 10 ] && { say "ERROR: this world can't run, see above"; finish 10; }
  [ "$code" = 20 ] && { say "ERROR: the server mod does not match this game version. Please update the image."; finish 20; }
  if [ "$code" = 42 ]; then # the server asks for it: first start, or a lot of memory in use
    if [ $((SECONDS - began)) -gt 600 ]; then again=0; else again=$((again + 1)); fi
    [ $again -ge 2 ] && export MOON_CAN_RESTART=0 # never in circles
    timeout 10 wineserver -k 2> /dev/null; continue
  fi
  why="code $code"; [ "$(killed)" != "$before" ] && why="out of memory, please give the server more"
  [ $((SECONDS - began)) -gt 600 ] && fails=0
  fails=$((fails + 1))
  [ $fails -ge 3 ] && { say "ERROR: the server crashed three times in a row ($why). See logs/unity.log and game/BepInEx/LogOutput.log"; finish 1; }
  say "The server crashed ($why). Restarting in 10 seconds ..."
  timeout 10 wineserver -k 2> /dev/null; sleep 10
done
