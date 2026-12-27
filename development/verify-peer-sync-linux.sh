#!/usr/bin/env bash
# Run a precompiled Android peer test against the Release desktop test process.
# The Android command receives AGORA_SYNC_LAB_DIR in its environment.
set -euo pipefail
if [[ $(uname -s) != Linux || $# -lt 1 || $EUID -eq 0 ]]; then
    echo "Run as a desktop user: bash $0 ANDROID-TEST-COMMAND [ARG ...]" >&2
    exit 2
fi
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)
assembly="$root/Agora.Runtime.Tests/bin/Release/net10.0/Agora.Runtime.Tests.dll"
if [[ ! -f "$assembly" ]]; then
    echo "Build AgoraDesktop.slnx in Release mode first." >&2
    exit 2
fi
# Never point secret-tool at the user's keyring. Start the private bus with a
# clean home, even for services activated by D-Bus before the listener starts.
umask 077
lab=$(mktemp -d /tmp/agora-peer.XXXXXXXXXX)
trap 'rm -rf -- "$lab"' EXIT
mkdir -m 700 "$lab"/{home,run,links}
export AGORA_SYNC_LAB_DIR="$lab/links"
(
    unset DISPLAY WAYLAND_DISPLAY XAUTHORITY DBUS_SESSION_BUS_ADDRESS
    export HOME="$lab/home" XDG_RUNTIME_DIR="$lab/run" GNOME_KEYRING_CONTROL="$lab/run/keyring"
    export XDG_DATA_HOME="$HOME/.local/share" XDG_CONFIG_HOME="$HOME/.config" XDG_CACHE_HOME="$HOME/.cache"
    export AGORA_TEST_LINUX_VAULT=isolated DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
    mkdir -p "$GNOME_KEYRING_CONTROL" "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME"
    exec setsid dbus-run-session -- bash -euo pipefail -c '
        head -c 32 /dev/urandom | base64 |
            gnome-keyring-daemon --control-directory="$GNOME_KEYRING_CONTROL" --unlock --components=secrets >/dev/null
        gnome-keyring-daemon --control-directory="$GNOME_KEYRING_CONTROL" --start --components=secrets >/dev/null
        exec dotnet vstest "$1" --TestCaseFilter:FullyQualifiedName~PeerInteropTests
    ' peer "$assembly"
) >"$lab/desktop.log" 2>&1 &
listener=$!
finish() {
    if kill -0 "$listener" 2>/dev/null; then
        kill -TERM -- "-$listener" 2>/dev/null || true
        wait "$listener" || true
    fi
    tail -n 24 "$lab/desktop.log"
    rm -rf -- "$lab"
}
trap finish EXIT
trap 'exit 130' INT TERM HUP

for _ in {1..300}; do
    [[ ! -s "$AGORA_SYNC_LAB_DIR/invitation" ]] || break
    kill -0 "$listener" 2>/dev/null || break
    sleep 0.1
done
if [[ ! -s "$AGORA_SYNC_LAB_DIR/invitation" ]]; then
    echo "The isolated desktop did not open a pairing window. Check port 39453." >&2
    exit 1
fi
timeout 210 "$@"
wait "$listener"
# A skipped test also returns zero. Only the completed exchange writes this marker.
test -s "$AGORA_SYNC_LAB_DIR/done"
