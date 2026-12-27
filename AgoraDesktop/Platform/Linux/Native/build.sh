#!/bin/sh
set -eu
cd "$(dirname "$0")"
# Local build against the target distribution's stable ABI. Keep host programs
# independent from the managed runtime, and never load GTK3 and GTK4 together.
out=$1
mkdir -p "$out"
build() {
    name=$1; shift
    pkg-config --exists "$@" || { echo "Missing development libraries: $*" >&2; exit 2; }
    flags=""
    if [ "$name" = "controls" ]; then
        flags="-DGDK_VERSION_MIN_REQUIRED=GDK_VERSION_4_0 -DGDK_VERSION_MAX_ALLOWED=GDK_VERSION_4_0"
    fi
    # shellcheck disable=SC2046,SC2086
    "${CC:-cc}" -O2 -std=c11 -Wall -Werror -D_FORTIFY_SOURCE=2 -fstack-protector-strong \
        -fPIE -pie -Wl,-z,relro,-z,now $flags \
        -o "$out/agora-$name.new" "$name.c" $(pkg-config --cflags --libs "$@") -lm
    mv -f "$out/agora-$name.new" "$out/agora-$name"
}
build controls gtk4 x11
build screencast libportal gstreamer-1.0
build preview webkit2gtk-4.1 x11
