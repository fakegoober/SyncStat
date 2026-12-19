#!/usr/bin/env bash
# Verifies every internal member SyncStat reads or calls still exists in the installed
# PlayerSync, Lightless and Dalamud DLLs. Run it after any of them updates, before
# launching the game. Read-only: it only decompiles type signatures into a temp dir.
#
# Usage: scripts/check-bindings.sh
# Needs: ilspycmd (~/.dotnet/tools/ilspycmd)
set -uo pipefail

ILSPY="${ILSPY:-$HOME/.dotnet/tools/ilspycmd}"
PLUG="$HOME/.xlcore/installedPlugins"
DALAMUD="$HOME/.xlcore/dalamud/Hooks/dev/Dalamud.dll"

latest() { ls -d "$PLUG/$1"/*/ 2>/dev/null | sort -V | tail -1; }
PS_DIR="$(latest MareSempiterne)"; LL_DIR="$(latest LightlessSync)"
PS_DLL="${PS_DIR}MareSempiterne.dll"; PS_API="${PS_DIR}MareSynchronos.API.dll"
LL_DLL="${LL_DIR}LightlessSync.dll";  LL_API="${LL_DIR}LightlessSync.API.dll"

tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
fail=0

# check <dll> <type full name> <regex that must appear in the decompiled type> <label>
check() {
  local dll="$1" type="$2" re="$3" label="$4"
  local out="$tmp/$(echo "$dll$type" | md5sum | cut -c1-12).cs"
  [ -s "$out" ] || "$ILSPY" -t "$type" "$dll" >"$out" 2>/dev/null
  if [ ! -s "$out" ] || grep -q 'Could not find type' "$out"; then
    printf '  MISSING TYPE  %-55s (%s)\n' "$type" "$label"; fail=1; return
  fi
  if grep -Eq "$re" "$out"; then
    printf '  ok            %-55s %s\n' "$type" "$label"
  else
    printf '  MISSING       %-55s %s   (looked for /%s/)\n' "$type" "$label" "$re"; fail=1
  fi
}

echo "Dalamud ($DALAMUD)"
check "$DALAMUD" 'Dalamud.Service`1' 'public static T Get\(\)' 'Service<T>.Get()'
check "$DALAMUD" 'Dalamud.Plugin.Internal.PluginManager' 'IEnumerable<LocalPlugin> InstalledPlugins' 'InstalledPlugins'
check "$DALAMUD" 'Dalamud.Plugin.Internal.Types.LocalPlugin' 'string InternalName' 'InternalName'
check "$DALAMUD" 'Dalamud.Plugin.Internal.Types.LocalPlugin' 'bool IsLoaded' 'IsLoaded'
check "$DALAMUD" 'Dalamud.Plugin.Internal.Types.LocalPlugin' 'Version EffectiveVersion' 'EffectiveVersion'
check "$DALAMUD" 'Dalamud.Plugin.Internal.Types.LocalPlugin' 'object\? instance;' 'private field instance'

echo "PlayerSync ($PS_DIR)"
check "$PS_DLL" 'MareSynchronos.Plugin' 'IHost _host' 'Plugin._host'
check "$PS_DLL" 'MareSynchronos.PlayerData.Pairs.PairManager' 'ConcurrentDictionary<UserData, Pair> _allClientPairs' 'PairManager._allClientPairs'
for m in 'long LastAppliedApproximateVRAMBytes' 'long LastAppliedDataTris' 'long LastAppliedDataBytes' \
         'bool IsVisible' 'bool IsPaused' 'bool IsDirectlyPaired' 'string\? PlayerName' 'UserData UserData' 'nint Address'; do
  check "$PS_DLL" 'MareSynchronos.PlayerData.Pairs.Pair' "public $m\b" "Pair.${m##* }"
done
check "$PS_API" 'MareSynchronos.API.Data.UserData' 'string UID' 'UserData.UID'
echo " PlayerSync actions (Duplicates tab)"
check "$PS_DLL" 'MareSynchronos.Services.Mediator.MareMediator' 'public void Publish<T>\(T message\)' 'MareMediator.Publish<T>'
check "$PS_DLL" 'MareSynchronos.Services.Mediator.PauseMessage' 'PauseMessage\(UserData UserData, PauseReason Reason, PauseDuration\? PauseDuration\)' 'PauseMessage(UserData, PauseReason, PauseDuration?)'
check "$PS_DLL" 'MareSynchronos.Services.Mediator.UnPauseMessage' 'UnPauseMessage\(UserData UserData, bool Notification\)' 'UnPauseMessage(UserData, bool)'
check "$PS_DLL" 'MareSynchronos.MareConfiguration.Models.PauseReason' '\bManual\b' 'PauseReason.Manual'
check "$PS_DLL" 'MareSynchronos.MareConfiguration.Models.PauseDuration' 'ThirtyMinutes = 30' 'PauseDuration.ThirtyMinutes'
check "$PS_DLL" 'MareSynchronos.Services.ServerConfiguration.ServerConfigurationManager' 'Dictionary<string, DateTimeOffset> GetPendingPausedPairUIDs\(\)' 'GetPendingPausedPairUIDs()'

echo "Lightless ($LL_DIR)"
check "$LL_DLL" 'LightlessSync.Plugin' 'PluginLifecycle _lifecycle' 'Plugin._lifecycle'
check "$LL_DLL" 'LightlessSync.PluginLifecycle' 'IHost\? _host' 'PluginLifecycle._host'
check "$LL_DLL" 'LightlessSync.PlayerData.Pairs.PairManager' 'IEnumerable<Pair> EnumeratePairs\(\)' 'PairManager.EnumeratePairs()'
for m in 'long LastAppliedApproximateVRAMBytes' 'long LastAppliedApproximateEffectiveVRAMBytes' 'PairTriangleMetrics\? Triangles' \
         'long LastAppliedDataBytes' 'bool IsVisible' 'bool IsPaused' 'bool IsDirectlyPaired' 'string\? PlayerName' 'UserData UserData' 'nint PlayerCharacter'; do
  check "$LL_DLL" 'LightlessSync.PlayerData.Pairs.Pair' "public $m\b" "Pair.${m##* }"
done
check "$LL_DLL" 'LightlessSync.PlayerData.Pairs.PairTriangleMetrics' 'long Active, long\? BeforeDecimation' 'PairTriangleMetrics(Active, BeforeDecimation)'
check "$LL_API" 'LightlessSync.API.Data.UserData' 'string UID' 'UserData.UID'
echo " Lightless actions (Duplicates tab)"
check "$LL_DLL" 'LightlessSync.PlayerData.Pairs.Pair' 'public void ApplyLastReceivedData\(bool forced = false\)' 'Pair.ApplyLastReceivedData(bool)'

echo
if [ $fail -eq 0 ]; then
  echo "All bindings present. Update TestedVersion in Bindings/MareFamilySources.cs if a version changed."
else
  echo "Some bindings moved. Decompile the type named above (ilspycmd -t <Type> <dll>), find the new name,"
  echo "then fix Bindings/MareFamilySources.cs (or PluginLocator.cs for Dalamud), this script, and README.md."
fi
exit $fail
