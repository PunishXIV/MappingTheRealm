<p align="center">
  <img src="icon_punish.png" alt="MappingTheRealm icon" width="160">
</p>

# MappingTheRealm

MappingTheRealm (MTR) is a [Dalamud](https://github.com/goatcorp/Dalamud) plugin for Final Fantasy XIV, made by [Knightmore](https://github.com/Knightmore) for [Puni.sh](https://puni.sh/). It plans routes and moves your character along them, handling walking and flying within a zone as well as travel between territories, housing wards and worlds.

## Features

- **Local navigation.** Walk or fly to coordinates, your target or the map flag. Jumps and drops are on by default and can be turned off.
- **World travel.** Combine teleports, Aethernet, zone exits and other transport in one route. Compare the estimated time and gil before you leave.
- **Housing and World Visit.** Travel to a ward or plot, or request a visit to another world.
- **Tools.** Travel, preview or save an address with a click on the game map. Mark areas to avoid.
- **Exploration.** Find undiscovered map regions, aether currents, sightseeing vistas and locked transport.
- **Fishing.** Find reachable fishing stands and travel to them.
- **Quest guidance.** Travel to a quest objective, or follow directions while you move yourself.
- **Plugin integration.** Other plugins can use MTR through a typed IPC client. A bridge supports many existing vnavmesh integrations during the migration phase.

The interface is available in English, German, French, Japanese, Korean, and Simplified and Traditional Chinese.

## Installation

1. Enter `/xlsettings` in game and open the **Experimental** tab.
2. Add `https://love.puni.sh/ment.json` under **Custom Plugin Repositories**, then save.
3. Enter `/xlplugins`, search for **MappingTheRealm** and install it.

If you use vnavmesh, consider disabling it. MTR provides the legacy vnavmesh IPC channels only while vnavmesh is disabled or absent.

## Quick start

1. Enter `/mtr` to open the main window. The setup wizard opens on first installation.
2. Let MTR build navigation data for the current zone. The first build of a zone can take a while. Later visits use the cache.
3. Place a map flag and enter `/mtr flag` to travel there.
4. Enter `/mtr stop` to cancel at any time.

## Commands

| Command | Action |
| --- | --- |
| `/mtr` | Open or close the main window |
| `/mtr find [text]` | Search destinations and saved addresses |
| `/mtr flag` | Travel to the map flag |
| `/mtr address <number>` | Travel to a saved address |
| `/mtr interactable <base ID>` | Travel into interaction range of the nearest NPC or object with this base ID |
| `/mtr <district> <ward> [plot]` | Travel to a housing ward or plot |
| `/mtr <world>` | Request a World Visit |
| `/mtr travelplan <territory> [X Y Z]` | Preview a route without moving |
| `/mtr movetarget`, `/mtr flytarget` | Walk or fly to the current target |
| `/mtr moveflag`, `/mtr flyflag` | Walk or fly to the map flag in the current zone |
| `/mtr stop` | Stop travel and local movement |

## For plugin developers

Copy [`MappingTheRealmIpc.cs`](IPC/MappingTheRealmIpc.cs) and [`MovementOptions.cs`](IPC/MovementOptions.cs) into your plugin. The client depends only on Dalamud.

```csharp
var navigator = new MappingTheRealmIpc(pluginInterface);

if (navigator.IsAvailable)
    await navigator.PathToAsync(territoryId, position, cancellationToken);
```

## Building from source

You need Windows, the .NET 10 SDK and the Dalamud API 15 development files. Set `DALAMUD_HOME` if they are not in the default XIVLauncher folder.

```powershell
dotnet build MappingTheRealm/MappingTheRealm.csproj -c Release -p:Platform=x64
```

Load `MappingTheRealm/bin/x64/Release/MappingTheRealm.dll` as a development plugin. A rebuild can reload the plugin in a running game.

### Repository layout

| Path | Contents |
| --- | --- |
| `MappingTheRealm/` | Dalamud plugin: interface, movement, flight navigation and game integration |
| `MappingTheRealm.Core/` | Ground mesh, path search and jump generation, independent of the game |
| `MappingTheRealm.WorldTravel/` | Travel graph and bundled travel data |
| `IPC/` | Client files for other plugins |

## Reporting a problem

Open **Travel > Overview** and choose **Save diagnostic report**. MTR saves a local JSON file and sends nothing. Review the file, then attach it to your report with the plugin version, the zone and what you expected to happen.

## Credits

MappingTheRealm began as a fork of [vnavmesh](https://github.com/awgil/ffxiv_navmesh) by Andrew Gilewsky (awgil) and its contributors. It has since been mostly rewritten, with many additional features. Thanks to Andrew for laying the foundation of navigation in this game.

## License

MappingTheRealm is licensed under the [GNU AGPL v3.0](LICENSE).

MappingTheRealm is an unofficial project and is not affiliated with Square Enix.
