# FORTRESS Heavy Bomber — Nuclear Option Mod

**Nuclear Option · v0.1.2 Single-Player Public Test · Source Available**

[Browse the C# source](src/Fortress) · [Controls and cockpit guide](CONTROLS.md) · [Build from source](BUILD.md) · [Credits](ASSET_CREDITS.md)

[Download v0.1.2 and its source archive](https://github.com/ADF01X/FORTRESS-Nuclear-Option-Mod/releases/tag/v0.1.2)

## AI assistance

AI was used extensively for plugin development, build automation, model geometry refinement and visual asset iteration. The mod author created the initial aircraft model, directed the design and chose the liveries, loadouts and presentation.

FORTRESS is a playable heavy bomber for Nuclear Option, inspired by the aircraft in Dima Fedotov's short film *Last Day of War*. This modernized flying fortress was designed to break through enemy defenses head-on. It takes off from a runway and has six propfan nacelles. You can configure the central bay and wing stores separately and manage four turret banks from the cockpit. [Original short film](https://www.youtube.com/watch?v=05z4Qj6DH64)

![FORTRESS trailing six contrails over a cloud deck with the moon above](moonlit-contrails.png)

## Features

- **Sixteen turrets** — Thunder anti-air guns, Blizzard ground-attack guns and separate nose and tail Rainstorm CIWS banks. Each bank has its own automatic target filters and engagement range.
- **Central bay and wing stores** — The central bay holds up to eight stores and has FORTRESS nuclear and cluster options. The wings have eight selectable hardpoints. Available stores depend on the mission and installed content.

## Quick controls

| Control | In-game action |
| --- | --- |
| `F9` in the cockpit | Cycle the radar **display radius** from 10 to 100 km in 10 km steps. |
| `F10` in the cockpit | Toggle the turret panel cursor to select target categories and adjust automatic engagement range for each bank. |

## Installation and feedback

Requires **Nuclear Option 0.35 for Windows** and **BepInEx 5**. Download `FORTRESS_0.1.2.dll` from the Release assets and place it in `BepInEx/plugins`, or extract `FORTRESS_0.1.2.zip` beside `NuclearOption.exe`. Install one copy of the DLL and remove the previous version before upgrading. Blueprinter and compatible weapon packs are optional for extra stores.

`FORTRESS_0.1.2_Source.zip` contains the matching source tree and [build instructions](BUILD.md).

This release runs in single-player. The plugin blocks network hosting and joining while it is loaded. To play online, remove or disable the FORTRESS DLL and restart the game.

Feedback on handling, cockpit readability, automatic turret behavior and loadout availability is welcome. When reporting an issue, include the game version, mission or map, enabled mods, reproduction steps and the relevant BepInEx log entries.

> [!CAUTION]
>
> ## **This development build is extremely unbalanced. Use with caution.**

## Film reference and initial CAD model

The top panel is a frame from *Last Day of War*. The three panels below it are the author's original CATIA views, showing the initial airframe and its six propfan nacelles. The author selected distinct airfoil profiles for its different lifting surfaces. Later development refined the geometry and added the in-game details.

![A frame from Last Day of War above three views of the author's initial CATIA model](initial-model-comparison.jpg)

## Gallery

![FORTRESS leaving long contrails above the clouds](cloudtop-contrails.png)

![FORTRESS airframe in the Ice Contour livery](ice-contour-overview.png)
