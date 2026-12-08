# SE2 Build Planner

A free Space Engineers 2 plugin that brings back the Space Engineers 1 style build planner: right-click
the blocks you still have to build, then craft and collect their parts from anywhere on your conveyor
network.

> **Experimental.** This is an unofficial prototype, not made or checked by Keen Software House. Back up
> your world before using it.

## What it does

- **Plan blocks.** Right-click an unfinished or projected block to add its missing parts to your plan.
  Every planned block is listed down the left of the screen. There is no block limit.
- **Craft what's missing.** Shift + right-click any connected block to queue crafting for parts that
  aren't already in storage or being made. If another craft will use up parts your plan needs, extra ones
  are ordered.
- **Keep your plan.** It's saved whenever the game saves and comes back when you load that save.
- **Collect parts.** Right-click a connected block to move planned parts into your inventory.
- **Store everything.** Alt + right-click a connected block to send what you're carrying to storage
  across the network, not only into the block you clicked.
- **Edit the plan.** Press Tab and click the × next to a block to remove it.

**Not the same as [LW Build Planner](https://github.com/lwolf1965/LW-Build-Planner).** That one plans builds and
blueprints from the G menu and manages the crafting orders. This one works on the blocks in front of you, and
collects and stores the parts too.

## Controls

Hold a welder, a grinder or nothing.

| Input | Looking at | What happens |
|---|---|---|
| Right-click | Unfinished or projected block | Adds it to the plan |
| Right-click with an area welder | Unfinished or projected block | Adds every unfinished and projected block in the welder's area |
| Ctrl + right-click | Projection | Adds the whole projection |
| Shift + right-click | Finished block on a conveyor network | Queues crafting for missing parts |
| Right-click | Finished block on a conveyor network | Takes planned parts from storage |
| Alt + right-click | Finished block on a conveyor network | Stores your items (works with any tool in hand) |
| Ctrl + Shift + right-click | Any block | Clears the plan |
| Tab, then click × | The list on the left | Removes one block |
| Tab, then drag the list's title | The list | Moves the list. It stays where you put it |
| Tab, then click − or + | The list's title | Folds the list down to one line, or opens it again |

Tools, weapons, ammo, consumables and datapads always stay with you when storing.

### Moving the list

Press Tab and drag the list by its title. **Reset position** (with Tab open) puts it back. The position is saved
as a share of the screen in `%APPDATA%\SpaceEngineers2\BuildPlanner\hud.json`, so it survives a change of resolution.

### Changing the keys

Create `keys.json` in `%APPDATA%\SpaceEngineers2\BuildPlanner\` and list only what you want to change:

```json
{
  "plan": "Mouse::Middle",
  "craftModifier": "Keyboard::Shift",
  "allModifier": "Keyboard::Control",
  "depositModifier": "Keyboard::Alt"
}
```

## Install

You need Space Engineers 2 from Steam, version 4.0.0.3169 or newer.

### With Pulsar (recommended)

SE2 Build Planner is listed in [PluginHub](https://github.com/StarCpt/PluginHub-SE2), so [Pulsar](https://github.com/SpaceGT/Pulsar)
can install and update it for you:

1. Start Space Engineers 2 with Pulsar's `Modern` launcher.
2. Open Pulsar's plugin list, tick **SE2 Build Planner** and restart when asked.

Pulsar builds the plugin from this repository's source on your PC. Don't also load it with `-plugins:` or
`launch.cmd`, or it runs twice.

### Without Pulsar

1. Download the zip from [Releases](../../releases) and unzip it anywhere.
2. Close the game if it's running.
3. Double-click `launch.cmd`. It finds the game through Steam and starts it with the plugin.

If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in
PowerShell from that folder.

To start from Steam instead, put this in the game's Launch Options with your own path. Separate several
plugins with `;` inside the quotes.

```text
-plugins:"C:\path\to\SE2BuildPlanner.dll"
```

**To remove it,** untick it in Pulsar, or start the game normally and delete the folder. Nothing is stored in your world. Saved plans
are in `%APPDATA%\SpaceEngineers2\BuildPlanner\plans\`.

## Is it safe?

A plugin is code that runs with the same access to your PC as any other program, and this one isn't
signed. Only run it if you trust where you got it. All the source code is in this repository, so you can
read it or build it yourself.

## Known limits

- Made for single player. It hasn't been tested when you host a game for others, and it does nothing on
  someone else's server.
- Changes to the plan since the last save are lost when you leave without saving, like everything else.
- It only uses blocks owned by you or your faction.
- Pipes with a dead end don't work. Click a pipe between two machines, or a container.
- Right-click is left alone when the game uses it, for example with guns, drills and block deletion.
- A game update can break it. If that happens, the plugin switches itself off and writes the reason to
  its log.

## Reporting a problem

Open an [issue](../../issues) with what you did, what happened and your game version. Attach the newest
file from `%APPDATA%\SpaceEngineers2\BuildPlanner\`.

## Build from source

You need the .NET SDK 9 or newer and the Steam version of the game. The project finds the game itself.

- `run-game.ps1` builds the plugin and starts the game with it.
- `package.ps1 -Version 0.3.0` makes the release zip in `dist\`.

Code that touches the game is in `Game\`. The on-screen list is in `PlanHud.cs`, the crafting maths in
`CraftMath.cs` and plan saving in `PlanStore.cs`.

## Credits

- Inspired by the Space Engineers 1 build planner and the
  [Easy Inventory](https://steamcommunity.com/sharedfiles/filedetails/?id=646796262) mod. No code from
  either is used.
- Made with AI assistance (Claude) and Keen's
  [PrototypeEngineers skill](https://github.com/KeenSoftwareHouse/Se2PrototypeHubandSkill).
- Uses [Harmony](https://github.com/pardeike/Harmony) by Andreas Pardeike.

## Licence

[MIT](LICENSE). Third-party licences are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Keen's game
terms don't allow making money from plugins without a written agreement with them.

Space Engineers is a trademark of Keen Software House. This project isn't affiliated with them.