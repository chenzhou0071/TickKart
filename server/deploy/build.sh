#!/usr/bin/env bash
# TickKart 服务端构建 + 打包（在 WSL2 Ubuntu / Linux 中运行）。
# 产物：runtime-data/deploy/tickkart-server.tar.gz（解压到 /opt/tickkart 后目录即 server/）。
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SERVER_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
REPO_DIR="$(cd "$SERVER_DIR/.." && pwd)"
OUT_DIR="${TICKKART_DEPLOY_OUT:-$REPO_DIR/runtime-data/deploy}"
ARCHIVE="$OUT_DIR/tickkart-server.tar.gz"

JOBS="$(nproc 2>/dev/null || echo 2)"

echo "[build] skynet (make linux -j$JOBS)"
make -C "$SERVER_DIR/skynet" linux -j"$JOBS"

echo "[build] luaclib (cmake: tickkart_core.so + lua_kcp.so)"
cmake -S "$SERVER_DIR/luaclib" -B "$SERVER_DIR/build" -DCMAKE_BUILD_TYPE=Release >/dev/null
cmake --build "$SERVER_DIR/build" -j"$JOBS"

for f in "$SERVER_DIR/skynet/skynet" "$SERVER_DIR/luaclib/tickkart_core.so" "$SERVER_DIR/luaclib/lua_kcp.so"; do
	if [ ! -f "$f" ]; then
		echo "[build] missing artifact: $f" >&2
		exit 1
	fi
done

echo "[build] stage package"
STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT

mkdir -p "$STAGE/skynet/luaclib" "$STAGE/skynet/cservice" "$STAGE/luaclib" "$STAGE/etc" "$STAGE/service" "$STAGE/test" "$STAGE/shared/tracks"
cp "$SERVER_DIR/skynet/skynet" "$STAGE/skynet/skynet"
cp -r "$SERVER_DIR/skynet/lualib" "$STAGE/skynet/lualib"
cp -r "$SERVER_DIR/skynet/service" "$STAGE/skynet/service"
cp "$SERVER_DIR"/skynet/luaclib/*.so "$STAGE/skynet/luaclib/"
cp "$SERVER_DIR"/skynet/cservice/*.so "$STAGE/skynet/cservice/"
cp "$SERVER_DIR"/luaclib/*.so "$STAGE/luaclib/"
cp -r "$SERVER_DIR/etc/." "$STAGE/etc/"
cp -r "$SERVER_DIR/service/." "$STAGE/service/"
cp -r "$SERVER_DIR/test/." "$STAGE/test/"
cp "$REPO_DIR/shared/tracks/track01.json" "$STAGE/shared/tracks/track01.json"

mkdir -p "$OUT_DIR"
tar -czf "$ARCHIVE" -C "$STAGE" .
echo "[build] OK $ARCHIVE ($(du -h "$ARCHIVE" | cut -f1))"
