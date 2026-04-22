# Web Export

Export a TubeBurn project as a self-contained static HTML/CSS/JS folder that replicates the DVD menu experience in a browser, with working YouTube embeds. The output can be uploaded to a web host or zipped and emailed — no server-side dependencies.

## Why it exists

Two purposes:
1. **DVD preview** — lets you see exactly what your disc's menu navigation will feel like before you burn it. Button layout, pagination, keyboard nav, and end-of-video behavior all mirror the authored DVD 1:1.
2. **Beautifully clunky playlist UX** — if you don't actually want a disc, the exported folder stands on its own as a shareable graphical front-end for a curated YouTube playlist.

## CLI usage

```bash
dotnet run --project src/TubeBurn.WebExport -- <project.json> [outputDirectory]
```

- `<project.json>` — Path to an existing `tubeburn-project.json` (saved by TubeBurn desktop app).
- `[outputDirectory]` — Where to drop the exported folder. Defaults to the directory containing the project JSON.

Output folder is named `<SanitizedProjectName>-Web/`.

Example:

```bash
dotnet run --project src/TubeBurn.WebExport -- \
  "C:/Users/jon/Documents/TubeBurn/my-project.json" \
  "C:/tmp/exports"
# → C:/tmp/exports/My-Project-Web/
```

## Output folder layout

```
<ProjectName>-Web/
  index.html      Self-contained entry point with inlined JSON data
  styles.css
  app.js
  assets/         Banners, avatars, thumbnails (SHA1-deduped, ext-sniffed)
    <16-hex>.jpg
    <16-hex>.png
    ...
```

The JSON payload (menus, navigation graph, command mapping, video list) is inlined inside `index.html` as `window.__tubeburn_data = { ... }`, so double-clicking `index.html` works without a web server for the menu UI. See "file:// limitations" below for caveats with YouTube playback.

## Controls

The stage is a DVD-authentic **854×480 anamorphic 16:9 canvas** (matching what a hardware DVD player emits to a widescreen TV) scaled to fit the viewport. Above the stage is a "DVD remote" chrome strip.

### Menu navigation
| Key | Action |
|---|---|
| ← ↑ → ↓ | Move focus (follows DVD `ButtonNavigation` — no wrap) |
| Enter / Space | Activate focused button |
| T / Home | Top Menu (disabled in single-channel projects) |
| M | Current channel's menu (L2 page 1) |
| F | Toggle stage fullscreen |

### During playback
| Key | Action |
|---|---|
| Esc / M | Return to current channel's L2 menu |
| T / Home | Return to top menu (L1) |
| N | Next video (`>>\|`) — follows `NextChapterAction` setting |
| F | Toggle fullscreen |

All chrome buttons are also mouse-clickable. All stage buttons respond to click + hover.

## Mapping to the DVD

### Layout is driven by `MenuHighlightPlanner`
The WebExport calls the same `MenuHighlightPlanner.BuildChannelSelectPages` and `BuildVideoSelectPages` methods used by the native DVD authoring pipeline. Button positions, pagination (6 items/page NTSC), and nav row composition (`< Prev` / `Back` / `Next >`) are byte-identical to the DVD.

### Coordinate scaling
Skia's 720×480 native button coords are scaled to 854×480 (anamorphic 16:9) in `DataModelBuilder`:
- X: multiplied by `854/720` (= 1.186, the DVD anamorphic horizontal stretch ratio 32/27)
- Y: unchanged (DVD vertical is 480 pixels = CSS 480px)

### DVD command → web action
`WebCommandMapper` translates each `DvdButtonCommand` into a self-describing JSON action, so `app.js` never needs to understand DVD opcodes:

| DvdButtonCommandKind | Web action |
|---|---|
| `JumpSsVtsm(target)` | `{kind:"navSection", section: target-1, page: 0}` |
| `JumpSsVmgm(_)` | `{kind:"navTop"}` |
| `LinkPgcn(pgcn)` (L2) | `{kind:"navSection", section: current, page: pgcn-1}` |
| `LinkPgcn(pgcn)` (L1) | `{kind:"navTopPage", page: pgcn-1}` |
| `JumpVtsTt(n)` / `JumpVtsPtt(n)` | `{kind:"playVideo", videoIndex: n-1}` |
| `Exit` | `{kind:"navTop"}` |

### End-of-video behavior
Verified against `DvdIfoWriter.cs:604-617` — mirrors the DVD's post-command logic exactly:

| Situation | Web action |
|---|---|
| End of video, NOT last in section, `EndOfVideoAction=PlayNextVideo` | Play next video in section |
| End of video, NOT last in section, `EndOfVideoAction=GoToMenu` | L2 page 1 |
| **End of LAST video in section** (any setting) | **L2 page 1 of current section** |

Note: the DVD never auto-advances across channels/sections. Web export matches — the user uses the chrome "Top Menu" or an L2 "Back" button to move across sections.

### Adaptive banner text color
Ports `SkiaMenuRenderer.IsDarkImage`: L1 buttons sample their banner image in a hidden canvas (16×9 downsampled), compute perceived luminance (`0.299R + 0.587G + 0.114B`), and:
- **Dark banner** → black overlay + white text with dark shadow
- **Light banner** → white overlay + dark navy text with white shadow

Results cached per-image URL.

### Fonts
SkiaMenuRenderer renders "Open Sans SemiCondensed" (87.5% width) at 720×480. The DVD player stretches horizontally by 32/27, producing ~103.8% visual width on TV. Web export's canvas is already at the post-stretch 854×480, so it uses **normal-width Open Sans** (no condensed variant) — this most closely matches what DVD hardware shows.

Font sizes match `SkiaMenuRenderer` exactly:
- Button labels: 24px (matches `baseFontSize` with `Settings.FontSize = 24` default)
- L1 header: 35px (`baseFontSize × 1.45`)
- L2 header: 33px (`baseFontSize × 1.36`)

## YouTube embed caveats

**Embed-disabled videos**: some YouTube videos have embedding disabled by the uploader. The export handles IFrame API errors 100/101/150 gracefully — it shows a fallback "Open on YouTube" card with a link that opens the video on youtube.com.

**Autoplay policy**: modern browsers block autoplay-with-sound unless there's been a user gesture. Since playback is always triggered by a click or Enter keypress on a menu button, autoplay works as expected.

**`file://` limitations**: opening `index.html` by double-click works for menu navigation (inlined data, relative image paths). YouTube IFrame API works too. However, the `postMessage` origin checks for the IFrame API can be unreliable on `file://` in Chrome with strict security flags, and Safari blocks cross-origin iframes on `file://` entirely.

For guaranteed playback, serve the folder:
```bash
cd My-Project-Web
python -m http.server 8000
# then open http://localhost:8000/
```
Or upload to any static host (GitHub Pages, Netlify, S3, Cloudflare Pages, etc.).

## Deployment

- **Web upload** — drop the folder contents into any static host's root.
- **Zip and email** — the folder is fully relative-pathed and self-contained.
- **Local share** — include a one-line "run `python -m http.server`" note if YouTube playback on `file://` is unreliable for your recipient.

## Future work

- **Custom cross-channel playlists** — the exporter already uses an internal `MenuSection` abstraction that isn't 1:1 with YouTube channels. `MenuHighlightPlanner` has a source-neutral overload `BuildVideoSelectPages(IReadOnlyList<VideoSource>, string, string, string, …)` that decouples video grouping from channel identity. When custom playlists land, they feed the same overload.
- **Bundled fonts for strict-offline use** — currently the Google Fonts CSS `<link>` loads Open Sans from the CDN. For fully offline operation (zip-and-email to someone on a plane), swap in a bundled `.woff2`.
- **UI integration** — Phase 2 adds an "Export HTML Experience" button to the Avalonia desktop app that invokes the exporter and opens the result in Explorer.
