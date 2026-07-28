#ifndef SourceRoot
  #error SourceRoot must point to the repository root.
#endif

#ifndef OutputDir
  #define OutputDir SourceRoot + "\artifacts\installer"
#endif

[Setup]
AppId={{A9DA8DF5-26E1-4BB0-91E8-2F3F452A78AC}
AppName=LCSC2AD
AppVersion=1.0.3
AppPublisher=LCSC2AD
DefaultDirName={autopf}\LCSC2AD
; Always show the directory page so the user can select any writable install path.
DisableDirPage=no
DefaultGroupName=LCSC2AD
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=LCSC2AD-Setup-1.0.3-win-x64
Compression=lzma2/max
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
UninstallDisplayIcon={app}\Lcsc2Ad.App.exe
CloseApplications=yes
RestartApplications=no
MinVersion=10.0.17763
SetupLogging=yes
UsedUserAreasWarning=no

[Files]
Source: "{#SourceRoot}\artifacts\publish\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\artifacts\publish\bridge\*"; DestDir: "{commonappdata}\LCSC2AD\bridge"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\artifacts\publish\bridge\*"; DestDir: "{localappdata}\LCSC2AD\bridge"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\artifacts\publish\ad-extension\*"; DestDir: "{commonappdata}\LCSC2AD\bridge\ad-extension"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\altium\LCSC2ADBridge\LCSC2ADBridge.PrjScr"; DestDir: "{commonappdata}\LCSC2AD\bridge"; Flags: ignoreversion
Source: "{#SourceRoot}\altium\LCSC2ADBridge\LCSC2ADBridge.pas"; DestDir: "{commonappdata}\LCSC2AD\bridge"; Flags: ignoreversion
Source: "{#SourceRoot}\altium\LCSC2ADBridge\LCSC2ADBridge.PrjScr"; DestDir: "{localappdata}\LCSC2AD\bridge"; Flags: ignoreversion
Source: "{#SourceRoot}\altium\LCSC2ADBridge\LCSC2ADBridge.pas"; DestDir: "{localappdata}\LCSC2AD\bridge"; Flags: ignoreversion
Source: "{#SourceRoot}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\CHANGELOG.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\docs\*"; DestDir: "{app}\docs"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\samples\local-import\*"; DestDir: "{app}\samples\local-import"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\artifacts\prerequisites\vc_redist.x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Icons]
Name: "{autoprograms}\LCSC2AD"; Filename: "{app}\Lcsc2Ad.App.exe"
Name: "{autodesktop}\LCSC2AD"; Filename: "{app}\Lcsc2Ad.App.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Run]
Filename: "{tmp}\vc_redist.x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing Microsoft Visual C++ runtime..."; Flags: waituntilterminated; Check: VCRedistNeedsInstall
Filename: "{commonappdata}\LCSC2AD\bridge\Lcsc2Ad.BridgeHost.exe"; Parameters: "install-extension --source ""{commonappdata}\LCSC2AD\bridge\ad-extension"""; StatusMsg: "Registering the Altium Designer extension..."; Flags: runhidden waituntilterminated
Filename: "{app}\Lcsc2Ad.App.exe"; Description: "Launch LCSC2AD"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{commonappdata}\LCSC2AD\bridge\Lcsc2Ad.BridgeHost.exe"; Parameters: "uninstall-extension"; Flags: runhidden waituntilterminated skipifdoesntexist; RunOnceId: "LCSC2ADExtensionUninstall"

[UninstallDelete]
Type: filesandordirs; Name: "{commonappdata}\LCSC2AD\bridge"
Type: filesandordirs; Name: "{localappdata}\LCSC2AD\bridge"

[Code]
function VCRedistNeedsInstall: Boolean;
var
  Installed: Cardinal;
begin
  Result := not (RegQueryDWordValue(
    HKLM64,
    'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64',
    'Installed',
    Installed) and (Installed = 1));
end;
