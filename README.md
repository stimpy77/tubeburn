<p align="center">
  <img src="assets/logo.png" alt="TubeBurn" width="200">
</p>

<p align="center">
  A cross-platform desktop application that puts online videos and your own video files on DVD or Blu-ray, with interactive menus.<br>
  Built with .NET 10, C#, and Avalonia UI.
</p>

<p align="center">
  <a href="https://ko-fi.com/headsensenet"><img src="https://img.shields.io/badge/Ko--fi-Support%20TubeBurn-FF5E5B?logo=ko-fi&logoColor=white" alt="Ko-fi"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue.svg" alt="MIT License"></a>
</p>

<p align="center">
  <img src="assets/screenshot-basic.png" alt="The Basic view: videos sorted into submenus, a preview of the disc's main menu, and the main disc choices" width="840"><br>
  <em>Basic view</em>
</p>

<p align="center">
  <img src="assets/screenshot-advanced.png" alt="The Advanced view of the same disc, with every setting, tool and build step" width="840"><br>
  <em>Advanced view of the same disc</em>
</p>

## What's new in 2.0

- A new window with Basic and Advanced views, and a preview of the disc's menus
- Blu-ray discs with menus
- Videos from other sites and from your own computer, not only YouTube
- Submenus you make yourself, with videos dragged between them
- New, Save and Save as, with every setting kept in the project file
- On discs with menus, the player's next button always goes to the next video

## Features

- **Online videos** — Paste links to videos or playlists from YouTube and most other sites [yt-dlp](https://github.com/yt-dlp/yt-dlp) supports; TubeBurn downloads the videos, thumbnails and YouTube channel artwork
- **Your own videos** — Choose video files or drop them on the window. The originals are only read, never moved or deleted.
- **Submenus** — Each YouTube channel or playlist gets a submenu named after it. Rename them, reorder them, choose their pictures, or make your own and drag any videos into them.
- **Basic and Advanced views** — The same project with only the main choices, or with every setting and build step
- **Projects** — Save a disc with all its settings and open it again later
- **Native DVD authoring** — Generates compliant DVD-Video structure (IFO, VOB, menus) entirely in C#. A built-in image writer packages it into a UDF 1.02 + ISO 9660 image; macOS uses `mkisofs` for this when it is installed.
- **Blu-ray authoring** — 1080p/1080i H.264 discs (BD-R, 25 GB) with the same two menu levels as the DVDs. Needs tsMuxeR.
- **Interactive menus** — Two-level menu system: Channel Select → Video Select, with pagination, button highlights, and subpicture overlays
- **Hardware-compatible output** — Produces DVD-Video discs playable on standalone DVD players, not just software players
- **SkiaSharp menu rendering** — Channel avatars, video thumbnails, banner backgrounds, configurable fonts
- **Smart transcoding** — Hardware-accelerated MPEG-2 encoding via ffmpeg with configurable bitrate (2–6 Mbps), parallel workers, and cache-aware re-transcoding
- **Disc capacity validation** — Pre-build estimates and post-transcode hard gates for DVD-5 (4.37 GB), DVD-9 (7.95 GB) and single-layer Blu-ray (25 GB)
- **Cross-platform burning** — IMAPI2 on Windows and the built-in `drutil` utility on macOS. ImgBurn remains an opt-in Windows fallback.
- **Build-only mode** — Author a `VIDEO_TS` folder and ISO without burning, then test with VLC
- **Web export** — [Export the DVD menu experience](docs/web-export.md) as a self-contained HTML/CSS/JS folder with working YouTube embeds (upload or zip-and-email)

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [ffmpeg](https://ffmpeg.org/) — video transcoding and menu background encoding
- [yt-dlp](https://github.com/yt-dlp/yt-dlp) — downloading online videos (not needed for your own files)

Optional:
- [tsMuxeR](https://github.com/justdan96/tsMuxer/releases) — required for Blu-ray discs only
- [VLC](https://www.videolan.org/) — test playback via `dvd:///` and `bluray:///`
- [dvdauthor](http://dvdauthor.sourceforge.net/) — optional external authoring backend
- [ImgBurn](https://www.imgburn.com/) — Windows burn fallback (opt-in via `TB_ENABLE_IMGBURN_FALLBACK=1`)

### Platform-specific setup

#### Windows

Choose **Install** in TubeBurn when it says that `ffmpeg` or `yt-dlp` is missing, which uses winget. Or install them yourself, make them available on `PATH`, or configure their paths under Tools in TubeBurn's Advanced view. TubeBurn's Native author backend creates the DVD structure and ISO itself, and the **Native (IMAPI2)** burn backend writes that ISO using Windows' built-in burning APIs. No additional authoring or burning utility is required. ImgBurn is an optional fallback, enabled with `TB_ENABLE_IMGBURN_FALLBACK=1`.

The External author backend is also available when `dvdauthor` is installed and configured under Tools in the Advanced view.

#### macOS

When a tool is missing, TubeBurn shows an **Install** button. It can download the tools into its own folder, or use Homebrew. To install them yourself:

```bash
brew install ffmpeg yt-dlp cdrtools
```

`cdrtools` is optional. It provides `mkisofs`, the Native author backend's first choice for creating the DVD image; without it, or if it fails, TubeBurn uses its own image writer. macOS provides `/usr/bin/drutil` for burning and verification; connect a compatible DVD writer and insert a writable disc. The optional External author backend additionally requires `dvdauthor` to be installed or configured under Tools in the Advanced view.

Both authoring backends work on macOS:

- **Native** creates TubeBurn's menus and DVD structure, then packages only `VIDEO_TS` and `AUDIO_TS` into an ISO with `mkisofs` or TubeBurn's own image writer.
- **External (dvdauthor)** delegates DVD structure creation to `dvdauthor`, then packages its `VIDEO_TS` with TubeBurn's own image writer.

"Burn with" is **Native (drutil)** on macOS. It burns `tubeburn.iso` at the selected speed, verifies it, and ejects the disc.

## Download

The [latest release](https://github.com/stimpy77/tubeburn/releases/latest) has TubeBurn for macOS and Windows, with .NET included. TubeBurn can install the tools it needs when you first open it. To run it on Linux, build it from source.

The app isn't signed by Apple or Microsoft, so the system warns you the first time:

- **macOS** — Open TubeBurn once and close the warning, then go to System Settings → Privacy & Security and choose **Open Anyway**.
- **Windows** — Choose **More info**, then **Run anyway**.

## Getting Started

```bash
# Build
dotnet build

# Run the app
dotnet run --project src/TubeBurn.App

# Run tests
dotnet test tests/TubeBurn.Tests
```

TubeBurn discovers ffmpeg and yt-dlp from your system PATH automatically. You can also configure tool paths manually under Tools in the app's Advanced view.

## How It Works

1. **Add videos** — Paste links, or choose files from your computer. TubeBurn reads titles, lengths, channels and pictures in the background and sorts the videos into submenus.
2. **Configure** — Choose the disc type and picture quality. The Advanced view adds NTSC/PAL, write speed, output folder, fonts and more.
3. **Build** — TubeBurn downloads videos, transcodes them for the disc type (MPEG-2 for DVD, H.264 for Blu-ray), generates interactive menus with channel/video artwork, authors the full `VIDEO_TS` structure, and creates an ISO.
4. **Burn** — Write to DVD-R, or use build-only mode and test with VLC. On macOS, select DVD dual layer (DVD-9) when the post-transcode size exceeds the 4.37 GB DVD-5 limit.

## Project Structure

```
src/
  TubeBurn.App/            Avalonia UI desktop application
  TubeBurn.Domain/         Domain models (no external dependencies)
  TubeBurn.DvdAuthoring/   Native DVD authoring engine (no external dependencies)
  TubeBurn.BlurayAuthoring/ Native Blu-ray authoring engine (no external dependencies)
  TubeBurn.Infrastructure/  External tool wrappers (ffmpeg, yt-dlp, SkiaSharp, IMAPI2)
  TubeBurn.WebExport/      CLI exporter: DVD menu experience → self-contained HTML/CSS/JS folder
tests/
  TubeBurn.Tests/          xUnit integration and unit tests
  TubeBurn.WebExport.Tests/ xUnit tests for the web exporter
  TubeBurn.DesktopUiTests/ FlaUI desktop automation (Windows, opt-in)
reference/
  dvdauthor/               Original dvdauthor C source (porting reference)
```

The Domain and DvdAuthoring projects have zero external NuGet dependencies by design — all external tool interaction lives in Infrastructure.

## DVD Menu System

TubeBurn generates a two-level interactive menu:

- **Level 1 — Channel Select** (VMGM): One row per submenu (a YouTube channel, a playlist, or one you made) with its picture and name. Skipped automatically when there is only one.
- **Level 2 — Video Select** (VTSM): One row per video with thumbnail and title. Paginated with Next/Prev navigation. Back button returns to Channel Select.

Menus use DVD subpicture overlays for button highlights with full remote control navigation (up/down/enter/back).

## Testing

```bash
# All tests
dotnet test tests/TubeBurn.Tests

# Specific categories
dotnet test tests/TubeBurn.Tests --filter "FullyQualifiedName~DvdMenuSystem"
dotnet test tests/TubeBurn.Tests --filter "FullyQualifiedName~MenuBinary"

# VLC screenshot validation (requires tests/lib/vlc/)
dotnet test tests/TubeBurn.Tests --filter "FullyQualifiedName~VlcDvdnav_multi_channel_shows"
```

## Support

TubeBurn was originally built for prison ministry — making it easy to put YouTube content onto DVDs for people without internet access. If you find it useful, consider supporting development:

[![Ko-fi](https://img.shields.io/badge/Ko--fi-Support%20TubeBurn-FF5E5B?logo=ko-fi&logoColor=white)](https://ko-fi.com/headsensenet)

## License

[MIT](LICENSE) — free to use, modify, and distribute with attribution.
