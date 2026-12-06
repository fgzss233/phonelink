# PhoneLink 安装器步骤：UnityCapture 虚拟摄像头滤镜注册（自守卫幂等）
# 用法：powershell -File filter-register.ps1 -AppDir "<{app}>"
# 跳过条件：CLSID 已注册 **且注册路径仍指向存在的文件**
#（残留死路径会让新进程激活滤镜直接失败，重启后虚拟摄像头消失）。
param([string]$AppDir = "")
function Log($m) {
    Write-Output $m
    try { New-Item -Path (Join-Path \:ProgramData 'PhoneLink') -ItemType Directory -Force -ErrorAction Stop | Out-Null; Add-Content -Path (Join-Path $env:ProgramData 'PhoneLink\install-log.txt') -Value ('[' + (Get-Date -Format 'HH:mm:ss') + '] filter: ' + $m) -ErrorAction SilentlyContinue } catch {}
}
$ErrorActionPreference = "SilentlyContinue"
$filter = Join-Path $AppDir "vcam\UnityCaptureFilter64.dll"
if (-not (Test-Path $filter)) { Log "missing-dll"; exit 0 }

$clsid = "Registry::HKEY_CLASSES_ROOT\CLSID\{5C2CD55C-92AD-4999-8666-912BD3E70010}"
$registeredDll = ""
if (Test-Path $clsid) {
    $registeredDll = (Get-ItemProperty -Path "$clsid\InprocServer32" -ErrorAction SilentlyContinue)."(default)"
}
if ($registeredDll -and (Test-Path $registeredDll)) { Log ("skip-present " + $registeredDll); exit 0 }

$p = Start-Process regsvr32 -ArgumentList "/s", "`"$filter`"" -PassThru -Wait
if ($p.ExitCode -eq 0) { Log "registered" } else { Log ("regsvr32-exit-" + $p.ExitCode) }
exit 0

