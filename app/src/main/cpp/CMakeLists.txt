cmake_minimum_required(VERSION 3.22.1)
project(phonespeaker_opus CXX)

set(CMAKE_CXX_STANDARD 17)

add_library(opus_jni SHARED opus_jni.cpp)

# 预编译好的 libopus.a（libopus 1.5.2，NDK 27 工具链），按 ABI 分目录存放。
add_library(opus STATIC IMPORTED)
set_target_properties(opus PROPERTIES IMPORTED_LOCATION
        ${CMAKE_CURRENT_SOURCE_DIR}/opus/${ANDROID_ABI}/libopus.a)

target_include_directories(opus_jni PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/opus/include)
target_link_libraries(opus_jni opus log)
