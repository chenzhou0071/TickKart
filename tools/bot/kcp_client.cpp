#include "kcp_client.h"
#include "net.h"
#include "simcore/protocol.h"
#include "ikcp.h"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <deque>
#include <random>
#include <thread>

// ikcp 的 user 指针指向本结构，output 回调把产出包追加进 out
struct KcpImpl {
    ikcpcb* kcp = nullptr;
    std::vector<std::string> out;
    KcpClient::Deliver deliver;
};

namespace {

int kcp_output_cb(const char* buf, int len, ikcpcb* /*kcp*/, void* user) {
    auto* im = static_cast<KcpImpl*>(user);
    im->out.emplace_back(buf, (size_t)len);
    return 0;
}

}  // namespace

KcpClient::KcpClient(uint32_t conv, Deliver on_msg) : impl_(new KcpImpl()) {
    impl_->deliver = std::move(on_msg);
    impl_->kcp = ikcp_create((IUINT32)conv, impl_);
    ikcp_setoutput(impl_->kcp, kcp_output_cb);
    ikcp_setmtu(impl_->kcp, 480);  // 480 + 16B 包头 = 496 ≤ udp_rt MAX_PKT(512)
}

KcpClient::~KcpClient() {
    if (impl_) {
        if (impl_->kcp) ikcp_release(impl_->kcp);
        delete impl_;
    }
}

void KcpClient::set_nodelay(int nodelay, int interval, int fastresend, int nocwnd) {
    ikcp_nodelay(impl_->kcp, nodelay, interval, fastresend, nocwnd);
}

void KcpClient::set_wndsize(int snd, int rcv) {
    ikcp_wndsize(impl_->kcp, snd, rcv);
}

void KcpClient::send(const std::string& msg) {
    if (!msg.empty()) ikcp_send(impl_->kcp, msg.data(), (int)msg.size());
}

void KcpClient::input(const char* data, int len) {
    ikcp_input(impl_->kcp, data, (long)len);
    for (;;) {
        int sz = ikcp_peeksize(impl_->kcp);
        if (sz <= 0) break;  // 无完整消息
        std::string msg;
        msg.resize((size_t)sz);
        int n = ikcp_recv(impl_->kcp, &msg[0], sz);
        if (n <= 0) break;
        msg.resize((size_t)n);
        if (impl_->deliver) impl_->deliver(msg);
    }
}

void KcpClient::update(uint32_t now_ms) {
    ikcp_update(impl_->kcp, (IUINT32)now_ms);
}

std::vector<std::string> KcpClient::take_out() {
    std::vector<std::string> r;
    r.swap(impl_->out);
    return r;
}

int KcpClient::wait_snd() const {
    return ikcp_waitsnd(impl_->kcp);
}

bool kcp_loopback_test(UdpSock& udp, const char* udp_host, uint16_t udp_port, uint32_t th,
                       int n, double loss, int delay_ms) {
    using clock = std::chrono::steady_clock;
    if (n <= 0) return true;

    std::vector<std::string> sent_msgs;
    sent_msgs.reserve((size_t)n);
    for (int i = 0; i < n; ++i) {
        char buf[16];
        std::snprintf(buf, sizeof(buf), "PING%04d", i);
        sent_msgs.emplace_back(buf);
    }

    int recv_ok = 0, bad = 0;
    KcpClient kcp(th, [&](const std::string& msg) {
        if (recv_ok >= n) {  // 多出来的（不应出现）
            ++bad;
            return;
        }
        // 服务端把收到的字节反转回发：PONG == reverse(PING)
        std::string expect = sent_msgs[(size_t)recv_ok];
        std::reverse(expect.begin(), expect.end());
        if (msg == expect) {
            ++recv_ok;
        } else {
            ++bad;
        }
    });
    kcp.set_nodelay(1, 10, 2, 1);
    kcp.set_wndsize(256, 256);

    std::mt19937 rng(20261215u ^ th);  // 固定种子：同参数可复现
    std::uniform_real_distribution<double> uni(0.0, 1.0);
    auto dropped = [&]() { return loss > 0.0 && uni(rng) < loss; };

    const auto t0 = clock::now();
    auto elapsed_ms = [&]() -> uint64_t {
        return (uint64_t)std::chrono::duration_cast<std::chrono::milliseconds>(clock::now() - t0).count();
    };
    auto elapsed_s = [&]() -> double {
        return std::chrono::duration<double>(clock::now() - t0).count();
    };

    // 双向延迟/丢包模拟：丢包在入队前按概率丢弃；延迟用到期时间队列（固定延迟保序）
    struct Delayed {
        uint64_t due_ms;
        std::string bytes;
    };
    std::deque<Delayed> tx_q, rx_q;
    uint32_t udp_seq = 0;
    uint64_t drop_tx = 0, drop_rx = 0, udp_pkts = 0;

    for (const auto& m : sent_msgs) kcp.send(m);

    auto queue_tx = [&](std::vector<std::string>&& pkts) {
        for (auto& p : pkts) {
            if (dropped()) {
                ++drop_tx;
                continue;
            }
            std::string frame;
            frame.resize(TC_HEADER_SIZE);
            if (tc_encode_header((uint8_t*)&frame[0], TC_HEADER_SIZE, TC_CH_KCP, ++udp_seq, 0, th) < 0) continue;
            frame += p;  // ch=1：16B 头后直接是 KCP 包本体
            tx_q.push_back({elapsed_ms() + (uint64_t)delay_ms, std::move(frame)});
        }
    };

    const double timeout_s = std::max(10.0, n * 0.05 + 5.0 + delay_ms * 0.02);
    bool ok = false;
    uint8_t rbuf[600];
    while (true) {
        uint32_t now = (uint32_t)elapsed_ms();
        if (elapsed_s() > timeout_s) break;
        if (recv_ok >= n) {
            ok = (bad == 0);
            break;
        }

        // 1) 驱动 KCP：flush 由 interval=10ms 内部控制，1ms 调一次即可
        kcp.update(now);
        queue_tx(kcp.take_out());

        // 2) 发送到期帧
        while (!tx_q.empty() && tx_q.front().due_ms <= now) {
            udp.send_to(tx_q.front().bytes.data(), (int)tx_q.front().bytes.size(), udp_host, udp_port);
            ++udp_pkts;
            tx_q.pop_front();
        }

        // 3) 收包：只认 ch=1 且 token_hash 匹配的 KCP 包；按丢包/延迟入队
        int rn = udp.recv_from(rbuf, (int)sizeof(rbuf), 1);
        if (rn > 0) {
            uint8_t ch = 0;
            uint32_t sseq = 0, sack = 0, sth = 0;
            int h = tc_decode_header(rbuf, rn, &ch, &sseq, &sack, &sth);
            if (h == TC_HEADER_SIZE && ch == TC_CH_KCP && sth == th && rn > h) {
                if (dropped()) {
                    ++drop_rx;
                } else {
                    rx_q.push_back({(uint64_t)now + (uint64_t)delay_ms,
                                    std::string((const char*)rbuf + h, (size_t)(rn - h))});
                }
            }
        }
        // 4) 延迟到期的入站包喂给 KCP
        while (!rx_q.empty() && rx_q.front().due_ms <= now) {
            kcp.input(rx_q.front().bytes.data(), (int)rx_q.front().bytes.size());
            rx_q.pop_front();
        }

        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    std::printf("KCP_TEST_%s n=%d recv=%d bad=%d waitsnd=%d drops_tx=%llu drops_rx=%llu udp_pkts=%llu time=%.2fs\n",
                ok ? "OK" : "FAIL", n, recv_ok, bad, kcp.wait_snd(),
                (unsigned long long)drop_tx, (unsigned long long)drop_rx,
                (unsigned long long)udp_pkts, elapsed_s());
    std::fflush(stdout);
    return ok;
}
