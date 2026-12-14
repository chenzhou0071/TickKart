cmake_minimum_required(VERSION 3.20)
project(tickkart_bot CXX)
set(CMAKE_CXX_STANDARD 17)

# bot 链接 simcore 的协议与模拟实现（零重复实现）；不构建其 gtest
set(BUILD_TESTS OFF CACHE BOOL "" FORCE)
add_subdirectory(../../simcore ${CMAKE_BINARY_DIR}/simcore)

add_executable(tickkart_bot main.cpp net.cpp)
target_link_libraries(tickkart_bot PRIVATE simcore)
if(WIN32)
    target_link_libraries(tickkart_bot PRIVATE ws2_32)
endif()
