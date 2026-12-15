#!/bin/bash
# 在 macos/ 里编出「微信磨砂.app」，并打成 dist/微信磨砂.zip。
# 设置了 SIGN_ID 时改为 Developer ID 签名、公证、钉票据。
# 产物只写在 macos/dist/，不覆盖「应用程序」里正在用的那一份。
# 私钥和 App 专用密码只留在钥匙串里，不要写进这个文件。
set -euo pipefail
cd "$(dirname "$0")"

SIGN_ID="${SIGN_ID:-}"
NOTARY_PROFILE="${NOTARY_PROFILE:-wechat-frost}"
TARGET="${TARGET:-arm64-apple-macosx15.0}"
APP="dist/微信磨砂.app"

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS"
cp Info.plist "$APP/Contents/Info.plist"
plutil -replace LSMinimumSystemVersion -string "15.0" "$APP/Contents/Info.plist"
plutil -replace NSScreenCaptureUsageDescription -string "磨砂要知道微信窗口在屏幕上的位置，才会只盖住那一扇。" "$APP/Contents/Info.plist"

swiftc -parse-as-library -O -target "$TARGET" \
  -framework AppKit -framework CoreGraphics \
  -o "$APP/Contents/MacOS/WeChatFrost" \
  main.swift

if [[ -z "$SIGN_ID" ]]; then
  codesign --force --sign - "$APP"
  rm -f "dist/微信磨砂.zip"
  ditto -c -k --norsrc --keepParent "$APP" "dist/微信磨砂.zip"
  echo "可转发的文件：dist/微信磨砂.zip"
  echo "这是本机临时签名。朋友从 GitHub 收下后，按 README 去掉隔离标记再打开。"
  exit 0
fi

codesign --force --options runtime --timestamp --sign "$SIGN_ID" "$APP"
ditto -c -k --norsrc --keepParent "$APP" "dist/微信磨砂-待公证.zip"
xcrun notarytool submit "dist/微信磨砂-待公证.zip" --keychain-profile "$NOTARY_PROFILE" --wait
xcrun stapler staple "$APP"
spctl --assess --type execute -v "$APP"
rm -f "dist/微信磨砂-待公证.zip"
ditto -c -k --norsrc --keepParent "$APP" "dist/微信磨砂.zip"
echo "可发给别人的文件：dist/微信磨砂.zip"
