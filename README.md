# Spektor

A lightweight native Windows video player with an editor, image viewer and converter built in.
Spektor is a C# / WPF (.NET 8) desktop app. Playback runs in `mpv.exe`; streaming links are resolved
with `yt-dlp.exe`. There is no Electron, WebView2 or browser engine.

<p align="center"><img src="docs/screenshots/main.png" width="820" alt="Spektor main window"></p>
<p align="center"><img src="docs/screenshots/editor.png" width="820" alt="Spektor Editor Mode"></p>
<p align="center"><img src="docs/screenshots/export.png" width="300" alt="Spektor Export window"></p>

## Features

- **Local playback**: open any file type mpv plays, drag in files or folders, and queue items in the Library window.
- **Links**: paste a video page, direct stream or playlist link. Spektor resolves it with yt-dlp and plays it in mpv. Standard playback does not download a file.
- **Editor Mode**: crops, clips, layered video/audio/text, live preview and ffmpeg clip export.
- **Image viewer and editor**: zoom, pan, fullscreen and a queue; crop, rotate, flip, resize, color, annotations, watermark, saved projects and PNG/JPEG/WebP export.
- **Export**: MP4, MKV, WebM and MOV with codec, resolution, frame rate and compression choices, presets and batch export. Needs `ffmpeg.exe`.
- **Player tools**: resume and recent items, A-B loop, chapters, `.m3u` playlists, screenshots, hover frame previews, storyboard, mini-player, fullscreen, global media keys.
- **Subtitles**: site subtitles, OpenSubtitles search (your own API key), and optional speech captions through whisper.cpp.
- **Details**: read and edit media metadata.
- **Library**: capture-folder thumbnails.
- **Delete with Undo**: delete a local video from the app. An 8-second toast can restore the file, its recent card and its position.
- **Explorer entries**: "Open in Spektor" and "Open with Spektor Editor" in the right-click menu (optional).

See the [manual](docs/MANUAL.md) for every feature, shortcut and setting.

## Download

Get the latest release from the [Releases page](../../releases/latest).

| File | Use |
| --- | --- |
| `Spektor-1.0.0_setup.exe` | Recommended. Installs for the current Windows user only. No admin rights needed. Adds Start Menu and desktop shortcuts. |
| `Spektor-1.0.0_portable.exe` | Single file. First run unpacks the app into a `Spektor-1.0.0` folder next to the exe and starts it. No install and no registry entries. |
| `Spektor-1.0.0-win-x64.zip` | Plain folder with `Spektor.exe` and `bin\`. Extract and run. |

All three include the .NET 8 runtime, `mpv.exe` v0.42.0 and `yt-dlp.exe` 2026.12.12. Nothing else is
needed for playback or links.

> **Windows warning**: the exe files are not code-signed yet. Windows SmartScreen can show
> "Windows protected your PC". Click **More info**, then **Run anyway**.

**Requirements**: Windows 10 or 11, 64-bit.

### Optional tools (not included)

- **`ffmpeg.exe` and `ffprobe.exe`**: needed for Export, clip export, hover frame previews,
  storyboard, WebP image export and Library thumbnails. Put them in the `bin` folder, set their paths
  in Settings, or install them on PATH.
- **Speech captions**: `whisper-server.exe` from whisper.cpp and a speech model (about 574 MB,
  downloaded in Settings).
- **OpenSubtitles API key**: for OpenSubtitles search.

## Quick start

1. Run `Spektor.exe`.
2. Drop a video on the window, press `Ctrl+O`, or paste a link with `Ctrl+V`.
3. `Space` plays and pauses, `F` toggles fullscreen, the arrow keys skip and change volume, and `?` shows all keys.

## Privacy

Spektor has no telemetry and no accounts. It sends no usage data.

The app contacts the network only for links you open (through yt-dlp and mpv) and for features you
turn on: OpenSubtitles search and login with your own key, and the whisper model download from
Hugging Face. Settings, recent items, resume positions, logs and saved editor projects stay on your
PC under `%LOCALAPPDATA%\Spektor`. When you delete a local video in the app, the file moves to
`%LOCALAPPDATA%\Spektor\trash` and is deleted for good when the 8-second undo window ends.

## Build from source

See [docs/DEVELOPING.md](docs/DEVELOPING.md).

## License

Spektor's own source code is released under the [MIT License](LICENSE). Bundled third-party tools
keep their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
