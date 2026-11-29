#!/usr/bin/env bash
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
PROJECT_PATH="${SCRIPT_DIR}/ServerDashboard/ServerDashboard.csproj"
RELEASE_ROOT="${REPO_ROOT}/Release"
CONFIG_SOURCE="${REPO_ROOT}/DefaultCfg.json"
README_SOURCE="${SCRIPT_DIR}/README.md"

echo "============================================================"
echo " Server Dashboard build"
echo "============================================================"
echo "Repository : ${REPO_ROOT}"
echo "Project    : ${PROJECT_PATH}"

if ! command -v dotnet >/dev/null 2>&1; then
    echo "[ERROR] .NET SDK 8.0 is required." >&2
    echo "        https://dotnet.microsoft.com/download/dotnet/8.0" >&2
    exit 1
fi

publish() {
    local runtime="$1"
    local output="$2"

    rm -rf "$output"
    mkdir -p "$output"

    echo "[build] Publishing ${runtime} ..."
    dotnet publish "$PROJECT_PATH" \
        -c Release \
        -r "$runtime" \
        --self-contained true \
        -p:PublishSingleFile=true \
        -p:PublishTrimmed=true \
        -p:TrimMode=partial \
        -p:EnableCompressionInSingleFile=true \
        -p:IncludeNativeLibrariesForSelfExtract=true \
        -p:DebugType=None \
        -p:DebugSymbols=false \
        -p:IsTransformWebConfigDisabled=true \
        -o "$output" \
        --nologo
}

publish win-x64 "${RELEASE_ROOT}/Windows"
cp -f "$CONFIG_SOURCE" "${RELEASE_ROOT}/Windows/Config.cfg"
cp -f "$README_SOURCE" "${RELEASE_ROOT}/Windows/README.md"
cp -f "${SCRIPT_DIR}/Deploy/Windows/"*.bat "${RELEASE_ROOT}/Windows/"

publish linux-x64 "${RELEASE_ROOT}/Linux"
cp -f "$CONFIG_SOURCE" "${RELEASE_ROOT}/Linux/Config.cfg"
cp -f "$README_SOURCE" "${RELEASE_ROOT}/Linux/README.md"
cp -f "${SCRIPT_DIR}/Deploy/Linux/start-dashboard.sh" "${RELEASE_ROOT}/Linux/"
cp -f "${SCRIPT_DIR}/Deploy/Linux/install-service.sh" "${RELEASE_ROOT}/Linux/"
cp -f "${SCRIPT_DIR}/Deploy/Linux/uninstall-service.sh" "${RELEASE_ROOT}/Linux/"
chmod +x "${RELEASE_ROOT}/Linux/ServerDashboard" \
         "${RELEASE_ROOT}/Linux/start-dashboard.sh" \
         "${RELEASE_ROOT}/Linux/install-service.sh" \
         "${RELEASE_ROOT}/Linux/uninstall-service.sh"

{
    echo "Server Dashboard release"
    echo "BuiltAt: $(date -Iseconds)"
    echo "Version: 1.0.0"
    echo "Dotnet: $(dotnet --version)"
    echo
    for platform in Windows Linux; do
        dir="${RELEASE_ROOT}/${platform}"
        [ -d "$dir" ] || continue
        echo "[${platform}]"
        ls -lh "$dir" | tail -n +2
        echo
    done
} > "${RELEASE_ROOT}/BUILD-INFO.txt"

echo "------------------------------------------------------------"
cat "${RELEASE_ROOT}/BUILD-INFO.txt"
echo "Build finished."
