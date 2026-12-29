#!/usr/bin/env bash
# TickKart 一键部署：WSL 构建 → tar → scp → systemd 安装/重启。
# 用法：deploy.sh <user>@<host>
#   SSH_KEY=/path/to/key SSH_PORT=22 deploy.sh ubuntu@1.2.3.4
#   SKIP_BUILD=1 deploy.sh ubuntu@1.2.3.4    # 复用上次 build.sh 产物
# 远端要求：可免密 sudo（或 root），已安装 systemd，9001/TCP、9002/UDP 在安全组/防火墙放行。
set -euo pipefail

if [ $# -lt 1 ]; then
	echo "usage: $0 <user>@<host>" >&2
	exit 2
fi

TARGET="$1"
SSH_PORT="${SSH_PORT:-22}"
REMOTE_ROOT="${REMOTE_ROOT:-/opt/tickkart}"
SERVICE_NAME="tickkart"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
ARCHIVE="${TICKKART_DEPLOY_OUT:-$REPO_DIR/runtime-data/deploy}/tickkart-server.tar.gz"
UNIT="$SCRIPT_DIR/tickkart.service"

SSH_OPTS=(-o BatchMode=yes -o ConnectTimeout=10 -o StrictHostKeyChecking=accept-new)
SCP_OPTS=(-o BatchMode=yes -o ConnectTimeout=10 -o StrictHostKeyChecking=accept-new)
if [ -n "${SSH_KEY:-}" ]; then
	SSH_OPTS+=(-i "$SSH_KEY")
	SCP_OPTS+=(-i "$SSH_KEY")
fi
if [ "$SSH_PORT" != "22" ]; then
	SSH_OPTS+=(-p "$SSH_PORT")
	SCP_OPTS+=(-P "$SSH_PORT")
fi

if [ "${SKIP_BUILD:-0}" != "1" ]; then
	bash "$SCRIPT_DIR/build.sh"
fi
if [ ! -f "$ARCHIVE" ]; then
	echo "[deploy] missing archive: $ARCHIVE" >&2
	exit 1
fi

echo "[deploy] upload -> $TARGET:/tmp"
scp "${SCP_OPTS[@]}" "$ARCHIVE" "$TARGET:/tmp/tickkart-server.tar.gz"
scp "${SCP_OPTS[@]}" "$UNIT" "$TARGET:/tmp/tickkart.service"

echo "[deploy] install + restart $SERVICE_NAME on $TARGET"
ssh "${SSH_OPTS[@]}" "$TARGET" "set -e
sudo -n mkdir -p '$REMOTE_ROOT/server'
sudo -n rm -rf '$REMOTE_ROOT/server'
sudo -n mkdir -p '$REMOTE_ROOT/server'
sudo -n mkdir -p '$REMOTE_ROOT/runtime-data/replays'
sudo -n chmod 755 '$REMOTE_ROOT/runtime-data/replays'
sudo -n tar -xzf /tmp/tickkart-server.tar.gz -C '$REMOTE_ROOT/server'
sudo -n chmod +x '$REMOTE_ROOT/server/skynet/skynet'
sudo -n install -m 644 /tmp/tickkart.service /etc/systemd/system/tickkart.service
sudo -n systemctl daemon-reload
sudo -n systemctl enable tickkart.service >/dev/null 2>&1
sudo -n systemctl restart tickkart.service
sleep 1
if systemctl is-active --quiet tickkart.service; then
	echo '[deploy] systemd: active'
else
	echo '[deploy] systemd: FAILED' >&2
	sudo -n journalctl -u tickkart.service -n 30 --no-pager >&2
	exit 1
fi
sudo -n ss -lntup | grep -E ':(9001|9002)\\b' || true
rm -f /tmp/tickkart-server.tar.gz /tmp/tickkart.service
"

echo "[deploy] OK: $TARGET ($REMOTE_ROOT/server, unit tickkart.service)"
