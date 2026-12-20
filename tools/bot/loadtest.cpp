// Task 14 压测 bot：N 房间 × M bot 单进程多线程（默认 10 房 × 4 bot）。
// 每个 bot 走完整流程：TCP login → join_room → ready → race_start(slot) →
//   UDP HELLO → 30Hz INPUT（最近 5 帧冗余、固定转向 + 满油）→ 收 SNAPSHOT 统计
//   （快照数 / 丢 tick / 快照间隔 / RTT 估计 / 本车位移动距离）。
// 主线程每 --progress 秒打印聚合进度；全部结束后打印 LOADTEST_DONE。
// 用法：tickkart_loadtest --rooms 10 --bots-per-room 4 --seconds 600 --host 127.0.0.1 --udp-host <WSL IP>
// 可选：--tcp-port 9001 --steer 0.45 --progress 10 --base-key <前缀>（默认自动加时间戳避免房间冲突）
// 心跳（规格 §5.3/§5.5）：每 bot 比赛循环内非阻塞处理 TCP ping 并回 pong；若 TCP 被服务端断开则该 bot 计失败（tcp_closed）。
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
#include <ctime>
#include <string>
#include <thread>
#include <vector>

namespace {

struct Args {
    std::string host = "127.0.0.1";  // TCP 控制面
    std::string udp_host;            // UDP 地址；空 = 同 host
    std::string base_key;            // 房间前缀；空 = 自动 lt<时间戳>
    int tcp_port = 9001;
    int rooms = 10;
    int bots_per_room = 4;
    double seconds = 600.0;
    double steer = 0.45;    // 每个 bot 相同转向（0.45 满油可在 60×60 场地内画圈约 10.5s 一圈）
    double progress_s = 10.0;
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
        if (k == "--host") a.host = next("--host");
        else if (k == "--udp-host") a.udp_host = next("--udp-host");
        else if (k == "--tcp-port") a.tcp_port = std::atoi(next("--tcp-port"));
        else if (k == "--rooms") a.rooms = std::atoi(next("--rooms"));
        else if (k == "--bots-per-room") a.bots_per_room = std::atoi(next("--bots-per-room"));
        else if (k == "--seconds") a.seconds = std::atof(next("--seconds"));
        else if (k == "--steer") a.steer = std::atof(next("--steer"));
        else if (k == "--progress") a.progress_s = std::atof(next("--progress"));
        else if (k == "--base-key") a.base_key = next("--base-key");
        else {
            std::fprintf(stderr, "unknown arg: %s\n", k.c_str());
            std::exit(2);
        }
    }
    if (a.udp_host.empty()) a.udp_host = a.host;
    if (a.base_key.empty()) {
        char buf[32];
        std::snprintf(buf, sizeof(buf), "lt%ld", (long)(std::time(nullptr) % 1000000L));
        a.base_key = buf;
    }
    if (a.rooms <= 0 || a.bots_per_room < 2 || a.seconds <= 0.0) {
        std::fprintf(stderr, "invalid args: rooms>0, bots-per-room>=2, seconds>0 required\n");
        std::exit(2);
    }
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

std::string json_str(const std::string& body, const char* key) {
    std::string pat = std::string("\"") + key + "\":\"";
    size_t p = body.find(pat);
    if (p == std::string::npos) return "";
    p += pat.size();
    size_t e = body.find('"', p);
    if (e == std::string::npos) return "";
    return body.substr(p, e - p);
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

// 等指定 type 消息；收到 error 时把 code 写入 err 并返回 false；其它推送忽略
bool tcp_wait_type(TcpConn& t, const char* typ, std::string& out, std::string& err) {
    std::string body;
    while (tcp_recv_json(t, body)) {
        if (body_has_type(body, "ping")) {
            if (!tcp_send_json(t, tcp_pong_body(body))) break;
            continue;
        }
        if (body_has_type(body, typ)) {
            out = body;
            return true;
        }
        if (body_has_type(body, "error")) {
            err = "error:" + json_str(body, "code");
            return false;
        }
    }
    err = "tcp closed/timeout";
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

struct BotResult {
    int room = 0;
    int bot = 0;
    int pid = -1;
    int slot = -1;
    bool raced = false;
    bool ok = false;
    long long snaps = 0;
    long long tx_pkts = 0;
    long long tx_bytes = 0;
    long long rx_pkts = 0;
    long long rx_bytes = 0;
    long long missed = 0;
    long long dup = 0;
    long long reorder = 0;
    long long pings_rx = 0;
    int karts = 0;
    double max_gap_ms = 0.0;
    double rtt_ms = 0.0;
    double moved_m = 0.0;
    double max_speed = 0.0;
    std::string err;
};

struct SharedStats {
    std::atomic<int> active{0};
    std::atomic<int> raced{0};
    std::atomic<int> done{0};
    std::atomic<int> ok{0};
    std::atomic<int> errors{0};
    std::atomic<long long> tx_pkts{0};
    std::atomic<long long> tx_bytes{0};
    std::atomic<long long> rx_pkts{0};
    std::atomic<long long> rx_bytes{0};
    std::atomic<long long> snaps{0};
    std::atomic<long long> missed{0};
    std::atomic<long long> rtt_sum_us{0};
    std::atomic<long long> rtt_count{0};
    std::atomic<long long> pings_rx{0};

    static void add(std::atomic<long long>& a, long long v) { a.fetch_add(v, std::memory_order_relaxed); }
};

void run_bot(const Args& a, int room, int bot, BotResult& r, SharedStats& sh) {
    using clock = std::chrono::steady_clock;
    sh.active.fetch_add(1, std::memory_order_relaxed);
    struct Finish {
        SharedStats& sh;
        ~Finish() {
            sh.active.fetch_sub(1, std::memory_order_relaxed);
            sh.done.fetch_add(1, std::memory_order_relaxed);
        }
    } finish{sh};

    r.room = room;
    r.bot = bot;
    const std::string name = a.base_key + "_r" + std::to_string(room) + "_b" + std::to_string(bot);
    const std::string room_key = a.base_key + "_" + std::to_string(room);

    // ---- TCP 控制面 ----
    TcpConn tcp;
    if (!tcp.connect(a.host.c_str(), (uint16_t)a.tcp_port)) {
        r.err = "tcp_connect";
        sh.errors.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    tcp.set_recv_timeout_ms(20000);
    if (!tcp_send_json(tcp, "{\"type\":\"login\",\"name\":\"" + name + "\"}")) {
        r.err = "login_send";
        sh.errors.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    std::string msg, err;
    if (!tcp_wait_type(tcp, "session", msg, err)) {
        r.err = "login:" + err;
        sh.errors.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    long long token_ll = json_int(msg, "token");
    int udp_port = (int)json_int(msg, "udp_port");
    r.pid = (int)json_int(msg, "player_id");
    if (token_ll < 0 || udp_port <= 0) {
        r.err = "bad_session";
        sh.errors.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    uint32_t th = (uint32_t)((unsigned long long)token_ll & 0xFFFFFFFFull);

    if (!tcp_send_json(tcp, "{\"type\":\"join_room\",\"key\":\"" + room_key + "\"}")) {
        r.err = "join_send";
        sh.errors.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (!tcp_wait_type(tcp, "room_joined", msg, err)) {
        r.err = "join:" + err;
        sh.errors.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (!tcp_send_json(tcp, "{\"type\":\"ready\"}")) {
        r.err = "ready_send";
        sh.errors.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (!tcp_wait_type(tcp, "race_start", msg, err)) {
        r.err = "race:" + err;
        sh.errors.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    r.slot = (int)json_int(msg, "slot", -1);
    r.raced = true;
    sh.raced.fetch_add(1, std::memory_order_relaxed);

    // ---- UDP 实时面 ----
    UdpSock udp;
    if (!udp.open()) {
        r.err = "udp_open";
        sh.errors.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    uint8_t pkt[600];
    int hn0 = tc_encode_header(pkt, (int)sizeof(pkt), TC_CH_UNRELIABLE, 0, 0, th);
    pkt[hn0++] = TC_MSG_HELLO;
    udp.send_to(pkt, hn0, a.udp_host.c_str(), (uint16_t)udp_port);

    const int8_t steer_i8 = (int8_t)std::lround(std::clamp(a.steer, -1.0, 1.0) * 127.0);
    uint32_t seq = 0, last_snap_seq = 0;
    uint32_t input_tick = 0;

    // 发送时间戳环形表：用于快照头 ack（服务端最近收到的上行 seq）估算 RTT
    clock::time_point sent_at[256];
    uint32_t sent_seq[256] = {};
    bool sent_valid[256] = {};
    double rtt_ema_ms = 0.0;

    uint32_t prev_tick = 0;
    clock::time_point last_snap_at;
    bool have_snap_at = false;
    bool have_pos = false;
    double prev_x = 0.0, prev_z = 0.0;

    auto t0 = clock::now();
    auto next_send = t0;
    auto next_hello = t0 + std::chrono::milliseconds(150);
    bool saw_snap = false;
    long long pings_rx = 0;
    bool tcp_dead = false;

    while (true) {
        auto now = clock::now();
        double el = std::chrono::duration<double>(now - t0).count();
        if (el >= a.seconds) break;

        // 30Hz INPUT：最近 5 帧冗余（旧→新，最后一帧最新）
        if (now >= next_send) {
            ++seq;
            ++input_tick;
            int cnt = input_tick < 5 ? (int)input_tick : 5;
            uint32_t ticks[5];
            int8_t steers[5];
            uint8_t thrs[5], brks[5], btns[5];
            for (int i = 0; i < cnt; ++i) {
                ticks[i] = input_tick - (uint32_t)(cnt - 1 - i);
                steers[i] = steer_i8;
                thrs[i] = 255;
                brks[i] = 0;
                btns[i] = 0;
            }
            int hn = tc_encode_header(pkt, (int)sizeof(pkt), TC_CH_UNRELIABLE, seq, last_snap_seq, th);
            pkt[hn++] = TC_MSG_INPUT;
            int bn = tc_encode_input(pkt + hn, (int)sizeof(pkt) - hn, ticks, steers, thrs, brks, btns, cnt);
            if (bn > 0) {
                int total = hn + bn;
                udp.send_to(pkt, total, a.udp_host.c_str(), (uint16_t)udp_port);
                ++r.tx_pkts;
                r.tx_bytes += total;
                SharedStats::add(sh.tx_pkts, 1);
                SharedStats::add(sh.tx_bytes, total);
                int si = (int)(seq & 255u);
                sent_at[si] = now;
                sent_seq[si] = seq;
                sent_valid[si] = true;
            }
            next_send += std::chrono::microseconds(33333);
            if (now - next_send > std::chrono::milliseconds(100)) next_send = now + std::chrono::microseconds(33333);
        }

        // 首个快照前周期重发 HELLO（与 Unity 客户端一致）
        if (!saw_snap && now >= next_hello) {
            int hn = tc_encode_header(pkt, (int)sizeof(pkt), TC_CH_UNRELIABLE, 0, 0, th);
            pkt[hn++] = TC_MSG_HELLO;
            udp.send_to(pkt, hn, a.udp_host.c_str(), (uint16_t)udp_port);
            next_hello = now + std::chrono::milliseconds(150);
        }

        // 收快照（非阻塞全部排空）
        uint8_t rbuf[600];
        for (int guard = 0; guard < 32; ++guard) {
            int rn = udp.recv_from(rbuf, (int)sizeof(rbuf), 0);
            if (rn <= 0) break;
            uint8_t ch = 0;
            uint32_t sseq = 0, sack = 0, sth = 0;
            int h = tc_decode_header(rbuf, rn, &ch, &sseq, &sack, &sth);
            if (h != TC_HEADER_SIZE || ch != TC_CH_UNRELIABLE || sth != th || rn <= h || rbuf[h] != TC_MSG_SNAPSHOT)
                continue;
            SnapshotKart ks[64];
            SnapshotMissile ms[TC_ITEM_MAX_MISSILES];
            SnapshotBanana bn[TC_ITEM_MAX_BANANAS];
            uint32_t tick = 0;
            uint16_t box_mask = 0;
            int n = 64, nm = TC_ITEM_MAX_MISSILES, nb = TC_ITEM_MAX_BANANAS;
            if (tc_decode_snapshot(rbuf + h + 1, rn - h - 1, &tick, ks, &n, &box_mask, ms, &nm, bn, &nb) <= 0)
                continue;
            saw_snap = true;
            last_snap_seq = sseq;
            ++r.rx_pkts;
            r.rx_bytes += rn;
            ++r.snaps;
            SharedStats::add(sh.rx_pkts, 1);
            SharedStats::add(sh.rx_bytes, rn);
            SharedStats::add(sh.snaps, 1);
            r.karts = n;

            if (prev_tick > 0) {
                if (tick > prev_tick + 1) {
                    long long miss = (long long)tick - (long long)prev_tick - 1;
                    r.missed += miss;
                    SharedStats::add(sh.missed, miss);
                } else if (tick == prev_tick) {
                    ++r.dup;
                } else {
                    ++r.reorder;
                }
            }
            prev_tick = tick;

            if (have_snap_at) {
                double gap = std::chrono::duration<double, std::milli>(now - last_snap_at).count();
                if (gap > r.max_gap_ms) r.max_gap_ms = gap;
            }
            last_snap_at = now;
            have_snap_at = true;

            // RTT：快照头 ack = 服务端最近收到的上行 seq
            if (sack != 0) {
                int ai = (int)(sack & 255u);
                if (sent_valid[ai] && sent_seq[ai] == sack) {
                    double us = std::chrono::duration<double, std::micro>(now - sent_at[ai]).count();
                    if (us >= 0.0 && us < 2.0e6) {
                        double ms = us / 1000.0;
                        rtt_ema_ms = (rtt_ema_ms <= 0.0) ? ms : (0.9 * rtt_ema_ms + 0.1 * ms);
                        SharedStats::add(sh.rtt_sum_us, (long long)us);
                        SharedStats::add(sh.rtt_count, 1);
                    }
                }
            }

            // 本车位运动统计
            const SnapshotKart* self = nullptr;
            for (int i = 0; i < n; ++i) {
                if (ks[i].id == r.slot) {
                    self = &ks[i];
                    break;
                }
            }
            if (self) {
                if (have_pos) r.moved_m += std::hypot(self->x - prev_x, self->z - prev_z);
                prev_x = self->x;
                prev_z = self->z;
                have_pos = true;
                if (self->speed > r.max_speed) r.max_speed = self->speed;
            }
        }
        // 控制面心跳：每轮非阻塞检查 TCP 并回 pong（否则 15s 后被服务端断开暂离）
        if (!tcp_dead && !tcp_service(tcp, &pings_rx)) tcp_dead = true;
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    r.rtt_ms = rtt_ema_ms;
    r.pings_rx = pings_rx;
    SharedStats::add(sh.pings_rx, pings_rx);
    if (tcp_dead && r.err.empty()) {
        r.err = "tcp_closed";
    }
    r.ok = r.raced && r.snaps > 0 && r.moved_m > 1.0 && !tcp_dead;
    if (!r.ok && r.err.empty()) {
        r.err = r.snaps <= 0 ? "no_snapshots" : "not_moved";
    }
    if (r.ok) {
        sh.ok.fetch_add(1, std::memory_order_relaxed);
    } else {
        sh.errors.fetch_add(1, std::memory_order_relaxed);
    }
}

}  // namespace

int main(int argc, char** argv) {
    Args a = parse_args(argc, argv);
    if (!net_init()) {
        std::fprintf(stderr, "net_init failed\n");
        return 1;
    }

    const int total = a.rooms * a.bots_per_room;
    std::vector<BotResult> results((size_t)total);
    SharedStats sh;
    std::vector<std::thread> threads;
    threads.reserve((size_t)total);

    std::printf("LOADTEST_START rooms=%d bots_per_room=%d bots=%d seconds=%.1f host=%s udp_host=%s tcp_port=%d base_key=%s steer=%.2f\n",
                a.rooms, a.bots_per_room, total, a.seconds, a.host.c_str(), a.udp_host.c_str(), a.tcp_port,
                a.base_key.c_str(), a.steer);
    std::fflush(stdout);

    using clock = std::chrono::steady_clock;
    auto g0 = clock::now();
    for (int room = 0; room < a.rooms; ++room) {
        for (int bot = 0; bot < a.bots_per_room; ++bot) {
            int idx = room * a.bots_per_room + bot;
            threads.emplace_back(run_bot, std::cref(a), room, bot, std::ref(results[(size_t)idx]), std::ref(sh));
            std::this_thread::sleep_for(std::chrono::milliseconds(8));  // 错开 TCP 建连/进房
        }
    }

    long long last_snaps = 0, last_tx = 0, last_rx = 0;
    double last_el = 0.0;
    auto next_progress = g0 + std::chrono::duration_cast<clock::duration>(std::chrono::duration<double>(a.progress_s));
    while (sh.done.load(std::memory_order_relaxed) < total) {
        std::this_thread::sleep_for(std::chrono::milliseconds(200));
        auto now = clock::now();
        if (now < next_progress) continue;
        double el = std::chrono::duration<double>(now - g0).count();
        long long snaps = sh.snaps.load(std::memory_order_relaxed);
        long long tx = sh.tx_bytes.load(std::memory_order_relaxed);
        long long rx = sh.rx_bytes.load(std::memory_order_relaxed);
        double dt = el - last_el;
        double rate = dt > 0.0 ? (double)(snaps - last_snaps) / dt : 0.0;
        double mbps = el > 0.0 ? (double)(tx + rx) * 8.0 / el / 1e6 : 0.0;
        std::printf("LOADTEST_PROGRESS t=%.1fs active=%d raced=%d/%d done=%d/%d snaps=%lld rate=%.1f/s tx=%.2fMB rx=%.2fMB bw=%.3fMbps missed=%lld errors=%d\n",
                    el, sh.active.load(std::memory_order_relaxed), sh.raced.load(std::memory_order_relaxed), total,
                    sh.done.load(std::memory_order_relaxed), total, snaps, rate, (double)tx / 1e6, (double)rx / 1e6,
                    mbps, sh.missed.load(std::memory_order_relaxed), sh.errors.load(std::memory_order_relaxed));
        std::fflush(stdout);
        last_snaps = snaps;
        last_tx = tx;
        last_rx = rx;
        last_el = el;
        next_progress = now + std::chrono::duration_cast<clock::duration>(std::chrono::duration<double>(a.progress_s));
    }
    for (auto& t : threads) t.join();

    double el = std::chrono::duration<double>(clock::now() - g0).count();
    int raced = 0, ok = 0, errors = 0, full_room = 0;
    double moved_min = 1e18, max_gap = 0.0;
    long long snaps = sh.snaps.load(), tx_bytes = sh.tx_bytes.load(), rx_bytes = sh.rx_bytes.load();
    long long tx_pkts = sh.tx_pkts.load(), rx_pkts = sh.rx_pkts.load(), missed = sh.missed.load();
    long long rtt_sum = sh.rtt_sum_us.load(), rtt_cnt = sh.rtt_count.load();
    long long pings_rx = sh.pings_rx.load();
    int fail_printed = 0;
    for (const BotResult& r : results) {
        if (r.raced) {
            ++raced;
            if (r.karts == a.bots_per_room && r.snaps > 0) ++full_room;
            if (r.moved_m < moved_min) moved_min = r.moved_m;
            if (r.max_gap_ms > max_gap) max_gap = r.max_gap_ms;
        }
        if (r.ok) {
            ++ok;
        } else {
            ++errors;
            if (fail_printed < 5 && r.err != "no_snapshots" && r.err != "not_moved") {
                std::printf("LOADTEST_FAIL room=%d bot=%d err=%s\n", r.room, r.bot, r.err.c_str());
                ++fail_printed;
            }
        }
    }
    if (moved_min > 1e17) moved_min = 0.0;
    double rtt_ms = rtt_cnt > 0 ? (double)rtt_sum / (double)rtt_cnt / 1000.0 : 0.0;
    double mbps = el > 0.0 ? (double)(tx_bytes + rx_bytes) * 8.0 / el / 1e6 : 0.0;
    std::printf("LOADTEST_DONE rooms=%d bots=%d raced=%d ok=%d errors=%d seconds=%.1f elapsed=%.1fs snaps=%lld rate=%.1f/s tx_pkts=%lld rx_pkts=%lld tx_bytes=%lld rx_bytes=%lld bw=%.3fMbps missed_ticks=%lld rtt_ms=%.2f max_gap_ms=%.1f moved_min_m=%.2f full_room=%d/%d pings_rx=%lld\n",
                a.rooms, total, raced, ok, errors, a.seconds, el, snaps, el > 0.0 ? (double)snaps / el : 0.0,
                tx_pkts, rx_pkts, tx_bytes, rx_bytes, mbps, missed, rtt_ms, max_gap, moved_min, full_room, total,
                pings_rx);
    std::fflush(stdout);
    net_shutdown();
    return (errors == 0 && ok == total && raced == total) ? 0 : 1;
}
