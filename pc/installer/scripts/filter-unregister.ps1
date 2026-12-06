# PhoneLink 卸载器步骤：仅当滤镜注册路径指向本安装目录时反注册（不误伤其他安装位置）
# 用法：powershell -File filter-unregister.ps1 -AppDir "<{app}>"
param([string]$AppDir = "")
function Log($m) {
    Write-Output $m
    try { New-Item -Path (Join-Path \:ProgramData 'PhoneLink') -ItemType Directory -Force -ErrorAction Stop | Out-Null; Add-Content -Path (Join-Path $env:ProgramData 'PhoneLink\install-log.txt') -Value ('[' + (Get-Date -Format 'HH:mm:ss') + '] unreg: ' + $m) -ErrorAction SilentlyContinue } catch {}
}
$ErrorActionPreference = "SilentlyContinue"
$clsid = "Registry::HKEY_CLASSES_ROOT\CLSID\{5C2CD55C-92AD-4999-8666-912BD3E70010}"
$registeredDll = (Get-ItemProperty -Path "$clsid\InprocServer32" -ErrorAction SilentlyContinue)."(default)"
if (-not $registeredDll) { exit 0 }
if (-not $registeredDll.StartsWith($AppDir, [System.StringComparison]::OrdinalIgnoreCase)) { Log "belongs-elsewhere"; exit 0 }
$p = Start-Process regsvr32 -ArgumentList "/u", "/s", "`"$registeredDll`"" -PassThru -Wait
Log ("unregistered-exit-" + $p.ExitCode)
exit 0

