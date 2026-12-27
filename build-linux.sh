#!/bin/sh
# Release packaging is separate from local installation and publishing.
set -eu
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd -P)
exec python3 -B "$here/packaging/linux/build.py" "$@"
