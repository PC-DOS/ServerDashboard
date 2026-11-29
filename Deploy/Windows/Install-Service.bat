@echo off
setlocal EnableExtensions
cd /d "%~dp0"
set "SERVICE_NAME=ServerDashboard"
set "EXE_PATH=%~dp0ServerDashboard.exe"

echo ============================================================
echo  Server Dashboard - install Windows service
echo ============================================================

powershell -NoProfile -ExecutionPolicy Bypass -Command "if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { exit 1 }" >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Administrator privileges are required to install a service.
    echo         Right-click this file and choose "Run as administrator".
    exit /b 1
)

if not exist "%EXE_PATH%" (
    echo [ERROR] ServerDashboard.exe was not found.
    exit /b 1
)

sc.exe query "%SERVICE_NAME%" >nul 2>&1
if not errorlevel 1 (
    echo [INFO] Service already exists. Updating its configuration...
    sc.exe stop "%SERVICE_NAME%" >nul 2>&1
    %SystemRoot%\System32\ping.exe -n 3 127.0.0.1 >nul
    sc.exe config "%SERVICE_NAME%" binPath= "\"%EXE_PATH%\"" start= auto DisplayName= "Server Dashboard" >nul
    if errorlevel 1 goto :error
) else (
    echo [INFO] Creating service...
    sc.exe create "%SERVICE_NAME%" binPath= "\"%EXE_PATH%\"" start= auto DisplayName= "Server Dashboard"
    if errorlevel 1 goto :error
)

sc.exe description "%SERVICE_NAME%" "Server monitoring and maintenance web dashboard" >nul
sc.exe failure "%SERVICE_NAME%" reset= 86400 actions= restart/5000/restart/10000/restart/30000 >nul

echo [INFO] Adding inbound firewall rule (if needed)...
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
 "$ErrorActionPreference = 'SilentlyContinue';" ^
 "$port = 5245; $cfg = Join-Path '%~dp0' 'Config.cfg';" ^
 "if (Test-Path $cfg) { try { $port = (Get-Content -Raw -Encoding UTF8 $cfg | ConvertFrom-Json).Port } catch {} };" ^
 "$ruleName = 'Server Dashboard (TCP ' + $port + ')';" ^
 "$rule = Get-NetFirewallRule -DisplayName $ruleName;" ^
 "if (-not $rule) { New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Action Allow -Protocol TCP -LocalPort $port -Profile Any | Out-Null; Write-Host ('[INFO] Firewall rule created for TCP ' + $port) } else { Write-Host ('[INFO] Firewall rule already exists for TCP ' + $port) }"

echo [INFO] Starting service...
sc.exe start "%SERVICE_NAME%"
%SystemRoot%\System32\ping.exe -n 4 127.0.0.1 >nul
sc.exe query "%SERVICE_NAME%"

echo.
echo [INFO] Service installed.
echo [INFO] Logs and history: %~dp0Data
echo [INFO] Uninstall with Uninstall-Service.bat
exit /b 0

:error
echo [ERROR] Failed to install or configure the Windows service.
exit /b 1
