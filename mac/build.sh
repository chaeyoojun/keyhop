#!/bin/sh
# 맥북에서 실행:  sh build.sh            (빌드 후 바로 실행)
#                 sh build.sh release    (배포용 KeyHop.dmg 생성)
set -e
cd "$(dirname "$0")"
VERSION="${KEYHOP_VERSION:-0.0.0}"
APP=dist/KeyHop.app

pkill -x KeyHop 2>/dev/null || true
rm -rf dist build
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources" build

# Apple Silicon 과 Intel 맥 모두에서 돌아가는 유니버설 실행 파일
swiftc -O -target arm64-apple-macos12.0 -o build/KeyHop-arm64 main.swift
swiftc -O -target x86_64-apple-macos12.0 -o build/KeyHop-x86_64 main.swift
lipo -create -output "$APP/Contents/MacOS/KeyHop" build/KeyHop-arm64 build/KeyHop-x86_64

# 앱 아이콘 (AppIcon.png -> AppIcon.icns)
ICONSET=build/AppIcon.iconset
mkdir -p "$ICONSET"
for s in 16 32 128 256 512; do
  d=$((s * 2))
  sips -z $s $s AppIcon.png --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
  sips -z $d $d AppIcon.png --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/AppIcon.icns"
cp head-blank.png "$APP/Contents/Resources/head-blank.png"

sed "s/__VERSION__/$VERSION/g" Info.plist > "$APP/Contents/Info.plist"
codesign --force --sign - "$APP"

if [ "$1" = "release" ]; then
  ln -s /Applications dist/Applications
  hdiutil create -volname KeyHop -srcfolder dist -ov -format UDZO build/KeyHop.dmg
  mv build/KeyHop.dmg dist/KeyHop.dmg
  echo "배포 파일: $(pwd)/dist/KeyHop.dmg"
else
  echo "빌드 완료: $(pwd)/$APP"
  open "$APP"
fi
