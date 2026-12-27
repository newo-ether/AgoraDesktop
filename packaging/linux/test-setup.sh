#!/bin/sh
# Exercise a built setup on a disposable desktop account. Never touch the normal profile.
set -eu
umask 077
test "$(id -u)" != 0 || { echo 'Run as a desktop user.' >&2; exit 1; }
setup=$(realpath -- "$1")
test -x "$setup"
lab=$(mktemp -d /tmp/agora-install-test.XXXXXXXXXX)
trap 'rm -rf -- "$lab"' EXIT
trap 'exit 1' HUP INT TERM
export HOME="$lab/home" XDG_DATA_HOME="$lab/home/Data folder" XDG_CONFIG_HOME="$lab/home/config"
export XDG_CACHE_HOME="$lab/cache" XDG_STATE_HOME="$lab/home/state" XDG_RUNTIME_DIR="$lab/run"
export TMPDIR="$lab/tmp"
mkdir -p "$HOME" "$XDG_DATA_HOME/applications" "$XDG_RUNTIME_DIR" "$TMPDIR"
target="$lab/测试 100% & app"
menu="$XDG_DATA_HOME/applications/com.newoether.AgoraDesktop.desktop"
app="$target/AgoraDesktop"

fail() { echo "$*" >&2; exit 1; }
reject() {
    code=0
    timeout 45 "$@" > "$lab/diagnostic" 2>&1 || code=$?
    case "$code" in 1|2) ;; *) cat "$lab/diagnostic" >&2; fail "Unexpected status $code for $*";; esac
}

# Damaged self-extractor, invalid switches, existing files and links must fail closed.
head -c -97 "$setup" > "$lab/short.run"
chmod 700 "$lab/short.run"
reject "$lab/short.run" --yes
reject "$setup" --yes --prefix relative
reject "$setup" --yes --yes
reject "$setup" --yes --prefix "$HOME"
mkdir "$lab/keep"
printf 'untouched\n' > "$lab/keep/note"
ln -s keep "$target"
reject "$setup" --yes --prefix "$target"
test -L "$target"; unlink "$target"
reject "$setup" --yes --prefix "$lab/keep"
test "$(cat "$lab/keep/note")" = untouched
test ! -e "$menu"

# Installation, repeat and upgrade. Keep unrelated state out of the inventory.
mkdir -p "$target" "$XDG_DATA_HOME/AgoraDesktop" "$XDG_DATA_HOME/Filo"
printf 'keep\n' > "$XDG_DATA_HOME/AgoraDesktop/user-test"
printf 'keep\n' > "$XDG_DATA_HOME/Filo/user-test"
"$setup" --yes --prefix "$target"
test -x "$app"
desktop-file-validate "$menu"
cp "$menu" "$lab/launcher"
(cd "$target" && sha256sum --check --quiet AgoraDesktop.files)
"$setup" --install --yes
cmp "$lab/launcher" "$menu"
(cd "$target" && sha256sum --check --quiet AgoraDesktop.files)
reject "$setup" --install --yes --prefix "$lab/other"
test ! -e "$lab/other"

# Keep a changed installation, unexpected entries and an edited launcher intact.
printf 'custom\n' > "$target/extra"
reject "$setup" --uninstall --yes
reject "$setup" --yes
test "$(cat "$target/extra")" = custom
unlink "$target/extra"
mkdir "$target/unknown"
reject "$setup" --uninstall --yes
rmdir "$target/unknown"
mv "$target/agora.png" "$lab/icon"
ln -s "$lab/icon" "$target/agora.png"
reject "$setup" --yes
unlink "$target/agora.png"
mkfifo "$target/agora.png"
reject "$setup" --uninstall --yes
unlink "$target/agora.png"
printf 'changed' > "$target/agora.png"
reject "$setup" --yes
mv -f "$lab/icon" "$target/agora.png"
printf '# edited\n' >> "$menu"
reject "$setup" --uninstall --yes
cp "$lab/launcher" "$menu"
test -x "$app"

# Menu launches use setsid. The application and installer must still share one mutex.
if [ "${2:-}" = --ui ]; then
    export app setup
    xvfb-run -a dbus-run-session -- sh -se <<'UI'
setsid "$app" > "$HOME/app.log" 2>&1 &
pid=$!
trap 'kill -TERM "$pid" 2>/dev/null || true; wait "$pid" || true' EXIT
timeout 30 xdotool search --sync --onlyvisible --all --pid "$pid" --class 'AgoraDesktop' >/dev/null
test "$(ps -o sid= -p "$pid")" != "$(ps -o sid= -p $$)"
for mode in --install --uninstall; do
    code=0
    timeout 45 "$setup" "$mode" --yes > "$HOME/refusal" 2>&1 || code=$?
    test "$code" = 1
    grep -q 'Quit Agora Desktop' "$HOME/refusal"
    test -x "$app"
    kill -0 "$pid"
done
UI
fi

"$app" --uninstall --yes
test ! -e "$menu" && test ! -e "$target" || fail 'Registration or program directory left behind'
test "$(cat "$XDG_DATA_HOME/AgoraDesktop/user-test")" = keep
test "$(cat "$XDG_DATA_HOME/Filo/user-test")" = keep
test -z "$(find "$lab" -name '.agora-installing-*' -o -name '.agora-removing-*' -o -name '.agora-uninstaller-*' -o -name 'agora-setup.*')"
"$setup" --yes
test -x "$HOME/.local/opt/agora-desktop/AgoraDesktop"
"$setup" --uninstall --yes
test ! -e "$menu"
echo 'Linux installer checks passed'
