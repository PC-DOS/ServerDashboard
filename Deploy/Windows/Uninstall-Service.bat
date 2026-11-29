@echo off
setlocal EnableExtensions
cd /d "%~dp0"
set "SERVICE_NAME=ServerDashboard"

echo ============================================================
echo  Server Dashboard - uninstall Windows service
echo ============================================================

powershell -NoProfile -ExecutionPolicy Bypass -Command "if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { exit 1 }" >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Administrator privileges are required.
    exit /b 1
)

sc.exe query "%SERVICE_NAME%" >nul 2>&1
if errorlevel 1 (
    echo [INFO] Service "%SERVICE_NAME%" is not installed.
    exit /b 0
)

echo [INFO] Stopping service...
sc.exe stop "%SERVICE_NAME%" >nul 2>&1
%SystemRoot%\System32\ping.exe -n 3 127.0.0.1 >nul

echo [INFO] Deleting service...
sc.exe delete "%SERVICE_NAME%"
if errorlevel 1 (
    echo [ERROR] Failed to delete the service.
    exit /b 1
)

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
 "Get-NetFirewallRule -DisplayName 'Server Dashboard*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue" >nul 2>&1

echo [INFO] Service removed. The Data directory and configuration were kept.
exit /b 0
