#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\release"
#endif
#ifndef SelfTestCommand
  #define SelfTestCommand "--self-test"
#endif

[Setup]
AppId={{B1D1EC8D-9E8E-4F4F-9E6C-AB1D38B45A10}
AppName=Database DDL MCP
AppVersion={#AppVersion}
AppPublisher=Database DDL MCP contributors
DefaultDirName={localappdata}\Programs\DatabaseDdlMcp
DefaultGroupName=Database DDL MCP
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesInstallIn64BitMode=x64os
ArchitecturesAllowed=x64os
OutputDir={#OutputDir}
OutputBaseFilename=DatabaseDdlMcp-Setup-{#AppVersion}-win-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
Uninstallable=yes
VersionInfoVersion={#AppVersion}
VersionInfoProductName=Database DDL MCP
VersionInfoCompany=Database DDL MCP contributors
SetupLogging=yes

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\NOTICE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Database DDL MCP Setup"; Filename: "{app}\DDLProvider.exe"; Parameters: "setup"
Name: "{autodesktop}\Database DDL MCP Setup"; Filename: "{app}\DDLProvider.exe"; Parameters: "setup"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a setup shortcut on the desktop"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Run]
Filename: "{app}\DDLProvider.exe"; Parameters: "setup"; Description: "Configure Database DDL MCP now"; Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{app}\DDLProvider.exe"; Parameters: "uninstall-cleanup"; Flags: runhidden waituntilterminated; RunOnceId: "DatabaseDdlMcpCleanup"

[Code]
var
  BackupDir: String;
  HadPreviousInstall: Boolean;
  InstallVerified: Boolean;
  PreviousDisplayVersion: String;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssInstall then
  begin
    BackupDir := ExpandConstant('{app}') + '.previous';
    HadPreviousInstall := DirExists(ExpandConstant('{app}'));
    PreviousDisplayVersion := '';
    if HadPreviousInstall then
      RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{B1D1EC8D-9E8E-4F4F-9E6C-AB1D38B45A10}_is1', 'DisplayVersion', PreviousDisplayVersion);
    if DirExists(BackupDir) then
      DelTree(BackupDir, True, True, True);
    if HadPreviousInstall and not RenameFile(ExpandConstant('{app}'), BackupDir) then
      RaiseException('Could not move the previous installation. Close Codex and try again.');
  end;

  if CurStep = ssPostInstall then
  begin
    if not Exec(ExpandConstant('{app}\DDLProvider.exe'), '{#SelfTestCommand}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
      RaiseException('The installed program failed its startup check. The installer will restore the previous version.');
    InstallVerified := True;
    if HadPreviousInstall and DirExists(BackupDir) then
      DelTree(BackupDir, True, True, True);
  end;
end;

procedure DeinitializeSetup();
begin
  if not InstallVerified then
  begin
    if DirExists(ExpandConstant('{app}')) then
      DelTree(ExpandConstant('{app}'), True, True, True);
    if HadPreviousInstall and DirExists(BackupDir) then
      RenameFile(BackupDir, ExpandConstant('{app}'));
    if HadPreviousInstall and (PreviousDisplayVersion <> '') then
      RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{B1D1EC8D-9E8E-4F4F-9E6C-AB1D38B45A10}_is1', 'DisplayVersion', PreviousDisplayVersion);
  end;
end;
