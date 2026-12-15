cmake_minimum_required(VERSION 3.20)
project(tickkart_bot C CXX)   # ikcp 为 C 源码
set(CMAKE_CXX_STANDARD 17)

# bot 链接 simcore 的协议与模拟实现（零重复实现）；不构建其 gtest
set(BUILD_TESTS OFF CACHE BOOL "" FORCE)
add_subdirectory(../../simcore ${CMAKE_BINARY_DIR}/simcore)

# KCP（Task 11）：直接复用服务端 luaclib 的同一份 vendor ikcp
set(KCP_DIR ${CMAKE_CURRENT_SOURCE_DIR}/../../server/luaclib/kcp)
add_library(ikcp STATIC ${KCP_DIR}/ikcp.c)
target_include_directories(ikcp PUBLIC ${KCP_DIR})

add_executable(tickkart_bot main.cpp net.cpp kcp_client.cpp)
target_link_libraries(tickkart_bot PRIVATE simcore ikcp)
if(WIN32)
    target_link_libraries(tickkart_bot PRIVATE ws2_32)
endif()

# Task 14 压测：N 房间 × M bot 单进程多线程（不需要 KCP）
add_executable(tickkart_loadtest loadtest.cpp net.cpp)
target_link_libraries(tickkart_loadtest PRIVATE simcore)
if(WIN32)
    target_link_libraries(tickkart_loadtest PRIVATE ws2_32)
endif()
