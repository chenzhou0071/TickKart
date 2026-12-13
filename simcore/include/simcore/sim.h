#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
typedef struct { uint8_t id; float x, y, z; float yaw; float speed; uint32_t last_input_tick; } KartState;
typedef struct { float steer; float throttle; float brake; uint8_t buttons; } KartInput;
void sim_step(KartState* karts, int count, const KartInput* inputs, const float* arena_half, float dt);
#ifdef __cplusplus
}
#endif
