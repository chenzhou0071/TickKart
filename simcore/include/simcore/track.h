#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
#define TC_TRACK_MAGIC 0x31544B54u
#define TC_TRACK_VERSION 1u
#define TC_TRACK_HEADER_SIZE 24
#define TC_TRACK_POINT_SIZE 12
#define TC_TRACK_NO_SEG 0xFFFF
#define TC_TRACK_CHECKPOINTS 8
#define TC_TRACK_MIN_POINTS 16

#pragma pack(push, 1)
typedef struct {
    uint32_t magic;
    uint16_t version;
    uint16_t reserved;
    uint32_t point_count;
    uint32_t checkpoint_count;
    float length;
    float road_width;
} TrackHeader;
typedef struct { float x, z, s; } TrackPoint;
#pragma pack(pop)

typedef struct {
    int seg;
    float s;        /* 归一化 [0,1) */
    float lateral;  /* 沿行进方向 左负 右正 */
    float cx, cz;   /* 中心线投影点 */
} tc_projection;

typedef struct {
    int teleported;     /* 1=本 tick 判定瞬移并回拉 */
    int lap_completed;  /* 1=本 tick 正向跨线且检查点齐全 */
    float s;            /* 归一化进度 [0,1) */
    int seg;
    float x, z;         /* 写回位置（瞬移时=上一 tick 位置） */
    uint8_t next_cp;    /* 1..8 */
    uint8_t laps_done;
} tc_track_step;

/* 返回 0=OK；-1 空/短；-2 头非法；-3 点数/长度不符；-4 点 s 非法；-5 段长/弧长不符；-6 闭合误差 */
int tc_track_validate(const uint8_t* blob, int len);
/* 段单位切向 forward=(tx,tz)；段越界返回负 */
int tc_track_tangent(const uint8_t* blob, int len, int seg, float* tx, float* tz);
tc_projection tc_track_project(const uint8_t* blob, int len, float x, float z, int hint_seg);
/* 推进投影/检查点/圈数；瞬移回拉。返回 0 或 tc_track_validate 负码 */
int tc_track_advance(const uint8_t* blob, int len, float dt, float max_speed, float boost_factor,
                     float prev_x, float prev_z, float new_x, float new_z,
                     float prev_s, int prev_seg, uint8_t prev_next_cp, uint8_t prev_laps,
                     tc_track_step* out);
#ifdef __cplusplus
}
#endif
