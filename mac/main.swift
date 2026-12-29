// KBShare (맥북 송신기): 전환하면 맥북 키 입력을 가로채 데스크탑으로 보낸다.
// 빌드: sh build.sh   (Xcode Command Line Tools 필요: xcode-select --install)
// 전환: 오른쪽 Command 를 빠르게 두 번, 또는 메뉴 막대 아이콘 메뉴
import Cocoa
import Network
import CryptoKit
import CommonCrypto

// MARK: - 설정

struct Config {
    var hosts: [String]
    var port: UInt16
    var key: Data
}

func dataFromHex(_ s: String) -> Data? {
    let chars = Array(s.trimmingCharacters(in: .whitespacesAndNewlines))
    guard chars.count % 2 == 0 else { return nil }
    var out = Data()
    var i = 0
    while i < chars.count {
        guard let b = UInt8(String(chars[i...i + 1]), radix: 16) else { return nil }
        out.append(b)
        i += 2
    }
    return out
}

func loadConfig() -> Config? {
    guard let url = Bundle.main.url(forResource: "config", withExtension: "json"),
          let data = try? Data(contentsOf: url),
          let parsed = try? JSONSerialization.jsonObject(with: data),
          let obj = parsed as? [String: Any],
          let hosts = obj["hosts"] as? [String], !hosts.isEmpty,
          let port = obj["port"] as? Int, port > 0, port < 65536,
          let keyHex = obj["key"] as? String,
          let key = dataFromHex(keyHex), key.count == 32
    else { return nil }
    return Config(hosts: hosts, port: UInt16(port), key: key)
}

// MARK: - 진단 로그 (~/Library/Logs/KBShare.log). 글자 키는 기록하지 않는다.

let logURL = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs/KBShare.log")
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

// MARK: - 암호화 (AES-256-CBC + HMAC-SHA256)

func randomBytes(_ n: Int) -> Data {
    var g = SystemRandomNumberGenerator()
    var d = Data(capacity: n)
    for _ in 0..<n { d.append(UInt8.random(in: 0...255, using: &g)) }
    return d
}

func hmacSHA256(_ key: Data, _ msg: Data) -> Data {
    let code = HMAC<SHA256>.authenticationCode(for: msg, using: SymmetricKey(data: key))
    return Data(code)
}

func aesCBCEncrypt(key: Data, iv: Data, plaintext: Data) -> Data? {
    let capacity = plaintext.count + kCCBlockSizeAES128
    var out = [UInt8](repeating: 0, count: capacity)
    var outLen = 0
    let keyBytes = [UInt8](key)
    let ivBytes = [UInt8](iv)
    let ptBytes = [UInt8](plaintext)
    let status = CCCrypt(CCOperation(kCCEncrypt), CCAlgorithm(kCCAlgorithmAES),
                         CCOptions(kCCOptionPKCS7Padding),
                         keyBytes, keyBytes.count, ivBytes,
                         ptBytes, ptBytes.count,
                         &out, capacity, &outLen)
    guard status == CCCryptorStatus(kCCSuccess) else { return nil }
    return Data(out[0..<outLen])
}

// MARK: - 데스크탑과의 연결

final class Link {
    private let cfg: Config
    private let queue = DispatchQueue(label: "kbshare.net")
    private var conn: NWConnection?
    private var connStarted = Date()
    private var hostIndex = 0
    private var encKey = Data()
    private var macKey = Data()
    private var seq: UInt64 = 0
    private var ready = false
    private var lastRx = Date()
    private var timer: DispatchSourceTimer?

    /// 연결 상태가 바뀌면 메인 스레드에서 호출된다.
    var onState: ((Bool) -> Void)?

    init(cfg: Config) { self.cfg = cfg }

    func start() {
        let t = DispatchSource.makeTimerSource(queue: queue)
        t.schedule(deadline: .now(), repeating: 1.0)
        t.setEventHandler { [weak self] in self?.tick() }
        t.resume()
        timer = t
    }

    private func tick() {
        if ready {
            // 데스크탑이 1초마다 보내는 신호가 3초 넘게 없으면 끊긴 것으로 본다
            if Date().timeIntervalSince(lastRx) > 3 { drop() } else { sendFrame(type: 0, data: Data()) }
        } else if conn == nil {
            connect()
        } else if Date().timeIntervalSince(connStarted) > 4 {
            drop()
        }
    }

    private func connect() {
        let host = cfg.hosts[hostIndex % cfg.hosts.count]
        hostIndex += 1
        guard let port = NWEndpoint.Port(rawValue: cfg.port) else { return }
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        tcp.connectionTimeout = 3
        let params = NWParameters(tls: nil, tcp: tcp)
        let c = NWConnection(host: NWEndpoint.Host(host), port: port, using: params)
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
        var hello = Data("KBS1".utf8)
        hello.append(clientNonce)
        c.send(content: hello, completion: .contentProcessed { _ in })
        c.receive(minimumIncompleteLength: 16, maximumLength: 16) { [weak self, weak c] data, _, _, error in
            guard let self = self, let c = c, self.conn === c else { return }
            guard let received = data, received.count == 16, error == nil else { self.drop(); return }
            var nonces = Data()
            nonces.append(clientNonce)
            nonces.append(received)
            var encLabel = Data("enc".utf8)
            encLabel.append(nonces)
            var macLabel = Data("mac".utf8)
            macLabel.append(nonces)
            self.encKey = hmacSHA256(self.cfg.key, encLabel)
            self.macKey = hmacSHA256(self.cfg.key, macLabel)
            self.seq = 0
            self.ready = true
            self.lastRx = Date()
            self.sendFrame(type: 0, data: Data())
            self.readLoop(c)
            DispatchQueue.main.async { self.onState?(true) }
        }
    }

    private func readLoop(_ c: NWConnection) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 256) { [weak self, weak c] data, _, isComplete, error in
            guard let self = self, let c = c, self.conn === c else { return }
            if let d = data, !d.isEmpty { self.lastRx = Date() }
            if isComplete || error != nil { self.drop(); return }
            self.readLoop(c)
        }
    }

    private func drop() {
        let wasReady = ready
        ready = false
        if let c = conn {
            conn = nil
            c.cancel()
        }
        if wasReady { DispatchQueue.main.async { self.onState?(false) } }
    }

    private func sendFrame(type: UInt8, data: Data) {
        guard ready, let c = conn else { return }
        seq += 1
        var plain = Data()
        for shift in stride(from: 56, through: 0, by: -8) {
            plain.append(UInt8((seq >> UInt64(shift)) & 0xff))
        }
        plain.append(type)
        plain.append(data)
        let iv = randomBytes(16)
        guard let cipher = aesCBCEncrypt(key: encKey, iv: iv, plaintext: plain) else { return }
        var body = Data()
        body.append(iv)
        body.append(cipher)
        let tag = hmacSHA256(macKey, body)
        body.append(tag)
        var frame = Data([UInt8(body.count >> 8), UInt8(body.count & 0xff)])
        frame.append(body)
        c.send(content: frame, completion: .contentProcessed { [weak self, weak c] error in
            guard let self = self, let c = c, self.conn === c else { return }
            if error != nil { self.drop() }
        })
    }

    func sendKey(_ code: UInt16, down: Bool) {
        queue.async { self.sendFrame(type: 1, data: Data([UInt8(code >> 8), UInt8(code & 0xff), down ? 1 : 0])) }
    }

    func sendTap(_ code: UInt16) {
        queue.async { self.sendFrame(type: 2, data: Data([UInt8(code >> 8), UInt8(code & 0xff)])) }
    }

    func sendReleaseAll() {
        queue.async { self.sendFrame(type: 3, data: Data()) }
    }

    func sendMode(_ on: Bool) {
        queue.async { self.sendFrame(type: 4, data: Data([on ? 1 : 0])) }
    }
}

// MARK: - 앱

/// 수정 키 키코드 -> 좌우 공통 플래그 비트 (shift/control/option/command)
let modifierFlag: [UInt16: UInt64] = [
    56: 0x20000, 60: 0x20000,   // shift
    59: 0x40000, 62: 0x40000,   // control
    58: 0x80000, 61: 0x80000,   // option
    55: 0x100000, 54: 0x100000, // command
]
let keyRightCommand: UInt16 = 54
let keyCapsLock: UInt16 = 57

final class Controller: NSObject, NSApplicationDelegate {
    var statusItem: NSStatusItem!
    var stateItem: NSMenuItem!
    var toggleItem: NSMenuItem!
    var link: Link!
    var tap: CFMachPort?
    var config: Config!

    var remote = false          // true 면 키 입력이 데스크탑으로 간다
    var connected = false
    var tapInstalled = false

    var modifiersDown = Set<UInt16>()
    var rcmdDownAt: TimeInterval = 0
    var rcmdClean = false       // 오른쪽 Command 를 누른 뒤 다른 키가 끼어들지 않았는지
    var lastTapAt: TimeInterval = 0

    func applicationDidFinishLaunching(_ notification: Notification) {
        guard let cfg = loadConfig() else {
            let alert = NSAlert()
            alert.messageText = "KBShare"
            alert.informativeText = "config.json 을 읽을 수 없습니다. build.sh 를 다시 실행해 주세요."
            alert.runModal()
            NSApp.terminate(nil)
            return
        }
        config = cfg

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        let menu = NSMenu()
        stateItem = NSMenuItem(title: "", action: nil, keyEquivalent: "")
        stateItem.isEnabled = false
        menu.addItem(stateItem)
        menu.addItem(NSMenuItem.separator())
        toggleItem = NSMenuItem(title: "", action: #selector(toggleFromMenu), keyEquivalent: "")
        toggleItem.target = self
        menu.addItem(toggleItem)
        menu.addItem(NSMenuItem.separator())
        let quit = NSMenuItem(title: "종료", action: #selector(quitApp), keyEquivalent: "")
        quit.target = self
        menu.addItem(quit)
        statusItem.menu = menu

        link = Link(cfg: cfg)
        link.onState = { [weak self] up in
            guard let self = self else { return }
            self.connected = up
            logLine(up ? "데스크탑 연결됨" : "데스크탑 연결 끊김 (remote=\(self.remote))")
            if !up && self.remote {
                // 연결이 끊기면 키보드를 맥북으로 되돌린다
                self.remote = false
                NSSound(named: "Basso")?.play()
            }
            self.updateUI()
        }
        link.start()

        // 손쉬운 사용 권한 요청 (처음 한 번 시스템 안내가 뜬다)
        let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(opts)
        installTap()
        updateUI()
    }

    func installTap() {
        let mask = (CGEventMask(1) << CGEventType.keyDown.rawValue)
            | (CGEventMask(1) << CGEventType.keyUp.rawValue)
            | (CGEventMask(1) << CGEventType.flagsChanged.rawValue)
        let created = CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: .defaultTap,
            eventsOfInterest: mask,
            callback: { _, type, event, _ in
                if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
                    logLine("키 가로채기가 꺼짐 (" + (type == .tapDisabledByTimeout ? "timeout" : "userInput") + ") -> 다시 켬")
                    if let t = controller.tap { CGEvent.tapEnable(tap: t, enable: true) }
                    return Unmanaged.passUnretained(event)
                }
                return controller.handle(type: type, event: event) ? nil : Unmanaged.passUnretained(event)
            },
            userInfo: nil)
        guard let t = created else {
            // 권한이 아직 없으면 2초마다 다시 시도
            DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in self?.installTap() }
            return
        }
        tap = t
        let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, t, 0)
        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        CGEvent.tapEnable(tap: t, enable: true)
        tapInstalled = true
        logLine("키 가로채기 설치됨")
        Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in
            guard let self = self, let t = self.tap else { return }
            if !CGEvent.tapIsEnabled(tap: t) {
                logLine("키 가로채기가 알림 없이 꺼져 있음 -> 다시 켬 (remote=\(self.remote))")
                CGEvent.tapEnable(tap: t, enable: true)
            }
        }
        updateUI()
    }

    /// 키 이벤트 처리. true 를 돌려주면 맥북에는 입력되지 않는다.
    func handle(type: CGEventType, event: CGEvent) -> Bool {
        let code = UInt16(truncatingIfNeeded: event.getIntegerValueField(.keyboardEventKeycode))
        let now = ProcessInfo.processInfo.systemUptime

        if type == .flagsChanged {
            if code == keyCapsLock {
                rcmdClean = false
                lastTapAt = 0
                guard remote else { return false }
                logLine("CapsLock 이벤트 flags=0x" + String(event.flags.rawValue, radix: 16))
                link.sendTap(code)
                return false // 맥의 Caps Lock 처리는 건드리지 않는다
            }
            guard let flag = modifierFlag[code] else {
                if remote { logLine("기타 수정 키 code=\(code) flags=0x" + String(event.flags.rawValue, radix: 16)) }
                return false // fn 등
            }
            // 눌림/뗌 판정: 해당 종류의 플래그가 꺼졌으면 뗌, 켜져 있으면 이 키의 상태를 뒤집는다
            let down: Bool
            if event.flags.rawValue & flag == 0 {
                down = false
                for (k, f) in modifierFlag where f == flag { modifiersDown.remove(k) }
            } else if modifiersDown.contains(code) {
                down = false
                modifiersDown.remove(code)
            } else {
                down = true
                modifiersDown.insert(code)
            }

            if code == keyRightCommand {
                if down {
                    rcmdDownAt = now
                    rcmdClean = true
                } else if rcmdClean && now - rcmdDownAt < 0.3 {
                    rcmdClean = false
                    if now - lastTapAt < 0.45 {
                        // 오른쪽 Command 두 번: 전환
                        lastTapAt = 0
                        let wasRemote = remote
                        if wasRemote { link.sendKey(code, down: false) }
                        toggle()
                        return wasRemote
                    }
                    lastTapAt = now
                } else {
                    rcmdClean = false
                }
            } else {
                rcmdClean = false
                lastTapAt = 0
            }

            guard remote else { return false }
            link.sendKey(code, down: down)
            return true
        }

        // keyDown / keyUp
        rcmdClean = false
        lastTapAt = 0
        guard remote else { return false }
        link.sendKey(code, down: type == .keyDown)
        return true
    }

    func toggle() {
        if remote {
            remote = false
            logLine("맥북으로 전환")
            link.sendReleaseAll()
            link.sendMode(false)
            NSSound(named: "Pop")?.play()
        } else {
            guard connected, tapInstalled else {
                NSSound.beep()
                return
            }
            remote = true
            logLine("데스크탑으로 전환")
            link.sendMode(true)
            NSSound(named: "Tink")?.play()
        }
        updateUI()
    }

    @objc func toggleFromMenu() { toggle() }

    @objc func quitApp() {
        if remote { toggle() }
        NSApp.terminate(nil)
    }

    func updateUI() {
        statusItem.button?.title = remote ? "⌨ PC" : "⌨ Mac"
        if !tapInstalled {
            stateItem.title = "손쉬운 사용 권한이 필요합니다 (허용 후 앱 재실행)"
        } else if remote {
            stateItem.title = "키보드가 데스크탑으로 가는 중"
        } else if connected {
            stateItem.title = "데스크탑 연결됨"
        } else {
            stateItem.title = "데스크탑을 찾는 중… (" + config.hosts.joined(separator: ", ") + ")"
        }
        toggleItem.title = remote ? "맥북으로 되돌리기 (오른쪽 ⌘ 두 번)" : "데스크탑으로 전환 (오른쪽 ⌘ 두 번)"
    }
}

let controller = Controller()
let application = NSApplication.shared
application.delegate = controller
application.setActivationPolicy(.accessory)
application.run()
