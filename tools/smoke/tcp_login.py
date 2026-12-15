"""Task 7 冒烟：TCP 9001 发送 login，期望收到 session。

帧格式：u32 BE 长度 + JSON body。
"""
import os
import socket
import json
import struct

HOST = os.environ.get("TCP_HOST") or os.environ.get("HOST") or "127.0.0.1"
PORT = int(os.environ.get("TCP_PORT", "9001"))
s = socket.create_connection((HOST, PORT), timeout=3)


def send(obj):
    b = json.dumps(obj).encode()
    s.sendall(struct.pack(">I", len(b)) + b)


def recv_exact(n):
    buf = b""
    while len(buf) < n:
        chunk = s.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("peer closed")
        buf += chunk
    return buf


def recv():
    n = struct.unpack(">I", recv_exact(4))[0]
    return json.loads(recv_exact(n))


send({"type": "login", "name": "smoke1"})
r = recv()
assert r["type"] == "session", r
assert r["player_id"] >= 1, r
assert r["udp_port"] == 9002, r
assert r["token"] >= 1, r
print("TCP_LOGIN_OK", r)
s.close()
