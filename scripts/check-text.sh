#!/usr/bin/env bash
# Checks in the running game that every fixed text in SyncStat's game-style windows fits its place.
# Builds the plugin with a check that opens both windows for about two seconds and measures each
# text with the game's own renderer, prints the result from Dalamud's log, then builds normally
# again. SyncStat must be loaded as a dev plugin with automatic reloading.
set -euo pipefail
cd "$(dirname "$0")/../SyncStat"
log="${DALAMUD_LOG:-$HOME/.xlcore/logs/dalamud.log}"
trap 'dotnet build -c Release --nologo -v q' EXIT
from=$(($(stat -c %s "$log") + 1))
new() { tail -c "+$from" "$log" | grep -a '\[SyncStat\]' || true; }
dotnet build -c Release --nologo -v q -p:CheckText=true
for _ in $(seq 40); do
  sleep 1
  if new | grep -q 'Text check done\|Text check skipped'; then break; fi
done
out="$(new)"
echo "$out" | grep -E 'Text (check skipped|does not fit)' || true
grep -q 'Text check done' <<<"$out" || { echo "The check did not run. Is the game open and SyncStat loaded?" >&2; exit 1; }
echo "$(grep -c 'DBG.*Text [0-9]* of' <<<"$out") texts measured, $(grep -c 'Text does not fit' <<<"$out") too long"
! grep -q 'Text does not fit' <<<"$out"
