# KBShare

맥북 키보드를 같은 네트워크의 Windows PC 키보드로 빌려 쓰는 작은 도구입니다.
맥북에서 단축키를 누르면 키 입력이 맥북 대신 PC로 가고, 다시 누르면 맥북으로 돌아옵니다.

- 키보드만 공유합니다 (마우스·클립보드 공유 없음).
- 키 입력은 AES-256 + HMAC-SHA256 으로 암호화해 보냅니다.
- 연결이 끊기면 키보드는 자동으로 맥북으로 돌아옵니다.

## 구성

| 폴더 | 역할 |
|---|---|
| `windows/` | PC 쪽 수신 프로그램 (트레이 상주, C#) |
| `mac/` | 맥북 쪽 메뉴 막대 앱 (Swift) |

## 설치

### 1. Windows PC

1. [Releases](../../releases/latest) 에서 `KBShare.exe` 를 받아 원하는 폴더에 두고 실행합니다.
   직접 빌드하려면 `windows\build.cmd` 를 실행합니다 (Windows 기본 내장 컴파일러 사용, 추가 설치 없음).
2. 처음 실행하면 방화벽 허용 창이 뜹니다. 허용해 주세요.
3. 트레이 아이콘 우클릭 → **맥북용 설정 파일(config.json) 저장...** 으로 `config.json` 을 만듭니다.
   이 파일에는 암호화 키가 들어 있으니 다른 사람과 공유하지 마세요.

서명되지 않은 실행 파일이라 SmartScreen 경고가 뜰 수 있습니다.

### 2. 맥북

1. [Releases](../../releases/latest) 에서 `kbshare-mac.zip` 을 받아 압축을 풉니다.
2. 위에서 만든 `config.json` 을 그 폴더에 넣습니다.
3. 터미널에서 그 폴더로 이동해 빌드합니다. (`swiftc` 가 없으면 먼저 `xcode-select --install`)

   ```sh
   sh build.sh
   ```

4. 시스템 설정 → 개인정보 보호 및 보안 → **손쉬운 사용**에서 KBShare 를 허용하고 앱을 다시 실행합니다.
5. 메뉴 막대의 `⌨ Mac` 메뉴에 "데스크탑 연결됨"이 보이면 준비 완료입니다.

## 사용법

- **전환**: 오른쪽 Command 를 빠르게 두 번 누르거나 메뉴 막대 메뉴에서 선택합니다.
  메뉴 막대 표시가 `⌨ PC` 이면 키 입력이 PC 로 갑니다.
- **기본 키 매핑**

  | 맥북 | Windows |
  |---|---|
  | Command | Ctrl |
  | Option (왼쪽) | Alt |
  | Option (오른쪽) | 한/영 |
  | Control | Win |
  | Caps Lock | Caps Lock |

  PC 쪽 `config.json` 의 `modifiers` 에서 바꿀 수 있습니다. 바꾼 뒤 트레이 프로그램을 재시작하세요.
  사용할 수 있는 값: `lctrl` `rctrl` `lalt` `ralt` `lwin` `rwin` `lshift` `rshift` `caps` `hangul` `hanja` `none`

## 알아둘 점

- 관리자 권한으로 실행된 창(UAC 창 포함)에는 입력이 들어가지 않습니다.
- 맥북의 Caps Lock(한/A) 키는 PC 모드에서도 맥북 자체의 입력 소스를 바꿉니다.
- 맥북 앱을 다시 빌드하면 손쉬운 사용 권한을 다시 허용해야 할 수 있습니다.
- 문제가 생기면 로그를 확인하세요: PC 는 실행 파일 옆의 `kbshare.log`, 맥북은 `~/Library/Logs/KBShare.log`.
  글자 키 내용은 기록하지 않습니다.
