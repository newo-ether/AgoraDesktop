Unicode true
ManifestDPIAware true
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 64
!include "MUI2.nsh"
!include "x64.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!define TARGET "$LOCALAPPDATA\Programs\Agora Desktop"
!define SHORTCUT "$SMPROGRAMS\Agora Desktop.lnk"
!define REGKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\newo-ether.AgoraDesktop"
OutFile "AgoraDesktop-v${VERSION}-win-x64-Setup.exe"
Name "Agora Desktop"
InstallDir "${TARGET}"
InstallDirRegKey HKCU "${REGKEY}" "InstallLocation"
!ifndef MAX_DESTINATION
  !define MAX_DESTINATION 160
!endif
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "Agora Desktop"
VIAddVersionKey "FileDescription" "Agora Desktop Setup (Windows x64)"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "newo-ether"
!define MUI_ICON "agora.ico"
!define MUI_UNICON "agora.ico"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TEXT "Install Agora Desktop ${VERSION} for your Windows account.$\r$\n$\r$\nQuit Agora Desktop from the system tray before continuing."
!insertmacro MUI_PAGE_WELCOME
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE validateDestination
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\AgoraDesktop.exe"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!insertmacro MUI_PAGE_FINISH
!define MUI_UNCONFIRMPAGE_TEXT_TOP "Remove Agora Desktop from this account? Chat history, settings and credentials will be kept. Quit Agora Desktop from the system tray before continuing."
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!macro checkFiles
  IfFileExists "$INSTDIR\AgoraDesktop.exe" 0 done
  ClearErrors
  StrCpy $0 "$INSTDIR\AgoraDesktop.exe"
  System::Call 'kernel32::CreateFileW(w r0, i 0x40000000, i 0, p 0, i 3, i 0, p 0) p.r0'
  StrCmp $0 -1 busy
  System::Call 'kernel32::CloseHandle(p r0)'
  Goto done
busy:
  MessageBox MB_ICONSTOP|MB_OK "Quit Agora Desktop from the system tray and try again." /SD IDOK
  SetErrorLevel 2
  Abort
done:
!macroend
Function .onInit
  SetShellVarContext current
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP|MB_OK "Agora Desktop requires Windows x64." /SD IDOK
    Abort
  ${EndIf}
FunctionEnd

; Check again when files are about to be published. /S and /D bypass the page.
; Keep a working registration bound to its directory. Never create a second
; installation that would orphan the first one's shortcut and uninstall entry.
Function validateDestination
  ClearErrors
  ; NSIS GetFullPathName rejects a missing leaf. The Windows API normalizes a
  ; proposed path even on a first install, without creating the directory.
  StrCpy $0 "$INSTDIR"
  System::Call 'kernel32::GetFullPathNameW(w r0, i ${NSIS_MAX_STRLEN}, w .r0, p 0) i.r2'
  IntCmp $2 0 invalid invalid +1
  IntCmp $2 ${NSIS_MAX_STRLEN} invalid +1 invalid
  StrCpy $INSTDIR "$0"
  ${GetRoot} "$INSTDIR" $1
  StrCmp $1 "" invalid
  StrCmp "$1\" "$INSTDIR" invalid
  StrCmp "$1" "$INSTDIR" invalid
  StrCpy $2 "$INSTDIR" 2
  StrCmp "$2" "\\" invalid
  StrLen $2 "$INSTDIR"
  IntCmp $2 ${MAX_DESTINATION} +1 +1 invalid
  ; Keep program files separate from private conversations, caches and secrets.
  StrLen $2 "$LOCALAPPDATA\AgoraDesktop\"
  StrCpy $3 "$INSTDIR\" $2
  StrCmp "$3" "$LOCALAPPDATA\AgoraDesktop\" invalid
  ReadRegStr $1 HKCU "${REGKEY}" "InstallLocation"
  StrCmp $1 "" checkTarget
  IfFileExists "$1\AgoraDesktop.exe" 0 checkTarget
  StrCmp $1 "$INSTDIR" checkTarget
  MessageBox MB_ICONSTOP|MB_OK "Agora Desktop is already installed in $1. Use this location to update, or uninstall first to move the program. Your data will be kept." /SD IDOK
  SetErrorLevel 5
  Abort
checkTarget:
  System::Call 'kernel32::GetFileAttributesW(w r0) i.r2'
  IntCmp $2 -1 ready
  IntOp $3 $2 & 0x410 ; directory, no reparse points
  IntCmp $3 16 +1 invalid invalid
  StrCmp $1 "$INSTDIR" 0 empty
  IfFileExists "$INSTDIR\Uninstall.exe" 0 empty
  IfFileExists "$INSTDIR\AgoraDesktop.exe" ready empty
empty:
  ClearErrors
  FindFirst $2 $3 "$INSTDIR\*"
  IfErrors noEntries
nextEntry:
  StrCmp $3 "." skip
  StrCmp $3 ".." skip
  StrCmp $3 "" endSearch
  FindClose $2
  Goto conflict
skip:
  ClearErrors
  FindNext $2 $3
  IfErrors endSearch nextEntry
endSearch:
  FindClose $2
noEntries:
  ; A missing or inaccessible directory will fail SetOutPath, never divert files
  ; into a stale working directory.
  Goto ready
conflict:
  MessageBox MB_ICONSTOP|MB_OK "Choose an empty folder or your registered Agora Desktop installation." /SD IDOK
  SetErrorLevel 3
  Abort
invalid:
  MessageBox MB_ICONSTOP|MB_OK "Choose a shorter local program folder, outside the Agora data folder." /SD IDOK
  SetErrorLevel 4
  Abort
ready:
  ClearErrors
FunctionEnd
Function un.onInit
  SetShellVarContext current
  ReadRegStr $0 HKCU "${REGKEY}" "InstallLocation"
  StrCmp $0 $INSTDIR +2
  Abort
  System::Call 'kernel32::GetFileAttributesW(w r0) i.r2'
  IntOp $2 $2 & 0x410
  IntCmp $2 16 +2
  Abort
FunctionEnd
Section "Agora Desktop"
  Call validateDestination
  !insertmacro checkFiles
  ClearErrors
  SetOutPath "$INSTDIR"
  IfErrors 0 +3
  SetErrorLevel 6
  Abort
  SetOverwrite on
  File /r "ship\AgoraDesktop\*.*"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateShortcut "${SHORTCUT}" "$INSTDIR\AgoraDesktop.exe"
  WriteRegStr HKCU "${REGKEY}" "DisplayName" "Agora Desktop"
  WriteRegStr HKCU "${REGKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${REGKEY}" "Publisher" "newo-ether"
  WriteRegStr HKCU "${REGKEY}" "DisplayIcon" "$INSTDIR\AgoraDesktop.exe"
  WriteRegStr HKCU "${REGKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${REGKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${REGKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegStr HKCU "${REGKEY}" "URLInfoAbout" "https://github.com/newo-ether/AgoraDesktop"
  WriteRegDWORD HKCU "${REGKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${REGKEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  WriteRegDWORD HKCU "${REGKEY}" "EstimatedSize" $0
SectionEnd
Section "Uninstall"
  !insertmacro checkFiles
  Delete "${SHORTCUT}"
  !include "remove-files.nsh"
  Delete "$INSTDIR\Uninstall.exe"
  DeleteRegKey HKCU "${REGKEY}"
  RMDir "$INSTDIR"
SectionEnd
