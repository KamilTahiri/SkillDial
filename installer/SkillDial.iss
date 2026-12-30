
#ifndef Payload
  #error "Pass the staged publish directory with /DPayload"
#endif
#ifndef Output
  #error "Pass the setup output directory with /DOutput"
#endif
#ifndef ProductVersion
  #error "Pass the built application version with /DProductVersion"
#endif

#ifdef TestPackage
  #define ProductName "SkillDial Setup Smoke Test"
#else
  #define ProductName "SkillDial"
#endif

[Setup]
#ifdef TestPackage
AppId=SkillDialSetupSmokeTest
#else
; SkillDial 3.0 has its own AppId; Setup removes a SkillHub install (AppId 989E9751-...) after moving it over.
AppId={{DBF3E20D-92E2-420A-B300-5D402216BD83}
#endif
AppName={#ProductName}
AppVersion={#ProductVersion}
VersionInfoProductName={#ProductName}
VersionInfoVersion={#ProductVersion}
AppPublisher=SkillDial
AppPublisherURL=https://github.com/KamilTahiri/SkillDial
DefaultDirName={localappdata}\{#ProductName}
DefaultGroupName=SkillDial
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#Output}
OutputBaseFilename=SkillDial-Setup
UninstallDisplayIcon={app}\SkillDial.exe
; Without this Inno names the Apps & features entry "SkillDial version X.Y.Z"; winget and users match on the plain name.
UninstallDisplayName={#ProductName}
SetupIconFile={#Payload}\skilldial.ico
Compression=lzma2/fast
SolidCompression=yes
CloseApplications=yes
CloseApplicationsFilter=SkillDial.exe,SkillHub.exe
RestartApplications=no
; Tell Explorer that icons changed (SHCNE_ASSOCCHANGED) once setup finishes.
ChangesAssociations=yes
#ifdef ReleaseSigning
SignTool=skilldial
SignedUninstaller=yes
#endif

[InstallDelete]
; Older releases shipped these symbols. Preserve all unrelated files.
Type: files; Name: "{app}\SkillDial.pdb"
Type: files; Name: "{app}\SkillDial.Core.pdb"

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

#ifndef TestPackage
[Icons]
Name: "{group}\SkillDial"; Filename: "{app}\SkillDial.exe"; WorkingDir: "{app}"; IconFilename: "{app}\skilldial.ico"

[Run]
; Refresh Explorer's icon cache so the taskbar, Start menu and pinned shortcuts drop an older SkillDial icon.
; It also runs for silent installs (install.ps1 and the in-app updater).
Filename: "{sys}\ie4uinit.exe"; Parameters: "-show"; Flags: runhidden skipifdoesntexist; StatusMsg: "Refreshing Windows icons..."
Filename: "{app}\SkillDial.exe"; Description: "Open SkillDial"; Flags: nowait postinstall skipifsilent

#endif

[UninstallRun]
; Before the files go: stop SkillDial running from this folder and remove the sign-in entry and AI-client MCP entries
; that launch this copy (never another install's). The smoke-test package points it at the test's temporary home;
; Inno expands {%SKILLDIAL_SMOKE_HOME} at install time, so Smoke-Setup.ps1 sets it before running setup.
#ifdef TestPackage
Filename: "{app}\SkillDial.exe"; Parameters: "uninstall --this-install --home ""{%SKILLDIAL_SMOKE_HOME}"""; Flags: runhidden waituntilterminated skipifdoesntexist; RunOnceId: "SkillDialCleanup"
#else
Filename: "{app}\SkillDial.exe"; Parameters: "uninstall --this-install"; Flags: runhidden waituntilterminated skipifdoesntexist; RunOnceId: "SkillDialCleanup"
#endif

[Code]
const
  WebViewClient = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

function HasRuntime(Root: Integer): Boolean;
var
  Version: String;
begin
  Result := RegQueryStringValue(Root, WebViewClient, 'pv', Version) and
    (Version <> '') and (Version <> '0.0.0.0');
end;

function InitializeSetup(): Boolean;
begin
  Result := HasRuntime(HKLM32) or HasRuntime(HKCU32) or HasRuntime(HKLM64) or HasRuntime(HKCU64);
  if not Result then
    SuppressibleMsgBox('Install the Microsoft Edge WebView2 Evergreen Runtime, then run SkillDial Setup again.' + #13#10 +
      'https://developer.microsoft.com/microsoft-edge/webview2/', mbError, MB_OK, IDOK);
end;

#ifndef TestPackage
const
  PreRenameUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{989E9751-1C92-4424-B44B-90E4E4B25225}_is1';

{ SkillDial 3.0 replaces SkillHub. The new executable first copies ~/.skillhub to ~/.skilldial and moves the MCP and
  sign-in entries over while the old program still exists; then the old install is removed with its own uninstaller,
  which only touches entries that still launch SkillHub.exe and never the skill library. }
procedure MigrateFromSkillHub();
var
  UninstallString, OldFolder: String;
  ResultCode, Waited: Integer;
begin
  Exec(ExpandConstant('{app}\SkillDial.exe'), 'migrate-legacy', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  if RegQueryStringValue(HKCU, PreRenameUninstallKey, 'UninstallString', UninstallString) then
  begin
    Exec(RemoveQuotes(UninstallString), '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    { The Inno uninstaller hands over to a temporary copy and returns at once: wait until it removed its entry. }
    Waited := 0;
    while RegKeyExists(HKCU, PreRenameUninstallKey) and (Waited < 120) do
    begin
      Sleep(250);
      Waited := Waited + 1;
    end;
  end;
  { Left behind by the old uninstaller: the window profile (already copied to SkillDial), the source-checkout note and
    files that earlier SkillHub versions installed but no longer listed. The folder only ever held the program, never
    skills (those live in ~/.skillhub, kept as a backup). Only removed once the old uninstaller has finished. }
  OldFolder := ExpandConstant('{localappdata}\SkillHub');
  if FileExists(OldFolder + '\SkillHub.exe') or RegKeyExists(HKCU, PreRenameUninstallKey) then exit;
  DelTree(OldFolder, True, True, True);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then MigrateFromSkillHub();
end;
#endif
