# PhoneLink 安装器步骤：VDD 虚拟屏驱动安装（自守卫幂等，可见运行）
# 用法：powershell -File vdd-install.ps1 -DriverDir "<{app}>\tools\vdd" -NefconExe "<{app}>\tools\nefcon\nefconc.exe" [-Unattended]
# 路线：nefconc install（devcon 兼容语义）一条命令同时创建设备+阶段驱动+绑定，
# 即官方 VDD 生态（VirtualDriverControl）自用的 pinned nefcon v1.17.40 方案。
# 驱动四件套（MttVDD.dll/.inf/.cat + vdd_settings.xml）来自官方 Signed-Driver-v24.12.24-x64.zip
# （SignPath 签名 Valid，MIT 许可，按原始文件捆绑）。⚠ 版本钉死 11.30.4.434（24.12.24 线）：
# 26.12.x（2.0 世代/IddCx 1.11）在 Win10 19045（IddCx 1.5）上适配器不创建监视器。
# 勿升级驱动版本，除非确认目标系统全部为 Win11 IddCx 1.10+。
# 窗口语义：安装器以 runhidden + -Unattended 调用=完全静默（成功零打扰；
#           失败弹消息框指路，60s 自动消失）。手动运行不带 -Unattended=窗口可见，
#           失败停住按回车（排障用）。日志双写 %ProgramData%\PhoneLink\install-log.txt。
param([string]$DriverDir = "", [string]$NefconExe = "", [switch]$Unattended)

function Log($m) {
    Write-Output $m
    try { New-Item -Path (Join-Path $env:ProgramData 'PhoneLink') -ItemType Directory -Force -ErrorAction Stop | Out-Null; Add-Content -Path (Join-Path $env:ProgramData 'PhoneLink\install-log.txt') -Value ('[' + (Get-Date -Format 'HH:mm:ss') + '] vdd: ' + $m) -ErrorAction SilentlyContinue } catch {}
}
# $Ok=true 正常退出（零打扰）；false=失败——静默模式弹消息框指路（60s 自动消失，
# 不挂死 /VERYSILENT 部署），手动可见模式停住按回车便于截图排障
function Finish([bool]$Ok) {
    if ($Ok) { exit 0 }
    if ($Unattended) {
        try {
            $sh = New-Object -ComObject WScript.Shell
            $sh.Popup("VDD 虚拟屏驱动未能自动安装。`n`n副屏 / 拓展屏功能将不可用，其余功能不受影响。`n`n重新运行安装程序可自动重试；技术日志：`n%ProgramData%\PhoneLink\install-log.txt", 60, "PhoneLink 安装提示", 48) | Out-Null
        } catch {}
        exit 0
    }
    Write-Output ""
    Write-Output "⚠ 本步骤未完全成功，请截图本窗口反馈。按回车键继续安装…"
    Read-Host | Out-Null
    exit 0
}
$ErrorActionPreference = "SilentlyContinue"
try { New-Item -Path (Join-Path $env:ProgramData 'PhoneLink') -ItemType Directory -Force | Out-Null; Add-Content -Path (Join-Path $env:ProgramData 'PhoneLink\install-log.txt') -Value ('[' + (Get-Date -Format 'HH:mm:ss') + '] vdd: script-started') -ErrorAction SilentlyContinue } catch {}

$inf = Join-Path $DriverDir "MttVDD.inf"
$nefconc = $NefconExe
if (-not $nefconc) { $nefconc = Join-Path $DriverDir "..\nefcon\nefconc.exe" }
if (-not (Test-Path $inf)) { Log "missing-inf"; Finish $false }
if (-not (Test-Path $nefconc)) { Log "missing-nefconc"; Finish $false }

# ① VDDPATH：官方 app 同款注册值，驱动运行时从该目录读 vdd_settings.xml。
#    放在幂等跳过之前——重装/换目录也能把路径修正；-ErrorAction Stop 防
#    SilentlyContinue 吞掉写值失败（键建了值没落上的情形）。
try {
    New-Item -Path "HKLM:\SOFTWARE\MikeTheTech\VirtualDisplayDriver" -Force | Out-Null
    Set-ItemProperty -Path "HKLM:\SOFTWARE\MikeTheTech\VirtualDisplayDriver" -Name "VDDPATH" -Value $DriverDir -Force -ErrorAction Stop
    $chk = (Get-ItemProperty "HKLM:\SOFTWARE\MikeTheTech\VirtualDisplayDriver" -ErrorAction SilentlyContinue).VDDPATH
    if ($chk -eq $DriverDir) { Log "vddpath-set-ok" } else { Log ("vddpath-verify-mismatch (" + $chk + ")") }
} catch { Log ("vddpath-set-failed " + $_.Exception.Message) }

# ② 幂等：设备已在场且正常 → 跳过（在场但异常则继续，让 nefcon 修）
$existing = Get-PnpDevice -PresentOnly | Where-Object { $_.FriendlyName -eq "Virtual Display Driver" }
if ($existing -and $existing.Status -eq "OK") { Log ("skip-present status=" + $existing.Status); Finish $true }

# ③ nefconc install：硬件 ID 用 INF [Standard.NTamd64] 声明的 Root\MttVDD（与官方 app 相同）
& $nefconc install "$inf" "Root\MttVDD" --no-duplicates --remove-duplicates 2>&1 | ForEach-Object { Log $_ }
$rc = $LASTEXITCODE
Log ("nefconc-exit-" + $rc)
if ($rc -eq 3010) { Log "reboot-required" }
elseif ($rc -ne 0) { Log "install-failed"; Finish $false }

# ④ 等设备启动（最长 ~12s）
$deadline = (Get-Date).AddSeconds(12)
$dev = $null
do {
    $dev = Get-PnpDevice -PresentOnly | Where-Object { $_.FriendlyName -eq "Virtual Display Driver" -and $_.Status -eq "OK" }
    if ($dev) { break }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if ($dev) { Log ("installed status=" + $dev.Status + " instance=" + $dev.InstanceId); Finish $true }
else { Log "installed-no-device"; Finish $false }
