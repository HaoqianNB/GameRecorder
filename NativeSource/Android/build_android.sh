#!/bin/bash
# Builds prebuilt libGameRecorderNative.so for the Mono scripting backend.
# Usage: ANDROID_NDK=/path/to/ndk ./build_android.sh
# Afterwards: add GAMERECORDER_ANDROID_PREBUILT to Scripting Define Symbols and disable
# (or delete) Assets/Plugins/Android/GameRecorderNative_Android.cpp so it is not also compiled.
set -euo pipefail
: "${ANDROID_NDK:?Set ANDROID_NDK to your NDK directory (Unity ships one under PlaybackEngines/AndroidPlayer/NDK)}"
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$HERE/../.."
for ABI in arm64-v8a armeabi-v7a x86_64; do
  BUILD="$HERE/build-$ABI"
  cmake -S "$HERE" -B "$BUILD" \
    -DCMAKE_TOOLCHAIN_FILE="$ANDROID_NDK/build/cmake/android.toolchain.cmake" \
    -DANDROID_ABI="$ABI" -DANDROID_PLATFORM=android-21 -DANDROID_STL=c++_static \
    -DCMAKE_BUILD_TYPE=Release
  cmake --build "$BUILD"
  mkdir -p "$ROOT/Assets/Plugins/Android/libs/$ABI"
  cp "$BUILD/libGameRecorderNative.so" "$ROOT/Assets/Plugins/Android/libs/$ABI/"
done
echo "Done."
