# Spektor

A lightweight native Windows video player with an editor, image viewer and converter built in.
Spektor is a C# / WPF (.NET 8) desktop app. Playback runs in `mpv.exe`; streaming links are resolved
with `yt-dlp.exe`. There is no Electron, WebView2 or browser engine.

> [!WARNING]
> **AI notice:** Spektor was coded by AI, with human direction and testing. Expect mistakes and
> bugs. Keep backups of the files you open in it.

## Features

- **Local playback**: open any file type mpv plays, drag in files or folders, use **Open a folder** to play a whole folder, and queue items in the Library window. Auto playlist adds a newly opened file to the current queue so **Previous** and **Next** arrows in the status strip step through it. **Auto next** next to **Previous** controls whether a finished video moves to the next item (off by default).
- **Themes**: four presets (Midnight, Ember, Tide, Moss), each with a dark and light palette, plus Follow Windows. The accent color is still adjustable.
- **Paste media**: `Ctrl+V` opens a copied image in the image viewer, opens copied files like a drop, or plays copied link or path text.
- **Links**: paste a video page, direct stream or playlist link. Spektor resolves it with yt-dlp and plays it in mpv. Standard playback does not download a file.
- **Editor Mode**: crops, clips, layered video/audio/text, live preview and ffmpeg clip export.
- **Image viewer and editor**: zoom, pan, scrollbars, SVG viewing, fullscreen and a queue; crop, rotate, flip, resize, color, annotations, watermark, saved projects and PNG/JPEG/WebP export.
- **Export**: MP4, MKV, WebM, MOV, GIF and animated WebP with codec, resolution, frame rate and compression choices, presets, batch export and an optional side-by-side **Compare export** window. Exports go to `C:\Videos\Spektor\exports`; Editor Mode clips go to `C:\Videos\Spektor\clips`. Needs `ffmpeg.exe`.
- **Replace original**: Editor Mode clip export can swap the result over the original video file instead of making a new one (single clip, MP4/MKV/WebM/MOV).
- **Batch image convert**: convert and resize many images to PNG, JPEG or WebP from the image viewer.
- **Player tools**: resume and recent items, A-B loop, chapters, `.m3u` playlists, taskbar jump list, screenshots, hover frame previews, storyboard, mini-player, fullscreen, global media keys.
- **Subtitles**: site subtitles, OpenSubtitles search (your own API key), and optional speech captions through whisper.cpp.
- **Details**: read and edit media metadata.
- **Library**: capture-folder thumbnails.
- **Auto-update**: checks GitHub for a newer release after startup, downloads it in the background and installs it over the current version when you close the app. It also updates the bundled `mpv.exe` and `yt-dlp.exe` when newer builds are out. A failed install leaves the old version in place. The next start shows what's new. On by default; turn it off in Settings > Updates. Works with the setup install.
- **Delete with Undo**: delete a local video from the app. An 8-second toast can restore the file, its recent card and its position.
- **Explorer entries**: "Open in Spektor" and "Open with Spektor Editor" in the right-click menu (optional).

See the [manual](docs/MANUAL.md) for every feature, shortcut and setting.

## Download

Get the latest release from the [Releases page](../../releases/latest).

| File | Use |
| --- | --- |
| `Spektor-1.3.0_setup.exe` | Recommended. Installs for the current Windows user only. No admin rights needed. Adds Start Menu and desktop shortcuts. Updates itself when a new release is out, and keeps `mpv.exe` and `yt-dlp.exe` up to date. |
| `Spektor-1.3.0_portable.exe` | Single file. First run unpacks the app into a `Spektor-1.3.0` folder next to the exe and starts it. No install and no registry entries. |
| `Spektor-1.3.0-win-x64.zip` | Plain folder with `Spektor.exe` and `bin\`. Extract and run. |

All three include the .NET 8 runtime, `mpv.exe` v0.42.0-269-gafd386480 (shinchiro build, built 2026-12-10)
and `yt-dlp.exe` 2026.12.12. Nothing else is needed for playback or links.

> **Windows warning**: the exe files are not code-signed yet. Windows SmartScreen can show
> "Windows protected your PC". Click **More info**, then **Run anyway**.

**Requirements**: Windows 10 or 11, 64-bit.

### Optional but recommended: ffmpeg and ffprobe

`ffmpeg.exe` and `ffprobe.exe` are not bundled, but many features depend on them: Export, Editor Mode
clip export, hover frame previews, storyboard, WebP image export and Library thumbnails. Without them,
Export and clip export do not work.

Spektor looks for them in this order: the path in Settings, the `bin` folder next to `Spektor.exe`,
then a folder on the Windows `PATH`.

**Option 1: inside Spektor (easiest)**

Open **Settings > Media tool paths** and click **Install tools…**. In the guide, click **Install to bin folder**.
Spektor downloads the Windows build from [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) and copies `ffmpeg.exe`
and `ffprobe.exe` into its `bin` folder. They work at once; no restart is needed. The same guide has download
links, the winget command and steps for `whisper-server.exe`.

**Option 2: winget**

Open a terminal and run:

```
winget install -e --id Gyan.FFmpeg
```

This installs both tools and adds them to `PATH`. Restart Spektor after the install. You can also copy this
command from the **Install tools…** guide.

**Option 3: manual download**

1. Download a Windows build: `ffmpeg-release-essentials.zip` from [gyan.dev](https://www.gyan.dev/ffmpeg/builds/),
   or a `win64-gpl` build from [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds/releases).
2. Extract the zip.
3. Copy `ffmpeg.exe` and `ffprobe.exe` from the build's `bin` folder into Spektor's `bin` folder (next
   to `Spektor.exe`). For the setup install, that is `%LOCALAPPDATA%\Programs\Spektor\bin`. For the
   portable and zip downloads, it is the `bin` folder in the folder where `Spektor.exe` sits.
4. Start Spektor.

You can also keep the two files anywhere and set their paths in Settings, under **Media tool paths**
(fields `ffmpeg.exe (converter, previews)` and `ffprobe.exe (converter)`).

### Other optional tools (not included)

- **Speech captions**: `whisper-server.exe` from whisper.cpp and a speech model (about 574 MB,
  downloaded in Settings). The **Install tools…** guide in Settings > Media tool paths has the download
  steps for the engine.
- **OpenSubtitles API key**: for OpenSubtitles search.

## Quick start

1. Run `Spektor.exe`.
2. Drop a video on the window, press `Ctrl+O`, or paste a link, image or file with `Ctrl+V`.
3. `Space` plays and pauses, `F` toggles fullscreen, the arrow keys skip and change volume, and `?` shows all keys.

## Privacy

Spektor has no telemetry and no accounts. It sends no usage data.

The app contacts the network only for links you open (through yt-dlp and mpv), the update checks on
GitHub (Spektor releases, `mpv.exe` and `yt-dlp.exe`, when auto-update is on or when you click **Check now**
in Settings), the ffmpeg download from gyan.dev when you click **Install to bin folder** in the Install tools
guide, and features you turn on: OpenSubtitles search and login with your own key, and the whisper model
download from Hugging Face. Settings, recent items, resume positions, logs and saved editor projects stay on your
PC under `%LOCALAPPDATA%\Spektor`. Images pasted from the clipboard are saved under `%LOCALAPPDATA%\Spektor\pasted`.
When you delete a local video in the app, the file moves to
`%LOCALAPPDATA%\Spektor\trash` and is deleted for good when the 8-second undo window ends.

## Build from source

See [docs/DEVELOPING.md](docs/DEVELOPING.md).

## License

Spektor's own source code is released under the [MIT License](LICENSE). Bundled third-party tools
keep their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
