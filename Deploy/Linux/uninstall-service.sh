#!/usr/bin/env bash
set -Eeuo pipefail

SERVICE_NAME="server-dashboard"
UNIT_PATH="/etc/systemd/system/${SERVICE_NAME}.service"

if [[ "${EUID}" -ne 0 ]]; then
    echo "[ERROR] Root privileges are required. Run: sudo ./uninstall-service.sh" >&2
    exit 1
fi

if command -v systemctl >/dev/null 2>&1; then
    systemctl stop "${SERVICE_NAME}" 2>/dev/null || true
    systemctl disable "${SERVICE_NAME}" 2>/dev/null || true
fi

if [[ -f "${UNIT_PATH}" ]]; then
    rm -f "${UNIT_PATH}"
    echo "[INFO] Removed ${UNIT_PATH}"
fi

if command -v systemctl >/dev/null 2>&1; then
    systemctl daemon-reload
fi

echo "[INFO] Service ${SERVICE_NAME} has been removed."
echo "[INFO] Configuration and Data directory were kept."
