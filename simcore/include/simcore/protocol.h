#pragma once
#include <stdint.h>
#include "simcore/sim.h"
#ifdef __cplusplus
extern "C" {
#endif
#define TC_MAGIC 0x544B
#define TC_VERSION 2
#define TC_CH_UNRELIABLE 0
#define TC_CH_KCP 1
// 类型（ch=0 payload 首字节）
#define TC_MSG_HELLO 0
#define TC_MSG_INPUT 1
#define TC_MSG_SNAPSHOT 2

#define TC_HEADER_SIZE 16
#define TC_KART_WIRE_SIZE 30  /* 快照单车线宽（SnapshotKart） */
#define TC_INPUT_WIRE_SIZE 8  /* 每帧输入：u32 tick + i8 steer + u8 throttle + u8 brake + u8 buttons */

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
} SnapshotKart;
#pragma pack(pop)

// 编码：返回写入字节数；缓冲区不足/参数非法返回 -1
int tc_encode_header(uint8_t* out, int cap, uint8_t channel, uint32_t seq, uint32_t ack, uint32_t token_hash);
int tc_decode_header(const uint8_t* in, int len, uint8_t* channel, uint32_t* seq, uint32_t* ack, uint32_t* token_hash);
// INPUT: u8 count, count×(u32 tick, i8 steer, u8 throttle, u8 brake, u8 buttons)
int tc_encode_input(uint8_t* out, int cap, const uint32_t* ticks, const int8_t* steer,
                    const uint8_t* throttle, const uint8_t* brake, const uint8_t* buttons, int count);
int tc_decode_input(const uint8_t* in, int len, uint32_t* ticks, int8_t* steer,
                    uint8_t* throttle, uint8_t* brake, uint8_t* buttons, int* out_count);
// SNAPSHOT: u32 tick, u8 n, n×SnapshotKart(30B，小端逐字段)
int tc_encode_snapshot(uint8_t* out, int cap, uint32_t tick, const SnapshotKart* karts, int n);
int tc_decode_snapshot(const uint8_t* in, int len, uint32_t* tick, SnapshotKart* karts, int* out_n);

#ifdef __cplusplus
}
#endif
