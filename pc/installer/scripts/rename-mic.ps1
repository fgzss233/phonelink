# PhoneLink 安装器步骤：VB-Cable 采集端点改名 "PhoneLink Mic"（自守卫幂等）
# 用法：powershell -File rename-mic.ps1
# 只动采集端显示名（物理名保留可辨识），已改过名不再包一层。
param()
function Log($m) {
    Write-Output $m
    try { New-Item -Path (Join-Path $env:ProgramData 'PhoneLink') -ItemType Directory -Force -ErrorAction Stop | Out-Null; Add-Content -Path (Join-Path $env:ProgramData 'PhoneLink\install-log.txt') -Value ('[' + (Get-Date -Format 'HH:mm:ss') + '] rename: ' + $m) -ErrorAction SilentlyContinue } catch {}
}
$ErrorActionPreference = "SilentlyContinue"
$DriverDevice = "VB-Audio Virtual Cable"
# 端点真实 DeviceDesc 是 "CABLE Output"（采集侧；渲染侧是 CABLE In/CABLE Input，不在此处理）。
# 设备名 VBAudioVACWDM 的 FriendlyName 不出现在端点属性里，按设备名匹配不到端点。
$dev = Get-PnpDevice -Class MEDIA | Where-Object { $_.FriendlyName -eq $DriverDevice }
if (-not ($dev -and $dev.Status -eq "OK")) { Log "skip-no-cable"; exit 0 }

$capRoot = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture"
# 端点在设备装好后数秒才注册完成 → 轮询等待最长 ~15s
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
