# Changelog

All notable changes to Spektor are listed here. Versions follow
[Semantic Versioning](https://semver.org/).

## [1.3.0] - 2027-01-02

### **Highlights**

·	**Theme presets and light mode.** **Settings > Editor and appearance** now has **Theme** presets: **Midnight** (charcoal and violet, the default), **Ember** (warm brown and amber), **Tide** (navy and ocean blue) and **Moss** (forest green). Each preset changes the whole palette, not only the accent: window surfaces, panels, bars, borders, text, selection and accent. **Appearance** has **Dark**, **Light** and **Follow Windows**; Follow Windows switches between the dark and light palette with the Windows app light/dark setting and updates live. Choosing a preset selects its matching accent; the accent picker still overrides it. The seek bar, editor timeline, storyboard strip, subtitle lane and title bars repaint with the new colors. The Settings window previews theme changes live; **Cancel** restores the saved theme.

·	**Paste images and files.** `Ctrl+V` and the Paste button now check the clipboard in this order: a copied image opens in the image viewer (saved as a PNG under `%LOCALAPPDATA%\Spektor\pasted\`; playback pauses while it opens), copied files or folders from Explorer open like a drop, then copied link or path text plays as before. Pasting still works from the main window only.

·	**GIF and animated WebP export.** Export and clip export now offer **GIF (animated)** and **Animated WebP** file types. They encode frame by frame at 15 fps by default, or the chosen frame rate, and leave out the sound track. GIF builds a color palette from the Compression slider (96, 160 or 256 colors) and loops forever; animated WebP uses the `libwebp_anim` encoder with quality from Compression and loops forever. Clips with active editor layers cannot use GIF or animated WebP; choose MP4, MKV, WebM or MOV for those clips. File size estimates are not shown for GIF or animated WebP.

·	**Replace the original from Export.** The Export window in Editor Mode (clip export) has a new **Replace the original video file instead of making a new file** toggle. It works with one clip or part at a time and with MP4, MKV, WebM and MOV source files. With it on, the file type locks to the source file type. Spektor encodes to a temporary `.spektor-replace.part` file in the source folder while playback and Editor Mode keep working. When the encode finishes, Spektor leaves Editor Mode (asking first if there is unsaved work) and stops playback, then swaps the finished file over the original. A failed or cancelled encode leaves the editor and the original untouched. No backup is kept. Editor Mode reopens the new file after the swap. Replace works for single clip exports only; **Export all clips** keeps making new files.

·	**Compare export window.** After a finished single export or single clip export, Spektor asks **Compare export**. Choose it and a new window plays the original and the exported file side by side, each with its own player. The original is audible and the export is muted. The window has Play/Pause, Restart both and Close, and it does not block the main window. Batch exports and replaced originals do not ask.

·	**Export folders under `C:\Videos\Spektor`.** Every export now goes under `C:\Videos\Spektor` by default: player, batch, image, subtitle, playlist and image-editor exports go to `exports\`, and clips cut in Editor Mode go to `clips\`. **Settings > Media and tools > Export folder** changes the base folder; leave it empty for `C:\Videos\Spektor`. The Export, image viewer, image editor and Library save dialogs open in these folders. Batch image convert has its own output folder field.

·	**Open a folder button.** The empty start page now has an **Open a folder** button next to **Open a file**. It loads the known media files directly inside the chosen folder into the queue as a playlist and starts the first one, so you can step through them.

·	**Playlist Previous and Next arrows.** When the queue has videos and Editor Mode is off, the status strip now shows colored triangle **Previous** and **Next** buttons. They move to the previous or next queue item.

·	**Auto next toggle.** The status strip now has an **Auto next** toggle next to the **Previous** arrow. It is off by default: when a video ends, playback holds on the last frame and shows **Replay** instead of moving to the next queue item. Turn **Auto next** on to start the next item automatically. **Repeat All** and **Shuffle** switch items only while **Auto next** is on; **Repeat One** still restarts the same item. The switch is saved in your settings.

·	**Auto playlist.** With **Auto playlist** on (the default, in **Settings > Interface**), opening a local file or folder while another item is loaded in the player adds the new item to the end of the current queue and jumps to it, so the earlier item stays one **Previous** click away. This applies to the open dialog, drops, the URL bar, pasted paths and Explorer launches. **Open a folder**, the folder picker and jump-list folder tasks still replace the queue. Turn the setting off to make every new open replace the queue again.

·	**Taskbar jump list.** Right-click the Spektor taskbar icon for **Open a file…**, **Open a folder…**, and a **Recent** list of up to five recent local files that still exist. The list updates when recent items change and when Spektor starts.

·	**Batch image convert and resize.** The image viewer has a new **Batch…** button. It opens a window that converts many images to PNG, JPEG or WebP and fits them inside a maximum width and height. Aspect ratio is kept and smaller images are never upscaled. Files are saved as `<name>_EXP` in the chosen output folder; existing files are never overwritten. SVG files are skipped and animated GIF/WebP files export their first frame. PNG and JPEG use the built-in Windows encoders; WebP needs `ffmpeg.exe`.

### **Fixes**

·	**Transparent icon corners in shortcuts and Explorer entries.** The release build now ships the app icon with transparent corners, so new shortcuts and the **Open in Spektor** / **Open with Spektor Editor** Explorer right-click entries no longer show a black box around the icon. Spektor asks Explorer to refresh shell icons when it installs the context-menu entries and when it starts, so existing entries pick up the new icon. Shortcuts that point at an older version's exe keep the old icon until they point at the new exe.

## [1.2.0] - 2026-12-31

### **Highlights**

·	**SVG viewing.** The image viewer now opens SVG files. Spektor draws SVG images from their vector shapes, so they stay sharp at every zoom level. It reads shapes, paths (lines, curves and arcs), groups, transforms, fills, strokes, gradients, clip paths, `use`, CSS style rules and simple text. Filters, masks, patterns, markers, animations, scripts and external images are skipped, and no external file or network resource is loaded; when a file uses skipped parts, the viewer shows a short note naming them. SVG files open from the picker, drag and drop, folders, command-line paths and Explorer entries like other images. Fit scales small SVG files up to the window size; 1:1 shows the SVG at its own size. The Details window shows an SVG's size, viewBox, element count, title and description, read-only. **Edit** is disabled for SVG files.

·	**Scroll around a zoomed image.** The image viewer now shows overlay scrollbars on the sides where a zoomed image is larger than the viewport. Scroll with the thumb or the track, drag the image, or zoom around the pointer with the mouse wheel. SVG images zoom up to 32x and stay sharp. The top bar shows the `SVG` label and the logical size for SVG files.

### **Fixes**

·	**Manual correction.** The Limitations section of the manual now matches the 1.1.5 tool updates: the setup install keeps `mpv.exe` and `yt-dlp.exe` up to date.

## [1.1.5] - 2026-12-29

### **Highlights**

·	**Install tools from Settings.** **Settings > Media tool paths** has a new **Install tools…** button. It opens a short guide for the optional tools. For ffmpeg and ffprobe the guide has an **Install to bin folder** button that downloads the Windows build from gyan.dev and copies `ffmpeg.exe` and `ffprobe.exe` into Spektor's `bin` folder. The files work at once; no restart is needed. The guide also shows which tools are found, opens the download pages, copies the `winget install -e --id Gyan.FFmpeg` command, and gives the steps for `whisper-server.exe` (speech captions) and the OpenSubtitles API key.

·	**mpv and yt-dlp update automatically.** With automatic updates on, the setup install now also checks GitHub for the newest `yt-dlp.exe` release and the newest `mpv.exe` Windows build after it starts. New tool files download in the background and replace the bundled ones in `bin` when you close Spektor. A waiting Spektor update already includes the newest tools, so separate tool downloads are skipped then. The update does not touch `ffmpeg.exe`, `ffprobe.exe` or a tool path you set in Settings.

·	**Every release ships the newest tools.** Each release now includes the newest `mpv.exe` and `yt-dlp.exe` that are available at build time. This release includes `mpv.exe` v0.42.0-269-gafd386480 (shinchiro Windows build, built 2026-12-10) and `yt-dlp.exe` 2026.12.12.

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
