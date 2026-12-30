// KeyHop (맥북): Windows PC 와 키보드·마우스를 주고받는 메뉴 막대 앱.
//  - 맥북 키보드 / 트랙패드 입력을 PC 로 보낸다.
//  - PC 마우스 입력을 받아 맥북 포인터를 움직인다.
// 빌드: sh build.sh   (Xcode Command Line Tools 필요: xcode-select --install)
import QuartzCore
import Cocoa
import Network
import CryptoKit
import CommonCrypto
import ServiceManagement
import IOKit.pwr_mgt
import Carbon.HIToolbox
import IOKit.hidsystem

/// 키보드가 PC 로 가 있는 동안 맥북의 한/A(Caps Lock) 키를 F18 로 바꿔 둔다.
/// macOS 는 이 키로 한/영을 바꾸는 일을 앱이 가로채기 전 단계에서 하므로, 키 자체를 다른 키로 바꿔야
/// 맥북의 한/영과 Caps Lock 이 건드려지지 않는다. 재부팅하면 풀리는 설정이고, 다른 키 바꾸기 설정은 그대로 둔다.
enum CapsRemap {
    static let f18KeyCode: UInt16 = 79
    private static let src = 0x7_0000_0039, dst = 0x7_0000_006D   // Caps Lock -> F18
    private static let srcKey = "HIDKeyboardModifierMappingSrc", dstKey = "HIDKeyboardModifierMappingDst"
    private(set) static var active = false

    static func set(_ on: Bool) {
        let client = IOHIDEventSystemClientCreateSimpleClient(kCFAllocatorDefault)
        let current = IOHIDEventSystemClientCopyProperty(client, "UserKeyMapping" as CFString) as? [[String: Any]] ?? []
        var list = current.filter { !(($0[srcKey] as? Int) == src && ($0[dstKey] as? Int) == dst) }
        // 사용자가 Caps Lock 을 이미 다른 키로 바꿔 두었으면 건드리지 않는다
        if on && list.contains(where: { ($0[srcKey] as? Int) == src }) { active = false; return }
        if on { list.append([srcKey: src, dstKey: dst]) }
        if on || list.count != current.count {
            let ok = IOHIDEventSystemClientSetProperty(client, "UserKeyMapping" as CFString, list as CFArray)
            if !ok { logLine("한/A 키 바꾸기 실패"); active = false; return }
        }
        active = on
    }
}

// MARK: - 진단 로그 (~/Library/Logs/KeyHop.log). 글자 키는 기록하지 않는다.

let logURL = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs/KeyHop.log")
let logFormatter: DateFormatter = {
    let f = DateFormatter()
    f.dateFormat = "yyyy-MM-dd HH:mm:ss.SSS"
    return f
}()

func logLine(_ msg: String) {
    let line = logFormatter.string(from: Date()) + " " + msg + "\n"
    guard let data = line.data(using: .utf8) else { return }
    if let h = try? FileHandle(forWritingTo: logURL) {
        h.seekToEndOfFile()
        h.write(data)
        h.closeFile()
    } else {
        try? data.write(to: logURL)
    }
}

// MARK: - 상수

enum Msg {
    static let ping: UInt8 = 0
    static let key: UInt8 = 1
    static let tap: UInt8 = 2
    static let releaseAll: UInt8 = 3
    static let macState: UInt8 = 4
    static let mouseMove: UInt8 = 5
    static let mouseButton: UInt8 = 6
    static let scroll: UInt8 = 7
    static let pcMouseRequest: UInt8 = 8
    static let pcMouseState: UInt8 = 9
    static let rawKey: UInt8 = 10      // PC 키보드 -> 맥북 (Windows 스캔코드)
    static let edgeEnter: UInt8 = 11   // PC 마우스가 화면 끝을 넘어 들어옴 [쪽, 위치(2)]
    static let edgeLeave: UInt8 = 12   // 맥북 화면 끝을 넘어 PC 로 돌아감 [위치(2)]
    static let blob: UInt8 = 13        // 큰 데이터(클립보드·파일)의 조각 [종류, 플래그, 데이터…]
    static let lock: UInt8 = 14        // 화면을 잠갔다: 그쪽도 잠가 달라
}

// 큰 데이터 조각 (Msg.blob). 프레임 하나가 512바이트를 넘을 수 없어서 잘라 보낸다.
// 첫 조각의 데이터: 전체 길이(4) [+ 파일이면 이름 길이(2) + 이름(UTF-8)]. 내용은 그다음 조각부터 온다.
enum Blob {
    static let text: UInt8 = 1     // 클립보드 글자 (UTF-8)
    static let image: UInt8 = 2    // 클립보드 그림 (PNG)
    static let file: UInt8 = 3     // 파일
    static let first: UInt8 = 1    // 플래그
    static let last: UInt8 = 2
    static let cancel: UInt8 = 4
    static let chunk = 448
    static let maxText = 4 << 20
    static let maxImage = 32 << 20
}

// 음량·재생 키는 키코드가 없어서 Msg.key 에 0x300 + 종류로 실어 보낸다.
// 종류: 0 음량 올림, 1 음량 내림, 7 음소거, 16 재생/일시정지, 17 다음, 18 이전, 19 빨리 감기, 20 되감기
let mediaKeyBase = 0x300
let mediaKeyTypes: Set<Int> = [0, 1, 7, 16, 17, 18, 19, 20]


let flagShift: UInt64 = 0x20000
let flagCtrl: UInt64 = 0x40000
let flagOpt: UInt64 = 0x80000
let flagCmd: UInt64 = 0x100000
let allModFlags: UInt64 = flagShift | flagCtrl | flagOpt | flagCmd

/// 수정 키 키코드 -> 좌우 공통 플래그 비트
let modifierFlag: [UInt16: UInt64] = [
    56: flagShift, 60: flagShift,
    59: flagCtrl, 62: flagCtrl,
    58: flagOpt, 61: flagOpt,
    55: flagCmd, 54: flagCmd,
]
let modifierNames: [UInt16: String] = [
    54: "오른쪽 ⌘", 55: "왼쪽 ⌘", 56: "왼쪽 ⇧", 60: "오른쪽 ⇧",
    58: "왼쪽 ⌥", 61: "오른쪽 ⌥", 59: "왼쪽 ⌃", 62: "오른쪽 ⌃",
]
let keyNames: [UInt16: String] = [
    0: "A", 1: "S", 2: "D", 3: "F", 4: "H", 5: "G", 6: "Z", 7: "X", 8: "C", 9: "V", 11: "B",
    12: "Q", 13: "W", 14: "E", 15: "R", 16: "Y", 17: "T", 18: "1", 19: "2", 20: "3", 21: "4",
    22: "6", 23: "5", 24: "=", 25: "9", 26: "7", 27: "-", 28: "8", 29: "0", 30: "]", 31: "O",
    32: "U", 33: "[", 34: "I", 35: "P", 36: "Return", 37: "L", 38: "J", 39: "'", 40: "K",
    41: ";", 42: "\\", 43: ",", 44: "/", 45: "N", 46: "M", 47: ".", 48: "Tab", 49: "Space",
    50: "`", 51: "Delete", 53: "Esc", 122: "F1", 120: "F2", 99: "F3", 118: "F4", 96: "F5",
    97: "F6", 98: "F7", 100: "F8", 101: "F9", 109: "F10", 103: "F11", 111: "F12",
    123: "←", 124: "→", 125: "↓", 126: "↑",
]
let keyCapsLock: UInt16 = 57
let keyEscape: UInt16 = 53

/// 이 앱이 직접 만든 마우스 이벤트 표시 (다시 가로채지 않기 위해)
let injectedMark: Int64 = 0x4B425348

// PC 키보드의 Ctrl·Alt·Win 을 맥북에 넣을 때 고를 수 있는 맥 수정 키 (왼쪽/오른쪽 키코드)
let pcModifierChoices: [(id: String, title: String, left: CGKeyCode, right: CGKeyCode)] = [
    ("cmd", "⌘ Command", 55, 54),
    ("opt", "⌥ Option", 58, 61),
    ("ctrl", "⌃ Control", 59, 62),
]
// 미리 정해 둔 조합. keys 는 PC 의 [Ctrl, Alt, Win] 이 될 맥 수정 키
let pcModifierPresets: [(title: String, keys: [String])] = [
    ("PC 에서 쓰던 단축키 그대로 — Ctrl+C 로 복사 (Ctrl 이 ⌘)", ["cmd", "opt", "ctrl"]),
    ("키 위치를 맥북과 똑같이 — 스페이스 옆 Alt 로 복사 (Alt 가 ⌘)", ["ctrl", "cmd", "opt"]),
    ("키에 적힌 이름대로 — Win+C 로 복사 (Win 이 ⌘)", ["ctrl", "opt", "cmd"]),
]

// 메뉴의 '추가 기능'에서 켜고 끄는 것들
enum Option: String, CaseIterable {
    case clipboard, mediaKeys, scrollOut, scrollIn, lockTogether, keepAwake, receiveFiles

    var title: String {
        switch self {
        case .clipboard: return "클립보드 공유"
        case .mediaKeys: return "음량·재생 키도 PC 로 보내기"
        case .scrollOut: return "PC 로 보내는 스크롤 방향 뒤집기"
        case .scrollIn: return "PC 마우스의 스크롤 방향 뒤집기"
        case .lockTogether: return "화면을 잠그면 PC 도 함께 잠그기"
        case .keepAwake: return "입력을 PC 로 보내는 동안 잠들지 않기"
        case .receiveFiles: return "PC 가 보낸 파일 받기"
        }
    }

    var defaultValue: Bool { return self != .scrollOut && self != .scrollIn }
}

// MARK: - 설정

struct Hotkey: Equatable {
    var kind: String = "none"   // none | double(수정 키 두 번) | combo(조합)
    var keyCode: UInt16 = 0
    var mods: UInt64 = 0

    func toDict() -> [String: Any] {
        return ["kind": kind, "keyCode": Int(keyCode), "mods": Int(mods)]
    }

    static func from(_ any: Any?) -> Hotkey? {
        guard let d = any as? [String: Any],
              let kind = d["kind"] as? String,
              let code = d["keyCode"] as? Int,
              let mods = d["mods"] as? Int else { return nil }
        return Hotkey(kind: kind, keyCode: UInt16(truncatingIfNeeded: code), mods: UInt64(truncatingIfNeeded: mods))
    }

    var text: String {
        switch kind {
        case "double":
            return (modifierNames[keyCode] ?? "키 \(keyCode)") + " 두 번"
        case "combo":
            var s = ""
            if mods & flagCtrl != 0 { s += "⌃" }
            if mods & flagOpt != 0 { s += "⌥" }
            if mods & flagShift != 0 { s += "⇧" }
            if mods & flagCmd != 0 { s += "⌘" }
            return s + (keyNames[keyCode] ?? "키 \(keyCode)")
        default:
            return "(없음)"
        }
    }
}

enum Action: Int, CaseIterable {
    case keyboard = 0   // 맥북 키보드 -> PC
    case pointer = 1    // 맥북 트랙패드 -> PC
    case pcMouse = 2    // PC 마우스 -> 맥북

    var title: String {
        switch self {
        case .keyboard: return "키보드 → PC"
        case .pointer: return "트랙패드 → PC"
        case .pcMouse: return "PC 마우스 → 맥북"
        }
    }
}

func dataFromHex(_ s: String) -> [UInt8]? {
    let chars = Array(s.trimmingCharacters(in: .whitespacesAndNewlines))
    guard chars.count % 2 == 0 else { return nil }
    var out = [UInt8]()
    var i = 0
    while i < chars.count {
        guard let b = UInt8(String(chars[i...i + 1]), radix: 16) else { return nil }
        out.append(b)
        i += 2
    }
    return out
}

func hexFromData(_ d: [UInt8]) -> String {
    return d.map { String(format: "%02x", $0) }.joined()
}

/// 연결 코드로 저장해 둔 PC 하나
struct SavedPC {
    var name: String        // 연결 코드의 첫 주소에서 딴 이름 (예: MYPC)
    var hosts: [String]
    var port: Int
    var key: [UInt8]

    init?(hosts: [String], port: Int, key: [UInt8]) {
        guard let first = hosts.first, !first.isEmpty, port > 0, port < 65536, key.count == 32 else { return nil }
        self.hosts = hosts
        self.port = port
        self.key = key
        name = first.hasSuffix(".local") ? String(first.dropLast(6)) : first
    }

    init?(_ any: Any) {
        guard let o = any as? [String: Any], let h = o["hosts"] as? [String], let p = o["port"] as? Int,
              let k = o["key"] as? String, let bytes = dataFromHex(k) else { return nil }
        self.init(hosts: h, port: p, key: bytes)
    }

    func toDict() -> [String: Any] { return ["hosts": hosts, "port": port, "key": hexFromData(key)] }
}

enum PairResult { case added, updated, invalid, full }

final class Settings {
    static let maxPCs = 3
    var pcs: [SavedPC] = []     // 저장해 둔 PC (최대 3대)
    var selectedPC = -1         // 이 순번의 PC 에만 붙는다. -1 이면 저장된 PC 를 차례로 찾는다
    var hotkeys: [Hotkey] = [
        Hotkey(kind: "double", keyCode: 54, mods: 0),                                // 오른쪽 ⌘ 두 번
        Hotkey(kind: "combo", keyCode: 46, mods: flagCtrl | flagOpt | flagCmd),      // ⌃⌥⌘M
        Hotkey(kind: "combo", keyCode: 35, mods: flagCtrl | flagOpt | flagCmd),      // ⌃⌥⌘P
    ]
    var linkPointer = false     // 키보드 전환 시 트랙패드도 함께
    var pointerSpeed = 1.0
    var showBadge = true        // 전환되어 있는 동안 화면 구석에 상태 표시
    var kbFollow = true         // 키보드가 PC 마우스를 따라간다
    var pcModifiers = pcModifierPresets[0].keys   // PC 의 [Ctrl, Alt, Win] 이 맥북에서 될 수정 키
    var options: [String: Bool] = [:]             // '추가 기능' (없는 항목은 기본값)

    func isOn(_ o: Option) -> Bool { return options[o.rawValue] ?? o.defaultValue }

    var isPaired: Bool { return !pcs.isEmpty }

    /// 접속을 시도할 곳들. PC 를 골라 두었으면 그 PC 만, 아니면 저장된 PC 를 모두 차례로.
    var targets: [Link.Target] {
        let chosen = selectedPC >= 0 && selectedPC < pcs.count ? [pcs[selectedPC]] : pcs
        return chosen.flatMap { pc in pc.hosts.map { Link.Target(name: pc.name, host: $0, port: pc.port, key: pc.key) } }
    }

    private var fileURL: URL {
        let dir = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/KeyHop")
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("settings.json")
    }

    func load() {
        // 예전 이름(KBShare)으로 쓰던 설정이 있으면 이어받는다
        let fm = FileManager.default
        let oldURL = fm.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/KBShare/settings.json")
        if !fm.fileExists(atPath: fileURL.path) && fm.fileExists(atPath: oldURL.path) {
            try? fm.copyItem(at: oldURL, to: fileURL)
        }
        guard let data = try? Data(contentsOf: fileURL),
              let parsed = try? JSONSerialization.jsonObject(with: data),
              let o = parsed as? [String: Any] else { return }
        if let list = o["pcs"] as? [Any] {
            pcs = Array(list.compactMap { SavedPC($0) }.prefix(Settings.maxPCs))
        } else if let h = o["hosts"] as? [String], let k = o["key"] as? String, let bytes = dataFromHex(k),
                  let pc = SavedPC(hosts: h, port: o["port"] as? Int ?? 24900, key: bytes) {
            pcs = [pc]   // PC 를 하나만 저장하던 예전 설정
        }
        if let i = o["selectedPC"] as? Int, i >= 0, i < pcs.count { selectedPC = i }
        if let list = o["hotkeys"] as? [Any] {
            for (i, item) in list.enumerated() where i < hotkeys.count {
                if let h = Hotkey.from(item) { hotkeys[i] = h }
            }
        }
        if let b = o["linkPointer"] as? Bool { linkPointer = b }
        if let b = o["showBadge"] as? Bool { showBadge = b }
        if let b = o["kbFollow"] as? Bool { kbFollow = b }
        if let s = o["pointerSpeed"] as? Double, s > 0.1, s < 10 { pointerSpeed = s }
        if let m = o["pcModifiers"] as? [String], m.count == 3,
           m.allSatisfy({ id in pcModifierChoices.contains { $0.id == id } }) { pcModifiers = m }
        if let opts = o["options"] as? [String: Bool] { options = opts }
    }

    func save() {
        var o: [String: Any] = [
            "pcs": pcs.map { $0.toDict() },
            "selectedPC": selectedPC,
            "hotkeys": hotkeys.map { $0.toDict() },
            "linkPointer": linkPointer,
            "showBadge": showBadge,
            "kbFollow": kbFollow,
            "pointerSpeed": pointerSpeed,
            "pcModifiers": pcModifiers,
            "options": options,
        ]
        // 예전 버전으로 되돌려도 첫 번째 PC 와는 계속 연결되도록 예전 자리에도 적어 둔다
        if let first = pcs.first {
            o["hosts"] = first.hosts
            o["port"] = first.port
            o["key"] = hexFromData(first.key)
        }
        guard let data = try? JSONSerialization.data(withJSONObject: o, options: [.prettyPrinted]) else { return }
        let url = fileURL
        try? data.write(to: url, options: .atomic)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
    }

    /// PC 트레이 설정 창에서 복사한 연결 코드를 적용한다.
    /// 이미 저장된 PC 의 코드면 주소만 고치고, 새 PC 면 추가한다 (3대까지).
    func applyPairingCode(_ raw: String) -> PairResult {
        let code = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard code.hasPrefix("KBS1-") else { return .invalid }
        var b64 = String(code.dropFirst(5))
            .replacingOccurrences(of: "-", with: "+")
            .replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64 += "=" }
        guard let data = Data(base64Encoded: b64),
              let parsed = try? JSONSerialization.jsonObject(with: data),
              let o = parsed as? [String: Any],
              let h = o["h"] as? [String], !h.isEmpty,
              let p = o["p"] as? Int, p > 0, p < 65536,
              let k = o["k"] as? String,
              let bytes = dataFromHex(k), let pc = SavedPC(hosts: h, port: p, key: bytes) else { return .invalid }
        if let i = pcs.firstIndex(where: { $0.key == pc.key }) {
            pcs[i] = pc
            save()
            return .updated
        }
        guard pcs.count < Settings.maxPCs else { return .full }
        pcs.append(pc)
        save()
        return .added
    }

    func removePC(at i: Int) {
        guard i >= 0, i < pcs.count else { return }
        pcs.remove(at: i)
        if selectedPC == i { selectedPC = -1 } else if selectedPC > i { selectedPC -= 1 }
        save()
    }
}

// MARK: - 암호화 (AES-256-CBC + HMAC-SHA256)

func randomBytes(_ n: Int) -> [UInt8] {
    var g = SystemRandomNumberGenerator()
    return (0..<n).map { _ in UInt8.random(in: 0...255, using: &g) }
}

func hmacSHA256(_ key: [UInt8], _ msg: [UInt8]) -> [UInt8] {
    let code = HMAC<SHA256>.authenticationCode(for: msg, using: SymmetricKey(data: key))
    return Array(code)
}

func aesCBC(encrypt: Bool, key: [UInt8], iv: [UInt8], input: [UInt8]) -> [UInt8]? {
    let capacity = input.count + kCCBlockSizeAES128
    var out = [UInt8](repeating: 0, count: capacity)
    var outLen = 0
    let status = CCCrypt(CCOperation(encrypt ? kCCEncrypt : kCCDecrypt), CCAlgorithm(kCCAlgorithmAES),
                         CCOptions(kCCOptionPKCS7Padding),
                         key, key.count, iv,
                         input, input.count,
                         &out, capacity, &outLen)
    guard status == CCCryptorStatus(kCCSuccess) else { return nil }
    return Array(out[0..<outLen])
}

func be16(_ v: Int) -> [UInt8] {
    let c = UInt16(bitPattern: Int16(clamping: v))
    return [UInt8(c >> 8), UInt8(c & 0xff)]
}

func s16(_ d: [UInt8], _ offset: Int) -> Int {
    let u = (UInt16(d[offset]) << 8) | UInt16(d[offset + 1])
    return Int(Int16(bitPattern: u))
}

// MARK: - PC 와의 연결
// 프레임: 길이(2) + IV(16) + AES-256-CBC(순번(8)+종류(1)+데이터) + HMAC-SHA256(32)

final class Link {
    /// 접속을 시도할 곳 하나 (저장된 PC 의 주소 하나)
    struct Target {
        let name: String
        let host: String
        let port: Int
        let key: [UInt8]
    }

    private let queue = DispatchQueue(label: "keyhop.net")
    private var targets: [Target] = []
    private var key: [UInt8] = []      // 지금 시도 중인 PC 의 키
    private var name = ""              // 지금 시도 중인 PC 의 이름
    private var conn: NWConnection?
    private var connStarted = Date()
    private var hostIndex = 0
    private var txEnc: [UInt8] = []
    private var txMac: [UInt8] = []
    private var rxEnc: [UInt8] = []
    private var rxMac: [UInt8] = []
    private var txSeq: UInt64 = 0
    private var rxSeq: UInt64 = 0
    private var rxBuf: [UInt8] = []
    private var ready = false
    private var lastRx = Date()
    private var timer: DispatchSourceTimer?

    /// 연결 상태가 바뀌면 메인 스레드에서 호출된다 (연결 여부, PC 이름).
    var onState: ((Bool, String) -> Void)?
    /// PC 가 보낸 메시지 (종류, 데이터). 메인 스레드에서 호출된다.
    var onMessage: ((UInt8, [UInt8]) -> Void)?

    func configure(targets: [Target]) {
        queue.async {
            self.targets = targets
            self.hostIndex = 0
            self.drop()
        }
    }

    func start() {
        let t = DispatchSource.makeTimerSource(queue: queue)
        t.schedule(deadline: .now(), repeating: 1.0)
        t.setEventHandler { [weak self] in self?.tick() }
        t.resume()
        timer = t
    }

    func send(_ type: UInt8, _ data: [UInt8]) {
        queue.async { self.sendFrame(type: type, data: data) }
    }

    /// 큰 데이터를 여러 메시지로 나눠 보낸다. next 는 다음 메시지의 데이터를 돌려주고, 끝나면 nil 을 돌려준다.
    /// 한꺼번에 밀어 넣지 않고 앞의 묶음이 나간 뒤에 다음 묶음을 보내서, 그 사이의 키·마우스 입력이 밀리지 않는다.
    /// next 는 연결 스레드에서, done(성공 여부)은 메인 스레드에서 호출된다.
    func sendStream(type: UInt8, next: @escaping () -> [UInt8]?, done: @escaping (Bool) -> Void) {
        queue.async { self.pump(type: type, next: next, done: done) }
    }

    private func pump(type: UInt8, next: @escaping () -> [UInt8]?, done: @escaping (Bool) -> Void) {
        guard ready, let c = conn else { DispatchQueue.main.async { done(false) }; return }
        var batch: [[UInt8]] = []
        var finished = false
        while batch.count < 128 {
            guard let d = next() else { finished = true; break }
            batch.append(d)
        }
        if batch.isEmpty { DispatchQueue.main.async { done(true) }; return }
        for (i, d) in batch.enumerated() {
            guard i == batch.count - 1 else { sendFrame(type: type, data: d); continue }
            sendFrame(type: type, data: d) { [weak self, weak c] ok in
                guard let self = self, ok, let c = c, self.conn === c else { DispatchQueue.main.async { done(false) }; return }
                if finished { DispatchQueue.main.async { done(true) } } else { self.pump(type: type, next: next, done: done) }
            }
        }
    }

    private func tick() {
        if ready {
            // PC 가 1초마다 보내는 신호가 3초 넘게 없으면 끊긴 것으로 본다
            if Date().timeIntervalSince(lastRx) > 3 { drop() } else { sendFrame(type: Msg.ping, data: []) }
        } else if conn == nil {
            connect()
        } else if Date().timeIntervalSince(connStarted) > 4 {
            drop()
        }
    }

    private func connect() {
        guard !targets.isEmpty else { return }
        let target = targets[hostIndex % targets.count]
        hostIndex += 1
        guard target.key.count == 32, let p = NWEndpoint.Port(rawValue: UInt16(truncatingIfNeeded: target.port)) else { return }
        key = target.key
        name = target.name
        let host = target.host
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        tcp.connectionTimeout = 3
        let params = NWParameters(tls: nil, tcp: tcp)
        let c = NWConnection(host: NWEndpoint.Host(host), port: p, using: params)
        conn = c
        connStarted = Date()
        c.stateUpdateHandler = { [weak self, weak c] state in
            guard let self = self, let c = c, self.conn === c else { return }
            switch state {
            case .ready:
                self.handshake(c)
            case .failed, .waiting, .cancelled:
                self.drop()
            default:
                break
            }
        }
        c.start(queue: queue)
    }

    private func handshake(_ c: NWConnection) {
        let clientNonce = randomBytes(16)
        let hello = Array("KBS2".utf8) + clientNonce
        c.send(content: Data(hello), completion: .contentProcessed { _ in })
        c.receive(minimumIncompleteLength: 16, maximumLength: 16) { [weak self, weak c] data, _, _, error in
            guard let self = self, let c = c, self.conn === c else { return }
            guard let received = data, received.count == 16, error == nil else { self.drop(); return }
            let nonces = clientNonce + [UInt8](received)
            self.txEnc = hmacSHA256(self.key, Array("c2s-enc".utf8) + nonces)
            self.txMac = hmacSHA256(self.key, Array("c2s-mac".utf8) + nonces)
            self.rxEnc = hmacSHA256(self.key, Array("s2c-enc".utf8) + nonces)
            self.rxMac = hmacSHA256(self.key, Array("s2c-mac".utf8) + nonces)
            self.txSeq = 0
            self.rxSeq = 0
            self.rxBuf = []
            self.ready = true
            self.lastRx = Date()
            self.sendFrame(type: Msg.ping, data: [])
            self.readLoop(c)
            let pc = self.name
            DispatchQueue.main.async { self.onState?(true, pc) }
        }
    }

    private func readLoop(_ c: NWConnection) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 4096) { [weak self, weak c] data, _, isComplete, error in
            guard let self = self, let c = c, self.conn === c else { return }
            if let d = data, !d.isEmpty {
                self.rxBuf.append(contentsOf: d)
                if !self.parse() { self.drop(); return }
            }
            if isComplete || error != nil { self.drop(); return }
            self.readLoop(c)
        }
    }

    /// 받은 바이트에서 프레임을 꺼내 검증한다. 잘못된 프레임이면 false.
    private func parse() -> Bool {
        while rxBuf.count >= 2 {
            let len = (Int(rxBuf[0]) << 8) | Int(rxBuf[1])
            guard len >= 64, len <= 512, (len - 48) % 16 == 0 else { return false }
            guard rxBuf.count >= 2 + len else { break }
            let body = Array(rxBuf[2..<(2 + len)])
            rxBuf.removeFirst(2 + len)

            let expected = hmacSHA256(rxMac, Array(body[0..<(len - 32)]))
            var diff: UInt8 = 0
            for i in 0..<32 { diff |= expected[i] ^ body[len - 32 + i] }
            guard diff == 0 else { return false }

            guard let plain = aesCBC(encrypt: false, key: rxEnc, iv: Array(body[0..<16]),
                                     input: Array(body[16..<(len - 32)])),
                  plain.count >= 9 else { return false }
            var seq: UInt64 = 0
            for i in 0..<8 { seq = (seq << 8) | UInt64(plain[i]) }
            guard seq > rxSeq else { return false }
            rxSeq = seq
            lastRx = Date()

            let type = plain[8]
            if type != Msg.ping {
                let payload = Array(plain[9...])
                DispatchQueue.main.async { self.onMessage?(type, payload) }
            }
        }
        return true
    }

    private func drop() {
        let wasReady = ready
        ready = false
        rxBuf = []
        if let c = conn {
            conn = nil
            c.cancel()
        }
        let pc = name
        if wasReady { DispatchQueue.main.async { self.onState?(false, pc) } }
    }

    /// then: 이 프레임이 나갔는지(연결 스레드에서 호출)
    private func sendFrame(type: UInt8, data: [UInt8], then: ((Bool) -> Void)? = nil) {
        guard ready, let c = conn else { then?(false); return }
        txSeq += 1
        var plain = [UInt8]()
        for shift in stride(from: 56, through: 0, by: -8) {
            plain.append(UInt8((txSeq >> UInt64(shift)) & 0xff))
        }
        plain.append(type)
        plain.append(contentsOf: data)
        let iv = randomBytes(16)
        guard let cipher = aesCBC(encrypt: true, key: txEnc, iv: iv, input: plain) else { then?(false); return }
        var body = iv + cipher
        let tag = hmacSHA256(txMac, body)
        body.append(contentsOf: tag)
        let frame = [UInt8(body.count >> 8), UInt8(body.count & 0xff)] + body
        c.send(content: Data(frame), completion: .contentProcessed { [weak self, weak c] error in
            guard let self = self, let c = c, self.conn === c else { then?(false); return }
            if error != nil { self.drop() }
            then?(error == nil)
        })
    }
}

// MARK: - PC 마우스 입력을 맥북 포인터에 넣기

final class PointerInjector {
    private let source = CGEventSource(stateID: .hidSystemState)
    private var pos = CGPoint.zero
    private var buttons = Set<Int>()
    private var clickCount = 1
    private var lastClickAt: TimeInterval = 0
    private var lastClickButton = -1
    private var lastClickPos = CGPoint.zero
    private var scrollAccY = 0.0
    private var scrollAccX = 0.0

    init() {
        source?.userData = injectedMark
    }

    func begin() {
        pos = CGEvent(source: nil)?.location ?? .zero
        scrollAccY = 0
        scrollAccX = 0
        edgeSide = nil
    }

    // 화면 끝 넘기기: PC 에서 본 이 맥북의 위치 (0 왼쪽, 1 오른쪽, 2 위, 3 아래). nil 이면 단축키로 켠 것.
    var edgeSide: Int? = nil
    var onLeave: ((Int) -> Void)?
    private var overshoot: CGFloat = 0

    /// PC 마우스가 화면 끝을 넘어 들어왔다: 맞은편 끝에 포인터를 놓는다. frac 은 가장자리에서의 위치 (0~65535).
    func enter(side: Int, frac: Int) {
        let b = displayBounds()
        let f = CGFloat(frac) / 65535
        switch side {
        case 0: pos = CGPoint(x: b.maxX - 3, y: b.minY + f * (b.height - 1))
        case 1: pos = CGPoint(x: b.minX + 2, y: b.minY + f * (b.height - 1))
        case 2: pos = CGPoint(x: b.minX + f * (b.width - 1), y: b.maxY - 3)
        default: pos = CGPoint(x: b.minX + f * (b.width - 1), y: b.minY + 2)
        }
        overshoot = 0
        edgeSide = side
        CGWarpMouseCursorPosition(pos)
        post(.mouseMoved, button: 0)
    }

    /// 들어온 쪽 끝에서 계속 바깥으로 밀면 PC 로 돌아간다. 돌아가면 true.
    private func checkLeave(dx: Int, dy: Int, bounds b: CGRect) -> Bool {
        guard let side = edgeSide else { return false }
        let push: Int
        let atEdge: Bool
        switch side {
        case 0: push = dx; atEdge = pos.x >= b.maxX - 2
        case 1: push = -dx; atEdge = pos.x <= b.minX + 1
        case 2: push = dy; atEdge = pos.y >= b.maxY - 2
        default: push = -dy; atEdge = pos.y <= b.minY + 1
        }
        if atEdge && push > 0 { overshoot += CGFloat(push) } else if push < 0 || !atEdge { overshoot = 0 }
        guard overshoot >= 24 else { return false }
        edgeSide = nil
        let f = side < 2 ? (pos.y - b.minY) / max(1, b.height - 1) : (pos.x - b.minX) / max(1, b.width - 1)
        onLeave?(Int(min(max(f, 0), 1) * 65535))
        return true
    }

    private func displayBounds() -> CGRect {
        var count: UInt32 = 0
        CGGetActiveDisplayList(0, nil, &count)
        guard count > 0 else { return CGDisplayBounds(CGMainDisplayID()) }
        var ids = [CGDirectDisplayID](repeating: 0, count: Int(count))
        CGGetActiveDisplayList(count, &ids, &count)
        var rect = CGRect.null
        for id in ids.prefix(Int(count)) { rect = rect.union(CGDisplayBounds(id)) }
        return rect
    }

    private func post(_ type: CGEventType, button: Int, dx: Int = 0, dy: Int = 0, click: Bool = false) {
        let cgButton: CGMouseButton = button == 0 ? .left : (button == 1 ? .right : .center)
        guard let e = CGEvent(mouseEventSource: source, mouseType: type,
                              mouseCursorPosition: pos, mouseButton: cgButton) else { return }
        e.setIntegerValueField(.eventSourceUserData, value: injectedMark)
        if button > 2 { e.setIntegerValueField(.mouseEventButtonNumber, value: Int64(button)) }
        if click { e.setIntegerValueField(.mouseEventClickState, value: Int64(clickCount)) }
        if dx != 0 || dy != 0 {
            e.setIntegerValueField(.mouseEventDeltaX, value: Int64(dx))
            e.setIntegerValueField(.mouseEventDeltaY, value: Int64(dy))
        }
        e.post(tap: .cghidEventTap)
    }

    func move(dx: Int, dy: Int) {
        let b = displayBounds()
        pos.x = min(max(pos.x + CGFloat(dx), b.minX), b.maxX - 1)
        pos.y = min(max(pos.y + CGFloat(dy), b.minY), b.maxY - 1)
        if buttons.isEmpty && checkLeave(dx: dx, dy: dy, bounds: b) { return }
        if buttons.contains(0) {
            post(.leftMouseDragged, button: 0, dx: dx, dy: dy, click: true)
        } else if buttons.contains(1) {
            post(.rightMouseDragged, button: 1, dx: dx, dy: dy, click: true)
        } else if let other = buttons.first {
            post(.otherMouseDragged, button: other, dx: dx, dy: dy, click: true)
        } else {
            post(.mouseMoved, button: 0, dx: dx, dy: dy)
        }
    }

    func button(_ b: Int, down: Bool) {
        guard b >= 0, b <= 4 else { return }
        if down {
            let now = ProcessInfo.processInfo.systemUptime
            let near = abs(pos.x - lastClickPos.x) < 5 && abs(pos.y - lastClickPos.y) < 5
            if b == lastClickButton && near && now - lastClickAt < NSEvent.doubleClickInterval {
                clickCount += 1
            } else {
                clickCount = 1
            }
            lastClickAt = now
            lastClickButton = b
            lastClickPos = pos
            buttons.insert(b)
        } else {
            guard buttons.remove(b) != nil else { return }
        }
        let type: CGEventType
        switch b {
        case 0: type = down ? .leftMouseDown : .leftMouseUp
        case 1: type = down ? .rightMouseDown : .rightMouseUp
        default: type = down ? .otherMouseDown : .otherMouseUp
        }
        post(type, button: b, click: true)
    }

    /// dy, dx 는 Windows 휠 단위 (한 칸 = 120)
    func scroll(dy: Int, dx: Int) {
        // 실제 마우스 휠처럼 "줄" 단위로 보낸다. 픽셀 단위는 트랙패드로 취급되어, 릴스처럼
        // 한 화면씩 넘어가는 페이지에서 한 칸 굴리면 조금 움직였다가 제자리로 돌아온다.
        // 한 칸 = 3줄, 한 줄 = 16픽셀이라 일반 앱에서의 이동량(48픽셀)은 그대로다.
        scrollAccY += Double(dy) / 120.0 * 3.0
        scrollAccX += -Double(dx) / 120.0 * 3.0   // 가로 방향은 부호가 반대
        let py = Int(scrollAccY.rounded(.towardZero))
        let px = Int(scrollAccX.rounded(.towardZero))
        scrollAccY -= Double(py)
        scrollAccX -= Double(px)
        guard py != 0 || px != 0 else { return }
        source?.pixelsPerLine = 16
        guard let e = CGEvent(scrollWheelEvent2Source: source, units: .line, wheelCount: 2,
                              wheel1: Int32(py), wheel2: Int32(px), wheel3: 0) else { return }
        e.setIntegerValueField(.eventSourceUserData, value: injectedMark)
        e.post(tap: .cghidEventTap)
    }

    func releaseAll() {
        for b in Array(buttons) { button(b, down: false) }
    }
}

// PC 키보드 입력(Windows 스캔코드)을 이 맥북에 넣는다.
// 수정 키는 기본으로 맥북 키보드를 PC 로 보낼 때의 반대로 바꾼다: Ctrl→⌘, Alt→⌥, Win→⌃ (설정에서 바꿀 수 있다).
// 한/영 키는 입력 소스 전환(⌃Space).
final class KeyInjector {
    private let source = CGEventSource(stateID: .hidSystemState)
    private var down = Set<CGKeyCode>()
    private var flags: UInt64 = 0
    private var printScreenDown = false
    private var modifierOverride: [Int: CGKeyCode] = [:]   // 설정에서 고른 Ctrl·Alt·Win 변환
    // PC 키보드의 음량·재생 키 -> 맥의 미디어 키 종류. 스캔코드(확장) 또는 0x1000 | 가상키로 온다.
    private let mediaMap: [Int: Int] = [
        0x130: 0, 0x12E: 1, 0x120: 7, 0x122: 16, 0x119: 17, 0x110: 18,
        0x10AF: 0, 0x10AE: 1, 0x10AD: 7, 0x10B3: 16, 0x10B0: 17, 0x10B1: 18,
    ]

    private func postMedia(_ kind: Int, _ isDown: Bool) {
        let state = isDown ? 0xA : 0xB
        guard let e = NSEvent.otherEvent(with: .systemDefined, location: .zero,
                                         modifierFlags: NSEvent.ModifierFlags(rawValue: UInt(state << 8)),
                                         timestamp: 0, windowNumber: 0, context: nil, subtype: 8,
                                         data1: (kind << 16) | (state << 8), data2: -1)?.cgEvent else { return }
        e.setIntegerValueField(.eventSourceUserData, value: injectedMark)
        e.post(tap: .cghidEventTap)
    }

    /// 화면 잠금 (⌃⌘Q)
    func lockScreen() {
        releaseAll()
        post(12, true, flags: 0x140000)
        post(12, false, flags: 0x140000)
    }

    /// keys: PC 의 [Ctrl, Alt, Win] 이 될 맥 수정 키 (pcModifierChoices 의 id)
    func configure(_ keys: [String]) {
        releaseAll()   // 눌린 채로 바뀌면 떼는 신호가 다른 키로 가서 눌린 채 남는다
        let scans: [(left: Int, right: Int)] = [(0x1D, 0x11D), (0x38, 0x138), (0x15B, 0x15C)]
        modifierOverride = [:]
        for (i, id) in keys.enumerated() where i < scans.count {
            guard let c = pcModifierChoices.first(where: { $0.id == id }) else { continue }
            modifierOverride[scans[i].left] = c.left
            modifierOverride[scans[i].right] = c.right
        }
    }

    // Windows 스캔코드(확장 키는 +0x100) -> 맥 키코드
    private let map: [Int: CGKeyCode] = [
        0x1E: 0, 0x1F: 1, 0x20: 2, 0x21: 3, 0x23: 4, 0x22: 5, 0x2C: 6, 0x2D: 7, 0x2E: 8, 0x2F: 9, 0x30: 11,
        0x10: 12, 0x11: 13, 0x12: 14, 0x13: 15, 0x15: 16, 0x14: 17,
        0x02: 18, 0x03: 19, 0x04: 20, 0x05: 21, 0x07: 22, 0x06: 23, 0x0D: 24, 0x0A: 25, 0x08: 26, 0x0C: 27,
        0x09: 28, 0x0B: 29, 0x1B: 30, 0x18: 31, 0x16: 32, 0x1A: 33, 0x17: 34, 0x19: 35, 0x1C: 36, 0x26: 37,
        0x24: 38, 0x28: 39, 0x25: 40, 0x27: 41, 0x2B: 42, 0x33: 43, 0x35: 44, 0x31: 45, 0x32: 46, 0x34: 47,
        0x0F: 48, 0x39: 49, 0x29: 50, 0x0E: 51, 0x01: 53,
        // 수정 키
        0x1D: 55, 0x11D: 54, 0x38: 58, 0x138: 61, 0x2A: 56, 0x36: 60, 0x15B: 59, 0x15C: 62, 0x3A: 57,
        // 기능 키
        0x3B: 122, 0x3C: 120, 0x3D: 99, 0x3E: 118, 0x3F: 96, 0x40: 97, 0x41: 98, 0x42: 100, 0x43: 101,
        0x44: 109, 0x57: 103, 0x58: 111,
        // 방향·편집 키
        0x148: 126, 0x150: 125, 0x14B: 123, 0x14D: 124, 0x147: 115, 0x14F: 119, 0x149: 116, 0x151: 121,
        0x153: 117, 0x152: 114,
        // 숫자 키패드
        0x11C: 76, 0x52: 82, 0x4F: 83, 0x50: 84, 0x51: 85, 0x4B: 86, 0x4C: 87, 0x4D: 88, 0x47: 89, 0x48: 91,
        0x49: 92, 0x53: 65, 0x37: 67, 0x4E: 69, 0x4A: 78, 0x135: 75,
    ]
    private let modifierMask: [CGKeyCode: UInt64] = [
        55: 0x100000, 54: 0x100000, 56: 0x20000, 60: 0x20000, 58: 0x80000, 61: 0x80000, 59: 0x40000, 62: 0x40000,
    ]

    private func post(_ key: CGKeyCode, _ isDown: Bool, flags f: UInt64, modifier: Bool = false) {
        guard let e = CGEvent(keyboardEventSource: source, virtualKey: key, keyDown: isDown) else { return }
        if modifier { e.type = .flagsChanged }
        e.flags = CGEventFlags(rawValue: f)
        e.setIntegerValueField(.eventSourceUserData, value: injectedMark)
        e.post(tap: .cghidEventTap)
    }

    /// code: 스캔코드 | 0x100(확장 키), 또는 0x1000 | Windows 가상키
    func key(code: Int, down isDown: Bool) {
        if let kind = mediaMap[code & 0x1000 != 0 ? code & 0x10FF : code & 0x1FF] {
            postMedia(kind, isDown)
            return
        }
        if code & 0x1000 != 0 {
            // 한/영 키: 입력 소스 전환 (macOS 기본 단축키 ⌃Space)
            if code & 0xFF == 0x15 && isDown {
                post(49, true, flags: 0x40000)
                post(49, false, flags: 0x40000)
            }
            if code & 0xFF == 0x2C { printScreen(isDown) }
            return
        }
        if code & 0x1FF == 0x137 { printScreen(isDown); return }   // 스캔코드로 온 PrtSc
        guard let k = modifierOverride[code & 0x1FF] ?? map[code & 0x1FF] else { return }
        if isDown { down.insert(k) } else if down.remove(k) == nil { return }
        if k == 57 {   // Caps Lock
            post(k, isDown, flags: flags, modifier: true)
        } else if let mask = modifierMask[k] {
            if isDown {
                flags |= mask
            } else if !down.contains(where: { modifierMask[$0] == mask }) {
                flags &= ~mask
            }
            post(k, isDown, flags: flags, modifier: true)
        } else {
            post(k, isDown, flags: flags)
        }
    }

    /// PrtSc: 맥의 화면 캡처 단축키로 바꾼다. PrtSc -> ⌘⇧3(전체 화면), Shift+PrtSc -> ⌘⇧4(영역 선택)
    private func printScreen(_ isDown: Bool) {
        guard isDown else { printScreenDown = false; return }
        if printScreenDown { return }   // 키 반복
        printScreenDown = true
        let key: CGKeyCode = flags & 0x20000 != 0 ? 21 : 20
        // Shift+PrtSc: PC 에서 Shift 를 아직 누르고 있어도 맥북에서는 뗀 것으로 해 둔다.
        // 영역을 끄는 동안 Shift 가 눌려 있으면 macOS 가 한 방향으로만 늘리기 때문이다.
        for k in Array(down) where modifierMask[k] == 0x20000 {
            down.remove(k)
            flags &= ~0x20000
            post(k, false, flags: flags, modifier: true)
        }
        post(key, true, flags: 0x120000)
        post(key, false, flags: 0x120000)
    }

    func releaseAll() {
        printScreenDown = false
        for k in Array(down) where modifierMask[k] == nil && k != 57 { down.remove(k); post(k, false, flags: flags) }
        for k in Array(down) {
            down.remove(k)
            if let mask = modifierMask[k], !down.contains(where: { modifierMask[$0] == mask }) { flags &= ~mask }
            post(k, false, flags: flags, modifier: true)
        }
        flags = 0
    }
}

// MARK: - 클립보드·파일 주고받기

/// 데이터를 Msg.blob 조각으로 잘라 준다 (Link.sendStream 의 next 로 쓴다. 연결 스레드에서 호출된다)
final class BlobSource {
    let kind: UInt8
    let total: Int
    let name: String?
    private var header: [UInt8]?
    private let read: (Int) -> [UInt8]?   // 다음 n 바이트. 못 읽으면 nil
    private var remaining: Int
    private var finished = false
    private var sinceReport = 0
    /// 보낸 바이트 수 (메인 스레드에서 가끔 호출된다)
    var onProgress: ((Int) -> Void)?

    init(kind: UInt8, total: Int, name: String?, read: @escaping (Int) -> [UInt8]?) {
        self.kind = kind
        self.total = total
        self.name = name
        self.read = read
        remaining = total
        var h: [UInt8] = [UInt8(total >> 24 & 0xff), UInt8(total >> 16 & 0xff), UInt8(total >> 8 & 0xff), UInt8(total & 0xff)]
        if let name = name {
            let n = Array(name.utf8)
            h += be16(n.count) + n
        }
        header = h
    }

    convenience init(kind: UInt8, bytes: [UInt8]) {
        var offset = 0
        self.init(kind: kind, total: bytes.count, name: nil) { n in
            let part = Array(bytes[offset..<(offset + n)])
            offset += n
            return part
        }
    }

    func next() -> [UInt8]? {
        if finished { return nil }
        if let h = header {
            header = nil
            if remaining == 0 { finished = true }
            return [kind, Blob.first | (remaining == 0 ? Blob.last : 0)] + h
        }
        let n = min(Blob.chunk, remaining)
        guard let part = read(n), part.count == n else {
            finished = true
            return [kind, Blob.cancel]   // 읽다가 실패: 받는 쪽이 지금까지 받은 것을 버리게 한다
        }
        remaining -= n
        sinceReport += n
        if sinceReport >= 256 * 1024 || remaining == 0 {
            sinceReport = 0
            let sent = total - remaining
            if let report = onProgress { DispatchQueue.main.async { report(sent) } }
        }
        if remaining == 0 { finished = true }
        return [kind, remaining == 0 ? Blob.last : 0] + part
    }
}

/// 받은 Msg.blob 조각을 모아 클립보드 내용이나 파일로 만든다 (메인 스레드)
final class BlobReceiver {
    private final class Incoming {
        var total = 0
        var got = 0
        var data: [UInt8] = []
        var handle: FileHandle?
        var temp: URL?
        var name = ""
    }
    private var incoming: [UInt8: Incoming] = [:]
    var acceptClipboard: () -> Bool = { true }
    var acceptFiles: () -> Bool = { true }
    var onClipboard: ((UInt8, [UInt8]) -> Void)?
    var onFileProgress: ((String, Int, Int) -> Void)?   // 이름, 받은 바이트, 전체
    var onFile: ((URL?) -> Void)?                        // 다 받았다 (nil 이면 실패)

    private var downloads: URL {
        return FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first
            ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Downloads")
    }

    /// 상대가 보낸 이름에서 폴더 경로를 떼고, 파일 이름으로 쓸 수 없는 글자를 바꾼다
    static func safeName(_ raw: String) -> String {
        var name = (raw.replacingOccurrences(of: "\\", with: "/") as NSString).lastPathComponent
        name = String(name.unicodeScalars.map { $0.value < 32 || $0 == ":" || $0 == "/" ? "_" : Character($0) })
        while name.hasPrefix(".") { name.removeFirst() }
        if name.count > 200 { name = String(name.prefix(200)) }
        return name.isEmpty ? "받은 파일" : name
    }

    private func discard(_ kind: UInt8) {
        guard let inc = incoming.removeValue(forKey: kind) else { return }
        try? inc.handle?.close()
        if let t = inc.temp {
            try? FileManager.default.removeItem(at: t)
            onFile?(nil)
        }
    }

    func reset() {
        for kind in Array(incoming.keys) { discard(kind) }
    }

    func handle(_ d: [UInt8]) {
        guard d.count >= 2 else { return }
        let kind = d[0]
        let flags = d[1]
        let body = d[2...]
        if flags & Blob.cancel != 0 { discard(kind); return }

        if flags & Blob.first != 0 {
            discard(kind)
            guard body.count >= 4 else { return }
            let b = Array(body)
            let inc = Incoming()
            inc.total = (Int(b[0]) << 24) | (Int(b[1]) << 16) | (Int(b[2]) << 8) | Int(b[3])
            switch kind {
            case Blob.text:
                guard acceptClipboard(), inc.total <= Blob.maxText else { return }
            case Blob.image:
                guard acceptClipboard(), inc.total <= Blob.maxImage else { return }
            case Blob.file:
                guard acceptFiles(), b.count >= 6 else { return }
                let n = (Int(b[4]) << 8) | Int(b[5])
                guard b.count >= 6 + n else { return }
                inc.name = BlobReceiver.safeName(String(decoding: b[6..<(6 + n)], as: UTF8.self))
                let temp = downloads.appendingPathComponent(".keyhop-" + UUID().uuidString + ".part")
                guard FileManager.default.createFile(atPath: temp.path, contents: nil),
                      let h = try? FileHandle(forWritingTo: temp) else {
                    logLine("받을 파일을 만들 수 없음 (다운로드 폴더 권한을 확인하세요)")
                    onFile?(nil)
                    return
                }
                inc.temp = temp
                inc.handle = h
            default:
                return
            }
            incoming[kind] = inc
        } else {
            guard let inc = incoming[kind] else { return }
            guard inc.got + body.count <= inc.total else { discard(kind); return }
            if let h = inc.handle {
                do { try h.write(contentsOf: Data(body)) } catch { discard(kind); return }
                let before = inc.got
                inc.got += body.count
                if before >> 18 != inc.got >> 18 { onFileProgress?(inc.name, inc.got, inc.total) }
            } else {
                inc.data.append(contentsOf: body)
                inc.got += body.count
            }
        }

        guard flags & Blob.last != 0, let inc = incoming[kind] else { return }
        guard inc.got == inc.total else { discard(kind); return }
        incoming[kind] = nil
        guard let temp = inc.temp else {
            onClipboard?(kind, inc.data)
            return
        }
        try? inc.handle?.close()
        // 같은 이름이 있으면 "이름 (2).확장자" 처럼 번호를 붙인다
        let ext = (inc.name as NSString).pathExtension
        let stem = (inc.name as NSString).deletingPathExtension
        var dest = downloads.appendingPathComponent(inc.name)
        var n = 2
        while FileManager.default.fileExists(atPath: dest.path) {
            dest = downloads.appendingPathComponent(ext.isEmpty ? "\(stem) (\(n))" : "\(stem) (\(n)).\(ext)")
            n += 1
        }
        do {
            try FileManager.default.moveItem(at: temp, to: dest)
            onFile?(dest)
        } catch {
            try? FileManager.default.removeItem(at: temp)
            onFile?(nil)
        }
    }
}

/// 이 맥의 클립보드를 읽고 쓴다. 마지막으로 주고받은 뒤에 바뀌었을 때만 보낸다.
final class ClipboardSync {
    private var lastChange = NSPasteboard.general.changeCount   // 앱을 켜기 전부터 있던 내용은 보내지 않는다
    // 암호 관리 프로그램 등이 '기록하지 말라'고 표시해 둔 내용
    private let privateTypes: Set<String> = [
        "org.nspasteboard.ConcealedType", "org.nspasteboard.TransientType", "org.nspasteboard.AutoGeneratedType",
    ]

    /// 보낼 내용 (종류, 데이터). 바뀐 것이 없거나 보낼 수 없는 내용이면 nil.
    func changed() -> (UInt8, [UInt8])? {
        let pb = NSPasteboard.general
        guard pb.changeCount != lastChange else { return nil }
        lastChange = pb.changeCount
        if (pb.types ?? []).contains(where: { privateTypes.contains($0.rawValue) }) { return nil }
        if let s = pb.string(forType: .string), !s.isEmpty {
            let bytes = Array(s.utf8)
            return bytes.count <= Blob.maxText ? (Blob.text, bytes) : nil
        }
        var png = pb.data(forType: .png)
        if png == nil, let tiff = pb.data(forType: .tiff), let rep = NSBitmapImageRep(data: tiff) {
            png = rep.representation(using: .png, properties: [:])
        }
        if let png = png, !png.isEmpty, png.count <= Blob.maxImage { return (Blob.image, [UInt8](png)) }
        return nil
    }

    func apply(kind: UInt8, data: [UInt8]) {
        let pb = NSPasteboard.general
        if kind == Blob.text {
            guard let s = String(bytes: data, encoding: .utf8) else { return }
            pb.clearContents()
            pb.setString(s, forType: .string)
        } else {
            let png = Data(data)
            guard let rep = NSBitmapImageRep(data: png) else { return }
            pb.clearContents()
            pb.declareTypes([.png, .tiff], owner: nil)
            pb.setData(png, forType: .png)
            if let tiff = rep.tiffRepresentation { pb.setData(tiff, forType: .tiff) }
        }
        lastChange = pb.changeCount
    }
}

// MARK: - 설정 창

// 이 맥이 원격으로 조작되고 있는 동안(PC 마우스 → 맥북), 모니터마다 오른쪽 아래에서 캐릭터가 둥실거린다.
// 클릭이 통과하고, 전체 화면 앱 위에도 보인다.
final class Badge {
    private var panels: [NSPanel] = []
    private var shown: String? = nil
    private lazy var headImage: NSImage = {
        if let url = Bundle.main.url(forResource: "head-blank", withExtension: "png"),
           let img = NSImage(contentsOf: url) { return img }
        return NSApp.applicationIconImage
    }()

    func update(_ on: Bool) {
        let key: String? = on ? NSScreen.screens.map { NSStringFromRect($0.visibleFrame) }.joined() : nil
        if key == shown { return }
        shown = key
        for p in panels { p.orderOut(nil) }
        panels.removeAll()
        guard on else { return }

        let size: CGFloat = 84
        let orange = NSColor(calibratedRed: 0.97, green: 0.55, blue: 0.12, alpha: 1).cgColor
        for screen in NSScreen.screens {
            let vf = screen.visibleFrame
            let frame = NSRect(x: vf.maxX - size - 8, y: vf.minY + 8, width: size, height: size)
            let panel = NSPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                                backing: .buffered, defer: false)
            panel.isOpaque = false
            panel.backgroundColor = .clear
            panel.hasShadow = false
            panel.level = .screenSaver
            panel.ignoresMouseEvents = true
            panel.hidesOnDeactivate = false
            panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
            panel.alphaValue = 0.94

            let host = NSView(frame: NSRect(x: 0, y: 0, width: size, height: size))
            host.wantsLayer = true
            let body = CALayer()
            body.frame = host.bounds

            let hw: CGFloat = 56
            let hh = hw * headImage.size.height / max(headImage.size.width, 1)
            let head = CALayer()
            head.frame = CGRect(x: (size - hw) / 2 - 5, y: 10, width: hw, height: hh)
            head.contents = headImage
            head.contentsGravity = .resizeAspect
            body.addSublayer(head)

            // 눈 (12초 주기): 평소엔 동그란 눈, 가끔 깜빡임, 웃는 눈(^ ^), 윙크(오른쪽 눈), 놀란 눈
            let eyeColor = NSColor(calibratedRed: 1.0, green: 0.73, blue: 0.23, alpha: 1).cgColor
            let rx = hw * 0.061, ry = hw * 0.087
            let period = 12.0
            // (시각, 값) 목록으로 반복 애니메이션을 만든다
            func keyframes(_ keyPath: String, _ points: [(Double, Double)]) -> CAKeyframeAnimation {
                let a = CAKeyframeAnimation(keyPath: keyPath)
                a.values = points.map { $0.1 }
                a.keyTimes = points.map { NSNumber(value: $0.0 / period) }
                a.duration = period
                a.repeatCount = .infinity
                return a
            }
            let eyeXs: [CGFloat] = [0.333, 0.644]
            for (n, fx) in eyeXs.enumerated() {
                let center = CGPoint(x: head.frame.minX + hw * fx, y: head.frame.maxY - hh * 0.47)
                // 웃는 눈으로 바뀌는 구간: 둘 다 4.2~5.6초, 오른쪽 눈은 윙크로 7.6~8.4초에도
                var arcShown: [(Double, Double)] = [(0, 0), (4.15, 0), (4.2, 1), (5.6, 1), (5.65, 0)]
                if n == 1 { arcShown += [(7.55, 0), (7.6, 1), (8.4, 1), (8.45, 0)] }
                arcShown.append((period, 0))

                // 동그란 눈
                let eye = CAShapeLayer()
                eye.frame = CGRect(x: center.x - rx, y: center.y - ry, width: rx * 2, height: ry * 2)
                eye.path = CGPath(ellipseIn: eye.bounds, transform: nil)
                eye.fillColor = eyeColor
                eye.shadowColor = eyeColor
                eye.shadowOpacity = 0.8
                eye.shadowRadius = 2
                eye.shadowOffset = .zero
                // 세로 크기: 깜빡임(2.6, 6.4, 11.3초)과 놀란 눈(9.6~10.65초)
                eye.add(keyframes("transform.scale.y", [
                    (0, 1), (2.6, 1), (2.7, 0.12), (2.8, 1), (6.4, 1), (6.5, 0.12), (6.6, 1),
                    (9.55, 1), (9.65, 1.15), (10.6, 1.15), (10.7, 1), (11.3, 1), (11.4, 0.12), (11.5, 1), (period, 1),
                ]), forKey: "scaleY")
                // 가로 크기: 놀란 눈
                eye.add(keyframes("transform.scale.x", [
                    (0, 1), (9.55, 1), (9.65, 1.4), (10.6, 1.4), (10.7, 1), (period, 1),
                ]), forKey: "scaleX")
                eye.add(keyframes("opacity", arcShown.map { ($0.0, 1 - $0.1) }), forKey: "hide")
                body.addSublayer(eye)

                // 웃는 눈 / 윙크
                let smile = CAShapeLayer()
                let sp = CGMutablePath()
                sp.addArc(center: CGPoint(x: center.x, y: center.y - ry * 0.35), radius: rx * 1.15,
                          startAngle: CGFloat.pi * 0.12, endAngle: CGFloat.pi * 0.88, clockwise: false)
                smile.path = sp
                smile.strokeColor = eyeColor
                smile.fillColor = nil
                smile.lineWidth = hw * 0.045
                smile.lineCap = .round
                smile.opacity = 0
                smile.add(keyframes("opacity", arcShown), forKey: "show")
                body.addSublayer(smile)
            }

            // 머리 위 무선 표시: 점은 항상, 호는 차례로 켜졌다 꺼진다
            let c = CGPoint(x: size / 2 + hw * 0.26, y: 10 + hh + 6)
            let dot = CAShapeLayer()
            dot.path = CGPath(ellipseIn: CGRect(x: c.x - 2.3, y: c.y - 2.3, width: 4.6, height: 4.6), transform: nil)
            dot.fillColor = orange
            body.addSublayer(dot)
            let radii: [CGFloat] = [6, 11, 16]
            for (i, r) in radii.enumerated() {
                let arc = CAShapeLayer()
                let path = CGMutablePath()
                path.addArc(center: c, radius: r, startAngle: CGFloat.pi * 0.27, endAngle: CGFloat.pi * 0.73, clockwise: false)
                arc.path = path
                arc.strokeColor = orange
                arc.fillColor = nil
                arc.lineWidth = 2.6
                arc.lineCap = .round
                arc.opacity = 0
                let start = 0.15 + 0.2 * Double(i)
                let pulse = CAKeyframeAnimation(keyPath: "opacity")
                pulse.values = [0, 0, 1, 1, 0]
                pulse.keyTimes = [0, NSNumber(value: start), NSNumber(value: start + 0.08), 0.85, 1]
                pulse.duration = 1.8
                pulse.repeatCount = .infinity
                arc.add(pulse, forKey: "pulse")
                body.addSublayer(arc)
            }

            let bob = CABasicAnimation(keyPath: "transform.translation.y")
            bob.fromValue = -3
            bob.toValue = 3
            bob.duration = 1.2
            bob.autoreverses = true
            bob.repeatCount = .infinity
            bob.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
            body.add(bob, forKey: "bob")
            let tilt = CABasicAnimation(keyPath: "transform.rotation.z")
            tilt.fromValue = -0.07
            tilt.toValue = 0.07
            tilt.duration = 1.8
            tilt.autoreverses = true
            tilt.repeatCount = .infinity
            tilt.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
            body.add(tilt, forKey: "tilt")

            host.layer?.addSublayer(body)
            panel.contentView = host
            panel.setFrame(frame, display: true)
            panel.orderFrontRegardless()
            panels.append(panel)
        }
    }
}

// GitHub 릴리스에서 새 버전을 확인하고, 사용자가 누르면 dmg 를 받아 앱을 교체한다.
final class Updater {
    static let current = (Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String) ?? "0.0.0"
    static let releasePage = URL(string: "https://github.com/chaeyoojun/keyhop/releases/latest")!
    private let api = URL(string: "https://api.github.com/repos/chaeyoojun/keyhop/releases/latest")!
    private let downloadPrefix = "https://github.com/chaeyoojun/keyhop/releases/download/"

    private(set) var latest: String? = nil     // 새 버전이 있으면 그 버전
    private var dmgURL: URL? = nil
    private var digest: String? = nil
    private var timer: Timer?

    // 개발용 빌드(0.0.0)는 업데이트를 확인하지 않는다
    var enabled: Bool { return Updater.current != "0.0.0" }

    func startChecking(_ onDone: @escaping () -> Void) {
        guard enabled else { return }
        DispatchQueue.main.asyncAfter(deadline: .now() + 20) { self.check { _ in onDone() } }
        timer = Timer.scheduledTimer(withTimeInterval: 6 * 3600, repeats: true) { _ in self.check { _ in onDone() } }
    }

    // 완료되면 메인 스레드에서 호출한다. 실패하면 오류 문구를 넘긴다.
    func check(_ done: @escaping (String?) -> Void) {
        var req = URLRequest(url: api, timeoutInterval: 15)
        req.setValue("KeyHop-Updater", forHTTPHeaderField: "User-Agent")
        req.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        URLSession.shared.dataTask(with: req) { data, _, error in
            var failure: String? = error?.localizedDescription
            var found: (String, URL, String?)? = nil
            if let data = data, let o = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
               let tagName = o["tag_name"] as? String {
                let tag = tagName.hasPrefix("v") ? String(tagName.dropFirst()) : tagName
                if tag.compare(Updater.current, options: .numeric) == .orderedDescending,
                   let assets = o["assets"] as? [[String: Any]] {
                    for a in assets where (a["name"] as? String) == "KeyHop.dmg" {
                        // 이 저장소의 릴리스 파일이 아니면 받지 않는다
                        if let s = a["browser_download_url"] as? String, s.hasPrefix(self.downloadPrefix), let u = URL(string: s) {
                            found = (tag, u, a["digest"] as? String)
                        }
                    }
                }
            } else if failure == nil {
                failure = "응답을 읽지 못했습니다"
            }
            DispatchQueue.main.async {
                if failure == nil {
                    self.latest = found?.0
                    self.dmgURL = found?.1
                    self.digest = found?.2
                }
                done(failure)
            }
        }.resume()
    }

    // 앱을 바꿔 넣을 수 있는 위치에서 실행 중인지 (dmg 안이나 격리 위치에서 실행 중이면 불가)
    var canReplaceApp: Bool {
        let path = Bundle.main.bundlePath
        if path.hasPrefix("/Volumes/") || path.contains("/AppTranslocation/") { return false }
        return FileManager.default.isWritableFile(atPath: (path as NSString).deletingLastPathComponent)
    }

    // dmg 를 받아(가능하면 SHA-256 확인) 교체 스크립트를 띄운다. 성공하면 호출한 쪽이 앱을 종료해야 한다.
    func downloadAndInstall(_ done: @escaping (String?) -> Void) {
        guard let url = dmgURL else { done("받을 파일이 없습니다"); return }
        URLSession.shared.downloadTask(with: url) { tmp, _, error in
            var failure: String? = error?.localizedDescription
            let dmg = FileManager.default.temporaryDirectory.appendingPathComponent("KeyHop-update.dmg")
            if failure == nil, let tmp = tmp {
                try? FileManager.default.removeItem(at: dmg)
                do { try FileManager.default.moveItem(at: tmp, to: dmg) } catch { failure = error.localizedDescription }
            } else if failure == nil {
                failure = "내려받지 못했습니다"
            }
            if failure == nil, let expected = self.digest, expected.hasPrefix("sha256:"),
               let data = try? Data(contentsOf: dmg) {
                let actual = SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
                if actual != expected.dropFirst(7).lowercased() {
                    try? FileManager.default.removeItem(at: dmg)
                    failure = "내려받은 파일이 릴리스의 파일과 다릅니다"
                }
            }
            if failure == nil {
                // 이 앱이 종료되기를 기다렸다가 새 앱으로 바꾸고 다시 실행한다. 실패하면 원래 앱을 되살린다.
                let script = """
                DMG="$1"; APP="$2"; PID="$3"
                MNT=$(mktemp -d /tmp/keyhop-update.XXXXXX)
                while kill -0 "$PID" 2>/dev/null; do sleep 0.2; done
                if hdiutil attach "$DMG" -nobrowse -readonly -mountpoint "$MNT" >/dev/null 2>&1 && [ -d "$MNT/KeyHop.app" ]; then
                  rm -rf "$APP.old"
                  mv "$APP" "$APP.old"
                  if ditto "$MNT/KeyHop.app" "$APP"; then rm -rf "$APP.old"; else rm -rf "$APP"; mv "$APP.old" "$APP"; fi
                fi
                hdiutil detach "$MNT" >/dev/null 2>&1
                rmdir "$MNT" 2>/dev/null
                rm -f "$DMG"
                open "$APP"
                """
                let p = Process()
                p.executableURL = URL(fileURLWithPath: "/bin/sh")
                p.arguments = ["-c", script, "keyhop-update", dmg.path, Bundle.main.bundlePath,
                               String(ProcessInfo.processInfo.processIdentifier)]
                do { try p.run() } catch { failure = error.localizedDescription }
            }
            DispatchQueue.main.async { done(failure) }
        }.resume()
    }
}

final class SettingsWindow: NSObject {
    private let window: NSWindow
    private let statusLabel = NSTextField(labelWithString: "")
    private var pcLabels: [NSTextField] = []    // 저장된 PC (최대 3대)
    private var pcRemoveButtons: [NSButton] = []
    private let pairResult = NSTextField(labelWithString: "")
    private var hotkeyLabels: [NSTextField] = []
    private var changeButtons: [NSButton] = []
    private let linkCheck = NSButton(checkboxWithTitle: "키보드를 전환할 때 트랙패드도 함께 전환", target: nil, action: nil)
    private let loginCheck = NSButton(checkboxWithTitle: "로그인할 때 자동으로 실행", target: nil, action: nil)
    private let speedPopup = NSPopUpButton(frame: .zero, pullsDown: false)
    private let speeds: [Double] = [0.5, 0.75, 1.0, 1.5, 2.0, 3.0]
    private let presetPopup = NSPopUpButton(frame: .zero, pullsDown: false)
    private var modifierPopups: [NSPopUpButton] = []   // PC 의 Ctrl, Alt, Win 순서
    private let width: CGFloat = 500
    private let height: CGFloat = 658

    override init() {
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 500, height: 658),
                          styleMask: [.titled, .closable], backing: .buffered, defer: false)
        super.init()
        window.title = "KeyHop 설정"
        window.isReleasedWhenClosed = false
        window.center()
        build()
    }

    /// 위에서부터의 거리로 위치를 잡는다 (AppKit 좌표는 아래가 원점).
    private func place(_ v: NSView, x: CGFloat, top: CGFloat, w: CGFloat, h: CGFloat) {
        v.frame = NSRect(x: x, y: height - top - h, width: w, height: h)
        window.contentView?.addSubview(v)
    }

    private func header(_ text: String, top: CGFloat) {
        let l = NSTextField(labelWithString: text)
        l.font = NSFont.boldSystemFont(ofSize: 13)
        place(l, x: 20, top: top, w: width - 40, h: 18)
    }

    private func note(_ text: String, top: CGFloat, h: CGFloat) {
        let l = NSTextField(wrappingLabelWithString: text)
        l.font = NSFont.systemFont(ofSize: 11)
        l.textColor = .secondaryLabelColor
        place(l, x: 20, top: top, w: width - 40, h: h)
    }

    private func build() {
        statusLabel.font = NSFont.boldSystemFont(ofSize: 13)
        place(statusLabel, x: 20, top: 18, w: width - 40, h: 18)

        header("PC 연결 (최대 \(Settings.maxPCs)대)", top: 52)
        for i in 0..<Settings.maxPCs {
            let top = 76 + CGFloat(i) * 22
            let label = NSTextField(labelWithString: "")
            label.lineBreakMode = .byTruncatingTail
            place(label, x: 20, top: top, w: width - 120, h: 18)
            pcLabels.append(label)
            let remove = NSButton(title: "지우기", target: self, action: #selector(removePC(_:)))
            remove.tag = i
            remove.controlSize = .small
            remove.bezelStyle = .rounded
            place(remove, x: width - 92, top: top - 2, w: 72, h: 22)
            pcRemoveButtons.append(remove)
        }
        let paste = NSButton(title: "클립보드에서 연결 코드 붙여넣기", target: self, action: #selector(pasteCode))
        place(paste, x: 16, top: 148, w: 250, h: 30)
        place(pairResult, x: 274, top: 154, w: width - 294, h: 18)
        note("PC 트레이 아이콘 → 설정 → '연결 코드 복사'로 복사한 코드를 이 맥북으로 가져와 복사한 뒤 누르세요.",
             top: 182, h: 30)

        header("전환 단축키", top: 224)
        for action in Action.allCases {
            let top = 250 + CGFloat(action.rawValue) * 32
            let name = NSTextField(labelWithString: action.title)
            place(name, x: 20, top: top + 5, w: 150, h: 18)
            let hk = NSTextField(labelWithString: "")
            place(hk, x: 176, top: top + 5, w: 150, h: 18)
            hotkeyLabels.append(hk)
            let change = NSButton(title: "변경", target: self, action: #selector(changeHotkey(_:)))
            change.tag = action.rawValue
            place(change, x: 330, top: top, w: 72, h: 28)
            changeButtons.append(change)
            let clear = NSButton(title: "지우기", target: self, action: #selector(clearHotkey(_:)))
            clear.tag = action.rawValue
            place(clear, x: 404, top: top, w: 76, h: 28)
        }
        note("'변경'을 누른 뒤 원하는 조합(예: ⌃⌥⌘M)을 누르거나, 수정 키 하나를 빠르게 두 번 누르세요. Esc 로 취소합니다.",
             top: 350, h: 30)

        header("PC 키보드로 맥북을 쓸 때의 Ctrl · Alt · Win", top: 392)
        for p in pcModifierPresets { presetPopup.addItem(withTitle: p.title) }
        presetPopup.addItem(withTitle: "직접 지정")
        presetPopup.target = self
        presetPopup.action = #selector(changePreset)
        place(presetPopup, x: 17, top: 416, w: width - 34, h: 26)
        for (i, name) in ["Ctrl", "Alt", "Win"].enumerated() {
            let x = 20 + CGFloat(i) * 156
            let label = NSTextField(labelWithString: name + " →")
            place(label, x: x, top: 455, w: 44, h: 18)
            let popup = NSPopUpButton(frame: .zero, pullsDown: false)
            for c in pcModifierChoices { popup.addItem(withTitle: c.title) }
            popup.tag = i
            popup.target = self
            popup.action = #selector(changeModifier(_:))
            place(popup, x: x + 42, top: 450, w: 108, h: 26)
            modifierPopups.append(popup)
        }
        note("PC 의 마우스와 키보드로 맥북을 조작할 때만 해당됩니다. 맥북의 ⌘(복사·붙여넣기 등에 쓰는 키)을 PC 키보드의 어느 키로 누를지 고르는 설정입니다.",
             top: 484, h: 30)

        linkCheck.target = self
        linkCheck.action = #selector(toggleLink)
        place(linkCheck, x: 18, top: 532, w: width - 40, h: 20)

        let speedLabel = NSTextField(labelWithString: "트랙패드 → PC 속도")
        place(speedLabel, x: 20, top: 565, w: 140, h: 18)
        for s in speeds { speedPopup.addItem(withTitle: s == 1.0 ? "1× (기본)" : "\(s)×") }
        speedPopup.target = self
        speedPopup.action = #selector(changeSpeed)
        place(speedPopup, x: 164, top: 560, w: 120, h: 26)

        loginCheck.target = self
        loginCheck.action = #selector(toggleLogin)
        place(loginCheck, x: 18, top: 596, w: width - 40, h: 20)

        note("트랙패드를 PC 로 보내는 동안에는 맥북 화면을 클릭할 수 없습니다. 단축키로 되돌리세요.", top: 624, h: 18)
    }

    func show() {
        refresh()
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
    }

    func refresh() {
        let s = controller.settings
        statusLabel.stringValue = controller.statusText
        for i in 0..<Settings.maxPCs {
            if i < s.pcs.count {
                let pc = s.pcs[i]
                let on = controller.connected && controller.connectedPC == pc.name
                pcLabels[i].stringValue = (on ? "● " : "○ ") + pc.name + "  (" + pc.hosts.joined(separator: ", ") + ")"
                pcLabels[i].textColor = .labelColor
            } else {
                pcLabels[i].stringValue = i == 0 ? "아직 PC 와 연결하지 않았습니다." : ""
                pcLabels[i].textColor = .secondaryLabelColor
            }
            pcRemoveButtons[i].isHidden = i >= s.pcs.count
        }
        for action in Action.allCases {
            let recording = controller.recording == action
            hotkeyLabels[action.rawValue].stringValue = recording ? "입력 대기 중…" : s.hotkeys[action.rawValue].text
            changeButtons[action.rawValue].title = recording ? "취소" : "변경"
        }
        linkCheck.state = s.linkPointer ? .on : .off
        if let i = speeds.firstIndex(of: s.pointerSpeed) { speedPopup.selectItem(at: i) }
        // 고른 조합이 미리 정해 둔 것과 같으면 그 이름을, 아니면 '직접 지정'을 보여 준다
        presetPopup.selectItem(at: pcModifierPresets.firstIndex { $0.keys == s.pcModifiers } ?? pcModifierPresets.count)
        for (i, popup) in modifierPopups.enumerated() where i < s.pcModifiers.count {
            if let c = pcModifierChoices.firstIndex(where: { $0.id == s.pcModifiers[i] }) { popup.selectItem(at: c) }
        }
        loginCheck.state = loginItemEnabled() ? .on : .off
        if #available(macOS 13.0, *) { loginCheck.isEnabled = true } else { loginCheck.isEnabled = false }
    }

    @objc private func pasteCode() {
        let text = NSPasteboard.general.string(forType: .string) ?? ""
        switch controller.settings.applyPairingCode(text) {
        case .added:
            pairResult.stringValue = "PC 를 추가했습니다"
            controller.applyConnectionSettings()
        case .updated:
            pairResult.stringValue = "저장된 PC 의 주소를 고쳤습니다"
            controller.applyConnectionSettings()
        case .full:
            pairResult.stringValue = "\(Settings.maxPCs)대가 찼습니다. 하나를 지우세요"
        case .invalid:
            pairResult.stringValue = "연결 코드가 아닙니다"
        }
        refresh()
    }

    @objc private func removePC(_ sender: NSButton) {
        controller.settings.removePC(at: sender.tag)
        pairResult.stringValue = ""
        controller.applyConnectionSettings()
        refresh()
    }

    @objc private func changeHotkey(_ sender: NSButton) {
        guard let action = Action(rawValue: sender.tag) else { return }
        controller.recording = controller.recording == action ? nil : action
        refresh()
    }

    @objc private func clearHotkey(_ sender: NSButton) {
        guard let action = Action(rawValue: sender.tag) else { return }
        controller.recording = nil
        controller.setHotkey(action, Hotkey())
    }

    @objc private func toggleLink() {
        controller.settings.linkPointer = linkCheck.state == .on
        controller.settings.save()
    }

    @objc private func changeSpeed() {
        let i = speedPopup.indexOfSelectedItem
        guard i >= 0, i < speeds.count else { return }
        controller.settings.pointerSpeed = speeds[i]
        controller.settings.save()
    }

    @objc private func changePreset() {
        let i = presetPopup.indexOfSelectedItem
        guard i >= 0, i < pcModifierPresets.count else { return }   // '직접 지정'은 아래 세 칸으로 정한다
        applyModifiers(pcModifierPresets[i].keys)
    }

    @objc private func changeModifier(_ sender: NSPopUpButton) {
        let c = sender.indexOfSelectedItem
        guard sender.tag >= 0, sender.tag < 3, c >= 0, c < pcModifierChoices.count else { return }
        var keys = controller.settings.pcModifiers
        keys[sender.tag] = pcModifierChoices[c].id
        applyModifiers(keys)
    }

    private func applyModifiers(_ keys: [String]) {
        controller.settings.pcModifiers = keys
        controller.settings.save()
        controller.keyInjector.configure(keys)
        refresh()
    }

    @objc private func toggleLogin() {
        setLoginItem(loginCheck.state == .on)
        refresh()
    }
}

func loginItemEnabled() -> Bool {
    if #available(macOS 13.0, *) {
        return SMAppService.mainApp.status == .enabled
    }
    return false
}

func setLoginItem(_ on: Bool) {
    if #available(macOS 13.0, *) {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch {
            logLine("로그인 항목 변경 실패: \(error.localizedDescription)")
        }
    }
}

// MARK: - 앱

final class Controller: NSObject, NSApplicationDelegate, NSWindowDelegate {
    let settings = Settings()
    let link = Link()
    let injector = PointerInjector()
    let keyInjector = KeyInjector()
    var statusItem: NSStatusItem!
    var badgeItem: NSMenuItem!
    var followItem: NSMenuItem!
    var optionItems: [NSMenuItem] = []
    var transferItem: NSMenuItem!     // 파일을 주고받는 동안의 진행 상황
    var receivedItem: NSMenuItem!     // 마지막으로 받은 파일
    let clipboard = ClipboardSync()
    let blobs = BlobReceiver()
    var blobQueue: [BlobSource] = []  // 보내려고 기다리는 클립보드·파일 (한 번에 하나씩 보낸다)
    var blobBusy = false
    var lastReceived: URL?
    var lastRemoteLock: TimeInterval = 0
    var lastActivity: TimeInterval = 0
    var inputSourceBeforeRemote: TISInputSource?   // 키보드가 PC 로 넘어갈 때의 맥북 입력 소스
    var updateItem: NSMenuItem!
    let updater = Updater()
    var updateBusy = false
    var updateNotified = false
    let badge = Badge()
    var stateItem: NSMenuItem!
    var actionItems: [NSMenuItem] = []
    var settingsWindow: SettingsWindow!
    var keyTap: CFMachPort?
    var mouseTap: CFMachPort?

    var connected = false
    var connectedPC = ""     // 연결된 PC 의 이름
    var pcMenu: NSMenu!
    var kbRemote = false {   // 맥북 키보드 -> PC
        didSet { if kbRemote != oldValue { CapsRemap.set(kbRemote) } }
    }
    var ptrRemote = false    // 맥북 트랙패드 -> PC
    var pcMouse = false      // PC 마우스 -> 맥북
    var statusText = ""

    /// 설정 창에서 단축키 입력을 기다리는 중인 기능
    var recording: Action?

    // 키 상태
    var modifiersDown = Set<UInt16>()
    var swallowedKeys = Set<UInt16>()
    var tapCode: UInt16?
    var tapDownAt: TimeInterval = 0
    var lastTapCode: UInt16?
    var lastTapAt: TimeInterval = 0

    // 트랙패드 이동·스크롤의 소수점 누적
    var accX = 0.0
    var accY = 0.0
    var accScrollY = 0.0
    var accScrollX = 0.0

    func applicationWillTerminate(_ notification: Notification) {
        CapsRemap.set(false)
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        CapsRemap.set(false)   // 지난번에 비정상 종료했으면 남아 있을 수 있다
        // 예전 이름(KBShare)의 앱이 떠 있으면 종료시킨다 (둘이 함께 키를 가로채면 오동작한다)
        for id in ["io.github.chaeyoojun.kbshare", "local.kbshare"] {
            for old in NSRunningApplication.runningApplications(withBundleIdentifier: id) { old.terminate() }
        }
        settings.load()
        keyInjector.configure(settings.pcModifiers)

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        let menu = NSMenu()
        stateItem = NSMenuItem(title: "", action: nil, keyEquivalent: "")
        stateItem.isEnabled = false
        menu.addItem(stateItem)
        menu.addItem(NSMenuItem.separator())
        for action in Action.allCases {
            let item = NSMenuItem(title: action.title, action: #selector(menuAction(_:)), keyEquivalent: "")
            item.target = self
            item.tag = action.rawValue
            menu.addItem(item)
            actionItems.append(item)
        }
        menu.addItem(NSMenuItem.separator())
        followItem = NSMenuItem(title: "키보드가 PC 마우스를 따라가기", action: #selector(toggleFollow), keyEquivalent: "")
        followItem.target = self
        menu.addItem(followItem)
        badgeItem = NSMenuItem(title: "원격 조작 중일 때 화면 구석에 캐릭터 표시", action: #selector(toggleBadge), keyEquivalent: "")
        badgeItem.target = self
        menu.addItem(badgeItem)
        pcMenu = NSMenu()
        let pcItem = NSMenuItem(title: "연결할 PC", action: nil, keyEquivalent: "")
        pcItem.submenu = pcMenu
        menu.addItem(pcItem)
        let extras = NSMenu()
        for (i, option) in Option.allCases.enumerated() {
            let item = NSMenuItem(title: option.title, action: #selector(toggleOption(_:)), keyEquivalent: "")
            item.target = self
            item.tag = i
            extras.addItem(item)
            optionItems.append(item)
        }
        let extrasItem = NSMenuItem(title: "추가 기능", action: nil, keyEquivalent: "")
        extrasItem.submenu = extras
        menu.addItem(extrasItem)
        menu.addItem(NSMenuItem.separator())
        let sendItem = NSMenuItem(title: "PC 로 파일 보내기…", action: #selector(chooseFiles), keyEquivalent: "")
        sendItem.target = self
        menu.addItem(sendItem)
        transferItem = NSMenuItem(title: "", action: nil, keyEquivalent: "")
        transferItem.isEnabled = false
        transferItem.isHidden = true
        menu.addItem(transferItem)
        receivedItem = NSMenuItem(title: "", action: #selector(revealReceived), keyEquivalent: "")
        receivedItem.target = self
        receivedItem.isHidden = true
        menu.addItem(receivedItem)
        menu.addItem(NSMenuItem.separator())
        updateItem = NSMenuItem(title: "", action: #selector(updateClicked), keyEquivalent: "")
        updateItem.target = self
        menu.addItem(updateItem)
        showUpdateState()
        updater.startChecking { [weak self] in self?.updateChecked(manual: false) }
        let open = NSMenuItem(title: "설정…", action: #selector(openSettings), keyEquivalent: "")
        open.target = self
        menu.addItem(open)
        let quit = NSMenuItem(title: "종료", action: #selector(quitApp), keyEquivalent: "")
        quit.target = self
        menu.addItem(quit)
        statusItem.menu = menu
        // 메뉴 막대 아이콘에 파일을 끌어다 놓으면 PC 로 보낸다
        if let w = statusItem.button?.window {
            w.registerForDraggedTypes([.fileURL])
            w.delegate = self
        }

        blobs.acceptClipboard = { [weak self] in self?.settings.isOn(.clipboard) ?? false }
        blobs.acceptFiles = { [weak self] in self?.settings.isOn(.receiveFiles) ?? false }
        blobs.onClipboard = { [weak self] kind, data in self?.clipboard.apply(kind: kind, data: data) }
        blobs.onFileProgress = { [weak self] name, got, total in
            self?.showTransfer("받는 중: \(name) (\(total > 0 ? got * 100 / total : 100)%)")
        }
        blobs.onFile = { [weak self] url in self?.fileReceived(url) }
        // 이 맥의 화면이 잠기면 PC 도 잠근다
        DistributedNotificationCenter.default().addObserver(
            forName: NSNotification.Name("com.apple.screenIsLocked"), object: nil, queue: .main
        ) { [weak self] _ in self?.screenLocked() }

        settingsWindow = SettingsWindow()

        link.onState = { [weak self] up, pc in self?.connectionChanged(up, pc) }
        link.onMessage = { [weak self] type, data in self?.received(type, data) }
        injector.onLeave = { [weak self] frac in self?.link.send(Msg.edgeLeave, be16(frac)) }
        link.configure(targets: settings.targets)
        link.start()

        // 손쉬운 사용 권한 요청 (처음 한 번 시스템 안내가 뜬다)
        let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(opts)
        installTaps()
        updateUI()
        if !settings.isPaired { settingsWindow.show() }
    }

    // MARK: 연결

    func applyConnectionSettings() {
        link.configure(targets: settings.targets)
        updateUI()
    }

    /// 메뉴의 '연결할 PC': -1 이면 저장된 PC 를 차례로 찾는다
    @objc func choosePC(_ sender: NSMenuItem) {
        settings.selectedPC = sender.tag
        settings.save()
        applyConnectionSettings()
    }

    func connectionChanged(_ up: Bool, _ pc: String) {
        connected = up
        connectedPC = up ? pc : ""
        logLine(up ? "PC 연결됨: \(pc)" : "PC 연결 끊김: \(pc)")
        if !up {
            blobs.reset()
            blobQueue = []
            blobBusy = false
            showTransfer(nil)
            // 연결이 끊기면 모든 입력을 맥북으로 되돌린다
            let wasActive = kbRemote || ptrRemote || pcMouse
            kbRemote = false
            stopPointerCapture()
            if pcMouse {
                pcMouse = false
                injector.edgeSide = nil
                injector.releaseAll()
                keyInjector.releaseAll()
            }
            if wasActive { NSSound(named: "Basso")?.play() }
        }
        updateUI()
    }

    func received(_ type: UInt8, _ d: [UInt8]) {
        switch type {
        case Msg.pcMouseState:
            guard let first = d.first else { return }
            let on = first != 0
            guard on != pcMouse else { return }
            pcMouse = on
            logLine(on ? "PC 마우스 → 맥북 시작" : "PC 마우스 → 맥북 종료")
            if on {
                if ptrRemote { setPointer(false, sound: false) }
                injector.begin()
            } else {
                injector.edgeSide = nil
                injector.releaseAll()
                keyInjector.releaseAll()
            }
            // 키보드가 마우스를 따라간다: 마우스가 맥북에 오면 키보드도 맥북, PC 로 가면 키보드도 PC
            if !on { sendClipboard() }   // 마우스가 PC 로 돌아간다: 이 맥에서 복사한 것을 넘겨준다
            if settings.kbFollow && connected && keyTap != nil { setKeyboard(!on, sound: false) }
            NSSound(named: on ? "Tink" : "Pop")?.play()
            updateUI()
        case Msg.mouseMove:
            guard pcMouse, d.count >= 4 else { return }
            injector.move(dx: s16(d, 0), dy: s16(d, 2))
        case Msg.mouseButton:
            guard pcMouse, d.count >= 2 else { return }
            injector.button(Int(d[0]), down: d[1] != 0)
        case Msg.scroll:
            guard pcMouse, d.count >= 4 else { return }
            injector.scroll(dy: settings.isOn(.scrollIn) ? -s16(d, 0) : s16(d, 0), dx: s16(d, 2))
        case Msg.blob:
            blobs.handle(d)
        case Msg.lock:
            guard settings.isOn(.lockTogether) else { return }
            logLine("PC 가 잠김 -> 맥북도 잠금")
            lastRemoteLock = ProcessInfo.processInfo.systemUptime
            keyInjector.lockScreen()
        case Msg.rawKey:
            guard pcMouse, d.count >= 3 else { return }
            keyInjector.key(code: (Int(d[0]) << 8) | Int(d[1]), down: d[2] != 0)
        case Msg.releaseAll:
            keyInjector.releaseAll()
        case Msg.edgeEnter:
            guard pcMouse, d.count >= 3 else { return }
            injector.enter(side: Int(d[0]), frac: (Int(d[1]) << 8) | Int(d[2]))
        default:
            break
        }
    }

    // MARK: 전환

    func sendState() {
        link.send(Msg.macState, [UInt8((kbRemote ? 1 : 0) | (ptrRemote ? 2 : 0))])
    }

    func setKeyboard(_ on: Bool, sound: Bool = true) {
        guard on != kbRemote else { return }
        if on && !(connected && keyTap != nil) {
            NSSound.beep()
            return
        }
        kbRemote = on
        // PC 를 쓰는 동안 맥북의 한/영 상태가 바뀌지 않도록, 넘어가는 순간의 입력 소스를 기억해 둔다
        inputSourceBeforeRemote = on ? TISCopyCurrentKeyboardInputSource()?.takeRetainedValue() : nil
        logLine(on ? "키보드 → PC" : "키보드 → 맥북")
        if !on { link.send(Msg.releaseAll, []) } else { sendClipboard() }
        sendState()
        if settings.linkPointer { setPointer(on, sound: false) }
        if sound { NSSound(named: on ? "Tink" : "Pop")?.play() }
        updateUI()
    }

    func setPointer(_ on: Bool, sound: Bool = true) {
        guard on != ptrRemote else { return }
        if on {
            guard connected, let t = mouseTap else {
                NSSound.beep()
                return
            }
            if pcMouse { link.send(Msg.pcMouseRequest, [0]) }
            accX = 0
            accY = 0
            accScrollX = 0
            accScrollY = 0
            CGAssociateMouseAndMouseCursorPosition(0)   // 맥북 포인터는 제자리에 세워 둔다
            CGEvent.tapEnable(tap: t, enable: true)
            ptrRemote = true
        } else {
            stopPointerCapture()
        }
        logLine(on ? "트랙패드 → PC" : "트랙패드 → 맥북")
        if on { sendClipboard() }
        sendState()
        if sound { NSSound(named: on ? "Tink" : "Pop")?.play() }
        updateUI()
    }

    private func stopPointerCapture() {
        guard ptrRemote else { return }
        ptrRemote = false
        if let t = mouseTap { CGEvent.tapEnable(tap: t, enable: false) }
        CGAssociateMouseAndMouseCursorPosition(1)
    }

    func fire(_ action: Action) {
        switch action {
        case .keyboard:
            setKeyboard(!kbRemote)
        case .pointer:
            setPointer(!ptrRemote)
        case .pcMouse:
            guard connected else {
                NSSound.beep()
                return
            }
            link.send(Msg.pcMouseRequest, [2])   // PC 쪽에서 켜고 끈 뒤 결과를 알려 준다
        }
    }

    func setHotkey(_ action: Action, _ hotkey: Hotkey) {
        // 같은 단축키가 다른 기능에 있으면 그쪽은 지운다
        if hotkey.kind != "none" {
            for other in Action.allCases where other != action && settings.hotkeys[other.rawValue] == hotkey {
                settings.hotkeys[other.rawValue] = Hotkey()
            }
        }
        settings.hotkeys[action.rawValue] = hotkey
        settings.save()
        settingsWindow.refresh()
        updateUI()
    }

    // MARK: 클립보드·파일

    /// 입력이 PC 로 넘어갈 때 부른다. 마지막으로 주고받은 뒤에 클립보드가 바뀌었으면 PC 로 보낸다.
    func sendClipboard() {
        guard connected, settings.isOn(.clipboard), let (kind, bytes) = clipboard.changed() else { return }
        enqueue(BlobSource(kind: kind, bytes: bytes))
    }

    private func enqueue(_ source: BlobSource) {
        blobQueue.append(source)
        pumpBlobs()
    }

    private func pumpBlobs() {
        guard !blobBusy, connected, !blobQueue.isEmpty else { return }
        let source = blobQueue.removeFirst()
        blobBusy = true
        if let name = source.name {
            showTransfer("보내는 중: \(name)")
            source.onProgress = { [weak self] sent in
                self?.showTransfer("보내는 중: \(name) (\(source.total > 0 ? sent * 100 / source.total : 100)%)")
            }
        }
        link.sendStream(type: Msg.blob, next: { source.next() }, done: { [weak self] ok in
            guard let self = self else { return }
            self.blobBusy = false
            if let name = source.name {
                logLine(ok ? "파일 보냄: \(name)" : "파일 보내기 실패: \(name)")
                self.showTransfer(nil)
                if ok && self.blobQueue.isEmpty { NSSound(named: "Glass")?.play() }
            }
            self.pumpBlobs()
        })
    }

    func showTransfer(_ text: String?) {
        transferItem.title = text ?? ""
        transferItem.isHidden = text == nil
    }

    func sendFiles(_ urls: [URL]) {
        guard connected else { NSSound.beep(); return }
        var skipped = 0
        for url in urls {
            var isDir: ObjCBool = false
            let name = url.lastPathComponent
            guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir), !isDir.boolValue,
                  name.utf8.count <= 400,
                  let size = (try? FileManager.default.attributesOfItem(atPath: url.path))?[.size] as? NSNumber,
                  size.int64Value <= 0xFFFF_FFFF,
                  let h = try? FileHandle(forReadingFrom: url) else {
                skipped += 1
                continue
            }
            enqueue(BlobSource(kind: Blob.file, total: size.intValue, name: name) { n in
                guard let d = try? h.read(upToCount: n) else { return nil }
                return [UInt8](d)
            })
        }
        if skipped > 0 { infoAlert("폴더와 4GB 가 넘는 파일은 보낼 수 없어서 \(skipped)개를 건너뛰었습니다.") }
    }

    func fileReceived(_ url: URL?) {
        showTransfer(nil)
        guard let url = url else { logLine("파일 받기 실패"); return }
        logLine("파일 받음: \(url.lastPathComponent)")
        lastReceived = url
        receivedItem.title = "받은 파일 보기: \(url.lastPathComponent)"
        receivedItem.isHidden = false
        NSSound(named: "Glass")?.play()
    }

    @objc func chooseFiles() {
        guard connected else { NSSound.beep(); return }
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = true
        panel.prompt = "보내기"
        NSApp.activate(ignoringOtherApps: true)
        if panel.runModal() == .OK { sendFiles(panel.urls) }
    }

    @objc func revealReceived() {
        if let url = lastReceived { NSWorkspace.shared.activateFileViewerSelecting([url]) }
    }

    // 메뉴 막대 아이콘에 끌어다 놓기 (창이 받은 끌어다 놓기 신호를 delegate 로 넘겨준다)
    @objc func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation {
        return connected ? .copy : []
    }

    @objc func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        let opts: [NSPasteboard.ReadingOptionKey: Any] = [.urlReadingFileURLsOnly: true]
        guard let urls = sender.draggingPasteboard.readObjects(forClasses: [NSURL.self], options: opts) as? [URL],
              !urls.isEmpty else { return false }
        sendFiles(urls)
        return true
    }

    // MARK: 잠금·잠들지 않기

    func screenLocked() {
        // PC 가 잠겨서 따라 잠근 직후라면 다시 알리지 않는다
        guard connected, settings.isOn(.lockTogether),
              ProcessInfo.processInfo.systemUptime - lastRemoteLock > 5 else { return }
        logLine("맥북이 잠김 -> PC 도 잠금")
        link.send(Msg.lock, [])
    }

    /// 입력을 PC 로 보내는 동안에는 이 맥에 입력이 없는 것으로 보여 화면이 꺼지고 잠든다.
    /// 보낸 입력도 사용자의 활동으로 알려서 그러지 않게 한다 (20초에 한 번).
    private func noteActivity() {
        guard settings.isOn(.keepAwake) else { return }
        let now = ProcessInfo.processInfo.systemUptime
        guard now - lastActivity > 20 else { return }
        lastActivity = now
        var id: IOPMAssertionID = 0
        IOPMAssertionDeclareUserActivity("KeyHop" as CFString, kIOPMUserActiveLocal, &id)
    }

    /// 키보드가 PC 로 가 있는 동안 맥북의 입력 소스가 바뀌었으면 넘어갈 때의 것으로 되돌린다.
    /// 한/A 키로 바뀌는 시점이 누를 때인지 뗄 때인지 일정하지 않아 몇 번 확인한다.
    private func keepInputSource() {
        for delay in [0.05, 0.25, 0.6] {
            DispatchQueue.main.asyncAfter(deadline: .now() + delay) { [weak self] in
                guard let self = self, self.kbRemote, let saved = self.inputSourceBeforeRemote,
                      let current = TISCopyCurrentKeyboardInputSource()?.takeRetainedValue(),
                      !CFEqual(current, saved) else { return }
                TISSelectInputSource(saved)
            }
        }
    }

    /// 음량·재생 키. true 를 돌려주면 맥북에는 전달되지 않는다.
    func handleSystemKey(_ event: CGEvent) -> Bool {
        if event.getIntegerValueField(.eventSourceUserData) == injectedMark { return false }
        guard kbRemote, settings.isOn(.mediaKeys),
              let e = NSEvent(cgEvent: event), e.type == .systemDefined, e.subtype.rawValue == 8 else { return false }
        let kind = (e.data1 & 0xFFFF0000) >> 16
        let state = (e.data1 & 0xFF00) >> 8
        guard mediaKeyTypes.contains(kind), state == 0xA || state == 0xB else { return false }
        sendKey(UInt16(mediaKeyBase + kind), down: state == 0xA)
        return true
    }

    // MARK: 입력 가로채기

    func installTaps() {
        let keyMask = (CGEventMask(1) << CGEventType.keyDown.rawValue)
            | (CGEventMask(1) << CGEventType.keyUp.rawValue)
            | (CGEventMask(1) << CGEventType.flagsChanged.rawValue)
            | (CGEventMask(1) << 14)   // NSEventType.systemDefined: 음량·재생 키
        let createdKeyTap = CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: .defaultTap,
            eventsOfInterest: keyMask,
            callback: { _, type, event, _ in
                if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
                    logLine("키 가로채기가 꺼짐 -> 다시 켬")
                    if let t = controller.keyTap { CGEvent.tapEnable(tap: t, enable: true) }
                    return Unmanaged.passUnretained(event)
                }
                if type.rawValue == 14 {
                    return controller.handleSystemKey(event) ? nil : Unmanaged.passUnretained(event)
                }
                return controller.handleKey(type: type, event: event) ? nil : Unmanaged.passUnretained(event)
            },
            userInfo: nil)
        guard let kt = createdKeyTap else {
            // 권한이 아직 없으면 2초마다 다시 시도
            DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in self?.installTaps() }
            return
        }
        keyTap = kt
        CFRunLoopAddSource(CFRunLoopGetMain(), CFMachPortCreateRunLoopSource(kCFAllocatorDefault, kt, 0), .commonModes)
        CGEvent.tapEnable(tap: kt, enable: true)

        let mouseTypes: [CGEventType] = [
            .mouseMoved, .leftMouseDown, .leftMouseUp, .rightMouseDown, .rightMouseUp,
            .leftMouseDragged, .rightMouseDragged, .otherMouseDown, .otherMouseUp,
            .otherMouseDragged, .scrollWheel,
        ]
        var mouseMask: CGEventMask = 0
        for t in mouseTypes { mouseMask |= CGEventMask(1) << t.rawValue }
        let createdMouseTap = CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: .defaultTap,
            eventsOfInterest: mouseMask,
            callback: { _, type, event, _ in
                if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
                    return Unmanaged.passUnretained(event)   // 감시 타이머가 다시 켠다
                }
                return controller.handleMouse(type: type, event: event) ? nil : Unmanaged.passUnretained(event)
            },
            userInfo: nil)
        if let mt = createdMouseTap {
            mouseTap = mt
            CFRunLoopAddSource(CFRunLoopGetMain(), CFMachPortCreateRunLoopSource(kCFAllocatorDefault, mt, 0), .commonModes)
            CGEvent.tapEnable(tap: mt, enable: false)   // 트랙패드를 PC 로 보낼 때만 켠다
        }
        logLine("입력 가로채기 설치됨")

        // 시스템이 가로채기를 알림 없이 꺼 버리는 경우에 대비한 감시
        Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in
            guard let self = self else { return }
            if let t = self.keyTap, !CGEvent.tapIsEnabled(tap: t) {
                logLine("키 가로채기가 알림 없이 꺼져 있음 -> 다시 켬")
                CGEvent.tapEnable(tap: t, enable: true)
            }
            if self.ptrRemote, let t = self.mouseTap, !CGEvent.tapIsEnabled(tap: t) {
                CGEvent.tapEnable(tap: t, enable: true)
            }
        }
        updateUI()
    }

    private func resetTaps() {
        tapCode = nil
        lastTapCode = nil
    }

    private func sendKey(_ code: UInt16, down: Bool) {
        link.send(Msg.key, be16(Int(code)) + [down ? 1 : 0])
        if down { noteActivity() }
    }

    /// 키 이벤트 처리. true 를 돌려주면 맥북에는 입력되지 않는다.
    func handleKey(type: CGEventType, event: CGEvent) -> Bool {
        // PC 키보드에서 넘어와 이 앱이 넣은 입력은 건드리지 않는다
        if event.getIntegerValueField(.eventSourceUserData) == injectedMark { return false }
        let code = UInt16(truncatingIfNeeded: event.getIntegerValueField(.keyboardEventKeycode))
        let now = ProcessInfo.processInfo.systemUptime
        let flags = event.flags.rawValue

        // F18 로 바꿔 둔 한/A 키: PC 로만 보내고 맥북에는 넣지 않는다
        if code == CapsRemap.f18KeyCode && CapsRemap.active && type != .flagsChanged {
            if kbRemote && type == .keyDown && event.getIntegerValueField(.keyboardEventAutorepeat) == 0 {
                link.send(Msg.tap, be16(Int(keyCapsLock)))
            }
            return true
        }

        if type == .flagsChanged {
            if code == keyCapsLock {
                resetTaps()
                // 키보드가 PC 로 가 있으면 한/A(Caps Lock) 키도 PC 로만 보낸다.
                // macOS 는 이 키로 입력 소스를 바꾸는 일을 이 앱보다 앞 단계에서 해 버릴 수 있어서,
                // 삼키는 것에 더해 바뀐 입력 소스를 되돌려 놓는다.
                guard kbRemote else { return false }   // 평소에는 맥의 처리를 건드리지 않는다
                link.send(Msg.tap, be16(Int(code)))
                keepInputSource()
                return true
            }
            guard let flag = modifierFlag[code] else { return false }   // fn 등
            // 눌림/뗌 판정: 해당 종류의 플래그가 꺼졌으면 뗌, 켜져 있으면 이 키의 상태를 뒤집는다
            let down: Bool
            if flags & flag == 0 {
                down = false
                for (k, f) in modifierFlag where f == flag { modifiersDown.remove(k) }
            } else if modifiersDown.contains(code) {
                down = false
                modifiersDown.remove(code)
            } else {
                down = true
                modifiersDown.insert(code)
            }

            let wasRemote = kbRemote
            if wasRemote { sendKey(code, down: down) }

            // 수정 키 하나를 빠르게 두 번 누르는 단축키
            if down {
                if modifiersDown.count == 1 {
                    tapCode = code
                    tapDownAt = now
                } else {
                    resetTaps()
                }
            } else if tapCode == code && now - tapDownAt < 0.3 {
                tapCode = nil
                if lastTapCode == code && now - lastTapAt < 0.45 {
                    lastTapCode = nil
                    doubleTapped(code)
                } else {
                    lastTapCode = code
                    lastTapAt = now
                }
            } else {
                resetTaps()
            }
            return wasRemote
        }

        resetTaps()
        if type == .keyUp {
            if swallowedKeys.remove(code) != nil { return true }
            guard kbRemote else { return false }
            sendKey(code, down: false)
            return true
        }

        // keyDown
        if swallowedKeys.contains(code) { return true }
        let mods = flags & allModFlags
        let isRepeat = event.getIntegerValueField(.keyboardEventAutorepeat) != 0

        if let target = recording {
            if !isRepeat {
                if code == keyEscape {
                    recording = nil
                    settingsWindow.refresh()
                } else if mods != 0 {
                    recording = nil
                    setHotkey(target, Hotkey(kind: "combo", keyCode: code, mods: mods))
                } else {
                    NSSound.beep()   // 글자 키 하나만으로는 단축키를 만들지 않는다
                }
            }
            swallowedKeys.insert(code)
            return true
        }

        if !isRepeat && mods != 0 {
            var fired = false
            for action in Action.allCases {
                let h = settings.hotkeys[action.rawValue]
                if h.kind == "combo" && h.keyCode == code && h.mods == mods {
                    fire(action)
                    fired = true
                }
            }
            if fired {
                swallowedKeys.insert(code)
                return true
            }
        }

        guard kbRemote else { return false }
        sendKey(code, down: true)
        return true
    }

    private func doubleTapped(_ code: UInt16) {
        let hotkey = Hotkey(kind: "double", keyCode: code, mods: 0)
        if let target = recording {
            recording = nil
            setHotkey(target, hotkey)
            return
        }
        for action in Action.allCases where settings.hotkeys[action.rawValue] == hotkey {
            fire(action)
        }
    }

    /// 트랙패드/마우스 이벤트 처리 (트랙패드 → PC 일 때만 켜져 있다). true 면 맥북에는 전달되지 않는다.
    func handleMouse(type: CGEventType, event: CGEvent) -> Bool {
        if event.getIntegerValueField(.eventSourceUserData) == injectedMark { return false }
        guard ptrRemote else { return false }
        noteActivity()

        switch type {
        case .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged:
            accX += Double(event.getIntegerValueField(.mouseEventDeltaX)) * settings.pointerSpeed
            accY += Double(event.getIntegerValueField(.mouseEventDeltaY)) * settings.pointerSpeed
            let dx = Int(accX.rounded(.towardZero))
            let dy = Int(accY.rounded(.towardZero))
            accX -= Double(dx)
            accY -= Double(dy)
            if dx != 0 || dy != 0 { link.send(Msg.mouseMove, be16(dx) + be16(dy)) }
        case .leftMouseDown:
            link.send(Msg.mouseButton, [0, 1])
        case .leftMouseUp:
            link.send(Msg.mouseButton, [0, 0])
        case .rightMouseDown:
            link.send(Msg.mouseButton, [1, 1])
        case .rightMouseUp:
            link.send(Msg.mouseButton, [1, 0])
        case .otherMouseDown, .otherMouseUp:
            let n = event.getIntegerValueField(.mouseEventButtonNumber)
            let button: UInt8 = n == 2 ? 2 : (n == 3 ? 3 : 4)
            link.send(Msg.mouseButton, [button, type == .otherMouseDown ? 1 : 0])
        case .scrollWheel:
            // Windows 휠 단위(한 칸 = 120)로 바꾼다. 트랙패드는 픽셀 단위로 온다.
            var vy: Double
            var vx: Double
            if event.getIntegerValueField(.scrollWheelEventIsContinuous) != 0 {
                vy = Double(event.getIntegerValueField(.scrollWheelEventPointDeltaAxis1)) * 3
                vx = Double(event.getIntegerValueField(.scrollWheelEventPointDeltaAxis2)) * 3
            } else {
                vy = Double(event.getIntegerValueField(.scrollWheelEventDeltaAxis1)) * 120
                vx = Double(event.getIntegerValueField(.scrollWheelEventDeltaAxis2)) * 120
            }
            vx = -vx   // 가로 방향은 부호가 반대
            if settings.isOn(.scrollOut) { vy = -vy }
            accScrollY += vy
            accScrollX += vx
            let sy = Int(accScrollY.rounded(.towardZero))
            let sx = Int(accScrollX.rounded(.towardZero))
            accScrollY -= Double(sy)
            accScrollX -= Double(sx)
            if sy != 0 || sx != 0 { link.send(Msg.scroll, be16(sy) + be16(sx)) }
        default:
            break
        }
        return true
    }

    // MARK: 메뉴

    @objc func menuAction(_ sender: NSMenuItem) {
        guard let action = Action(rawValue: sender.tag) else { return }
        fire(action)
    }

    @objc func openSettings() {
        settingsWindow.show()
    }

    // ---- 업데이트
    func showUpdateState() {
        if updateBusy { return }
        if let v = updater.latest {
            updateItem.title = "새 버전 \(v) 으로 업데이트"
        } else {
            updateItem.title = "업데이트 확인 (현재 \(Updater.current))"
        }
    }

    func updateChecked(manual: Bool) {
        showUpdateState()
        guard let v = updater.latest else {
            if manual { infoAlert("최신 버전입니다 (\(Updater.current)).") }
            return
        }
        if !manual && !updateNotified {
            updateNotified = true
            statusItem.button?.title = (statusItem.button?.title ?? "") + " ⬆"
            logLine("새 버전 \(v) 있음")
        }
    }

    func infoAlert(_ text: String) {
        let a = NSAlert()
        a.messageText = "KeyHop"
        a.informativeText = text
        NSApp.activate(ignoringOtherApps: true)
        a.runModal()
    }

    @objc func updateClicked() {
        if updateBusy { return }
        guard let v = updater.latest else {
            guard updater.enabled else { infoAlert("개발용 빌드라 업데이트를 확인하지 않습니다."); return }
            updateBusy = true
            updateItem.title = "업데이트 확인 중…"
            updater.check { [weak self] failure in
                guard let self = self else { return }
                self.updateBusy = false
                self.showUpdateState()
                if let failure = failure { self.infoAlert("업데이트를 확인하지 못했습니다: \(failure)") }
                else { self.updateChecked(manual: true) }
            }
            return
        }
        if !updater.canReplaceApp {
            NSWorkspace.shared.open(Updater.releasePage)   // 앱을 바꿔 넣을 수 없는 위치면 내려받기 페이지만 연다
            return
        }
        let a = NSAlert()
        a.messageText = "KeyHop \(v) 으로 업데이트할까요?"
        a.informativeText = "새 버전을 내려받아 앱을 교체하고 다시 실행합니다. 2.6.0 이하에서 올라오는 경우에만 손쉬운 사용 권한을 한 번 다시 허용해야 합니다."
        a.addButton(withTitle: "업데이트")
        a.addButton(withTitle: "취소")
        NSApp.activate(ignoringOtherApps: true)
        if a.runModal() != .alertFirstButtonReturn { return }
        updateBusy = true
        updateItem.title = "새 버전을 내려받는 중…"
        updater.downloadAndInstall { [weak self] failure in
            guard let self = self else { return }
            if let failure = failure {
                self.updateBusy = false
                self.showUpdateState()
                logLine("업데이트 실패: \(failure)")
                self.infoAlert("업데이트하지 못했습니다: \(failure)")
            } else {
                self.quitApp()   // 교체 스크립트가 종료를 기다리고 있다
            }
        }
    }

    @objc func quitApp() {
        if kbRemote { setKeyboard(false, sound: false) }
        if ptrRemote { setPointer(false, sound: false) }
        if pcMouse { link.send(Msg.pcMouseRequest, [0]) }
        NSApp.terminate(nil)
    }

    @objc func toggleFollow() {
        settings.kbFollow.toggle()
        settings.save()
        updateUI()
    }

    @objc func toggleOption(_ sender: NSMenuItem) {
        guard sender.tag >= 0, sender.tag < Option.allCases.count else { return }
        let option = Option.allCases[sender.tag]
        settings.options[option.rawValue] = !settings.isOn(option)
        settings.save()
        updateUI()
    }

    @objc func toggleBadge() {
        settings.showBadge.toggle()
        settings.save()
        updateUI()
    }

    func updateUI() {
        badgeItem.state = settings.showBadge ? .on : .off
        followItem.state = settings.kbFollow ? .on : .off
        for (i, option) in Option.allCases.enumerated() { optionItems[i].state = settings.isOn(option) ? .on : .off }
        // 연결할 PC: 저장된 PC 가 바뀔 수 있어서 매번 다시 만든다
        pcMenu.removeAllItems()
        let auto = NSMenuItem(title: "자동 (저장된 PC 를 차례로 찾기)", action: #selector(choosePC(_:)), keyEquivalent: "")
        auto.target = self
        auto.tag = -1
        auto.state = settings.selectedPC < 0 ? .on : .off
        pcMenu.addItem(auto)
        for (i, pc) in settings.pcs.enumerated() {
            let item = NSMenuItem(title: pc.name + (connected && connectedPC == pc.name ? " — 연결됨" : ""),
                                  action: #selector(choosePC(_:)), keyEquivalent: "")
            item.target = self
            item.tag = i
            item.state = settings.selectedPC == i ? .on : .off
            pcMenu.addItem(item)
        }
        badge.update(settings.showBadge && pcMouse)

        var title = kbRemote ? "⌨ PC" : "⌨ Mac"
        if ptrRemote { title += " 🖱→PC" }
        if pcMouse { title += " 🖱←PC" }
        statusItem.button?.title = title

        if !settings.isPaired {
            statusText = "PC 와 연결되지 않음 — 설정에서 연결 코드를 넣어 주세요"
        } else if keyTap == nil {
            statusText = "손쉬운 사용 권한이 필요합니다 (허용 후 앱 재실행)"
        } else if !connected {
            statusText = "PC 를 찾는 중…"
        } else {
            var parts: [String] = []
            if kbRemote { parts.append("키보드 → PC") }
            if ptrRemote { parts.append("트랙패드 → PC") }
            if pcMouse { parts.append("PC 마우스 → 맥북") }
            statusText = parts.isEmpty ? "PC 연결됨 (\(connectedPC))" : parts.joined(separator: ", ")
        }
        stateItem.title = statusText

        let active = [kbRemote, ptrRemote, pcMouse]
        for action in Action.allCases {
            let item = actionItems[action.rawValue]
            item.state = active[action.rawValue] ? .on : .off
            let hk = settings.hotkeys[action.rawValue]
            item.title = action.title + (hk.kind == "none" ? "" : "   (" + hk.text + ")")
        }
        settingsWindow?.refresh()
    }
}

let controller = Controller()
let application = NSApplication.shared
application.delegate = controller
application.setActivationPolicy(.accessory)
application.run()
