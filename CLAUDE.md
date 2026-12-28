# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Build & Test

```bash
dotnet build
dotnet test tests/TubeBurn.Tests
```

Run specific test categories:
```bash
dotnet test tests/TubeBurn.Tests --filter "FullyQualifiedName~DvdMenuSystem"
dotnet test tests/TubeBurn.Tests --filter "FullyQualifiedName~MenuBinary"
dotnet test tests/TubeBurn.Tests --filter "FullyQualifiedName~UrlParsing"
```

Desktop UI smoke tests (Windows only, opt-in):
```bash
TB_RUN_DESKTOP_UI_TESTS=1 dotnet test tests/TubeBurn.DesktopUiTests
```

## Project Structure

- `src/TubeBurn.App` — Avalonia UI desktop app (WinExe)
- `src/TubeBurn.Domain` — Domain models, zero external dependencies
- `src/TubeBurn.DvdAuthoring` — Native DVD authoring engine (IFO, VOB, menus, SPU), zero external dependencies
- `src/TubeBurn.BlurayAuthoring` — Native Blu-ray (BDMV) authoring: menus, playlists, UDF 2.50 image
- `src/TubeBurn.Infrastructure` — External tool wrappers (ffmpeg, yt-dlp, SkiaSharp rendering, disc burning)
- `tests/TubeBurn.Tests` — xUnit integration + unit tests with real MPEG-PS fixtures
- `tests/TubeBurn.DesktopUiTests` — FlaUI desktop automation (Windows, opt-in)
- `reference/dvdauthor/` — Original dvdauthor C source used as porting reference

## Architecture

### Dependency Flow

```
App → Infrastructure → BlurayAuthoring → DvdAuthoring → Domain
```

**Domain**, **DvdAuthoring** and **BlurayAuthoring** have no external NuGet dependencies — this is intentional for testability and portability. All external tool interaction (ffmpeg, yt-dlp, SkiaSharp) lives in Infrastructure.

### DVD Authoring Pipeline

`NativeAuthoringPipeline` orchestrates the full build: IFO generation → VOB muxing → menu building → ISO creation. The pipeline accepts a `MenuBackgroundRenderCallback` delegate to decouple menu image rendering (Infrastructure/SkiaSharp) from the authoring engine.

Key authoring modules and their dvdauthor equivalents:
- `DvdIfoWriter` (dvdifo.c) — Binary IFO generation (VMG + VTS), big-endian, includes VTSM/VMGM menu PGC tables
- `DvdVobMuxer` (dvdvob.c) — MPEG-PS → DVD VOB with NAV packs and VOBU indexing
- `DvdPgcCompiler` (dvdpgc.c) — PGC structure and DVD VM command generation
- `DvdCommandCodec` (dvdcompile.c) — 8-byte DVD VM bytecode encoder
- `SubpictureEncoder` (subgen.c) — DVD SPU RLE encoder (2-bit bitmaps, interlaced fields)
- `MenuVobBuilder` — Builds menu VOBs (NAV+BTNI, video sectors, subpicture PES)
- `MenuButtonHighlightRenderer` — Generates highlight overlay bitmaps for button borders

### DVD Topology Modes

The authoring engine supports two title topologies selected by configuration:

- **Multi-chapter** (default with menus + nextChapter=PlayNextVideo): 1 title per VTS with N chapters/cells. `>>|` advances chapters; cell commands handle end-of-video. Menu buttons use `JumpVtsPtt`.
- **Multi-title** (legacy/no menus): N titles per VTS, 1 chapter each. Menu buttons use `JumpVtsTt`.

### Blu-ray

`BlurayAuthoringBackend` builds discs with the same two menu levels, laid out by the same `MenuHighlightPlanner`:

- `BlurayClipEncoder`: ffmpeg encodes H.264 + AC3, tsMuxeR makes `.m2ts` + `.clpi` clips. All clips on a disc share one picture format: 1080p24 if every video is ~24 fps, otherwise 1080i60 (NTSC) or 1080i50 (PAL).
- `BlurayDiscBuilder`: one title and playlist per channel, one chapter per video, so next/previous always move between videos. "Gate" clips with a self-pressing invisible button return to the menu.
- `GraphicsMultiplexer` adds the interactive graphics (button outlines) to clips, since tsMuxeR cannot.
- `BlurayImageWriter`: UDF 2.50 image.

Test an image with VLC: `bluray:///path/to/tubeburn.iso`. BDMV data is big-endian, UDF little-endian.

### Menu System

Two-level interactive menus: Channel Select (VMGM, Level 1) → Video Select (VTSM, Level 2). Single-channel projects skip Level 1 via `FP_PGC → JumpSS VTSM ROOT`. Each YouTube channel maps to its own VTS.

Menu rendering: SkiaSharp in Infrastructure generates PNG backgrounds → ffmpeg encodes to MPEG-2 PS. Domain models (`MenuButton`, `MenuPage`, `ButtonNavigation`, `DvdButtonCommand`) define layout; `MenuHighlightPlanner` plans pages.

### Submenus and Video Sources

- `MainWindowViewModel.Queue` is the flat list of videos; `Submenus` (`SubmenuGroup`) is derived from it by `SyncSubmenus`, which also keeps the queue in disc order. A video belongs to its playlist or channel unless `MenuId` puts it elsewhere. Empty custom submenus are saved (`BuildProject(forSaving: true)`) but never authored.
- `ChannelProject` is any submenu; `Kind` tells channels, playlists and custom ones apart.
- A local video has a `file://` `Url`, and its `SourcePath` is the user's **original file**. Never delete, move or rewrite it. The output folder can also hold the user's other files, so everything TubeBurn writes there is listed with `MadeFiles.Record`, and only listed files are deleted. Write unfinished files in a `PartialFolder`, then move them into place.
- `MainWindow.Lookups.cs` finds out what each link or file is (`MediaPipelineService.ResolveLinkAsync`, `LocalVideoProbe`). Links are untrusted: pass them to yt-dlp as separate arguments after `--`.
- Builds go through `RunBuildAsync` and `ExecuteFromStageAsync`. A finished disc or converted video is reused only when `MediaSignature`/`MenuSignature` still match, so add new settings that affect the disc to those (and to `DvdFormat` or the Blu-ray cache key if they change the encoding).
- The window has a Basic and an Advanced view in one layout, switched by `IsAdvanced`. New settings belong in Advanced. Save every setting: add it to `ProjectSettings`, `BuildProject`, `LoadProject` and `SavedProperties` (New resets by loading the default project).

### External Tool Integration

`ExternalToolPathResolver` checks: configured path → OS default locations → system PATH. Tools: yt-dlp, ffmpeg, tsMuxeR (Blu-ray only; also looked for in the app data folder `TubeBurn/tools`), dvdauthor (fallback), mkisofs (Mac DVD images; `DvdImageWriter` takes over when it is missing or fails), growisofs, ImgBurn (Windows opt-in), VLC.

`ExternalAuthoringBridge` provides a fallback authoring path via dvdauthor for A/B validation against the native engine.

`ToolInstaller` installs missing tools (`InstallToolsWindow`): winget on Windows; on a Mac, Homebrew or checksum-verified downloads into `TubeBurn/tools`. `ExternalToolPathResolver.RefreshPath` adds the tool folders to PATH, so that yt-dlp finds ffmpeg and deno; winget may change the PATH in the registry instead of using its Links folder, which a running program only sees that way.

## Debugging DVD Menus with VLC Screenshots

**Always use screenshots when debugging menu rendering issues.** DVD subpicture rendering involves multiple layers (SPU bitmaps, NAV pack button coordinates, IFO palette entries, highlight overlays) and binary assertions alone cannot verify visual correctness.

Screenshots are saved to `tests/TubeBurn.Tests/bin/Debug/net10.0/screenshots/`.

```bash
dotnet test tests/TubeBurn.Tests --filter "FullyQualifiedName~VlcDvdnav_multi_channel_shows"
```

Quick menu background iteration with ffmpeg (no full DVD build needed):
```bash
ffmpeg -f lavfi -i "color=c='#1B2442':s=720x480:d=1,drawbox=x=20:y=70:w=680:h=46:color=white:t=2,drawtext=text='Button':fontsize=24:fontcolor=white:x=28:y=81" -frames:v 1 -update 1 -y /tmp/menu-test.png
```

Requires VLC installed at `tests/lib/vlc/` (portable build). Tests skip gracefully if VLC is not present.

## Key Conventions

- All IFO binary data is **big-endian** per DVD spec (not platform-native)
- VOB files split at 1GB boundaries (VTS_xx_1.VOB through VTS_xx_9.VOB)
- Menu PGCs live in separate domain from title PGCs (VMGM_PGCI_UT / VTSM_PGCI_UT vs VTS_PGCIT)
- DVD VM commands are 8-byte fixed-width bytecodes
- Subpicture bitmaps are 2-bit, 4-color, RLE-compressed with interlaced field encoding
