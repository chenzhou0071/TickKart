#include "simcore/sim.h"
#include <cmath>
#include <algorithm>

static constexpr float ACCEL = 12.f, BRAKE = 20.f, DRAG = 1.5f;
static constexpr float MAX_SPEED = 30.f, TURN_RATE = 2.6f, WALL_LOSS = 0.75f;

void sim_step(KartState* ks, int n, const KartInput* ins, const float* half, float dt) {
    for (int i = 0; i < n; ++i) {
        KartState& k = ks[i];
        const KartInput& in = ins[i];
        k.speed += (in.throttle * ACCEL - in.brake * BRAKE - DRAG) * dt;
        k.speed = std::clamp(k.speed, 0.f, MAX_SPEED);
        float grip = 0.4f + 0.6f * std::min(k.speed / MAX_SPEED, 1.f);
        k.yaw += in.steer * TURN_RATE * grip * dt;
        k.x += std::sin(k.yaw) * k.speed * dt;
        k.z += std::cos(k.yaw) * k.speed * dt;
        if (k.x >  half[0]) { k.x =  half[0]; k.speed *= WALL_LOSS; }
        if (k.x < -half[0]) { k.x = -half[0]; k.speed *= WALL_LOSS; }
        if (k.z >  half[1]) { k.z =  half[1]; k.speed *= WALL_LOSS; }
        if (k.z < -half[1]) { k.z = -half[1]; k.speed *= WALL_LOSS; }
    }
}
