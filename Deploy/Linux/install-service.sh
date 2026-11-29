#!/usr/bin/env bash
set -Eeuo pipefail

APP_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SERVICE_NAME="server-dashboard"
UNIT_PATH="/etc/systemd/system/${SERVICE_NAME}.service"

if [[ "${EUID}" -ne 0 ]]; then
    echo "[ERROR] Root privileges are required. Run: sudo ./install-service.sh" >&2
    exit 1
fi

if [[ ! -x "${APP_DIR}/ServerDashboard" ]]; then
    chmod +x "${APP_DIR}/ServerDashboard" 2>/dev/null || true
fi

if [[ ! -x "${APP_DIR}/ServerDashboard" ]]; then
    echo "[ERROR] ServerDashboard was not found or is not executable in ${APP_DIR}" >&2
    exit 1
fi

if [[ "${APP_DIR}" == *" "* ]]; then
    echo "[WARN] The installation path contains spaces, which systemd does not handle well for ExecStart."
    echo "[WARN] It is recommended to move the release to /opt/server-dashboard first."
fi

if command -v systemctl >/dev/null 2>&1; then
    :
else
    echo "[ERROR] systemd is not available on this system." >&2
    exit 1
fi

echo "[INFO] Writing ${UNIT_PATH}"
cat > "${UNIT_PATH}" <<EOF
[Unit]
Description=Server Dashboard - monitoring and maintenance web panel
Documentation=file://${APP_DIR}/README.md
After=network-online.target remote-fs.target
Wants=network-online.target

[Service]
Type=simple
User=root
Group=root
WorkingDirectory=${APP_DIR}
ExecStart="${APP_DIR}/ServerDashboard"
Restart=on-failure
RestartSec=3
TimeoutStopSec=20
KillSignal=SIGINT
LimitNOFILE=65535
Environment=DOTNET_NOLOGO=1

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable "${SERVICE_NAME}"
systemctl restart "${SERVICE_NAME}"

sleep 2
systemctl --no-pager --full status "${SERVICE_NAME}" || true

PORT="$(sed -n 's/.*"Port"[[:space:]]*:[[:space:]]*\([0-9]\+\).*/\1/p' "${APP_DIR}/Config.cfg" 2>/dev/null | head -n 1)"
PORT="${PORT:-5245}"
echo
echo "[INFO] Service ${SERVICE_NAME} installed and started."
echo "[INFO] Web UI: http://<server-ip>:${PORT}/"
echo "[INFO] Logs:  journalctl -u ${SERVICE_NAME} -f"
echo "[INFO] Data:  ${APP_DIR}/Data"
if command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q "Status: active"; then
    echo "[INFO] ufw is active. To allow remote access: ufw allow ${PORT}/tcp"
fi
echo "[INFO] Uninstall with: sudo ./uninstall-service.sh"
