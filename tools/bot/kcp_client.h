// Task 11 bot 的 KCP 客户端封装（ikcp）：与 server/luaclib/lua_kcp.c 同一份 vendor ikcp。
// 丢包/延迟模拟由上层在 UDP 收发处做（见 kcp_loopback_test）。
#pragma once
#include <cstdint>
#include <functional>
#include <string>
#include <vector>

class UdpSock;
struct KcpImpl;

class KcpClient {
public:
    using Deliver = std::function<void(const std::string&)>;
    KcpClient(uint32_t conv, Deliver on_msg);
    ~KcpClient();
    KcpClient(const KcpClient&) = delete;
    KcpClient& operator=(const KcpClient&) = delete;

    void set_nodelay(int nodelay, int interval, int fastresend, int nocwnd);
    void set_wndsize(int snd, int rcv);
    void send(const std::string& msg);      // 上层入队一条消息（ikcp_send），产出包在 take_out()
    void input(const char* data, int len);  // 喂入一包对端 KCP 数据，完整消息经 on_msg 回调
    void update(uint32_t now_ms);           // 驱动重传/发送（建议 1~10ms 调一次）
    std::vector<std::string> take_out();    // 取走本次产生的待发 UDP 载荷（KCP 包本体）
    int wait_snd() const;                   // 仍未确认的段数（0 = 全部送达）

private:
    KcpImpl* impl_;
};

// KCP 事件回环测试（Task 11）：发 n 条 "PING%04d"，期待服务端回反转字节的 PONG；
// loss 为出/入双向各自的丢包概率，delay_ms 为双向固定延迟。
// 返回 true = n 条按序、不重不漏全部收到；打印 KCP_TEST_OK/FAIL 摘要。
bool kcp_loopback_test(UdpSock& udp, const char* udp_host, uint16_t udp_port, uint32_t th,
                       int n, double loss, int delay_ms);
