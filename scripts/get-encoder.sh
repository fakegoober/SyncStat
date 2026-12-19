#!/bin/sh
# Puts the BC7 encoder into Data/encoder/, from where the build copies it into
# the plugin. It comes from penumbra-compress, a separate project.
#
#   scripts/get-encoder.sh DIR
#
# DIR is an unpacked ffxiv-bc7-dll.zip from a penumbra-compress release, or
# dist/ffxiv-bc7-dll after `make dll` in its source.
set -eu
src=${1:?usage: get-encoder.sh DIR (an unpacked ffxiv-bc7-dll folder)}
dest=$(dirname "$0")/../Data/encoder
for f in ffxiv-bc7.dll LICENSES.txt; do
	[ -f "$src/$f" ] || { echo "no $f in $src" >&2; exit 1; }
done
mkdir -p "$dest"
cp "$src/ffxiv-bc7.dll" "$src/LICENSES.txt" "$dest/"
sha256sum "$dest/ffxiv-bc7.dll"
