!include "MUI2.nsh"

!ifndef VERSION
  !define VERSION "1.0.0"
!endif
!ifndef EXE_PATH
  !define EXE_PATH "..\publish\OledLens.exe"
!endif
!ifndef OUT_FILE
  !define OUT_FILE "..\release\OledLens-Setup-${VERSION}-win-x64.exe"
!endif

Name "OledLens ${VERSION}"
OutFile "${OUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\OledLens"
InstallDirRegKey HKCU "Software\OledLens" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma

!define MUI_ICON "..\assets\icon.ico"
!define MUI_UNICON "..\assets\icon.ico"

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "OledLens"
VIAddVersionKey "CompanyName" "Kabron Kline"
VIAddVersionKey "FileDescription" "OledLens — Optical iPhone-Guided OLED Text & Display Calibrator Installer"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Copyright © Kabron Kline"
VIAddVersionKey "OriginalFilename" "OledLens-Setup.exe"
VIAddVersionKey "InternalName" "OledLens-Setup"

!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

Section "OledLens Application" SecMain
  SectionIn RO
  SetOutPath "$INSTDIR"
  File /oname=OledLens.exe "${EXE_PATH}"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  WriteRegStr HKCU "Software\OledLens" "InstallDir" "$INSTDIR"

  ; Start Menu & Desktop Shortcuts
  CreateDirectory "$SMPROGRAMS\OledLens"
  CreateShortcut "$SMPROGRAMS\OledLens\OledLens.lnk" "$INSTDIR\OledLens.exe"
  CreateShortcut "$SMPROGRAMS\OledLens\Uninstall OledLens.lnk" "$INSTDIR\Uninstall.exe"
  CreateShortcut "$DESKTOP\OledLens.lnk" "$INSTDIR\OledLens.exe"

  ; Add/Remove Programs
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\OledLens" "DisplayName" "OledLens"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\OledLens" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\OledLens" "Publisher" "Kabron Kline"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\OledLens" "DisplayIcon" "$INSTDIR\OledLens.exe"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\OledLens" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\OledLens" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\OledLens" "NoRepair" 1
SectionEnd

Section "Uninstall"
  Delete "$DESKTOP\OledLens.lnk"
  Delete "$SMPROGRAMS\OledLens\OledLens.lnk"
  Delete "$SMPROGRAMS\OledLens\Uninstall OledLens.lnk"
  RMDir "$SMPROGRAMS\OledLens"

  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\OledLens"
  DeleteRegKey HKCU "Software\OledLens"

  Delete "$INSTDIR\OledLens.exe"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
