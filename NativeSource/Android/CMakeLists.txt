# Only needed for the Mono scripting backend (IL2CPP compiles the .cpp in Assets/Plugins/Android itself).
cmake_minimum_required(VERSION 3.10)
project(GameRecorderNative CXX)
add_library(GameRecorderNative SHARED ../../Assets/Plugins/Android/GameRecorderNative_Android.cpp)
target_compile_options(GameRecorderNative PRIVATE -O2 -fvisibility=hidden -std=c++11)
target_link_libraries(GameRecorderNative PRIVATE dl)
