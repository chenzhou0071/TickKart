#pragma once
#include <stdint.h>
#include "simcore/sim.h"
#ifdef __cplusplus
extern "C" {
#endif

#define TC_MAGIC 0x544B
#define TC_VERSION 1
#define TC_CH_UNRELIABLE 0
#define TC_CH_KCP 1
// 类型（ch=0 payload 首字节）
#define TC_MSG_HELLO 0
#define TC_MSG_INPUT 1
#define TC_MSG_SNAPSHOT 2

#define TC_HEADER_SIZE 16
#define TC_KART_WIRE_SIZE 25
#define TC_INPUT_WIRE_SIZE 8  /* 每帧输入：u32 tick + i8 steer + u8 throttle + u8 brake + u8 buttons */

// 编码：返回写入字节数；缓冲区不足/参数非法返回 -1
int tc_encode_header(uint8_t* out, int cap, uint8_t channel, uint32_t seq, uint32_t ack, uint32_t token_hash);
int tc_decode_header(const uint8_t* in, int len, uint8_t* channel, uint32_t* seq, uint32_t* ack, uint32_t* token_hash);
// INPUT: u8 count, count×(u32 tick, i8 steer, u8 throttle, u8 brake, u8 buttons)
int tc_encode_input(uint8_t* out, int cap, const uint32_t* ticks, const int8_t* steer,
                    const uint8_t* throttle, const uint8_t* brake, const uint8_t* buttons, int count);
int tc_decode_input(const uint8_t* in, int len, uint32_t* ticks, int8_t* steer,
                    uint8_t* throttle, uint8_t* brake, uint8_t* buttons, int* out_count);
// SNAPSHOT: u32 tick, u8 n, n×KartState(25B，小端逐字段)
int tc_encode_snapshot(uint8_t* out, int cap, uint32_t tick, const void* karts, int n);
int tc_decode_snapshot(const uint8_t* in, int len, uint32_t* tick, void* karts, int* out_n);

#ifdef __cplusplus
}
#endif
