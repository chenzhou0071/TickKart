#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
/* pack(1)：内存布局即线上格式（KartState=25B / KartInput=13B），snapshot/blob 可直接按字节收发 */
#pragma pack(push, 1)
typedef struct { uint8_t id; float x, y, z; float yaw; float speed; uint32_t last_input_tick; } KartState;
typedef struct { float steer; float throttle; float brake; uint8_t buttons; } KartInput;
#pragma pack(pop)
void sim_step(KartState* karts, int count, const KartInput* inputs, const float* arena_half, float dt);
#ifdef __cplusplus
}
#endif
