@echo off
setlocal EnableExtensions
cd /d "%~dp0"

echo ============================================================
echo  Server Dashboard - environment check
echo ============================================================

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
 "$ErrorActionPreference = 'SilentlyContinue';" ^
 "Write-Host ('OS           : ' + [System.Runtime.InteropServices.RuntimeInformation]::OSDescription);" ^
 "Write-Host ('Architecture : ' + [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture);" ^
 "$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator);" ^
 "Write-Host ('Administrator: ' + $admin);" ^
 "if (Test-Path '%~dp0ServerDashboard.exe') { Write-Host 'Executable   : OK' } else { Write-Host 'Executable   : MISSING' };" ^
 "if (Test-Path '%~dp0Config.cfg') { Write-Host 'Config.cfg   : OK' } else { Write-Host 'Config.cfg   : will be created on first start' };" ^
 "$smi = Get-Command nvidia-smi.exe; if ($smi) { Write-Host ('nvidia-smi   : ' + $smi.Source) } else { Write-Host 'nvidia-smi   : not installed (optional)' };" ^
 "$port = 5245; $cfg = Join-Path '%~dp0' 'Config.cfg';" ^
 "if (Test-Path $cfg) { try { $port = (Get-Content -Raw -Encoding UTF8 $cfg | ConvertFrom-Json).Port } catch {} };" ^
 "$listener = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue;" ^
 "if ($listener) { Write-Host ('Port ' + $port + '     : in use by PID ' + (@($listener)[0].OwningProcess)) } else { Write-Host ('Port ' + $port + '     : free') };"

echo ============================================================
exit /b 0
