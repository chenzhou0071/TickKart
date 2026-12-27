#pragma once
#include <stdint.h>
#include "simcore/protocol.h"

#ifdef __cplusplus
extern "C" {
#endif

/* 回放文件格式 v1 常量（shared/replay_format.md） */
#define TKR_MAGIC "TKR1"
#define TKR_FOOTER_MAGIC "TKRE"
#define TKR_VERSION 1
#define TKR_HEADER_FIXED_SIZE 38
#define TKR_FOOTER_SIZE 16
#define TKR_TICK_HZ 30
#define TKR_MAX_KARTS 4
#define TKR_MAX_ANIMAL_LEN 32
#define TKR_MAX_NAME_LEN 64

/* 指向外部字节的只读视图（parse 产出时指针指向输入 data 内部，不分配内存） */
typedef struct {
    const char* ptr;
    uint16_t len;
} ReplayString;

typedef struct {
    ReplayString animal;
    ReplayString name;
} ReplayRosterEntry;

typedef struct ReplayBuildInput {
    uint8_t n_karts;
    uint8_t total_laps;
    uint32_t start_tick;
    uint64_t track_hash;
    uint64_t seed;
    uint16_t timeout_s;
    ReplayString track_id;
    ReplayString room_key;
    const ReplayRosterEntry* roster;
    const uint8_t* const* frames;
    const uint16_t* frame_lens;
    uint32_t frame_count;
    const TcEvent* events;
    uint32_t event_count;
} ReplayBuildInput;

typedef struct ReplayMeta {
    uint16_t version;
    uint16_t header_size;
    uint8_t tick_hz;
    uint8_t n_karts;
    uint8_t total_laps;
    uint8_t reserved;
    uint32_t start_tick;
    uint64_t track_hash;
    uint64_t seed;
    uint16_t timeout_s;
    ReplayString track_id;
    ReplayString room_key;
    ReplayRosterEntry roster[TKR_MAX_KARTS];
    uint32_t frame_count;
    uint32_t event_count;
    uint32_t end_tick;
    uint32_t size;
} ReplayMeta;

/* FNV-1a 64：空串（len=0 或 data=NULL）返回 offset basis */
uint64_t replay_fnv1a64(const uint8_t* data, int len);
uint64_t replay_track_hash(const uint8_t* blob, int len);

/* 成功返回写入字节数(>0)；失败返回 -1 并写 err（空终止、截断到 err_cap） */
int replay_build(const ReplayBuildInput* in, uint8_t* out, int cap, char* err, int err_cap);

/* 成功返回 1；失败返回 0 并写 err；不抛异常、失败不改 *out */
int replay_parse(const uint8_t* data, int len, ReplayMeta* out, char* err, int err_cap);

/* 解码第 index0 帧（0 基）；成功返回 1。入口 *out_n/*out_missiles/*out_bananas
 * 由本函数置为容量 4/8/8，出口为实际数量。任何校验失败返回 0。 */
int replay_read_frame(const uint8_t* data, int len, uint32_t index0,
                      uint32_t* tick,
                      SnapshotKart* karts, int* out_n,
                      uint16_t* box_mask,
                      SnapshotMissile* missiles, int* out_missiles,
                      SnapshotBanana* bananas, int* out_bananas);

/* 解码第 index0 条事件（0 基）；成功返回 1，失败返回 0 */
int replay_read_event(const uint8_t* data, int len, uint32_t index0, TcEvent* out);

#ifdef __cplusplus
}
#endif
