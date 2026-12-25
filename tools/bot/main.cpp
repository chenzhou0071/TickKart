// S2/S3/S4 C++ bot（Windows/POSIX 通用）。
// 常规模式（默认）：TCP login → join_room → ready → 等 race_start（带 slot/timeout_s）→
//       UDP HELLO → 30Hz INPUT（最近 5 帧冗余，tick=预计服务器将消费的 tick；恒定油门/转向，或
//       --autopilot track 赛道纯追踪 + 自动用道具）→
//       收 v4 SNAPSHOT（布局同 v3：31B 车体 + box_mask/missiles/bananas）→ ch=1 KCP 收 12B 道具事件并校验 seq 连续性 →
//       每秒打印己方车位姿/圈数/名次 → 收到 race_end 打印名次并退出（未收到则到 --seconds 打印 BOT_DONE）。
//       --rounds N（默认 1）：N>1 或 0（无限到 --seconds）时 race_end 后不退出，等 room_state(Ready)
//       自动发 ready、等新 race_start 后重置本局状态续局；UDP 包头 seq 与 HELLO 绑定跨局保持。
//       结束前打印 KCP_EVT_OK/KCP_EVT_FAIL（FAIL 即使收到 race_end 也退出 3）。
//       --loss/--delay 在普通模式同样生效（出/入 UDP 包丢包与固定延迟，HELLO 不模拟）。
// KCP 测试模式（--kcp-test N）：TCP login → UDP HELLO → ch=1 KCP 发 N 条 PING
//       期待服务端回反转字节的 PONG，校验按序不重不漏后退出（不进房）。
// 用法：tickkart_bot --room k1 --throttle 1 --seconds 5 [--steer 0.45]
//       或：tickkart_bot --autopilot track --room s2 --seconds 300 --name bot1 [--track shared/tracks/track01.json] [--rounds 2]
//       或：tickkart_bot --kcp-test 100 --loss 0.3 --delay 100
//       可选：--host 127.0.0.1（TCP）--udp-host X（默认同 host）--tcp-port 9001 --name bot
// 心跳：全程收到 TCP ping 即回 pong；kcp-test 期间由后台线程维持。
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
#include <fstream>
#include <iterator>
#include <random>
#include <string>
#include <thread>
#include <vector>

namespace {

constexpr double kPi = 3.14159265358979323846;

struct Args {
    std::string host = "127.0.0.1";  // TCP 控制面地址
    std::string udp_host;            // UDP 地址；空 = 同 host
    std::string room = "k1";
    std::string name = "bot";
    std::string autopilot;           // ""=恒定输入；"track"=赛道纯追踪
    std::string track_path = "shared/tracks/track01.json";
    int tcp_port = 9001;
    double throttle = 1.0;
    double steer = 0.0;    // 非 autopilot：恒定归一化转向；autopilot：追踪增益（>0.05 生效，默认 2.5）
    double seconds = 5.0;
    int kcp_test = 0;      // >0：KCP 事件回环测试条数（跳过房间流程）
    double loss = 0.0;     // 出/入双向 UDP 丢包率模拟（0..1）
    int delay_ms = 0;      // 出/入双向 UDP 延迟模拟（ms）
    std::string finish_action = "spectate";  // 自己完赛后自动发送的选择：spectate|none
    long rounds = 1;  // 1=单局（默认）；>1=自动续局到 N 局；0=无限到 --seconds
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
        else if (k == "--autopilot") a.autopilot = next("--autopilot");
        else if (k == "--track") a.track_path = next("--track");
        else if (k == "--kcp-test") a.kcp_test = std::atoi(next("--kcp-test"));
        else if (k == "--loss") a.loss = std::atof(next("--loss"));
        else if (k == "--delay") a.delay_ms = std::atoi(next("--delay"));
        else if (k == "--finish-action") a.finish_action = next("--finish-action");
        else if (k == "--rounds") {
            const char* v = next("--rounds");
            char* endp = nullptr;
            long r = std::strtol(v, &endp, 10);
            if (endp == v || *endp != '\0' || r < 0) {
                std::fprintf(stderr, "invalid --rounds: %s\n", v);
                std::exit(2);
            }
            a.rounds = r;
        }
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

double json_num(const std::string& body, const char* key, double def = -1.0) {
    std::string pat = std::string("\"") + key + "\":";
    size_t p = body.find(pat);
    if (p == std::string::npos) return def;
    p += pat.size();
    // track01.json 为缩进格式（"length": 1001.06），跳过冒号后的空白
    while (p < body.size() && (body[p] == ' ' || body[p] == '\t' || body[p] == '\r' || body[p] == '\n')) ++p;
    size_t start = p;
    if (p < body.size() && (body[p] == '-' || body[p] == '+')) ++p;
    bool any = false;
    while (p < body.size()) {
        char c = body[p];
        if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E') {
            any = true;
            ++p;
        } else if ((c == '-' || c == '+') && p > start && (body[p - 1] == 'e' || body[p - 1] == 'E')) {
            ++p;
        } else {
            break;
        }
    }
    if (!any) return def;
    return std::atof(body.substr(start, p - start).c_str());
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

// 心跳（规格 5.3/5.5）：服务端每 5s 发 ping，必须回 pong；15s 无 pong 会被断开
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

// ---- 比赛事件统计（S2）----
struct RaceEvents {
    int lap_events = 0;
    int finish_events = 0;
    int rank_changes = 0;
    bool race_end = false;
    bool kicked = false;
    std::string reason;
    long long race_time_ms = -1;
    long long my_rank = -1;
    long long my_laps = -1;
    long long my_time_ms = -1;
    bool my_finished = false;
    bool self_finished = false;      // 收到自己的 finish 事件
    bool finish_action_sent = false; // 已发送 finish_action
    long long finish_rank = -1;
    long long finish_time_ms = -1;
    // 多局续局：tcp_poll 捕获 room_state(Ready) 与 race_start（新局 slot/spectator/timeout_s）
    bool room_ready = false;
    bool has_race_start = false;
    long long rs_slot = -1;
    long long rs_timeout_s = 0;
    bool rs_spectator = false;
};

bool parse_result_for(const std::string& body, int pid, RaceEvents& ev) {
    size_t rp = body.find("\"results\"");
    if (rp == std::string::npos) return false;
    size_t lb = body.find('[', rp);
    if (lb == std::string::npos) return false;
    size_t p = lb + 1;
    while (true) {
        while (p < body.size() && (body[p] == ' ' || body[p] == ',' || body[p] == '\n')) ++p;
        if (p >= body.size() || body[p] == ']') break;
        if (body[p] != '{') break;
        size_t oe = body.find('}', p);
        if (oe == std::string::npos) break;
        std::string obj = body.substr(p, oe - p + 1);
        if (json_int(obj, "id", -1) == pid) {
            ev.my_rank = json_int(obj, "rank", -1);
            ev.my_laps = json_int(obj, "laps", -1);
            ev.my_time_ms = json_int(obj, "time_ms", -1);
            ev.my_finished = obj.find("\"finished\":true") != std::string::npos;
            return true;
        }
        p = oe + 1;
    }
    return false;
}

// 非阻塞处理 TCP 控制面：ping 回 pong；收集 lap/finish/rank_change/race_end/room_kicked
bool tcp_poll(TcpConn& t, long long* pings_rx, RaceEvents* ev, int player_id) {
    while (t.readable(0)) {
        std::string body;
        if (!tcp_recv_json(t, body)) return false;
        if (body_has_type(body, "ping")) {
            if (!tcp_send_json(t, tcp_pong_body(body))) return false;
            if (pings_rx) ++*pings_rx;
        } else if (ev) {
            if (body_has_type(body, "lap")) {
                ++ev->lap_events;
            } else if (body_has_type(body, "finish")) {
                ++ev->finish_events;
                if (json_int(body, "id", -1) == player_id) {
                    ev->self_finished = true;
                    ev->finish_rank = json_int(body, "rank", -1);
                    ev->finish_time_ms = json_int(body, "time_ms", -1);
                    std::printf("BOT_FINISH id=%d rank=%lld time_ms=%lld\n", player_id, ev->finish_rank,
                                ev->finish_time_ms);
                    std::fflush(stdout);
                }
            } else if (body_has_type(body, "rank_change")) {
                ++ev->rank_changes;
            } else if (body_has_type(body, "race_end")) {
                ev->race_end = true;
                ev->reason = json_str(body, "reason");
                ev->race_time_ms = json_int(body, "race_time_ms", -1);
                parse_result_for(body, player_id, *ev);
                std::printf("BOT_RACE_END reason=%s rank=%lld laps=%lld finished=%d time_ms=%lld race_time_ms=%lld lap_events=%d finish_events=%d rank_changes=%d\n",
                            ev->reason.c_str(), ev->my_rank, ev->my_laps, ev->my_finished ? 1 : 0,
                            ev->my_time_ms, ev->race_time_ms, ev->lap_events, ev->finish_events, ev->rank_changes);
                std::fflush(stdout);
            } else if (body_has_type(body, "room_kicked")) {
                ev->kicked = true;
                std::string rs = json_str(body, "reason");
                std::printf("BOT_KICKED reason=%s\n", rs.c_str());
                std::fflush(stdout);
            } else if (body_has_type(body, "room_state")) {
                if (json_str(body, "state") == "Ready") ev->room_ready = true;
            } else if (body_has_type(body, "race_start")) {
                // 多局续局：保存新 race_start 的 slot/spectator/timeout_s（首局仍由 tcp_wait_type 捕获）
                ev->has_race_start = true;
                ev->rs_slot = json_int(body, "slot", 0);
                ev->rs_timeout_s = json_int(body, "timeout_s", 0);
                ev->rs_spectator = body.find("\"spectator\":true") != std::string::npos;
            }
        }
    }
    return true;
}

// 兼容 kcp-test 后台线程调用（只回 pong）
bool tcp_service(TcpConn& t, long long* pings_rx = nullptr) {
    return tcp_poll(t, pings_rx, nullptr, 0);
}

// ---- 赛道读取（仅需 points 的 x/z/s 与 length）与纯追踪 ----
struct TrackData {
    double length = 0.0;
    std::vector<double> x, z, s;
};

bool load_track(const std::string& path, TrackData& out) {
    std::ifstream f(path.c_str(), std::ios::binary);
    if (!f) return false;
    std::string body((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    out.length = json_num(body, "length", -1.0);
    size_t p = body.find("\"points\"");
    if (p == std::string::npos) return false;
    p = body.find('[', p);
    if (p == std::string::npos) return false;
    ++p;
    while (true) {
        size_t lb = body.find('{', p);
        if (lb == std::string::npos) return false;
        size_t rb = body.find('}', lb);
        if (rb == std::string::npos) return false;
        std::string obj = body.substr(lb, rb - lb + 1);
        out.x.push_back(json_num(obj, "x", 0.0));
        out.z.push_back(json_num(obj, "z", 0.0));
        out.s.push_back(json_num(obj, "s", 0.0));
        size_t q = rb + 1;
        while (q < body.size() && (body[q] == ' ' || body[q] == '\n' || body[q] == '\r' || body[q] == '\t' || body[q] == ',')) ++q;
        if (q >= body.size() || body[q] == ']') break;
        p = q;
    }
    return out.x.size() >= 16 && out.length > 0.0;
}

bool load_track_candidates(const std::string& given, TrackData& out) {
    std::vector<std::string> cands{given};
    if (!given.empty() && given[0] != '/' && given[0] != '\\') {
        cands.push_back("../" + given);
        cands.push_back("../../" + given);
        cands.push_back("../../../" + given);
    }
    for (const auto& p : cands) {
        if (load_track(p, out)) return true;
    }
    return false;
}

struct Pursuit {
    const TrackData* tr = nullptr;
    int last_idx = 0;
    bool has_idx = false;
    double gain = 2.5;
    double lookahead = 8.0;
    double lane = 0.0;  // 车道偏移（米，右正）：按槽位奇偶取 -1.5/+1.5，避免同排车并线相撞

    void control(double x, double z, double yaw, double& steer, double& throttle, double& brake) {
        const int n = (int)tr->x.size();
        int best = last_idx;
        double best_d2 = 1e300;
        int lo = has_idx ? last_idx - 60 : 0;
        int hi = has_idx ? last_idx + 60 : n - 1;
        for (int k = lo; k <= hi; ++k) {
            int i = ((k % n) + n) % n;
            double dx = tr->x[i] - x, dz = tr->z[i] - z;
            double d2 = dx * dx + dz * dz;
            if (d2 < best_d2) {
                best_d2 = d2;
                best = i;
            }
        }
        last_idx = best;
        has_idx = true;
        int ti = best;
        double acc = 0.0;
        for (int k = 0; k < n; ++k) {
            int ni = (ti + 1) % n;
            double ds = tr->s[ni] - tr->s[ti];
            if (ds < 0.0) ds += tr->length;
            acc += ds;
            ti = ni;
            if (acc >= lookahead) break;
        }
        // 前视点沿中心线切线的右侧法线 (tz, -tx) 平移 lane 米得到车道目标点
        int ni = (ti + 1) % n;
        double tx = tr->x[ni] - tr->x[ti], tz = tr->z[ni] - tr->z[ti];
        double tl = std::hypot(tx, tz);
        if (tl > 1e-9) { tx /= tl; tz /= tl; } else { tx = 0.0; tz = 1.0; }
        double target_x = tr->x[ti] + tz * lane;
        double target_z = tr->z[ti] - tx * lane;
        double dx = target_x - x, dz = target_z - z;
        double err = std::atan2(dx, dz) - yaw;
        while (err > kPi) err -= 2.0 * kPi;
        while (err < -kPi) err += 2.0 * kPi;
        steer = std::clamp(err * gain, -1.0, 1.0);
        throttle = 1.0;
        brake = 0.0;
        if (std::fabs(err) > 0.7) {
            throttle = 0.0;
            brake = 0.25;
        }
    }
};

}  // namespace

int main(int argc, char** argv) {
    Args a = parse_args(argc, argv);
    if (a.finish_action != "spectate" && a.finish_action != "none") {
        std::fprintf(stderr, "unknown finish-action: %s\n", a.finish_action.c_str());
        return 2;
    }
    if (!net_init()) {
        std::fprintf(stderr, "net_init failed\n");
        return 1;
    }

    TrackData track;
    Pursuit pursuit;
    const bool auto_track = (a.autopilot == "track");
    if (auto_track) {
        if (!load_track_candidates(a.track_path, track)) {
            std::fprintf(stderr, "track load failed: %s\n", a.track_path.c_str());
            return 2;
        }
        pursuit.tr = &track;
        pursuit.gain = a.steer > 0.05 ? a.steer : 2.5;
        std::printf("BOT_TRACK points=%d length=%.2f gain=%.2f\n", (int)track.x.size(), track.length, pursuit.gain);
        std::fflush(stdout);
    } else if (!a.autopilot.empty()) {
        std::fprintf(stderr, "unknown autopilot: %s\n", a.autopilot.c_str());
        return 2;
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
        // ---- KCP 事件回环测试：登录 + HELLO 后直接测 ch=1，不进房 ----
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
    int slot = (int)json_int(race, "slot", 0);  // 槽位 = 快照里的 SnapshotKart.id
    long long timeout_s = json_int(race, "timeout_s", 0);
    bool spectator = race.find("\"spectator\":true") != std::string::npos;
    int round_no = 1;
    if (auto_track) pursuit.lane = slot >= 0 ? ((slot % 2 == 0) ? -1.5 : 1.5) : 0.0;  // 偶左/奇右车道
    std::printf("BOT_RACE_START round=%d slot=%d timeout_s=%lld spectator=%d lane=%.2f\n", round_no, slot,
                timeout_s, spectator ? 1 : 0, pursuit.lane);
    std::fflush(stdout);

    // ---- UDP 实时面 ----
    UdpSock udp;
    if (!udp.open()) return 1;
    uint8_t pkt[600];
    int hn0 = tc_encode_header(pkt, (int)sizeof(pkt), TC_CH_UNRELIABLE, 0, 0, th);
    pkt[hn0++] = TC_MSG_HELLO;
    udp.send_to(pkt, hn0, a.udp_host.c_str(), (uint16_t)udp_port);

    uint32_t seq = 0, ack = 0, snap_tick = 0;
    SnapshotKart karts[64] = {};
    int nk = 0, snap_rx = 0;
    bool mono = true;
    uint32_t last_snap_tick = 0;
    double moved = 0.0, prev_x = 0.0, prev_z = 0.0, max_speed = 0.0;
    bool have_pos = false;
    int self_laps = 0, self_rank = 0;
    RaceEvents ev;
    int auto_item_ticks = 0;       // autopilot 持有道具累计的输入帧数
    bool auto_item_pulse = false;  // 下一帧 INPUT 发单帧 Z 脉冲（buttons bit1）

    // 输入 tick 估算与最近 5 帧输入环（旧→新，最后一帧最新；tick=预计服务器将消费的 tick）
    uint32_t est_tick = 0;
    struct HistFrame {
        uint32_t tick;
        int8_t steer;
        uint8_t throttle, brake, buttons;
    };
    HistFrame hist[5] = {};
    int hist_len = 0;
    auto hist_push = [&](uint32_t tk, int8_t st, uint8_t thr, uint8_t brk, uint8_t btn) {
        if (hist_len > 0 && hist[hist_len - 1].tick == tk) {
            hist[hist_len - 1] = {tk, st, thr, brk, btn};
            return;
        }
        if (hist_len == 5) {
            for (int i = 1; i < 5; ++i) hist[i - 1] = hist[i];
            hist_len = 4;
        }
        hist[hist_len++] = {tk, st, thr, brk, btn};
    };
    // 多局状态：局间等待 / 跨局累计（round_no/rounds_done 见上）
    int rounds_done = 0;
    bool between_rounds = false;
    bool ready_sent = false;
    long kcp_total_events = 0, kcp_total_gaps = 0, kcp_total_dups = 0, kcp_total_bad = 0;
    unsigned kcp_total_last_seq = 0;
    bool kcp_any_fail = false;
    bool all_rounds_rank_ok = true;

    // 事件通道（Task 11）：HELLO 后建 KCP 会话，服务端经 ch=1 可靠下发 12B 事件
    int kcp_evt_count = 0, kcp_evt_gaps = 0, kcp_evt_dups = 0, kcp_evt_bad = 0;
    uint16_t kcp_evt_last_seq = 0;
    KcpClient kcp(th, [&](const std::string& msg) {
        if ((int)msg.size() != TC_EVENT_SIZE) {
            ++kcp_evt_bad;
            return;
        }
        TcEvent e;
        if (tc_decode_event((const uint8_t*)msg.data(), (int)msg.size(), &e) != TC_EVENT_SIZE || e.pad != 0) {
            ++kcp_evt_bad;
            return;
        }
        if (kcp_evt_count == 0) {
            if (e.seq != 1) ++kcp_evt_gaps;  // 首条事件 seq 必须从 1 开始
        } else if (e.seq == kcp_evt_last_seq) {
            ++kcp_evt_dups;
            return;
        } else if (e.seq != (uint16_t)(kcp_evt_last_seq % 65535 + 1)) {
            ++kcp_evt_gaps;
        }
        ++kcp_evt_count;
        kcp_evt_last_seq = e.seq;
    });
    kcp.set_nodelay(1, 10, 2, 1);
    kcp.set_wndsize(256, 256);

    auto handle_packet = [&](const uint8_t* data, int len) {
        uint8_t ch = 0;
        uint32_t sseq = 0, sack = 0, sth = 0;
        int h = tc_decode_header(data, len, &ch, &sseq, &sack, &sth);
        if (h != TC_HEADER_SIZE || sth != th || len <= h) return;
        if (ch == TC_CH_KCP) {  // ch=1：16B 头后直接是 KCP 包本体，完整消息进 on_msg，ACK 由 update 发出
            kcp.input((const char*)data + h, len - h);
            return;
        }
        if (ch != TC_CH_UNRELIABLE || data[h] != TC_MSG_SNAPSHOT) return;
        SnapshotKart ks[64];
        SnapshotMissile ms[TC_ITEM_MAX_MISSILES];
        SnapshotBanana bn[TC_ITEM_MAX_BANANAS];
        uint32_t tick = 0;
        uint16_t box_mask = 0;
        int n = 64, nm = TC_ITEM_MAX_MISSILES, nb = TC_ITEM_MAX_BANANAS;
        if (tc_decode_snapshot(data + h + 1, len - h - 1, &tick, ks, &n, &box_mask, ms, &nm, bn, &nb) <= 0)
            return;
        snap_tick = tick;
        // 快照对齐：输入 tick 领先服务器当前 tick 至少 lead 帧；
        // 无 RTT 估算时 rtt_ms=0 → lead=2（公式 clamp(floor(0.5*rtt_ms/(1000/30)+1e-6)+2, 2, 8)）
        const uint32_t lead = 2;
        if (est_tick < tick + lead) est_tick = tick + lead;
        ack = sseq;  // 回执最新快照的包序号
        nk = n;
        std::memcpy(karts, ks, sizeof(SnapshotKart) * (size_t)n);
        ++snap_rx;
        if (tick == last_snap_tick) return;  // 重复 tick 不重复累计位移
        last_snap_tick = tick;
        const SnapshotKart* self = nullptr;
        for (int i = 0; i < n; ++i) {
            if (ks[i].id == slot) {
                self = &ks[i];
                break;
            }
        }
        if (!self) return;
        double step = have_pos ? std::hypot(self->x - prev_x, self->z - prev_z) : 0.0;
        if (have_pos && step > 3.0) mono = false;  // 30m/s 单 tick 位移 ≤1m；>3m 视为瞬移异常
        if (have_pos) moved += step;
        prev_x = self->x;
        prev_z = self->z;
        have_pos = true;
        if (self->speed > max_speed) max_speed = self->speed;
        self_laps = self->laps_done;
        self_rank = self->rank;
    };

    using clock = std::chrono::steady_clock;
    auto t0 = clock::now();
    auto next_send = t0;
    auto next_print = t0 + std::chrono::seconds(1);
    int sec = 0;
    long long pings_rx = 0;
    bool tcp_dead = false;

    // 普通模式弱网模拟（固定种子可复现；HELLO 不经模拟保证首次绑定）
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

        // 30Hz 上行 INPUT：est_tick++ 后写最近 5 帧输入环，发送全部有效帧（局间等待发零输入保活）
        if (now >= next_send) {
            double steer_d = a.steer, thr_d = a.throttle, brk_d = 0.0;
            uint8_t btn_u8 = 0;
            if (between_rounds) {
                steer_d = 0.0;
                thr_d = 0.0;
                brk_d = 0.0;
            } else if (auto_track) {
                const SnapshotKart* self = nullptr;
                for (int i = 0; i < nk; ++i) {
                    if (karts[i].id == slot) {
                        self = &karts[i];
                        break;
                    }
                }
                if (self && have_pos) {
                    pursuit.control(self->x, self->z, self->yaw, steer_d, thr_d, brk_d);
                } else {
                    steer_d = 0.0;
                    thr_d = 0.0;
                    brk_d = 0.0;
                }
                // 自动用道具：持有且未受击（gate 0x50＝香蕉失控 bit4 + 导弹晕眩 bit6 期间不可用）累计 15 个输入帧后，下一帧发单帧 Z 脉冲（bit1）
                if (self && self->item != 0 && (self->flags & 0x50) == 0) {
                    if (auto_item_pulse) {
                        btn_u8 |= 2;
                        auto_item_pulse = false;
                        auto_item_ticks = 0;
                    } else if (++auto_item_ticks >= 15) {
                        auto_item_pulse = true;
                    }
                } else {
                    auto_item_ticks = 0;
                    auto_item_pulse = false;
                }
            }
            uint8_t thr_u8 = (uint8_t)(std::clamp(thr_d, 0.0, 1.0) * 255.0 + 0.5);
            uint8_t brk_u8 = (uint8_t)(std::clamp(brk_d, 0.0, 1.0) * 255.0 + 0.5);
            int8_t steer_i8 = (int8_t)std::lround(std::clamp(steer_d, -1.0, 1.0) * 127.0);
            ++seq;
            ++est_tick;
            hist_push(est_tick, steer_i8, thr_u8, brk_u8, btn_u8);
            uint32_t hticks[5];
            int8_t hsteer[5];
            uint8_t hthrottle[5], hbrake[5], hbuttons[5];
            for (int i = 0; i < hist_len; ++i) {
                hticks[i] = hist[i].tick;
                hsteer[i] = hist[i].steer;
                hthrottle[i] = hist[i].throttle;
                hbrake[i] = hist[i].brake;
                hbuttons[i] = hist[i].buttons;
            }
            int hn2 = tc_encode_header(pkt, (int)sizeof(pkt), TC_CH_UNRELIABLE, seq, ack, th);
            pkt[hn2++] = TC_MSG_INPUT;
            int bn = tc_encode_input(pkt + hn2, (int)sizeof(pkt) - hn2, hticks, hsteer, hthrottle, hbrake,
                                     hbuttons, hist_len);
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

        // KCP 事件通道：每轮用单调时钟毫秒驱动 update，产出的 KCP 包加 16B ch1 头后走同一弱网模拟
        uint32_t now_ms = (uint32_t)std::chrono::duration_cast<std::chrono::milliseconds>(now - t0).count();
        kcp.update(now_ms);
        for (const std::string& payload : kcp.take_out()) {
            if (TC_HEADER_SIZE + (int)payload.size() > 512) {
                std::fprintf(stderr, "BOT_KCP_DROP_OVERSIZE len=%d\n", (int)payload.size());
                continue;
            }
            uint8_t kpkt[512];
            int khn = tc_encode_header(kpkt, (int)sizeof(kpkt), TC_CH_KCP, ++seq, ack, th);
            if (khn != TC_HEADER_SIZE) continue;
            std::memcpy(kpkt + khn, payload.data(), payload.size());
            int ktotal = khn + (int)payload.size();
            if (dropped()) {
                ++drop_tx;
            } else if (a.delay_ms > 0) {
                tx_q.push_back({now + std::chrono::milliseconds(a.delay_ms),
                                std::string((const char*)kpkt, (size_t)ktotal)});
            } else {
                udp.send_to(kpkt, ktotal, a.udp_host.c_str(), (uint16_t)udp_port);
            }
        }

        // 控制面心跳与比赛事件
        if (!tcp_dead && !tcp_poll(tcp, &pings_rx, &ev, player_id)) tcp_dead = true;
        // 自己完赛：按 --finish-action 发送完赛选择（spectate=观战，none=不选）
        if (ev.self_finished && !ev.finish_action_sent && a.finish_action != "none") {
            ev.finish_action_sent = true;
            if (tcp_send_json(tcp, "{\"type\":\"finish_action\",\"action\":\"" + a.finish_action + "\"}")) {
                std::printf("BOT_FINISH_ACTION action=%s\n", a.finish_action.c_str());
            } else {
                std::printf("BOT_FINISH_ACTION_FAIL action=%s\n", a.finish_action.c_str());
            }
            std::fflush(stdout);
        }
        if (!between_rounds && ev.race_end) {
            if (a.rounds == 1) {
                ++rounds_done;
                break;  // 默认单局：行为与旧版一致
            }
            // 多局：结算本局 KCP 校验与本局名次（保留 UDP seq/HELLO 绑定，不重置）
            bool round_kcp_ok = (kcp_evt_gaps == 0 && kcp_evt_dups == 0 && kcp_evt_bad == 0);
            if (!round_kcp_ok) kcp_any_fail = true;
            kcp_total_events += kcp_evt_count;
            kcp_total_gaps += kcp_evt_gaps;
            kcp_total_dups += kcp_evt_dups;
            kcp_total_bad += kcp_evt_bad;
            kcp_total_last_seq = kcp_evt_last_seq;
            if (!(ev.race_end && ev.my_rank > 0)) all_rounds_rank_ok = false;
            ++rounds_done;
            std::printf("BOT_ROUND_END round=%d rank=%lld\n", round_no, ev.my_rank);
            std::fflush(stdout);
            if (a.rounds > 0 && (long)rounds_done >= a.rounds) break;
            ev = RaceEvents{};
            between_rounds = true;
            ready_sent = false;
        }
        if (between_rounds) {
            // 局间等待：coast/Results 期间持续 30Hz 零输入保活；Ready 后自动 ready，再等新 race_start
            if (!ready_sent && ev.room_ready) {
                ev.room_ready = false;
                if (tcp_send_json(tcp, "{\"type\":\"ready\"}")) {
                    ready_sent = true;
                } else {
                    tcp_dead = true;
                }
            }
            if (ready_sent && ev.has_race_start) {
                ev.has_race_start = false;
                ++round_no;
                slot = (int)ev.rs_slot;
                timeout_s = ev.rs_timeout_s;
                spectator = ev.rs_spectator;
                if (auto_track) pursuit.lane = slot >= 0 ? ((slot % 2 == 0) ? -1.5 : 1.5) : 0.0;
                pursuit.has_idx = false;
                pursuit.last_idx = 0;
                // 每局重置：输入环/快照统计/本局事件/KCP 事件校验（UDP seq 与 HELLO 绑定不重置）
                est_tick = 0;
                hist_len = 0;
                snap_tick = 0;
                last_snap_tick = 0;
                nk = 0;
                std::memset(karts, 0, sizeof(karts));
                mono = true;
                moved = 0.0;
                prev_x = 0.0;
                prev_z = 0.0;
                max_speed = 0.0;
                have_pos = false;
                self_laps = 0;
                self_rank = 0;
                auto_item_ticks = 0;
                auto_item_pulse = false;
                kcp_evt_count = 0;
                kcp_evt_gaps = 0;
                kcp_evt_dups = 0;
                kcp_evt_bad = 0;
                kcp_evt_last_seq = 0;
                ev = RaceEvents{};
                between_rounds = false;
                ready_sent = false;
                std::printf("BOT_RACE_START round=%d slot=%d timeout_s=%lld spectator=%d lane=%.2f\n", round_no,
                            slot, timeout_s, spectator ? 1 : 0, pursuit.lane);
                std::fflush(stdout);
            }
        }

        // 每秒打印一次己方车位姿/圈数/名次
        if (now >= next_print) {
            int idx = 0;
            for (int i = 0; i < nk; ++i) {
                if (karts[i].id == slot) {
                    idx = i;
                    break;
                }
            }
            const SnapshotKart& k = karts[idx];
            ++sec;
            std::printf("t=%ds tick=%u slot=%d id=%u x=%.3f z=%.3f speed=%.3f laps=%d rank=%d snaps=%d moved=%.2f mono=%s drop_tx=%llu drop_rx=%llu\n",
                        sec, snap_tick, slot, k.id, k.x, k.z, k.speed, self_laps, self_rank, snap_rx, moved,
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
    const SnapshotKart& k = karts[idx];
    bool got_end = ev.race_end && ev.my_rank > 0;
    bool old_ok = snap_rx > 0 && moved > 1.0 && !tcp_dead;
    bool kcp_evt_ok;
    long kcp_show_count, kcp_show_gaps, kcp_show_dups, kcp_show_bad;
    unsigned kcp_show_last_seq;
    if (a.rounds == 1) {
        kcp_evt_ok = (kcp_evt_gaps == 0 && kcp_evt_dups == 0 && kcp_evt_bad == 0);
        kcp_show_count = kcp_evt_count;
        kcp_show_gaps = kcp_evt_gaps;
        kcp_show_dups = kcp_evt_dups;
        kcp_show_bad = kcp_evt_bad;
        kcp_show_last_seq = kcp_evt_last_seq;
    } else {
        kcp_evt_ok = !kcp_any_fail;
        kcp_show_count = kcp_total_events;
        kcp_show_gaps = kcp_total_gaps;
        kcp_show_dups = kcp_total_dups;
        kcp_show_bad = kcp_total_bad;
        kcp_show_last_seq = kcp_total_last_seq;
    }
    if (kcp_evt_ok) {
        std::printf("KCP_EVT_OK count=%ld last_seq=%u\n", kcp_show_count, kcp_show_last_seq);
    } else {
        std::printf("KCP_EVT_FAIL count=%ld last_seq=%u gaps=%ld dups=%ld bad=%ld\n", kcp_show_count,
                    kcp_show_last_seq, kcp_show_gaps, kcp_show_dups, kcp_show_bad);
    }
    std::printf("BOT_DONE slot=%d id=%u x=%.3f z=%.3f laps=%d rank=%d tick=%u snaps=%d karts=%d moved=%.2f maxSpeed=%.2f mono=%s drop_tx=%llu drop_rx=%llu pings=%lld tcp=%s race_end=%s rounds=%d\n",
                slot, k.id, k.x, k.z, self_laps, self_rank, snap_tick, snap_rx, nk, moved, max_speed,
                (mono && snap_rx > 0) ? "ok" : "NO", drop_tx, drop_rx, pings_rx,
                tcp_dead ? "closed" : "ok", ev.race_end ? (got_end ? "ok" : "NO_RESULT") : "NO", rounds_done);
    std::fflush(stdout);
    net_shutdown();
    if (a.rounds != 1) {
        // 多局（--rounds N>1 或 0）：全部完成局 KCP 通过、名次有效（race_end got_end）、达到目标局数且 TCP 未断
        bool target_done = (a.rounds == 0) ? (rounds_done >= 1) : ((long)rounds_done >= a.rounds);
        if (!kcp_evt_ok) return 3;
        if (!target_done) return 3;
        if (!all_rounds_rank_ok) return 3;
        if (tcp_dead) return 3;
        return 0;
    }
    if (!kcp_evt_ok) return 3;  // KCP_EVT_FAIL 视为失败（即使收到 race_end）
    if (ev.race_end) return got_end ? 0 : 3;
    if (auto_track) return 3;  // autopilot 到点仍未收 race_end 视为失败
    return old_ok ? 0 : 3;
}
