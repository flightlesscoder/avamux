#!/usr/bin/env bash
# Runs a command inside a KWin of its own (kwin_wayland --virtual: drawing to memory, with its own Xwayland), on a
# private D-Bus, so the app's windows open there and nothing appears on your screen. Returns the command's exit code.
#
#   scripts/virtual-kwin.sh [--socket NAME] [--size 1600x1000] [--] COMMAND [ARGS...]
#
# Inside, COMMAND gets WAYLAND_DISPLAY, DISPLAY (Xwayland) and the private DBUS_SESSION_BUS_ADDRESS. Other
# variables pass through: set XDG_CONFIG_HOME to give KWin a config of its own (your own shortcuts apply otherwise).
#
# Why not plain `dbus-run-session -- kwin_wayland --virtual …`: on a private bus, the session's portal client starts
# a second Flatpak document portal (org.freedesktop.portal.Documents). That portal takes over the desktop's
# /run/user/<uid>/doc, and when the private bus goes away it unmounts it, which breaks every Flatpak app on the real
# desktop. Here the private bus is given a service file that answers that name with /bin/false, so no second
# portal starts; the desktop's own bus is not touched. Helpers the private bus starts (portals, the secret service)
# would outlive it, so they are stopped when the session ends.
set -euo pipefail

socket="virtual-kwin-$$"
size="1600x1000"
while [[ $# -gt 0 ]]; do
  case "$1" in
    --socket) socket="$2"; shift 2 ;;
    --size) size="$2"; shift 2 ;;
    --) shift; break ;;
    -h|--help) sed -n '2,16p' "$0"; exit 0 ;;
    *) break ;;
  esac
done
[[ $# -gt 0 ]] || { echo "usage: $0 [--socket NAME] [--size WxH] [--] COMMAND [ARGS...]" >&2; exit 2; }
command -v kwin_wayland > /dev/null || { echo "kwin_wayland is not installed" >&2; exit 127; }
command -v dbus-run-session > /dev/null || { echo "dbus-run-session is not installed" >&2; exit 127; }

scratch="$(mktemp -d "${TMPDIR:-/tmp}/virtual-kwin.XXXXXX")"
services="$scratch/data/dbus-1/services"
mkdir -p "$services"
# A service file in the user's data folder comes before the system's, for this bus only.
printf '[D-BUS Service]\nName=org.freedesktop.portal.Documents\nExec=/bin/false\n' > "$services/org.freedesktop.portal.Documents.service"

# The session: notes its bus, then runs the command with the caller's own XDG_DATA_HOME back.
{
  echo '#!/usr/bin/env bash'
  echo "echo \"\$DBUS_SESSION_BUS_ADDRESS\" > $(printf '%q' "$scratch/bus")"
  echo "cd $(printf '%q' "$PWD")"
  if [[ -n "${XDG_DATA_HOME+set}" ]]; then echo "export XDG_DATA_HOME=$(printf '%q' "$XDG_DATA_HOME")"; else echo 'unset XDG_DATA_HOME'; fi
  printf '%q ' "$@"; echo
  echo "echo \$? > $(printf '%q' "$scratch/status")"
} > "$scratch/session"
chmod +x "$scratch/session"

doc="/run/user/$(id -u)/doc"
mounted_before="$(findmnt -n -o FSTYPE "$doc" 2> /dev/null || true)"

XDG_DATA_HOME="$scratch/data" dbus-run-session -- kwin_wayland --virtual --xwayland --socket "$socket" \
  --width "${size%x*}" --height "${size#*x}" --no-lockscreen --exit-with-session "$scratch/session" \
  2> >(grep -v -E "^kwin|xkbcomp|^> |XKEYBOARD|Errors from xkbcomp|^$" >&2) || true

# Stop what the private bus started and left behind (their bus is gone, so nothing else will).
bus="$(cat "$scratch/bus" 2> /dev/null || true)"
if [[ -n "$bus" ]]; then
  for p in $(pgrep -u "$(id -u)" || true); do
    [[ "$p" == "$$" ]] && continue
    if tr '\0' '\n' < "/proc/$p/environ" 2> /dev/null | grep -qxF "DBUS_SESSION_BUS_ADDRESS=$bus"; then kill "$p" 2> /dev/null || true; fi
  done
fi

if [[ -n "$mounted_before" && -z "$(findmnt -n -o FSTYPE "$doc" 2> /dev/null || true)" ]]; then
  echo "warning: $doc is no longer mounted (Flatpak apps need it): systemctl --user restart xdg-document-portal.service" >&2
fi

code="$(cat "$scratch/status" 2> /dev/null || echo 1)"
rm -rf "$scratch"
exit "$code"
