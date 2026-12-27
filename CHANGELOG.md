# Changelog

All notable changes to Spektor are listed here. Versions follow
[Semantic Versioning](https://semver.org/).

## [1.1.0] - 2026-12-27

### **Highlights**

·	**Automatic updates.** With **Keep Spektor up to date automatically** on (the default), Spektor checks GitHub for a newer release after it starts and downloads the installer in the background. The update installs when you close Spektor: the new setup installs over the old version, your settings, history, projects and extra tools in `bin` stay, the new version is checked, then old files that are not part of the new version are removed. A failed setup leaves the old version in place.

·	**What's new after each update.** The next start shows the release notes of the new version in a **What's new** window.

·	**Updates settings page.** Turn automatic updates off, see the installed version, and use **Check now** for a manual GitHub check.

·	**Automatic updates work with the setup install.** Portable and zip copies keep manual updates.

## [1.0.0] - 2026-12-26

First public release.

### Highlights

- Native Windows video player built on C# / WPF and mpv. No Electron, WebView2 or browser engine.
- Local playback with files, folders, queues, resume, recent items and `.m3u` playlists.
- Streaming-site links resolved with yt-dlp, with quality presets, split audio/video handling and
  a silent-stall watchdog that reloads a stalled link once at the same position.
- Editor Mode: crop, clips, layered video/audio/text, live preview and ffmpeg clip export.
- Image viewer and image editor: zoom, pan, queue, crop, rotate, flip, resize, color, annotations,
  watermark, saved projects and PNG/JPEG/WebP export.
- Export to MP4, MKV, WebM and MOV with codec, resolution, frame rate and compression choices,
  presets and batch export. Needs `ffmpeg.exe`.
- Subtitles: site subtitles, OpenSubtitles search with your own key, and optional speech captions
  through whisper.cpp.
- Details window for reading and editing media metadata.
- Library window with capture-folder thumbnails.
- Player tools: A-B loop, chapters, screenshots, hover frame previews, storyboard, mini-player,
  fullscreen, global media keys and the Details (metadata) window.
- Explorer right-click entries: "Open in Spektor" and "Open with Spektor Editor".
- Delete a local video from the app. The file moves to `%LOCALAPPDATA%\Spektor\trash` and an
  8-second toast offers **Undo**. Undo restores the file, its recent card and its resume position.
  The file is deleted for good when the toast ends, another toast replaces it, or the app closes.
- Replay button at the end of a video stays on screen and replays in place.

### Fixes

- Hover frame preview popup now opens centered on the pointer. It is placed from explicit
  screen coordinates, so Windows display scaling and the handedness (menu alignment) setting
  do not move it.

### Packaging

- `Spektor-1.0.0_setup.exe`: per-user installer (NSIS), no admin rights needed.
- `Spektor-1.0.0_portable.exe`: single-file portable launcher (NSIS), unpacks next to itself.
- `Spektor-1.0.0-win-x64.zip`: plain folder with the self-contained app and `bin\` tools.
- All packages include the .NET 8 runtime, `mpv.exe` v0.42.0 and `yt-dlp.exe` 2026.12.12.
- Not code-signed yet: Windows SmartScreen can show a warning on first run.
