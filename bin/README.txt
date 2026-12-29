Spektor expects these binaries in this folder (next to Spektor.exe after a build):

  mpv.exe      https://mpv.io/installation/  (or https://github.com/mpv-player/mpv/releases)
  yt-dlp.exe   https://github.com/yt-dlp/yt-dlp/releases

Optional converter, frame previews, storyboard and Library thumbnails (Convert button, seek bar):

  ffmpeg.exe   https://ffmpeg.org/download.html  (Windows builds: https://www.gyan.dev/ffmpeg/builds/)
  ffprobe.exe  Ships in the same ffmpeg archive

Optional speech captions (last resort when a video has no subtitles):

  whisper-server.exe + its DLL files  Windows x64 build from https://github.com/ggml-org/whisper.cpp/releases
  model ggml-large-v3-turbo-q5_0.bin   Downloaded by Spektor in Settings > Speech captions (whisper.cpp)
                                        from https://huggingface.co/ggerganov/whisper.cpp

Put whisper-server.exe (with its DLLs) in this folder or choose it in Settings. The
model is stored in %LOCALAPPDATA%\Spektor\models by default.

The build copies this folder to <output>/bin. You can also choose mpv.exe and yt-dlp.exe in
Spektor's setup prompt or in Settings, and ffmpeg.exe / ffprobe.exe in Settings. ffmpeg.exe and
ffprobe.exe are also found on the Windows PATH when they are not in this folder or in Settings.
The release packages include mpv.exe and yt-dlp.exe. With automatic updates on, the setup install
keeps both up to date from the official GitHub releases and ships the newest builds in every Spektor
release. For portable/zip copies, replace them with newer builds when needed. Developers: run
scripts\update-tools.ps1 before a release to put the newest mpv.exe and yt-dlp.exe in this folder.

To add "Open in Spektor" to the Explorer right-click menu for the current Windows user,
turn on the checkbox in Settings and save. No administrator rights or extra files are needed.
