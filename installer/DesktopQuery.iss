#define MyAppName "DesktopQuery"
#define MyAppVersion "1.40.14"
#define MyAppPublisher "DesktopQuery"
#define MyAppExeName "DesktopQuery.exe"
#define MyReleaseDir "..\release\" + MyAppVersion + "\win-x64"

[Setup]
AppId={{A8E4C7D2-3F19-4B5A-9C6E-2D8F41B7E903}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
UsePreviousAppDir=yes
UsePreviousTasks=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=DesktopQuery-Setup-{#MyAppVersion}
SetupIconFile=..\Assets\DesktopSearch.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no
AllowNoIcons=yes

[Languages]
Name: "default"; MessagesFile: "compiler:Default.isl"

[Messages]
SetupWindowTitle=安装 / 更新 - %1
WelcomeLabel1=欢迎使用 [name] 安装向导
WelcomeLabel2=即将在您的电脑上安装或更新 [name/ver]。%n%n覆盖更新时会自动保留您已有的收藏夹、个性化设置、运行记录与全盘搜索索引，不会重置任何个人数据。%n%n点击「下一步」继续。
ButtonNext=下一步(&N) >
ButtonBack=< 上一步(&B)
ButtonCancel=取消
ButtonInstall=立即安装(&I)
ButtonFinish=完成(&F)
ButtonBrowse=浏览(&R)...
WizardSelectDir=选择安装位置
SelectDirDesc=您希望将 [name] 安装到哪里？
SelectDirLabel3=安装程序将把 [name] 安装到以下文件夹（覆盖更新会自动沿用原目录）。
SelectDirBrowseLabel=如需继续请点击「下一步」；如需更换目录请点击「浏览」。
DiskSpaceGBLabel=至少需要 [gb] GB 的可用磁盘空间。
DiskSpaceMBLabel=至少需要 [mb] MB 的可用磁盘空间。
WizardSelectTasks=选择附加任务
SelectTasksDesc=您希望执行哪些附加任务？
SelectTasksLabel2=请选择安装 [name] 时需要执行的附加任务（覆盖更新会自动保留您之前的勾选）：
WizardReady=准备安装
ReadyLabel1=安装程序已准备好将 [name] 安装到您的电脑中。
ReadyLabel2a=点击「立即安装」开始安装；如需修改设置请点击「上一步」。
WizardInstalling=正在安装
InstallingLabel=正在安装 [name]，请稍候...
FinishedHeadingLabel=[name] 安装完成
FinishedLabelNoIcons=安装程序已成功将 [name] 安装到您的电脑中。
FinishedLabel=安装程序已成功将 [name] 安装到您的电脑中。您可以通过桌面或开始菜单快捷方式启动。
ClickFinish=点击「完成」退出安装向导。
ExitSetupTitle=退出安装
ExitSetupMessage=安装尚未完成。如果现在退出，程序将不会被安装。%n%n确定要退出安装向导吗？

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："
Name: "startup"; Description: "开机自动启动 DesktopQuery"; GroupDescription: "启动选项："; Flags: unchecked

[Files]
Source: "{#MyReleaseDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  InstalledExe: String;
begin
  Result := '';
  // 先通过 --exit 触发正在运行的旧版本优雅退出，确保 SQLite 索引库与配置安全落盘后再覆盖程序文件
  InstalledExe := ExpandConstant('{app}\{#MyAppExeName}');
  if FileExists(InstalledExe) then
  begin
    Exec(InstalledExe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(600);
  end;
  Exec('taskkill.exe', '/F /IM DesktopQuery.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(200);
end;
