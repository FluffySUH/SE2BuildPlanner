# Changelog

## 0.3.0

- Move the list: press Tab and drag it by its title. It remembers the spot, and **Reset position** puts it back.
- Fold the list down to one line with the − button next to its title.
- One more safety check, so a problem reading the keys can never reach the game.

## 0.2.2

- Errors from the game or other plugins keep their full stack trace in logs and crash reports.
- `keys.json` is now always read from `%APPDATA%\SpaceEngineers2\BuildPlanner\`, not from next to the DLL.
- Plans and keys follow the game's `-appData:` argument.
- Only the newest 10 logs are kept.

## 0.2.1

- Builds on servers without Steam or PowerShell. Nothing changes in the game.

## 0.2.0

- The plan is saved with the world and restored when you load that save.
- Orders extra parts when another craft will use up ones your plan needs.
- A projected block you've started building isn't added to the plan a second time.
- Can be compiled by Pulsar.

## 0.1.1

- Right-click with an area welder plans every unfinished and projected block in its area, not just the one you aim at.
- Shift + right-click tells you when queued parts are waiting for materials, and which ones.

## 0.1.0

First public version, built for Space Engineers 2 4.0.0.3169.

- Plan unfinished and projected blocks, or a whole projection.
- Craft missing parts and collect them from any connected block.
- Store carried items across the conveyor network.
- On-screen list with removable entries.
