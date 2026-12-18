#include "simcore/protocol.h"
#include <string.h>

static_assert(sizeof(SnapshotKart) == TC_KART_WIRE_SIZE, "SnapshotKart must be packed 30B (wire layout)");
static_assert(sizeof(KartInput) == 13, "KartInput must be packed 13B (wire layout)");

namespace {

inline void put_u8(uint8_t* p, uint8_t v) { p[0] = v; }
inline void put_u32(uint8_t* p, uint32_t v) {
    p[0] = (uint8_t)(v & 0xff);
    p[1] = (uint8_t)((v >> 8) & 0xff);
    p[2] = (uint8_t)((v >> 16) & 0xff);
    p[3] = (uint8_t)((v >> 24) & 0xff);
}
inline void put_f32(uint8_t* p, float v) {
    uint32_t u;
    memcpy(&u, &v, 4);
    put_u32(p, u);
}
inline uint8_t get_u8(const uint8_t* p) { return p[0]; }
inline uint32_t get_u32(const uint8_t* p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}
inline float get_f32(const uint8_t* p) {
    uint32_t u = get_u32(p);
    float f;
    memcpy(&f, &u, 4);
    return f;
}

}  // namespace

int tc_encode_header(uint8_t* out, int cap, uint8_t channel, uint32_t seq, uint32_t ack, uint32_t token_hash) {
    if (!out || cap < TC_HEADER_SIZE) return -1;
    out[0] = (uint8_t)(TC_MAGIC & 0xff);
    out[1] = (uint8_t)((TC_MAGIC >> 8) & 0xff);
    out[2] = (uint8_t)TC_VERSION;
    out[3] = channel;
    put_u32(out + 4, seq);
    put_u32(out + 8, ack);
    put_u32(out + 12, token_hash);
    return TC_HEADER_SIZE;
}

int tc_decode_header(const uint8_t* in, int len, uint8_t* channel, uint32_t* seq, uint32_t* ack, uint32_t* token_hash) {
    if (!in || len < TC_HEADER_SIZE) return -1;
    uint16_t magic = (uint16_t)(in[0] | (in[1] << 8));
    if (magic != TC_MAGIC || in[2] != TC_VERSION) return -1;
    if (channel) *channel = in[3];
    if (seq) *seq = get_u32(in + 4);
    if (ack) *ack = get_u32(in + 8);
    if (token_hash) *token_hash = get_u32(in + 12);
    return TC_HEADER_SIZE;
}

int tc_encode_input(uint8_t* out, int cap, const uint32_t* ticks, const int8_t* steer,
                    const uint8_t* throttle, const uint8_t* brake, const uint8_t* buttons, int count) {
    if (!out || count < 0 || count > 255) return -1;
    int need = 1 + count * TC_INPUT_WIRE_SIZE;
    if (cap < need) return -1;
    uint8_t* p = out;
    put_u8(p++, (uint8_t)count);
    for (int i = 0; i < count; ++i) {
        put_u32(p, ticks[i]); p += 4;
        put_u8(p++, (uint8_t)steer[i]);
        put_u8(p++, throttle[i]);
        put_u8(p++, brake[i]);
        put_u8(p++, buttons[i]);
    }
    return need;
}

int tc_decode_input(const uint8_t* in, int len, uint32_t* ticks, int8_t* steer,
                    uint8_t* throttle, uint8_t* brake, uint8_t* buttons, int* out_count) {
    if (!in || len < 1) return -1;
    int count = in[0];
    int need = 1 + count * TC_INPUT_WIRE_SIZE;
    if (len < need) return -1;
    const uint8_t* p = in + 1;
    for (int i = 0; i < count; ++i) {
        ticks[i] = get_u32(p); p += 4;
        steer[i] = (int8_t)get_u8(p++);
        throttle[i] = get_u8(p++);
        brake[i] = get_u8(p++);
        buttons[i] = get_u8(p++);
    }
    if (out_count) *out_count = count;
    return need;
}

int tc_encode_snapshot(uint8_t* out, int cap, uint32_t tick, const SnapshotKart* karts, int n) {
    if (!out || !karts || n < 0 || n > 255) return -1;
    int need = 5 + n * TC_KART_WIRE_SIZE;
    if (cap < need) return -1;
    put_u32(out, tick);
    out[4] = (uint8_t)n;
    uint8_t* p = out + 5;
    for (int i = 0; i < n; ++i) {
        const SnapshotKart& k = karts[i];
        put_u8(p++, k.id);
        put_f32(p, k.x); p += 4;
        put_f32(p, k.y); p += 4;
        put_f32(p, k.z); p += 4;
        put_f32(p, k.yaw); p += 4;
        put_f32(p, k.speed); p += 4;
        put_u32(p, k.last_input_tick); p += 4;
        put_u8(p++, k.laps_done);
        put_u8(p++, k.rank);
        put_u8(p++, k.drift_state);
        put_u8(p++, k.flags);
        put_u8(p++, k.drift_charge);
    }
    return need;
}

int tc_decode_snapshot(const uint8_t* in, int len, uint32_t* tick, SnapshotKart* karts, int* out_n) {
    if (!in || !karts || len < 5) return -1;
    uint32_t t = get_u32(in);
    int n = in[4];
    int need = 5 + n * TC_KART_WIRE_SIZE;
    if (len < need) return -1;
    const uint8_t* p = in + 5;
    for (int i = 0; i < n; ++i) {
        SnapshotKart& k = karts[i];
        k.id = get_u8(p++);
        k.x = get_f32(p); p += 4;
        k.y = get_f32(p); p += 4;
        k.z = get_f32(p); p += 4;
        k.yaw = get_f32(p); p += 4;
        k.speed = get_f32(p); p += 4;
        k.last_input_tick = get_u32(p); p += 4;
        k.laps_done = get_u8(p++);
        k.rank = get_u8(p++);
        k.drift_state = get_u8(p++);
        k.flags = get_u8(p++);
        k.drift_charge = get_u8(p++);
    }
    if (tick) *tick = t;
    if (out_n) *out_n = n;
    return need;
}
