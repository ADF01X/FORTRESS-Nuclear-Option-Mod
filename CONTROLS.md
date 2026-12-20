# FORTRESS controls and cockpit guide

[FORTRESS README](README.md)

## Mod shortcuts

| Default | Action | BepInEx setting |
| --- | --- | --- |
| `F9` | Cycle the cockpit radar's **display radius** from 10 to 100 km in 10 km steps. Press again to return to 10 km. | `[Cockpit]` → `RadarRangeKey` |
| `F10` | Open or close the cursor for the cockpit turret panel. | `[Fortress Turrets]` → `ControlPanelKey` |

After the game has run once with the mod, you can change these shortcuts in `BepInEx/config/local.dfb.fortress.cfg`. Close the game before editing the file.

## Turret panel

Enter the cockpit and press `F10`. Each row shows that bank's ammunition and automatic engagement range. Click `AIR`, `MISSILE`, `GROUND` or `SHIP` to allow or exclude that category for the selected row. Use `−` or `+` to adjust the bank's range. Press `F10` again to return to the normal flight cursor state.

| Panel row | Bank |
| --- | --- |
| `THUNDER` | Upper anti-air guns |
| `BLIZZARD` | Lower ground-attack guns |
| `NOSE CIWS` | Forward Rainstorm close-in weapons |
| `TAIL CIWS` | Aft Rainstorm close-in weapons |

Target settings act as filters. A turret still needs a valid target within its firing arc. To fire manually, use the game's weapon selection, targeting and fire controls.

## Game bindings and equipment

| Action | How to use it |
| --- | --- |
| Wing weapons and bay stores | Select the desired group and use your standard fire or release binding. The cockpit stores display shows the installed stores and their counts. |
| Continuous flares | Hold your standard countermeasure binding to release successive flare groups. |
| Landing gear and view | Use your existing in-game bindings. The turret cursor closes when you leave the cockpit. |
| Built-in directional ECM | Eight emitters come fitted and are managed automatically. They have no loadout selection to configure. |

The onboard capacitor stores 10 MJ. Nominal charging power is 250 kW at full throttle and about 83 kW at idle. At full throttle, an empty capacitor takes about 40 seconds to recharge while there is no load on it.

