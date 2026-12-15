cmake_minimum_required(VERSION 3.20)
project(tickkart_core C CXX)   # simcore 是 C++17，需要启用 CXX
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)   # simcore 静态库要编成 PIC 才能链进 .so
set(BUILD_TESTS OFF CACHE BOOL "" FORCE)  # 子工程不构建 simcore 的 gtest
add_subdirectory(../../simcore ${CMAKE_BINARY_DIR}/simcore)

add_library(tickkart_core SHARED tickkart_core.c)
target_include_directories(tickkart_core PRIVATE ../skynet/3rd/lua)
target_link_libraries(tickkart_core simcore)
# 产物落到 server/luaclib/tickkart_core.so（PREFIX "" 去掉 lib 前缀）
set_target_properties(tickkart_core PROPERTIES
    PREFIX ""
    LIBRARY_OUTPUT_DIRECTORY ${CMAKE_SOURCE_DIR})

# KCP 可靠通道 C 模块（Task 11）：vendor ikcp + Lua 封装 → server/luaclib/lua_kcp.so
add_library(lua_kcp SHARED kcp/lua_kcp.c kcp/ikcp.c)
target_include_directories(lua_kcp PRIVATE ../skynet/3rd/lua kcp)
set_target_properties(lua_kcp PROPERTIES
    PREFIX ""
    LIBRARY_OUTPUT_DIRECTORY ${CMAKE_SOURCE_DIR})
