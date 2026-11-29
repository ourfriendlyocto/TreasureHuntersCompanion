# Treasure Hunters Companion

A Windows app for Fortnite that reads your replays and shows:

- **Chests:** chests opened, treasures found, chests per day, your maps (landings, chests, eliminations) and recent matches
- **Match Map:** your route on the map for every match: chests, elims, downs, keys, ziplines, shockwaves, emotes, the storm, your squad, a match timeline and route tips
- **Simulator:** the treasure chest simulator

New matches show up on their own about a minute after they end.

## Download

Get **TreasureHuntersCompanion.exe** from the [Releases](../../releases/latest) page and double-click it. You don't need to install anything else; Windows 10 and 11 already include what it needs.

- The first time, Windows may say "Windows protected your PC" because the app isn't signed. Click **More info → Run anyway**.
- In Fortnite, turn on **Settings → Game → Replays → Record replays**.
- The first start reads all your saved replays and can take a few minutes.

Your data is kept in `%LOCALAPPDATA%\TreasureHuntersCompanion`. To use the Fortnite font, put your own Burbank `.otf` or `.ttf` file there.

## Building it yourself

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and run `build.bat`. Each push to `main` also builds the exe on GitHub (Actions tab), and pushing a tag like `v1.0.0` publishes a release.

## Credits

- Replay reading: [FortniteReplayDecompressor](https://github.com/Shiqan/FortniteReplayDecompressor) by Shiqan (MIT) and ChestCounter by xdoofy92 (MIT). See `lib/LICENSE-FortniteReplayDecompressor` and `LICENSE-ChestCounter`.
- Map, place names and chest spots: [fortnite.gg](https://fortnite.gg).
- Cosmetic names and icons: [fortnite-api.com](https://fortnite-api.com).

Not affiliated with or endorsed by Epic Games.
