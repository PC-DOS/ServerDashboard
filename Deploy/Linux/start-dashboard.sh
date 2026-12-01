#!/usr/bin/env bash
set -Eeuo pipefail

APP_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cd "$APP_DIR"

install_dependencies() {
    if [[ "${EUID}" -ne 0 ]]; then
        echo "[ERROR] --install-deps requires root (use sudo)." >&2
        exit 1
    fi

    if command -v apt-get >/dev/null 2>&1; then
        echo "[INFO] Installing util-linux (mount/lsblk), pciutils (lspci), usbutils (lsusb) and smartmontools (SMART)..."
        apt-get update
        DEBIAN_FRONTEND=noninteractive apt-get install -y util-linux pciutils usbutils smartmontools
    elif command -v dnf >/dev/null 2>&1; then
        dnf install -y util-linux pciutils usbutils smartmontools
    elif command -v yum >/dev/null 2>&1; then
        yum install -y util-linux pciutils usbutils smartmontools
    else
        echo "[WARN] Unsupported package manager. Please install util-linux, pciutils, usbutils and smartmontools manually." >&2
    fi

    echo "[INFO] Optional: install the NVIDIA driver package (provides nvidia-smi) for GPU metrics."
    echo "[INFO] Optional: install amdgpu/ROCm drivers for AMD GPU sysfs metrics."
    echo "[INFO] The dashboard itself is self-contained and does not need the .NET runtime."
}

if [[ "${1:-}" == "--install-deps" ]]; then
    install_dependencies
    exit 0
fi

if [[ "${1:-}" == "--check" ]]; then
    echo "OS           : $(. /etc/os-release 2>/dev/null && echo "${PRETTY_NAME:-unknown}" || uname -s)"
    echo "Kernel       : $(uname -r)"
    echo "Architecture : $(uname -m)"
    echo "Root         : $([[ "${EUID}" -eq 0 ]] && echo yes || echo no)"
    echo "mount        : $(command -v mount || echo missing)"
    echo "lsblk        : $(command -v lsblk || echo missing)"
    echo "smartctl     : $(command -v smartctl || echo 'not installed (optional)')"
    echo "lspci        : $(command -v lspci || echo 'not installed (optional)')"
    echo "nvidia-smi   : $(command -v nvidia-smi || echo 'not installed (optional)')"
    echo "Config.cfg   : $([[ -f Config.cfg ]] && echo present || echo 'will be created on first start')"
    echo "Executable   : $([[ -x ServerDashboard ]] && echo OK || echo 'missing or not executable')"
    exit 0
fi

if [[ ! -x ./ServerDashboard ]]; then
    chmod +x ./ServerDashboard 2>/dev/null || true
fi

if [[ ! -x ./ServerDashboard ]]; then
    echo "[ERROR] ./ServerDashboard was not found or is not executable." >&2
    echo "        Run: chmod +x ServerDashboard start-dashboard.sh install-service.sh" >&2
    exit 1
fi

if [[ ! -f Config.cfg ]]; then
    echo "[WARN] Config.cfg was not found. A default configuration will be created."
fi

if [[ "${EUID}" -ne 0 ]]; then
    echo "[WARN] Not running as root. Monitoring works, but disk mounting is disabled." >&2
fi

if ! command -v lsblk >/dev/null 2>&1; then
    echo "[WARN] lsblk was not found. Install util-linux for disk management: sudo ./start-dashboard.sh --install-deps" >&2
fi

if ! command -v lspci >/dev/null 2>&1; then
    echo "[WARN] lspci was not found; PCI/GPU device names will fall back to IDs. Install pciutils for readable names." >&2
fi

if ! command -v lsusb >/dev/null 2>&1; then
    echo "[WARN] lsusb was not found; USB device names will fall back to sysfs IDs. Install usbutils for readable names." >&2
fi

exec ./ServerDashboard "$@"
