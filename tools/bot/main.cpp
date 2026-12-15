// Task 10/11/14 C++ bot（Windows/POSIX 通用）。
// 常规模式（默认）：TCP login → join_room → ready → 等 race_start（带 slot）→
//       UDP HELLO → 30Hz INPUT（恒定油门，可选转向）→ 收 SNAPSHOT → 每秒打印己方车位姿 → 到时退出。
//       Task 14：--loss/--delay 在普通模式同样生效（出/入 UDP 包丢包与固定延迟，HELLO 不模拟），
//       用于验收 DoD② 混合房（bot 弱网 100ms/2% + 真人客户端）。
// KCP 测试模式（--kcp-test N）：TCP login → UDP HELLO → ch=1 KCP 发 N 条 PING
//       期待服务端回反转字节的 PONG，校验按序不重不漏后退出（不进房）。
// 用法：tickkart_bot --room k1 --throttle 1 --seconds 5 [--steer 0.45]
//       或：tickkart_bot --kcp-test 100 --loss 0.3 --delay 100
//       可选：--host 127.0.0.1（TCP）--udp-host X（默认同 host）--tcp-port 9001 --name bot
// 心跳（Task 14 补齐规格 §5.3/§5.5）：全程收到 TCP ping 即回 pong；kcp-test 期间由后台线程维持。
#include "kcp_client.h"
#include "net.h"
#include "simcore/protocol.h"
#include "simcore/sim.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <random>
#include <string>
#include <thread>

namespace {

struct Args {
    std::string host = "127.0.0.1";  // TCP 控制面地址
    std::string udp_host;            // UDP 地址；空 = 同 host
    std::string room = "k1";
    std::string name = "bot";
    int tcp_port = 9001;
    double throttle = 1.0;
    double steer = 0.0;  // 归一化转向 -1..1（i8 = steer×127；0.45 约可绕 60×60 场地画圈）
    double seconds = 5.0;
    int kcp_test = 0;    // >0：KCP 事件回环测试条数（跳过房间流程）
    double loss = 0.0;   // 出/入双向 UDP 丢包率模拟（0..1）
    int delay_ms = 0;    // 出/入双向 UDP 延迟模拟（ms）
};

Args parse_args(int argc, char** argv) {
    Args a;
    for (int i = 1; i < argc; ++i) {
        std::string k = argv[i];
        auto next = [&](const char* opt) -> const char* {
            if (i + 1 >= argc) {
                std::fprintf(stderr, "missing value for %s\n", opt);
                std::exit(2);
            }
            return argv[++i];
        };
        if (k == "--room") a.room = next("--room");
        else if (k == "--throttle") a.throttle = std::atof(next("--throttle"));
        else if (k == "--steer") a.steer = std::atof(next("--steer"));
        else if (k == "--seconds") a.seconds = std::atof(next("--seconds"));
        else if (k == "--host") a.host = next("--host");
        else if (k == "--udp-host") a.udp_host = next("--udp-host");
        else if (k == "--tcp-port") a.tcp_port = std::atoi(next("--tcp-port"));
        else if (k == "--name") a.name = next("--name");
        else if (k == "--kcp-test") a.kcp_test = std::atoi(next("--kcp-test"));
        else if (k == "--loss") a.loss = std::atof(next("--loss"));
        else if (k == "--delay") a.delay_ms = std::atoi(next("--delay"));
        else {
            std::fprintf(stderr, "unknown arg: %s\n", k.c_str());
            std::exit(2);
        }
    }
    if (a.udp_host.empty()) a.udp_host = a.host;
    return a;
}

// ---- 极简 JSON 读取（服务器 json.lua 输出无空格紧凑格式，键序不保证）----
bool body_has_type(const std::string& body, const char* typ) {
    return body.find(std::string("\"type\":\"") + typ + "\"") != std::string::npos;
}

long long json_int(const std::string& body, const char* key, long long def = -1) {
    std::string pat = std::string("\"") + key + "\":";
    size_t p = body.find(pat);
    if (p == std::string::npos) return def;
    p += pat.size();
    bool neg = false;
    if (p < body.size() && body[p] == '-') {
        neg = true;
        ++p;
    }
    long long v = 0;
    bool any = false;
    while (p < body.size() && body[p] >= '0' && body[p] <= '9') {
        v = v * 10 + (body[p] - '0');
        ++p;
        any = true;
    }
    if (!any) return def;
    return neg ? -v : v;
}

// ---- TCP 帧：u32 大端长度 + JSON 体 ----
bool tcp_send_json(TcpConn& t, const std::string& body) {
    uint8_t hdr[4] = {
        (uint8_t)((body.size() >> 24) & 0xff), (uint8_t)((body.size() >> 16) & 0xff),
        (uint8_t)((body.size() >> 8) & 0xff), (uint8_t)(body.size() & 0xff)};
    return t.send_all(hdr, 4) && t.send_all(body.data(), (int)body.size());
}

bool tcp_recv_json(TcpConn& t, std::string& body) {
    uint8_t hdr[4];
    if (!t.recv_exact(hdr, 4)) return false;
    uint32_t len = ((uint32_t)hdr[0] << 24) | ((uint32_t)hdr[1] << 16) | ((uint32_t)hdr[2] << 8) | (uint32_t)hdr[3];
    if (len > 65536) return false;
    body.resize(len);
    return len == 0 || t.recv_exact(&body[0], (int)len);
}

// 心跳（规格 §5.3/§5.5）：服务端每 5s 发 ping，必须回 pong；15s 无 pong 会被断开
std::string tcp_pong_body(const std::string& ping_body) {
    long long t = json_int(ping_body, "t", -1);
    return t >= 0 ? "{\"type\":\"pong\",\"t\":" + std::to_string(t) + "}" : "{\"type\":\"pong\"}";
}

bool tcp_wait_type(TcpConn& t, const char* typ, std::string& out) {
    std::string body;
    while (tcp_recv_json(t, body)) {
        if (body_has_type(body, "ping")) {
            if (!tcp_send_json(t, tcp_pong_body(body))) return false;
            continue;
        }
        if (body_has_type(body, typ)) {
            out = body;
            return true;
        }
        // 其它推送（room_state/countdown/...）忽略
    }
    return false;
}

// 非阻塞处理 TCP 控制面：收到的 ping 立即回 pong；返回 false 表示连接已断
bool tcp_service(TcpConn& t, long long* pings_rx = nullptr) {
    while (t.readable(0)) {
        std::string body;
        if (!tcp_recv_json(t, body)) return false;
        if (body_has_type(body, "ping")) {
            if (!tcp_send_json(t, tcp_pong_body(body))) return false;
            if (pings_rx) ++*pings_rx;
        }
    }
    return true;
}

}  // namespace

int main(int argc, char** argv) {
    Args a = parse_args(argc, argv);
    if (!net_init()) {
        std::fprintf(stderr, "net_init failed\n");
        return 1;
    }

    // ---- TCP 控制面 ----
    TcpConn tcp;
    if (!tcp.connect(a.host.c_str(), (uint16_t)a.tcp_port)) {
        std::fprintf(stderr, "TCP connect %s:%d failed\n", a.host.c_str(), a.tcp_port);
        return 1;
    }
    tcp.set_recv_timeout_ms(20000);
    if (!tcp_send_json(tcp, "{\"type\":\"login\",\"name\":\"" + a.name + "\"}")) return 1;
    std::string sess;
    if (!tcp_wait_type(tcp, "session", sess)) {
        std::fprintf(stderr, "no session\n");
        return 1;
    }
    long long token_ll = json_int(sess, "token");
    int udp_port = (int)json_int(sess, "udp_port");
    int player_id = (int)json_int(sess, "player_id");
    if (token_ll < 0 || udp_port <= 0) {
        std::fprintf(stderr, "bad session: %s\n", sess.c_str());
        return 1;
    }
    uint32_t th = (uint32_t)((unsigned long long)token_ll & 0xFFFFFFFFull);
    std::printf("BOT_SESSION pid=%d token=%u udp_port=%d\n", player_id, th, udp_port);
    std::fflush(stdout);

    if (a.kcp_test > 0) {
        // ---- KCP 事件回环测试（Task 11）：登录 + HELLO 后直接测 ch=1，不进房 ----
        // 心跳：KCP 测试可能超过 15s（条数多/高延迟），后台线程持续回 pong 保活
        std::atomic<bool> kcp_done{false};
        std::atomic<bool> tcp_alive{true};
        std::atomic<long long> hb_pings{0};
        std::thread hb([&]() {
            long long pr = 0;
            while (!kcp_done.load(std::memory_order_relaxed)) {
                if (!tcp.readable(100)) continue;
                if (!tcp_service(tcp, &pr)) {
                    tcp_alive.store(false, std::memory_order_relaxed);
                    break;
                }
            }
            hb_pings.store(pr, std::memory_order_relaxed);
        });
        UdpSock udp;
        bool ok = false;
        if (udp.open()) {
            uint8_t hello[32];
            int hn = tc_encode_header(hello, (int)sizeof(hello), TC_CH_UNRELIABLE, 0, 0, th);
            hello[hn++] = TC_MSG_HELLO;
            udp.send_to(hello, hn, a.udp_host.c_str(), (uint16_t)udp_port);
            std::this_thread::sleep_for(std::chrono::milliseconds(30));  // 等 HELLO 在服务端绑定地址
            ok = kcp_loopback_test(udp, a.udp_host.c_str(), (uint16_t)udp_port, th, a.kcp_test, a.loss,
                                   a.delay_ms);
        }
        kcp_done.store(true, std::memory_order_relaxed);
        hb.join();
        std::printf("BOT_KCP_TCP_HEARTBEAT pings=%lld tcp=%s\n", hb_pings.load(),
                    tcp_alive.load() ? "ok" : "closed");
        std::fflush(stdout);
        ok = ok && tcp_alive.load();
        net_shutdown();
        return ok ? 0 : 4;
    }

    if (!tcp_send_json(tcp, "{\"type\":\"join_room\",\"key\":\"" + a.room + "\"}")) return 1;
    std::string joined;
    if (!tcp_wait_type(tcp, "room_joined", joined)) {
        std::fprintf(stderr, "no room_joined (room=%s)\n", a.room.c_str());
        return 1;
    }
    if (!tcp_send_json(tcp, "{\"type\":\"ready\"}")) return 1;
    std::string race;
    if (!tcp_wait_type(tcp, "race_start", race)) {
        std::fprintf(stderr, "no race_start\n");
        return 1;
    }
    int slot = (int)json_int(race, "slot", 0);  // 槽位 = 快照里的 KartState.id
    std::printf("BOT_RACE_START slot=%d\n", slot);
    std::fflush(stdout);

    // ---- UDP 实时面 ----
    UdpSock udp;
    if (!udp.open()) return 1;
    uint8_t pkt[600];
    int hn0 = tc_encode_header(pkt, (int)sizeof(pkt), TC_CH_UNRELIABLE, 0, 0, th);
    pkt[hn0++] = TC_MSG_HELLO;
    udp.send_to(pkt, hn0, a.udp_host.c_str(), (uint16_t)udp_port);

    uint8_t thr_u8 = (uint8_t)(std::clamp(a.throttle, 0.0, 1.0) * 255.0 + 0.5);
    int8_t steer_i8 = (int8_t)std::lround(std::clamp(a.steer, -1.0, 1.0) * 127.0);
    uint32_t seq = 0, ack = 0, snap_tick = 0;
    KartState karts[64] = {};
    int nk = 0, snap_rx = 0;
    bool mono = true;
    double last_z = -1e9;
    uint32_t last_snap_tick = 0;
    double moved = 0.0, prev_x = 0.0, prev_z = 0.0, max_speed = 0.0;
    bool have_pos = false;

    auto handle_packet = [&](const uint8_t* data, int len) {
        uint8_t ch = 0;
        uint32_t sseq = 0, sack = 0, sth = 0;
        int h = tc_decode_header(data, len, &ch, &sseq, &sack, &sth);
        if (h != TC_HEADER_SIZE || ch != TC_CH_UNRELIABLE || sth != th || len <= h || data[h] != TC_MSG_SNAPSHOT)
            return;
        KartState ks[64];
        uint32_t tick = 0;
        int n = 0;
        if (tc_decode_snapshot(data + h + 1, len - h - 1, &tick, ks, &n) <= 0) return;
        snap_tick = tick;
        ack = sseq;  // 回执最新快照的包序号
        nk = n;
        std::memcpy(karts, ks, sizeof(KartState) * (size_t)n);
        ++snap_rx;
        if (tick == last_snap_tick) return;  // 重复 tick 不重复累计位移
        last_snap_tick = tick;
        const KartState* self = nullptr;
        for (int i = 0; i < n; ++i) {
            if (ks[i].id == slot) {
                self = &ks[i];
                break;
            }
        }
        if (!self) return;
        if (have_pos) moved += std::hypot(self->x - prev_x, self->z - prev_z);
        prev_x = self->x;
        prev_z = self->z;
        have_pos = true;
        if (self->speed > max_speed) max_speed = self->speed;
        if (self->z + 1e-3 < last_z) mono = false;  // 非降（满油直行 5s 会顶到 z=60 墙后保持）
        last_z = self->z;
    };

    using clock = std::chrono::steady_clock;
    auto t0 = clock::now();
    auto next_send = t0;
    auto next_print = t0 + std::chrono::seconds(1);
    int sec = 0;
    long long pings_rx = 0;
    bool tcp_dead = false;

    // Task 14：普通模式弱网模拟（固定种子可复现；HELLO 不经模拟保证首次绑定）
    std::mt19937 rng(20261215u ^ th);
    std::uniform_real_distribution<double> uni(0.0, 1.0);
    auto dropped = [&]() { return a.loss > 0.0 && uni(rng) < a.loss; };
    struct Delayed {
        clock::time_point due;
        std::string bytes;
    };
    std::deque<Delayed> tx_q, rx_q;
    unsigned long long drop_tx = 0, drop_rx = 0;

    while (true) {
        auto now = clock::now();
        double el = std::chrono::duration<double>(now - t0).count();
        if (el >= a.seconds) break;

        // 30Hz 上行 INPUT：count=1，恒定油门 thr_u8（可选转向 steer_i8）
        if (now >= next_send) {
            ++seq;
            uint32_t tk = seq;
            uint8_t brk_u8 = 0, btn_u8 = 0;
            int hn2 = tc_encode_header(pkt, (int)sizeof(pkt), TC_CH_UNRELIABLE, seq, ack, th);
            pkt[hn2++] = TC_MSG_INPUT;
            int bn = tc_encode_input(pkt + hn2, (int)sizeof(pkt) - hn2, &tk, &steer_i8, &thr_u8, &brk_u8, &btn_u8, 1);
            if (bn > 0) {
                int total = hn2 + bn;
                if (dropped()) {
                    ++drop_tx;
                } else if (a.delay_ms > 0) {
                    tx_q.push_back({now + std::chrono::milliseconds(a.delay_ms),
                                    std::string((const char*)pkt, (size_t)total)});
                } else {
                    udp.send_to(pkt, total, a.udp_host.c_str(), (uint16_t)udp_port);
                }
            }
            next_send += std::chrono::microseconds(33333);  // 30Hz
            if (now - next_send > std::chrono::milliseconds(100)) next_send = now + std::chrono::microseconds(33333);
        }

        // 出向延迟队列到期发包
        while (!tx_q.empty() && tx_q.front().due <= now) {
            udp.send_to(tx_q.front().bytes.data(), (int)tx_q.front().bytes.size(), a.udp_host.c_str(),
                        (uint16_t)udp_port);
            tx_q.pop_front();
        }

        // 收包：非阻塞全读出；按模拟丢弃/延迟入队或直接处理
        uint8_t rbuf[600];
        for (int guard = 0; guard < 16; ++guard) {
            int rn = udp.recv_from(rbuf, (int)sizeof(rbuf), 0);
            if (rn <= 0) break;
            if (dropped()) {
                ++drop_rx;
            } else if (a.delay_ms > 0) {
                rx_q.push_back({now + std::chrono::milliseconds(a.delay_ms),
                                std::string((const char*)rbuf, (size_t)rn)});
            } else {
                handle_packet(rbuf, rn);
            }
        }
        while (!rx_q.empty() && rx_q.front().due <= now) {
            handle_packet((const uint8_t*)rx_q.front().bytes.data(), (int)rx_q.front().bytes.size());
            rx_q.pop_front();
        }

        // 控制面心跳：每轮非阻塞检查 TCP 并回 pong（否则 15s 后被服务端断开暂离）
        if (!tcp_dead && !tcp_service(tcp, &pings_rx)) tcp_dead = true;

        // 每秒打印一次己方车位姿
        if (now >= next_print) {
            int idx = 0;
            for (int i = 0; i < nk; ++i) {
                if (karts[i].id == slot) {
                    idx = i;
                    break;
                }
            }
            const KartState& k = karts[idx];
            ++sec;
            std::printf("t=%ds tick=%u slot=%d id=%u x=%.3f z=%.3f speed=%.3f snaps=%d moved=%.2f mono=%s drop_tx=%llu drop_rx=%llu\n",
                        sec, snap_tick, slot, k.id, k.x, k.z, k.speed, snap_rx, moved,
                        (mono && snap_rx > 0) ? "ok" : "NO", drop_tx, drop_rx);
            std::fflush(stdout);
            next_print += std::chrono::seconds(1);
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    int idx = 0;
    for (int i = 0; i < nk; ++i) {
        if (karts[i].id == slot) {
            idx = i;
            break;
        }
    }
    const KartState& k = karts[idx];
    bool ok = snap_rx > 0 && moved > 1.0 && !tcp_dead;
    std::printf("BOT_DONE slot=%d id=%u x=%.3f z=%.3f tick=%u snaps=%d karts=%d moved=%.2f maxSpeed=%.2f mono=%s drop_tx=%llu drop_rx=%llu pings=%lld tcp=%s\n",
                slot, k.id, k.x, k.z, snap_tick, snap_rx, nk, moved, max_speed,
                (mono && snap_rx > 0) ? "ok" : "NO", drop_tx, drop_rx, pings_rx,
                tcp_dead ? "closed" : "ok");
    std::fflush(stdout);
    net_shutdown();
    return ok ? 0 : 3;
}
