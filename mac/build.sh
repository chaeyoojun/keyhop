#!/bin/sh
# 맥북에서 실행:  sh build.sh            (빌드 후 바로 실행)
#                 sh build.sh release    (배포용 KBShare.dmg 생성)
set -e
cd "$(dirname "$0")"
VERSION="${KBSHARE_VERSION:-0.0.0}"
APP=dist/KBShare.app

pkill -x KBShare 2>/dev/null || true
rm -rf dist build
mkdir -p "$APP/Contents/MacOS" build

# Apple Silicon 과 Intel 맥 모두에서 돌아가는 유니버설 실행 파일
swiftc -O -target arm64-apple-macos12.0 -o build/KBShare-arm64 main.swift
swiftc -O -target x86_64-apple-macos12.0 -o build/KBShare-x86_64 main.swift
lipo -create -output "$APP/Contents/MacOS/KBShare" build/KBShare-arm64 build/KBShare-x86_64

sed "s/__VERSION__/$VERSION/g" Info.plist > "$APP/Contents/Info.plist"
codesign --force --sign - "$APP"

if [ "$1" = "release" ]; then
  ln -s /Applications dist/Applications
  hdiutil create -volname KBShare -srcfolder dist -ov -format UDZO build/KBShare.dmg
  mv build/KBShare.dmg dist/KBShare.dmg
  echo "배포 파일: $(pwd)/dist/KBShare.dmg"
else
  echo "빌드 완료: $(pwd)/$APP"
  open "$APP"
fi
