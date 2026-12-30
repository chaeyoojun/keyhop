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

# 서명. 임시 서명(-)은 빌드마다 앱의 신원이 달라져서, 업데이트할 때마다 macOS 가 다른 앱으로 보고
# 손쉬운 사용 권한을 다시 요구한다. 늘 같은 인증서로 서명하면 신원이 유지되어 권한이 그대로 남는다.
#   KEYHOP_SIGN_P12       서명 인증서(.p12)를 base64 로 바꾼 것 (배포 빌드: GitHub 저장소 비밀 값)
#   KEYHOP_SIGN_PASSWORD  그 .p12 의 암호
# 둘 다 없으면 임시 서명으로 빌드한다.
if [ -n "$KEYHOP_SIGN_P12" ]; then
  KC="$(pwd)/build/sign.keychain-db"
  KCPW="$(uuidgen)"
  security create-keychain -p "$KCPW" "$KC"
  security set-keychain-settings "$KC"
  security unlock-keychain -p "$KCPW" "$KC"
  printf '%s' "$KEYHOP_SIGN_P12" | base64 --decode > build/sign.p12
  security import build/sign.p12 -k "$KC" -P "$KEYHOP_SIGN_PASSWORD" -T /usr/bin/codesign >/dev/null
  rm -f build/sign.p12
  security set-key-partition-list -S apple-tool:,apple: -s -k "$KCPW" "$KC" >/dev/null
  SIGN_ID="$(security find-identity -p codesigning "$KC" | awk '$2 ~ /^[0-9A-F]{40}$/ {print $2; exit}')"
  if [ -z "$SIGN_ID" ]; then echo "서명 인증서를 읽을 수 없습니다 (KEYHOP_SIGN_P12 / KEYHOP_SIGN_PASSWORD 확인)"; exit 1; fi
  # codesign 은 키체인 검색 목록에 있는 키체인에서만 인증서를 찾는 경우가 있다 (--keychain 만으로는
  # "no identity found"). 서명하는 동안만 목록 맨 앞에 넣고, 끝나면 원래 목록으로 되돌린다.
  security list-keychains -d user | sed -e 's/^ *"//' -e 's/"$//' > build/keychains.txt
  restore_keychains() {
    OLDIFS="$IFS"; IFS='
'
    set -- $(cat build/keychains.txt)
    IFS="$OLDIFS"
    security list-keychains -d user -s "$@"
    rm -f build/keychains.txt
    security delete-keychain "$KC" 2>/dev/null || true
  }
  trap restore_keychains EXIT
  (
    IFS='
'
    set -- $(cat build/keychains.txt)
    security list-keychains -d user -s "$KC" "$@"
  )
  codesign --force --keychain "$KC" --timestamp=none --sign "$SIGN_ID" "$APP"
  restore_keychains
  trap - EXIT
  echo "서명: 고정 인증서 ($SIGN_ID)"
else
  codesign --force --sign - "$APP"
  echo "서명: 임시 서명 (업데이트하면 손쉬운 사용 권한을 다시 줘야 합니다)"
fi
codesign -d -r- "$APP" 2>&1 | tail -1

if [ "$1" = "release" ]; then
  ln -s /Applications dist/Applications
  hdiutil create -volname KeyHop -srcfolder dist -ov -format UDZO build/KeyHop.dmg
  mv build/KeyHop.dmg dist/KeyHop.dmg
  echo "배포 파일: $(pwd)/dist/KeyHop.dmg"
else
  echo "빌드 완료: $(pwd)/$APP"
  open "$APP"
fi
