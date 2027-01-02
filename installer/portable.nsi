; Spektor portable launcher: one exe that unpacks the app next to itself on first run
; and starts Spektor.exe. Later runs start at once. If the folder of the exe is not
; writable, the app is unpacked to %LOCALAPPDATA%\Programs\Spektor-<version> instead.
; Build from the repo root with scripts\build-release.ps1, or directly:
;   makensis installer\portable.nsi

Unicode true

!ifndef VERSION
  !define VERSION "1.3.0"
!endif
!ifndef VERSION4
  !define VERSION4 "1.3.0.0"
!endif
; Paths are relative to this script's folder (installer\).
!ifndef SOURCE_DIR
  !define SOURCE_DIR "..\publish\package"
!endif
!ifndef OUT_DIR
  !define OUT_DIR "..\dist"
!endif

!define APP_NAME "Spektor"
!define APP_EXE "Spektor.exe"

Name "${APP_NAME} ${VERSION} Portable"
OutFile "${OUT_DIR}\${APP_NAME}-${VERSION}_portable.exe"
Icon "..\src\Spektor\Assets\Spektor.ico"
RequestExecutionLevel user
SilentInstall silent
AutoCloseWindow true
ShowInstDetails nevershow
SetCompressor /SOLID lzma
SetCompressorDictSize 32

VIProductVersion "${VERSION4}"
VIAddVersionKey "ProductName" "${APP_NAME} Portable"
VIAddVersionKey "FileDescription" "${APP_NAME} ${VERSION} Portable"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Spektor contributors"

Section
  ; Target folder: next to this exe, so the whole app moves with the exe.
  StrCpy $R0 "$EXEDIR\${APP_NAME}-${VERSION}"

  ClearErrors
  FileOpen $0 "$EXEDIR\.spektor-write-test" w
  IfErrors 0 writable
    ; The exe folder is read-only (for example a mounted ISO or Program Files).
    StrCpy $R0 "$LOCALAPPDATA\Programs\${APP_NAME}-${VERSION}"
    Goto check
  writable:
    FileClose $0
    Delete "$EXEDIR\.spektor-write-test"

  check:
  IfFileExists "$R0\${APP_EXE}" launch
    CreateDirectory "$R0"
    SetOutPath "$R0"
    File /r "${SOURCE_DIR}\*.*"

  launch:
  SetOutPath "$EXEDIR"
!ifndef NO_LAUNCH
  Exec '"$R0\${APP_EXE}"'
!endif
SectionEnd
