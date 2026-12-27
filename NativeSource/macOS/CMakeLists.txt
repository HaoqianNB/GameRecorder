cmake_minimum_required(VERSION 3.16)

project(GameRecorderNative_macOS LANGUAGES CXX OBJCXX)

set(GR_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../..")
set(GR_APPLE_SOURCE "${GR_ROOT}/Assets/Plugins/iOS/GameRecorderNative_Apple.mm")

add_library(GameRecorderNative SHARED "${GR_APPLE_SOURCE}")

set_target_properties(GameRecorderNative PROPERTIES
    BUNDLE TRUE
    MACOSX_BUNDLE TRUE
    MACOSX_BUNDLE_BUNDLE_NAME "GameRecorderNative"
    MACOSX_BUNDLE_BUNDLE_VERSION "1.0"
    MACOSX_BUNDLE_SHORT_VERSION_STRING "1.0"
    MACOSX_BUNDLE_GUI_IDENTIFIER "com.gamerecorder.native"
    MACOSX_BUNDLE_INFO_STRING "GameRecorder native macOS plugin"
    OSX_ARCHITECTURES "x86_64;arm64"
    MACOSX_DEPLOYMENT_TARGET "10.13"
    XCODE_ATTRIBUTE_CLANG_ENABLE_OBJC_ARC "YES"
    XCODE_ATTRIBUTE_CODE_SIGN_IDENTITY "-"
    XCODE_ATTRIBUTE_CODE_SIGNING_REQUIRED "NO"
    XCODE_ATTRIBUTE_CODE_SIGNING_ALLOWED "YES"
)

target_compile_features(GameRecorderNative PRIVATE cxx_std_14)
target_compile_options(GameRecorderNative PRIVATE -fobjc-arc -O2 -Wall)

find_library(FOUNDATION_LIBRARY Foundation REQUIRED)
find_library(AVFOUNDATION_LIBRARY AVFoundation REQUIRED)
find_library(COREMEDIA_LIBRARY CoreMedia REQUIRED)
find_library(COREVIDEO_LIBRARY CoreVideo REQUIRED)

target_link_libraries(GameRecorderNative PRIVATE
    "${FOUNDATION_LIBRARY}"
    "${AVFOUNDATION_LIBRARY}"
    "${COREMEDIA_LIBRARY}"
    "${COREVIDEO_LIBRARY}"
)

set(GR_UNITY_MACOS_DIR "${GR_ROOT}/Assets/Plugins/macOS")

add_custom_command(TARGET GameRecorderNative POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E make_directory "${GR_UNITY_MACOS_DIR}"
    COMMAND ${CMAKE_COMMAND} -E remove_directory "${GR_UNITY_MACOS_DIR}/GameRecorderNative.bundle"
    COMMAND ${CMAKE_COMMAND} -E copy_directory
        "$<TARGET_BUNDLE_DIR:GameRecorderNative>"
        "${GR_UNITY_MACOS_DIR}/GameRecorderNative.bundle"
    COMMENT "Copying GameRecorderNative.bundle into Assets/Plugins/macOS"
)
