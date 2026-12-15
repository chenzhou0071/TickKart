// Task 10/11 C++ bot（Windows/POSIX 通用）。
// 常规模式（默认）：TCP login → join_room → ready → 等 race_start（带 slot）→
//       UDP HELLO → 30Hz INPUT（恒定油门）→ 收 SNAPSHOT → 每秒打印己方车位姿 → 到时退出。
// KCP 测试模式（--kcp-test N）：TCP login → UDP HELLO → ch=1 KCP 发 N 条 PING
//       期待服务端回反转字节的 PONG，校验按序不重不漏后退出（不进房）。
// 用法：tickkart_bot --room k1 --throttle 1 --seconds 5
//       或：tickkart_bot --kcp-test 100 --loss 0.3 --delay 100
//       可选：--host 127.0.0.1（TCP）--udp-host X（默认同 host）--tcp-port 9001 --name bot
#include "kcp_client.h"
#include "net.h"
#include "simcore/protocol.h"
#include "simcore/sim.h"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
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
    double seconds = 5.0;
    int kcp_test = 0;    // >0：KCP 事件回环测试条数（跳过房间流程）
    double loss = 0.0;   // KCP 测试：出/入双向丢包率模拟
    int delay_ms = 0;    // KCP 测试：出/入双向延迟模拟（ms）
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

bool tcp_wait_type(TcpConn& t, const char* typ, std::string& out) {
    std::string body;
    while (tcp_recv_json(t, body)) {
        if (body_has_type(body, typ)) {
            out = body;
            return true;
        }
        // 其它推送（room_state/countdown/...）忽略
    }
    return false;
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
        UdpSock udp;
        if (!udp.open()) return 1;
        uint8_t hello[32];
        int hn = tc_encode_header(hello, (int)sizeof(hello), TC_CH_UNRELIABLE, 0, 0, th);
        hello[hn++] = TC_MSG_HELLO;
        udp.send_to(hello, hn, a.udp_host.c_str(), (uint16_t)udp_port);
        std::this_thread::sleep_for(std::chrono::milliseconds(30));  // 等 HELLO 在服务端绑定地址
        bool ok = kcp_loopback_test(udp, a.udp_host.c_str(), (uint16_t)udp_port, th, a.kcp_test, a.loss,
                                    a.delay_ms);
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
    int hn = tc_encode_header(pkt, (int)sizeof(pkt), TC_CH_UNRELIABLE, 0, 0, th);
    pkt[hn++] = TC_MSG_HELLO;
    udp.send_to(pkt, hn, a.udp_host.c_str(), (uint16_t)udp_port);

    uint8_t thr_u8 = (uint8_t)(std::clamp(a.throttle, 0.0, 1.0) * 255.0 + 0.5);
    uint32_t seq = 0, ack = 0, snap_tick = 0;
    KartState karts[64] = {};
    int nk = 0, snap_rx = 0;
    bool mono = true;
    double last_z = -1e9;

    using clock = std::chrono::steady_clock;
    auto t0 = clock::now();
    auto next_send = t0;
    auto next_print = t0 + std::chrono::seconds(1);
    int sec = 0;

    while (true) {
        auto now = clock::now();
        double el = std::chrono::duration<double>(now - t0).count();
        if (el >= a.seconds) break;

        // 30Hz 上行 INPUT：count=1，恒定油门 thr_u8
        if (now >= next_send) {
            ++seq;
            uint32_t tk = seq;
            int8_t st = 0;
            uint8_t brk_u8 = 0, btn_u8 = 0;
            int hn2 = tc_encode_header(pkt, (int)sizeof(pkt), TC_CH_UNRELIABLE, seq, ack, th);
            pkt[hn2++] = TC_MSG_INPUT;
            int bn = tc_encode_input(pkt + hn2, (int)sizeof(pkt) - hn2, &tk, &st, &thr_u8, &brk_u8, &btn_u8, 1);
            if (bn > 0) udp.send_to(pkt, hn2 + bn, a.udp_host.c_str(), (uint16_t)udp_port);
            next_send += std::chrono::microseconds(33333);  // 30Hz
        }

        // 收快照（最多等 5ms，不卡发送节拍）
        uint8_t rbuf[600];
        int rn = udp.recv_from(rbuf, (int)sizeof(rbuf), 5);
        if (rn > 0) {
            uint8_t ch = 0;
            uint32_t sseq = 0, sack = 0, sth = 0;
            int h = tc_decode_header(rbuf, rn, &ch, &sseq, &sack, &sth);
            if (h == TC_HEADER_SIZE && ch == TC_CH_UNRELIABLE && sth == th && rn > h && rbuf[h] == TC_MSG_SNAPSHOT) {
                KartState ks[64];
                uint32_t tick = 0;
                int n = 0;
                if (tc_decode_snapshot(rbuf + h + 1, rn - h - 1, &tick, ks, &n) > 0) {
                    snap_tick = tick;
                    ack = sseq;  // 回执最新快照的包序号
                    nk = n;
                    std::memcpy(karts, ks, sizeof(KartState) * (size_t)n);
                    ++snap_rx;
                }
            }
        }

        // 每秒打印一次己方车位姿
        if (now >= next_print) {
            int idx = (slot >= 0 && slot < nk) ? slot : 0;
            const KartState& k = karts[idx];
            if (nk > 0) {
                if (k.z + 1e-3 < last_z) mono = false;  // 非降（满油 5s 会顶到 z=60 墙后保持）
                last_z = k.z;
            }
            ++sec;
            std::printf("t=%ds tick=%u slot=%d id=%u x=%.3f z=%.3f speed=%.3f snaps=%d mono=%s\n",
                        sec, snap_tick, slot, k.id, k.x, k.z, k.speed, snap_rx, (mono && snap_rx > 0) ? "ok" : "NO");
            std::fflush(stdout);
            next_print += std::chrono::seconds(1);
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    int idx = (slot >= 0 && slot < nk) ? slot : 0;
    const KartState& k = karts[idx];
    bool ok = snap_rx > 0 && mono;
    std::printf("BOT_DONE slot=%d id=%u x=%.3f z=%.3f tick=%u snaps=%d mono=%s\n",
                slot, k.id, k.x, k.z, snap_tick, snap_rx, ok ? "ok" : "NO");
    std::fflush(stdout);
    net_shutdown();
    return ok ? 0 : 3;
}
