; Windows installer. Built by package-windows.ps1, which passes the defines below.
; Installs per user by default (no administrator rights); the user can choose all users instead.

#ifndef AppVersion
  #define AppVersion "0.1.0-dev"
#endif
#ifndef FileVersion
  #define FileVersion "0.1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
; Never change AppId: it is how upgrades find the installed copy.
AppId={{7C1E3B52-9F4D-4A8E-B6C1-2D5F0E8A9B34}
AppName=Gitdrasil
AppVersion={#AppVersion}
AppVerName=Gitdrasil {#AppVersion}
VersionInfoVersion={#FileVersion}
VersionInfoProductTextVersion={#AppVersion}
AppPublisher=Gitdrasil
AppPublisherURL=https://github.com/jjdelgado/Gitdrasil
AppSupportURL=https://github.com/jjdelgado/Gitdrasil/issues
DefaultDirName={autopf}\Gitdrasil
DefaultGroupName=Gitdrasil
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
LicenseFile={#SourceDir}\LICENSE
SetupIconFile=..\src\Gitdrasil.App\Assets\gitdrasil.ico
UninstallDisplayIcon={app}\Gitdrasil.exe
OutputDir={#OutputDir}
OutputBaseFilename=Gitdrasil-{#AppVersion}-win-x64-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\Gitdrasil"; Filename: "{app}\Gitdrasil.exe"
Name: "{autodesktop}\Gitdrasil"; Filename: "{app}\Gitdrasil.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Gitdrasil.exe"; Description: "{cm:LaunchProgram,Gitdrasil}"; Flags: nowait postinstall skipifsilent
; An update started from the app (silent, /RELAUNCH=1) opens it again when done.
Filename: "{app}\Gitdrasil.exe"; Flags: nowait runasoriginaluser; Check: Relaunch

; Settings in %APPDATA%\Gitdrasil are left in place on uninstall, so a reinstall keeps the favourites.

[Code]
function Relaunch: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;
