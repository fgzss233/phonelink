; =====================================================================
; PhoneLink 安装包脚本（Inno Setup 6.7+）
; 向导式安装：欢迎 → 安装路径 → 组件 → 安装 → 完成（无协议页，许可原文随包分发）
; 随包组件：UnityCapture 虚拟摄像头（注册表注册）+ Virtual Display Driver 虚拟屏驱动
; VB-Cable 虚拟声卡（许可合规路线）：官方 VBCABLE_Setup_x64.exe 原封捆绑
;（其 EULA 允许 AS IS 转分发、禁止整合进他方安装流程），安装器不静默直装；
; 首次启动 PhoneLink 时检测缺失并引导用户在官方窗口亲自安装（install-cable.ps1）
; VDD 驱动安装走 nefconc（devcon 兼容 install 语义，官方 VDD 生态 pinned v1.17.40，
; zip/exe 双 SHA-256 与官方 VirtualDriverControl 声明一致）
; 全部安装步骤为自守卫幂等脚本（已装即跳过）且静默运行（runhidden），
; 失败才弹消息框指路；可重复安装/升级覆盖。
; 构建命令：ISCC.exe PhoneLink.iss（本机 ISCC 在
;   %LocalAppData%\Programs\Inno Setup 6\ISCC.exe）
; =====================================================================

#define AppName "PhoneLink"
#define AppVersion "1.0"
#define AppPublisher "PhoneLink"
#define AppExeName "PhoneLink.exe"
; 主程序子目录：exe 与全部运行时 DLL 同目录（.NET 加载器约定），安装根目录只留分类文件夹
#define AppSubDir "app"
#define AppExePath "{app}\" + AppSubDir + "\" + AppExeName

[Setup]
AppId={{B7E3F2A1-5C48-4E6D-9A2B-1F0D8C6E4A75}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
; 自定义安装路径页保持可用（Inno 默认开启：DisableDirPage 默认 no）
OutputDir=output
OutputBaseFilename=PhoneLink-Setup-x64-{#AppVersion}
SetupIconFile=..\design\icons\appicon-new.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=classic
PrivilegesRequired=admin
; 64 位安装模式：{sys}=System32、{autopf}=64 位 Program Files；
; 缺省 32 位进程会拉起 32 位 PowerShell→pnputil/SwDevice.dll 在 SysWOW64 不存在→驱动步骤全空转
ArchitecturesInstallIn64BitMode=x64
; 不设许可协议页：许可原文随安装目录 THIRD-PARTY-LICENSES.txt 分发（开源惯例）
UninstallDisplayIcon={#AppExePath}
; 卸载不删用户数据（%AppData%\PhoneLink\config.json 与日志保留）

[Languages]
Name: "chinese"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "firewall"; Description: "添加防火墙放行规则（手机连接必需）"; \
    GroupDescription: "网络："; Flags: checkedonce
; 虚拟声卡 VB-Cable 不在本页：随包捆绑（tools\vbcable 官方安装器原封），
; 首次启动 PhoneLink 时检测缺失并引导用户在官方窗口安装
Name: "vcam"; Description: "安装虚拟摄像头驱动（把手机摄像头提供给电脑使用）"; \
    GroupDescription: "驱动与组件："; Flags: checkedonce
Name: "vdd"; Description: "安装虚拟屏驱动（副屏功能必需）"; \
    GroupDescription: "驱动与组件："; Flags: checkedonce
Name: "desktopicon"; Description: "创建桌面快捷方式"; \
    GroupDescription: "其他："; Flags: checkedonce

[Files]
; 主程序子目录：exe + 全部运行时 DLL + zh-Hans 资源 + UnityCapture 插件（.NET 加载器要求同目录）
Source: "build\app\*"; DestDir: "{app}\{#AppSubDir}"; Flags: recursesubdirs ignoreversion createallsubdirs
; 文档
Source: "build\docs\*"; DestDir: "{app}\docs"; Flags: ignoreversion
; 工具与驱动文件（scrcpy/adb/VB-Cable 官方安装器/VDD 四件套/nefcon）
Source: "build\tools\*"; DestDir: "{app}\tools"; Flags: recursesubdirs ignoreversion createallsubdirs
; VB-Cable 首启引导辅助脚本（随包常驻，App 提权调用；与 scripts\* 的安装期临时脚本不同）
Source: "scripts\install-cable.ps1"; DestDir: "{app}\tools\vbcable"; Flags: ignoreversion
; 虚拟摄像头滤镜
Source: "build\vcam\*"; DestDir: "{app}\vcam"; Flags: ignoreversion
; 安装步骤脚本（dev-* 排除：内部排障辅助不进安装包；vbcable-install.ps1 排除：
; 静默直装路线违反 VB-Cable EULA「禁止整合进他方安装流程」条款）
Source: "scripts\*"; DestDir: "{tmp}\scripts"; Excludes: "dev-*.ps1,vbcable-install.ps1"; Flags: deleteafterinstall ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{#AppExePath}"
Name: "{autodesktop}\{#AppName}"; Filename: "{#AppExePath}"; Tasks: desktopicon

; 默认不注册开机自启；--minimized 命令行参数用于手动配置自启/快捷方式的托盘启动。

[Run]
; ① UnityCapture 滤镜注册（纯注册表操作，静默幂等；已注册且路径有效则跳过；
;    Task 可去勾——去勾后摄像头功能不可用，可重跑安装器补注册）
;    VB-Cable 不在此安装：EULA 禁止整合进他方安装流程，官方 exe 原封捆绑于
;    {app}\tools\vbcable，由 PhoneLink 首启检测缺失后引导用户亲自安装
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{tmp}\scripts\filter-register.ps1"" -AppDir ""{app}"""; \
    Tasks: vcam; Flags: runhidden waituntilterminated
; ② 采集端点改名 PhoneLink Mic（纯注册表操作，静默幂等；VB-Cable 未装则自动跳过，
;    首启引导装完驱动后由 install-cable.ps1 完成同样的改名）
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{tmp}\scripts\rename-mic.ps1"""; \
    Flags: runhidden waituntilterminated
; ③ VDD 虚拟屏驱动：静默（runhidden + -Unattended；Task 可去勾；幂等，已装则跳过）
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{tmp}\scripts\vdd-install.ps1"" -DriverDir ""{app}\tools\vdd"" -NefconExe ""{app}\tools\nefcon\nefconc.exe"" -Unattended"; \
    Tasks: vdd; Flags: runhidden waituntilterminated
; ④ 防火墙放行（纯规则操作，静默幂等；Task 可去勾）
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{tmp}\scripts\firewall.ps1"" -AppDir ""{app}\{#AppSubDir}"""; \
    Tasks: firewall; Flags: runhidden waituntilterminated
; ⑤ 完成页启动
Filename: "{#AppExePath}"; \
    Description: "运行 {#AppName}"; \
    Flags: nowait postinstall skipifsilent

[UninstallRun]
; 摘除残留 adb 守护进程（卸载期握着 tools\adb 文件会让目录删不掉）
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM adb.exe"; Flags: runhidden; RunOnceId: "KillAdb"
; 仅当滤镜注册路径指向本安装目录才反注册（不误伤其他位置/升级残留）
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{tmp}\scripts\filter-unregister.ps1"" -AppDir ""{app}"""; \
    Flags: runhidden waituntilterminated; RunOnceId: "UnregFilter"
; 摘除防火墙规则
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""PhoneLink"""; \
    Flags: runhidden; RunOnceId: "DelFirewall"

[UninstallDelete]
; 驱动（VB-Cable/VDD）默认保留，不随卸载删除
