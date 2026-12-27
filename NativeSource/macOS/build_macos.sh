#!/bin/bash
# Builds Assets/Plugins/macOS/GameRecorderNative.bundle (Universal: Intel + Apple Silicon)
# from the same Objective-C++ source used for iOS. Requires Xcode command line tools.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$HERE/../.."
SRC="$ROOT/Assets/Plugins/iOS/GameRecorderNative_Apple.mm"
OUT="$ROOT/Assets/Plugins/macOS/GameRecorderNative.bundle"

rm -rf "$OUT"
mkdir -p "$OUT/Contents/MacOS"
clang++ -bundle -fobjc-arc -O2 -std=c++14 \
  -arch x86_64 -arch arm64 -mmacosx-version-min=10.13 \
  -framework Foundation -framework AVFoundation -framework CoreMedia -framework CoreVideo \
  -o "$OUT/Contents/MacOS/GameRecorderNative" "$SRC"

cat > "$OUT/Contents/Info.plist" << PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key><string>GameRecorderNative</string>
  <key>CFBundleIdentifier</key><string>com.gamerecorder.native</string>
  <key>CFBundleName</key><string>GameRecorderNative</string>
  <key>CFBundlePackageType</key><string>BNDL</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>CFBundleVersion</key><string>1</string>
</dict>
</plist>
PLIST

# Ad-hoc signature for local testing. For distribution / notarization sign the whole app with your Developer ID.
codesign --force --sign - "$OUT"
echo "Done: $OUT"
echo "In Unity select the bundle and make sure it is enabled for Editor + Standalone macOS."
