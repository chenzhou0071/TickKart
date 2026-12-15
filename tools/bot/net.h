#pragma once
#include <cstdint>

// 极简跨平台 socket 封装（Windows winsock / POSIX），仅 bot 使用
bool net_init();
void net_shutdown();

class TcpConn {
public:
    ~TcpConn() { close(); }
    bool connect(const char* host, uint16_t port);  // host 仅支持点分 IPv4
    bool send_all(const void* data, int len);
    bool recv_exact(void* buf, int len);  // 阻塞直到收满 len 字节（受 recv 超时约束）
    bool readable(int timeout_ms);         // select 可读（含对端关闭）；超时返回 false
    bool set_recv_timeout_ms(int ms);      // 0 = 阻塞无超时
    void close();

private:
    intptr_t fd_ = -1;
};

class UdpSock {
public:
    ~UdpSock() { close(); }
    bool open();
    void close();
    int send_to(const void* data, int len, const char* host, uint16_t port);
    // 超时返回 0；成功返回收到的字节数；错误返回 -1
    int recv_from(void* buf, int cap, int timeout_ms);

private:
    intptr_t fd_ = -1;
};
