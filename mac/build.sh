#!/bin/bash
# Builds "Cardputer Remote.app" (menu bar app) from the Swift package.
#   ./build.sh            build into ../dist
#   ./build.sh install    build and copy to /Applications
set -euo pipefail
cd "$(dirname "$0")"

APP_NAME="Cardputer Remote"
BUNDLE_ID="com.cardputer.remote.mac"
VERSION="1.0"
OUT="../dist"
APP="$OUT/$APP_NAME.app"

echo "==> Compiling (release)"
swift build -c release
BIN="$(swift build -c release --show-bin-path)/CardputerRemote"

echo "==> Assembling $APP"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/CardputerRemote"

# App icon (generated, no external assets)
if [ ! -f AppIcon.icns ]; then
  /usr/bin/swift scripts/make_icon.swift AppIcon.iconset >/dev/null && iconutil -c icns AppIcon.iconset -o AppIcon.icns && rm -rf AppIcon.iconset
fi
cp AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>$APP_NAME</string>
  <key>CFBundleDisplayName</key><string>$APP_NAME</string>
  <key>CFBundleIdentifier</key><string>$BUNDLE_ID</string>
  <key>CFBundleExecutable</key><string>CardputerRemote</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>LSUIElement</key><true/>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSLocalNetworkUsageDescription</key><string>Cardputer Remote talks to your M5Stack Cardputer on the local network to stream the screen and receive keyboard and mouse input.</string>
  <key>NSAppleEventsUsageDescription</key><string>Console commands such as volume, dark mode and sleep use AppleScript.</string>
  <key>NSScreenCaptureUsageDescription</key><string>The screen is streamed to your Cardputer.</string>
</dict>
</plist>
PLIST

echo "==> Signing (ad-hoc)"
codesign --force --deep --sign - --identifier "$BUNDLE_ID" "$APP"
codesign --verify --verbose=1 "$APP"

if [ "${1:-}" = "install" ]; then
  pkill -x CardputerRemote 2>/dev/null || true
  DEST="/Applications"
  if ! [ -w "$DEST" ] || { [ -e "$DEST/$APP_NAME.app" ] && ! [ -w "$DEST/$APP_NAME.app" ]; }; then
    DEST="$HOME/Applications"; mkdir -p "$DEST"
  fi
  echo "==> Installing to $DEST"
  rm -rf "$DEST/$APP_NAME.app"
  cp -R "$APP" "$DEST/"
  echo "Installed: $DEST/$APP_NAME.app"
fi
echo "Done: $APP"
