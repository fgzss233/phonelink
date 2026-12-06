# PhoneLink 首启引导步骤：VB-Cable 官方安装器拉起 + 采集端点改名（需管理员）
# 用法：App 以 runas 提权调用（一次 UAC），本脚本可见窗口=官方 Setup、脚本自身隐藏。
# 许可合规路线：不整合/不解包——官方 VBCABLE_Setup_x64.exe 原封捆绑（EULA 允许 AS IS
# 转分发），安装动作由用户在官方窗口亲自点击（EULA 用户亲自接受），
# 本脚本只负责拉起/等待/装后端点改名，不碰驱动文件。
# 退出码：0=成功（含已装幂等） / 2=官方窗口关闭但设备未到场 / 3=官方 exe 缺失。
param()
function Log($m) {
    Write-Output $m
    try { New-Item -Path (Join-Path $env:ProgramData 'PhoneLink') -ItemType Directory -Force -ErrorAction Stop | Out-Null; Add-Content -Path (Join-Path $env:ProgramData 'PhoneLink\install-log.txt') -Value ('[' + (Get-Date -Format 'HH:mm:ss') + '] cable: ' + $m) -ErrorAction SilentlyContinue } catch {}
}
$ErrorActionPreference = "SilentlyContinue"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$setup = Join-Path $dir "VBCABLE_Setup_x64.exe"
Log "script-started"

# ① 幂等：设备已在场且健康 → 跳过官方安装器，直接走改名（重装/升级路径）
$dev = Get-PnpDevice -PresentOnly -Class MEDIA | Where-Object { $_.FriendlyName -eq "VB-Audio Virtual Cable" }
if (-not ($dev -and $dev.Status -eq "OK")) {
    # ② 拉起官方安装器（父进程已提权 → 官方窗口不二次弹 UAC），等待用户操作完成
    if (-not (Test-Path $setup)) { Log "missing-setup-exe"; exit 3 }
    Log "launch-official-setup"
    Start-Process -FilePath $setup -Wait | Out-Null
    # ③ 等设备到场（官方装完后端点/设备注册需数秒）
    $deadline = (Get-Date).AddSeconds(30)
    do {
        $dev = Get-PnpDevice -PresentOnly -Class MEDIA | Where-Object { $_.FriendlyName -eq "VB-Audio Virtual Cable" -and $_.Status -eq "OK" }
        if ($dev) { break }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)
    if (-not $dev) { Log "device-not-present-after-setup"; exit 2 }
}
Log "device-present"

# ④ 采集端点改名 "PhoneLink Mic"（逻辑与安装器 rename-mic.ps1 同源；只动采集端显示名）
$capRoot = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture"
# 端点在设备装好后数秒才注册完成（rename-mic 同款轮询等待最长 ~15s）
$deadline = (Get-Date).AddSeconds(15)
$renamed = 0
do {
    $renamed = 0
    Get-ChildItem $capRoot -ErrorAction SilentlyContinue | ForEach-Object {
        $props = Join-Path $_.PSPath "Properties"
        try {
            $name = (Get-ItemProperty -Path $props -ErrorAction SilentlyContinue)."{a45c254e-df1c-4efd-8020-67d146a850e0},2"
            if ($name -like "CABLE Output*" -and $name -notlike "PhoneLink Mic*") {
                New-ItemProperty -Path $props -Name "{a45c254e-df1c-4efd-8020-67d146a850e0},2" `
                    -Value "PhoneLink Mic ($name)" -PropertyType String -Force | Out-Null
                $renamed++
            }
        } catch {}
    }
    if ($renamed -eq 0 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 1000 }
} while ($renamed -eq 0 -and (Get-Date) -lt $deadline)
Log ("done-renamed-" + $renamed)
exit 0
