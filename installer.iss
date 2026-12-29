; Inno Setup script for the WallArt per-user installer.
; The workflow passes the release tag version via /DAppVersion=..., for example:
;   ISCC.exe /DAppVersion=1.6.0 installer.iss
; Local builds can compile it with the default "dev" version below.

#ifndef AppVersion
  #define AppVersion "dev"
#endif

#define AppName "WallArt"
#define AppPublisher "WallArt"
#define AppExeName "WallArt.exe"

[Setup]
; Stable AppId so newer installers upgrade the same installation entry.
AppId={{B2E7F8A1-4C3D-4E5F-9A1B-2C3D4E5F6A7B}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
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
