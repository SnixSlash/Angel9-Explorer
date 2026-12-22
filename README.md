<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/branding/angel9-banner-dark.png">
    <img alt="Angel9" src="assets/branding/angel9-lockup.png" width="640">
  </picture>
</p>

<p align="center">
  A fast desktop explorer for GTA VI's RPF9 archives and texture pools:<br>
  browse, preview, search and export, and fly through the whole map in 3D.
</p>

## Features

- **Archives and texture pools**: open a game folder and browse every archive and `.ttpf` pool. After the first scan, a full install opens from its cache in seconds.
- **Previews**: textures (BCn, BCPack, cubes, arrays), models with skeletons and skins, animation clips, metadata as XML, text tables and a hex view.
- **Map**: a 2D map of every placement over the game's relief, and a streamed 3D fly-through with time of day in the timecycle's colours, sun shadows, lamps that light the night, bloom, grass near the camera, water, collision, navmeshes and road paths.
- **Characters and vehicles**: characters put together from their wardrobes with an outfit picker; vehicles with wheels and opening doors.
- **Audio and video**: Opus audio with station and song names, a radio browser, and Bink 2 videos with their sound.
- **Scripts**: script.rpf's script data as trees, with their places on the map and the models and textures they name, and its object graph. The compiled scripts are encrypted by the game and only listed.
- **Search**: Ctrl+K searches the whole game and runs commands, with back and forward and a Related panel.
- **Export**: models to GLB, FBX or OBJ (with skeleton and clip), textures to PNG or DDS, audio to WAV or Ogg, or any entry as raw bytes.
- **Batch export jobs**: a whole archive, a dictionary, a texture pool or an area of the map, in the background, carrying on where they stopped after a restart.
- **Compare versions**: what an update added, removed or changed, archive by archive and entry by entry, against a game folder or a saved snapshot.
- **Command line**: the same decoders in `angel9`, for scripting and batch work.

## Getting started

You need:
- the [.NET 10 SDK](https://dotnet.microsoft.com/download);
- a GPU with Direct3D 12 or Vulkan;
- your own copy of the game.

Angel9 is developed and tested on Windows 10 and 11. It is meant to run on macOS and Linux too, but neither has been tried yet.

```powershell
git clone https://github.com/SnixSlash/Angel9-Explorer.git
cd Angel9-Explorer
dotnet run -c Release --project src/Angel9.App
```

Then choose **File → Open a game folder…**.

- The first scan of a full install takes about half an hour.
- After that, it opens from the cache in `%LOCALAPPDATA%\Angel9` in seconds, also after the game folder is moved.
- The map's world is built once, the first time the Map opens (about 75 s).

Use `-c Release` with real archives: scanning is several times faster than in a Debug build.

To build a package that runs without the SDK (self-contained, per platform, into `artifacts/`):

```powershell
dotnet run packaging/package.cs -- win-x64 linux-x64
```

Add `--installer` for a per-user Windows Setup.exe as well; it needs [Inno Setup 6](https://jrsoftware.org/isinfo.php).

The Windows package and installer are checked. The Linux package is built but has never been run. For macOS (`osx-arm64`, `osx-x64`) the script only checks that Angel9 compiles: there is no Mac package, and Angel9 has never run on a Mac (see the [guide](docs/guide.md#build-and-run)).

## Keyboard

| Keys | Action |
|---|---|
| Ctrl+K | Search everything, or run a command (type `>`) |
| Alt+Home | Overview of the open game |
| Ctrl+1 / Ctrl+2 / Ctrl+3 | Files, map, map in 3D |
| Alt+Left / Alt+Right | Back and forward |
| Ctrl+= / Ctrl+- / Ctrl+0 | Larger, smaller or 100% interface |
| F1 | All shortcuts |

## Command line

```powershell
dotnet run -c Release --project src/Angel9.Cli -- <command>
```

```text
angel9 list <archive> [-q <filter>]                  list entries
angel9 export <archive> -o <folder> [-q <filter>]    export models, textures and more
angel9 export <archive> -o <folder> --queue          the same as a job that resumes
angel9 export --area x0,y0,x1,y1 -g <game> -o <dir>  the models of an area of the map
angel9 jobs [resume <id>]                            list or resume export jobs
angel9 diff <old> <new>                              compare two game folders or snapshots
angel9 textures <archive|pool.ttpf> -o <folder>      decode textures to PNG or DDS
angel9 search <game folder> <words>                  search the whole game
angel9 world stats -g <game folder>                  the map's placements
angel9 audio names <audio.rpf>                       stations and songs
angel9 script data <script.rpf>                      script data, trees and places
```

The [guide](docs/guide.md#build-and-run) lists every command and option.

## Building and testing

```powershell
dotnet build
dotnet test
```

The tests use synthetic data only, so they need no game files.

## Project layout

| Path | Contents |
|---|---|
| `src/Angel9.Core` | File access, archive scanning and its cache, names and hashes |
| `src/Angel9.Formats` | Decoders: textures, models, animations, metadata, world, physics, characters, audio and video |
| `src/Angel9.Render` | The GPU renderer (WebGPU through wgpu-native) and world streaming |
| `src/Angel9.App` | The desktop app (Avalonia) |
| `src/Angel9.Cli` | The `angel9` command line |
| `tests/Angel9.Tests` | Unit tests on synthetic data |

## Documentation

- [Guide](docs/guide.md): everything Angel9 does, in detail, with what is verified and what is not.
- [Format notes](docs/format-notes.md): what is known about the file formats, and how sure we are.
- [Third-party notices](THIRD-PARTY-NOTICES.md): the code and ideas Angel9 builds on, with their licences.

## Ground rules

- This repository holds no game files, keys or Rockstar code.
- Anything key-dependent is read at runtime from your own copy of the game.
- Angel9 only reads archives: it does not modify or repack them.
- Angel9 is not affiliated with Rockstar Games or Take-Two Interactive.

## Licence

MIT; see [LICENSE](LICENSE). Third-party components and their licences are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
