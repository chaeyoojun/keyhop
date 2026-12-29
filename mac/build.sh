#!/bin/sh
# 맥북에서 실행: sh build.sh
set -e
cd "$(dirname "$0")"
APP=KBShare.app
if [ ! -f config.json ]; then
  echo "config.json 이 없습니다."
  echo "Windows 트레이 아이콘 우클릭 > '맥북용 설정 파일(config.json) 저장...' 으로 만든 파일을 이 폴더에 넣어 주세요."
  exit 1
fi
pkill -x KBShare 2>/dev/null || true
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
swiftc -O -o "$APP/Contents/MacOS/KBShare" main.swift
cp Info.plist "$APP/Contents/Info.plist"
cp config.json "$APP/Contents/Resources/config.json"
codesign --force --sign - "$APP"
echo "빌드 완료: $(pwd)/$APP"
open "$APP"
