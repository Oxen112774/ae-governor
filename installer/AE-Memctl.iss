; AE 内存管家 · 安装器脚本（Inno Setup 6）
;
; 为什么同时保留免安装 zip 和安装器：
; - 会用的人下 zip，解压即用，零门槛
; - 不会用的人下 setup.exe，有开始菜单和桌面图标，找得到、卸得掉
;
; 这个脚本只做「把文件放到位 + 建快捷方式」，不写注册表、不装服务。
; 开机自启交给托盘自己的菜单项处理（那样才有回退记录）。
;
; **版本号不要写死在这里。** CI 在调用 ISCC 之前会用 /DAppVersion=... 传进来，
; 值取自 csproj 的 <Version>。写死的话，改版本漏了这里，
; 安装器和程序就会对不上版本——用户装完看到的版本号是错的。

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

#define AppName "AE 内存管家"
#define AppPublisher "Oxen112774"
#define AppURL "https://github.com/Oxen112774/ae-governor"
#define AppExeName "memctl-tray.exe"

[Setup]
AppId={{7C3E9A21-4B6D-4F58-9E12-8A5D3C6B1F04}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}
AppUpdatesURL={#AppURL}
DefaultDirName={autopf}\AE-Memctl
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=no
AllowNoIcons=yes
OutputBaseFilename=AE-Memctl-Setup-{#AppVersion}
OutputDir=release
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; 图标和卸载登记都要管理员，但安装到用户目录不需要。
PrivilegesRequiredOverridesAllowed=dialog commandline
UninstallDisplayIcon={app}\{#AppExeName}
; 卸载时问一句要不要删配置和日志
CloseApplications=yes
RestartApplications=no
SetupLogging=yes

[Languages]
Name: "chinese"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"
Name: "startup";   Description: "开机自动运行（推荐）"; GroupDescription: "附加任务:"; Flags: unchecked

[Files]
; 发布产物整个目录装进去。
;
; 路径是相对于**这个 .iss 文件所在目录**（installer\）的，不是相对于
; 当前工作目录。dist 在仓库根，所以要写 "..\dist\*"——
; 写成 "dist\*" 会去找 installer\dist\，编译期就报"找不到文件"。
Source: "..\dist\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; 许可证（仓库根目录那份）
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}";              Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"
Name: "{group}\使用说明";                   Filename: "{app}\使用说明.md"
Name: "{group}\卸载 {#AppName}";            Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}";          Filename: "{app}\{#AppExeName}"; Tasks: desktopicon
Name: "{userstartup}\{#AppName}";          Filename: "{app}\{#AppExeName}"; Tasks: startup

[Run]
Filename: "{app}\{#AppExeName}"; Description: "立即启动 {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 卸载时删掉配置和日志。但只删本程序自己建的，不碰别的东西。
Type: filesandordirs; Name: "{app}\var"

[Code]
{ 卸载时问一句：配置和日志要不要一起删 }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{app}\var');
    if DirExists(DataDir) then
      if MsgBox('配置、日志和崩溃记录都放在：' + #13#10 + DataDir + #13#10#13#10 +
                '要一起删掉吗？' + #13#10 +
                '（保留的话，下次启动还是用原来的设置）',
                mbConfirmation, MB_YESNO) = IDNO then
        DelTree(DataDir, True, True, True);
  end;
end;
