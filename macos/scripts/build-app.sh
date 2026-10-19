#!/usr/bin/env bash
# Builds "Claude Mirror.app" (universal: Apple silicon + Intel) and a ZIP of it into macos/dist/.
#   macos/scripts/build-app.sh [version]
# Needs Xcode (or the Command Line Tools) on macOS 14+. The app is ad-hoc signed: on another Mac,
# open it the first time with right-click › Open (or System Settings › Privacy & Security › Open Anyway).
set -euo pipefail

VERSION="${1:-0.1.0}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DIST="$ROOT/dist"
APP="$DIST/Claude Mirror.app"
ARCHS=(--arch arm64 --arch x86_64)

cd "$ROOT"
swift build -c release "${ARCHS[@]}" --product ClaudeMirror
swift build -c release "${ARCHS[@]}" --product claude-mirror
BIN="$(swift build -c release "${ARCHS[@]}" --show-bin-path)"

rm -rf "$DIST"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN/ClaudeMirror" "$APP/Contents/MacOS/ClaudeMirror"
sed "s/__VERSION__/$VERSION/g" "$ROOT/Resources/Info.plist" > "$APP/Contents/Info.plist"
printf 'APPL????' > "$APP/Contents/PkgInfo"

# AppIcon.icns from the 1024px PNG.
ICONSET="$DIST/AppIcon.iconset"
mkdir -p "$ICONSET"
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$ROOT/Resources/AppIcon.png" --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
  sips -z $((size * 2)) $((size * 2)) "$ROOT/Resources/AppIcon.png" --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/AppIcon.icns"
rm -rf "$ICONSET"

codesign --force --sign - --timestamp=none "$APP"

cp "$BIN/claude-mirror" "$DIST/claude-mirror"
( cd "$DIST" && ditto -c -k --keepParent "Claude Mirror.app" "ClaudeMirror-$VERSION-macos.zip" )
echo "Built $APP"
echo "      $DIST/ClaudeMirror-$VERSION-macos.zip"
echo "      $DIST/claude-mirror (CLI)"
