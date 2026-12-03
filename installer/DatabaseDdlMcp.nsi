Unicode true
RequestExecutionLevel user
SetCompressor /FINAL zlib

!include "LogicLib.nsh"

!ifndef AppVersion
  !define AppVersion "1.0.0"
!endif
!ifndef FileVersion
  !define FileVersion "1.0.0.0"
!endif
!ifndef PublishDir
  !define PublishDir "..\artifacts\publish\win-x64"
!endif
!ifndef OutputDir
  !define OutputDir "..\artifacts\release"
!endif
!ifndef ProjectRoot
  !define ProjectRoot ".."
!endif
!ifndef ProductKey
  !define ProductKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\DatabaseDdlMcp"
!endif
!ifndef StartMenuFolder
  !define StartMenuFolder "Database DDL MCP"
!endif
!ifndef StageSelfTestCommand
  !define StageSelfTestCommand "--self-test"
!endif
!ifndef InstalledSelfTestCommand
  !define InstalledSelfTestCommand "--self-test"
!endif

!define ProductName "Database DDL MCP"

Name "${ProductName}"
OutFile "${OutputDir}\DatabaseDdlMcp-Setup-${AppVersion}-win-x64.exe"
InstallDir "$LOCALAPPDATA\Programs\DatabaseDdlMcp"
InstallDirRegKey HKCU "${ProductKey}" "InstallLocation"
ShowInstDetails show
ShowUninstDetails show
BrandingText "${ProductName} ${AppVersion}"

VIProductVersion "${FileVersion}"
VIAddVersionKey "ProductName" "${ProductName}"
VIAddVersionKey "ProductVersion" "${AppVersion}"
VIAddVersionKey "FileVersion" "${FileVersion}"
VIAddVersionKey "CompanyName" "Database DDL MCP contributors"
VIAddVersionKey "FileDescription" "Per-user installer for ${ProductName}"
VIAddVersionKey "LegalCopyright" "Licensed under Apache-2.0"

Page directory
Page instfiles
UninstPage uninstConfirm
UninstPage instfiles

Var StageDir
Var BackupDir
Var PreviousInstallLocation
Var PreviousDisplayVersion
Var HadPreviousInstall

Function .onInit
  SetShellVarContext current
  ReadRegStr $PreviousInstallLocation HKCU "${ProductKey}" "InstallLocation"
  ReadRegStr $PreviousDisplayVersion HKCU "${ProductKey}" "DisplayVersion"
  ${If} $PreviousInstallLocation != ""
    StrCpy $INSTDIR $PreviousInstallLocation
  ${EndIf}
  StrCpy $StageDir "$INSTDIR.__new"
  StrCpy $BackupDir "$INSTDIR.__previous"
FunctionEnd

Function .onVerifyInstDir
  ${If} $PreviousInstallLocation != ""
  ${AndIf} $INSTDIR != $PreviousInstallLocation
    MessageBox MB_ICONSTOP|MB_OK "This installation is registered at:$\r$\n$PreviousInstallLocation$\r$\nKeep that folder to update it safely."
    Abort
  ${EndIf}
FunctionEnd

Function un.onInit
  ReadRegStr $0 HKCU "${ProductKey}" "InstallLocation"
  ${If} $0 == ""
    MessageBox MB_ICONSTOP|MB_OK "The installation location could not be verified. No files were removed."
    Abort
  ${EndIf}
  ${If} $0 != $INSTDIR
    MessageBox MB_ICONSTOP|MB_OK "This uninstaller is not running from its registered installation folder. No files were removed."
    Abort
  ${EndIf}
FunctionEnd

Section "Install"
  SetShellVarContext current

  ${If} $PreviousInstallLocation != ""
  ${AndIfNot} ${FileExists} "$INSTDIR\Uninstall.exe"
    MessageBox MB_ICONSTOP|MB_OK "The registered installation is incomplete. The installer will not replace or remove its files. Restore it or remove its registration before continuing."
    Abort
  ${EndIf}

  ${If} ${FileExists} "$BackupDir\."
    MessageBox MB_ICONSTOP|MB_OK "A previous installation backup already exists and was left untouched:$\r$\n$BackupDir$\r$\nInspect or restore it before updating."
    Abort
  ${EndIf}
  ${If} ${FileExists} "$StageDir\."
    MessageBox MB_ICONSTOP|MB_OK "A previous staging folder already exists and was left untouched:$\r$\n$StageDir$\r$\nInspect or remove it before installing."
    Abort
  ${EndIf}

  StrCpy $HadPreviousInstall "0"
  ${If} ${FileExists} "$INSTDIR\."
    ${If} $PreviousInstallLocation == ""
      MessageBox MB_ICONSTOP|MB_OK "The selected folder is not empty and is not a registered Database DDL MCP installation. Choose an empty folder."
      Abort
    ${EndIf}
    StrCpy $HadPreviousInstall "1"
  ${EndIf}

  ClearErrors
  CreateDirectory "$StageDir"
  IfFileExists "$StageDir\." stage_directory_ready stage_create_failed
stage_directory_ready:
  SetOutPath "$StageDir"
  File /r "${PublishDir}\*.*"
  File "${ProjectRoot}\LICENSE"
  File "${ProjectRoot}\NOTICE"
  File "${ProjectRoot}\THIRD-PARTY-NOTICES.md"
  File "${ProjectRoot}\installer\NSIS-THIRD-PARTY-NOTICE.txt"

  DetailPrint "Checking the staged executable before changing the current installation..."
  ExecWait '"$StageDir\DDLProvider.exe" ${StageSelfTestCommand}' $0
  ${If} $0 != 0
    DetailPrint "The staged executable failed its startup check (exit code $0)."
    Goto stage_failed
  ${EndIf}

  SetOutPath "$TEMP"
  ${If} $HadPreviousInstall == "1"
    ClearErrors
    Rename "$INSTDIR" "$BackupDir"
    IfErrors backup_move_failed
  ${Else}
    ${If} ${FileExists} "$INSTDIR\."
      MessageBox MB_ICONSTOP|MB_OK "The selected folder became non-empty during installation. No files were replaced."
      Goto stage_failed
    ${EndIf}
    ClearErrors
    RMDir "$INSTDIR"
    IfErrors stage_failed
  ${EndIf}

  ClearErrors
  Rename "$StageDir" "$INSTDIR"
  IfErrors install_move_failed

  DetailPrint "Checking the installed executable..."
  ExecWait '"$INSTDIR\DDLProvider.exe" ${InstalledSelfTestCommand}' $0
  ${If} $0 != 0
    DetailPrint "The installed executable failed its startup check (exit code $0). Restoring the previous installation."
    Goto installed_failed
  ${EndIf}

  ClearErrors
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  IfErrors installed_failed

  WriteRegStr HKCU "${ProductKey}" "DisplayName" "${ProductName}"
  WriteRegStr HKCU "${ProductKey}" "DisplayVersion" "${AppVersion}"
  WriteRegStr HKCU "${ProductKey}" "Publisher" "Database DDL MCP contributors"
  WriteRegStr HKCU "${ProductKey}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${ProductKey}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${ProductKey}" "NoModify" 1
  WriteRegDWORD HKCU "${ProductKey}" "NoRepair" 1

  CreateDirectory "$SMPROGRAMS\${StartMenuFolder}"
  CreateShortCut "$SMPROGRAMS\${StartMenuFolder}\Setup.lnk" "$INSTDIR\DDLProvider.exe" "setup"
  CreateShortCut "$SMPROGRAMS\${StartMenuFolder}\Doctor.lnk" "$INSTDIR\DDLProvider.exe" "doctor"

  ${If} $HadPreviousInstall == "1"
    RMDir /r "$BackupDir"
    ${If} ${FileExists} "$BackupDir\."
      MessageBox MB_ICONEXCLAMATION|MB_OK "The update succeeded, but its backup could not be removed. It was left here:$\r$\n$BackupDir$\r$\nResolve this before the next update."
    ${EndIf}
  ${EndIf}
  Goto install_done

stage_create_failed:
  RMDir /r "$StageDir"
  MessageBox MB_ICONSTOP|MB_OK "Could not create the staging directory. The installation was not changed."
  Abort

backup_move_failed:
  RMDir /r "$StageDir"
  MessageBox MB_ICONSTOP|MB_OK "Could not move the previous installation to its backup location. The existing installation was not changed. Close Codex and retry."
  Abort

install_move_failed:
  ${If} $HadPreviousInstall == "1"
    ClearErrors
    Rename "$BackupDir" "$INSTDIR"
  ${EndIf}
  RMDir /r "$StageDir"
  MessageBox MB_ICONSTOP|MB_OK "Could not activate the staged installation. The previous installation was restored when possible."
  Abort

installed_failed:
  SetOutPath "$TEMP"
  RMDir /r "$INSTDIR"
  ${If} $HadPreviousInstall == "1"
    ClearErrors
    Rename "$BackupDir" "$INSTDIR"
    IfErrors rollback_failed
    WriteRegStr HKCU "${ProductKey}" "DisplayVersion" "$PreviousDisplayVersion"
  ${Else}
    DeleteRegKey HKCU "${ProductKey}"
  ${EndIf}
  MessageBox MB_ICONSTOP|MB_OK "The new installation failed verification. The previous version was restored."
  Abort

rollback_failed:
  MessageBox MB_ICONSTOP|MB_OK "Automatic rollback could not restore the previous installation. Keep this recovery folder and contact support:$\r$\n$BackupDir"
  Abort

stage_failed:
  SetOutPath "$TEMP"
  RMDir /r "$StageDir"
  MessageBox MB_ICONSTOP|MB_OK "Installation stopped before changing the current application."
  Abort

install_done:
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  ExecWait '"$INSTDIR\DDLProvider.exe" uninstall-cleanup' $0
  ${If} $0 != 0
    MessageBox MB_ICONEXCLAMATION|MB_YESNO|MB_DEFBUTTON2 "The application could not verify or remove its Codex entry, configuration or credentials. They were left in place for recovery. Remove the program files anyway?" IDYES continue_uninstall
    Abort
  ${EndIf}

continue_uninstall:
  SetOutPath "$TEMP"
  Delete "$SMPROGRAMS\${StartMenuFolder}\Setup.lnk"
  Delete "$SMPROGRAMS\${StartMenuFolder}\Doctor.lnk"
  RMDir "$SMPROGRAMS\${StartMenuFolder}"
  DeleteRegKey HKCU "${ProductKey}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir /r "$INSTDIR"
  RMDir "$INSTDIR"
SectionEnd
