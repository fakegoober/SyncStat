# SyncStat

see how heavy the players around you are on your graphics card, and what your own character costs them.

it uses the numbers PlayerSync and Lightless already work out (graphics memory and triangles) and shows them in one
window.

![icon](Data/icon.png)

## how to install

1. in game, type `/xlsettings` in chat
2. open the **experimental** tab
3. under **custom plugin repositories**, paste this link:

```
https://raw.githubusercontent.com/fakegoober/dalamud-plugins/main/repo.json
```

4. click the **+** button, then the save button
5. type `/xlplugins`, search for **SyncStat** and click **install**

## how to use

type `/syncstat`.

- **live:** the synced players you can see, heaviest first
- **me:** what your own character costs, by item, mod, texture and model (needs Penumbra)
- **duplicates:** for people synced by both PlayerSync and Lightless. it can pause them in PlayerSync so they're only
  loaded once. this is off until you turn it on. the other person can see that you paused them

## good to know

- it saves stats to files on your computer. no names, character ids or file paths go in them. you can turn recording off
- it doesn't send those files anywhere
- it isn't in the official plugin list, because plugins there can't read another plugin's internals
- a **compress** tab that shrinks large mod textures is in the source code, but not in the download yet

## more

building it, how it works and what it records: [technical notes](docs/technical.md)

## credits and licence

- game-style window: [KamiToolKit](https://github.com/MidoriKami/KamiToolKit) (AGPL-3.0)
- texture compression: bc7e from [bc7enc_rdo](https://github.com/richgel999/bc7enc_rdo)

AGPL-3.0-or-later.
