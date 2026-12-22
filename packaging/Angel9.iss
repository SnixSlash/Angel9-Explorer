; The Windows installer: Setup.exe from a self-contained publish, installed per user (no admin).
; Built by `dotnet run packaging/package.cs -- win-x64 --installer`, which publishes first and passes
; the defines below to Inno Setup 6's ISCC.exe (https://jrsoftware.org/isinfo.php). By hand:
;
;   ISCC.exe /DAppVersion=0.1.0 /DPublishDir=..\artifacts\win-x64\Angel9 packaging\Angel9.iss
;
; Paths without a drive are relative to this folder.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\win-x64\Angel9"
#endif
#ifndef OutDir
  #define OutDir "..\artifacts"
#endif
#ifndef OutName
  #define OutName "Angel9-" + AppVersion + "-win-x64-setup"
#endif
; The file version takes numbers only: 0.2.0 of 0.2.0-preview.
#define FileVersion Copy(AppVersion, 1, Pos("-", AppVersion + "-") - 1)
; x64compatible (x64, and Arm64 through emulation) or arm64.
#ifndef Arch
  #define Arch "x64compatible"
#endif

[Setup]
; The same AppId every version, so a newer Setup.exe updates an older install in place.
AppId={{671CB0FB-7854-4F79-87A9-F294CAFA5853}
AppName=Angel9
AppVersion={#AppVersion}
AppVerName=Angel9 {#AppVersion}
AppPublisher=Angel9 contributors
AppPublisherURL=https://github.com/SnixSlash/Angel9-Explorer
AppSupportURL=https://github.com/SnixSlash/Angel9-Explorer/issues
VersionInfoVersion={#FileVersion}
; Per user: %LOCALAPPDATA%\Programs\Angel9, Start menu and uninstall entry for this user only.
PrivilegesRequired=lowest
DefaultDirName={autopf}\Angel9
DisableProgramGroupPage=yes
ArchitecturesAllowed={#Arch}
ArchitecturesInstallIn64BitMode={#Arch}
MinVersion=10.0
OutputDir={#OutDir}
OutputBaseFilename={#OutName}
SetupIconFile=..\src\Angel9.App\Assets\angel9.ico
UninstallDisplayIcon={app}\Angel9.App.exe
UninstallDisplayName=Angel9
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; Closes a running Angel9 before replacing its files.
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Angel9"; Filename: "{app}\Angel9.App.exe"
Name: "{autodesktop}\Angel9"; Filename: "{app}\Angel9.App.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Angel9.App.exe"; Description: "{cm:LaunchProgram,Angel9}"; Flags: nowait postinstall skipifsilent

[Code]
// The scan cache, name lists and settings live in %LOCALAPPDATA%\Angel9 (several GB after a
// full scan). Uninstalling asks whether to delete them too, defaulting to keep; a silent
// uninstall keeps them.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Data: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;
  Data := ExpandConstant('{localappdata}\Angel9');
  if UninstallSilent or not DirExists(Data) then
    Exit;
  if SuppressibleMsgBox('Also delete Angel9''s scan cache, name lists and settings?' + #13#10#13#10 + Data + #13#10#13#10 +
      'Keep them and a reinstalled Angel9 opens the game in seconds, without scanning it again.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
    DelTree(Data, True, True, True);
end;
