# Developing Spektor

Spektor is a C# / WPF app for .NET 8. It has no NuGet packages. `mpv.exe` does playback and
`yt-dlp.exe` resolves links; Spektor talks to both over named pipes and job objects.

## Requirements

- Windows 10 or 11 x64.
- .NET 8 SDK (a newer SDK that can target .NET 8 also works) with the .NET 8 Desktop Runtime.
- `mpv.exe` and `yt-dlp.exe` in `bin\` to run a source build. The repo does not store these files;
  see `bin/README.txt` for download links. The release packages include them.
- Optional for running: `ffmpeg.exe` and `ffprobe.exe` (Export, previews, thumbnails),
  `whisper-server.exe` (speech captions).
- Optional for packaging: NSIS 3.x (`makensis.exe`) for the setup and portable exe files.

## Build and run

All commands run from the repo root. Git Bash or PowerShell both work.

```powershell
# 1. Build (framework-dependent, needs the .NET 8 Desktop Runtime)
dotnet build src/Spektor/Spektor.csproj -c Release -r win-x64 --self-contained false

# 2. Run
src\Spektor\bin\Release\net8.0-windows\win-x64\Spektor.exe
```

`Spektor.exe` accepts one or more file paths, folders, a media URL, or a stream URL as arguments.
Spektor runs one window per Windows user session: a second launch sends its arguments to the open
window and exits. `Spektor.exe --editor <file>` opens the file directly in Editor Mode; this is what
the Explorer entry **Open with Spektor Editor** runs.

`dotnet build Spektor.sln -c Release` also works (without `-r`; the SDK rejects a runtime identifier
on a solution). The project sets `RuntimeIdentifier=win-x64` itself, so plain `dotnet build`
produces the same `win-x64` output.

### Publish a distributable folder

```powershell
# Framework-dependent (small; users need the .NET 8 Desktop Runtime)
dotnet publish src/Spektor/Spektor.csproj -c Release -r win-x64 --self-contained false -o publish\framework-dependent

# Self-contained (includes the .NET runtime; no prerequisites)
dotnet publish src/Spektor/Spektor.csproj -c Release -r win-x64 --self-contained true -o publish\self-contained
```

Copy the whole output folder, including its `bin\` subfolder (`mpv.exe`, `yt-dlp.exe`), to the
target PC.

Optional single-file self-contained exe (the external `bin\` folder is still required):

```powershell
dotnet publish src/Spektor/Spektor.csproj -c Release -r win-x64 --self-contained true -o publish\single-file `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none
```

### Build the release files

`scripts\build-release.ps1` does the whole release packaging:

1. Publishes a self-contained `win-x64` build (no .NET install needed on the target PC) into
   `publish\package`, with `README.md`, `CHANGELOG.md`, `LICENSE`, `THIRD-PARTY-NOTICES.md`,
   `licenses\` and `docs\`. If `docs\screenshots\` exists, it is copied too.
2. Makes `dist\Spektor-<version>-win-x64.zip` from that folder.
3. Compiles `installer\setup.nsi` and `installer\portable.nsi` with NSIS into
   `dist\Spektor-<version>_setup.exe` and `dist\Spektor-<version>_portable.exe`.
4. Writes `install-files.txt` into `publish\package` (relative paths of every packaged file). The
   automatic updater uses it to remove files from the previous version after an in-place update.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-release.ps1
# NSIS in a custom folder (the NSIS zip works without install; unzip it anywhere):
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-release.ps1 -Version 1.3.0 -NsisDir C:\tools\nsis-3.10
```

The script finds `makensis.exe` in `-NsisDir`, then `NSIS_DIR`, `C:\Program Files (x86)\NSIS`,
`C:\Program Files\NSIS`, then `PATH`. Without NSIS it makes only the zip and prints a warning.

- `_setup.exe` installs for the current user only (`%LOCALAPPDATA%\Programs\Spektor`, no admin
  rights), adds Start Menu entries, an optional desktop shortcut, and an uninstaller in Windows
  Settings > Apps. Uninstall keeps `%LOCALAPPDATA%\Spektor` unless the user agrees to delete it.
- `_portable.exe` is a single file. First run unpacks the app into a `Spektor-1.3.0` folder next to
  the exe and starts `Spektor.exe`; later runs start at once. If the exe folder is read-only, the app
  unpacks to `%LOCALAPPDATA%\Programs\Spektor-1.3.0` instead.

Do not commit the helper binaries. `bin\*.exe` is ignored because `mpv.exe` is about 160 MB and
GitHub rejects files over 100 MB. Ship them in the release assets only.

## Release checklist

1. **Update the bundled tools first.** Run `scripts\update-tools.ps1` from the repo root. It asks
   GitHub for the newest `mpv.exe` (shinchiro Windows build) and `yt-dlp.exe` (stable release),
   compares them with `bin\`, and downloads newer builds into `bin\` (`-CheckOnly` only prints the
   versions). Every release must ship the newest `mpv.exe` and `yt-dlp.exe`; the script prints the
   versions to copy into `THIRD-PARTY-NOTICES.md`, the README package line and the new `CHANGELOG.md`
   section. `build-release.ps1` stops when either tool is missing from `bin\`.
2. Bump the version: `src/Spektor/Spektor.csproj` (`<Version>`), `src/Spektor/app.manifest`,
   the `!define VERSION` and `!define VERSION4` defaults in `installer\setup.nsi` and
   `installer\portable.nsi`, the file names in the `README.md` download table, the version line
   in `docs/MANUAL.md`, and add the new `CHANGELOG.md` section (see Changelog format below).
3. Run the build and the full checks with real ffmpeg and mpv (see below).
4. Run `scripts\build-release.ps1 -Version <version>`.
5. Test the setup exe, the portable exe and the zip on a clean Windows account or a fresh PC.
6. Commit, tag `v<version>`, create a GitHub release, paste the new `CHANGELOG.md` section into the
   release notes (auto-updated apps show that text in the **What's new** window) and attach the files
   from `dist\`.

## Automatic updates

When Spektor runs from the setup install and `autoUpdateEnabled` is on, it checks
`https://api.github.com/repos/DanielC-Croc/Spektor/releases` a few seconds after startup. A release is
used only when all of these are true:

- It is not a draft or a prerelease.
- Its tag parses as a version newer than the running app (`v1.3.0`).
- It has an asset named `Spektor-<version>_setup.exe`.

The newest matching release is downloaded to `%LOCALAPPDATA%\Spektor\updates`. On app close, a hidden
PowerShell script (`updates\apply-update.ps1`, log in `apply-update.log`) waits for the app to exit and
installs the new setup silently over the current folder (`/S /D=<install folder>`). It never runs
`Uninstall.exe`. Afterwards it reads `FileVersion` from `Spektor.dll` and compares it with the target
version; only on a match does it delete files listed in the previous `install-files.txt` that are not in
the new list, then delete the installer. A failed setup or a wrong version leaves the previous app in
place and logs the result. `build-release.ps1` writes `install-files.txt` into `publish\package`. The
script writes `updates\installing.lock` while it runs; a start during that time shows a short message.

Release bodies of all skipped newer versions are saved in `updates\pending-changelog.json`; the next
start shows them in **What's new** and deletes the file (a matching `CHANGELOG.md` section is the fallback
when the body is empty). So every release needs its `CHANGELOG.md` section as the release body and the
setup asset attached.

### Bundled tool updates

When the Spektor release check finds nothing newer (and `autoUpdateEnabled` is on for the setup
install), the same startup task asks these GitHub endpoints:

- `https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest` for the `yt-dlp.exe` asset.
- `https://api.github.com/repos/shinchiro/mpv-winbuild-cmake/releases/latest` for the newest plain x64
  build, `mpv-x86_64-<date>-git-<hash>.7z`.

The installed versions come from `yt-dlp.exe --version` and the `built on <date>` line of
`mpv.exe --version`. When GitHub has a newer build, the file downloads into
`%LOCALAPPDATA%\Spektor\updates\tools` (`yt-dlp.exe` directly; `mpv.exe` is extracted from the `.7z`
archive with the Windows built-in `tar.exe` / bsdtar). The apply script then runs without a setup path
and copies the tool files into `<install folder>\bin` after Spektor exits, with a retry loop for locked
files. A Spektor setup update discards separate tool files because the new setup already contains the
newest tools. `ffmpeg.exe`, `ffprobe.exe`, other user files in `bin` and a tool path set in Settings are
never touched. The mpv build date comparison allows a one-day time zone difference between the release
tag date and the build date, so the same build is not downloaded again. Run `scripts\update-tools.ps1`
before every release so the setup ships the newest `mpv.exe` and `yt-dlp.exe`.

### Install tools guide

**Settings > Media tool paths > Install tools…** opens `Views/ToolsGuideWindow.xaml`, backed by
`Services/ToolSetup.cs`. It shows the found paths for ffmpeg, ffprobe, whisper-server, mpv and yt-dlp,
opens the download pages, copies the winget command, and can download
`https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip` and extract `ffmpeg.exe` and
`ffprobe.exe` from its `bin` folder straight into the Spektor `bin` folder. Downloads go through
`%LOCALAPPDATA%\Spektor\downloads` (`.part` files; removed after use).

## Changelog format

New `CHANGELOG.md` sections use bold section titles (`### **Highlights**`, `### **Fixes**`), bullets
that start with `·` and a tab, a bold lead phrase in each bullet, and one empty line between
bullets. Example:

````markdown
### **Highlights**

·	**Native Windows video player built on C# / WPF and mpv. No Electron, WebView2 or browser engine.**

### **Fixes**

·	**Hover frame preview popup now opens centered on the pointer.** It is placed from explicit
screen coordinates, so Windows display scaling and the handedness (menu alignment) setting do
not move it.
````

## Project layout

```
Spektor.sln
Directory.Build.props            C# 12, nullable, implicit usings, deterministic
.gitignore                       Build output, local binaries, internal notes
LICENSE                          MIT license for Spektor's own code
THIRD-PARTY-NOTICES.md           mpv (GPLv2+), yt-dlp (Unlicense), .NET runtime, optional tools
CHANGELOG.md
README.md                        Short landing page
docs/MANUAL.md                   Full user manual
docs/DEVELOPING.md               This file
docs/superpowers/                Internal design notes (ignored by git)
.github/workflows/build.yml      CI: Release build and default checks on windows-latest
installer/setup.nsi              NSIS per-user installer script
installer/portable.nsi           NSIS single-file portable launcher script
licenses/                        GPL-2.0.txt and Unlicense.txt
bin/                             README.txt (tracked); mpv.exe and yt-dlp.exe (not tracked; copied to <output>/bin)
scripts/build-release.ps1        Publish, zip, setup exe and portable exe
scripts/update-tools.ps1         Check GitHub and update bin\mpv.exe and bin\yt-dlp.exe (run before each release)
scripts/make-icon.ps1            Regenerates Assets/Spektor.ico
src/Spektor/
  Spektor.csproj                net8.0-windows, UseWPF, x64, WinExe
  App.xaml / App.xaml.cs         Theme resources, startup arguments, single-instance handoff, viewer/player routing, error reporting
  MainWindow.xaml(.cs)           Layout, session events, shell batching, popovers, shortcuts, modes
  MainWindow.Editor.cs           Editor Mode: enter/exit, snapshot, transport, clip edits, export requests
  MainWindow.EditorLayers.cs     Editor Mode: timeline layers, live layer preview, clip tool, Properties, track headers
  MainWindow.Tools.cs            Recent page, delete with undo, hover preview, storyboard, subtitle lane, audio, chapters, hotkeys, cheat sheet
  MainWindow.Updates.cs          Auto-update: startup GitHub check, background download, install on close, What's new dialog
  Controls/SeekBar.cs            Custom-drawn seek bar with buffered-ahead range, loop markers and chapter ticks
  Controls/BufferBar.cs          Thin loaded-in-RAM bar drawn above the seek bar
  Controls/VideoHost.cs          HwndHost for --wid; subclasses mpv's child window for hover/drag/double-click
  Controls/ClipPreviewPlayer.cs  Short-lived mpv hover preview (last 5 s, muted, cache off, first-frame gated)
  Controls/EditorTimeline.cs     Editor timeline: ruler, clip and layer bars, In/Out handles, playhead, pointer wheel zoom, right-click events, accent brushes
  Controls/ColorPickerButton.cs  Color picker button with hex field, RGB sliders, swatches and a popup
  Controls/CropOverlay.cs        Interactive crop box with 8 handles over the video
  Controls/StoryboardStrip.cs    Frame tile strip under the seek bar
  Controls/HoverPreviewPlacement.cs  Hover preview popup offset math (pure)
  Controls/SubtitleLane.cs       Subtitle cue lane with drag-to-shift delay
  Controls/QueueListPanel.cs     Shared queue list: rows, Play/Remove, drag reorder, drop-to-add
  Models/AppSettings.cs          Persisted settings
  Models/MediaModels.cs          Header parser/sanitizer, quality, tracks, subtitle models
  Models/EditorModels.cs         Crop settings, clips, layers, layer text options, clipboard, clip export requests
  Services/AppUpdater.cs        GitHub release check, installer and tool downloads, What's new notes, apply script
  Services/ToolSetup.cs         Optional tool links, ffmpeg zip entry picker and one-click ffmpeg installer
  Services/BinaryLocator.cs      Finds mpv/yt-dlp/ffmpeg/ffprobe in .\bin or configured paths
  Services/PlaybackSession.cs    Playback state, queue, commands, captions, and IPlaybackEngine seam
  Services/PlaybackStallWatch.cs Silent-stall watchdog for streaming links
  Services/MediaIntake.cs        Local files/folders, natural sort, and link classification for every entry point
  Services/ImageFiles.cs         Image viewer rules: supported image types and the file/folder split between viewer and player
  Services/ImageZoomMath.cs      Image viewer zoom/pan math: fit scale, minimum zoom, zoom around a pointer, scrollbar mapping (pure)
  Services/SvgRenderer.cs        Built-in SVG reader: shapes, paths, transforms, styles, gradients, clip paths, text, DrawingImage output
  Services/ImageEditModels.cs    Image editor state, annotations, watermark, presets, formats and crop/resize math (pure)
  Services/ImageEditEngine.cs    Image editor render pipeline: crop, rotate, flip, resize, background, color, annotations, watermark, PNG/JPEG/WebP export
  Services/ImageEditProjectStore.cs  Saved image editor projects under %LOCALAPPDATA%\Spektor\image-projects
  Services/MediaMetadataService.cs  Details window metadata: ffprobe read, ffmpeg remux, PNG text tags, JPEG/TIFF metadata, format helpers
  Services/ExifDetails.cs        EXIF photo details for the Details window
  Services/ImageMetadataExtras*.cs  PNG/XMP/profiles metadata extras for read and write
  Services/VideoConverter.cs     ffprobe, export plans (container/codec/resolution/compression), clip plans, export size estimate, _EXP naming, ffmpeg run with progress, .part output
  Services/VideoConverter.Layers.cs  Layer compositing: PIP overlay, text burn-in, audio mix filter graph
  Services/LayerAudioFx.cs       Layer audio effects: speed/pitch clamps, ffmpeg and mpv filter chains
  Services/LayerPreviewPlayer.cs Second mpv per audio/video layer, synced to the editor transport
  Services/ThemeAccent.cs        Global accent color parser, shading and live resource replacement
  Services/TextFonts.cs          Font list, font file resolution, pixel size math for text layers
  Services/EditorProjectStore.cs Save-video cache: content fingerprint, load/save, startup keep/relocate/delete
  Services/EditorMath.cs         Crop boxes, aspect constraint, canvas/output math, filter graphs (pure)
  Services/EditorDocument.cs     Clip and layer lists, clipboard, working marks and crop, export selection (pure)
  Services/M3uPlaylist.cs        .m3u format and parse (pure)
  Services/SubtitleCueService.cs SRT/VTT parse, shift, SRT format, subtitle helper rules
  Services/AudioFilters.cs       EQ presets and normalization filter chain (pure)
  Services/ExportPresetsService.cs  Export presets file load/save
  Services/FramePreviewService.cs  ffmpeg frame extraction, in-memory LRU cache, storyboard planning
  Services/TitleStateService.cs  state.json: resume positions, recent items, per-title memory
  Services/LocalFileTrash.cs     Delete staging, undo restore, discard and stale purge
  Services/LibraryService.cs     Capture folder scan, thumbnail cache (ffmpeg or shell), CaptureClip model
  Services/ShellIntegration.cs   Per-user Explorer verbs (HKCU) with an in-memory registry seam
  Services/SingleInstance.cs     Primary-instance mutex, named pipe, secondary argument handoff
  Services/UrlInspector.cs       Direct media / HLS / DASH / local file classification
  Services/YtDlpService.cs       yt-dlp metadata runs and pipe-fallback arguments
  Services/FormatSelector.cs     Quality presets to yt-dlp formats / URLs
  Services/MpvController.cs      mpv + yt-dlp lifecycle, pipe fallback, IPC property/event handling
  Services/PlaybackDiagnostics.cs  Rotating playback.log writer (load, poll, seek, scale, preview, UI gaps)
  Services/MpvIpcClient.cs       Named-pipe JSON IPC client
  Services/MpvJson.cs            Small JSON helpers
  Services/ErrorFormatter.cs     Readable DRM / network / yt-dlp / mpv errors
  Services/OpenSubtitlesService.cs  Search, download, login and 24-hour token cache, temp cleanup
  Services/BuiltInSubtitleService.cs  Downloads site subtitles (VTT/SRT) to a temp folder
  Services/SpeechSetup.cs        Whisper engine/model paths and Hugging Face model download
  Services/WasapiLoopbackCapture.cs  WASAPI loopback capture, mono mix, 16 kHz resample, chunks
  Services/LocalSpeechService.cs whisper-server.exe lifecycle, /inference posts, temp SRT, cues
  Services/JobObjectManager.cs   Kill-on-close Job Object
  Services/SettingsService.cs    Atomic settings.json load/save
  Services/WindowAppearance.cs   DWM rounded corners and dark title bars
  Styles/Theme.xaml              Palette and typography tokens
  Styles/Controls.xaml           Buttons, toggles, sliders, text boxes, combos, scrollbars
  Views/SettingsWindow.xaml(.cs) Settings dialog (grouped category sidebar, active category tint, content in the same order)
  Views/ImageViewerWindow.xaml(.cs) Image viewer window: queue, Previous/Next, wheel zoom, drag pan, overlay scrollbars, fullscreen, SVG viewing, Edit and Details
  Views/ImageEditorWindow.xaml(.cs) Image editor window: tools, project save, export
  Views/ImageExportChoiceWindow.xaml(.cs) Export choice: Replace original or Save as a new copy
  Views/MediaDetailsWindow.xaml(.cs) Details metadata window (read, edit, add and remove tags)
  Views/ConverterWindow.xaml(.cs) Export window (regular, batch, modal clip mode, presets)
  Views/LibraryWindow.xaml(.cs) Non-modal Library window (playlist queue with .m3u load/save + capture thumbnails)
  Views/WhatsNewWindow.xaml(.cs) Release notes shown once after an automatic update
  Views/ToolsGuideWindow.xaml(.cs) Install tools guide (ffmpeg one-click install, whisper/OpenSubtitles links)
  Views/AddAudioWindow.xaml(.cs) External audio URL/file dialog
  Views/ExitEditorDialog.xaml(.cs) Editor Mode exit confirmation
  Views/NamePromptDialog.xaml(.cs) Preset name prompt
  Views/ReplayOverlayWindow.cs   Round Replay button shown over the last frame
  Views/LayerPreviewWindow.cs    Owned, non-activating picture-in-picture overlay window for a video layer
  Assets/Spektor.ico            App icon
  app.manifest                   Per-monitor V2 DPI, Windows 10/11 compatibility, asInvoker
src/Spektor.Checks/
  Spektor.Checks.csproj         No-NuGet console check runner referencing the app
  Program.cs                     Runner plus FakePlaybackEngine and shared helpers
  Program.PureChecks.cs          Settings, editor math/document, cues, audio, .m3u, titles, presets, preview helpers
  Program.PlaybackChecks.cs      Editor hold, loops, chapters, resume, repeat/shuffle, audio filters, screenshots
  Program.EndAndTimelineChecks.cs  Skip-to-end clamping, timeline seek after the end, editor edge auto-scroll helpers
  Program.ConverterChecks.cs     Clip plans, estimates, presets, real ffmpeg E2E and clip E2E (env-gated)
  Program.FrameRateChecks.cs     Frame rate badge, per-title prefs, export and clip plans, metadata/image edit helpers, real ffmpeg frame rate E2E (env-gated)
  Program.RealMpvChecks.cs       Real bundled mpv seek-to-end, seek-back and hover frame extraction checks (env-gated)
  Program.TrashChecks.cs         LocalFileTrash: stage, undo, discard, restore rename, stale purge
  Program.UpdateChecks.cs        AppUpdater: version tags, release list, changelog text, apply script, pending notes
```

## Checks

No test framework or NuGet package is used. The console runner returns exit code 1 when a check fails.
It has 26 checks that run by default, plus 6 real-tool checks when `SPEKTOR_FFMPEG_E2E=1`.

Default checks: media intake, image file routing and zoom math, binary lookup, the playback session
against a fake engine (queue, errors, audio-only, subtitles, failures, local playback, replay, link
timeout, skip-to-end), editor timeline helpers, converter plans and progress, Explorer verbs with an
in-memory registry, local file trash (stage, undo, discard, rename on clash, stale purge),
single-instance framing, auto-update helpers (version tags, release-list parsing, changelog text, apply
script, pending notes, yt-dlp/mpv version and release parsing, tool-swap script text, ffmpeg zip
extraction), pure services (settings, editor math/document, cues, audio filters, `.m3u`,
title state, presets, preview helpers), editor extensions (clip window, layers, clipboard, text,
audio effects, accent, project cache), playback extras (editor hold, loops, chapters, resume,
per-title memory, repeat/shuffle, screenshots), clip plans (plain and layered), and frame rate plans
plus metadata and image edit helpers.

Env-gated real-tool checks: a real ffmpeg conversion, clip export (accurate trim, crop, 9:16 blur
fill, 9:16 black bars, fast copy), layered clip export, frame rate export (10 fps source at source
rate, 30 fps with 240p cap, 20 fps clip where Copy falls back to encoding), a real mpv test that
seeks to the end and back, and real ffmpeg hover frame extraction.

```powershell
dotnet build src/Spektor.Checks/Spektor.Checks.csproj -c Release
.\src\Spektor.Checks\bin\Release\net8.0-windows\win-x64\Spektor.Checks.exe

# Include the real-tool checks (use your own paths):
$env:SPEKTOR_FFMPEG_E2E = "1"
$env:SPEKTOR_FFMPEG  = "C:\path\to\ffmpeg.exe"
$env:SPEKTOR_FFPROBE = "C:\path\to\ffprobe.exe"
$env:SPEKTOR_MPV     = "C:\path\to\Spektor\bin\mpv.exe"
.\src\Spektor.Checks\bin\Release\net8.0-windows\win-x64\Spektor.Checks.exe
```

Git Bash equivalent:

```bash
SPEKTOR_FFMPEG_E2E=1 SPEKTOR_FFMPEG=/c/path/to/ffmpeg.exe SPEKTOR_FFPROBE=/c/path/to/ffprobe.exe SPEKTOR_MPV=/c/path/to/mpv.exe \
  ./src/Spektor.Checks/bin/Release/net8.0-windows/win-x64/Spektor.Checks.exe
```

Set `SPEKTOR_MPV` to `mpv.exe` to also run the size-estimate probe check.

`.github/workflows/build.yml` runs the Release build and the default checks on `windows-latest` for
every push and pull request.
