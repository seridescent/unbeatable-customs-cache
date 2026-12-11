# Customs Cache for UNBEATABLE

i had a hunch that UNBEATABLE was doing re-indexing customs whenever the arcade 
song list opened, causing a several-second freeze. i was right! this mod caches
the customs index on arcade launch, dramatically speeding up arcade transitions 
like going from the "results" scene back to the song list. 

## why it's slow

claude says that every time the `ArcadeModeMenu` scene loads, the game rebuilds
the customs index, including re-creating all cover art sprites from scratch and 
re-parsing all charts.

most of the cost is in decoding cover art and building sprites. the game does 
this at a surprisingly and seemingly unnecessarily high resolution, so the mod
also lets you decrease the cover size to reduce first-load time and memory use.

## What it does (Claude)

- Caches the custom songs between loads, one entry per `CustomSongs` folder. On
  each load it reads every folder's file list (names, sizes, write times) and
  rebuilds only the folders that changed. Charts added, replaced or deleted while
  the game runs, for example by breve, show up on the next song select visit. A
  folder that's being written during a rebuild is skipped for that rebuild,
  where the stock game would throw.
- Loads each cover exactly the way the game does (full size, same texture and
  sprite settings), once, and keeps it. Nothing is written to disk.
- Parses each distinct chart text once per session. The song list only reads
  these parsed charts, so sharing them between loads is safe.
- Indexes high scores once per rebuild.

The first song select visit of a session costs what it always did. Every visit
after that skips the work. The trade is memory: the covers stay loaded for the
whole session instead of being freed when you leave song select.

Only song select's own loading changes. Playing a chart, scores and unlocks
go through the game's own code as before.

Measured on one machine with 165 custom songs (RTX 3070 laptop, UNBEATABLE 2.6.1):

| | stock | with Customs Cache |
|---|---|---|
| First song list load of a session | 7.7 s | 7.6 s |
| Every later load | 7.7 s | 0.14 s |
| Extra memory outside song select | | ~1.7 GB committed (~0.7 GB resident) |

## Install

1. Install [BepInEx 5](https://docs.bepinex.dev/articles/user_guide/installation/index.html)
   into your UNBEATABLE folder. Run the game once and close it.
2. Unzip `CustomsCache-<version>.zip` into the same folder, so the DLL ends up at
   `BepInEx/plugins/CustomsCache/CustomsCache.dll`.

Custom songs only load when the game starts with `-customsongs`; this plugin
does nothing without it.

## Settings

`BepInEx/config/seridescent.unbeatable.customscache.cfg`, created on first run:

- `[Covers] CoverSize` (default `0`): 0 loads covers exactly as the game does.
  A number above 0 shrinks covers whose longest side is bigger than that many
  pixels, without mipmaps or a CPU-side copy, and keeps the small PNGs in
  `BepInEx/cache/CustomsCache`. That uses less memory and makes the first
  song list visit faster from the second session on, at some loss of
  sharpness where a cover is drawn bigger than the size you pick. Restart the
  game after changing it. 

## Build

Needs the .NET SDK (6 or later) and a copy of the game with BepInEx installed:

```sh
dotnet build -c Release                       # default Steam path on Windows
dotnet build -c Release -p:GamePath=/path/to/UNBEATABLE
./package.sh                                  # dist/CustomsCache-<version>.zip
```
