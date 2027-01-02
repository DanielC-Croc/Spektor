# Spektor Manual

Full manual for Spektor 1.3.0. See the [README](../README.md) for download, quick start and the feature list.

## Using Spektor

Paste a link, image or file, or drop a file on the window. `Ctrl+V` pastes from anywhere in the main window;
`Ctrl+O` opens a local file.

| Shortcut | Action |
| --- | --- |
| `Space` | Play / pause |
| `Left` / `Right` | Skip back / forward by the configured skip seconds (default 10 s) |
| `Up` / `Down` | Volume +/− 5% |
| `F` or double-click the video | Toggle fullscreen |
| `Esc` | Leave fullscreen (also closes a popover) |
| `M` | Mute |
| `Ctrl+M` | Toggle mini-player |
| `Ctrl+V` | Paste: a copied image opens in the image viewer, copied files open like a drop, link or path text plays |
| `Ctrl+O` | Open a local file |
| `,` / `.` | Step one frame back / forward |
| `Home` | Start from 0 |
| `S` | Save a PNG screenshot (a toast with **Open** shows the saved image in the image viewer) |
| `A` / `B` | Set A–B loop start / end |
| `X` | Clear the A–B loop |
| `PageUp` / `PageDown` | Previous / next chapter |
| `?` or `F1` | Keyboard cheat sheet |

Editor Mode has its own keys; see [Editor Mode](#editor-mode). The `?  Shortcuts` button on the start page
opens the cheat sheet with the mouse.

### Image viewer

Image files open in a separate viewer window instead of the player: there is no video surface and no
playback controls; it has viewing tools, a Details metadata window and an image editor.

- Open images with the player's **Open** picker or the viewer's **Open** button (`Ctrl+O`), drag files or
  folders onto either window, start Spektor with image files (`Spektor.exe photo.jpg`), or use the Explorer
  right-click entry. Starting with images only opens the viewer without the player window.
- Supported: PNG, JPEG/JFIF, BMP, GIF (first frame), TIFF, ICO, WebP and SVG. WebP needs a Windows WebP codec;
  the viewer shows a clear message when this PC cannot decode it. SVG files are drawn by the built-in vector
  reader, so they stay sharp at every zoom level and zoom up to 32x. Fit scales a small SVG up to the
  window size; raster images stay at 100% in Fit.
- Images go into a queue (toggle **Queue** in the top bar). **Previous** and **Next**, or the `Left` and
  `Right` keys, scroll through the queue; `Home` / `End` jump to the first or last image, and `Delete`
  removes the current image.
- The mouse wheel zooms around the pointer. Drag the image, or use the scrollbars that appear on the
  sides of a zoomed image, to scroll around it. Double-click toggles Fit and 1:1; `+` / `−` zoom, `0` fits,
  `1` shows 100%. `F11` toggles fullscreen and `Esc` leaves it.
- A folder opens in the viewer only when it holds images and no video or audio files (natural order).
  Folders with media, video and audio files, links and playlists stay with the player. When one picker
  choice or drop has both, videos play in the player and images open in the viewer.
- **Details** in the viewer's top bar opens the metadata window for the current image: read tags and file
  info, edit values, add or remove tag rows and save. PNG, JPEG and TIFF are writable; BMP, GIF, ICO, WebP
  and SVG show their metadata read-only. For an SVG the Details window shows its size, viewBox, element count,
  title and description. After saving, the image reloads from disk.
- **Edit** in the viewer's top bar opens the [image editor](#image-editor) for the current image. SVG images
  are view-only: **Edit** is disabled for them.
- **Batch…** in the viewer's top bar opens the **Batch image convert and resize** window with the viewer's
  non-SVG images already in the list. Add more files or folders, pick PNG, JPEG or WebP, set an optional
  maximum width and height, choose an output folder, then press **Convert all**. Images fit inside the box
  with their aspect ratio kept and are never upscaled; leave a box empty or 0 to keep that side. Files are
  saved as `<name>_EXP` (collisions add ` (1)`, ` (2)`); existing files are never overwritten. SVG files are
  skipped, and animated GIF/WebP files export their first frame. PNG keeps transparency and JPEG fills it
  with white. PNG and JPEG use the built-in Windows encoders; WebP needs `ffmpeg.exe`.
- Image links are not opened; the viewer is for local files and folders only.

### Image editor

**Edit** in the image viewer opens the editor in its own window for the current image. It works on single
frame images (photos, screenshots and other image files the viewer opens) and never changes the source
until you export.

- Tools: crop, rotate left/right, flip horizontal/vertical, resize with an optional aspect lock, background
  removal with a tolerance slider, brightness, contrast, saturation, temperature, presets (Vivid, Mono,
  Warm, Cool, Fade; **None** resets them), annotations (arrow, box, text with font size and color, color
  picker) and a text watermark with corner placement, opacity and size.
- Undo and redo cover edits, including slider drags and color picks as single steps. `Ctrl+Z` / `Ctrl+Y`
  undo and redo; `Ctrl+S` saves the project; `Ctrl+E` exports.
- **Save project** keeps the edit inside Spektor only (no file is written): the state is stored under
  `%LOCALAPPDATA%\Spektor\image-projects` and reopens automatically the next time you edit that image.
  **Reset** clears the edits; closing with unsaved changes asks before discarding.
- **Export…** renders the edits and asks what to do with the file:
  - **Replace original** writes the result over the source image (PNG, JPEG or WebP) and clears its saved
    project.
  - **Save as a new copy** keeps the original and writes a new file (you choose the name and folder). The
    copy opens in the viewer queue.
- Export format choices are PNG (lossless), JPEG and WebP. PNG and JPEG are encoded through Windows
  imaging; WebP uses `ffmpeg.exe` (libwebp).

### Local files, folders, and queues

- Every existing local file is accepted with any extension; mpv decides whether it can play it. Local files
  go straight into mpv without `yt-dlp.exe`, including uncommon audio and video formats.
- Open files with `Ctrl+O` (the picker accepts several files), drag files or folders onto the window, paste a
  path and press Enter, start Spektor with files or folders, or use the Explorer right-click entry.
- A folder expands to the known media files directly inside it, sorted in natural order (`clip 2` comes
  before `clip 10`). The empty start page has **Open a file** and **Open a folder** buttons; **Open a folder**
  picks a folder and plays every known media file directly inside it as a queue, one after another.
- **Auto playlist** (on by default, **Settings > Interface**): when a local file or folder is opened while
  the player already holds media and is not loading or at the end screen, Spektor appends the new item(s)
  to the current queue and jumps to the first new item. The earlier item stays in the queue, one **Previous**
  click away. This covers the file picker, drops, the URL bar, pasted paths, the start page and Explorer
  launches. **Open a folder** and the jump-list folder task still replace the queue. Turn the setting off to
  make every open replace the queue.
- Multiple items play as a queue. The status strip shows `Item N of M · Local file · <folder>`. The
  **Auto next** toggle next to the **Previous** arrow in the status strip controls what happens when a
  file ends. It is off by default: the video stays on its last frame with the Replay button. Turn **Auto
  next** on to start the next queue item automatically; Repeat All and Shuffle switch items only while
  Auto next is on, and Repeat One still restarts the same item. After the last item, the video stays on its last frame with a
  round **Play** button in the middle; press it (or `Space`) to replay the item from the start without
  reloading. The button lives in its own small overlay window. That window answers `WM_MOUSEACTIVATE`
  with `MA_NOACTIVATE` (on top of `WS_EX_NOACTIVATE`), so a press on the button never makes it the active
  window: the player keeps the foreground and the button is not hidden mid-click. The button also stays
  up while the pointer is on it, and the player becomes the active window again after Replay. The button
  follows the window when it moves and hides when Spektor is not the active window, so it does not float
  over other applications. It also hides while an idle, loading, setup or error panel
  covers the video, so a failed or empty link never shows Replay over a blank screen. At the end, click or drag the seek bar to any earlier time to
  dismiss the end screen and resume playback from there; the back arrow and the `Left` key also seek back
  from the end and resume playback. While the seek bar is held down, the video previews the frame at the
  pointer and follows the drag; playback pauses for the drag and resumes on release if it was playing.
  A forward skip that reaches or passes the total time lands on the total time and shows the normal end
  screen (or advances to the next queue item) instead of leaving the timeline behind the last frame.
  Each new open replaces the current queue; the Library window can add to it without stopping playback.
- Arrow buttons skip by the configured amount (small `10 s` label under each arrow). Small frame buttons
  above them move one frame back or forward and pause playback. Every skip shows a short YouTube-style
  badge on the video: `» 10 seconds`, `« 10 seconds`, or `» 1 frame` (repeated presses add up, for example
  `20 seconds`).
- Local files load into RAM: every local load gets a forward cache of at least 200 MB (or the larger
  Forward buffer limit from Settings), so a file up to 200 MB is read completely into memory and plays
  with no disk reads. Larger files keep a 200 MB lead and then buffer. Streaming links still use the
  Forward buffer limit from Settings. Nothing is cached to disk.
- A thin loaded-in-RAM bar sits directly above the seek bar: the dark grey track is the full duration and
  the white ranges show what mpv currently holds in memory. Each range from mpv's `seekable-ranges`
  (plus the forward span from `cache-end` / `cache-duration`) is drawn on its own, never merged across a
  gap. After a big seek the bar shows the old start range and the new range near the play position with an
  empty gap in the middle.
- The **Resolution** selector in the bottom bar is the only quality/resolution list. It changes with the
  detected video type: local files and direct links show **Source**, 1080p, 720p, 480p and preview live on
  the playing video; streaming-site links show **Best**, 1080p, 720p, 480p, **Audio Only** and reload with
  yt-dlp at the chosen version at the saved position. The selected value carries across the switch (Source
  and Best are the same value). Local files and direct links scale in place through mpv's `scale` filter
  with no reload and no position change (a cap needs software scaling, so hardware decoding turns off
  while a cap is active and returns on Source). Smaller files keep their size. In pipe-fallback mode a
  choice only caps the picture live. Small **Resolution** and **Playback** labels sit above the two
  bottom-bar boxes. A streaming link (single link or queue item) reloads at the chosen version, keeps the
  position, and resumes at that version on Replay; while yt-dlp is still resolving, the choice is applied as
  soon as the link opens.
- The **Playback** button in the bottom bar shows the current speed and frame rate as `speed:fps`, for
  example `2:60` for double speed at 60 fps or `1.5:30` for 1.5× at 30 fps. Click it to open the Playback
  popup: edit **Speed** (0.25×–4×, also quick chips 0.5, 1, 1.5, 2) and **Frame rate** (1–240 fps, quick
  chips Source, 24, 30, 60, 120; leave the field empty or press **Source** to use the video's own rate).
  Both apply live to the current video without reloading or losing position. A frame rate preview uses
  mpv's `fps` filter (frames are dropped or repeated), so hardware decoding is off while an override is
  active; Source restores the video's own rate. Editor Mode suspends the playback frame rate and quality
  filters while its preview owns the picture, then restores them on exit. When no override is set, the
  badge shows the rounded source rate reported by mpv (`container-fps`), or 60 before a video loads. Typing a value and pressing Enter
  applies it; invalid values show a short error and keep the old setting. The frame rate override is saved
  with the per-title memory.
- Local files never search OpenSubtitles. The CC popover hides that section for local playback; only
  embedded or local subtitle files are used, plus the speech-to-text fallback when it is enabled and the
  file has no subtitle track.
- Files with no video track (for example `.mp3`, `.flac`, `.m4a`, `.wav`) show an audio-only card with the
  title instead of an empty video surface.
- A local `.m3u` playlist file (not `.m3u8`, which stays an HLS stream) opens from the file picker, a drop,
  the Library window, or a path argument. Each `#EXTINF` title and location becomes a queue item; relative
  paths resolve against the playlist folder, missing files are skipped with a count, and links inside the
  playlist join the same queue.
- Spektor accepts either local files/folders or one link per open. A mix of local and remote input shows a
  message instead of guessing.

### Start page, resume, and recent items

- With **Remember playback state** on (default), Spektor stores resume positions, recent items and per-video choices
  in `%LOCALAPPDATA%\Spektor\state.json` (up to 40 entries). Closing or pausing saves at once; while playing
  it saves every few seconds.
- A file or link with a saved position resumes there when it loads. This needs a saved point more than 5
  seconds from the start and more than 5 seconds before the end. A toast says `Resumed at ... Press Home to
  start over.` `Home` starts from 0. Finished items clear their resume point; replay and wrap-around starts
  (Repeat One, Repeat All) start at 0.
- When the player is idle and recent items exist, the start page shows **Continue watching** (or **Recent**)
  as cards with a thumbnail, progress bar and time left. Click a card to play it, use the small `×` to remove
  one, **Show all** shows up to 12, and **Clear recent** clears the list. A missing local file shows as not
  found when clicked. A local card also shows a hover trash button that deletes the file itself (see below).
- Delete a local video from the app: the trash button in the status strip next to **File details…** deletes
  the open local file from disk, and a local recent card deletes its file from the start page. The file
  leaves its folder at once and waits in `%LOCALAPPDATA%\Spektor\trash` while a toast offers **Undo** for
  8 seconds. Undo moves the file back to its folder and restores its recent card and saved position; if
  another file now has that name, the restored file gets ` (restored)` in its name and the newer file stays
  untouched. When the toast ends, another toast replaces it, or the app closes, the staged copy is deleted
  for good. The Windows Recycle Bin is not used. Deleting the open file stops playback first so mpv releases
  the file; staged copies left by an earlier run are removed at startup. The recent-card `×` still only
  removes the card from the list and keeps the file.
- Per-video memory restores volume (0–300%), playback speed, playback frame rate, the chosen audio track, and the chosen subtitle
  track or subtitles-off choice for the same file or link. A stored choice wins over automatic subtitle
  selection; changing volume, speed, audio or subtitles later updates the stored choice.
- Turn **Remember playback position, recent items, and per-video audio/subtitle/speed/volume choices** off in
  Settings to stop saving and applying all of this; the state file stays on disk untouched.
- **Taskbar jump list**: right-click the Spektor taskbar icon for **Open a file…**, **Open a folder…** and a
  **Recent** list of up to five recent local files that still exist. A Recent entry opens that file; the
  list updates when recent items change and when Spektor starts.

### Explorer right-click menu

- Turn on **Add "Open in Spektor" and "Open with Spektor Editor" to the Explorer right-click menu** in
  Settings and save. The entries are added for the current Windows user only (`HKCU\Software\Classes`, no
  administrator rights) for all files (`*`), folders (`Directory`), and the empty background of a folder
  (`Directory\Background`, opens that folder). On Windows 11 the classic entries sit under **Show more
  options**.
- **Open in Spektor** uses the Spektor icon and runs `"<path to Spektor.exe>" "%1"` (or `"%V"` for the
  folder background) with `MultiSelectModel=Player`.
- **Open with Spektor Editor** is for files only, uses the Spektor icon, and runs
  `"<path to Spektor.exe>" --editor "%1"`. It opens the file in Editor Mode.
- Selecting several files and one **Open in Spektor** click starts Spektor once with all of them. Explorer
  launches are batched for 250 ms and become one queue. If Spektor is already open, the items open in that
  window.
- Clearing the checkbox and saving removes all four registry keys. While the checkbox is on, Spektor also
  refreshes the entries at startup, so a moved `Spektor.exe` is updated without saving Settings again.
  Spektor also asks Explorer to refresh shell icons (`SHChangeNotify`) when it writes the entries and at
  startup, so the entries and new shortcuts show the current app icon with transparent corners.

### Export

- The **Export** button in the bottom bar opens a separate, non-modal Export window. Playback continues in
  the main window while an export runs. (Editor Mode opens the same window in a modal clip mode; see
  [Editor Mode](#editor-mode).)
- Choose a source file and an output folder (or type the paths). The output folder defaults to
  `C:\Videos\Spektor\exports`; set the base folder in **Settings > Media and tools > Export folder**.
  Settings:
  - **File type**: MP4, MKV, WebM, MOV, GIF (animated), or Animated WebP. GIF and animated WebP always
    re-encode frame by frame at 15 fps by default (or the chosen frame rate), leave out the sound track, and
    loop forever. For GIF, Compression picks the color palette size (96 colors at 70 and above, 160 at 40
    and above, otherwise 256); for animated WebP it sets encoder quality (`95 - 0.65 × Compression`,
    clamped 20–95). Auto is the only codec choice and Audio is turned off for both. They have no file size
    estimate. Clips with active editor layers cannot use GIF or animated WebP; choose MP4, MKV, WebM or
    MOV for those clips.
  - **Resolution**: Keep source resolution, 2160p (4K), 1080p, 720p, 480p, or 360p. The cap only scales
    down (`scale=w=-2:h='min(ih,H)'`); smaller sources keep their height.
  - **Video codec**: Auto, Copy, H.264, H.265/HEVC, VP9, or AV1. Only codecs that fit the file type are
    listed (for example WebM offers Auto, Copy, VP9, AV1).
  - **Audio codec**: Auto, Copy, AAC, Opus, MP3, or FLAC, filtered the same way.
  - **Frame rate**: Keep source frame rate (copies or keeps the original rate), or 24, 25, 30, 50, 60, 120
    or 240 fps. A chosen rate always re-encodes video with the `fps` filter and `-r`; with Copy the export
    falls back to the default encoder for the file type. Audio is not changed by the frame rate.
  - **Compression** (0–100): maps to CRF for the chosen encoder (H.264 18–36, H.265 20–38, VP9 24–50,
    AV1 20–50) and audio bitrate 256k–96k. A line below the slider shows the current CRF and audio rate.
  - **Estimated file size** at the top of Export settings shows the predicted output size and updates when
    the source, file type, codec, resolution or compression changes. It probes the source with `ffprobe.exe`
    when available, otherwise with the bundled `mpv.exe`, so it works without ffmpeg installed. Copied streams keep the source
    bitrate; re-encoded video uses a bits-per-pixel estimate for the codec (H.264 0.085 bpp at CRF 23,
    H.265 0.055 at CRF 28, VP9 0.060 at CRF 31, AV1 0.045 at CRF 32, with every 6 CRF steps halving or
    doubling the bitrate), FLAC about 900 kbps, other audio the chosen bitrate, plus 1% container
    overhead. The line below gives the video and audio parts. Real output size depends on how much detail
    the video holds, so treat it as an estimate like Shutter Encoder's.
- Spektor probes the source with `ffprobe.exe` (or `mpv.exe` for the size estimate when ffprobe is missing). **Auto** copies streams that already fit the file type
  (H.264/H.265/AV1 for MP4, H.264/H.265 for MOV, common codecs for MKV, VP9/AV1 for WebM; compatible audio
  likewise) and otherwise re-encodes with software encoders (`libx264`, `libx265`, `libvpx-vp9`, `libsvtav1`,
  `aac`, `libopus`, `libmp3lame`, `flac`). **Copy** remuxes any codec the file type accepts; if a height cap,
  a chosen frame rate or a codec the file type rejects forces a re-encode, the default encoder for that file
  type is used and the plan text says so. An explicitly chosen codec always re-encodes so compression applies.
- Every exported file name ends in `_EXP` (for example `clip_EXP.mp4`). If the source name already ends in
  `_EXP`, the suffix is not doubled. ffmpeg writes to a `.part` file; only a finished file is renamed.
  Existing files are never overwritten: a name collision adds ` (1)`, ` (2)`, and so on before the extension.
- The window shows percentage, output time, and encoding speed. **Cancel** stops ffmpeg and removes the
  `.part` file. Closing the window during an export cancels it first.
- After a finished single export (or a single clip export), a prompt asks **Compare export**. Choose it and a
  new non-blocking window plays the original on the left and the export on the right, side by side, each
  with its own player. The original is audible and the export is muted. The window has **Play / Pause**,
  **Restart both** and **Close**. Batch exports and replaced originals do not show the prompt.
- If `ffmpeg.exe` or `ffprobe.exe` is missing, set its path in Settings. Leave the path empty to use
  `bin\ffmpeg.exe` or `bin\ffprobe.exe` next to `Spektor.exe`.

#### Presets

- The **Preset** row above File type lists `Custom` plus saved presets. **Save preset…** asks for a name (up
  to 40 characters); saving with an existing name replaces that preset. **Delete** removes the selected
  saved preset. Presets store File type, Video codec, Audio codec, Resolution, Frame rate and Compression;
  trim and crop are not part of a preset. Changing any option switches the row back to `Custom`. Presets are stored in
  `%LOCALAPPDATA%\Spektor\export-presets.json` and work in the regular window and in clip export.

#### Batch export

- The **Batch** section in the regular Export window exports files one after another with the settings shown
  at the moment **Export batch (N)** is pressed. **Add files…** adds files, **Add folder…** adds the media
  files directly inside a folder, and each row has **Remove**. Rows show `Waiting`, `Running`, `Done`,
  `Failed: ...` or `Cancelled`; **Clear finished** removes finished rows.
- Jobs run in list order, and a failed file does not stop the rest. **Cancel** stops the current file,
  removes its `.part` file and leaves later files waiting. Starting another batch runs every row again.
  Files use the normal `_EXP` naming and never overwrite existing files. Batch exports do not show the
  Compare export prompt.

### Library

- The **Library** button opens a separate, non-modal window with two sections:
  - **Playlist**: the current queue. **Add files…** and **Add folder…** append local items without stopping
    playback. **Load .m3u…** replaces the queue with an `.m3u` playlist and plays its first item; **Save
    .m3u…** writes the current queue to an `.m3u` file. Each row can **Play** (switch to that item) or
    **Remove**. The current item is highlighted.
    Drag rows to reorder them. Drop a clip or files anywhere in the playlist box (header, hint, rows or empty
    space) to add them without stopping playback: over the rows a purple insertion line marks the spot,
    anywhere else appends to the end.
  - **Captures**: every video in the capture folder (`%USERPROFILE%\Videos\Captures`, or `Videos` when that
    folder is absent), newest first. The **Grid** and **List** buttons in the Captures header switch the
    view and the choice is saved in `settings.json` (`libraryView`), so the window reopens in the same
    view. **Grid** shows thumbnail cards as before; **List** shows one
    compact row per clip from top to bottom with no thumbnails (double-click a row or press **Play** to
    play it, **Add to queue** appends it, drag a row into the playlist like a card). In Grid view one small
    thumbnail per clip is cached, in `%LOCALAPPDATA%\Spektor\thumbnails` (ffmpeg frame when `ffmpeg.exe`
    is configured, otherwise the Windows shell thumbnail provider); videos are not loaded into RAM until you
    press **Play**. Hover a card for about a quarter of a second to preview the last 5 seconds of the clip,
    muted. The preview starts a short-lived mpv process on the spot with caching and audio off; nothing is
    cached, stored or precomputed, and the preview stops as soon as the cursor leaves the card. The folder is
    scanned again every 5 seconds and when the window gains focus.
- **Change folder…** picks a different capture folder and saves it to Settings. The window can stay open
  while you use the main player.

### Top bar

- **Play** – submit the link or path. Direct `.m3u8`, `.mpd`, and media URLs go straight into mpv as a
  `loadfile` command. Other links are resolved in the background with `yt-dlp -J` (title, duration, thumbnail,
  formats). `--no-playlist` is the default; turn on **Load full playlists from links** in the Queue sidebar to
  queue every entry (`--yes-playlist`).
- **Link icon (File / URL)** – the link icon inside the left edge of the URL bar is a button. It opens a small
  menu with **File** (opens the file/folder picker and plays the selection) and **URL** (focuses and selects
  the URL bar so you can type or paste a link).
- **Paste icon** – the clipboard icon next to the link icon inside the URL bar pastes from the clipboard
  (same as `Ctrl+V`): a copied image opens in the image viewer (saved as a PNG under
  `%LOCALAPPDATA%\Spektor\pasted\`; playback pauses while it opens), copied files or folders open like a
  drop, and copied link or path text plays. Pasting works from the main window only, not in Editor Mode.
- **Remove current (eject icon)** – the icon at the right edge of the URL bar stops the current video, clears
  the queue and returns to the blank start page.
- **Playlist** – opens or closes the **Queue** sidebar. The sidebar can sit on the right (default) or the left
  side: use the dock button in its header or **Queue sidebar → Sidebar side** in Settings. Drag its inner edge
  where it meets the video area to resize it (220–640 px; the player area keeps room so the bottom controls do
  not clip); the width is remembered in Settings. The sidebar
  lists every queue item with its number and shows which item is playing. Each row has **Play** (switch to
  that item) and **Remove** (take it out of the queue). Drag rows to reorder them, and drop video files from
  Explorer, the Library, or a capture card anywhere in the sidebar to add them. The **Load full playlists
  from links** checkbox at the bottom of the sidebar applies to new streaming-site links only (off by
  default: one video per link; on: every item in the playlist link joins the queue), and the hint text under
  it says the same. Above that checkbox are **Repeat: off / all / one** (click to cycle) and a **Shuffle**
  toggle (enabled with 2 or more items; it changes automatic advance only). Both choices are saved.
- **Editor mode** (scissors icon, between Advanced and Play): enters [Editor Mode](#editor-mode) on the current
  local file, or opens a single-file picker when the player is idle. It is disabled while media loads and
  while a link plays (Editor Mode works with local files only).
- **Screenshot** (camera icon, beside Editor mode): opens a small menu with **Save PNG** (saved beside the
  source file, or in `Pictures\Spektor` for links) and **Copy to clipboard**. `S` saves a PNG directly and
  shows a **Screenshot taken** toast with an **Open** button; **Open** pauses a playing video and shows the
  saved image in the image viewer window. The toast stays for the seconds set by **Screenshot notification
  duration** in Settings (1–15 s, default 3 s). It also shows in fullscreen; the compact mini-player bar
  stays hidden there.
- **Pin** (top right, before minimize): keeps the window on top of other windows. The same option is in
  Settings → **Window and keys**.
- **Advanced** (the former **Headers** button; its purple dot shows when Referer or User-Agent is set) –
  expands a slim row with `Referer`, `User-Agent`, **Clear**, **Keep headers for next URL**, and
  **Details…**, plus a short explanation line. **Details…** opens the [Details window](#details-metadata) for
  the local photo or video that is open (links and pipe fallback show a toast that Details works with
  local files only). **Referer** is the page address the request claims to come from; some sites
  allow playback only when it names their own page. **User-Agent** is the browser or app name the request
  claims to be; some sites block unknown clients. Both are optional and only help when a link fails with
  errors such as 403. Leave them empty for normal playback.
  - Paste a cURL snippet (`-H "Referer: ..."`, `-H "User-Agent: ..."`, `-e`, `-A`) or plain `Name: value`
    lines into either field to fill both fields. `\r` and `\n` are stripped before any header is used.
  - Direct loads pass `user-agent=`, `referrer=`, and `http-header-fields=Referer: ...` as `loadfile` options.
  - yt-dlp paths pass `--referer` / `--user-agent` only when non-empty (main link, playlist items, and
    external audio links), and the same headers are attached to the resolved stream loaded into mpv.
    yt-dlp runs with `-v`; its verbose output is written to the yt-dlp log only when a lookup fails or
    times out.
  - Headers reset on submit unless **Keep** is checked, and always reset on **Clear**. Only the optional default
    `User-Agent` from Settings is persisted.

### Details (metadata)

**Details…** in the Advanced row (player) and **Details** in the image viewer top bar open the metadata
window for the open local file.

- Shows editable tags (for example title, artist, album, comment, date, genre) and read-only file and
  media details. For video, the details list container, streams, duration and overall bit rate; video codec
  with long name and profile, codec tag, resolution, aspect ratio and pixel aspect ratio, frame rate (with
  the exact fraction for NTSC-style rates such as `29.97 fps (30000/1001)`), base frame rate when it differs,
  frame count, video bit rate, pixel format, bit depth, color space, primaries, transfer and range, scan
  type, HDR format, rotation and subtitles with languages. Audio lists codec, profile and tag, channel
  layout, sample rate, sample format, bit depth, bit rate, language, title and encoder. Container rows add
  start time, creation time, encoder and brands when the file stores them. Images list dimensions, aspect
  ratio, resolution (DPI), pixel format, bit depth and codec; animated GIF/WebP also show frames, frame rate
  and duration (single-frame images show no frame rate). JPEG and TIFF photos also list shooting details
  from their EXIF data when present: camera, lens, date taken, exposure time, aperture, ISO, focal length,
  35 mm equivalent focal length, flash, white balance, orientation and color space. File name, folder,
  size, modified and created times are at the top of the details list.
- **Add tag** adds a row; edit a tag name or value, or clear the value to remove that tag. Duplicate tag
  names, invalid names and empty names are rejected with a clear message. **Save** writes the changes and
  closes the window; **Cancel** and **Close** leave the file unchanged.
- Writes go through a temporary file in the same folder and replace the target only when complete.
  Videos and audio are remuxed with `ffmpeg.exe` (`-c copy`, metadata only); PNG text tags are written
  directly; JPEG and TIFF are re-encoded through Windows imaging metadata. BMP, GIF, ICO and WebP are
  read-only. Saving may not keep every non-metadata detail in unusual containers; the source is never
  modified if a write fails.

### Bottom bar and status strip

A thin loaded-in-RAM bar above the seek bar, then the seek bar with playback position plus the
cached ranges behind the thumb, a **Chapters** button (shown when the media has chapters),
Play/Pause, Stop, frame-step buttons above the arrow skip
buttons (with the skip seconds under each arrow), current / total time, Mute (redrawn speaker icon shared by
the main and mini player), volume 0–300% (the number turns purple above 150%, where volume boost starts),
Resolution (small label above; previews live on the playing
video), Playback (small label above; shows `speed:fps` and opens live speed and frame rate controls),
CC, Audio, Library, Export, then a wider gap before
Mini (icon only), Fullscreen, and Settings so the screen/app controls are separated from the content tools.
The **Playlist** toggle in the top bar opens and closes the Queue sidebar. When the queue has items and
Editor Mode is off, the status strip also shows colored triangle **Previous** and **Next** buttons that move
to the previous or next queue item, plus an **Auto next** toggle next to **Previous** (off by default) that
controls automatic advance when a video ends. The status strip shows now playing, cache RAM in use
(`demuxer-cache-state.fw-bytes`), the active hardware decoder (`hwdec-current`), and a `Pipe` badge in
pipe-fallback mode. The seek track draws the cached ranges behind the thumb from mpv's
`demuxer-cache-state` (`seekable-ranges`); the RAM bar draws each cached range in white on dark grey.
Hovering within a few pixels of a chapter tick shows the chapter name: in the hover preview popup when it is
shown, otherwise in the seek bar tooltip.

- **Chapters**: the Chapters button appears when the file or link reports chapters. Its popup lists chapter
  titles and start times; click one to jump there. `PageUp` / `PageDown` jump to the previous / next chapter.
- **Hover frame preview**: with **Show frame preview above the seek bar** on and `ffmpeg.exe` available,
  hovering or dragging the seek bar shows a frame preview and the time under the pointer; the preview follows
  the scrub position while dragging. `ffmpeg.exe` is found in Settings, the local `bin` folder, or a folder on
  the Windows `PATH`. If ffmpeg is missing the HUD says `Preview needs ffmpeg`; if a frame cannot be extracted
  (for example on some links) it says `No preview`. Frames stay in memory only.
- **Storyboard strip**: with the storyboard option on, a strip of 6–16 frame tiles appears under the seek
  bar for local video files when ffmpeg is available. Click a tile to jump to that time. Links show no
  storyboard.
- **A–B loop**: `A` and `B` set loop markers at the current position and `X` clears them. Markers show on the
  seek bar. `A` set after `B` clears `B`, and `B` must be more than 0.05 s after `A`. A new load clears the
  loop.

### Subtitles (CC)

- Built-in subtitles load automatically. For site links, yt-dlp reports the site's own captions
  (`subtitles` and `automatic_captions`, for example YouTube). Spektor picks one track for the preferred
  subtitle language (manual tracks win over auto-generated ones; `Auto` takes the first track offered),
  downloads only the small WebVTT/SubRip file to a temp folder, and attaches it with `sub-add "<file>" select`.
  Embedded subtitle tracks are selected automatically by the same language preference. Turn this off with
  **Use subtitles that come with a video** in Settings.
- Speech captions (opt-in last resort): when a video has no subtitle track and no built-in subtitle could be
  loaded, Spektor can caption the audio on this PC with `whisper-server.exe` from whisper.cpp.
  - Spektor starts `whisper-server.exe -m <model> --host 127.0.0.1 --port <free port> -t <threads>` and waits
    until it answers on `http://127.0.0.1:<port>/`. The port is a free loopback port chosen for each run.
  - Audio is captured from the default playback device with WASAPI loopback (`AUDCLNT_STREAMFLAGS_LOOPBACK`),
    mixed to mono, resampled to 16 kHz in memory, and sent in chunks as `POST /inference` multipart form data:
    `file` (WAV), `response_format=json`, `temperature=0.0`, and `language`. Audio never leaves this PC.
  - Chunks start at 6 seconds. Spektor times each request and grows later chunks to about the measured
    inference time (4–24 seconds) so slow CPUs still caption continuous audio instead of falling behind.
  - Each non-empty result is appended to a temp SRT file; the first cue is attached with `sub-add` and later
    cues reload with `sub-reload`. The whisper process is stopped and the SRT is deleted on Stop, a new load,
    end of playback, or exit.
  - Engine and model live in Settings → **Speech captions**: path to `whisper-server.exe`
    (default `bin\whisper-server.exe`, keep its DLL files in the same folder) and the model
    `ggml-large-v3-turbo-q5_0.bin` (default `%LOCALAPPDATA%\Spektor\models\ggml-large-v3-turbo-q5_0.bin`).
    **Download model** fetches it from Hugging Face (`ggerganov/whisper.cpp`) with progress and a `.part`
    file that is removed on cancel or failure. **Generate captions on this PC when a video has no subtitles**
    turns the fallback on.
- Load a local `.srt`, `.vtt`, `.ass`, `.ssa`, or `.sub` file.
- Switch embedded subtitle tracks (`sid`), including Off.
- Sync offset in ±0.05 s steps (`sub-delay`), rounded to 0.05 s. The CC −/+ buttons step by 0.1 s, with a
  reset.
- **Subtitle timing lane**: when the active subtitle is an external `.srt` or `.vtt` file, a thin lane sits
  directly under the seek bar and shows its cues as blocks. Drag the lane to change the subtitle delay live
  (80 px = 1 s, 0.05 s steps, ±600 s limit); double-click resets to 0; `Esc` cancels a drag. Embedded tracks
  and other formats show no lane. The lane is hidden in Editor Mode.
- **Export synced .srt…** in the CC popover saves the active `.srt`/`.vtt` file with the current delay
  applied as a new `.srt` (`<name>.synced.srt` by default). Cues that end at or before 0 are dropped and a
  cue that crosses 0 starts at 0. The original subtitle file is never changed, and the chosen file must be a
  different path. Available only for external text subtitle files.
- OpenSubtitles search is for site links only. For local files the search section is hidden and the
  OpenSubtitles backend is not called; the speech-to-text fallback runs only when it is enabled in Settings
  and the file has no subtitle track.
- OpenSubtitles search: enter a query (prefilled from the current title) and language, search
  `https://api.opensubtitles.com/api/v1/subtitles` with your `Api-Key`, pick a result, and download it to a
  temp folder. The subtitle is attached live with `sub-add "<file>" select`. Temp files are deleted on Stop,
  new loads, and exit. With a username/password saved in Settings, Spektor logs in at
  `POST /api/v1/login` and caches the bearer token for 24 hours in `settings.json`.

### Audio

- Lists embedded audio tracks from mpv's `track-list` (`type == "audio"`); clicking one sets `aid`.
- **Add external audio URL/file…** accepts a local file, a direct audio URL, or a streaming-site URL resolved
  with `yt-dlp.exe` (Audio Only selector). The source is added with `audio-add "<source>" select`.
- Delay control in ±50 ms steps (`audio-delay`) for syncing an external track.
- When the resolved media needs separate video and audio streams, Spektor loads the video and adds the audio
  with `audio-add ... select`.
- **Sound** (bottom of the Audio popover): **EQ preset** with Flat (off), Bass boost, Voice and Treble boost,
  and **Normalize loudness**. Both apply live to playback on this PC only; exported files are never changed
  by them. The choices are saved in settings.

### Mini-player

The Mini icon button (next to Fullscreen) or `Ctrl+M` hides the top bar, Advanced row and status strip, shrinks the window to a resizable
16:9 frame (default 420×236), pins it `Topmost`, and keeps only the video. Drag from anywhere on the video
surface to move it. Hovering reveals Play/Pause, Mute, and Restore buttons. An 80 ms pointer check keeps the
controls open while the cursor is over them, hides them after 1.9 s when the cursor rests on the video, and
hides them after 0.28 s when the cursor leaves the mini window, so the controls do not flicker. Interactive
resizing keeps the 16:9 ratio. `Ctrl+M` or Restore returns to the previous size and position.

### Fullscreen

`F` or double-click fills the monitor above the Windows taskbar, so the full HUD including the bottom
transport bar stays visible. The transport bar hides after a short idle period; moving the mouse
brings it back. `Esc` exits. Double-clicking from mini-player returns to mini-player on exit.

### Editor Mode

Editor Mode turns a local video into clips without changing the source file. It works with local files only.

- **Enter**: click **Editor mode** in the top bar (it opens a single-file picker when the player is idle),
  click **Open with Spektor Editor** in Explorer, or run `Spektor.exe --editor <file>`. With a local file
  already playing or paused, the button uses that file. The button is disabled for links and while media
  loads.
- **Layout**: the top bar shows `Spektor Editor`, the file name with a `Local file · unchanged` hint, **Exit
  editor mode**, and the pin, minimize, maximize and close buttons. The video preview fills the window above
  a bottom dock that holds the timeline and one row of icon-only editor buttons. The **Properties** sidebar
  on the right shows the page for what is selected: **Nothing selected** when nothing is selected, **Main
  video** (or **Main video N**) for a main-video part, **Clip N** for a saved clip, **Video** for a video
  layer, **Audio** for an audio layer or the sound of a video layer, and **Text** for a text layer. Both
  panels are resizable: drag the left edge of the Properties sidebar to change its width and the top edge of
  the timeline panel to change its height (the sizes are remembered). Every icon button explains itself on
  hover.
- **Entering** pauses playback (when a file was playing), probes the file, hides subtitles on the preview so
  the picture matches the export, clears any resolution cap, and holds the queue so reaching the end does not
  advance to the next item.

#### Editor timeline, layers and keys

- The timeline sits at the bottom of the window. Its left gutter lists the tracks: **Layers** (top to bottom,
  last added first) and then **Main video** with the clip lane. Every gutter row has exactly the same height
  as its lane and both scroll together, so each name stays lined up with its bars. Each layer row has a
  name, a hide or mute toggle, a remove button and a bar that can be dragged to move or trimmed by its
  edges. Clicking a layer's info header selects that layer; selected layers, main-video parts and clip bars
  are highlighted with the global accent color (purple by default). Right-click a layer or text
  object for **Add object…**, **Copy**, **Cut**, **Paste at playhead**, **Delete** and (text) **Edit words**.
  Right-click a main-video part for Split, Restore full main video and Delete; right-click a clip bar for
  clip actions, and right-click empty timeline space for New clip around playhead, Paste, Restore full main
  video, Deselect and Add layer items.
- **Main track**: the top lane holds the source video itself as an editable object; the lower lane holds
  saved clips. At the start the main lane shows one **Main video** bar that spans the whole source. Click it
  to select it and seek to its start; drag its middle to slide the part, drag either edge to trim it (cut off
  the start or end), or double-click it to start **Preview clip**. **Split** (`S`) cuts the selected part in
  two at the playhead. Delete removes the selected part, so a middle section can be cut out by splitting at
  both sides and deleting the part between them. Right-click the lane to **Restore full main video**. The
  source file never changes; these edits are kept in the project cache and drive preview, Export clip and
  Export all. Each part remembers its own source range, so moving a part changes only where it plays on the
  timeline: after a split, deleting the first half and dragging the second half to the start, Play shows the
  second half from timeline 0. Trimming cuts both the timeline and the source range. The playhead, time
  readout, layer timing and text overlay all follow the edited main track. Empty timeline space is a real gap:
  during playback the preview is black for the whole gap and the playhead moves through it in real time, then
  the next part starts at its matching source time. Playback stops at the end of the timeline (black after a
  trailing gap). Clicking or dragging in a gap leaves the playhead where you click, shows black, and does not
  jump to a neighboring part or start playback.
- The clip lane shows clip bars and, only while a clip is selected, the In/Out handles. The ruler carries
  the   playhead; drag the playhead or click the ruler to scrub. While you drag, the preview keeps showing the
  frame at the playhead, or black in a gap (the seek is coalesced to the latest position), and playback pauses
  for the drag and resumes on release if it was playing. Click a clip bar to select it and seek to its start; double-click a
  clip bar to start **Preview clip**. Click empty timeline space or press `Esc` to clear the selection so
  another object can be clicked; the **Deselect** button in the Properties header does the same.
- **Edge auto-scroll**: when a timeline drag (playhead scrub, In/Out handle, main-video, clip or layer
  move/trim) reaches the left or right edge of the visible timeline, the dragged item stops at that edge
  instead of leaving the window, and the timeline scrolls slowly in that direction. The scroll speed rises
  as the pointer moves closer to the edge or outside the window, and stops at the start or end of the
  timeline.
- **Layers**: **Add video layer**, **Add audio layer** and **Add text layer** are in the bottom tool row
  and the timeline context menu. Add video layer and Add audio layer make an empty layer at the playhead
  (5 seconds long, moved or trimmed later), so no file dialog opens. Give an empty layer its media with the
  **+** button on the layer row, right-click → **Add object…**, or by dropping a media file on the layer row
  or its header; the layer then spans the file from its start (clamped to the end of the video). Add text
  layer makes a text object at the playhead for 3 seconds with a concrete pixel size and position. Layers
  follow the main transport live in the preview: a video layer floats in an owned click-through window at its
  corner and size, an audio layer plays in its own headless mpv, and text layers are drawn over the
  picture. Layer bars can be moved, trimmed, muted or hidden, and removed with their row button, the tool row
  button or `Delete`.
- **Bottom tool row** (icons only; hover shows the name and shortcut): Play/Pause, Preview clip loop, Clip
  tool, Set clip start, Set clip end, Split at playhead, Delete, Copy, Paste, Undo, Redo, Add video layer,
  Add audio layer, Add text layer, Remove layer, Zoom out, Fit, Zoom in, Mute, volume slider, Save video,
  Export clip and Export all clips. **Set clip start** and **Set clip end** are enabled only while a clip is
  selected. **Undo** and **Redo** step through the last changes; a drag, slider drag, color pick or text
  typing burst counts as one change, and a new edit clears the redo steps. The history keeps the last 20
  changes by default and is set in **Settings → Editor and appearance → Undo history** (1–200). The history
  belongs to the current Editor Mode session and is not saved with the project.
- **Clip tool**: the film button opens a floating tool above the tool row with the clip list (click a row to
  select it), **New clip**, Split at playhead, Preview loop, Copy, Paste and Delete, plus hints. **New clip**
  creates a clip around the playhead and selects it. Clicking the timeline, `Esc`, the close button or
  leaving the editor closes it; **Open clip tool** in Properties opens it too.
- **Properties sidebar**: shows only the category of what is selected and has a **Deselect** button in its
  header whenever something is selected. With nothing selected it shows the **Nothing selected** page.
  **Main video** / **Main video N** shows the file name, the part range, start and end boxes in seconds,
  its length and its index when the main video has been split. **Clip N** shows the clip's own properties:
  start and end in seconds (type exact values), length, framing, the Crop and framing chips, and Open clip
  tool. **Video** holds the selected video layer's PIP placement (5 corners), picture size
  (20%, 30% or 40% of frame width), Hide picture, and its source file. **Audio** holds master volume and, for
  the selected audio layer or a video layer with sound, that layer's volume, Mute layer, **Speed**
  (0.50×–2.00×), **Pitch** (−12 to +12 semitones) and a basic **filter** (Bass boost, Voice clarity, Treble
  boost, Low pass, High pass, Normalize loudness). Effects run live in the preview and are applied in
exports with ffmpeg audio filters (`atempo`, `asetrate`/`aresample`, `equalizer`, `bass`, `treble`,
`highpass`, `lowpass`, `dynaudnorm`, `alimiter`). **Text** edits the selected text layer: words, font
  family, pixel size (whole numbers), Bold, color picker, background color picker, background opacity and
  pixel X/Y with Reset. The selected text can also be dragged anywhere on the video; its position follows
  the pointer and updates the pixel boxes. The sidebar header shows the selection name.
- Zoom with `−`, `+` and `Fit` in the tool row, `-`/`+` keys, `0` to fit, or the mouse wheel. The wheel
  zooms the timeline around the pointer position, so zooming at the right edge keeps that edge under the
  pointer; `Shift+wheel` scrolls the timeline sideways. Maximum zoom is about 4 pixels per frame.
- **Set clip start** / **Set clip end** (or `I` / `O`) use the exact playback position and edit the selected
  clip only. They stay disabled (and `I`/`O` do nothing but show a hint) when no clip is selected, including
  while the main video or a layer is selected. Make a clip first with the clip tool's **New clip**, then use
  the buttons or drag the In/Out handles on that clip; handles cannot cross and stay at least one frame
  apart. The main video is edited by dragging, trimming and splitting its bar, not with these buttons.
- Keys: `Space` Play/Pause (at the end it restarts at 0), `←`/`→` skip by the skip amount, `,`/`.` frame
  back/forward, `I` Set clip start, `O` Set clip end, `N` New clip, `S` Split the selected clip or
  main-video part at the playhead, `P` Preview loop on/off, `Delete` delete the selected clip, main-video
  part or layer, `Ctrl+C`/`Ctrl+V`/`Ctrl+X` copy, paste at the playhead and cut the selected layer (text
  included) when one is selected, otherwise the selected clip (the main video cannot be copied), `Ctrl+Z`
  undo, `Ctrl+Y` or `Ctrl+Shift+Z` redo, `Home`/`End` start/end, `↑`/`↓` volume ±5%, `M` Mute, `+`/`-`/`0`
  zoom/fit, `?` cheat sheet, `Esc`
  closes the clip tool or a popup, then clears the selection. `Ctrl+O`, `Ctrl+V` (link), `Ctrl+M`, `F`,
  `S` (screenshot) and `A`/`B`/`X` loop keys are ignored in Editor Mode.
- If a layer's source cannot start, the layer stays on the timeline and the preview simply omits it; export
  reports the failure. The queue sidebar, status strip, hover previews, storyboard and subtitle lane are
  hidden or paused in Editor Mode. The toast bar still shows notices.

#### Crop

- Aspect chips: **Original**, **16:9**, **9:16**, **1:1**, **Free**. Framing chips: **Crop**, **Blur fill**,
  **Black bars**. Box coordinates and sizes stay even (source pixels) with a 16 px minimum.
- **Original** locks framing to Crop and hides the box. **Free** has no aspect lock and works only with Crop.
  **Blur fill** and **Black bars** need a fixed aspect (16:9, 9:16 or 1:1): the whole source is fitted into a
  canvas of that aspect, with a blurred copy of the source or black filling the rest. Pick a fixed aspect
  first, then the framing. The hint under the chips repeats this rule.
- **Adjust box** shows the full uncropped frame with a crop box over the video: drag inside to move it, drag
  any of the 8 handles to resize it. **Preview** shows the live exported result. Blur fill and black bars
  are always live preview. Live preview uses software decoding while a filter is applied.
- Aspect presets pick the largest centered box of that ratio inside the frame (16:9 on a landscape frame
  fills it; 9:16 is full height and centered).
- Live preview updates are debounced. If a preview filter cannot start, editing continues and a toast says
  so.

#### Clips

- Clips are made only with the clip tool: **New clip** (`N`) starts a clip around the playhead: it runs
  from the playhead minus the **new clip window** to the playhead plus it (5 seconds each side by default;
  set it under Settings → Editor and appearance, 1–120 seconds), clamped to the video, and selects the new
  clip. There is no separate Add clip button. **Delete** (`Delete`) removes the selected clip. **Split**
  (`S`) splits the selected clip or selected main-video part at the playhead into two when the playhead is
  inside it, at least one frame from both edges; the left part stays selected. **Copy** (`Ctrl+C`) copies
  the selected clip; **Paste** (`Ctrl+V`) inserts it at the playhead, clamped so it fits inside the video;
  **Cut** (`Ctrl+X`) copies and deletes it. When a layer is selected instead, Copy, Cut and Paste act on that
  layer and the pasted copy lands at the playhead with a new name.
- Selecting a clip loads its range and crop into the controls; further edits to Set clip start, Set clip
  end, the handles, trim/move drags or crop update that clip live. The Properties panel shows `Clip N` with
  its start and end boxes; press **New clip** to start another around the playhead. Selecting the main
  video or a layer turns the clip handles off and leaves the clip unchanged.
- **Preview clip** (`P`) loops the selected clip or the source range of the selected main-video part with
  mpv's A–B loop. It is
  separate from the player's A–B markers, which are saved and restored around Editor Mode. `Space` starts
  and pauses playback; it does not change the Preview clip loop.
- Clip rows show `Clip N`, range, duration and a framing summary such as `16:9 · Crop` or `9:16 · Blur
  fill`.

#### Clip export

- **Export clip…** exports the selected clip or selected main-video part, using the part's source range.
  **Export all clips…** exports the edited main-video parts first, then every clip in list order, numbered
  in sequence; the untouched
  full main video is not exported by itself, and a pristine main video with no clips is not included. Both
  open the Export window in a modal clip mode with the same file types, codecs, resolution, frame rate,
  compression and presets as regular Export. The dialog stays open
  after export so settings can be changed and export repeated. Closing it during export cancels the current
  job and removes its `.part` file.
- Output goes to `C:\Videos\Spektor\clips` by default. Output names are
  `<source>_CLIP<N>_EXP.<ext>` (an existing `_EXP` on the source name is dropped first; collisions add
  ` (1)`, ` (2)`). Existing files are never overwritten and the source file is never changed unless
  **Replace the original** is on.
- **Replace the original video file instead of making a new file**: a toggle in clip export. It needs a
  single clip or selected main-video part and an MP4, MKV, WebM or MOV source file; otherwise the hint
  explains why it is off. With it on, File type locks to the source file type. Spektor encodes to a
  temporary `.spektor-replace.part` file in the source folder while playback and Editor Mode keep working.
  When the encode finishes, Spektor leaves Editor Mode (asking first if there is unsaved work) and stops
  playback, then swaps the finished file over the original. A failed or cancelled encode leaves the editor
  and the original untouched. No backup is kept. If Editor Mode was active, the new file reopens there.
  **Export all clips** and other file types keep exporting new files. Replaced originals do not show the
  Compare export prompt.
- After a finished single clip export (not **Export all clips**), the Compare export prompt can open the
  side-by-side compare window with the source and the exported clip.
- **Accurate cuts**: Auto or an explicit video codec re-encodes, so the cut is frame-accurate at In and Out
  and crop or framing is applied. With **Video codec = Copy** and no crop or framing, the video stream is
  copied without re-encoding (fast copy). The cut then starts at the nearest keyframe, so it can begin
  slightly before In or end slightly after Out. Resolution and Frame rate are locked to Keep source and
  Compression is disabled while Copy is selected. If Copy is used with a crop or framing transform, a chosen
  frame rate, or a codec the file type does not accept, it falls back to the default encoder for that file
  type and the notice and plan text say so. **Frame rate** applies to clips too (`-r <fps>`); a clip with
  layers re-encodes anyway and honors the chosen rate.
- **Resolution** acts as a short-side cap for clips (Keep source = no cap) and never upscales. **Crop**
  outputs the box scaled down to the cap. **Blur fill** and **Black bars** build a canvas of the chosen
  aspect from the source short side (9:16 from a 1920×1080 source gives 1080×1920; 720p gives 720×1280).
- **Layers in exports**: when a video, audio or text layer overlaps a clip's time range, its export
  composites those layers into the clip. Video layers become a scaled picture-in-picture overlay at the
  chosen corner and size and bring their own sound (Hide picture keeps the sound and drops only the
  picture), text layers are burned in with the same words, size, placement and color as the preview, and
  layer audio is mixed with the clip audio.
  A clip with active layers always re-encodes video and re-encodes and mixes audio, even with **Video codec =
  Copy**; layers that do not overlap the clip are ignored.
- The estimate uses the trimmed duration and effective output size; **Export all clips** sums the clips.
  Clip export needs `ffmpeg.exe` and `ffprobe.exe`. Audio uses the normal encoding rules; external audio
  from the player is not included.

#### Save video and the project cache

- **Save video** (the floppy button in the tool row, beside the export buttons) does not export or overwrite
  anything. It stores the main-video parts, clips, layers and crop of the current video in Spektor's own
  cache (`%LOCALAPPDATA%\Spektor\editor-projects\<content-id>.json`). The original video file is never
  changed. Project files from older versions without main-video parts load with the full source video on
  the main lane; version 2 main-video parts keep their old timeline position as their source range.
- The cache key is a content identifier: SHA-256 over the file length and up to three 256 KiB slices (start,
  middle, end). It stays the same when the video is moved or renamed. Opening the same video again, from any
  folder, restores its main-video parts, clips and layers with nothing selected and shows a toast with the
  restored counts.
- On every app start Spektor checks the saved projects. If the video is still at its path and unchanged
  (or is locked and cannot be read right now), the entry stays. If the path is gone, Spektor looks for the
  same content on the old drive by size and content identifier (at most 4000 media files and 4 seconds per
  entry) and updates the path when found. If it is not found, the entry stays in the cache under its content
  identifier, so opening that moved or copied video later (any folder, any drive) still restores its clips.
  An entry is deleted only when a video exists at the path but its content changed, so the project no longer
  belongs to it; a re-encoded copy has a different identifier and finds no project.

#### Leaving Editor Mode

- **Exit editor mode** returns to the player. With no main-video edits, clips, layers or crop changes it exits
  at once; otherwise a confirmation asks first (`Your clips and edits will be cleared. Exported files stay
  on disk, and the original video is not changed.`). **Stay in editor** is the default; `Esc` also stays in the
  editor. The window close button and `Alt+F4` close Spektor at once when there is no work, and ask the
  same question first when there is work. Exiting clears the working edits but does not delete a project
  already stored with **Save video**; it comes back the next time that video opens in Editor Mode.
- On exit the player restores the state saved when Editor Mode started: position and play/pause state,
  volume, mute, speed, audio track, subtitle choice and delay, audio delay, A–B loop and resolution cap. A
  file opened straight into Editor Mode (picker, Explorer, `--editor`) starts at 0 paused when you exit.
- If the source fails or ends while editing, the editor shows a notice; **Exit editor mode** still returns
  to the player as well as it can.

### Settings

Settings are stored in `%LOCALAPPDATA%\Spektor\settings.json` (`forwardBufferMb`, `backBufferMb`,
`preferredMaxResolution`, `skipSeconds`, `captureFolder`, `defaultUserAgent`, `cookiesPath`,
`openSubtitlesApiKey`, `openSubtitlesUsername`, `openSubtitlesPassword`, `openSubtitlesToken`,
`openSubtitlesTokenExpiresUtc`, `mpvPath`, `ytDlpPath`, `ffmpegPath`, `ffprobePath`, `libraryView`,
`queueSidebarSide`, `queueSidebarWidth`, `explorerContextMenuEnabled`, `pipeFallbackEnabled`, `autoUpdateEnabled`,
`alwaysOnTop`, `globalMediaKeys`, `wheelOnVideo`, `wheelOnTimeline`, `rememberPlaybackState`,
`audioEqPreset`, `audioNormalize`, `repeatMode`, `shuffleQueue`, `showSeekPreview`, `showStoryboard`,
`screenshotToastSeconds`, `autoLoadBuiltInSubtitles`, `subtitleLanguage`, `speechFallbackEnabled`, `whisperServerPath`,
`whisperModelPath`, `speechLanguage`, `accentColor`, `editorNewClipSeconds`, `editorSidebarWidth`,
`editorTimelineHeight`, `themePreset`, `themeMode`, `autoPlaylist`, `autoNext`, `exportFolder`). Delete the file to
reset to defaults.

- **Settings sidebar**: categories are listed in the same order as the sections on the right and use the
  same names. Small dim headings (PLAYBACK, INTERFACE, EDITOR, MEDIA AND TOOLS, SUBTITLES, APP) name the groups;
  the clickable categories are bright, bold rows. Click a category to scroll its section to the center of
  the content viewport (or as close to the center as the top or bottom of the page allows) and keep that
  category active until you scroll by hand. The active category has an accent bar and wash in the sidebar,
  and its section on the right gets a slight tint of the accent color and an accent title. While scrolling
  by hand (wheel, scrollbar or keys), the active category follows whichever section sits at the center of
  the viewport (nearest section when the center falls in a gap or past the end).
  - **Playback**: Buffers and quality (forward and backward buffers, remember playback state, preferred max
    resolution); Seeking and previews (skip amount, hover frame preview, storyboard strip, screenshot
    notification duration); Links and streaming (default User-Agent, cookies file, pipe fallback, link load
    timeout).
  - **Interface**: Queue sidebar (including **Auto playlist**); Mouse wheel; Window and keys.
  - **Editor**: Editor and appearance (theme preset, appearance mode, accent color, new clip window and
    undo history).
  - **Media and tools**: Media tool paths; Explorer context menu; Library; **Export folder**.
  - **Subtitles**: Built-in subtitles; Speech captions; OpenSubtitles.
  - **App**: Updates (automatic updates toggle, installed version, Check now; covers Spektor, mpv.exe and yt-dlp.exe).
- **Theme**: **Midnight** (charcoal and violet, default), **Ember** (warm brown and amber), **Tide**
  (navy and ocean blue) or **Moss** (forest green). Each preset changes the whole palette: window
  surfaces, panels, bars, borders, text, selection and accent. **Appearance** is **Dark**, **Light** or
  **Follow Windows** (uses the Windows app light/dark setting and follows changes while Spektor runs).
  Picking a preset also selects its matching accent. Changes preview live; **Cancel** restores the saved
  theme.
- **Global accent color** is a color picker (purple `#A77BFF` by default); it recolors selected layers,
  clip bars, focus borders, playback fill and active toggles across the app. **New clip window** sets how many seconds New
  clip extends on each side of the playhead (1–120, default 5). **Undo history** sets how many recent
  editor changes Undo keeps (1–200, default 20); older changes drop off the bottom of the history.
- **Remember playback state**: on/off for resume positions, recent items and per-video choices (`state.json`).
- **Seek previews**: hover frame preview and storyboard strip toggles. Both need `ffmpeg.exe` (from
  Settings, the `bin` folder, or the Windows `PATH`); the storyboard is for local video files only; frames stay
  in memory. If ffmpeg is missing, the preview HUD says so instead of showing an empty box. **Screenshot notification duration** sets how long
  the "Screenshot taken" toast with its **Open** button stays on screen (1–15 seconds, default 3).
- **Auto playlist**: when on (default), a newly opened local file or folder joins the current queue while
  another item is loaded in the player, and playback jumps to the new item. See
  [Local files, folders, and queues](#local-files-folders-and-queues).
- **Export folder**: base folder for all exports. Leave empty for `C:\Videos\Spektor`. Regular, batch,
  image, subtitle, playlist and image-editor exports use its `exports\` subfolder; Editor Mode clips use
  its `clips\` subfolder. The folder is created when needed.
- **Mouse wheel**: **on video** (Volume, Seek or Off) and **on timeline** (Seek, Volume or Off). Volume steps
  by 5%; Seek jumps by the skip amount. In Editor Mode the mouse wheel always zooms the timeline around
  the pointer; `Shift+wheel` scrolls it sideways.
- **Window and keys**: **Keep the player always on top of other windows** (the top-bar pin changes the same
  setting) and **Use global media keys (play/pause, stop, next, previous)**, which works while Spektor is in
  the background. Registration is best effort; other apps can hold these keys.
- **Updates**: **Keep Spektor up to date automatically** (on by default), the installed version, and
  **Check now** for a manual GitHub check. The same toggle also keeps the bundled `mpv.exe` and `yt-dlp.exe`
  up to date. See [Updates](#updates).

- Forward buffer limit: 50–500 MB, default 150 MB. Backward buffer limit: 0–250 MB, default 50 MB. Saving
  applies both live to the running mpv process over IPC (`demuxer-max-bytes`, `demuxer-max-back-bytes`).
  Local files always get a forward budget of at least 200 MB, so files up to 200 MB load completely into
  RAM; this limit applies to streaming links and to local files larger than 200 MB.
- Preferred max resolution sets the single Resolution dropdown at startup (Best maps to Source for local files).
- Queue sidebar: **Sidebar side** picks the right or left side; the width set by dragging the inner edge is saved
too. Library: the Grid / List choice in the Library window is saved as `libraryView`.
- Skip buttons amount: 1–60 seconds (default 10) for the arrow buttons and the `Left` / `Right` keys. The
  small label under each arrow updates to match.
- Library capture folder: the folder scanned for captures. Leave empty for `Videos\Captures`.
- Default `User-Agent` is applied to new mpv sessions and prefilled in Advanced.
- Cookies file is passed to yt-dlp as `--cookies`.
- **Link load timeout**: 5–300 seconds (default 60). When a link has not opened by then, Spektor stops
  yt-dlp and mpv and shows an error with `Try again` instead of a loading screen that never ends. It covers
  site links, pipe fallback and direct links; local files are not timed.
- OpenSubtitles API key, optional account, cached token status, and **Forget token**.
- Binary paths for mpv, yt-dlp, ffmpeg, and ffprobe; leave a path empty to use the local `bin` folder.
  ffmpeg and ffprobe also fall back to a folder on the Windows `PATH`. **Install tools…** opens a guide
  with a one-click ffmpeg/ffprobe install into `bin` (downloads the Windows build from gyan.dev), download
  pages, the `winget install -e --id Gyan.FFmpeg` command, and steps for `whisper-server.exe` and the
  OpenSubtitles API key. The ffmpeg files work at once; no restart is needed.
- **Add "Open in Spektor" and "Open with Spektor Editor" to the Explorer right-click menu**: installs or
  removes both per-user Explorer verbs when you save. The status line shows whether the entries are currently
  installed.
- Built-in subtitles: on/off and preferred subtitle language (default English).
- Speech captions: on/off whisper.cpp fallback, `whisper-server.exe` path with a found/not-found status,
  model path with installed/download status, **Download model** with a progress bar (the dialog cannot be saved
  while a download runs, and closing the dialog cancels it), and the caption language sent with each chunk.

Other saved files: `%LOCALAPPDATA%\Spektor\state.json` (resume, recent items, per-video memory),
`%LOCALAPPDATA%\Spektor\export-presets.json` (export presets) and
`%LOCALAPPDATA%\Spektor\pasted\` (images pasted from the clipboard).

### Updates

With **Keep Spektor up to date automatically** on (default), Spektor asks GitHub for the releases of
`DanielC-Croc/Spektor` a few seconds after startup. If a newer version exists, it downloads its
`Spektor-<version>_setup.exe` into `%LOCALAPPDATA%\Spektor\updates` in the background and shows a toast.

When no newer Spektor release is waiting, the same check also asks GitHub for the newest `yt-dlp.exe`
release and the newest `mpv.exe` Windows build (shinchiro builds). If the tool in the install `bin` folder
is older, Spektor downloads the new `yt-dlp.exe` or `mpv.exe` into `%LOCALAPPDATA%\Spektor\updates\tools`
in the background and shows a toast. Nothing changes while Spektor runs. Each Spektor release also
includes the newest `mpv.exe` and `yt-dlp.exe` that were available at build time.

The update installs when you close Spektor. A hidden PowerShell script waits for the app to exit, then
runs the new setup silently over the current version in the same folder. It does not uninstall the old
version first, so a failed setup leaves the old app in place. After the setup, the script checks that
`Spektor.dll` reports the new version. Only then does it remove old files that are not part of the new
version (from `install-files.txt` in the install folder) and delete the installer. Settings, recent
items, resume positions, projects, models, thumbnails and extra tools you put in the install `bin`
folder (for example `ffmpeg.exe`) stay as they are. Steps are written to
`%LOCALAPPDATA%\Spektor\updates\apply-update.log`. The next start shows a **What's new** window with the
release notes of every version you skipped.

The same script swaps downloaded `yt-dlp.exe` and `mpv.exe` files into the install `bin` folder when no
Spektor setup update ran (or the setup failed). A successful setup already brings the newest tools, so
separate tool files are discarded then. A tool file that cannot be replaced (for example a file in use)
stays queued for the next exit. A tool path set in Settings that points to another folder is not touched.
The log line names each tool it updated.

- The update checks (Spektor, mpv and yt-dlp) need the setup install (`%LOCALAPPDATA%\Programs\Spektor` by
  default). Portable and zip copies never update themselves; for those, put new tool files in `bin` by hand.
- The old-file cleanup reads `install-files.txt`, which every package has. An update from 1.0.0 has no
  previous file list, so old files from 1.0.0 that the new version does not ship stay in the folder.
- Drafts, prereleases, tags that are not newer than the running version, and releases without a
  `_setup.exe` file are ignored.
- If you start Spektor while the update is still installing, it shows a short message and closes. Open
  it again in a few seconds.
- **Check now** in Settings asks GitHub right away for a newer Spektor release and shows the result
  without changing anything.
- Turning the setting off stops the startup check and the bundled tool updates. A downloaded update that
  was not installed yet is not applied.

## How playback and memory work

- `Services/PlaybackSession.cs` owns all playback state, the queue, and playback commands. The window renders
  session events and forwards input; it does not call `MpvController` directly. `IPlaybackEngine` is the seam
  over mpv, and the checks project runs the session against a fake engine.
- mpv runs with `--no-config --hwdec=auto-safe --cache=yes --cache-on-disk=no --curl-http-version=2
  --demuxer-max-bytes=<forward> --demuxer-max-back-bytes=<back> --keep-open=yes`, no OSC, no input bindings,
  and a per-session named pipe (`--input-ipc-server=\\.\pipe\spektor-<pid>-<guid>`). Old watched data is
  dropped from RAM as the rolling cache advances. Nothing is cached to disk and Spektor never asks yt-dlp to
  download a file for standard playback.
- Playback smoothness: the fast-changing values (`time-pos`, `demuxer-cache-state`) are polled at 10 Hz and
  about 3.3 Hz instead of being event-observed at video frame rate; the window repaints the timeline at most
  10 times per second and cache text once per second. This removed the recurring short freezes during local
  playback.
- `--curl-http-version=2` keeps mpv's downloads on HTTP/2 (with HTTP/1.1 fallback) instead of HTTP/3 (QUIC).
  mpv issue #18228: HTTP/3 stalls on YouTube leave the video frozen even while the RAM cache is full.
- Silent-stall watchdog: for streaming links, if the playback position does not move for 9 seconds while the
  session is playing (not paused, not buffering, not seeking, not ended) the session writes a `[stall]` line
  to `playback.log` (position, cache ahead, forward MB, hardware decoder) and reloads the link once at the
  same position with fresh stream URLs. A second stall within 60 seconds only shows a notice, so a broken
  stream cannot loop reloads. Paused, buffering, live and pipe-fallback playback is never reloaded.
- Split video+audio links: when only video-only formats reach the best quality, the best audio-only URL is
  added as a second stream with `audio-add ... select`. WebM/Opus audio is preferred over M4A/AAC: with
  mpv 0.42 the separate M4A audio stream can stop at a seek back after a far seek (the video cache stays
  full while playback waits for audio forever), while WebM/Opus keeps playing. The audio is added when mpv
  reports `file-loaded`, not during `loadfile ... replace`: an audio-add sent during a running replace fails
  with "error running command", and the reloaded video then played without sound.
- End of playback: with `--keep-open=yes` mpv stops on the last frame. Spektor treats the observed
  `eof-reached` property (or `end-file` with reason `eof`) as the end of the current item. On the last queue
  item the session keeps the media and queue, marks itself ended, and the window shows the round Replay
  button over the held frame. Replay seeks to 0 and unpauses in place for an open mpv session; pipe-fallback
  sessions reload the item. The `[replay]` log lines record a Replay request (or a skipped overlay) with
  the session state at that moment. Advancing to the next queue item still happens automatically.
- Local resolution cap: `SetVideoScaleAsync` sets mpv's `hwdec=no` and then
  `vf=lavfi=[scale=w=-2:h='min(ih,H)']`, because `lavfi` scale filters are ignored with hardware decoding on
  this mpv build. Both properties apply live, so a local file or direct link previews the new size without a
  reload or position change. Clearing the cap sets `vf=` and then `hwdec=auto-safe`. Streaming-site items
  reload at the new quality at the saved position.
- Diagnostics log: `%LOCALAPPDATA%\Spektor\logs\playback.log` (rotated to `playback.log.old` at 2 MB)
  records session start, each load (source, file size, cache budgets, `loadfile` round-trip time,
  file-loaded time), a summary every 5 seconds during playback (IPC round-trip times for `time-pos` and the
  cache state, UI dispatch delay, largest tick gap, cache range, dropped frames, cache pauses, fps,
  hardware decoder), seeks, resolution changes with the real output size, preview starts, file deletes
  (`[delete]`: staged for undo, restored, undo window ended, stale purge), replay requests (`[replay]`),
  mpv warnings and errors, and UI thread gaps of 250 ms or more during playback. Use `Get-Content -Wait`
  to watch it while playback stutters.
- yt-dlp log: `%LOCALAPPDATA%\Spektor\logs\yt-dlp.log` (rotated to `yt-dlp.log.old` at 2 MB) records every
  yt-dlp lookup: URL, arguments, binary version, process id, start time, duration, exit code, and the full
  verbose yt-dlp output when a lookup fails, times out, is cancelled or returns data Spektor cannot read.
  Successful lookups log one short `OK` line. Pipe fallback yt-dlp output goes to the same file. Check this
  file first when a streaming link does not open or shows a timeout.
- Frame stepping maps to mpv's `frame-step` / `frame-back-step` commands and pauses playback first.
- `mpv.exe` is launched with the video host HWND via `--wid`. The host HWND and mpv's child window are hidden
  while a WPF overlay (idle, loading, error, or setup) is shown, and shown when `file-loaded` arrives.
  WPF's `HwndHost` re-shows the child window with `ShowWindowAsync(SW_SHOW)` on layout passes (resize,
  minimize/restore, maximize, mode changes), which used to flash the gray host over the idle overlay. The
  VideoHost subclass now blocks that while the surface is hidden: it removes `SWP_SHOWWINDOW` from
  `WM_WINDOWPOSCHANGING` and answers `WM_SHOWWINDOW` with `ShowWindow(SW_HIDE)`.
- **Pipe fallback** (Settings): for streaming-site links, Spektor runs `yt-dlp -o - …` and forwards stdout to
  mpv's stdin (`mpv ... -`). Both child processes are torn down on Stop, a new load, or exit. Current yt-dlp
  builds removed the `--logtostderr` option and log to stderr by default, so Spektor passes `--logtostderr`
  only when the installed `yt-dlp.exe` supports it (probed once per binary and cached). Direct media/stream
  links and local files still load directly, even when pipe fallback is on.
  When the setting is off, Spektor still retries a yt-dlp-resolved link once through the yt-dlp pipe if mpv
  cannot load the resolved media URL (for example TikTok answers mpv's direct request with HTTP 403, while
  yt-dlp itself downloads it). The retry logs one `direct load failed; retrying through the yt-dlp pipe`
  line in `playback.log`.
- **Link load timeout**: a watchdog in `PlaybackSession` starts when a link load begins and restarts at each
  loading step (link lookup, opening in mpv, pipe start). If no first frame arrives within
  `LinkTimeoutSeconds`, it cancels the operation, stops yt-dlp/mpv and raises a readable
  `MediaResolutionException` so the window shows the error panel with `Try again`.
- Remember playback state: the session saves resume positions, recent items and per-title choices through
  `TitleStateService` into `state.json` (atomic writes; a corrupt file is backed up and starts empty). While
  Editor Mode is active the session holds the queue on the end of the item, skips repeat/shuffle, suppresses
  resume and per-title writes, and hides subtitles on the preview; the window restores its snapshot on exit.
- Audio: mpv runs with `--volume-max=300`. The EQ (5-band `equalizer` filters at 80, 250, 1000, 4000 and
  12000 Hz) and `dynaudnorm` chain is applied to mpv's `af` property, followed by `alimiter=limit=0.95` when
  active. Subtitle delay (`sub-delay`) is rounded to 0.05 s.
- A Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) holds every mpv, yt-dlp, whisper-server, and
  ffmpeg/ffprobe process. Normal close shuts down mpv gracefully first; if Spektor exits or crashes, Windows
  terminates the remaining children.
- Failures are mapped to plain messages (DRM/encrypted content, missing binaries, HTTP 401/403/404, login
  required, unsupported site, unreachable host, format mismatch), with **Try again** / **Dismiss** actions and
  a binary locate action when a tool is missing.


## Limitations

- Non-DRM video only. DRM-protected streams show a clear error instead of playing.
- The image viewer shows local files and folders only (no image links). It decodes with Windows WPF codecs:
  PNG, JPEG, BMP, GIF (first frame), TIFF, ICO and WebP when a WebP codec is installed. SVG files are drawn by
  the built-in SVG reader: shapes, paths, groups, transforms, fills, strokes, gradients, clip paths, `use`,
  CSS style rules and simple text are supported; filters, masks, patterns, markers, animations, scripts and
  external images are skipped (the viewer shows a short note naming them when a file uses them). SVG files
  cannot be edited and their metadata is read-only.
- The setup install keeps `mpv.exe` and `yt-dlp.exe` up to date when automatic updates are on; portable and zip
  copies do not update the tools. The release packages include a copy of both. If a streaming site stops
  working, put newer builds of `mpv.exe` and `yt-dlp.exe` in the `bin` folder next to `Spektor.exe`.
- Pipe fallback is a linear stdin stream: seeking is limited to what mpv has buffered, and external subtitle
  or audio add-ons may not work on some streams. Use standard mode when seeking matters.
- OpenSubtitles search needs your own API key from opensubtitles.com/consumers. Quota and sign-in rules are
  set by OpenSubtitles.
- Built-in subtitles depend on what the site reports through yt-dlp. Sign-in-only or DRM-protected videos may
  expose no caption URLs; then the speech fallback (if enabled) is tried.
- Speech captions are not bundled. `whisper-server.exe` (Windows x64 build from whisper.cpp, with its DLLs)
  and the 574 MB `ggml-large-v3-turbo-q5_0.bin` model must be set up in Settings. Recognition runs on the
  default playback device's audio, so the video must be audible on the active output device, and speed depends
  on the CPU: on a slow CPU each request can take longer than the audio chunk, so captions appear a few dozen
  seconds behind the video. Results are machine-generated and can contain errors.
- Hardware decoding depends on the GPU, driver, and codec; `hwdec-current` in the status strip shows what mpv
  actually uses (for example `d3d11va` on AMD Radeon GPUs, or `software` when no hardware path applies).
- Spektor runs one window per Windows user session. A second launch hands its arguments to the open
  window and exits; it does not open a second window.
- Automatic updates apply to the setup install only; portable and zip copies are replaced by hand. The
  new setup installs over the old version, so a failed setup leaves the old version in place. The check
  contacts GitHub, so with no internet connection Spektor stays on the current version.
- Export and Library thumbnails need `ffmpeg.exe` and `ffprobe.exe`, which are not bundled (install
  steps are in `README.md`). Export uses
  software encoders only, so exports are slower than hardware-accelerated tools. VP9/WebM and AV1 encodes are
  slower than H.264. Without ffmpeg, Library thumbnails use the Windows shell (some file types may show none),
  and the export size estimate reads the media through `mpv.exe` instead of `ffprobe.exe`.
- The local resolution cap uses a software scale filter with `hwdec=no`, so a capped local or direct-link
  file does not use hardware decoding until the cap returns to Source. Streaming-site links with a cap
  reload at the chosen quality at the saved position. A playback frame rate override uses the `fps` filter
  with `hwdec=no` in the same way until it returns to Source.
- Exporting with a chosen frame rate always re-encodes video (`fps` filter and `-r`), even when the rate
  matches the source; Copy falls back to the default encoder. Playback frame rate previews drop or repeat
  frames to reach the target rate; they do not create new motion detail.
- Image editor projects are stored in `%LOCALAPPDATA%\Spektor\image-projects`; replacing the original clears
  that image's saved project. Only PNG, JPEG and WebP can be exported, and WebP export needs `ffmpeg.exe`.
  Animated GIF and multi-page files are edited as their single displayed frame; metadata writes for JPEG/TIFF
  re-encode through Windows imaging, and BMP/GIF/ICO/WebP metadata is read-only.
- Hover previews are muted, play only the last 5 seconds, and start one short-lived mpv process per hover;
  the first preview after startup can take about a second to show its first frame.
- The export size estimate is approximate: it uses the source dimensions, frame rate and duration plus
  codec bits-per-pixel rules of thumb, not a full two-pass analysis of the video content.
- Editor Mode works with local files only. Clip export needs `ffmpeg.exe` and `ffprobe.exe`. Fast copy cuts
  snap to keyframes; accurate cuts re-encode. Live blur/black preview uses software decoding while active.
  Editor work is not saved: exiting or closing clears clips and marks after confirmation; exported files stay.
- Hover frame previews need `ffmpeg.exe` and work best on local files. Storyboards are for local video files
  only. Both keep frames in memory only. The subtitle lane and synced `.srt` export work only when an
  external `.srt` or `.vtt` subtitle file is active; embedded and picture subtitle tracks show no lane.
- Global media keys are best effort: other apps or Windows can hold the play/pause, stop, next and previous
  keys. `.m3u8` stays an HLS stream; only `.m3u` opens as a playlist. Audio EQ and Normalize apply to
  playback on this PC only, never to exported files.
- The Explorer entries are classic verbs under `HKCU\Software\Classes`; Windows 11 lists them under **Show
  more options**, not in the first-level menu. Shortcuts that point at an older version's exe keep the old
  icon until they point at the new exe.
- GIF and animated WebP exports have no sound track and always re-encode. Animated WebP needs an ffmpeg
  build with `libwebp_anim`. File size estimates are not shown for GIF or animated WebP.
- **Replace the original** keeps no backup and overwrites the source file. It is limited to single clip or
  part exports from Editor Mode for MP4, MKV, WebM and MOV sources. Exports from the regular Export window,
  image editor and batch windows always write new files.
- **Compare export** opens after single exports only (single clip or part, or the last clip of **Export all
  clips**). Exports replaced over the original and batch exports do not prompt.
