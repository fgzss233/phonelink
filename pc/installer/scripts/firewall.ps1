# PhoneLink 安装器步骤：防火墙入站放行（自守卫幂等）
# 用法：powershell -File firewall.ps1 -AppDir "<{app}>"
# 按 exe 放行（端口可配置，规则不绑端口）；已存在同名规则则跳过。
param([string]$AppDir = "")
function Log($m) {
    Write-Output $m
    try { New-Item -Path (Join-Path \:ProgramData 'PhoneLink') -ItemType Directory -Force -ErrorAction Stop | Out-Null; Add-Content -Path (Join-Path $env:ProgramData 'PhoneLink\install-log.txt') -Value ('[' + (Get-Date -Format 'HH:mm:ss') + '] firewall: ' + $m) -ErrorAction SilentlyContinue } catch {}
}
$ErrorActionPreference = "SilentlyContinue"
$exe = Join-Path $AppDir "PhoneLink.exe"
if (-not (Test-Path $exe)) { Log "missing-exe"; exit 0 }

$existing = Get-NetFirewallRule -DisplayName "PhoneLink" -ErrorAction SilentlyContinue
if ($existing) { Log "skip-present"; exit 0 }

New-NetFirewallRule -DisplayName "PhoneLink" -Direction Inbound -Program $exe -Action Allow | Out-Null
$ok = Get-NetFirewallRule -DisplayName "PhoneLink" -ErrorAction SilentlyContinue
if ($ok) { Log "added" } else {
    # Get-NetFirewallRule 个别精简系统缺失 → 退回 netsh
    & netsh advfirewall firewall delete rule name="PhoneLink" 2>&1 | Out-Null
    & netsh advfirewall firewall add rule name="PhoneLink" dir=in action=allow program="$exe" | Out-Null
    Log "added-netsh"
}
exit 0

