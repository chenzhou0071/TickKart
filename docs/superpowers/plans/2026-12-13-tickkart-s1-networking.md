# TickKart M0 + S1「联机底座」实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 搭好 WSL2 + skynet 开发环境，交付 S1：两个客户端凭同一 key 进房、看到彼此的服务端权威移动（占位体）+ 插值平滑 + 断线重连 + 公网部署。

**Architecture:** skynet（Lua 服务：gate TCP / udp_rt UDP / agent / room_mgr / room）承载会话与房间；确定性模拟核心与协议编解码用 C++（`simcore/`），经 skynet C 模块暴露给 Lua、经 MSVC 编 DLL 给 Unity P/Invoke；TCP 控制面 JSON + UDP 数据面二进制（不可靠通道 + KCP 事件通道）。设计依据：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md`。

**Tech Stack:** skynet（Lua 5.4）、C++17、CMake ≥3.20、gtest、ikcp、Unity 6000.3.21f1（URP）+ MCP for Unity v10.3.0、Python 3（冒烟脚本）。

## Global Constraints

- WSL2 Ubuntu **必须装在 E 盘**：发行版目录 `E:\wsl\Ubuntu`，禁止落 C 盘（C 盘空间不足）。
- 服务端口：TCP 9001（gate）、UDP 9002（udp_rt），集中定义在 `server/service/config.lua`，不得散落硬编码。
- 逻辑 tick 30Hz、dt = 1/30 固定步长；快照 30Hz 全量；输入冗余携带最近 5 帧；客户端插值延迟 100ms、外推上限 100ms。
- 坐标系与 Unity 一致（左手系、Y-up、米、弧度）；模拟内禁用 fast-math。
- 协议字节序：TCP 长度前缀 **大端** u32；UDP 包头与载荷 **小端**。UDP 包头 13B：`u16 magic=0x544B, u8 version=1, u8 channel, u32 seq, u32 ack, u32 token_hash`。
- 房间上限 4 人；房间 key 任意可见字符 1–16；断线保留座位 60s。
- 提交信息用 `feat/fix/test/docs/chore:` 前缀；**不推送**，等用户明确说"推送"。
- 交互式环境操作（WSL 发行版安装、公网服务器部署）执行前必须向用户确认。

## 文件结构（本计划涉及）

```
server/
├── skynet/                    # vendor 源码（clone 后删 .git，记录 SHA）
├── luaclib/
│   ├── tickkart_core.c        # skynet C 模块：sim_step(blob) 桥
│   └── kcp/                   # ikcp.c/h（vendor）+ lua_kcp.c
├── service/
│   ├── config.lua             # 端口/常量唯一来源
│   ├── main.lua               # 启动服务：gate/udp_rt/room_mgr
│   ├── gate.lua               # TCP：JSON 帧、login、消息分发
│   ├── agent.lua              # 会话：token、room 转发
│   ├── room_mgr.lua           # key→room 生命周期
│   ├── room.lua               # 30Hz tick、sim、快照、开赛流程
│   └── udp_rt.lua             # UDP：HELLO/INPUT/SNAPSHOT/KCP 分流
├── etc/config                 # skynet 节点配置（thread=2, start main）
├── test/                      # Lua 侧单点测试服务（skynet 启动验证）
└── deploy/                    # build.sh / deploy.sh / tickkart.service

simcore/
├── CMakeLists.txt             # 双目标：host lib（WSL）+ Windows DLL（MSVC）
├── include/simcore/sim.h      # KartState/KartInput/sim_step（C ABI）
├── include/simcore/protocol.h # 消息常量与编解码（C ABI）
├── src/sim.cpp
├── src/protocol.cpp
├── tests/test_sim.cpp
└── tests/test_protocol.cpp

shared/vectors/golden.json     # 协议黄金样本（三端共用）

tools/
├── smoke/tcp_login.py         # 登录冒烟
├── smoke/room_flow.py         # 双人进房/准备/开赛冒烟
├── smoke/udp_move.py          # UDP 移动冒烟
└── bot/                       # C++ bot（ikcp + simcore 协议）

TickKart/Assets/
├── Scripts/Net/{Protocol.cs, TcpGate.cs, UdpRt.cs}
├── Scripts/Sim/SimNative.cs
├── Scripts/Interp/SnapshotBuffer.cs
├── Scripts/Game/{PlaceholderRacer.cs, NetSimulator.cs, LocalInput.cs}
├── Tests/EditMode/ProtocolGoldenTests.cs
└── Plugins/SimCore/simcore.dll（构建产物，入库）
```

---

### Task 1: WSL2 Ubuntu 安装到 E 盘 + 工具链

**Files:** 无仓库文件（环境操作）

**Interfaces:**
- Produces: 可用的 `wsl -d Ubuntu` 环境；`cmake --version ≥3.20`、`g++ ≥11`、`python3` 可用。

- [x] **Step 1: 检查 WSL 版本并升级（需 ≥2.4，`--location` 参数依赖它）**
→ 已完成：WSL 2.6.3.0。

```powershell
wsl --version
# 若低于 2.4：wsl --update
```

- [x] **Step 2: 【需用户确认后执行】安装 Ubuntu，落盘 E 盘**
→ 已完成：由用户手动执行 `wsl --install -d Ubuntu --location E:\wsl\Ubuntu`，装出 **Ubuntu 26.04.1 LTS**（比计划的 24.04 新，满足 ≥22.04 约束；gcc-15/libc 2.43/cmake 4.2 环境），用户名 `<wsl-user>`。

```powershell
New-Item -ItemType Directory -Force E:\wsl\Ubuntu | Out-Null
wsl --install -d Ubuntu --location E:\wsl\Ubuntu
# 若当前 WSL 不支持 --install --location，则改为：
# wsl --install -d Ubuntu   然后  wsl --manage Ubuntu --move E:\wsl\Ubuntu
```

按提示设置 Linux 用户名/密码（建议用户名与 Windows 一致）。

- [x] **Step 3: 验证 vhdx 位于 E 盘**
→ 已通过：`E:\wsl\Ubuntu\ext4.vhdx`（1.4GB）。

```powershell
Get-ChildItem E:\wsl -Recurse -Filter ext4.vhdx | Select-Object FullName, Length
```
预期：`E:\wsl\Ubuntu\ext4.vhdx` 存在且在增长位。

- [x] **Step 4: 安装工具链**
→ 已完成：apt 已换清华源（`mirrors.tuna.tsinghua.edu.cn`）；版本 cmake 4.2.3 / g++ 15.2.0 / git 2.53.0 / python 3.14.4；hello-world 编译运行 `BUILD_OK`。
> 注：WSL NAT 模式下 localhost 代理不可用（Clash 127.0.0.1:7890 不通）。GitHub 相关操作走 Windows 侧（有代理）完成后拷入 WSL；apt 走清华源直连，不受影响。

```bash
sudo apt update
sudo apt install -y build-essential cmake git python3 python3-pip
cmake --version && g++ --version | head -1
```

- [ ] **Step 5: 记录版本到 README 环境段（随 Task 15 一并提交，此处不单独 commit）**
→ 版本已记录于本 Task 上方注释，README 待 Task 15 编写时统一收录。

---

### Task 2: vendor skynet 并跑通节点

**Files:**
- Create: `server/skynet/`（clone）
- Create: `server/etc/config`
- Create: `server/test/bootstrap.lua`

**Interfaces:**
- Produces: `bash server/deploy/build.sh` 可编出 `server/skynet/skynet`；`./skynet ../etc/config` 启动并打印 `TICKKART_BOOT_OK`。

- [x] **Step 1: 在 Windows 侧 clone（代理已开，WSL 内克隆走同一代理更稳）并去 .git**
→ 已完成：`--depth 1 -c core.autocrlf=false` 浅克隆（避免 CRLF 弄坏 Makefile），去 `.git` 后 2.4MB。
> 踩坑：skynet 的 `3rd/jemalloc` 是 **git 子模块**，浅克隆后为空 → `make` 报 `autogen.sh Error 128`。补救：在 Windows 侧单独 `git clone --depth=1 https://github.com/jemalloc/jemalloc.git`（记录版本 d9965ab）后合并进 `server/skynet/3rd/jemalloc` 并删嵌套 `.git`。

```powershell
cd e:\pro\TickKart
git clone --depth 1 -c core.autocrlf=false https://github.com/cloudwu/skynet.git server/skynet
git clone --depth 1 https://github.com/jemalloc/jemalloc.git server/_jemalloc
# 合并 _jemalloc/* 到 server\skynet\3rd\jemalloc\，删两个 .git
Remove-Item -Recurse -Force server\skynet\.git
```

- [x] **Step 2: 写节点配置**
→ 已完成。⚠️ 原记录有误，已修正：**不要写 `daemon = false`**——skynet 的 `daemon` 键语义是 **pidfile 路径**，Lua 布尔 `false` 会被序列化成字符串 `"false"` 当作 pidfile 触发 daemon 化（fork 到后台、日志进 /dev/null、父进程退出码 0，表现为“启动即静默退出”）。不写此键即前台运行。

`server/etc/config`（实际生效版本）：
```lua
thread = 2
harbor = 0
start = "main"
bootstrap = "snlua bootstrap"

-- 路径均相对 server/ 运行目录；skynet 库在 ./skynet/，业务服务在 ./service/
lua_path = "./skynet/lualib/?.lua;./skynet/lualib/?/init.lua"
lua_cpath = "./skynet/luaclib/?.so"
lualoader = "./skynet/lualib/loader.lua"
luaservice = "./skynet/service/?.lua;./service/?.lua;./skynet/service/?/init.lua;./service/?/init.lua"
cpath = "./skynet/cservice/?.so"
```
> 说明：`lua_path/lua_cpath/luaservice/lualoader/cpath` 的默认值都是 **相对 CWD** 的（`./service/?.lua` 等），我们从 `server/` 运行时均需显式指向 `./skynet/` 下的库；logger 是 cservice（`logger.so`），缺 `cpath` 会导致启动失败。

- [x] **Step 3: 写启动入口与引导测试服**
→ 已完成：`server/service/main.lua` 打印 `TICKKART_BOOT_OK` 并 `newservice("test_bootstrap")`；`server/service/test_bootstrap.lua` 打印 `TEST_BOOTSTRAP_OK`（采用计划中的“复制为 service 下文件”方案）。

`server/service/main.lua`（本任务只起一个打印服务）：
```lua
local skynet = require "skynet"
skynet.start(function()
    skynet.error("TICKKART_BOOT_OK")
    skynet.newservice("test_bootstrap")
end)
```

`server/service/test_bootstrap.lua`（注册为 `test_bootstrap`）：
```lua
local skynet = require "skynet"
skynet.start(function()
    skynet.error("TEST_BOOTSTRAP_OK")
end)
```

- [x] **Step 4: 构建并冒烟（在 WSL 内）**
→ 已完成：补装 `libreadline-dev`（内置 Lua 需 readline）与 `autoconf`（jemalloc autogen 需要）；`make linux -j4` 编出 10MB 二进制；从 `server/` 运行日志依次 `LAUNCH ...` → `TICKKART_BOOT_OK` → `LAUNCH snlua test_bootstrap` → `TEST_BOOTSTRAP_OK`，kill 后进程零残留。

```bash
wsl -u root apt-get install -y libreadline-dev autoconf
cd /mnt/e/pro/TickKart/server/skynet && make linux -j4
cd /mnt/e/pro/TickKart/server && ./skynet/skynet etc/config   # 观察两行 OK 后 Ctrl+C
```

- [x] **Step 5: Commit**
→ 已提交（构建产物与 jemalloc autogen 生成物由 .gitignore 排除，源码全部入库）。

---

### Task 3: Unity MCP 桥接验证

**Files:**
- Modify: `TickKart/Packages/manifest.json`（已在设计中写入 `com.coplaydev.unity-mcp@v10.3.0`）
- Modify: `TickKart/Packages/packages-lock.json`（Unity 自动写）

**Interfaces:**
- Produces: MCP 工具 `read_console`/`manage_scene` 能真实返回 Unity 编辑器数据。

- [x] **Step 1: 让 Unity 重新解析包**（用户点击 Unity 窗口触发；或关闭重开工程）
等待 Editor.log 出现 `com.coplaydev.unity-mcp` 的 resolve 与编译完成。→ 已完成：UPM 从 git URL 解析成功，bridge 编译通过。

- [x] **Step 2: 用 MCP 验证桥接**

调用 `unityMCP.read_console {action:"get", count:"3", types:["all"]}`。
预期：返回编辑器 console 条目（非 `No Unity Editor instances found`）。→ 已通过：日志 `StdioBridgeHost started on port 6400 (server=10.3.0)`。

- [x] **Step 3: 验收后 Commit**

```bash
git add TickKart/Packages/manifest.json TickKart/Packages/packages-lock.json
git commit -m "feat(unity): add MCP for Unity bridge v10.3.0"
```

---

### Task 4: simcore 占位运动学（TDD）

**Files:**
- Create: `simcore/CMakeLists.txt`
- Create: `simcore/include/simcore/sim.h`
- Create: `simcore/src/sim.cpp`
- Test: `simcore/tests/test_sim.cpp`

**Interfaces:**
- Produces（C ABI，后续 Task 6/12 依赖）：
```c
typedef struct { uint8_t id; float x, y, z; float yaw; float speed; uint32_t last_input_tick; } KartState; // 25B
typedef struct { float steer; float throttle; float brake; uint8_t buttons; } KartInput; // 13B
void sim_step(KartState* karts, int count, const KartInput* inputs,
              const float* arena_half, float dt); // arena_half: {half_x, half_z}
```
模拟规则（占位版）：`speed += (throttle*ACCEL - brake*BRAKE - DRAG)*dt`，clamp `[0, MAX_SPEED=30]`；`yaw += steer * TURN_RATE * (0.4 + 0.6*min(speed/MAX_SPEED,1)) * dt`；`pos += forward(yaw)*speed*dt`；`|x|>arena_half.x` 或 `|z|>arena_half.z` 时贴边并 `speed *= 0.75`。

- [x] **Step 1: 写失败测试** `simcore/tests/test_sim.cpp`：→ 已落地（两处断言笔误按下方修订版修正）

```cpp
#include <gtest/gtest.h>
#include "simcore/sim.h"

TEST(Sim, ThrottleMovesForward) {
    // 约定 forward = (sin(yaw), cos(yaw))，yaw=0 朝 +z（与 Unity 一致）
    KartState k{1, 0, 0, 0, 0, 0, 0};
    KartInput in[1] = {{0.f, 1.f, 0.f, 0}};
    float half[2] = {50.f, 50.f};
    for (int i = 0; i < 30; ++i) sim_step(&k, 1, in, half, 1.f/30.f);
    EXPECT_FLOAT_EQ(k.x, 0.f);       // 直行 yaw=0 不偏航
    EXPECT_GT(k.z, 3.0f);            // 1s 加速后应前进超过 3m
    EXPECT_LT(k.z, 15.0f);
}

TEST(Sim, SteeringTurnsYaw) {
    KartState k{1, 0, 0, 0, 0, 10, 0};
    KartInput in[1] = {{1.f, 1.f, 0.f, 0}};
    float half[2] = {50.f, 50.f};
    for (int i = 0; i < 15; ++i) sim_step(&k, 1, in, half, 1.f/30.f);
    EXPECT_GT(k.yaw, 0.05f);
}

TEST(Sim, BrakeStopsAndClampsZero) {
    KartState k{1, 0, 0, 0, 0, 5, 0};
    KartInput in[1] = {{0.f, 0.f, 1.f, 0}};
    float half[2] = {50.f, 50.f};
    for (int i = 0; i < 60; ++i) sim_step(&k, 1, in, half, 1.f/30.f);
    EXPECT_FLOAT_EQ(k.speed, 0.f);
}

TEST(Sim, ArenaClampSlows) {
    // yaw = pi/2 朝 +x 方向，确保本步真的会撞到 x=50 的墙
    KartState k{1, 49.9f, 0, 0, 1.5707964f, 30, 0};
    KartInput in[1] = {{0.f, 1.f, 0.f, 0}};
    float half[2] = {50.f, 50.f};
    sim_step(&k, 1, in, half, 1.f/30.f);
    EXPECT_LE(k.x, 50.0f);
    EXPECT_LT(k.speed, 30.0f);
}
```

`simcore/CMakeLists.txt`：
```cmake
cmake_minimum_required(VERSION 3.20)
project(tickkart_native CXX)
set(CMAKE_CXX_STANDARD 17)
add_library(simcore STATIC src/sim.cpp)
target_include_directories(simcore PUBLIC include)
target_compile_options(simcore PRIVATE -fno-fast-math $<$<CXX_COMPILER_ID:MSVC>:/fp:precise>)
option(BUILD_TESTS "build tests" ON)
if(BUILD_TESTS)
  # gtest 已 vendor 到 third_party/googletest（v1.14.0；WSL 无 GitHub 出网，弃用 FetchContent）
  set(INSTALL_GTEST OFF CACHE BOOL "" FORCE)
  set(BUILD_GMOCK OFF CACHE BOOL "" FORCE)
  add_subdirectory(third_party/googletest)
  enable_testing()
  add_executable(tests tests/test_sim.cpp)
  target_link_libraries(tests simcore GTest::gtest_main)
  add_test(NAME unit COMMAND tests)
endif()
```

- [x] **Step 2: 运行确认失败**

```bash
wsl -d Ubuntu -u <wsl-user> bash -c "cd /mnt/e/pro/TickKart/simcore && cmake -S . -B build"
```
预期：编译失败（sim.h/sim.cpp 不存在）。→ 实际：configure 阶段即报红 `No SOURCES given to target: simcore`（src/sim.cpp 未创建），符合 TDD 红。

- [x] **Step 3: 最小实现** `simcore/include/simcore/sim.h`：

```c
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
```

`simcore/src/sim.cpp`（完整实现，数值即 Global Constraints 允许的占位参数）：
```cpp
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
```

- [x] **Step 4: 运行确认通过**

```bash
cmake --build build -j4 && ./build/tests --gtest_brief=1
```
预期：4 tests PASS。→ 实际：4/4 PASS，`ctest --test-dir build` 1/1 passed。

- [x] **Step 5: Commit**（2026-12-13 经用户确认后提交）

```bash
git add simcore && git commit -m "feat(simcore): placeholder kart kinematics with C ABI"
```

> **执行备注（2026-12-13）**：① gtest v1.14.0（f8d7d77）已 vendor 到 `simcore/third_party/googletest`，CMake 用 `add_subdirectory` 替代 FetchContent（WSL 内无 GitHub 出网，与 skynet vendor 同策略）；② 测试原稿两处笔误已修：`ThrottleMovesForward` 按实现约定 forward=(sin yaw, cos yaw)（yaw=0 朝 +z，与 Unity 一致）改断言 z；`ArenaClampSlows` 原稿 yaw=0 沿 +z 走撞不到 x 墙，改 yaw=π/2 确保真实触发贴墙减速；③ 所有 WSL 命令需显式 `-d Ubuntu -u <wsl-user>`——Docker Desktop 启动后把 WSL 默认分发改成了 docker-desktop。

---

### Task 5: 协议编解码 + 黄金样本（TDD）

**Files:**
- Create: `simcore/include/simcore/protocol.h`
- Create: `simcore/src/protocol.cpp`
- Create: `simcore/tests/test_protocol.cpp`
- Modify: `simcore/CMakeLists.txt`（`src/protocol.cpp` 加入 `simcore` 库；`tests/test_protocol.cpp` 加入 tests 目标）
- Create: `shared/vectors/golden.json`

**Interfaces:**
- Produces（Task 6/11/12 依赖）：
```c
#define TC_MAGIC 0x544B
#define TC_VERSION 1
#define TC_CH_UNRELIABLE 0
#define TC_CH_KCP 1
// 类型
#define TC_MSG_HELLO 0
#define TC_MSG_INPUT 1
#define TC_MSG_SNAPSHOT 2
// 编码：返回写入字节数；缓冲区不足返回 -1
int tc_encode_header(uint8_t* out, int cap, uint8_t channel, uint32_t seq, uint32_t ack, uint32_t token_hash);
int tc_decode_header(const uint8_t* in, int len, uint8_t* channel, uint32_t* seq, uint32_t* ack, uint32_t* token_hash);
// INPUT: u8 count, count×(u32 tick, i8 steer, u8 throttle, u8 brake, u8 buttons)
int tc_encode_input(uint8_t* out, int cap, const uint32_t* ticks, const int8_t* steer,
                    const uint8_t* throttle, const uint8_t* brake, const uint8_t* buttons, int count);
// SNAPSHOT: u32 tick, u8 n, n×KartState(25B，小端逐字段)
int tc_encode_snapshot(uint8_t* out, int cap, uint32_t tick, const void* karts, int n);
```
包头字段小端。`steer` 量化：`int8(-127..127) = round(steer*127)`。

- [x] **Step 1: 黄金样本** `shared/vectors/golden.json`（人工构造、测试对照）：

```json
{
  "header": {"channel": 0, "seq": 1, "ack": 0, "token_hash": 3735928559,
             "hex": "4b54 01 00 01000000 00000000 efbeadde"},
  "input":  {"ticks": [10], "steer": [-127], "throttle": [255], "brake": [0], "buttons": [1],
             "hex": "01 0a000000 81 ff 00 01"},
  "snapshot": {"tick": 7, "karts": [{"id":1,"x":1.5,"y":0.0,"z":-2.0,"yaw":0.5,"speed":3.0,"last_input_tick":6}],
             "hex": "07000000 01 01 0000c03f 00000000 000000c0 0000003f 00004040 06000000"}
}
```
（hex 内含空格仅用于可读性；测试先去空格再逐字节比较。实现必须与样本逐字节一致；若实现中发现样本录错，须同时修正样本和 C++/C# 两侧测试，并在提交信息中注明“golden 修正”。）

- [x] **Step 2: 写失败测试** `simcore/tests/test_protocol.cpp`：读取 golden.json 的 hex，调用 encode 断言逐字节相等；再 decode 断言字段回读一致。
（实现 JSON 解析用简单查找字符串即可，避免引入依赖。）→ 已落地：golden 路径由 CMake 注入 `GOLDEN_JSON` 绝对路径；注意 gtest `ASSERT_*` 不能用于返回非 void 的函数（初次编译报错已改 ADD_FAILURE）。

- [x] **Step 3: 运行确认失败** `cmake --build build -j4` → 链接错误（tc_* 未定义）。→ 实际：configure 阶段报红 `add_library ... Cannot find source file: src/protocol.cpp`（比预期更早，同属 TDD 红）。

- [x] **Step 4: 实现** `protocol.h/protocol.cpp`：小端逐字节写入（`put_u16/put_u32/put_f32` 用 memcpy + 字节序转换），严格按上方布局。→ 实际：新增 `put_u8/put_u32/put_f32` 小端助手；`sim.h` 加 `#pragma pack(1)`（KartState=25B/KartInput=13B，与 Task 6 Lua blob、Unity P/Invoke 对齐，static_assert 守护）；接口在计划基础上补 `tc_decode_input/tc_decode_snapshot`（服务端解包需要）及 `TC_HEADER_SIZE` 等常量。

- [x] **Step 5: 运行确认通过 + Commit**（确认通过已完成；提交待用户指令）

```bash
cmake --build build -j4 && ./build/tests --gtest_filter='Protocol*'
git add simcore shared && git commit -m "feat(protocol): binary codec with golden vectors"
```

> **执行备注（2026-12-13）**：① 验证：7/7 gtest PASS（4 sim + 3 protocol），ctest 1/1 passed；② 规格正文写"包头 13 字节"与字段和（2+1+1+4+4+4=16）矛盾，golden 样本也是 16B——以字段布局为准，实现按 **16B 包头**，规格的"13 字节"应视为笔误；③ steer 量化约定 `int8(-127..127)=round(steer*127)`，编解码函数收量化后数组，量化在调用方；④ golden 写入的是**含 speed 的 25B KartState**（规格 SNAPSHOT 列表漏写 speed，但 golden/任务描述均含——以 golden 为准，S2-4 协议 v2 再加字段无冲突）。

### Task 6: skynet C 模块 tickkart_core（sim 桥）

**Files:**
- Create: `server/luaclib/tickkart_core.c`
- Create: `server/luaclib/CMakeLists.txt`

**Interfaces:**
- Produces: Lua 侧可 `local core = require "tickkart_core"`，`core.sim_step(state_blob, input_blob, n, half_x, half_z, dt) -> state_blob`；要求 skynet 的 Lua 5.4 ABI。→ 实际：本仓库 vendored Lua 为 **5.5**（lua.h `LUA_VERSION_MINOR_N=5`），与 skynet 同源编译，ABI 以 vendored lua.h 为准。

- [x] **Step 1: 写 C 桥**（采用下方修正版 userdata 拷贝方案；blob 尺寸校验 n×25B / n×13B，n<=0 也拒绝）

```c
#include <lua.h>
#include <lauxlib.h>
#include <string.h>
#include "simcore/sim.h"
#define STATE_SIZE ((int)sizeof(KartState))
#define INPUT_SIZE ((int)sizeof(KartInput))

static int l_sim_step(lua_State* L) {
    size_t slen, ilen;
    const char* s = luaL_checklstring(L, 1, &slen);
    const char* i = luaL_checklstring(L, 2, &ilen);
    int n = (int)luaL_checkinteger(L, 3);
    float half[2] = {(float)luaL_checknumber(L, 4), (float)luaL_checknumber(L, 5)};
    float dt = (float)luaL_checknumber(L, 6);
    if ((int)slen != n * STATE_SIZE || (int)ilen != n * INPUT_SIZE)
        return luaL_error(L, "blob size mismatch");
    lua_pushlstring(L, s, slen);                 /* 复制到栈顶可写字符串 */
    char* out = (char*)lua_tostring(L, -1);
    sim_step((KartState*)out, n, (const KartInput*)i, half, dt);
    return 1;
}

int luaopen_tickkart_core(lua_State* L) {
    luaL_Reg api[] = {{"sim_step", l_sim_step}, {NULL, NULL}};
    luaL_newlib(L, api);
    lua_pushinteger(L, STATE_SIZE); lua_setfield(L, -2, "STATE_SIZE");
    lua_pushinteger(L, INPUT_SIZE); lua_setfield(L, -2, "INPUT_SIZE");
    return 1;
}
```
注意：`lua_tostring` 直接改栈上字符串需确保是"可写且未被内部化"——正确做法是 `luaL_Buffer`/`lua_newuserdata` 拷贝后处理，提交前替换为：
```c
char* out = lua_newuserdatauv(L, slen, 0); memcpy(out, s, slen);
sim_step((KartState*)out, n, (const KartInput*)i, half, dt);
lua_pushlstring(L, out, slen);               /* 转回 string 返回 */
lua_remove(L, -2);                           /* 丢弃 userdata */
return 1;
```

- [x] **Step 2: 构建为 .so**（输出 `server/luaclib/tickkart_core.so`，链接 simcore 静态库 + skynet 的 `lua` 头）→ 已落地，实际 CMake 见下（去 PkgConfig、启用 CXX、加 PIC、子工程关测试；构建目录 `server/build/luaclib` 已被 .gitignore 覆盖）

```cmake
cmake_minimum_required(VERSION 3.20)
project(tickkart_core C CXX)   # simcore 是 C++17，需要启用 CXX
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)   # simcore 静态库要编成 PIC 才能链进 .so
set(BUILD_TESTS OFF CACHE BOOL "" FORCE)  # 子工程不构建 simcore 的 gtest
add_subdirectory(../../simcore ${CMAKE_BINARY_DIR}/simcore)
add_library(tickkart_core SHARED tickkart_core.c)
target_include_directories(tickkart_core PRIVATE ../skynet/3rd/lua)
target_link_libraries(tickkart_core simcore)
set_target_properties(tickkart_core PROPERTIES PREFIX "" LIBRARY_OUTPUT_DIRECTORY ${CMAKE_SOURCE_DIR})
```

- [x] **Step 3: 冒烟**。→ 实际通过：日志 `CORE_STEP_OK true z=0.012`，零残留；另回归 main 启动（`TICKKART_BOOT_OK`+`TEST_BOOTSTRAP_OK`）不受影响。`server/test/test_core.lua`：
```lua
local skynet = require "skynet"
skynet.start(function()
    local core = require "tickkart_core"
    -- KartState 布局（25B，无对齐）：u8 id, f32 x,y,z,yaw,speed, u32 last_input_tick
    local st = string.pack("BfffffI4", 1, 0,0,0, 0, 0, 0)
    -- KartInput 布局（13B）：f32 steer,throttle,brake, u8 buttons
    local inp = string.pack("fffB", 0, 1, 0, 0)
    local out = core.sim_step(st, inp, 1, 50, 50, 1/30)
    local id, x = string.unpack("Bf", out)
    skynet.error("CORE_STEP_OK", tostring(x > 0))
    skynet.exit()
end)
```
（第一条 pack 为草稿行，执行时删除；以 `sim.h` 字段顺序写死并加注释。）

启动 `./skynet ../etc/config` 前临时把 main 换成该测试（或 `./skynet/skynet etc/config` + 控制台 `newservice test_core`）。预期日志 `CORE_STEP_OK true`。→ 实际：用 `sed` 生成临时 config（start="test_core"，`/tmp/config.test`）+ `timeout -s KILL 6` 兜底，不临时改 main；注意 `require` 走 **lua_cpath**（不是 C service 的 `cpath`）——已在 `etc/config` 的 lua_cpath 追加 `./luaclib/?.so`，luaservice 追加 `./test/?.lua`；断言按 forward=(sin,cos) 约定检查 z>0（原稿检查 x 与约定不符已改）。

- [x] **Step 4: Commit**（已随 e1d0a63 提交）

```bash
git add server/luaclib server/test/test_core.lua
git commit -m "feat(server): skynet C module bridging simcore"
```

> **执行备注（2026-12-13）**：① C 桥采用 userdata 拷贝方案（`lua_newuserdatauv`+`memcpy`），不在 Lua 字符串上直接改；② 模块 .so 输出 `server/luaclib/tickkart_core.so`（已在 .gitignore 的 `*.so` 覆盖内，不入库，Task 15 build.sh 重建）；③ 冒烟数值自洽：z≈0.012=(12-1.5)·dt²；④ `etc/config` 两处改动：`lua_cpath` 追加 `./luaclib/?.so`、`luaservice` 追加 `./test/?.lua`（均以相对 server/ 运行目录为准）。

### Task 7: gate TCP + JSON 帧 + 登录/agent

**Files:**
- Create: `server/service/config.lua`、`server/service/json.lua`、`server/service/tcp_gate.lua`、`server/service/agent.lua`
- Modify: `server/service/main.lua`（randomseed + 启动 tcp_gate）、`server/etc/config`（lua_path 追加 `./service/?.lua`）
- Create: `tools/smoke/tcp_login.py`

**Interfaces:**
- Produces: TCP 9001 接受 `login{name}`，回 `session{player_id,token,udp_port}`；agent 服务地址注册到 `PLAYER_REGISTRY`；帧格式 `u32 BE len + JSON`。

- [x] **Step 1: 常量与冒烟脚本先行**

`server/service/config.lua`：
```lua
return {
    TCP_PORT = 9001,
    UDP_PORT = 9002,
    MAX_PLAYERS_PER_ROOM = 4,
    TICK_HZ = 30,
    TICK_DT = 1/30,
    RECONNECT_GRACE_S = 60,
    SNAPSHOT_HZ = 30,
}
```

`tools/smoke/tcp_login.py`（失败预期：连接拒绝）：
```python
import socket, json, struct
s = socket.create_connection(("127.0.0.1", 9001), timeout=3)
def send(obj):
    b = json.dumps(obj).encode()
    s.sendall(struct.pack(">I", len(b)) + b)
def recv():
    n = struct.unpack(">I", s.recv(4))[0]
    return json.loads(s.recv(n))
send({"type": "login", "name": "smoke1"})
r = recv()
assert r["type"] == "session" and r["player_id"] >= 1 and r["udp_port"] == 9002
print("TCP_LOGIN_OK", r)
```

- [x] **Step 2: 运行确认失败** `python3 tools/smoke/tcp_login.py` → `ConnectionRefusedError`（已在 WSL 内跑，同 Task 6 的 python3）。

- [x] **Step 3: 实现 gate（skynet socket 模式，参考 skynet 自带 `examples/gateserver.lua` 的分包写法）**

`server/service/gate.lua` 核心（完整可运行骨架）：
```lua
local skynet = require "skynet"
local socket = require "skynet.socket"
local cfg = require "config"

local function frame_parse(conn, data)      -- 粘包切分：u32 BE len + body
    conn.buf = conn.buf .. data
    while #conn.buf >= 4 do
        local len = string.unpack(">I4", conn.buf)
        if #conn.buf < 4 + len then return end
        local body = conn.buf:sub(5, 4 + len)
        conn.buf = conn.buf:sub(5 + len)
        conn.on_message(body)
    end
end

local gid = 0
local function accept(fd, addr)
    gid = gid + 1
    local conn = { fd = fd, buf = "", addr = addr }
    conn.on_message = function(body)
        local ok, msg = pcall(function() return require("json").decode(body) end)
        if not ok then socket.close(fd) return end
        if msg.type == "login" then
            local agent = skynet.newservice("agent")
            local ret = skynet.call(agent, "lua", "login", gid, msg.name, cfg.UDP_PORT)
            socket.start(fd, function(_, data) frame_parse(conn, data) end)
            ret.type = "session"
            local out = require("json").encode(ret)
            socket.write(fd, string.pack(">I4", #out) .. out)
        end
    end
    socket.start(fd)
end

skynet.start(function()
    local listen = socket.listen(cfg.TCP_PORT)
    socket.start(listen, accept)
    skynet.error("GATE_LISTEN", cfg.TCP_PORT)
end)
```
（JSON 库使用 skynet 自带的 `lua_cjson`（`require "cjson"`），上面 `require("json")` 统一替换为 `cjson`。）

`server/service/agent.lua`：
```lua
local skynet = require "skynet"

-- 每个连接一个 agent 服务实例：玩家状态直接存实例字段，不需要再做 gid → 表的映射
local conn_id, name_, token

skynet.start(function()
    skynet.dispatch("lua", function(_, _, cmd, ...)
        if cmd == "login" then
            local gid, name, udp_port = ...
            conn_id, name_ = gid, name
            token = math.random(1, 2^31 - 1)
            local pid = skynet.self()  -- 简化：player_id 直接用服务地址
            skynet.ret(skynet.pack({ player_id = pid, token = token, udp_port = udp_port }))
        end
    end)
end)
```
（`player_id` 的最终形态：用 agent 服务地址，房间与 udp_rt 通过它 `skynet.send`；token 用 `math.random` 种子在 main 中按时间初始化；Task 8 再在 agent 实例上补 `fd`（经 gate 的 `gate_send` 回写）与所在 room 地址。）

- [x] **Step 4: 运行确认通过**（WSL 起服务端，Windows 侧跑 python3 同一脚本；`127.0.0.1` 用 WSL 镜像网络或改连 WSL IP）
预期输出 `TCP_LOGIN_OK {...}`。

- [ ] **Step 5: Commit**

```bash
git add server/service tools/smoke && git commit -m "feat(server): tcp gate with json framing and login session"
```

> **执行备注（2026-12-13）**：① **vendor skynet 无 cjson**（3rd 目录无它），自写极简 `service/json.lua`（扁平对象够用）；`require "config"/"json"` 需要 `lua_path` 追加 `./service/?.lua`（已改 etc/config）。② vendor 的 socket 为**协程式阻塞读**（`socket.read(fd, sz)` 读定长），实际实现用 `read(fd,4)`+`read(fd,len)` 替代原稿的 frame_parse 回调攒包；注意 read 失败返回 `false`（不是 nil）。③ **服务不能叫 gate**：`skynet/service/gate.lua` 是引擎自带同名服务，luaservice 中排在前面会抢先命中（现象：服务静默无声、没有 GATE_LISTEN），改名 `tcp_gate.lua`。④ 冒烟在 WSL 内同机跑（TCP 回环无跨网问题）；Windows→WSL localhost 转发与 UDP 回环留到 Task 9 再验。⑤ 实际输出：`TCP_LOGIN_OK {'type': 'session', 'player_id': 11, 'udp_port': 9002, 'token': 695722146}`，EXIT=0，零残留；main 回归 TICKKART_BOOT_OK/TEST_BOOTSTRAP_OK 正常。

---

### Task 8: room_mgr + 进房/准备/倒计时

**Files:**
- Create: `server/service/room_mgr.lua`、`server/service/room.lua`
- Modify: `server/service/agent.lua`（转发 join_room/ready/push/disconnect）、`server/service/tcp_gate.lua`（注册名 + "send" 出口 + fd 透传）、`server/service/main.lua`（启动 room_mgr）
- Create: `tools/smoke/room_flow.py`

**Interfaces:**
- Consumes: Task 7 的帧协议与 agent。
- Produces: `join_room{key}` → `room_joined{room_id, members[]}`；`ready{}` → 广播 `room_state`；全员 ready(≥2) → `countdown`(3s) → `race_start{track:"track01"}`；错误码 `ROOM_FULL/IN_RACE`。

- [x] **Step 1: 冒烟脚本（失败预期）** `tools/smoke/room_flow.py`：两个连接各 login → join 同 key → 各发 ready → 双方先收到 `room_state` 中 ready 全为 true，再收到 `countdown`，3s 内收到 `race_start`。（实做还验：倒计时中取消准备 → 回 Ready、原 3s 窗口内无 race_start、重新准备后再次发车）

- [x] **Step 2: 实现 room_mgr**（key→room 地址表；空房回收）：
```lua
local skynet = require "skynet"
local cfg = require "config"
local rooms = {}                    -- key -> { addr = room_service, count = n }
skynet.start(function()
    skynet.dispatch("lua", function(_, _, cmd, ...)
        if cmd == "join" then
            local key, agent = ...
            local r = rooms[key]
            if not r then
                local addr = skynet.newservice("room", key)
                rooms[key] = { addr = addr, count = 0 }
            end
            if r and r.count >= cfg.MAX_PLAYERS_PER_ROOM then
                skynet.ret(skynet.pack({ ok = false, code = "ROOM_FULL" }))
            end
            rooms[key].count = rooms[key].count + 1
            skynet.ret(skynet.pack({ ok = true, room_id = rooms[key].addr }))
        end
    end)
end)
```
（agent 侧在 join 成功后 `skynet.send(room_addr, "lua", "enter", self, name, token)`；room 到 agent 的消息用 `skynet.send(agent_addr, "lua", "push", json_msg)`，agent 再经 gate 的 fd 写回——gate 需注册 `gate_send(fd, json)` 接口，通过 `skynet.send("gate","lua","send", fd, body)`。）

- [x] **Step 3: 实现 room 的最小状态机**：`Ready → Countdown → Racing`；全员 ready 时用 `skynet.timeout(300, ...)`（300×10ms=3s）中转，期间收到 leave 则回 Ready；倒计时结束向全房广播 `race_start`。

- [x] **Step 4: 运行确认通过** `python3 tools/smoke/room_flow.py` → 断言全过。

- [ ] **Step 5: Commit** `git add ... && git commit -m "feat(server): room manager and race countdown flow"`

> **执行备注（2026-12-14）**：① **这版 skynet 没有 `skynet.register`**（在 `skynet.manager` 模块里），room_mgr/tcp_gate 需 `require "skynet.manager"`——vendor 版本坑 +1。② 架构微调：room_mgr 不维护成员计数，**join 时直接 `skynet.call(room, "enter")`**，满员（`ROOM_FULL`）/比赛中（`IN_RACE`）判断都在 room 内；空房时 room 通知 `room_mgr.empty` 后自毁，room_mgr 删映射（日志验证 `ROOM_LEAVE 0 → ROOM_RECLAIM`）。③ gate 注册名 `tcp_gate` 并提供 `"send"` 出口（agent 把 JSON 字符串交回 gate 包帧写 fd）；agent 登录参数多传 `fd`；玩家 TCP 断开 → agent 收到 `disconnect` → 退房自毁。④ 倒计时取消触发条件比原稿宽：**倒计时中任何人取消准备或房间成员变化都会作废倒数**（`countdown_gen` 代号废掉旧 `skynet.timeout` 回调）；`race_start` 暂不带槽位号（Task 10 分配）。⑤ 实测：`ROOM_FLOW_OK {'dt': 2.99, 'members': 2, 'track': 'track01', 'cancel': True}`，EXIT=0，零残留；日志链完整 ROOM_COUNTDOWN → ROOM_COUNTDOWN_CANCEL → ROOM_COUNTDOWN → ROOM_RACE_START → ROOM_LEAVE/ROOM_RECLAIM；tcp_login.py 回归通过。

---

### Task 9: udp_rt —— HELLO 绑定 / INPUT 收包 / SNAPSHOT 回显

**Files:**
- Create: `server/service/udp_rt.lua`
- Modify: `server/service/agent.lua`（login 注册 token→pid；进/离房同步 set_room）、`server/service/main.lua`（先启动 udp_rt）
- Create: `tools/smoke/udp_move.py`

**Interfaces:**
- Consumes: Task 5 包头（16B 小端）、Task 7 的 token/udp_port、Task 8 房间。
- Produces: UDP 9002；`HELLO` 绑定 `token_hash→addr`；收到 `INPUT` 转发 `skynet.send(room,"lua","inputs",player,blob)`；`skynet.send("udp_rt","lua","snapshot",room,player_ids,blob)` 向这些玩家的已绑定地址下发快照（Task 10 接入）；`register_token`/`set_room` 为 agent→udp_rt 的内部协议。

- [x] **Step 1: 冒烟脚本（失败预期）**：login → join/ready 等待 race_start → 发 HELLO（token_hash = token & 0xFFFFFFFF）→ 500ms 内收到类型=2 的 SNAPSHOT；发 2s 满油门 INPUT 后，快照中己方 x 增大。

- [x] **Step 2: 实现 udp_rt**（skynet socket udp API 以 vendor 版 `skynet.socket` 为准）：
```lua
local skynet = require "skynet"
local socket = require "skynet.socket"
local cfg = require "config"
local BIND = {}            -- token_hash -> { addr = "ip:port", agent = addr }
local seq_out = 0

local function handler(id, data, addr)
    local magic, ver, ch, seq, ack, th = string.unpack("<HBBI4I4I4", data)
    if magic ~= 0x544B or ver ~= 1 then return end
    if ch == 0 then
        local t = data:byte(14)
        if t == 0 then BIND[th] = { addr = addr }                 -- HELLO
        elseif t == 1 then                                        -- INPUT
            local player = BIND[th] and BIND[th].player
            if player then skynet.send(player_room[player], "lua", "inputs", player, data:sub(15)) end
        end
    elseif ch == 1 then
        require("kcp_rt").feed(th, data:sub(14))                  -- Task 11 接入；S1 首跑留空函数
    end
end

skynet.start(function()
    local id = socket.udp(function(...) handler(...) end)         -- 以 vendor API 为准（udp(host, port) 形式时改传参）
    skynet.error("UDP_RT_LISTEN", cfg.UDP_PORT)
end)
```

- [x] **Step 3: 运行确认通过** `python3 tools/smoke/udp_move.py`。
- [ ] **Step 4: Commit** `git commit -m "feat(server): udp realtime gateway with hello bind and input intake"`

> **执行备注（2026-12-14）**：① 包头以 `protocol.h`/`protocol.cpp` 为准是 **16B**（规格 5.3 正文写 13 字节是旧口径）：`<HBBI4I4I4` = magic/ver/ch/seq/ack/token_hash；ch=0 payload 首字节在 `data:byte(17)`、正文 `data:sub(18)`——上面草稿代码里的 `byte(14)`/`sub(15)` 作废。② vendor UDP API 实测：`socket.udp(cb, "0.0.0.0", port)` 返回 socket id；回调是 `cb(data, from)`（**两个参数、无 id**），`from` 是**二进制地址串**（不是 "ip:port" 文本），原样回给 `socket.sendto(udp_id, from, pkt)`；要文字用 `socket.udp_address(from)` → ip, port（测试日志 127.0.0.1:xxxxx）。③ **服务名注册坑 +1**：`skynet.send("udp_rt",...)` 前必须 `require "skynet.manager"` + `skynet.register("udp_rt")`；漏掉时发送**静默丢失且无报错日志**，现象是 `UDP_HELLO ... player=nil`。④ 接入管线微调：草稿的“gate session 前启动”未采用；改为 main 启动 udp_rt，agent 在 login 时 `register_token(token, pid)`（token<2^31 故 token_hash==token）、进房/离房时 `set_room(pid, room|false)`；udp_rt 收 INPUT 按 `PLAYER_ROOM[player]` `skynet.send(room,"lua","inputs",player,body)`（60 包全到，临时日志验证后已撤）。⑤ **SNAPSHOT 回显是占位**：udp_rt 自带 10Hz `echo_loop`（按最后帧 throttle 以 10m/s 推 x）；Task 10 删除 echo_loop（或先用开关禁用），改由 room tick 调已实现的 `"snapshot"` dispatch（room, player_ids, blob → TOKEN_OF[pid] 查 th → send_packet）；回包 ack 字段带回对端最新 seq。⑥ 校验（规格 5.5 S1 口径）：包长 ≤512B、magic/ver 校验、未绑定 token 丢弃并计数（`UDP_BAD_TOKEN` 每 100 次一条日志）、seq 回退丢弃、INPUT 长度不足丢弃；steer/throttle/brake 的 wire 类型天然限幅（i8/u8 整数），NaN 不适用，“超阈值断开”留 S4。⑦ 实测：`UDP_MOVE_OK {'x0': 0.0, 'x1': 11.0, 'frames': 60, 'tick0': 33, 'tick1': 44}`，HELLO→首快照 0.04~0.10s，`UDP_HELLO 127.0.0.1:xxxxx player=<pid>` 绑定成功；tcp_login.py / room_flow.py 回归通过；EXIT=0 零残留。WSL 内 127.0.0.1 回环 OK（Windows→WSL 的 UDP 验证留 Task 13）。

---

### Task 10: room 30Hz tick + sim 集成 + 快照广播；C++ bot 首版

**Files:**
- Modify: `server/service/room.lua`（tick 循环、sim、快照、inputs）、`server/service/udp_rt.lua`（删占位回显）、`server/service/agent.lua`（token 种子修复）、`server/service/room_mgr.lua`（join 串行化）、`tools/smoke/udp_move.py`（z 轴断言）、`.gitignore`
- Create: `tools/bot/`（CMake 工程：CMakeLists.txt、main.cpp、net.cpp/h，链接 simcore 静态库）
- Create: `tools/bot/README.md`

**Interfaces:**
- Consumes: Task 4/5/6 的 sim 与 blob 布局、Task 9 的 snapshot 广播。
- Produces: 房间在 Racing 状态每 tick 调 `core.sim_step`；快照 = `u32 tick, u8 n, n×KartState`；`race_start` 逐人发送并带 `slot`（= KartState.id）；bot 命令行 `tickkart_bot --room k1 --throttle 1 --seconds 5`，打印每秒己方车位姿（`[--host --udp-host --tcp-port --name]`）。

- [x] **Step 1: room tick 实现要点**（30Hz 精确节奏用 3/3/4 间隔轮转；blob 打包助手一并实现，与 `sim.h` 布局逐字段对应）：

```lua
local intervals = {3, 3, 4}      -- 单位 1/100s，平均 3.33 → 30Hz
local idx = 1

local function pack_karts(karts)        -- KartState 25B：u8 id, 5×f32, u32
    local parts = {}
    for i, k in ipairs(karts) do
        parts[i] = string.pack("BfffffI4", k.id, k.x, k.y, k.z, k.yaw, k.speed, k.last_input_tick)
    end
    return table.concat(parts)
end

local function unpack_karts(blob, karts)
    for i = 1, #karts do
        local off = (i - 1) * 25 + 1
        local id, x, y, z, yaw, speed, tick = string.unpack("BfffffI4", blob, off)
        local k = karts[i]
        k.id, k.x, k.y, k.z, k.yaw, k.speed, k.last_input_tick = id, x, y, z, yaw, speed, tick
    end
end

local function pack_inputs(inputs)      -- KartInput 13B：3×f32 + u8
    local parts = {}
    for i, v in ipairs(inputs) do
        parts[i] = string.pack("fffB", v.steer, v.throttle, v.brake, v.buttons)
    end
    return table.concat(parts)
end

local function next_tick()
    skynet.timeout(intervals[idx], tick)
    idx = idx % 3 + 1
end

function tick()
    if state == "Racing" then
        local n = #karts
        local st = pack_karts(karts)
        local inp = pack_inputs(current_inputs(n))   -- 无输入的玩家补中性帧 {0,0,0,0}
        st = core.sim_step(st, inp, n, 60, 60, cfg.TICK_DT)
        unpack_karts(st, karts)
        local snap = string.pack("<I4B", tick_count, n) .. st
        skynet.send("udp_rt", "lua", "snapshot", self, player_list, snap)
    end
    next_tick()
end
```
快照 tick 与 sim tick 同频（30Hz 全量，符合规格）。

- [x] **Step 2: bot 首版**（Windows 编译，连本地/WSL 服务端；协议头手写或链接 `simcore` 的 protocol 实现——bot 链接 protocol 静态库，零重复实现）。

- [x] **Step 3: 验证**：起服务端 + 2 个 bot 满油门 5s，日志 x 单调增且相差 <0.1m（同速并排）。（实际验证改为 z 轴非降，见备注①）

- [ ] **Step 4: Commit** `git commit -m "feat(server): room tick loop with sim and snapshot broadcast; add cpp bot"`

> **执行备注（2026-12-14）**：① **前进方向是 +z**：sim_core 约定 `forward=(sin yaw, cos yaw)`，初始 yaw=0 → 沿 +z（Task 4 已固定）；验证改为“z 非降 + 最终到 60 + 两 bot 每秒 z 相同”；场地半边长 60，满油约 3.4s 顶到 z=60 墙（WALL_LOSS 0.75 衰减后爬升），之后 z 恒 60。② room.lua：Racing 起 tick（`next_tick` 3/3/4 轮转，实测 30.01 ticks/s，间隔 29~40ms）；输入经 udp_rt `"inputs"` → `on_inputs` 解帧取最后一帧，wire→float 归一化（steer/127 clamp±1、throttle/255、brake/255），无新输入保持上次（S1 的“重复最近输入推进”，初值为中性帧）；每 tick `core.sim_step(pack_karts(), pack_inputs(), n, 60, 60, cfg.TICK_DT)` → 快照 `u32 tick,u8 n,n×KartState` → `skynet.send("udp_rt","lua","snapshot",self,pids,blob)`，udp_rt 对未绑定玩家跳过。③ **`race_start` 改为逐人发送并带 `slot`**（= 快照中 KartState.id，按进房顺序 0..n-1），客户端据此认领自己车。④ 赛中离场：`slot_of[pid]=nil` 且该槽输入清零（车位静止），快照仍含其 KartState；S1 不做删车/重排。⑤ udp_rt 的 Task 9 占位 `echo_loop` 及 `BIND.echo` 已删除，快照只来自 room。⑥ 冒烟 `udp_move.py`：改 z 断言，并改为“排空接收缓冲 0.15s 取最新快照”（原 z>10 提前 break 会停在 1.4s 的旧快照，误觉 30Hz 变慢）。⑦ **顺带修两个并发 bug**（2 bot 并发暴露）：(a) `agent.lua` 每个 agent 是独立 Lua VM，默认随机种子下首个 `math.random` 相同 → 同秒登录撞 token（实测 3 连登录同一个 508762212，`TOKENS[th]` 被后者覆盖致 A 的 UDP 映射到 B）；修：`skynet.start` 里 `math.randomseed(os.time() ~ skynet.self())`（probe 4 个 token 全唯一）。(b) `room_mgr.lua` 并发同 key join 各建一个房间（日志出现两次 `ROOM_CREATE k1`，两 bot 各在一人房互等）；修：`skynet.queue()` 把 join（查房/建服/enter）串行化。⑧ bot：`tools/bot/`（cmake -G Ninja + MinGW g++ 15.2，链 simcore 静态库零重复协议实现；net.cpp 封装 winsock/POSIX；main.cpp 流程 login→join→ready→race_start(slot)→HELLO→30Hz INPUT(恒定油门)→收 SNAPSHOT→每秒打印；极简 `"type":"..."` 子串 + `json_int` 解析；退出码 0=ok / 3=没快照或 z 回退）。⑨ WSL2 为 **NAT 模式**（非镜像）：Windows 侧 TCP 经 localhost 转发可连 127.0.0.1:9001，但 **UDP 不通** → bot 用 `--udp-host <wsl-ip>`（WSL eth0 IP）直连 9002 成功，server 日志 `UDP_HELLO ... <host-veth-ip>:xxxxx`（Windows vEthernet 源）。⑩ 实测（连跑两遍）：双 bot 满油 5s rc=0，每秒 z **完全相同**（t=1 5.425 / t=2 21.35~22.06 / t=3 48.642 / t=4 60.000 / BOT_DONE 60.000，diff=0.000 < 0.1），tick=150 snaps=150（30Hz 零丢）；回归 tcp_login/room_flow/udp_move 全绿（`UDP_MOVE_OK z1=24.27 tick1=65`）；EXIT=0 零残留。⑪ `.gitignore` 增 `/tools/bot/build/`。

---

### Task 11: KCP 可靠通道（服务端 + bot）

**Files:**
- Create: `server/luaclib/kcp/ikcp.c/h`（vendor skywind3000/kcp master 原文件）
- Create: `server/luaclib/kcp/lua_kcp.c`（skynet C 模块；`server/luaclib/CMakeLists.txt` 增 `lua_kcp` 目标 → `server/luaclib/lua_kcp.so`）
- Create: `server/service/kcp_rt.lua`（会话管理：per token 一个 ikcp，10ms 定时 update，完整消息投递 agent）
- Modify: `server/service/udp_rt.lua`（ch=1 分流：上行 `feed`、下行 `kcp_out`）
- Modify: `server/service/agent.lua`（login 时 register_token 到 kcp_rt；`kcp_msg` 回环回发）
- Modify: `server/service/main.lua`（启动 kcp_rt）
- Modify: `tools/bot/`（新增 `kcp_client.h/.cpp`；`main.cpp` 加 `--kcp-test/--loss/--delay`；`CMakeLists.txt` 编 ikcp 静态库）

**Interfaces:**
- Produces: ch=1 上任意 `race_event` 字节（≤400B）可靠有序送达；服务端脚本 `kcp_rt` 提供 `feed(token_hash, bytes)`、`send(token_hash, bytes)`、`register_token(token_hash, player)`；agent 接 `lua "kcp_msg"`（完整有序消息）。`lua_kcp`：`create(conv)`→userdata；`k:input/send/update` 返回产出包多返回值；`k:recv()`→msg|nil；`k:setmtu/nodelay/wndsize/waitsnd`。

- [x] **Step 1: C 模块**：封装 `create/input/recv/update/send/setmtu/nodelay/wndsize/waitsnd`（实际用“返回值出包”而非回调重入 Lua，见备注①）。
- [x] **Step 2: 服务端会话**：每个 token 懒创建；`skynet.timeout(1, update)` 10ms 驱动；`recv` 得到的完整消息投递给对应 agent。
- [x] **Step 3: bot 集成 ikcp + 事件回环测试**：bot 发 `PING`，服务端回 `PONG`（同字节反转），断网模拟 `--loss 0.3 --delay 100` 下 100 条不重不漏。
- [ ] **Step 4: Commit** `git commit -m "feat(net): kcp reliable event channel on server and bot"`

> **执行备注（2026-12-15）**：① **C 模块改为“返回值出包”而非 Lua 回调**：`lua_kcp` 的 input/send/update 把 ikcp output 回调收集的包以字符串多返回值返回（无产出返回 0 个值），Lua 侧 `{ k:input(bytes) }` 逐包 `skynet.send("udp_rt","lua","kcp_out",th,pkt)` 发出——避免在 ikcp C 回调里重入 Lua（栈保护/错误传播复杂），语义等价；另提供 nodelay/wndsize/waitsnd。② **MTU 480**：`480 + 16B 协议头 = 496 ≤ udp_rt MAX_PKT(512)`（ikcp 默认 1400 会被 udp_rt 长度上限静默丢弃）；conv = token_hash（两端一致）。③ `kcp_rt`：会话懒创建（首个 ch=1 包到达时打 `KCP_SESSION_NEW`）；`skynet.timeout(1, loop)` 10ms 驱动（`now_ms = skynet.now()*10`，10ms 粒度对 interval=10 足够）；KCP 参数两端统一 `nodelay(1,10,2,1)` + `wndsize(256,256)`；`TOKENS` 映射由 agent login 时 `register_token` 写入（与 udp_rt 同款）。④ udp_rt：ch=1 要求已 HELLO 绑定（`BIND[th]`，回包要用地址；未绑定走 `bad_token` 丢弃），载荷从第 17 字节起无 type 字节；下行新增 `send_kcp` + dispatch `kcp_out`（ch=1、16B 头 + KCP 包）。⑤ **回环语义**：agent 收到 `kcp_msg` 把字节反转 `body:reverse()` 经 `kcp_rt send` 原路回发（PONG = reverse(PING)）；S2 起换成比赛事件处理。⑥ bot：`--kcp-test N` 为独立模式（login → UDP HELLO → sleep 30ms 等绑定 → 不进房直接测 ch=1，退出码 0/4）；`--loss p`/`--delay ms` 为 bot 端双向模拟（出/入 UDP 各按概率丢 + 固定延迟队列保序，RNG 固定种子）；每条 PING = `PING%04d`（8B），校验回包按序 == reverse(PING)；`kcp_client.h/.cpp` 复用 `server/luaclib/kcp/ikcp.c`（bot CMake 编 ikcp 静态库，`project(... C CXX)`，MinGW 自动识别 C 编译器）。⑦ 实测（连跑两遍均绿）：`--kcp-test 100` 干净 0.20s / 0.19s，`udp_pkts=13`（KCP 并包 + 捎带 ACK），100/100 bad=0 waitsnd=0；`--kcp-test 100 --loss 0.3 --delay 100` 1.32s / 0.85s，drops_tx/rx ≈ 2~9，100/100 按序不重不漏 bad=0；回归 tcp_login / room_flow / udp_move 全绿（`UDP_MOVE_OK z1=24.27`），双 bot 5s 移动回归 rc=0、z 一致（5.787/21.350/47.642/60/60，tick=150 snaps=150）；日志偶见 `socket: error on ... Connection reset by peer`（bot 退出强关 TCP，无害）。⑧ 临时脚本 `tools/_tmp/run_t11.sh` 已删，无残留进程。

---

### Task 12: Unity 协议层 + 原生插件 + 黄金测试（EditMode）

**Files:**
- Create: `TickKart/Assets/Scripts/Net/Protocol.cs`
- Create: `TickKart/Assets/Scripts/Sim/SimNative.cs`
- Create: `TickKart/Assets/Tests/EditMode/ProtocolGoldenTests.cs`
- Create: `native_build/build_windows.ps1`（cmake -G "Visual Studio 17 2022" -A x64 → `simcore.dll` 复制到 `TickKart/Assets/Plugins/SimCore/`）

**Interfaces:**
- Consumes: `simcore` 的 C ABI 与 `shared/vectors/golden.json`。
- Produces: `Protocol.EncodeHeader/DecodeHeader/EncodeInput/DecodeSnapshot`（与 C++ 逐字节一致）；`SimNative.SimStep(byte[] state, byte[] input, int n, float halfX, float halfZ)`。

- [x] **Step 1: 写失败测试**（读取仓库内 golden.json；Unity Test Framework EditMode）：
```csharp
[Test]
public void HeaderMatchesGolden() {
    var bytes = Protocol.EncodeHeader(0, 1, 0, 0xDEADBEEF);
    Assert.AreEqual(Hex.Decode("4b54 01 00 01000000 00000000 efbeadde"), bytes);
}
```
- [x] **Step 2: 在 Unity 中跑测试确认失败**（MCP `run_tests` 模式 EditMode，或 Test Runner 手动）。
- [x] **Step 3: 实现 Protocol.cs / SimNative.cs / 构建脚本**，重复 Step 2 至全绿。
- [ ] **Step 4: Commit**（含 `TickKart/Assets/Plugins/SimCore/simcore.dll`）：`git commit -m "feat(unity): protocol codec, native sim plugin, golden tests"`

> **执行备注（2026-12-15）**：① **新增 2 个 asmdef（计划外必需）**：`TickKart/Assets/Scripts/TickKart.Runtime.asmdef`（程序集 `TickKart.Runtime`）+ `TickKart/Assets/Tests/EditMode/TickKart.EditModeTests.asmdef`（EditMode 测试程序集：引用 `TickKart.Runtime`、`UnityEngine.TestRunner`、`UnityEditor.TestRunner`，`precompiledReferences: nunit.framework.dll`，`defineConstraints: UNITY_INCLUDE_TESTS`）——asmdef 不能引用预定义程序集 Assembly-CSharp，运行时脚本先有自己的 asmdef 测试才能引用。② **Protocol.cs**（`namespace TickKart.Net`）：常量 Magic=0x544B/Version=1/ChUnreliable=0/ChKcp=1/MsgHello=0/MsgInput=1/MsgSnapshot=2/HeaderSize=16/KartWireSize=25/InputWireSize=8；`EncodeHeader(channel, seq, ack, tokenHash)`→16B；`DecodeHeader(byte[], out Header)` 及 `(byte[], offset, length, out Header)`（坏 magic/版本/长度不足返回 false）；`EncodeInput(uint[] ticks, sbyte[] steer, byte[] throttle, byte[] brake, byte[] buttons)` / `DecodeInput(...)`；`EncodeSnapshot(uint tick, KartState[] karts)` / `DecodeSnapshot(...)`；`KartState` struct（Id/X/Y/Z/Yaw/Speed/LastInputTick）；全小端显式读写，与 protocol.cpp 逐字节一致。③ **SimNative.cs**（`namespace TickKart.Sim`）：`[DllImport("simcore", CallingConvention.Cdecl)] sim_step`；`SimStep(byte[] state, byte[] input, int n, float halfX, float halfZ)`（state=n×25B KartState wire、input=n×13B KartInput wire，GCHandle pinned 传参，固定 `dt=1/30` 常量 TickDt，null/长度不足抛 ArgumentException）。④ **原生构建**：新增 `native_build/CMakeLists.txt`（`add_library(simcore SHARED ../simcore/src/sim.cpp)`，MSVC `/fp:precise` 与主工程一致，`WINDOWS_EXPORT_ALL_SYMBOLS ON` 自动导出 `extern "C" sim_step`）+ `native_build/build_windows.ps1`（优先 VS 2022 自带 cmake 3.31.6，fallback PATH；`-G "Visual Studio 17 2022" -A x64` → `--config Release` → 复制 `TickKart/Assets/Plugins/SimCore/simcore.dll`，打印 SIMCORE_DLL_OK）；`.gitignore` 追加 `/native_build/build/`。dumpbin /exports 确认导出 `sim_step`（dll 10752B）。⑤ **simcore.dll.meta 补全**：Unity 初次导入 meta 只有 guid（无平台段），手动补全 `PluginImporter`（Any enabled=0；Editor enabled=1 CPU=x86_64 OS=Windows；Standalone Win64 enabled=1 CPU=x86_64）后 refresh，Unity 保留该配置。⑥ **测试**（`ProtocolGoldenTests.cs`，9 项）：读 `Application.dataPath/../../shared/vectors/golden.json`（与 C++ gtest 共用同一份、同款 section/"hex" 提取，不引 JSON 库）；Header/Input/Snapshot 三条黄金逐字节对拍 + Decode 回读 + 坏 magic/短包拒绝；Sim：1 步公式精确校验（speed=(12-1.5)/30、z=speed*dt）、ThrottleMovesForward/SteeringTurnsYaw/BrakeStopsAndClampsZero/ArenaClampSlows（与 C++ test_sim.cpp 同断言范围）、多车独立推进。⑦ **TDD 红→绿**：Step 2 首次 refresh+run_tests 编译失败 `CS0234: TickKart.Net / TickKart.Sim does not exist`（job total=0）→ 红；实现后 MCP `run_tests` EditMode（assembly_names=TickKart.EditModeTests）**9 passed / 0 failed / 0 skipped**（0.52s），两次运行均绿，Console 0 error/warning。⑧ 新增 Unity 自动生成的目录/文件 `.meta`（Plugins/Scripts/Tests 及各子目录、cs/asmdef），dll 与 meta 入库（Step 4 待提交）。

---

### Task 13: Unity 客户端 MVP（TCP/UDP/插值/渲染）双端验收

**Files:**
- Create: `TickKart/Assets/Scripts/Net/TcpGate.cs`、`UdpRt.cs`
- Create: `TickKart/Assets/Scripts/Interp/SnapshotBuffer.cs`
- Create: `TickKart/Assets/Scripts/Game/PlaceholderRacer.cs`、`NetSimulator.cs`、`LocalInput.cs`
- Modify: `TickKart/Assets/Scenes/SampleScene.unity`（MCP 创建 NetworkRunner 节点挂组件）

**Interfaces:**
- Consumes: Task 12 的 Protocol/SimNative、S1 服务端消息流。
- Produces: 输入（↑↓←→/空格/Z，先写死在 LocalInput，S6 再做 rebinding）；`SnapshotBuffer` 按 100ms 延迟插值；每个 player_id 一个胶囊/方块。

- [x] **Step 1: 网络层**：TcpGate（后台线程收包 + 主线程队列）、UdpRt（HELLO 携带 token_hash、30Hz 发 INPUT=最近 5 帧冗余、收 SNAPSHOT 入 buffer）。
- [x] **Step 2: 插值**：服务器时间估计 EMA（样本=本地到达时间−0.5×RTT，RTT 用包头 ack 估算）；渲染时间=估计−100ms；lerp/slerp；缺口 ≤100ms 外推。
- [x] **Step 3: NetSimulator**：本机模拟 `delay_ms`、`loss_pct`（发送侧排队+概率丢弃），用于演示/验收。
- [x] **Step 4: 双端验收**：WSL 服务端 + 两个 Editor/构建实例同 key 进房准备开赛，满油门绕方块场地；`delay 100 loss 2` 下位置平滑无跳变；断线重连接房内。
- [x] **Step 5: Commit** `git commit -m "feat(unity): s1 client netcode, interpolation and placeholder racers"`（2026-12-15 经用户确认后提交）

> **执行备注（2026-12-15）**：① **计划外补充文件**：`TickKart/Assets/Scripts/Net/JsonLite.cs`（服务端紧凑 JSON 极简取值）、`TickKart/Assets/Scripts/Game/NetworkRunner.cs`（主控 MonoBehaviour：配置/连接/消息/重连/输入/渲染/日志）、`TickKart/Assets/Tests/EditMode/SnapshotBufferTests.cs`（4 项插值单测）；`TickKart/Assets/Scripts/TickKart.Runtime.asmdef` 的 references 追加 `"Unity.InputSystem"`（工程 activeInputHandler=1 仅新输入系统，LocalInput 读 Keyboard.current 必须引用）。② **场景**：Unity MCP `execute_code`(codedom) 在 SampleScene 新建 `NetworkRunner` 节点挂 `TickKart.Game.NetworkRunner` 并保存（EditorBuildSettings 已含 SampleScene）。③ **协议对照**：TCP 9001 帧 = u32 大端长度 + UTF-8 JSON（login/join_room/ready 上行；session/room_joined/room_state/countdown/race_start/error 下行）；UDP 9002 = 16B 小端头 + ch0 payload（首字节 type：0=HELLO 绑定地址、1=INPUT、2=SNAPSHOT 仅下行）；HELLO 用 seq=0 且绑定前重复发；INPUT 包体为 `Protocol.EncodeInput` 最近 5 帧冗余（旧→新，服务器取最后一帧、seq 回退丢弃）；SNAPSHOT 下行包头 ack=服务端最近收到的上行 seq（用于 RTT 估算）；race_start.slot = 成员顺序 0-based，与快照 KartState.Id 一致。④ **实现要点**：`TcpGate` 后台线程 ReadLoop + ConcurrentQueue 主线程排空 + 加锁写；`UdpRt` 非阻塞 UDP，HELLO 在首个快照前每 0.15s 重发防模拟丢包，Poll 收集本帧全部快照后以最新 tick 为基准按 tick 差回推到达时间（`now − (newest−tick)/30`）再触发 OnSnapshot（避免主线程卡顿后积压快照共用 localNow 把 offset 带偏），RTT 只用最新帧 ack 且样本 0≤s<1.0s（拒绝卡顿尖峰），`_sentSeq/_sentAt[256]` 记探针；`SnapshotBuffer` offset=localNow−0.5×rtt−tick/30（EMA α=0.1，|sample−offset|>1.0s 的异常帧不吸收），渲染时间=localNow−offset−0.1，两帧间 lerp + yaw 最短弧，超最新帧 gap≤0.1s 按 (sin yaw,cos yaw)×speed×gap 外推标 Extrapolated、gap>0.1s 定格 + NetworkWarning，只收严格递增 tick，容量 64；`NetSimulator` 发送侧 delay 队列 + loss 概率（固定种子 12345）；`LocalInput` 读 Keyboard.current（W/↑油门、S/↓刹车、A/←左转、D/→右转、Space buttons bit0、Z bit1；Autopilot 固定油门 + autopilotSteer 转向验收用）；`PlaceholderRacer` 方块车（Body 1.6×0.6×2.6 + Nose，本地提亮），场地 120×120 地面 + 2m 高四面墙（根节点 Arena）。⑤ **配置与验收参数**：优先级 CLI `--tk-*` > `runtime-data/client.json`（数据目录向上 5 级 + cwd 查找）> Inspector；CLI 支持 `--tk-tcp-host/--tk-tcp-port/--tk-udp-host/--tk-room/--tk-name/--tk-auto/--tk-ready/--tk-delay/--tk-loss/--tk-autopilot/--tk-steer/--tk-drop-at/--tk-seconds/--tk-log`；重连退避 1→1.5→2.25→3.375→5s，error IN_RACE 记 "server S1 has no reconnect grace" 并 2s 重试；每秒日志 `[TK] t=.. slot=.. karts=.. snaps=.. rate=.. rtt=.. buf=.. extrap=.. warn=.. pos=.. maxStep=.. maxYaw=.. simDrop=.. simQ=..`，到时打印 `[TK_DONE] ... reconnects=` 并退出。⑥ **打包紫红修复（独立包可见性）**：首次打包验收发现地面/墙/车全紫红——`CreatePart` 运行时 `Shader.Find("Universal Render Pipeline/Lit")` 在 Player 中返回 null（工程无 .mat 引用，构建把 URP/Lit 裁剪了）；新增 `TickKart/Assets/Resources/PlaceholderLit.mat`（URP/Lit 模板材质）并让 `CreatePart` 优先 `Resources.Load<Material>("PlaceholderLit")` 实例化（Editor 保留 Shader.Find 兜底）；同时打开 Player Settings `runInBackground`（避免验收窗口失焦暂停：修复前 reconnect_B 曾失焦暂停 59s 污染 maxStep）。重编后截屏确认地面深灰/围墙浅灰/红蓝方块车+白车头正常渲染，不再紫红。⑦ **验收实测**（WSL skynet 服务端 + 打包 Windows64 `runtime-data/build/TickKart.exe`，双端 autopilot steer ±0.45，日志 `runtime-data/logs/`）：EditMode 测试 **13/13 passed**（0.70s：9 协议 + 4 SnapshotBuffer）。clean（room t13a，20s）：A slot1 snaps=494 rendered=7771 extrap=0 warn=0 maxStep=0.176m maxYaw=0.392°；B slot0 snaps=492 rendered=7397 extrap=0 warn=0 maxStep=0.144m maxYaw=0.321°；rate 30/s、rtt 28~30ms、karts=2，位置镜像。weak（t13b，36s，双端 delay 100ms loss 2%）：A snaps=968 extrap=74 warn=0 maxStep=0.188m maxYaw=0.418° simDropped=23；B snaps=970 extrap=138 warn=0 maxStep=0.166m maxYaw=0.370° simDropped=23；rate 30/s、rtt 127~129ms、karts=2。reconnect（t13c，24s，B `--tk-drop-at 2.2`）：B simulate tcp drop t=2.2s → tcp disconnected race=False slot=-1 → reconnect attempt #1 → reconnect ok pid=176 新 token → session → room_joined room_id=175 → 重新 countdown 3s → race_start slot=1；期间 A 收到 room_state Ready members=1（倒计时取消）后 B 重进再开赛；B `[TK_DONE] reconnects=1 snaps=532 extrap=0 warn=0 maxStep=0.479m`，A snaps=533 maxStep=0.184m warn=0。另 Editor Play 验证过组件在 Editor 内正常进房开赛（当时用 `runtime-data/client.json`，测完已删）。⑧ **已知缺口/注意**：S1 服务端未实现 60s 暂离保留座位/token 重连（`RECONNECT_GRACE_S` 未使用）；Racing 中离场即移除成员，重连 join_room 被 `error IN_RACE` 拒绝（客户端已记录并重试）；所以本任务“断线重连接房内”是在 Ready/Countdown 阶段验收通过，DoD ③（断线 60s 重连成功、超时移出）需 Task 14 核对/补服务端。临时脚本 `tools/_tmp/run_t13.ps1`、`visual_t13.ps1` 已删，WSL 服务端已停，`runtime-data/`（exe/日志/截屏）不入库。⑨ 构建/Play 使 Unity 自动改写了若干设置资源（GraphicsSettings/ProjectSettings/URPProjectSettings/UnityConnectSettings/DefaultVolumeProfile/UniversalRenderPipelineGlobalSettings/PC_RPAsset 及新增 `ProjectSettings/SceneTemplateSettings.json`），其中 `ProjectSettings.asset` 含 `runInBackground: 1` 与 Standalone batching 段为本次所需；提交前需确认其余自动改动取舍（PC_RPAsset 按约定仍不提交）。Step 5 已提交（2026-12-15 经用户确认）。

---

### Task 14: 压测与 S1 DoD 验收

**Files:**
- Create: `tools/bot/loadtest.cpp`（N 房间×4 bot）
- Create: `tools/bot/run_loadtest.ps1`
- Create: `docs/superpowers/reports/2026-12-13-s1-acceptance.md`（记录实测数据）

**Interfaces:**
- Consumes: 全部 S1 组件。
- Produces: 验收报告（对应规格 §5.7 六条）。

- [x] **Step 1: 跑 10 房×4 bot 10 分钟**；采 `top`（skynet 进程 CPU）与 `ss -s`/估算带宽。
- [x] **Step 2: 逐条核对 DoD**：①双客户端平滑互见；②bot 100ms/2% 混合正常；③断线 60s 重连成功、超时移出；④异 key 隔离、第 5 人 ROOM_FULL；⑤10 房压测资源平稳；⑥待 Task 15 公网部署后勾。
- [x] **Step 3: 写验收报告 + Commit** `git commit -m "test: s1 acceptance runs and load report"`（2026-12-15 经用户确认后提交）

> **执行备注（2026-12-15）**：① **工具链**：`tools/bot/loadtest.cpp`（N 房×4 bot 单进程多线程，`--rooms/--bots-per-room/--seconds/--host/--udp-host/--tcp-port/--steer/--progress/--base-key`，每 bot 5 帧冗余 INPUT、RTT EMA via snapshot ack，输出 `LOADTEST_START/PROGRESS/FAIL/DONE`，退出码 0 仅当 `errors==0 && ok==total && raced==total`）；`tools/bot/CMakeLists.txt` 新增 `tickkart_loadtest` target；`tools/bot/run_loadtest.ps1`（默认 10 房×4 bot×600s，自动探测 WSL IP 与 `pgrep -x skynet` pid，每 SampleSec=15s 经 base64 bash 采 `top -b -n 2 -d 1 -p <pid>` 的 %CPU/RES 与 `ss -s`，写 `*.samples.csv` 并输出 `LOADTEST_SUMMARY`；PS5.1 下脚本统一 LF + base64 传 WSL、wsl stderr 警告局部 `Continue`、用 .NET Process + ReadToEndAsync 收集输出与 ExitCode；压测主日志因 stdout 全量收集在进程结束后才写盘，期间观察 runner 日志 SAMPLE 行/CSV）；`tools/bot/main.cpp` 普通模式弱网 `--loss/--delay`（INPUT/SNAPSHOT，固定种子）与 `--steer`，`BOT_DONE` 加 karts/mono/drop_tx/drop_rx 并改判据（`snap_rx>0 && moved>1.0`）；`tools/bot/README.md` 补弱网与压测章节；`tools/smoke/dod_s1.py`（DoD③④：`room`/`reconnect`/`all`）。② **服务端缺陷修复（`server/service/agent.lua`）**：复测 loadtest 短跑（2 房×4 bot 10s）出现 `missed_ticks=995969 snaps=3292`，服务端日志显示新一批 8 agent 中 3 个 token 与上一批重复（916498542/1215909432/111277238）→ 根因：独立 Lua 5.5 VM + 顶层单参数 `math.randomseed(os.time() ~ skynet.self())`，XOR seed 跨时间批次碰撞（用服务端 lua 5.5.1 探针复现），导致 `udp_rt` 的 `TOKEN_OF/BIND` 串扰、旧房快照发到新房玩家；修复：seed 移入 login 分支并改双参数 `math.randomseed(os.time(), skynet.self() * 131 + gid)`，重启服务端；回归：连续两轮 2 房短跑均 `missed_ticks=0 snaps=2392`、16/16 token 唯一，`dod_s1.py all` 与 smoke 回归（tcp_login/room_flow/udp_move）全过，压测 74 player HELLO token 74/74 唯一。③ **DoD 实测**（日志 `runtime-data/logs/`）：①双 Unity（room dod1_1797339936，`--tk-delay 100 --tk-loss 2 --tk-autopilot --tk-steer ±0.45`）A/B 各 snaps=779 rate 30/s rtt 129–132ms warn=0 maxStep 0.155/0.472m maxYaw 0.346/1.052° extrap 182/194 simDropped=21，位置镜像 ±42.1/±42.2；②混合房（dod2b_1797340038，Unity + 3 bot loss 0.02 delay 100 steer 0.45/-0.45/0.2）Unity snaps=785 karts=4 rate 30/s rtt ~130ms warn=0 maxStep 0.386m extrap=744，bot snaps 878/880/871 karts=4 tick=896 moved 850.63/850.64/399.52 drop_tx 15/21/18 drop_rx 18/16/25（注意编排：Unity 启动到 room_joined ~4s，须先等 Unity 进房再启 bot，否则 bot 先 ready 触发倒计时开赛致 Unity IN_RACE）；③Unity 赛中重连（dod3u_1797340093，B `--tk-drop-at 5`）B 同 pid=63/token=838701321 resumed=True、room_joined、`race_start spectator=true`、reconnects=1 snaps=609 warn=0 maxStep=0.454m，A room_state Racing members=2 snaps=643 warn=0；`dod_s1.py all`：`DOD3_UDP_AWAY_OK away 5.27s resume 0.0s`、`DOD3_GRACE_RESUME_OK pid 94 slot 1 offline 0.005s b_speed 19.85->3.79 a_moved 35.73m rx 74 spectator_lit 0`、`DOD3_TIMEOUT_REMOVAL_OK removed 59.99s old 97 new 99 new_token True`；④`DOD4_ROOM_OK iso_room_ids [82,83] full_error ROOM_FULL`；⑤10 房×4 bot×600s（`t14_loadtest.log`）：`LOADTEST_DONE rooms=10 bots=40 raced=40 ok=40 errors=0 seconds=600.0 elapsed=604.0s snaps=719960 rate=1192.1/s tx_pkts=720008 rx_pkts=719960 tx_bytes=41757264 rx_bytes=87835120 bw=1.717Mbps missed_ticks=0 rtt_ms=30.78 max_gap_ms=63.5 moved_min_m=17956.63 full_room=40/40`，exit=0、err 0B；服务端 41 样本（`t14_loadtest.samples.csv`）：cpu min4/avg6.62/max10%（首样本 0s 连接突发，其后 4–8%）、RSS 23040→23552KB（23.0MB 后 588s 恒定）、tcp_estab 稳态 40（末尾 603.3s=1 为 bot 已退）、udp 8–9、sockets 281→266；带宽趋势 t=20.2s 1.428Mbps → 50.5s 1.608 → 303.3s 1.708 → 596.7s 1.718，rate 恒 ~1200/s（≈30Hz×40），每 bot 下行 ~29kbps/上行 ~14kbps；⑥公网部署未做，待 Task 15。④ **验收报告**已写 `docs/superpowers/reports/2026-12-13-s1-acceptance.md`（含六条 DoD 证据、环境构建、缺陷修复、缺口、复现命令与日志索引）；Step 3 已写报告并提交（2026-12-15 经用户确认；服务端重连/token 修复单独提交）。⑤ **清理**：临时探针 `tools/_tmp/rng_probe.lua`（及 `tools/_tmp`）已删；WSL 服务端已停；`runtime-data/`（日志/exe/截屏）不入库；不触碰 `PC_RPAsset.asset`。

> **补充备注（2026-12-15，TCP 控制面心跳补齐规格 §5.3/§5.5）**：① **服务端**：`server/service/config.lua` 新增 `TCP_PING_INTERVAL_S=5`、`TCP_PONG_TIMEOUT_S=15`；`server/service/agent.lua` 每会话每秒一次 `heartbeat` tick（`hb_elapsed` 每 5s 发 `{type:"ping",t:skynet.now()}`，`skynet.now()-last_pong >= 1500` 厘秒判定超时误差 <1s）→ `AGENT_PONG_TIMEOUT` → `tcp_gate close` 旧 fd + `mark_offline("tcp_pong")`（复用 60s 宽限/保留座位/超时移出）；收 `pong` 更新 `last_pong`，login/resume 重置 `last_pong`/`hb_elapsed`；客户端主动 `ping` 原样回 `{type:"pong",t:msg.t}`。② **客户端适配**：Unity `NetworkRunner.cs` 的 `HandleTcpMsg` 对 `ping` 立即回 `pong`（t 回显）并计 `_pingsRx`，`[TK_DONE]` 追加 `pings=`；`tools/bot/net.{h,cpp}` 新增 `TcpConn::readable(timeout_ms)`（select），`main.cpp`/`loadtest.cpp` 新增 `tcp_pong_body`/`tcp_service`，`tcp_wait_type` 及比赛循环遇 ping 回 pong，`kcp-test` 用后台线程（atomic）维持心跳，`BOT_DONE` 追加 `pings=.. tcp=ok|closed`（closed 判失败）、`BOT_KCP_TCP_HEARTBEAT pings=.. tcp=..`、`LOADTEST_DONE` 追加 `pings_rx=..`（`tcp_closed` 判失败）；`room_flow.py`/`udp_move.py` 的 `recv_until` 与等待循环、`dod_s1.py` 的 `Client.pump` 自动回 pong（`pings_rx` 计数、ping 不入业务消息），`dod_s1.py` 新增 `heartbeat` 模式并纳入 `all`（主动 ping 回显、17s 保活、静默 15s 超时暂离且保留座位后关闭）。③ **实测**（日志 `runtime-data/logs/t15_*`）：`dod_s1.py heartbeat` 与 `all` 全过（`echo_t=1797340000 keepalive_17s_pings=3 timeout_s=14.91/14.9 silent_pings=3 offline_members=2 silent_closed=True`）；smoke 回归 `TCP_LOGIN_OK`/`ROOM_FLOW_OK`/`UDP_MOVE_OK` 通过；2 bot 22s `pings=5 tcp=ok snaps=659`；kcp-test 长跑 45s `BOT_KCP_TCP_HEARTBEAT pings=9 tcp=ok`；10 房×4 bot×60s `ok=40 errors=0 missed_ticks=0 pings_rx=480`（=40×12，exit=0）；Unity clean build（Windows64 667,136B 21:37:58）后双端弱网 26s A/B 各 `snaps=658 pings=5 reconnects=0 warn=0`；服务端日志 `AGENT_PONG_TIMEOUT` 仅 2 条且均为 `hbSilent`，无 `REBIND`。④ **清理**：WSL skynet 已停、9001/9002 无监听、Windows 无残留进程；`runtime-data/` 不入库；不触碰 `PC_RPAsset.asset`；`run_loadtest.ps1` 在 PS5.1 无 BOM 解析失败且其 `Invoke-WslBash` 在本会话返回空，短压测改为直接运行 `tickkart_loadtest.exe`（脚本未改）。⑤ **状态**：心跳改动本轮未 `git commit`/`push`，待用户确认后提交；详细证据见验收报告 §8。

---

### Task 15: 公网部署 + README

**Files:**
- Create: `server/deploy/build.sh`、`deploy.sh`、`tickkart.service`
- Create: `README.md`（根）与 `server/README.md`
- Modify: `.gitignore`（如需补充部署包路径）

**Interfaces:**
- Produces: `deploy.sh <user>@<host>` 一键：WSL 构建 → tar → scp → systemd 重启；外网 9001/9002 可连。

- [x] **Step 1: systemd 单元**：
```ini
[Unit]
Description=TickKart game server
After=network.target
[Service]
WorkingDirectory=/opt/tickkart/server
ExecStart=/opt/tickkart/server/skynet/skynet etc/config
Restart=always
RestartSec=2
[Install]
WantedBy=multi-user.target
```
- [x] **Step 2: 【需用户提供服务器地址/登录方式后执行】部署并在公网跑 tcp_login.py（`HOST=公网IP`）；勾选 DoD 第⑥条。**（2026-12-15 已部署到公网 Linux 服务器，外网 `tcp_login/room_flow/udp_move` 通过，报告 DoD⑥ 已勾；具体地址/凭据不写入文档）
- [x] **Step 3: README**：架构图（ASCII/文字）、目录说明、构建/启动/冒烟命令、端口与配置、已知限制（S1 只到占位移动）。
- [ ] **Step 4: Commit（不推送）** `git commit -m "feat(deploy): systemd unit and one-shot deploy script; docs: s1 readme"`

> **执行备注（2026-12-15）**：① **新增文件**：`server/deploy/tickkart.service`（按计划单元原样：WorkingDirectory=/opt/tickkart/server、ExecStart=/opt/tickkart/server/skynet/skynet etc/config、Restart=always/RestartSec=2）；`server/deploy/build.sh`（`make -C skynet linux -j` + cmake luaclib 构建 `tickkart_core.so`/`lua_kcp.so`，暂存并打包 `runtime-data/deploy/tickkart-server.tar.gz` 4.4MB，仅含运行所需 skynet 运行时/lualib/service/luaclib/cservice `.so` 与 `etc`/`service`/`test`/`luaclib/*.so`）；`server/deploy/deploy.sh`（`deploy.sh <user>@<host>`：构建 → scp tar+unit → 远端解压 `/opt/tickkart/server` → 安装 unit → daemon-reload/enable/restart → 自检 active + 9001/9002；支持 `SSH_KEY`/`SSH_PORT`/`SKIP_BUILD`/`REMOTE_ROOT`/`TICKKART_DEPLOY_OUT`，首次失败因解压目录少 `/server` 层已修复）；`README.md`（根，架构图/目录/端口配置/快速开始/公网部署/已知限制/文档链接）与 `server/README.md`（目录/构建/本地运行/协议/参数表/冒烟/一键部署/systemd 运维/排查）；`.gitignore` 无需修改（部署包在已忽略的 `runtime-data/deploy/`）。② **冒烟脚本主机参数**：`tools/smoke/{tcp_login,room_flow,udp_move,dod_s1}.py` 支持 `HOST`/`TCP_HOST`/`UDP_HOST`/`TCP_PORT`/`UDP_PORT`（默认 `127.0.0.1`），使 `HOST=公网IP` 可直接公网冒烟（之前硬编码 127.0.0.1）。③ **公网部署实测**：服务器腾讯云 Ubuntu 26.04 x86_64（公网 Linux，密钥 SSH + 免密 sudo，systemd 259；地址/账号/凭据不入文档）；WSL 执行 `SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>` → `[deploy] systemd: active`，skynet pid 3752396，监听 `0.0.0.0:9001`(TCP)/`0.0.0.0:9002`(UDP)；journal 启动日志 `TICKKART_BOOT_OK/TEST_BOOTSTRAP_OK/CORE_STEP_OK/ROOM_MGR_READY/KCP_RT_READY/UDP_RT_LISTEN 9002 1/GATE_LISTEN 9001`，服务器本机登录 `LOCAL_LOGIN ... player_id=14`。腾讯云轻量防火墙放行 TCP 9001 / UDP 9002（全部 IPv4/IPv6 允许）后，从 Windows 外网执行冒烟全过：`TCP_LOGIN_OK {'token': 1292043765, 'player_id': 15, ...}`、`ROOM_FLOW_OK {'dt': 2.93, ...}`、`RACE_START track=track01 slot=0`、`HELLO_SNAPSHOT {'dt': 0.031, 'tick': 1, 'z': 0.0}`、`UDP_MOVE_OK {'z0': 0.0, 'z1': 25.03, 'frames': 60, 'tick0': 1, 'tick1': 66}`；journal 记录 `GATE_CONN 5 <client-ip>`、`ROOM_RACE_START k1 2`、`UDP_HELLO 1776664744 <client-ip>:11892 player=20`；复跑 `tcp_login.py` 留档 `t15_public_tcp_login.log`（player_id=23）与 `t15_public_server.log`（已脱敏）。④ **验收报告**：已更新 `docs/superpowers/reports/2026-12-13-s1-acceptance.md`（结论 DoD①–⑥ 全过、DoD⑥ 证据、§5 文件、§7 日志索引、新增 §9 公网部署与验收）。⑤ **状态**：服务保持运行（enabled+active）；部署改动与上一轮心跳改动均**尚未 git commit/push**，Step 4 待用户明确指示后执行；`PC_RPAsset.asset` 按约定不提交。

---

## Self-Review

- **Spec 覆盖**：§5.1 连接/房间→Task 7/8；§5.2 时间模型→Task 10；§5.3 协议→Task 5/9/11；§5.4 插值→Task 13；§5.5 反作弊/错误处理→Task 7/8/10（输入限幅在 Task 9 收包处做 clamp，token 校验在 HELLO）；§5.6 构建部署→Task 1/2/12/15；§5.7 DoD→Task 13/14/15。设计文档 §4.4 目录结构已对齐（bot、simcore、shared、deploy）。
- **占位扫描**：无 TBD/TODO；Task 6/7 中标注"以 vendor API 为准"的两处均为外部库签名核对说明，非未决设计。
- **类型一致性**：KartState 25B / KartInput 13B 在 Task 4/5/6/12 中一致；包头 13B 与字段序一致；`tc_*` 与 `Protocol.*` 命名一一对应。
