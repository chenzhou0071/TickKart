#include "simcore/protocol.h"
#include <string.h>

static_assert(sizeof(SnapshotKart) == TC_KART_WIRE_SIZE, "SnapshotKart must be packed 31B (wire layout)");
static_assert(sizeof(SnapshotMissile) == TC_MISSILE_WIRE_SIZE, "SnapshotMissile must be packed 14B (wire layout)");
static_assert(sizeof(SnapshotBanana) == TC_BANANA_WIRE_SIZE, "SnapshotBanana must be packed 10B (wire layout)");
static_assert(sizeof(TcEvent) == TC_EVENT_SIZE, "TcEvent must be packed 12B (wire layout)");
static_assert(sizeof(KartInput) == 13, "KartInput must be packed 13B (wire layout)");

namespace {

inline void put_u8(uint8_t* p, uint8_t v) { p[0] = v; }
inline void put_u16(uint8_t* p, uint16_t v) {
    p[0] = (uint8_t)(v & 0xff);
    p[1] = (uint8_t)((v >> 8) & 0xff);
}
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
inline uint16_t get_u16(const uint8_t* p) {
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}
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

int tc_encode_snapshot(uint8_t* out, int cap, uint32_t tick,
                       const SnapshotKart* karts, int n,
                       uint16_t box_mask,
                       const SnapshotMissile* missiles, int n_missiles,
                       const SnapshotBanana* bananas, int n_bananas) {
    if (!out || !karts || !missiles || !bananas) return -1;
    if (n < 0 || n > 255) return -1;
    if (n_missiles < 0 || n_missiles > TC_ITEM_MAX_MISSILES) return -1;
    if (n_bananas < 0 || n_bananas > TC_ITEM_MAX_BANANAS) return -1;
    int need = 5 + n * TC_KART_WIRE_SIZE + 2 + 1 + n_missiles * TC_MISSILE_WIRE_SIZE +
               1 + n_bananas * TC_BANANA_WIRE_SIZE;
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
        put_u8(p++, k.item);
    }
    put_u16(p, box_mask); p += 2;
    put_u8(p++, (uint8_t)n_missiles);
    for (int i = 0; i < n_missiles; ++i) {
        const SnapshotMissile& m = missiles[i];
        put_u8(p++, m.id);
        put_u8(p++, m.owner);
        put_f32(p, m.x); p += 4;
        put_f32(p, m.z); p += 4;
        put_f32(p, m.yaw); p += 4;
    }
    put_u8(p++, (uint8_t)n_bananas);
    for (int i = 0; i < n_bananas; ++i) {
        const SnapshotBanana& b = bananas[i];
        put_u8(p++, b.id);
        put_u8(p++, b.owner);
        put_f32(p, b.x); p += 4;
        put_f32(p, b.z); p += 4;
    }
    return need;
}

int tc_decode_snapshot(const uint8_t* in, int len, uint32_t* tick,
                       SnapshotKart* karts, int* out_n,
                       uint16_t* box_mask,
                       SnapshotMissile* missiles, int* out_missiles,
                       SnapshotBanana* bananas, int* out_bananas) {
    if (!in || !karts || !out_n || !box_mask || !missiles || !out_missiles || !bananas || !out_bananas)
        return -1;
    if (len < 5) return -1;
    const uint32_t t = get_u32(in);
    const int n = in[4];
    const int kcap = *out_n, mcap = *out_missiles, bcap = *out_bananas;
    if (kcap < 0 || mcap < 0 || bcap < 0) return -1;
    if (n > kcap) return -1;
    if (mcap > TC_ITEM_MAX_MISSILES || bcap > TC_ITEM_MAX_BANANAS) return -1;

    const int pos = 5 + n * TC_KART_WIRE_SIZE;
    if (len < pos + 3) return -1;  // box_mask(2B) + n_missiles(1B)
    const int n_missiles = in[pos + 2];
    if (n_missiles > TC_ITEM_MAX_MISSILES || n_missiles > mcap) return -1;

    const int pos_b = pos + 3 + n_missiles * TC_MISSILE_WIRE_SIZE;
    if (len < pos_b + 1) return -1;  // n_bananas(1B)
    const int n_bananas = in[pos_b];
    if (n_bananas > TC_ITEM_MAX_BANANAS || n_bananas > bcap) return -1;

    const int need = pos_b + 1 + n_bananas * TC_BANANA_WIRE_SIZE;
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
        k.item = get_u8(p++);
    }
    *box_mask = get_u16(in + pos);
    p = in + pos + 3;
    for (int i = 0; i < n_missiles; ++i) {
        SnapshotMissile& m = missiles[i];
        m.id = get_u8(p++);
        m.owner = get_u8(p++);
        m.x = get_f32(p); p += 4;
        m.z = get_f32(p); p += 4;
        m.yaw = get_f32(p); p += 4;
    }
    p = in + pos_b + 1;
    for (int i = 0; i < n_bananas; ++i) {
        SnapshotBanana& b = bananas[i];
        b.id = get_u8(p++);
        b.owner = get_u8(p++);
        b.x = get_f32(p); p += 4;
        b.z = get_f32(p); p += 4;
    }
    if (tick) *tick = t;
    *out_n = n;
    *out_missiles = n_missiles;
    *out_bananas = n_bananas;
    return need;
}

int tc_encode_event(uint8_t* out, int cap, const TcEvent* ev) {
    if (!out || !ev || cap < TC_EVENT_SIZE) return -1;
    put_u8(out + 0, ev->type);
    put_u8(out + 1, ev->a);
    put_u8(out + 2, ev->b);
    put_u8(out + 3, ev->c);
    put_u16(out + 4, ev->seq);
    put_u32(out + 6, ev->tick);
    put_u8(out + 10, ev->slot);
    put_u8(out + 11, 0);  /* pad 固定 0 */
    return TC_EVENT_SIZE;
}

int tc_decode_event(const uint8_t* in, int len, TcEvent* out) {
    if (!in || !out || len < TC_EVENT_SIZE) return -1;
    out->type = get_u8(in + 0);
    out->a = get_u8(in + 1);
    out->b = get_u8(in + 2);
    out->c = get_u8(in + 3);
    out->seq = get_u16(in + 4);
    out->tick = get_u32(in + 6);
    out->slot = get_u8(in + 10);
    out->pad = get_u8(in + 11);
    return TC_EVENT_SIZE;
}
