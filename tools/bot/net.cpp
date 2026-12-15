#include "net.h"

#include <cstring>

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
typedef SOCKET sock_t;
static const sock_t BAD_SOCK = INVALID_SOCKET;
static void close_sock(sock_t s) { closesocket(s); }
#else
#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <unistd.h>
typedef int sock_t;
static const sock_t BAD_SOCK = -1;
static void close_sock(sock_t s) { ::close(s); }
#endif

bool net_init() {
#ifdef _WIN32
    WSADATA wsa;
    return WSAStartup(MAKEWORD(2, 2), &wsa) == 0;
#else
    return true;
#endif
}

void net_shutdown() {
#ifdef _WIN32
    WSACleanup();
#endif
}

static bool resolve_ipv4(const char* host, uint16_t port, sockaddr_in* out) {
    std::memset(out, 0, sizeof(*out));
    out->sin_family = AF_INET;
    out->sin_port = htons(port);
    return inet_pton(AF_INET, host, &out->sin_addr) == 1;
}

bool TcpConn::connect(const char* host, uint16_t port) {
    sockaddr_in addr;
    if (!resolve_ipv4(host, port, &addr)) return false;
    sock_t s = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == BAD_SOCK) return false;
    if (::connect(s, (const sockaddr*)&addr, sizeof(addr)) != 0) {
        close_sock(s);
        return false;
    }
    fd_ = (intptr_t)s;
    return true;
}

bool TcpConn::send_all(const void* data, int len) {
    if (fd_ < 0) return false;
    const char* p = (const char*)data;
    int left = len;
    while (left > 0) {
#ifdef MSG_NOSIGNAL
        int flags = MSG_NOSIGNAL;
#else
        int flags = 0;
#endif
        int n = (int)::send((sock_t)fd_, p, left, flags);
        if (n <= 0) return false;
        p += n;
        left -= n;
    }
    return true;
}

bool TcpConn::recv_exact(void* buf, int len) {
    if (fd_ < 0) return false;
    char* p = (char*)buf;
    int left = len;
    while (left > 0) {
        int n = (int)::recv((sock_t)fd_, p, left, 0);
        if (n <= 0) return false;
        p += n;
        left -= n;
    }
    return true;
}

bool TcpConn::readable(int timeout_ms) {
    if (fd_ < 0) return false;
    sock_t s = (sock_t)fd_;
    fd_set rs;
    FD_ZERO(&rs);
    FD_SET(s, &rs);
    timeval tv;
    tv.tv_sec = timeout_ms / 1000;
    tv.tv_usec = (timeout_ms % 1000) * 1000;
#ifdef _WIN32
    int r = ::select(0, &rs, nullptr, nullptr, &tv);
#else
    int r = ::select(s + 1, &rs, nullptr, nullptr, &tv);
#endif
    return r > 0;
}

bool TcpConn::set_recv_timeout_ms(int ms) {
    if (fd_ < 0) return false;
#ifdef _WIN32
    DWORD tv = (DWORD)ms;
#else
    timeval tv;
    tv.tv_sec = ms / 1000;
    tv.tv_usec = (ms % 1000) * 1000;
#endif
    return ::setsockopt((sock_t)fd_, SOL_SOCKET, SO_RCVTIMEO, (const char*)&tv, sizeof(tv)) == 0;
}

void TcpConn::close() {
    if (fd_ >= 0) {
        close_sock((sock_t)fd_);
        fd_ = -1;
    }
}

bool UdpSock::open() {
    sock_t s = ::socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (s == BAD_SOCK) return false;
    fd_ = (intptr_t)s;
    return true;
}

void UdpSock::close() {
    if (fd_ >= 0) {
        close_sock((sock_t)fd_);
        fd_ = -1;
    }
}

int UdpSock::send_to(const void* data, int len, const char* host, uint16_t port) {
    sockaddr_in addr;
    if (fd_ < 0 || !resolve_ipv4(host, port, &addr)) return -1;
    return (int)::sendto((sock_t)fd_, (const char*)data, len, 0, (const sockaddr*)&addr, sizeof(addr));
}

int UdpSock::recv_from(void* buf, int cap, int timeout_ms) {
    if (fd_ < 0) return -1;
    sock_t s = (sock_t)fd_;
    fd_set rs;
    FD_ZERO(&rs);
    FD_SET(s, &rs);
    timeval tv;
    tv.tv_sec = timeout_ms / 1000;
    tv.tv_usec = (timeout_ms % 1000) * 1000;
#ifdef _WIN32
    int r = ::select(0, &rs, nullptr, nullptr, &tv);
#else
    int r = ::select(s + 1, &rs, nullptr, nullptr, &tv);
#endif
    if (r <= 0) return r < 0 ? -1 : 0;
    return (int)::recvfrom(s, (char*)buf, cap, 0, nullptr, nullptr);
}
