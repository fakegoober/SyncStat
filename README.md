# SyncStat

see how heavy the players around you are on your graphics card, and what your own character costs them.

## what it does

- **live:** the synced players you can see, heaviest first
- **me:** what your own character costs, by item, mod, texture and model (needs Penumbra)
- **duplicates:** finds people synced by both PlayerSync and Lightless. it can pause them in one, so they only load once
- **compress:** makes the uncompressed textures of your own mods smaller. it keeps the originals, so you can undo it

## install

1. type `/xlsettings` in game, open **Experimental** and add this link under **Custom Plugin Repositories**:

```
https://raw.githubusercontent.com/fakegoober/dalamud-plugins/main/repo.json
```

2. click **+**, then save
3. type `/xlplugins`, search for **SyncStat** and install it

you need PlayerSync or Lightless.

`/syncstat` opens it.

## good to know

- pausing duplicates is off until you turn it on. the other person can see that you paused them.
- it saves stats to files on your computer, without names, character ids or file paths, and doesn't send them anywhere.
  you can turn that off.
- how it works and what it records: [technical notes](docs/technical.md)

## license

AGPL-3.0-or-later. the game-style window uses [KamiToolKit](https://github.com/MidoriKami/KamiToolKit) (AGPL-3.0), texture
compression is bc7e from [bc7enc_rdo](https://github.com/richgel999/bc7enc_rdo).
