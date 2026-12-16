cmake_minimum_required(VERSION 3.20)
project(tickkart_simcore_plugin CXX)

# Windows 原生插件（Task 12）：把共享模拟核心 sim.cpp 编译成 simcore.dll 供 Unity P/Invoke 调用。
# 主工程 simcore/CMakeLists.txt 仍产出静态库（服务端/bot/tests 用），这里只做 DLL 包装。
set(CMAKE_CXX_STANDARD 17)
add_library(simcore SHARED ../simcore/src/sim.cpp ../simcore/src/track.cpp)
target_include_directories(simcore PRIVATE ../simcore/include)
target_compile_options(simcore PRIVATE $<$<CXX_COMPILER_ID:MSVC>:/fp:precise>)
set_target_properties(simcore PROPERTIES
    WINDOWS_EXPORT_ALL_SYMBOLS ON  # 自动导出 extern "C" sim_step（无修饰名，P/Invoke 可定位）
    PREFIX ""
    OUTPUT_NAME "simcore")
