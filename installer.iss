; Inno Setup script for the WallArt per-user installer.
; The workflow passes the release version via /DAppVersion=... and a numeric
; Windows version via /DAppVersionNumeric=... (for example 1.6.3 / 1.6.3.0).

#ifndef AppVersion
  #define AppVersion "dev"
#endif
#ifndef AppVersionNumeric
  #define AppVersionNumeric "0.0.0.0"
#endif

#define AppName "WallArt"
#define AppPublisher "Furkan Şen"
#define AppExeName "WallArt.exe"
#define AppUrl "https://github.com/shenfurkan/Wallart"

[Setup]
; Stable AppId so newer installers upgrade the same installation entry.
AppId={{B2E7F8A1-4C3D-4E5F-9A1B-2C3D4E5F6A7B}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
AppCopyright=MIT License - Copyright (c) 2026 Furkan Şen
AppComments=Automatic fine art wallpaper daemon for Windows
; File properties shown in Explorer and Windows "Apps & features".
VersionInfoVersion={#AppVersionNumeric}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} installer
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersionNumeric}
VersionInfoCopyright=MIT License - Copyright (c) 2026 Furkan Şen

; Per-user install: no administrator rights needed.
PrivilegesRequired=lowest
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
OutputDir=installer_output
OutputBaseFilename=WallArt_v{#AppVersion}_Setup
SetupIconFile=Wallart.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExeName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
; Single-file self-contained publish output from the GitHub Actions build.
Source: "publish\WallArt.exe"; DestDir: "{app}"; Flags: ignoreversion
; Ship the MIT license alongside the app.
Source: "LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
; Clean up the old registry-based autostart value if an old version created one.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "WallArt"; Flags: deletevalue

[Run]
; Normal installs show the "Launch WallArt" checkbox on the finish page.
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
; Silent installs (auto-update) restart WallArt hidden in the tray.
Filename: "{app}\{#AppExeName}"; Parameters: "--autostart"; Flags: nowait; Check: WizardSilent

[UninstallDelete]
; The app creates this Startup shortcut on first launch.
Type: files; Name: "{userstartup}\WallArt.lnk"
; Config and logs live under AppData\WallArt.
Type: filesandordirs; Name: "{userappdata}\WallArt"
; Remaining files in the install directory (if any).
Type: filesandordirs; Name: "{app}"

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  PicturesPath: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // Ask before removing downloaded wallpapers; config/logs are already removed above.
    PicturesPath := ExpandConstant('{userpictures}\Wallpaper Art');
    if DirExists(PicturesPath) then
    begin
      if MsgBox('Do you want to delete your saved wallpapers in' + #13#10 + PicturesPath + '?',
                mbConfirmation, MB_YESNO) = IDYES then
        DelTree(PicturesPath, True, True, True);
    end;
  end;
end;
