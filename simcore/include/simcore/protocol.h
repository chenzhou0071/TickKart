#pragma once
#include <stdint.h>
#include "simcore/sim.h"
#ifdef __cplusplus
extern "C" {
#endif
#define TC_MAGIC 0x544B
#define TC_VERSION 4
#define TC_CH_UNRELIABLE 0
#define TC_CH_KCP 1
// 类型（ch=0 payload 首字节）
#define TC_MSG_HELLO 0
#define TC_MSG_INPUT 1
#define TC_MSG_SNAPSHOT 2

#define TC_HEADER_SIZE 16
#define TC_KART_WIRE_SIZE 31   /* 快照单车线宽（SnapshotKart：S2 30B + item） */
#define TC_INPUT_WIRE_SIZE 8   /* 每帧输入：u32 tick + i8 steer + u8 throttle + u8 brake + u8 buttons */
#define TC_MISSILE_WIRE_SIZE 14 /* SnapshotMissile：id,owner,x,z,yaw */
#define TC_BANANA_WIRE_SIZE 10  /* SnapshotBanana：id,owner,x,z */
#define TC_EVENT_SIZE 12        /* TcEvent 线宽 */

// 道具/事件上限（与 items.h 常量一致）
#ifndef TC_ITEM_MAX_BOXES
#define TC_ITEM_MAX_BOXES 16
#endif
#ifndef TC_ITEM_MAX_MISSILES
#define TC_ITEM_MAX_MISSILES 8
#endif
#ifndef TC_ITEM_MAX_BANANAS
#define TC_ITEM_MAX_BANANAS 8
#endif

// 事件类型（TcEvent.type）
#define TC_EVT_ITEM_GET 1
#define TC_EVT_ITEM_USE 2
#define TC_EVT_HIT 3

#pragma pack(push, 1)
typedef struct {
    uint8_t id;
    float x, y, z;
    float yaw;
    float speed;
    uint32_t last_input_tick;
    uint8_t laps_done;
    uint8_t rank;
    uint8_t drift_state;
    uint8_t flags;
    uint8_t drift_charge; /* 0..255 集气槽总进度（已存槽 + 本次蓄力；Boost 态为 0，供 HUD 集气条） */
    uint8_t item;         /* 道具槽：0 无 / 1 加速 / 2 导弹 / 3 香蕉 */
} SnapshotKart;

typedef struct {
    uint8_t id;
    uint8_t owner;
    float x, z, yaw;
} SnapshotMissile;

typedef struct {
    uint8_t id;
    uint8_t owner;
    float x, z;
} SnapshotBanana;

/* 12B 事件：type,a,b,c (4B), seq u16 (2B), tick u32 (4B), slot (1B), pad (1B，固定 0) */
typedef struct {
    uint8_t type;
    uint8_t a;
    uint8_t b;
    uint8_t c;
    uint16_t seq;
    uint32_t tick;
    uint8_t slot;
    uint8_t pad;
} TcEvent;
#pragma pack(pop)

// 编码：返回写入字节数；缓冲区不足/参数非法返回 -1
int tc_encode_header(uint8_t* out, int cap, uint8_t channel, uint32_t seq, uint32_t ack, uint32_t token_hash);
int tc_decode_header(const uint8_t* in, int len, uint8_t* channel, uint32_t* seq, uint32_t* ack, uint32_t* token_hash);
// INPUT: u8 count, count×(u32 tick, i8 steer, u8 throttle, u8 brake, u8 buttons)
int tc_encode_input(uint8_t* out, int cap, const uint32_t* ticks, const int8_t* steer,
                    const uint8_t* throttle, const uint8_t* brake, const uint8_t* buttons, int count);
int tc_decode_input(const uint8_t* in, int len, uint32_t* ticks, int8_t* steer,
                    uint8_t* throttle, uint8_t* brake, uint8_t* buttons, int* out_count);
// SNAPSHOT v3: u32 tick, u8 n, n×SnapshotKart(31B), u16 box_mask, u8 n_missiles, n_missiles×SnapshotMissile(14B),
//              u8 n_bananas, n_bananas×SnapshotBanana(10B)；小端逐字段
int tc_encode_snapshot(uint8_t* out, int cap, uint32_t tick,
                       const SnapshotKart* karts, int n,
                       uint16_t box_mask,
                       const SnapshotMissile* missiles, int n_missiles,
                       const SnapshotBanana* bananas, int n_bananas);
// *out_n / *out_missiles / *out_bananas 入口=容量，出口=实际数量；len>=need 即接受并返回 need
int tc_decode_snapshot(const uint8_t* in, int len, uint32_t* tick,
                       SnapshotKart* karts, int* out_n,
                       uint16_t* box_mask,
                       SnapshotMissile* missiles, int* out_missiles,
                       SnapshotBanana* bananas, int* out_bananas);
// EVENT: 12B 小端；len>=12 即接受并返回 12
int tc_encode_event(uint8_t* out, int cap, const TcEvent* ev);
int tc_decode_event(const uint8_t* in, int len, TcEvent* out);

#ifdef __cplusplus
}
#endif
