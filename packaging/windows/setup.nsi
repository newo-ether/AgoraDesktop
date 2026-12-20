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
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "Agora Desktop"
VIAddVersionKey "FileDescription" "Agora Desktop Setup (Windows x64)"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "newo-ether"
!define MUI_ICON "agora.ico"
!define MUI_UNICON "agora.ico"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TEXT "Install Agora Desktop ${VERSION} for your Windows account.$\r$\n$\r$\nQuit Agora Desktop from the system tray before continuing.$\r$\n$\r$\nDestination: $INSTDIR"
!insertmacro MUI_PAGE_WELCOME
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
  System::Call 'kernel32::CreateFileW(w "$INSTDIR\AgoraDesktop.exe", i 0x40000000, i 0, p 0, i 3, i 0, p 0) p.r0'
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
  StrCpy $INSTDIR "${TARGET}"
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP|MB_OK "Agora Desktop requires Windows x64." /SD IDOK
    Abort
  ${EndIf}
  IfFileExists "$INSTDIR\*.*" 0 ready
  IfFileExists "$INSTDIR\Uninstall.exe" 0 conflict
  ReadRegStr $0 HKCU "${REGKEY}" "InstallLocation"
  StrCmp $0 $INSTDIR ready
conflict:
  MessageBox MB_ICONSTOP|MB_OK "The installation folder is already in use. Move its contents before running Setup." /SD IDOK
  Abort
ready:
FunctionEnd
Function un.onInit
  SetShellVarContext current
  StrCmp $INSTDIR "${TARGET}" +2
  Abort
  ReadRegStr $0 HKCU "${REGKEY}" "InstallLocation"
  StrCmp $0 $INSTDIR +2
  Abort
FunctionEnd
Section "Agora Desktop"
  !insertmacro checkFiles
  SetOutPath "$INSTDIR"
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
