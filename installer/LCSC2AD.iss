#ifndef SourceRoot
  #error SourceRoot must point to the repository root.
#endif

#ifndef OutputDir
  #define OutputDir SourceRoot + "\artifacts\installer"
#endif

[Setup]
AppId={{A9DA8DF5-26E1-4BB0-91E8-2F3F452A78AC}
AppName=CRDITO
AppVersion=1.0.15
AppPublisher=AROLLCHEN
DefaultDirName={autopf}\CRDITO
; Always show the directory page so the user can select any writable install path.
DisableDirPage=no
DefaultGroupName=CRDITO
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=CRDITO-Setup-1.0.15-win-x64
Compression=lzma2/max
LZMADictionarySize=65536
LZMANumFastBytes=64
SolidCompression=yes
DisableReadyPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
WizardSizePercent=108,108
WizardImageFile={#SourceRoot}\artifacts\publish\studio-cover.bmp
WizardSmallImageFile={#SourceRoot}\artifacts\publish\studio-mark.bmp
SetupIconFile={#SourceRoot}\artifacts\publish\Crdito.ico
DisableWelcomePage=no
UninstallDisplayIcon={app}\Lcsc2Ad.App.exe
CloseApplications=yes
RestartApplications=no
MinVersion=10.0.17763
SetupLogging=yes
UsedUserAreasWarning=no

[LangOptions]
DialogFontName=Microsoft YaHei UI
DialogFontSize=9
WelcomeFontName=Microsoft YaHei UI

[Messages]
SetupAppTitle=安装 CRDITO
SetupWindowTitle=%1  ·  安装
ExitSetupTitle=退出安装
ExitSetupMessage=安装尚未完成。确定退出吗？
ButtonBack=上一步(&B)
ButtonNext=下一步(&N)
ButtonInstall=安装(&I)
ButtonCancel=取消
ButtonFinish=完成(&F)
ButtonBrowse=浏览(&B)…
ButtonWizardBrowse=浏览(&R)…
ButtonNewFolder=新建文件夹(&M)
ButtonOK=确定
ButtonYes=是(&Y)
ButtonNo=否(&N)
WizardSelectDir=安装位置
SelectDirDesc=选择 CRDITO 在这台电脑上的安装位置
SelectDirLabel3=安装目录
SelectDirBrowseLabel=可以直接编辑路径，或点击“浏览”选择其他文件夹。
DiskSpaceGBLabel=至少需要 [gb] GB 可用空间。
DiskSpaceMBLabel=至少需要 [mb] MB 可用空间。
WizardSelectTasks=快捷方式
SelectTasksDesc=选择启动 CRDITO 的方式
SelectTasksLabel2=开始菜单会自动添加 CRDITO。你还可以选择在桌面创建快捷方式。
WizardInstalling=正在安装
InstallingLabel=正在配置 CRDITO 及其运行环境，请稍候。
FinishedHeadingLabel=安装完成
FinishedLabel=CRDITO 已可以使用。
ClickFinish=点击“完成”退出安装程序。

[Files]
Source: "{#SourceRoot}\artifacts\publish\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#include SourceRoot + "\artifacts\publish\bridge-files.iss"
Source: "{#SourceRoot}\artifacts\publish\ad-extension\*"; DestDir: "{commonappdata}\LCSC2AD\bridge\ad-extension"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\altium\LCSC2ADBridge\LCSC2ADBridge.PrjScr"; DestDir: "{commonappdata}\LCSC2AD\bridge"; Flags: ignoreversion
Source: "{#SourceRoot}\altium\LCSC2ADBridge\LCSC2ADBridge.pas"; DestDir: "{commonappdata}\LCSC2AD\bridge"; Flags: ignoreversion
Source: "{#SourceRoot}\altium\LCSC2ADBridge\LCSC2ADBridge.PrjScr"; DestDir: "{localappdata}\LCSC2AD\bridge"; Flags: ignoreversion
Source: "{#SourceRoot}\altium\LCSC2ADBridge\LCSC2ADBridge.pas"; DestDir: "{localappdata}\LCSC2AD\bridge"; Flags: ignoreversion
Source: "{#SourceRoot}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\CHANGELOG.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\docs\*"; DestDir: "{app}\docs"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\vendor\packages\LICENSE-OriginalCircuit.Altium.txt"; DestDir: "{app}\docs\licenses"; DestName: "Apache-2.0-OriginalCircuit.Altium.txt"; Flags: ignoreversion
Source: "{#SourceRoot}\external\npnp\LICENSE-APACHE"; DestDir: "{app}\docs\licenses"; DestName: "Apache-2.0-NPNP.txt"; Flags: ignoreversion
Source: "{#SourceRoot}\samples\local-import\*"; DestDir: "{app}\samples\local-import"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceRoot}\artifacts\prerequisites\vc_redist.x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall nocompression solidbreak; Check: VCRedistNeedsInstall

[Icons]
Name: "{autoprograms}\CRDITO"; Filename: "{app}\Lcsc2Ad.App.exe"
Name: "{autodesktop}\CRDITO"; Filename: "{app}\Lcsc2Ad.App.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式"; Flags: unchecked

[Run]
Filename: "{tmp}\vc_redist.x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing Microsoft Visual C++ runtime..."; Flags: waituntilterminated; Check: VCRedistNeedsInstall
Filename: "{commonappdata}\LCSC2AD\bridge\Lcsc2Ad.BridgeHost.exe"; Parameters: "install-extension --source ""{commonappdata}\LCSC2AD\bridge\ad-extension"""; StatusMsg: "Registering the Altium Designer extension..."; Flags: runhidden waituntilterminated
Filename: "{app}\Lcsc2Ad.App.exe"; Description: "启动 CRDITO"; Flags: nowait postinstall skipifsilent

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

procedure InitializeWizard;
begin
  WizardForm.WelcomeLabel1.Font.Name := 'Segoe UI Semibold';
  WizardForm.WelcomeLabel1.Font.Color := $00492E15;
  WizardForm.WelcomeLabel1.Font.Size := 22;
  WizardForm.WelcomeLabel1.Caption := 'CRDITO';
  WizardForm.WelcomeLabel1.Height := ScaleY(42);
  WizardForm.WelcomeLabel2.Font.Name := 'Microsoft YaHei UI';
  WizardForm.WelcomeLabel2.Font.Color := $006C503B;
  WizardForm.WelcomeLabel2.Font.Size := 10;
  WizardForm.WelcomeLabel2.Top := WizardForm.WelcomeLabel1.Top + ScaleY(48);
  WizardForm.WelcomeLabel2.Caption := '电子元件工作台' + #13#10#13#10 +
    '搜索器件，预览原理图、封装与 3D 模型。' + #13#10 +
    '支持 Altium Designer 和 OrCAD Capture。' + #13#10#13#10 +
    '已包含运行环境。下一步可选择安装位置。';
  WizardForm.PageNameLabel.Font.Color := $00492E15;
  WizardForm.SelectDirBitmapImage.Visible := False;
  WizardForm.SelectDirLabel.Left := WizardForm.DirEdit.Left;
  WizardForm.SelectDirLabel.Font.Style := [fsBold];
  WizardForm.FinishedHeadingLabel.Font.Color := $00492E15;
  WizardForm.FinishedLabel.Caption := '安装完成。如果 Altium Designer 正在运行，请重启 AD 以加载放置扩展。';
end;
