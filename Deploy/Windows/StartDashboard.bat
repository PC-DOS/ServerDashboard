@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title Server Dashboard

if /I "%~1"=="--install-deps" goto :install_deps
if /I "%~1"=="--check" goto :check

if not exist "%~dp0ServerDashboard.exe" (
    echo [ERROR] ServerDashboard.exe was not found in this directory.
    echo         Please extract the release package completely.
    exit /b 1
)

echo [INFO] Server Dashboard is starting...
echo [INFO] Web UI will be available at http://localhost:5245/ by default.
echo [INFO] This is a self-contained build; no .NET runtime is required.

if not exist "%~dp0Config.cfg" (
    echo [WARN] Config.cfg was not found. A default configuration will be created.
)

powershell -NoProfile -ExecutionPolicy Bypass -Command "if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { exit 1 }" >nul 2>&1
if errorlevel 1 (
    echo [WARN] Not running as Administrator. Monitoring is available, but some privileged operations may fail.
)

where nvidia-smi >nul 2>&1
if errorlevel 1 (
    echo [INFO] nvidia-smi was not found. NVIDIA GPU metrics will be unavailable.
) else (
    echo [INFO] nvidia-smi detected. NVIDIA GPU metrics are enabled.
)

"%~dp0ServerDashboard.exe" %*
set "EXITCODE=%ERRORLEVEL%"
echo.
echo [INFO] Server Dashboard exited with code %EXITCODE%.
if not "%EXITCODE%"=="0" pause
exit /b %EXITCODE%

:install_deps
echo [INFO] Checking dependencies for the self-contained release...
call "%~dp0Check-Environment.bat"
echo [INFO] No .NET runtime needs to be downloaded for this build.
echo [INFO] Optional: install the NVIDIA display driver to enable nvidia-smi GPU metrics.
exit /b %ERRORLEVEL%

:check
call "%~dp0Check-Environment.bat"
exit /b %ERRORLEVEL%
