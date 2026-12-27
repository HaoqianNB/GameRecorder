cmake_minimum_required(VERSION 3.15)
cmake_policy(SET CMP0091 NEW)
project(GameRecorderNative CXX)

add_library(GameRecorderNative SHARED GameRecorderNative_Win.cpp)
target_compile_features(GameRecorderNative PRIVATE cxx_std_14)
target_compile_options(GameRecorderNative PRIVATE /utf-8 /W3 /O2)
target_link_libraries(GameRecorderNative PRIVATE mfplat mfreadwrite mfuuid ole32)
# Static CRT: players do not need the Visual C++ redistributable
set_property(TARGET GameRecorderNative PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
