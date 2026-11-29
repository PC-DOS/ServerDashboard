#Requires -Version 5.1
<#
.SYNOPSIS
    构建 Server Dashboard 的 Windows 与 Linux 单文件发布产物。
.DESCRIPTION
    需要 .NET 8 SDK。首次交叉发布 Linux 版本时会从 NuGet 下载 linux-x64 运行时包。
    输出目录：<repo>/Release/Windows 与 <repo>/Release/Linux。
#>
[CmdletBinding()]
param(
    [switch]$SkipLinux,
    [switch]$SkipWindows
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot
$ProjectPath = Join-Path $PSScriptRoot 'ServerDashboard\ServerDashboard.csproj'
$ReleaseRoot = Join-Path $RepoRoot 'Release'
$ConfigSource = Join-Path $RepoRoot 'DefaultCfg.json'
$ReadmeSource = Join-Path $PSScriptRoot 'README.md'
$WindowsDeploy = Join-Path $PSScriptRoot 'Deploy\Windows'
$LinuxDeploy = Join-Path $PSScriptRoot 'Deploy\Linux'

function Invoke-Publish {
    param(
        [Parameter(Mandatory)] [string]$Runtime,
        [Parameter(Mandatory)] [string]$OutputDirectory
    )

    if (Test-Path $OutputDirectory) {
        Write-Host "[build] Cleaning $OutputDirectory" -ForegroundColor Cyan
        Remove-Item -Recurse -Force $OutputDirectory
    }

    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    Write-Host "[build] Publishing $Runtime ..." -ForegroundColor Cyan

    $arguments = @(
        'publish', $ProjectPath,
        '-c', 'Release',
        '-r', $Runtime,
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:PublishTrimmed=true',
        '-p:TrimMode=partial',
        '-p:EnableCompressionInSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:DebugType=None',
        '-p:DebugSymbols=false',
        '-p:IsTransformWebConfigDisabled=true',
        '-o', $OutputDirectory,
        '--nologo'
    )

    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $Runtime (exit code $LASTEXITCODE)"
    }
}

function Copy-CommonFiles {
    param([string]$TargetDirectory)

    Copy-Item -LiteralPath $ConfigSource -Destination (Join-Path $TargetDirectory 'Config.cfg') -Force
    Copy-Item -LiteralPath $ReadmeSource -Destination (Join-Path $TargetDirectory 'README.md') -Force
}

function Copy-WindowsFiles {
    param([string]$TargetDirectory)

    Copy-Item -Path (Join-Path $WindowsDeploy '*.bat') -Destination $TargetDirectory -Force
}

function Copy-LinuxFiles {
    param([string]$TargetDirectory)

    foreach ($name in @('start-dashboard.sh', 'install-service.sh', 'uninstall-service.sh')) {
        Copy-Item -LiteralPath (Join-Path $LinuxDeploy $name) -Destination (Join-Path $TargetDirectory $name) -Force
    }
}

Write-Host '============================================================' -ForegroundColor Blue
Write-Host ' Server Dashboard build' -ForegroundColor Blue
Write-Host '============================================================' -ForegroundColor Blue
Write-Host "Repository : $RepoRoot"
Write-Host "Project    : $ProjectPath"

if (-not (Test-Path $ProjectPath)) {
    throw "Project file not found: $ProjectPath"
}

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    throw '.NET SDK 8.0 is required. Install it from https://dotnet.microsoft.com/download/dotnet/8.0'
}

New-Item -ItemType Directory -Force -Path $ReleaseRoot | Out-Null

if (-not $SkipWindows) {
    $windowsOutput = Join-Path $ReleaseRoot 'Windows'
    Invoke-Publish -Runtime 'win-x64' -OutputDirectory $windowsOutput
    Copy-CommonFiles -TargetDirectory $windowsOutput
    Copy-WindowsFiles -TargetDirectory $windowsOutput
    Write-Host "[build] Windows output: $windowsOutput" -ForegroundColor Green
}

if (-not $SkipLinux) {
    $linuxOutput = Join-Path $ReleaseRoot 'Linux'
    Invoke-Publish -Runtime 'linux-x64' -OutputDirectory $linuxOutput
    Copy-CommonFiles -TargetDirectory $linuxOutput
    Copy-LinuxFiles -TargetDirectory $linuxOutput
    Write-Host "[build] Linux output: $linuxOutput" -ForegroundColor Green
}

$infoLines = @(
    'Server Dashboard release',
    "BuiltAt: $(Get-Date -Format o)",
    "Version: 1.0.0",
    "Dotnet: $(dotnet --version)",
    ''
)

foreach ($platform in @('Windows', 'Linux')) {
    $platformDirectory = Join-Path $ReleaseRoot $platform
    if (-not (Test-Path $platformDirectory)) {
        continue
    }

    $files = Get-ChildItem -File $platformDirectory | Sort-Object Name
    $totalBytes = ($files | Measure-Object -Property Length -Sum).Sum
    $infoLines += "[$platform] $($files.Count) files, $([math]::Round($totalBytes / 1MB, 1)) MB"
    foreach ($file in $files) {
        $infoLines += "  $($file.Name) ($([math]::Round($file.Length / 1KB, 1)) KB)"
    }
    $infoLines += ''
}

$infoPath = Join-Path $ReleaseRoot 'BUILD-INFO.txt'
Set-Content -LiteralPath $infoPath -Value $infoLines -Encoding UTF8

Write-Host '------------------------------------------------------------' -ForegroundColor Blue
Get-Content -LiteralPath $infoPath
Write-Host 'Build finished.' -ForegroundColor Green
