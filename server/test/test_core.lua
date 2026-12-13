local skynet = require "skynet"

skynet.start(function()
    local core = require "tickkart_core"
    -- KartState 布局（25B，pack(1)）：u8 id, f32 x,y,z,yaw,speed, u32 last_input_tick
    local st = string.pack("BfffffI4", 1, 0, 0, 0, 0, 0, 0)
    -- KartInput 布局（13B，pack(1)）：f32 steer,throttle,brake, u8 buttons
    local inp = string.pack("fffB", 0, 1, 0, 0)
    local out = core.sim_step(st, inp, 1, 50, 50, 1/30)
    -- 前进方向约定 forward=(sin yaw, cos yaw)：yaw=0 沿 +z 前进
    local id, x, y, z = string.unpack("Bfff", out)
    skynet.error("CORE_STEP_OK", tostring(z > 0), string.format("z=%.3f", z))
    skynet.exit()
end)
