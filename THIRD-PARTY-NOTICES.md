# Third-party notices

Spektor's own source code is released under the MIT License (see [LICENSE](LICENSE)).
The release packages (`_setup.exe`, `_portable.exe`, `-win-x64.zip`) also contain the
third-party programs listed below as separate executable files. Each keeps its own license.

## mpv (`bin\mpv.exe`)

- Version: mpv v0.42.0-269-gafd386480, shinchiro Windows build, built on 2026-12-10
  (run `mpv.exe --version` to see the exact build).
- Project: <https://github.com/mpv-player/mpv>
- License: GNU General Public License, version 2 or later (GPLv2+). The Windows build
  links GPL-enabled FFmpeg libraries. A copy of the license is in
  [licenses/GPL-2.0.txt](licenses/GPL-2.0.txt).
- Source code: <https://github.com/mpv-player/mpv> (tag `v0.42.0`; this build is 269 commits after
  `v0.42.0`). Build scripts for this Windows build: <https://github.com/shinchiro/mpv-winbuild-cmake>.
- FFmpeg libraries linked into `mpv.exe`: <https://ffmpeg.org>, source at
  <https://github.com/FFmpeg/FFmpeg>.
- Spektor starts `mpv.exe` as a separate process and controls it over a named pipe.
  mpv is not linked into Spektor.

## yt-dlp (`bin\yt-dlp.exe`)

- Version: 2026.12.12 (run `yt-dlp.exe --version` to see the exact build).
- Project: <https://github.com/yt-dlp/yt-dlp>
- License: The Unlicense (public domain dedication). Copy in
  [licenses/Unlicense.txt](licenses/Unlicense.txt).
- Automatic updates download newer `mpv.exe` and `yt-dlp.exe` builds from these official GitHub
  releases when the user turns automatic updates on.

## .NET runtime (self-contained packages)

- The setup, portable and zip packages include the .NET 8 runtime by Microsoft.
- License: MIT, <https://github.com/dotnet/runtime/blob/main/LICENSE.TXT>

## Optional tools (not included in the release packages)

- **FFmpeg / FFprobe** (`ffmpeg.exe`, `ffprobe.exe`): used for Export, clip export, hover
  frame previews, storyboards, WebP export and Library thumbnails. Get a Windows build from
  <https://ffmpeg.org/download.html>. FFmpeg builds are GPL or LGPL depending on their
  configuration.
- **whisper.cpp** (`whisper-server.exe` and its DLLs) and the speech model
  `ggml-large-v3-turbo-q5_0.bin`: used for optional speech captions. whisper.cpp is MIT
  licensed (<https://github.com/ggml-org/whisper.cpp>). Spektor downloads the model from
  <https://huggingface.co/ggerganov/whisper.cpp> when you ask for it in Settings.
- **OpenSubtitles**: optional subtitle search uses your own API key and account on
  <https://www.opensubtitles.com>.

## Build-time tools (not included in the release packages)

- **NSIS** (<https://nsis.sourceforge.io>): compiles `installer\setup.nsi` and
  `installer\portable.nsi` into the setup and portable executables.
