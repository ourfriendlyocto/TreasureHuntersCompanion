Fortnite Treasure Hunters Companion
===================================

One app that reads your Fortnite replays and shows everything in your browser:
  - Chests tab: chests opened, treasures found, recent matches
  - Match Map tab: your route, chests, elims and the bus for every match
  - Simulator tab: the treasure chest simulator

No ChestCounter, no importing. New matches show up by themselves a minute after they end.

Setup (once)
  1. Install the .NET 10 SDK if you don't have it:
     https://dotnet.microsoft.com/download/dotnet/10.0  (".NET SDK", Windows x64)
  2. Double-click build.bat. It makes dist\TreasureHuntersCompanion.exe (one file, runs on
     any Windows PC, no .NET needed), puts a shortcut on your desktop and starts it.
  3. In Fortnite: Settings > Game > Replays > Record replays = On.

Every time
  Double-click Treasure Hunters Companion (desktop shortcut). It opens in its own window,
  like any program. Close the window to quit. New matches show up by themselves while it's open.
  Save image / Save GIF put the file in your Downloads folder.

Good to know
  - The first start reads all your saved replays and can take a few minutes. After that,
    only new matches are read. Results are kept in %LOCALAPPDATA%\TreasureHuntersCompanion
    (paste that into File Explorer's address bar), so your totals keep growing even after
    Fortnite deletes old replays.
  - If you used ChestCounter before, its older history is added to your totals automatically.
  - Fortnite font: put your Burbank .otf file in the data folder and the page uses it.
  - On your phone: the data folder also has chests.json and paths.json. Send them to your
    phone and use the Import buttons on the online version of the page.
  - The PC page saves its own simulator stats; they're separate from the online version's.

Credits
  Replay reading: FortniteReplayDecompressor by Shiqan (MIT) and ChestCounter by xdoofy92 (MIT),
  see LICENSE-ChestCounter.
