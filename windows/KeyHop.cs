// KeyHop (Windows): 노트북(맥북 또는 Windows 노트북)과 키보드·마우스를 주고받는 트레이 프로그램.
// 역할이 두 가지다.
//  - 데스크탑: 노트북의 키보드/트랙패드 입력을 받아 이 PC 에 넣고, 이 PC 의 마우스를 노트북으로 보낸다.
//  - 노트북:   이 PC 의 키보드/트랙패드를 데스크탑으로 보내고, 데스크탑의 마우스를 받아 움직인다.
// 빌드: build.cmd  (Windows 기본 내장 .NET Framework 컴파일러 사용, 추가 설치 없음)
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KeyHop
{
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] public static extern bool LockWorkStation();
        [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    }

    static class Log
    {
        static readonly object Gate = new object();
        public static string PathName;

        static string lastMsg;
        static DateTime lastAt;

        public static void Write(string msg)
        {
            try
            {
                lock (Gate)
                {
                    // 같은 내용이 반복되면(예: 버전이 다른 맥북이 1초마다 재접속) 1분에 한 번만 남긴다
                    DateTime now = DateTime.Now;
                    if (msg == lastMsg && (now - lastAt).TotalSeconds < 60) return;
                    lastMsg = msg;
                    lastAt = now;
                    File.AppendAllText(PathName, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + "\r\n");
                }
            }
            catch { }
        }
    }

    // 프로토콜 메시지 종류
    static class Msg
    {
        public const byte Ping = 0, Key = 1, Tap = 2, ReleaseAll = 3, MacState = 4,
            MouseMove = 5, MouseButton = 6, Scroll = 7, PcMouseRequest = 8, PcMouseState = 9, RawKey = 10,
            EdgeEnter = 11, EdgeLeave = 12,
            Blob = 13,   // 큰 데이터(클립보드·파일)의 조각 [종류, 플래그, 데이터…]
            Lock = 14;   // 화면을 잠갔다: 그쪽도 잠가 달라
    }

    // 큰 데이터 조각 (Msg.Blob). 프레임 하나가 512바이트를 넘을 수 없어서 잘라 보낸다.
    // 첫 조각의 데이터: 전체 길이(4) [+ 파일이면 이름 길이(2) + 이름(UTF-8)]. 내용은 그다음 조각부터 온다.
    static class Blob
    {
        public const byte Text = 1, Image = 2, File = 3;   // 종류: 클립보드 글자(UTF-8), 클립보드 그림(PNG), 파일
        public const int First = 1, Last = 2, Cancel = 4;   // 플래그
        public const int Chunk = 448, MaxText = 4 << 20, MaxImage = 32 << 20;
    }

    // 입력을 상대 기기로 보내는 동안에는 이 PC 에 입력이 없는 것으로 보여 화면이 꺼지고 절전에 들어간다.
    // 보낸 입력도 사용자의 활동으로 알려서 그러지 않게 한다 (20초에 한 번).
    static class Awake
    {
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        public static Config Cfg;
        static int last = Environment.TickCount - 60000;

        public static void Note()
        {
            Config c = Cfg;
            if (c == null || !c.KeepAwake) return;
            int now = Environment.TickCount;
            if (now - last < 20000) return;
            last = now;
            SetThreadExecutionState(1 | 2); // ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED
        }
    }

    // 노트북 역할에서 쓰는 전환 단축키
    struct Hotkey
    {
        public int Kind;   // 0 없음, 1 수정 키 두 번, 2 조합
        public uint Vk;
        public uint Mods;  // Alt 1, Ctrl 2, Shift 4, Win 8

        public Hotkey(int kind, uint vk, uint mods) { Kind = kind; Vk = vk; Mods = mods; }

        public bool Same(Hotkey o) { return Kind == o.Kind && Vk == o.Vk && Mods == o.Mods; }

        public string Text
        {
            get
            {
                if (Kind == 1)
                {
                    string n;
                    switch (Vk)
                    {
                        case 0xA0: n = "왼쪽 Shift"; break;
                        case 0xA1: n = "오른쪽 Shift"; break;
                        case 0xA2: n = "왼쪽 Ctrl"; break;
                        case 0xA3: n = "오른쪽 Ctrl"; break;
                        case 0xA4: n = "왼쪽 Alt"; break;
                        case 0xA5: n = "오른쪽 Alt"; break;
                        case 0x5B: n = "왼쪽 Win"; break;
                        case 0x5C: n = "오른쪽 Win"; break;
                        default: n = "키 " + Vk; break;
                    }
                    return n + " 두 번";
                }
                if (Kind == 2) return TrayApp.HotkeyText(Mods, Vk);
                return "(없음)";
            }
        }
    }

    // 노트북 역할: 연결 코드로 저장해 둔 데스크탑 하나 (만든 뒤에는 바꾸지 않는다)
    sealed class Peer
    {
        public readonly string Name;         // 연결 코드의 첫 주소에서 딴 이름 (예: MYPC)
        public readonly List<string> Hosts;
        public readonly int Port;
        public readonly byte[] Key;

        public Peer(List<string> hosts, int port, byte[] key)
        {
            Hosts = hosts; Port = port; Key = key;
            string first = hosts.Count > 0 ? hosts[0] : "";
            Name = first.EndsWith(".local") ? first.Substring(0, first.Length - 6) : first;
        }

        public bool Valid { get { return Hosts.Count > 0 && Hosts[0].Length > 0 && Port > 0 && Port < 65536 && Key.Length == 32; } }
    }

    sealed class Config
    {
        public string FilePath;
        public string Role = "desktop";    // desktop(입력을 받는 쪽) | laptop(키보드를 빌려주는 쪽)
        public int Port = 24900;
        public byte[] Key;
        public uint PmHotkeyMods = 3;      // Ctrl+Alt
        public uint PmHotkeyVk = 0x4D;     // M

        // 노트북 역할: 접속할 데스크탑(최대 3대)과 단축키.
        // 목록은 고치지 않고 통째로 바꿔 끼운다 (접속 스레드가 읽는다).
        public const int MaxPeers = 3;
        public volatile List<Peer> Peers = new List<Peer>();
        public volatile int PeerSelected = -1;   // 이 순번의 데스크탑에만 붙는다. -1 이면 저장된 데스크탑을 차례로 찾는다
        public bool LinkPointer;
        public bool ShowBadge = true;
        public bool KbFollow = true;       // 노트북 역할: 키보드가 데스크탑 마우스를 따라간다
        // 데스크탑 역할: 마우스를 화면 끝으로 넘기면 노트북으로 이동
        public bool EdgeEnabled;
        public int EdgeMonitor;            // Screen.AllScreens 의 순번
        public int EdgeSide = 1;           // 노트북이 그 모니터의 어느 쪽에 있는지: 0 왼쪽, 1 오른쪽, 2 위, 3 아래
        public bool PmKeyboard = true;     // 마우스가 노트북에 가 있는 동안 이 PC 의 키보드도 노트북으로      // 전환되어 있는 동안 화면 구석에 상태 표시
        // 추가 기능
        public bool CapsMigrated;          // 한/A(Caps Lock) 키의 기본값을 한/영으로 바꾸는 일을 이미 했는지
        public bool Clipboard = true;      // 입력이 넘어갈 때 클립보드도 넘긴다
        public bool LockTogether = true;   // 화면을 잠그면 상대 기기도 잠근다
        public bool KeepAwake = true;      // 입력을 보내는 동안 잠들지 않는다
        public bool ReceiveFiles = true;   // 상대 기기가 보낸 파일을 다운로드 폴더에 받는다
        public List<string> ShortcutsOff = new List<string>();        // 데스크탑 역할: 끈 맥 단축키 변환 (MacShortcut.Id)
        public string[] LaptopModifiers = { "ctrl", "alt", "win" };   // 노트북 역할: 데스크탑 키보드의 Ctrl, Alt, Win 이 될 키
        public Hotkey[] LaptopHotkeys =
        {
            new Hotkey(1, 0xA3, 0),   // 키보드 -> 데스크탑: 오른쪽 Ctrl 두 번
            new Hotkey(2, 0x4D, 3),   // 트랙패드 -> 데스크탑: Ctrl+Alt+M
            new Hotkey(2, 0x50, 3)    // 데스크탑 마우스 -> 노트북: Ctrl+Alt+P
        };

        public bool IsLaptop { get { return Role == "laptop"; } }
        public bool Paired { get { return Peers.Count > 0; } }

        // 접속을 시도할 곳들 (데스크탑, 주소). 데스크탑을 골라 두었으면 그것만, 아니면 저장된 것을 모두 차례로.
        public List<KeyValuePair<Peer, string>> Targets()
        {
            List<Peer> peers = Peers;
            int sel = PeerSelected;
            List<KeyValuePair<Peer, string>> list = new List<KeyValuePair<Peer, string>>();
            for (int i = 0; i < peers.Count; i++)
            {
                if (sel >= 0 && sel < peers.Count && sel != i) continue;
                foreach (string h in peers[i].Hosts) list.Add(new KeyValuePair<Peer, string>(peers[i], h));
            }
            return list;
        }

        public void RemovePeer(int index)
        {
            List<Peer> peers = new List<Peer>(Peers);
            if (index < 0 || index >= peers.Count) return;
            peers.RemoveAt(index);
            int sel = PeerSelected;
            PeerSelected = sel == index ? -1 : sel > index ? sel - 1 : sel;
            Peers = peers;
            Save();
        }
        public Dictionary<string, string> Modifiers = DefaultModifiers();

        public static Dictionary<string, string> DefaultModifiers()
        {
            Dictionary<string, string> m = new Dictionary<string, string>();
            m["lcmd"] = "lctrl";
            m["rcmd"] = "rctrl";
            m["lopt"] = "lalt";
            m["ropt"] = "hangul";
            m["lctrl"] = "lwin";
            m["rctrl"] = "rctrl";
            m["lshift"] = "lshift";
            m["rshift"] = "rshift";
            m["caps"] = "hangul";   // 맥북의 한/A 키
            return m;
        }

        public static Config LoadOrCreate(string path)
        {
            Config c = new Config();
            c.FilePath = path;
            if (!File.Exists(path))
            {
                c.Key = new byte[32];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(c.Key);
                c.CapsMigrated = true;
                c.Save();
                return c;
            }

            Dictionary<string, object> o = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
            if (o.ContainsKey("port")) c.Port = Convert.ToInt32(o["port"]);
            c.Key = Unhex(Convert.ToString(o["key"]));
            if (c.Key.Length != 32) throw new Exception("config.json 의 key 는 64자리 16진수여야 합니다.");
            if (o.ContainsKey("pc_mouse_hotkey_mods")) c.PmHotkeyMods = Convert.ToUInt32(o["pc_mouse_hotkey_mods"]);
            if (o.ContainsKey("pc_mouse_hotkey_vk")) c.PmHotkeyVk = Convert.ToUInt32(o["pc_mouse_hotkey_vk"]);
            if (o.ContainsKey("role") && Convert.ToString(o["role"]) == "laptop") c.Role = "laptop";
            List<Peer> peers = new List<Peer>();
            if (o.ContainsKey("peers"))
            {
                IList list = o["peers"] as IList;
                for (int i = 0; list != null && i < list.Count && peers.Count < MaxPeers; i++)
                {
                    Dictionary<string, object> po = list[i] as Dictionary<string, object>;
                    if (po == null || !po.ContainsKey("hosts") || !po.ContainsKey("port") || !po.ContainsKey("key")) continue;
                    List<string> hosts = new List<string>();
                    IList hl = po["hosts"] as IList;
                    if (hl != null) foreach (object h in hl) hosts.Add(Convert.ToString(h));
                    Peer peer = new Peer(hosts, Convert.ToInt32(po["port"]), Unhex(Convert.ToString(po["key"])));
                    if (peer.Valid) peers.Add(peer);
                }
            }
            else if (o.ContainsKey("peer_hosts") && o.ContainsKey("peer_key"))
            {
                // 데스크탑을 하나만 저장하던 예전 설정
                List<string> hosts = new List<string>();
                IList hl = o["peer_hosts"] as IList;
                if (hl != null) foreach (object h in hl) hosts.Add(Convert.ToString(h));
                Peer peer = new Peer(hosts, o.ContainsKey("peer_port") ? Convert.ToInt32(o["peer_port"]) : 24900, Unhex(Convert.ToString(o["peer_key"])));
                if (peer.Valid) peers.Add(peer);
            }
            c.Peers = peers;
            if (o.ContainsKey("peer_selected"))
            {
                int sel = Convert.ToInt32(o["peer_selected"]);
                if (sel >= 0 && sel < peers.Count) c.PeerSelected = sel;
            }
            if (o.ContainsKey("link_pointer")) c.LinkPointer = Convert.ToBoolean(o["link_pointer"]);
            if (o.ContainsKey("show_badge")) c.ShowBadge = Convert.ToBoolean(o["show_badge"]);
            if (o.ContainsKey("kb_follow")) c.KbFollow = Convert.ToBoolean(o["kb_follow"]);
            if (o.ContainsKey("edge_enabled")) c.EdgeEnabled = Convert.ToBoolean(o["edge_enabled"]);
            if (o.ContainsKey("edge_monitor")) c.EdgeMonitor = Math.Max(0, Convert.ToInt32(o["edge_monitor"]));
            if (o.ContainsKey("edge_side")) c.EdgeSide = Math.Min(3, Math.Max(0, Convert.ToInt32(o["edge_side"])));
            if (o.ContainsKey("pm_keyboard")) c.PmKeyboard = Convert.ToBoolean(o["pm_keyboard"]);
            if (o.ContainsKey("clipboard")) c.Clipboard = Convert.ToBoolean(o["clipboard"]);
            if (o.ContainsKey("lock_together")) c.LockTogether = Convert.ToBoolean(o["lock_together"]);
            if (o.ContainsKey("keep_awake")) c.KeepAwake = Convert.ToBoolean(o["keep_awake"]);
            if (o.ContainsKey("receive_files")) c.ReceiveFiles = Convert.ToBoolean(o["receive_files"]);
            if (o.ContainsKey("shortcuts_off"))
            {
                IList off = o["shortcuts_off"] as IList;
                if (off != null) foreach (object id in off) c.ShortcutsOff.Add(Convert.ToString(id));
            }
            if (o.ContainsKey("laptop_modifiers"))
            {
                IList mods = o["laptop_modifiers"] as IList;
                for (int i = 0; mods != null && mods.Count == 3 && i < 3; i++)
                {
                    string v = Convert.ToString(mods[i]);
                    if (v == "ctrl" || v == "alt" || v == "win") c.LaptopModifiers[i] = v;
                }
            }
            if (o.ContainsKey("laptop_hotkeys"))
            {
                IList list = o["laptop_hotkeys"] as IList;
                for (int i = 0; list != null && i < list.Count && i < c.LaptopHotkeys.Length; i++)
                {
                    IList h = list[i] as IList;
                    if (h != null && h.Count == 3)
                        c.LaptopHotkeys[i] = new Hotkey(Convert.ToInt32(h[0]), Convert.ToUInt32(h[1]), Convert.ToUInt32(h[2]));
                }
            }
            if (o.ContainsKey("modifiers"))
            {
                Dictionary<string, object> m = o["modifiers"] as Dictionary<string, object>;
                if (m != null)
                    foreach (KeyValuePair<string, object> kv in m)
                        c.Modifiers[kv.Key.ToLowerInvariant()] = Convert.ToString(kv.Value).ToLowerInvariant();
            }
            if (!c.Modifiers.ContainsKey("caps")) c.Modifiers["caps"] = "caps";   // 항목이 없는 설정 파일
            if (o.ContainsKey("caps_migrated")) c.CapsMigrated = Convert.ToBoolean(o["caps_migrated"]);
            if (!c.CapsMigrated)
            {
                // 예전에는 맥북의 한/A(Caps Lock) 키가 PC 에서 Caps Lock 이었다. 한 번만 한/영으로 바꿔 준다
                // (트레이 메뉴의 '맥 단축키 변환'에서 되돌릴 수 있다).
                if (c.Modifiers.ContainsKey("caps") && c.Modifiers["caps"] == "caps") c.Modifiers["caps"] = "hangul";
                c.CapsMigrated = true;
                try { c.Save(); } catch { }
            }
            return c;
        }

        public void Save()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\r\n");
            sb.Append("  \"port\": " + Port + ",\r\n");
            sb.Append("  \"key\": \"" + Hex(Key) + "\",\r\n");
            sb.Append("  \"pc_mouse_hotkey_mods\": " + PmHotkeyMods + ",\r\n");
            sb.Append("  \"pc_mouse_hotkey_vk\": " + PmHotkeyVk + ",\r\n");
            sb.Append("  \"role\": \"" + Role + "\",\r\n");
            List<Peer> peers = Peers;
            sb.Append("  \"peers\": [");
            for (int n = 0; n < peers.Count; n++)
                sb.Append((n > 0 ? ", " : "") + "{\"hosts\": [" + Quoted(peers[n].Hosts) + "], \"port\": " + peers[n].Port + ", \"key\": \"" + Hex(peers[n].Key) + "\"}");
            sb.Append("],\r\n");
            sb.Append("  \"peer_selected\": " + PeerSelected + ",\r\n");
            // 예전 버전으로 되돌려도 첫 번째 데스크탑과는 계속 연결되도록 예전 자리에도 적어 둔다
            sb.Append("  \"peer_hosts\": [" + (peers.Count > 0 ? Quoted(peers[0].Hosts) : "") + "],\r\n");
            sb.Append("  \"peer_port\": " + (peers.Count > 0 ? peers[0].Port : 24900) + ",\r\n");
            sb.Append("  \"peer_key\": \"" + (peers.Count > 0 ? Hex(peers[0].Key) : "") + "\",\r\n");
            sb.Append("  \"link_pointer\": " + (LinkPointer ? "true" : "false") + ",\r\n");
            sb.Append("  \"show_badge\": " + (ShowBadge ? "true" : "false") + ",\r\n");
            sb.Append("  \"kb_follow\": " + (KbFollow ? "true" : "false") + ",\r\n");
            sb.Append("  \"edge_enabled\": " + (EdgeEnabled ? "true" : "false") + ",\r\n");
            sb.Append("  \"edge_monitor\": " + EdgeMonitor + ",\r\n");
            sb.Append("  \"edge_side\": " + EdgeSide + ",\r\n");
            sb.Append("  \"pm_keyboard\": " + (PmKeyboard ? "true" : "false") + ",\r\n");
            sb.Append("  \"caps_migrated\": " + (CapsMigrated ? "true" : "false") + ",\r\n");
            sb.Append("  \"clipboard\": " + (Clipboard ? "true" : "false") + ",\r\n");
            sb.Append("  \"lock_together\": " + (LockTogether ? "true" : "false") + ",\r\n");
            sb.Append("  \"keep_awake\": " + (KeepAwake ? "true" : "false") + ",\r\n");
            sb.Append("  \"receive_files\": " + (ReceiveFiles ? "true" : "false") + ",\r\n");
            sb.Append("  \"shortcuts_off\": [");
            for (int n = 0; n < ShortcutsOff.Count; n++) sb.Append((n > 0 ? ", " : "") + "\"" + ShortcutsOff[n] + "\"");
            sb.Append("],\r\n");
            sb.Append("  \"laptop_modifiers\": [\"" + string.Join("\", \"", LaptopModifiers) + "\"],\r\n");
            sb.Append("  \"laptop_hotkeys\": [");
            for (int n = 0; n < LaptopHotkeys.Length; n++)
                sb.Append((n > 0 ? ", " : "") + "[" + LaptopHotkeys[n].Kind + ", " + LaptopHotkeys[n].Vk + ", " + LaptopHotkeys[n].Mods + "]");
            sb.Append("],\r\n");
            sb.Append("  \"modifiers\": {\r\n");
            int i = 0;
            foreach (KeyValuePair<string, string> kv in Modifiers)
            {
                i++;
                sb.Append("    \"" + kv.Key + "\": \"" + kv.Value + "\"" + (i < Modifiers.Count ? "," : "") + "\r\n");
            }
            sb.Append("  }\r\n}\r\n");
            File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
        }

        // 맥북 앱에 붙여 넣는 연결 코드: 이 PC 의 주소·포트·암호화 키
        public string PairingCode()
        {
            List<string> hosts = new List<string>();
            hosts.Add(Environment.MachineName + ".local");
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    IPInterfaceProperties props = ni.GetIPProperties();
                    if (props.GatewayAddresses.Count == 0) continue; // 가상 어댑터 제외
                    foreach (UnicastIPAddressInformation a in props.UnicastAddresses)
                        if (a.Address.AddressFamily == AddressFamily.InterNetwork) hosts.Add(a.Address.ToString());
                }
            }
            catch { }

            StringBuilder sb = new StringBuilder();
            sb.Append("{\"h\":[");
            for (int i = 0; i < hosts.Count; i++) sb.Append((i > 0 ? "," : "") + "\"" + hosts[i] + "\"");
            sb.Append("],\"p\":" + Port + ",\"k\":\"" + Hex(Key) + "\"}");
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(sb.ToString()));
            return "KBS1-" + b64.Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        static string Quoted(List<string> items)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < items.Count; i++) sb.Append((i > 0 ? ", " : "") + "\"" + items[i] + "\"");
            return sb.ToString();
        }

        // 데스크탑에서 복사한 연결 코드를 적용한다 (노트북 역할).
        // 이미 저장된 데스크탑의 코드면 주소만 고치고, 새 데스크탑이면 추가한다 (3대까지).
        // 돌려주는 값: 0 연결 코드가 아님, 1 추가함, 2 주소를 고침, 3 자리가 없음
        public int ApplyPairingCode(string raw)
        {
            try
            {
                string code = (raw ?? "").Trim();
                if (!code.StartsWith("KBS1-")) return 0;
                string b64 = code.Substring(5).Replace('-', '+').Replace('_', '/');
                while (b64.Length % 4 != 0) b64 += "=";
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                Dictionary<string, object> o = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                IList hosts = o["h"] as IList;
                byte[] key = Unhex(Convert.ToString(o["k"]));
                int port = Convert.ToInt32(o["p"]);
                if (hosts == null || hosts.Count == 0 || key.Length != 32 || port <= 0 || port > 65535) return 0;
                List<string> list = new List<string>();
                foreach (object h in hosts) list.Add(Convert.ToString(h));
                Peer peer = new Peer(list, port, key);
                if (!peer.Valid) return 0;
                List<Peer> peers = new List<Peer>(Peers);
                int found = peers.FindIndex(delegate(Peer p) { return Hex(p.Key) == Hex(key); });
                if (found < 0 && peers.Count >= MaxPeers) return 3;
                if (found >= 0) peers[found] = peer; else peers.Add(peer);
                Peers = peers;
                Save();
                return found >= 0 ? 2 : 1;
            }
            catch { return 0; }
        }

        public static string Hex(byte[] b)
        {
            StringBuilder sb = new StringBuilder();
            foreach (byte x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        static byte[] Unhex(string s)
        {
            s = s.Trim();
            byte[] b = new byte[s.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
            return b;
        }
    }

    // 맥 키코드 -> Windows 입력. 값: 스캔코드 | 0x100(확장키) 또는 0x1000 | 가상키(VK)
    static class KeyMap
    {
        public const int Ext = 0x100;
        public const int Vk = 0x1000;

        static readonly Dictionary<int, int> Keys = new Dictionary<int, int>();
        static volatile Dictionary<int, int> Mods = new Dictionary<int, int>();   // 설정이 바뀌면 통째로 바꿔 끼운다

        static readonly Dictionary<string, int> MacModifier = new Dictionary<string, int>
        {
            { "lcmd", 55 }, { "rcmd", 54 }, { "lopt", 58 }, { "ropt", 61 }, { "lctrl", 59 },
            { "rctrl", 62 }, { "lshift", 56 }, { "rshift", 60 }, { "caps", 57 }
        };

        static readonly Dictionary<string, int> Target = new Dictionary<string, int>
        {
            { "lctrl", 0x1D }, { "rctrl", 0x1D | Ext }, { "lalt", 0x38 }, { "ralt", 0x38 | Ext },
            { "lwin", 0x5B | Ext }, { "rwin", 0x5C | Ext }, { "lshift", 0x2A }, { "rshift", 0x36 },
            { "caps", 0x3A }, { "hangul", Vk | 0x15 }, { "hanja", Vk | 0x19 }, { "none", 0 }
        };

        static KeyMap()
        {
            int[] t =
            {
                0, 0x1E, 1, 0x1F, 2, 0x20, 3, 0x21, 4, 0x23, 5, 0x22, 6, 0x2C, 7, 0x2D, 8, 0x2E, 9, 0x2F,
                11, 0x30, 12, 0x10, 13, 0x11, 14, 0x12, 15, 0x13, 16, 0x15, 17, 0x14,
                18, 0x02, 19, 0x03, 20, 0x04, 21, 0x05, 22, 0x07, 23, 0x06, 24, 0x0D, 25, 0x0A, 26, 0x08,
                27, 0x0C, 28, 0x09, 29, 0x0B, 30, 0x1B, 31, 0x18, 32, 0x16, 33, 0x1A, 34, 0x17, 35, 0x19,
                36, 0x1C, 37, 0x26, 38, 0x24, 39, 0x28, 40, 0x25, 41, 0x27, 42, 0x2B, 43, 0x33, 44, 0x35,
                45, 0x31, 46, 0x32, 47, 0x34, 48, 0x0F, 49, 0x39, 50, 0x29, 51, 0x0E, 53, 0x01,
                10, 0x29, // ISO 키보드의 § 키
                // 기능 키
                122, 0x3B, 120, 0x3C, 99, 0x3D, 118, 0x3E, 96, 0x3F, 97, 0x40, 98, 0x41, 100, 0x42,
                101, 0x43, 109, 0x44, 103, 0x57, 111, 0x58, 105, 0x64, 107, 0x65, 113, 0x66,
                // 방향·편집 키
                123, 0x4B | Ext, 124, 0x4D | Ext, 125, 0x50 | Ext, 126, 0x48 | Ext,
                115, 0x47 | Ext, 119, 0x4F | Ext, 116, 0x49 | Ext, 121, 0x51 | Ext,
                114, 0x52 | Ext, 117, 0x53 | Ext,
                // 숫자 패드
                82, 0x52, 83, 0x4F, 84, 0x50, 85, 0x51, 86, 0x4B, 87, 0x4C, 88, 0x4D, 89, 0x47, 91, 0x48,
                92, 0x49, 65, 0x53, 67, 0x37, 69, 0x4E, 78, 0x4A, 75, 0x35 | Ext, 76, 0x1C | Ext, 71, 0x45,
                // 음량·재생 키 (맥북이 0x300 + 종류로 보낸다): 음량 올림·내림, 음소거, 재생/일시정지, 다음, 이전, 빨리 감기, 되감기
                0x300, Vk | 0xAF, 0x301, Vk | 0xAE, 0x307, Vk | 0xAD, 0x310, Vk | 0xB3,
                0x311, Vk | 0xB0, 0x312, Vk | 0xB1, 0x313, Vk | 0xB0, 0x314, Vk | 0xB1
            };
            for (int i = 0; i < t.Length; i += 2) Keys[t[i]] = t[i + 1];
        }

        public static void Configure(Dictionary<string, string> modifiers)
        {
            Dictionary<int, int> map = new Dictionary<int, int>();
            foreach (KeyValuePair<string, string> kv in modifiers)
            {
                int mac, target;
                if (!MacModifier.TryGetValue(kv.Key, out mac)) { Log.Write("알 수 없는 수정 키: " + kv.Key); continue; }
                if (!Target.TryGetValue(kv.Value, out target)) { Log.Write("알 수 없는 대상 키: " + kv.Value); continue; }
                map[mac] = target;
            }
            Mods = map;
        }

        public static int Lookup(int macCode)
        {
            int v;
            if (Mods.TryGetValue(macCode, out v)) return v;
            if (Keys.TryGetValue(macCode, out v)) return v;
            return 0;
        }
    }

    // 맥의 단축키를 Windows 에서 같은 일을 하는 키로 바꾼다 (맥북 키보드 -> PC).
    // 수정 키 설정(modifiers)과 관계없이 맥북에서 실제로 누른 키를 기준으로 한다.
    sealed class MacShortcut
    {
        public readonly string Id, Title;   // 같은 Id 는 트레이 메뉴에서 한 항목으로 켜고 끈다
        public readonly int Mods;           // 꼭 눌려 있어야 하는 맥 수정 키
        public readonly int Optional;       // 함께 눌려 있어도 되는 수정 키 (그대로 둔다. 예: 선택을 위한 Shift)
        public readonly int Key;            // 맥 키코드
        public readonly int Kind;           // 0 키 조합을 대신 누른다, 1 수정 키를 바꿔 누른 채로 둔다, 2 화면 잠금
        public readonly bool Repeat;        // 누르고 있으면 반복한다
        public readonly int[] Out;          // 대신 누를 키 (스캔코드 | Ext)

        public MacShortcut(string id, string title, int mods, int optional, int key, int kind, bool repeat, params int[] output)
        {
            Id = id; Title = title; Mods = mods; Optional = optional; Key = key; Kind = kind; Repeat = repeat; Out = output;
        }
    }

    static class MacShortcuts
    {
        public const int Cmd = 1, Shift = 2, Opt = 4, Ctrl = 8;
        const int E = KeyMap.Ext, LCtrl = 0x1D, LAlt = 0x38, LShift = 0x2A, LWin = 0x5B | E;

        public static readonly MacShortcut[] All =
        {
            new MacShortcut("shot_full", "⌘⇧3 → PrtSc (전체 화면 캡처)", Cmd | Shift, 0, 20, 0, false, 0x37 | E),
            new MacShortcut("shot_area", "⌘⇧4 / ⌘⇧5 → Win+Shift+S (영역 캡처)", Cmd | Shift, 0, 21, 0, false, LWin, LShift, 0x1F),
            new MacShortcut("app_switch", "⌘Tab → Alt+Tab (창 전환)", Cmd, Shift, 48, 1, false, LAlt),
            new MacShortcut("search", "⌘Space → Win (시작 메뉴·검색)", Cmd, 0, 49, 0, false, LWin),
            new MacShortcut("close", "⌘Q → Alt+F4 (프로그램 닫기)", Cmd, 0, 12, 0, false, LAlt, 0x3E),
            new MacShortcut("line", "⌘←/→ → Home/End (줄 처음·끝)", Cmd, Shift, 123, 0, false, 0x47 | E),
            new MacShortcut("line", "⌘←/→ → Home/End (줄 처음·끝)", Cmd, Shift, 124, 0, false, 0x4F | E),
            new MacShortcut("doc", "⌘↑/↓ → Ctrl+Home/End (문서 처음·끝)", Cmd, Shift, 126, 0, false, LCtrl, 0x47 | E),
            new MacShortcut("doc", "⌘↑/↓ → Ctrl+Home/End (문서 처음·끝)", Cmd, Shift, 125, 0, false, LCtrl, 0x4F | E),
            new MacShortcut("word", "⌥←/→ → Ctrl+←/→ (단어 단위 이동)", Opt, Shift, 123, 0, true, LCtrl, 0x4B | E),
            new MacShortcut("word", "⌥←/→ → Ctrl+←/→ (단어 단위 이동)", Opt, Shift, 124, 0, true, LCtrl, 0x4D | E),
            new MacShortcut("word_delete", "⌥Delete → Ctrl+Backspace/Delete (단어 지우기)", Opt, 0, 51, 0, true, LCtrl, 0x0E),
            new MacShortcut("word_delete", "⌥Delete → Ctrl+Backspace/Delete (단어 지우기)", Opt, 0, 117, 0, true, LCtrl, 0x53 | E), // ⌥ + Fn+Delete: 뒤 단어
            new MacShortcut("lock", "⌃⌘Q → 화면 잠금", Ctrl | Cmd, 0, 12, 2, false),
            new MacShortcut("shot_area", "⌘⇧4 / ⌘⇧5 → Win+Shift+S (영역 캡처)", Cmd | Shift, 0, 23, 0, false, LWin, LShift, 0x1F), // ⌘⇧5 도 같은 화면
            new MacShortcut("redo", "⌘⇧Z → Ctrl+Y (다시 실행)", Cmd | Shift, 0, 6, 0, true, LCtrl, 0x15),
            new MacShortcut("minimize", "⌘M / ⌘H → Win+↓ (창 최소화)", Cmd, 0, 46, 0, false, LWin, 0x50 | E),
            new MacShortcut("minimize", "⌘M / ⌘H → Win+↓ (창 최소화)", Cmd, 0, 4, 0, false, LWin, 0x50 | E),
            new MacShortcut("history", "⌘[ / ⌘] → Alt+←/→ (뒤로·앞으로)", Cmd, 0, 33, 0, false, LAlt, 0x4B | E),
            new MacShortcut("history", "⌘[ / ⌘] → Alt+←/→ (뒤로·앞으로)", Cmd, 0, 30, 0, false, LAlt, 0x4D | E),
            new MacShortcut("tabs", "⌘⇧[ ] / ⌘⌥←→ → Ctrl+PageUp/Down (탭 이동)", Cmd | Shift, 0, 33, 0, true, LCtrl, 0x49 | E),
            new MacShortcut("tabs", "⌘⇧[ ] / ⌘⌥←→ → Ctrl+PageUp/Down (탭 이동)", Cmd | Shift, 0, 30, 0, true, LCtrl, 0x51 | E),
            new MacShortcut("tabs", "⌘⇧[ ] / ⌘⌥←→ → Ctrl+PageUp/Down (탭 이동)", Cmd | Opt, 0, 123, 0, true, LCtrl, 0x49 | E),
            new MacShortcut("tabs", "⌘⇧[ ] / ⌘⌥←→ → Ctrl+PageUp/Down (탭 이동)", Cmd | Opt, 0, 124, 0, true, LCtrl, 0x51 | E),
            new MacShortcut("trash", "⌘Delete → Delete (파일 삭제)", Cmd, 0, 51, 0, false, 0x53 | E),
            new MacShortcut("cancel", "⌘. → Esc (취소)", Cmd, 0, 47, 0, false, 0x01),
            new MacShortcut("mission", "⌃↑ → Win+Tab (작업 보기)", Ctrl, 0, 126, 0, false, LWin, 0x0F),
            new MacShortcut("spaces", "⌃←/→ → Ctrl+Win+←/→ (가상 데스크톱 전환)", Ctrl, 0, 123, 0, false, LCtrl, LWin, 0x4B | E),
            new MacShortcut("spaces", "⌃←/→ → Ctrl+Win+←/→ (가상 데스크톱 전환)", Ctrl, 0, 124, 0, false, LCtrl, LWin, 0x4D | E),
            new MacShortcut("hangul", "⌃Space → 한/영 (입력 언어 전환)", Ctrl, 0, 49, 0, false, KeyMap.Vk | 0x15),
            new MacShortcut("emoji", "⌃⌘Space → Win+. (이모지)", Ctrl | Cmd, 0, 49, 0, false, LWin, 0x34),
            new MacShortcut("fullscreen", "⌃⌘F → F11 (전체 화면)", Ctrl | Cmd, 0, 3, 0, false, 0x57),
            new MacShortcut("taskmgr", "⌘⌥Esc → Ctrl+Shift+Esc (작업 관리자)", Cmd | Opt, 0, 53, 0, false, LCtrl, LShift, 0x01),
            new MacShortcut("devtools", "⌘⌥I / ⌘⌥J → Ctrl+Shift+I/J (개발자 도구)", Cmd | Opt, 0, 34, 0, false, LCtrl, LShift, 0x17),
            new MacShortcut("devtools", "⌘⌥I / ⌘⌥J → Ctrl+Shift+I/J (개발자 도구)", Cmd | Opt, 0, 38, 0, false, LCtrl, LShift, 0x24)
        };

        // 끈 항목. 설정이 바뀌면 통째로 바꿔 끼운다 (수신 스레드가 읽는다)
        static volatile HashSet<string> off = new HashSet<string>();

        public static void SetOff(IEnumerable<string> ids) { off = new HashSet<string>(ids); }

        // 지금 눌려 있는 맥 수정 키(mask)와 키에 해당하는 변환
        public static MacShortcut Find(int mask, int key)
        {
            HashSet<string> disabled = off;
            foreach (MacShortcut sc in All)
                if (sc.Key == key && (mask & ~sc.Optional) == sc.Mods && !disabled.Contains(sc.Id)) return sc;
            return null;
        }
    }

    // 맥북에서 받은 키·마우스 입력을 이 PC 에 넣는다
    static class Injector
    {
        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Explicit)]
        struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct INPUT { public uint type; public InputUnion U; }

        [DllImport("user32.dll", SetLastError = true)]
        static extern uint SendInput(uint n, INPUT[] inputs, int size);

        const uint KEYEVENTF_EXTENDEDKEY = 1, KEYEVENTF_KEYUP = 2, KEYEVENTF_SCANCODE = 8;
        const uint MOUSEEVENTF_MOVE = 0x1, MOUSEEVENTF_WHEEL = 0x800, MOUSEEVENTF_HWHEEL = 0x1000;
        static readonly uint[] ButtonDown = { 0x2, 0x8, 0x20, 0x80, 0x80 };
        static readonly uint[] ButtonUp = { 0x4, 0x10, 0x40, 0x100, 0x100 };

        static readonly object Gate = new object();
        static readonly HashSet<int> Down = new HashSet<int>();
        static readonly HashSet<int> ButtonsDown = new HashSet<int>();
        static DateTime lastTap = DateTime.MinValue;

        static void Send(int code, bool down)
        {
            INPUT[] inp = new INPUT[1];
            inp[0].type = 1;
            if ((code & KeyMap.Vk) != 0)
            {
                inp[0].U.ki.wVk = (ushort)(code & 0xFF);
                inp[0].U.ki.dwFlags = down ? 0 : KEYEVENTF_KEYUP;
            }
            else
            {
                inp[0].U.ki.wScan = (ushort)(code & 0xFF);
                inp[0].U.ki.dwFlags = KEYEVENTF_SCANCODE
                    | ((code & KeyMap.Ext) != 0 ? KEYEVENTF_EXTENDEDKEY : 0)
                    | (down ? 0 : KEYEVENTF_KEYUP);
            }
            if (SendInput(1, inp, Marshal.SizeOf(typeof(INPUT))) == 0)
                Log.Write("SendInput 실패 (관리자 권한 창이 앞에 있으면 입력이 막힙니다). 오류 " + Marshal.GetLastWin32Error());
        }

        static void SendMouse(uint flags, int dx, int dy, int data)
        {
            INPUT[] inp = new INPUT[1];
            inp[0].type = 0;
            inp[0].U.mi.dx = dx;
            inp[0].U.mi.dy = dy;
            inp[0].U.mi.mouseData = unchecked((uint)data);
            inp[0].U.mi.dwFlags = flags;
            SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
        }

        // ---- 맥 단축키 변환 (MacShortcuts)
        static readonly HashSet<int> MacMods = new HashSet<int>();    // 눌려 있는 맥 수정 키 (맥 키코드)
        static readonly HashSet<int> ChordKeys = new HashSet<int>();  // 다른 키 조합으로 바꿔 보낸 키 (떼는 신호는 버린다)
        static int swapOut;    // 바꿔 누른 채로 둔 수정 키 (⌘Tab 의 Alt). 0 이면 없음
        static int swapMods;   // 그 키를 누르고 있게 하는 맥 수정 키. 떼면 함께 뗀다

        static int MacModBit(int macCode)
        {
            switch (macCode)
            {
                case 54: case 55: return MacShortcuts.Cmd;
                case 56: case 60: return MacShortcuts.Shift;
                case 58: case 61: return MacShortcuts.Opt;
                case 59: case 62: return MacShortcuts.Ctrl;
                default: return 0;
            }
        }

        static int MacModMask()
        {
            int mask = 0;
            foreach (int m in MacMods) mask |= MacModBit(m);
            return mask;
        }

        static bool IsAltOrWin(int code)
        {
            int c = code & ~KeyMap.Ext;
            return (code & KeyMap.Vk) == 0 && (c == 0x38 || c == 0x5B || c == 0x5C);
        }

        static bool IsModifierCode(int code)
        {
            int c = code & ~KeyMap.Ext;
            return (code & KeyMap.Vk) == 0 && (c == 0x1D || c == 0x2A || c == 0x36 || IsAltOrWin(code));
        }

        // Alt 나 Win 을 다른 키 없이 눌렀다 떼면 메뉴나 시작 메뉴가 열린다. 아무 일도 하지 않는 키를 사이에 끼워 막는다.
        static void Mask()
        {
            Send(KeyMap.Vk | 0xE8, true);
            Send(KeyMap.Vk | 0xE8, false);
        }

        // 단축키에 쓰인 맥 수정 키가 PC 에 눌러 둔 키를 잠시 뗀다. 뗀 키들을 돌려준다.
        static List<int> Lift(MacShortcut sc, bool forget)
        {
            List<int> lifted = new List<int>();
            foreach (int m in MacMods)
            {
                if ((MacModBit(m) & sc.Mods) == 0) continue;
                int held = KeyMap.Lookup(m);
                if (!IsModifierCode(held) || !Down.Contains(held) || lifted.Contains(held)) continue;
                if (IsAltOrWin(held)) Mask();
                Send(held, false);
                lifted.Add(held);
            }
            if (forget) foreach (int c in lifted) Down.Remove(c); // 나중에 오는 '뗌'은 누른 적 없는 키로 보고 무시된다
            return lifted;
        }

        // 단축키 때문에 PC 에서 떼어 두었지만 맥북에서는 아직 누르고 있는 수정 키
        static readonly List<int> Pending = new List<int>();

        static void Chord(MacShortcut sc)
        {
            // 글자를 다루는 단축키(줄·단어 이동)는 맥북에서 수정 키를 아직 누르고 있으므로 끝난 뒤 다시 눌러 둔다
            // (⌘⇧← 로 선택한 뒤 ⌘ 을 누른 채 C 를 누르는 경우).
            // 캡처·검색·닫기처럼 다른 화면을 띄우는 단축키는 다시 누르지 않는다: 새로 뜬 화면에 Ctrl·Shift 가
            // 눌린 채로 전달되면 그 화면의 Esc 같은 키가 다르게 동작할 수 있다.
            bool restore = sc.Repeat || sc.Optional != 0;
            List<int> lifted = Lift(sc, !restore);
            foreach (int c in sc.Out) Send(c, true);
            for (int i = sc.Out.Length - 1; i >= 0; i--) Send(sc.Out[i], false);
            if (!restore)
            {
                // 맥북에서 수정 키를 계속 누른 채 다음 키를 누르면(⌘ 을 누른 채 캡처하고 바로 V) 그때 다시 눌러 준다
                Pending.Clear();
                Pending.AddRange(lifted);
                return;
            }
            bool mask = false;
            foreach (int c in lifted) { Send(c, true); mask |= IsAltOrWin(c); }
            if (mask) Mask();
        }

        // 맥 단축키면 Windows 의 키로 바꿔 넣는다. true 를 돌려주면 이 키는 여기서 끝난다. (Gate 를 잡고 호출)
        static bool Translate(int macCode, bool down)
        {
            if (IsMacModifier(macCode))
            {
                if (down) MacMods.Add(macCode); else MacMods.Remove(macCode);
                Pending.Remove(KeyMap.Lookup(macCode));   // 뗐거나 새로 눌렀으면 더 챙길 필요가 없다
                if (swapOut != 0 && (MacModMask() & swapMods) != swapMods)
                {
                    Send(swapOut, false);
                    swapOut = 0;
                }
                return false;
            }
            if (!down) return ChordKeys.Remove(macCode);

            MacShortcut sc = MacShortcuts.Find(MacModMask(), macCode);
            if (Pending.Count > 0 && !ChordKeys.Contains(macCode))
            {
                // 떼어 둔 수정 키를 다시 누른다. 다른 단축키가 이어지면 그쪽이 알아서 떼고,
                // Esc 는 캡처 화면 등을 닫는 키라 수정 키 없이 보낸다.
                if (sc == null && macCode != 53)
                    foreach (int c in Pending) { Send(c, true); Down.Add(c); }
                if (macCode != 53) Pending.Clear();
            }
            if (ChordKeys.Contains(macCode))
            {
                if (sc != null && sc.Kind == 0 && sc.Repeat) Chord(sc); // 키 반복
                return true;
            }
            if (sc == null) return false;
            if (sc.Kind == 1)
            {
                // 수정 키만 바꿔 누르고 이 키는 평소대로 넣는다 (⌘Tab: Ctrl 을 떼고 Alt 를 누른 채 Tab)
                if (swapOut == 0)
                {
                    Lift(sc, true);
                    swapOut = sc.Out[0];
                    swapMods = sc.Mods;
                    Send(swapOut, true);
                }
                return false;
            }
            ChordKeys.Add(macCode);
            if (sc.Kind == 2)
            {
                foreach (int c in Down) Send(c, false);
                Down.Clear();
                Native.LockWorkStation();
            }
            else Chord(sc);
            return true;
        }

        static bool IsMacModifier(int macCode)
        {
            return macCode >= 54 && macCode <= 62 && macCode != 57;
        }

        public static void Key(int macCode, bool down)
        {
            lock (Gate)
            {
                if (Translate(macCode, down)) return;
                int code = KeyMap.Lookup(macCode);
                if (code == 0) return;
                if (down) Down.Add(code);
                else if (!Down.Remove(code)) return; // 누른 적 없는 키의 떼기는 무시
                Send(code, down);
            }
        }

        // 노트북 역할: 데스크탑 키보드의 Ctrl·Alt·Win 을 다른 키로 바꿔 넣는다 (스캔코드 -> 스캔코드)
        static volatile Dictionary<int, int> rawRemap = new Dictionary<int, int>();

        // keys: 데스크탑 키보드의 [Ctrl, Alt, Win] 이 될 키 ("ctrl" | "alt" | "win")
        public static void ConfigureRaw(string[] keys)
        {
            ReleaseKeys(); // 눌린 채로 바뀌면 떼는 신호가 다른 키로 가서 눌린 채 남는다
            string[] ids = { "ctrl", "alt", "win" };
            int[] left = { 0x1D, 0x38, 0x5B | KeyMap.Ext }, right = { 0x1D | KeyMap.Ext, 0x38 | KeyMap.Ext, 0x5C | KeyMap.Ext };
            Dictionary<int, int> map = new Dictionary<int, int>();
            for (int i = 0; i < 3 && i < keys.Length; i++)
            {
                int to = Array.IndexOf(ids, keys[i]);
                if (to < 0 || to == i) continue;
                map[left[i]] = left[to];
                map[right[i]] = right[to];
            }
            rawRemap = map;
        }

        // Windows 노트북이 보낸 키: 스캔코드(또는 가상키)를 변환 없이 그대로 넣는다
        public static void RawKey(int code, bool down)
        {
            if ((code & 0xFF) == 0) return;
            int mapped;
            if (rawRemap.TryGetValue(code, out mapped)) code = mapped;
            lock (Gate)
            {
                if (down) Down.Add(code);
                else if (!Down.Remove(code)) return;
                Send(code, down);
            }
        }

        // Caps Lock 처럼 누름/뗌 구분 없이 한 번씩만 오는 키
        public static void Tap(int macCode)
        {
            int code = KeyMap.Lookup(macCode);
            if (code == 0) return;
            lock (Gate)
            {
                // 한/A 키를 한/영으로 쓰는 동안에는 Shift 와 함께 누르면 Caps Lock (대문자 고정) 이다
                if (macCode == 57 && code == (KeyMap.Vk | 0x15) && (MacMods.Contains(56) || MacMods.Contains(60))) code = 0x3A;
                DateTime now = DateTime.UtcNow;
                if ((now - lastTap).TotalMilliseconds < 250) return;
                lastTap = now;
                Send(code, true);
                Send(code, false);
            }
        }

        public static void MouseMove(int dx, int dy)
        {
            SendMouse(MOUSEEVENTF_MOVE, dx, dy, 0);
        }

        public static void MouseButton(int button, bool down)
        {
            if (button < 0 || button > 4) return;
            lock (Gate)
            {
                if (down) ButtonsDown.Add(button);
                else if (!ButtonsDown.Remove(button)) return;
                SendMouse(down ? ButtonDown[button] : ButtonUp[button], 0, 0, button == 3 ? 1 : button == 4 ? 2 : 0);
            }
        }

        public static void Scroll(int dy, int dx)
        {
            if (dy != 0) SendMouse(MOUSEEVENTF_WHEEL, 0, 0, dy);
            if (dx != 0) SendMouse(MOUSEEVENTF_HWHEEL, 0, 0, dx);
        }

        public static void ReleaseKeys()
        {
            lock (Gate)
            {
                foreach (int code in Down) Send(code, false);
                Down.Clear();
                MacMods.Clear();
                Pending.Clear();
                ChordKeys.Clear();
                if (swapOut != 0) { Send(swapOut, false); swapOut = 0; }
            }
        }

        public static void ReleaseButtons()
        {
            lock (Gate)
            {
                foreach (int b in ButtonsDown) SendMouse(ButtonUp[b], 0, 0, b == 3 ? 1 : b == 4 ? 2 : 0);
                ButtonsDown.Clear();
            }
        }
    }

    // 암호화된 연결 하나. 프레임: 길이(2) + IV(16) + AES-256-CBC(순번(8)+종류(1)+데이터) + HMAC-SHA256(32)
    sealed class Session
    {
        public readonly string Peer;
        public int MacState; // bit0: 맥북 키보드 -> PC, bit1: 맥북 포인터 -> PC
        readonly NetworkStream stream;
        readonly object wlock = new object();
        readonly byte[] txEnc, txMac, rxEnc, rxMac;
        ulong txSeq, rxSeq;

        public Session(string peer, NetworkStream s, byte[] psk, byte[] nonces, bool client)
        {
            Peer = peer;
            stream = s;
            string tx = client ? "c2s" : "s2c", rx = client ? "s2c" : "c2s";
            rxEnc = Derive(psk, rx + "-enc", nonces);
            rxMac = Derive(psk, rx + "-mac", nonces);
            txEnc = Derive(psk, tx + "-enc", nonces);
            txMac = Derive(psk, tx + "-mac", nonces);
        }

        static byte[] Derive(byte[] psk, string label, byte[] nonces)
        {
            byte[] l = Encoding.ASCII.GetBytes(label);
            using (HMACSHA256 h = new HMACSHA256(psk))
            {
                h.TransformBlock(l, 0, l.Length, null, 0);
                h.TransformFinalBlock(nonces, 0, nonces.Length);
                return h.Hash;
            }
        }

        public static byte[] ReadExact(Stream s, int n)
        {
            byte[] b = new byte[n];
            int off = 0;
            while (off < n)
            {
                int r = s.Read(b, off, n - off);
                if (r <= 0) throw new EndOfStreamException();
                off += r;
            }
            return b;
        }

        public bool Send(byte type, byte[] data)
        {
            try
            {
                lock (wlock)
                {
                    txSeq++;
                    byte[] pt = new byte[9 + data.Length];
                    for (int i = 0; i < 8; i++) pt[i] = (byte)(txSeq >> (56 - 8 * i));
                    pt[8] = type;
                    Buffer.BlockCopy(data, 0, pt, 9, data.Length);
                    byte[] iv, ct;
                    using (Aes aes = Aes.Create())
                    {
                        aes.Mode = CipherMode.CBC;
                        aes.Padding = PaddingMode.PKCS7;
                        aes.Key = txEnc;
                        aes.GenerateIV();
                        iv = aes.IV;
                        using (ICryptoTransform e = aes.CreateEncryptor()) ct = e.TransformFinalBlock(pt, 0, pt.Length);
                    }
                    int len = 16 + ct.Length + 32;
                    byte[] frame = new byte[2 + len];
                    frame[0] = (byte)(len >> 8);
                    frame[1] = (byte)len;
                    Buffer.BlockCopy(iv, 0, frame, 2, 16);
                    Buffer.BlockCopy(ct, 0, frame, 18, ct.Length);
                    using (HMACSHA256 h = new HMACSHA256(txMac))
                    {
                        byte[] tag = h.ComputeHash(frame, 2, 16 + ct.Length);
                        Buffer.BlockCopy(tag, 0, frame, 18 + ct.Length, 32);
                    }
                    stream.Write(frame, 0, frame.Length);
                }
                return true;
            }
            catch { return false; }
        }

        // 다음 메시지를 읽는다. 돌려주는 배열: [0] = 종류, 나머지 = 데이터
        public byte[] Receive()
        {
            byte[] hdr = ReadExact(stream, 2);
            int len = (hdr[0] << 8) | hdr[1];
            if (len < 16 + 16 + 32 || len > 512 || (len - 48) % 16 != 0) throw new Exception("잘못된 프레임");
            byte[] body = ReadExact(stream, len);

            byte[] tag;
            using (HMACSHA256 h = new HMACSHA256(rxMac)) tag = h.ComputeHash(body, 0, len - 32);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= tag[i] ^ body[len - 32 + i];
            if (diff != 0) throw new Exception("인증 실패 (키가 다릅니다)");

            byte[] pt;
            using (Aes aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = rxEnc;
                byte[] iv = new byte[16];
                Buffer.BlockCopy(body, 0, iv, 0, 16);
                aes.IV = iv;
                using (ICryptoTransform d = aes.CreateDecryptor()) pt = d.TransformFinalBlock(body, 16, len - 48);
            }
            if (pt.Length < 9) throw new Exception("잘못된 메시지");
            ulong seq = 0;
            for (int i = 0; i < 8; i++) seq = (seq << 8) | pt[i];
            if (seq <= rxSeq) throw new Exception("순서 오류 (재전송 차단)");
            rxSeq = seq;

            byte[] msg = new byte[pt.Length - 8];
            Buffer.BlockCopy(pt, 8, msg, 0, msg.Length);
            return msg;
        }
    }

    // 클립보드 내용과 파일을 조각내어 주고받는다 (Msg.Blob)
    sealed class Transfers
    {
        sealed class Job { public byte Kind; public byte[] Data; public string Path; }

        sealed class Incoming
        {
            public long Total, Got;
            public MemoryStream Data;   // 클립보드
            public FileStream Out;      // 파일
            public string Temp, Name;
        }

        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

        readonly Func<byte, byte[], bool> send;   // 다 보낼 때까지 기다리는 전송
        readonly BlockingCollection<Job> jobs = new BlockingCollection<Job>();
        readonly Dictionary<byte, Incoming> incoming = new Dictionary<byte, Incoming>();
        public Func<bool> AcceptClipboard, AcceptFiles;
        public event Action<byte, byte[]> ClipboardReceived;   // 종류, 내용 (수신 스레드)
        public event Action<string> FileReceived;              // 저장한 경로. 실패하면 null (수신 스레드)
        public event Action<string, bool> FileSent;            // 파일 이름, 성공 여부 (전송 스레드)

        public Transfers(Func<byte, byte[], bool> send)
        {
            this.send = send;
            Thread t = new Thread(SendLoop);
            t.IsBackground = true;
            t.Start();
        }

        public void SendBytes(byte kind, byte[] data)
        {
            Job j = new Job();
            j.Kind = kind;
            j.Data = data;
            jobs.Add(j);
        }

        public void SendFile(string path)
        {
            Job j = new Job();
            j.Kind = Blob.File;
            j.Path = path;
            jobs.Add(j);
        }

        // 한 번에 하나씩 보낸다 (섞이면 받는 쪽이 이어 붙일 수 없다)
        void SendLoop()
        {
            foreach (Job j in jobs.GetConsumingEnumerable())
            {
                bool ok = false;
                try { ok = Run(j); }
                catch (Exception e) { Log.Write("보내기 실패: " + e.Message); }
                if (j.Path == null) continue;
                Log.Write((ok ? "파일 보냄: " : "파일 보내기 실패: ") + Path.GetFileName(j.Path));
                Action<string, bool> h = FileSent;
                if (h != null) h(Path.GetFileName(j.Path), ok);
            }
        }

        bool Chunk(byte kind, int flags, byte[] buf, int n)
        {
            byte[] d = new byte[2 + n];
            d[0] = kind;
            d[1] = (byte)flags;
            if (n > 0) Buffer.BlockCopy(buf, 0, d, 2, n);
            return send(Msg.Blob, d);
        }

        bool Run(Job j)
        {
            byte[] name = new byte[0];
            Stream src;
            if (j.Path != null)
            {
                name = Encoding.UTF8.GetBytes(Path.GetFileName(j.Path));
                if (name.Length > 400) return false;
                src = new FileStream(j.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            }
            else src = new MemoryStream(j.Data);

            using (src)
            {
                long total = src.Length;
                if (total > 0xFFFFFFFFL) return false;
                byte[] head = new byte[j.Path != null ? 6 + name.Length : 4];
                head[0] = (byte)(total >> 24);
                head[1] = (byte)(total >> 16);
                head[2] = (byte)(total >> 8);
                head[3] = (byte)total;
                if (j.Path != null)
                {
                    head[4] = (byte)(name.Length >> 8);
                    head[5] = (byte)name.Length;
                    Buffer.BlockCopy(name, 0, head, 6, name.Length);
                }
                if (!Chunk(j.Kind, total == 0 ? Blob.First | Blob.Last : Blob.First, head, head.Length)) return false;

                byte[] buf = new byte[Blob.Chunk];
                long left = total;
                while (left > 0)
                {
                    int want = (int)Math.Min((long)Blob.Chunk, left), got = 0;
                    while (got < want)
                    {
                        int r = src.Read(buf, got, want - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    if (got < want)
                    {
                        Chunk(j.Kind, Blob.Cancel, buf, 0); // 읽다가 실패: 받는 쪽이 지금까지 받은 것을 버리게 한다
                        return false;
                    }
                    left -= want;
                    if (!Chunk(j.Kind, left == 0 ? Blob.Last : 0, buf, want)) return false;
                }
                return true;
            }
        }

        static string Downloads()
        {
            try
            {
                IntPtr p;
                if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0)
                {
                    string path = Marshal.PtrToStringUni(p);
                    Marshal.FreeCoTaskMem(p);
                    if (!string.IsNullOrEmpty(path)) return path;
                }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        // 상대가 보낸 이름에서 폴더 경로를 떼고, 파일 이름으로 쓸 수 없는 글자를 바꾼다
        static string SafeName(string raw)
        {
            string name = raw ?? "";
            int cut = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
            if (cut >= 0) name = name.Substring(cut + 1);
            StringBuilder sb = new StringBuilder();
            char[] bad = Path.GetInvalidFileNameChars();
            foreach (char ch in name) sb.Append(ch < 32 || Array.IndexOf(bad, ch) >= 0 ? '_' : ch);
            name = sb.ToString().Trim().TrimEnd('.', ' ');
            if (name.Length > 200) name = name.Substring(0, 200);
            if (name.Length == 0) return "받은 파일";
            // CON, NUL, COM1 같은 이름은 Windows 에서 파일로 만들 수 없다
            string stem = name.Split('.')[0].ToUpperInvariant();
            string[] reserved = { "CON", "PRN", "AUX", "NUL" };
            bool port = stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]);
            if (Array.IndexOf(reserved, stem) >= 0 || port) name = "_" + name;
            return name;
        }

        // 같은 이름이 있으면 "이름 (2).확장자" 처럼 번호를 붙인다
        static string Unique(string dir, string name)
        {
            string path = Path.Combine(dir, name);
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int n = 2; File.Exists(path) || Directory.Exists(path); n++)
                path = Path.Combine(dir, stem + " (" + n + ")" + ext);
            return path;
        }

        void RaiseFile(string path)
        {
            Action<string> h = FileReceived;
            if (h != null) h(path);
        }

        void Discard(byte kind)
        {
            Incoming inc;
            if (!incoming.TryGetValue(kind, out inc)) return;
            incoming.Remove(kind);
            if (inc.Out == null) return;
            try { inc.Out.Dispose(); } catch { }
            try { File.Delete(inc.Temp); } catch { }
            RaiseFile(null);
        }

        // 연결이 끊겼다: 받다 만 것을 버린다
        public void Reset()
        {
            lock (incoming)
            {
                foreach (byte kind in new List<byte>(incoming.Keys)) Discard(kind);
            }
        }

        // 받은 조각 하나. m[off] = 종류, m[off + 1] = 플래그, 그 뒤가 데이터 (수신 스레드)
        public void Handle(byte[] m, int off)
        {
            if (m.Length < off + 2) return;
            byte kind = m[off];
            int flags = m[off + 1], start = off + 2, n = m.Length - start;
            lock (incoming)
            {
                if ((flags & Blob.Cancel) != 0) { Discard(kind); return; }

                Incoming inc;
                if ((flags & Blob.First) != 0)
                {
                    Discard(kind);
                    if (n < 4) return;
                    inc = new Incoming();
                    inc.Total = ((long)m[start] << 24) | ((long)m[start + 1] << 16) | ((long)m[start + 2] << 8) | (long)m[start + 3];
                    if (kind == Blob.Text || kind == Blob.Image)
                    {
                        if (AcceptClipboard == null || !AcceptClipboard()) return;
                        if (inc.Total > (kind == Blob.Text ? Blob.MaxText : Blob.MaxImage)) return;
                        inc.Data = new MemoryStream();
                    }
                    else if (kind == Blob.File)
                    {
                        if (AcceptFiles == null || !AcceptFiles() || n < 6) return;
                        int len = (m[start + 4] << 8) | m[start + 5];
                        if (n < 6 + len) return;
                        inc.Name = SafeName(Encoding.UTF8.GetString(m, start + 6, len));
                        try
                        {
                            string dir = Downloads();
                            Directory.CreateDirectory(dir);
                            inc.Temp = Path.Combine(dir, ".keyhop-" + Guid.NewGuid().ToString("N") + ".part");
                            inc.Out = new FileStream(inc.Temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
                        }
                        catch (Exception e)
                        {
                            Log.Write("받을 파일을 만들 수 없음: " + e.Message);
                            RaiseFile(null);
                            return;
                        }
                    }
                    else return;
                    incoming[kind] = inc;
                }
                else
                {
                    if (!incoming.TryGetValue(kind, out inc)) return;
                    if (inc.Got + n > inc.Total) { Discard(kind); return; }
                    try
                    {
                        if (inc.Out != null) inc.Out.Write(m, start, n);
                        else inc.Data.Write(m, start, n);
                    }
                    catch { Discard(kind); return; }
                    inc.Got += n;
                }

                if ((flags & Blob.Last) == 0) return;
                if (inc.Got != inc.Total) { Discard(kind); return; }
                incoming.Remove(kind);
                if (inc.Out == null)
                {
                    Action<byte, byte[]> h = ClipboardReceived;
                    if (h != null) h(kind, inc.Data.ToArray());
                    return;
                }
                string dest = null;
                try
                {
                    inc.Out.Dispose();
                    dest = Unique(Path.GetDirectoryName(inc.Temp), inc.Name);
                    File.Move(inc.Temp, dest);
                    Log.Write("파일 받음: " + Path.GetFileName(dest));
                }
                catch (Exception e)
                {
                    Log.Write("받은 파일을 저장할 수 없음: " + e.Message);
                    try { File.Delete(inc.Temp); } catch { }
                    dest = null;
                }
                RaiseFile(dest);
            }
        }
    }

    sealed class Server
    {
        readonly Config cfg;
        public event Action StateChanged;
        public event Action<int> PcMouseRequested; // 0 끄기, 1 켜기, 2 전환
        public event Action<int> EdgeLeft;         // 노트북 화면 끝을 넘어 돌아옴 (가장자리에서의 위치 0~65535)
        public event Action InputReturned;         // 노트북이 키보드나 트랙패드를 이 PC 에서 거둬 감
        public event Action<byte[]> BlobReceived;  // 클립보드·파일 조각 ([0] = 메시지 종류)
        public event Action LockRequested;         // 노트북이 잠겼다
        // 인증된 연결들. 가장 최근에 입력을 보낸 연결이 맨 뒤에 있고, 그것이 '현재' 연결이다.
        // (맥북과 Windows 노트북이 동시에 붙어 있을 수 있다)
        readonly List<Session> sessions = new List<Session>();
        volatile Session current;
        public string Error;

        public Server(Config cfg) { this.cfg = cfg; }

        public object Current { get { return current; } }

        void Activate(Session s)
        {
            lock (sessions)
            {
                if (current == s) return;
                sessions.Remove(s);
                sessions.Add(s);
                current = s;
            }
            Notify();
        }

        void Remove(Session s)
        {
            lock (sessions)
            {
                sessions.Remove(s);
                current = sessions.Count > 0 ? sessions[sessions.Count - 1] : null;
            }
        }

        public bool Connected { get { return current != null; } }
        public string Peer { get { Session s = current; return s == null ? null : s.Peer; } }
        public int MacState { get { Session s = current; return s == null ? 0 : s.MacState; } }

        public bool Send(byte type, byte[] data)
        {
            Session s = current;
            return s != null && s.Send(type, data);
        }

        public void Start()
        {
            Thread t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Start();
        }

        void Notify()
        {
            Action h = StateChanged;
            if (h != null) h();
        }

        void AcceptLoop()
        {
            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Any, cfg.Port);
                listener.Start();
            }
            catch (Exception e)
            {
                Error = "포트 " + cfg.Port + " 을 열 수 없습니다: " + e.Message;
                Log.Write(Error);
                Notify();
                return;
            }
            Log.Write("포트 " + cfg.Port + " 에서 대기 중");
            while (true)
            {
                try
                {
                    TcpClient c = listener.AcceptTcpClient();
                    Thread t = new Thread(delegate() { Handle(c); });
                    t.IsBackground = true;
                    t.Start();
                }
                catch (Exception e)
                {
                    Log.Write("연결 수락 오류: " + e.Message);
                    Thread.Sleep(500);
                }
            }
        }

        static int S16(byte[] m, int off)
        {
            return (short)((m[off] << 8) | m[off + 1]);
        }

        void Handle(TcpClient client)
        {
            string peer = "?";
            bool authed = false;
            Session sess = null;
            System.Threading.Timer ping = null;
            try
            {
                peer = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                client.NoDelay = true;
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 3000;
                NetworkStream s = client.GetStream();

                // 핸드셰이크: "KBS2" + 클라이언트 난수 16바이트 -> 서버 난수 16바이트
                byte[] hello = Session.ReadExact(s, 20);
                if (hello[0] != 'K' || hello[1] != 'B' || hello[2] != 'S' || hello[3] != '2')
                    throw new Exception("프로토콜 불일치 (노트북 쪽 앱과 버전이 다를 수 있습니다)");
                byte[] nonces = new byte[32];
                Buffer.BlockCopy(hello, 4, nonces, 0, 16);
                byte[] sn = new byte[16];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(sn);
                Buffer.BlockCopy(sn, 0, nonces, 16, 16);
                s.Write(sn, 0, 16);
                sess = new Session(peer, s, cfg.Key, nonces, false);

                while (true)
                {
                    byte[] m = sess.Receive();
                    if (!authed)
                    {
                        authed = true;
                        Activate(sess);
                        Session live = sess;
                        // 맥북 쪽이 연결 끊김을 빨리 알아채도록 1초마다 신호를 보낸다
                        ping = new System.Threading.Timer(delegate(object st) { live.Send(Msg.Ping, new byte[0]); }, null, 0, 1000);
                        Log.Write("연결됨: " + peer);
                        Notify();
                    }
                    if (m[0] != Msg.Ping) Activate(sess);

                    switch (m[0])
                    {
                        case Msg.Key:
                            if (m.Length >= 4) Injector.Key((m[1] << 8) | m[2], m[3] != 0);
                            break;
                        case Msg.Tap:
                            if (m.Length >= 3) Injector.Tap((m[1] << 8) | m[2]);
                            break;
                        case Msg.RawKey:
                            if (m.Length >= 4) Injector.RawKey((m[1] << 8) | m[2], m[3] != 0);
                            break;
                        case Msg.ReleaseAll:
                            Injector.ReleaseKeys();
                            break;
                        case Msg.MacState:
                            if (m.Length >= 2)
                            {
                                int old = sess.MacState;
                                sess.MacState = m[1];
                                if ((old & 1) != 0 && (m[1] & 1) == 0) Injector.ReleaseKeys();
                                if ((old & 2) != 0 && (m[1] & 2) == 0) Injector.ReleaseButtons();
                                if ((old & ~m[1]) != 0)
                                {
                                    Action back = InputReturned;
                                    if (back != null) back();
                                }
                                Notify();
                            }
                            break;
                        case Msg.MouseMove:
                            if (m.Length >= 5) Injector.MouseMove(S16(m, 1), S16(m, 3));
                            break;
                        case Msg.MouseButton:
                            if (m.Length >= 3) Injector.MouseButton(m[1], m[2] != 0);
                            break;
                        case Msg.Scroll:
                            if (m.Length >= 5) Injector.Scroll(S16(m, 1), S16(m, 3));
                            break;
                        case Msg.PcMouseRequest:
                            if (m.Length >= 2)
                            {
                                Action<int> h = PcMouseRequested;
                                if (h != null) h(m[1]);
                            }
                            break;
                        case Msg.EdgeLeave:
                            if (m.Length >= 3)
                            {
                                Action<int> h = EdgeLeft;
                                if (h != null) h((m[1] << 8) | m[2]);
                            }
                            break;
                        case Msg.Blob:
                            {
                                Action<byte[]> h = BlobReceived;
                                if (h != null) h(m);
                            }
                            break;
                        case Msg.Lock:
                            {
                                Action h = LockRequested;
                                if (h != null) h();
                            }
                            break;
                    }
                }
            }
            catch (Exception e)
            {
                if (authed) Log.Write("연결 끊김: " + peer + " (" + e.Message + ")");
                else Log.Write("연결 거부: " + peer + " (" + e.Message + ")");
            }
            finally
            {
                if (ping != null) ping.Dispose();
                try { client.Close(); } catch { }
                if (authed)
                {
                    // 키·버튼이 눌린 채로 남지 않게
                    Injector.ReleaseKeys();
                    Injector.ReleaseButtons();
                    Remove(sess);
                    Notify();
                }
            }
        }
    }

    // 이 PC 의 마우스(트랙패드)를 가로채 상대 기기로 보낸다
    sealed class MouseCapture
    {
        struct Ev { public byte Type; public int A, B; }

        readonly Func<byte, byte[], bool> send;
        readonly Func<bool> connected;
        readonly bool announce; // 켜고 끌 때 상대에게 알릴지 (데스크탑 역할)
        readonly Native.HookProc proc;
        readonly Queue<Ev> queue = new Queue<Ev>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        IntPtr hook = IntPtr.Zero;
        Native.POINT saved;
        volatile bool active;
        int pendDx, pendDy; // 아직 보내지 않은 이동량 (queue 잠금으로 보호)

        public bool Active { get { return active; } }

        public MouseCapture(Func<byte, byte[], bool> send, Func<bool> connected, bool announce)
        {
            this.send = send;
            this.connected = connected;
            this.announce = announce;
            proc = Proc; // GC 가 수거하지 않도록 필드로 유지
            Thread t = new Thread(SendLoop);
            t.IsBackground = true;
            t.Start();
        }

        // UI 스레드에서 호출해야 한다 (훅은 메시지 루프가 있는 스레드에 걸려야 함)
        public bool Start()
        {
            if (active) return true;
            if (!connected()) return false;
            hook = Native.SetWindowsHookEx(14, proc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
            {
                Log.Write("마우스 훅 설치 실패. 오류 " + Marshal.GetLastWin32Error());
                return false;
            }
            // 화면 가장자리에서 이동량이 잘리지 않도록 커서를 주 모니터 가운데에 세워 둔다
            Native.GetCursorPos(out saved);
            Rectangle r = Screen.PrimaryScreen.Bounds;
            Native.SetCursorPos(r.Left + r.Width / 2, r.Top + r.Height / 2);
            lock (queue) { queue.Clear(); pendDx = 0; pendDy = 0; }
            active = true;
            if (announce) send(Msg.PcMouseState, new byte[] { 1 });
            Log.Write("마우스 보내기 시작");
            return true;
        }

        public void Stop()
        {
            if (!active) return;
            active = false;
            if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
            Native.SetCursorPos(saved.x, saved.y);
            if (announce) send(Msg.PcMouseState, new byte[] { 0 });
            Log.Write("마우스 보내기 종료");
        }

        // 끝낼 때 커서를 원래 자리 대신 지정한 자리에 놓는다 (화면 끝을 넘어 돌아올 때)
        public void StopAt(int x, int y)
        {
            saved.x = x; saved.y = y;
            Stop();
        }

        void Enqueue(byte type, int a, int b)
        {
            Awake.Note();
            lock (queue)
            {
                if (type == Msg.MouseMove) { pendDx += a; pendDy += b; }
                else
                {
                    FlushMoveLocked();
                    Ev e; e.Type = type; e.A = a; e.B = b;
                    queue.Enqueue(e);
                }
            }
            wake.Set();
        }

        void FlushMoveLocked()
        {
            if (pendDx == 0 && pendDy == 0) return;
            Ev e; e.Type = Msg.MouseMove; e.A = pendDx; e.B = pendDy;
            queue.Enqueue(e);
            pendDx = 0; pendDy = 0;
        }

        IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && active)
            {
                Native.MSLLHOOKSTRUCT m = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                if ((m.flags & 1) == 0) // 다른 프로그램이 넣은 입력(맥북에서 온 것 포함)은 건드리지 않는다
                {
                    int hi = (short)(m.mouseData >> 16);
                    switch (wParam.ToInt32())
                    {
                        case 0x200:
                            Native.POINT cur;
                            Native.GetCursorPos(out cur);
                            Enqueue(Msg.MouseMove, m.pt.x - cur.x, m.pt.y - cur.y);
                            break;
                        case 0x201: Enqueue(Msg.MouseButton, 0, 1); break;
                        case 0x202: Enqueue(Msg.MouseButton, 0, 0); break;
                        case 0x204: Enqueue(Msg.MouseButton, 1, 1); break;
                        case 0x205: Enqueue(Msg.MouseButton, 1, 0); break;
                        case 0x207: Enqueue(Msg.MouseButton, 2, 1); break;
                        case 0x208: Enqueue(Msg.MouseButton, 2, 0); break;
                        case 0x20B: Enqueue(Msg.MouseButton, hi == 2 ? 4 : 3, 1); break;
                        case 0x20C: Enqueue(Msg.MouseButton, hi == 2 ? 4 : 3, 0); break;
                        case 0x20A: Enqueue(Msg.Scroll, hi, 0); break;
                        case 0x20E: Enqueue(Msg.Scroll, 0, hi); break;
                    }
                    return (IntPtr)1; // 이 PC 에서는 마우스가 움직이지 않게 삼킨다
                }
            }
            return Native.CallNextHookEx(hook, code, wParam, lParam);
        }

        static int Clamp16(int v) { return v > 32767 ? 32767 : v < -32768 ? -32768 : v; }

        void SendLoop()
        {
            List<Ev> batch = new List<Ev>();
            while (true)
            {
                wake.WaitOne();
                batch.Clear();
                lock (queue)
                {
                    FlushMoveLocked();
                    while (queue.Count > 0) batch.Add(queue.Dequeue());
                }
                if (!active) continue;
                foreach (Ev e in batch)
                {
                    byte[] d;
                    if (e.Type == Msg.MouseButton) d = new byte[] { (byte)e.A, (byte)e.B };
                    else
                    {
                        int a = Clamp16(e.A), b = Clamp16(e.B);
                        d = new byte[] { (byte)(a >> 8), (byte)a, (byte)(b >> 8), (byte)b };
                    }
                    send(e.Type, d);
                }
            }
        }
    }

    // 노트북을 모니터 옆에 붙어 있는 화면처럼: 마우스가 지정한 모니터의 지정한 쪽 끝을 넘어가는지 지켜본다
    sealed class EdgeWatch
    {
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

        readonly Config cfg;
        readonly Func<bool> canCross;
        readonly Action<int> crossed;   // 가장자리에서의 위치 (0~65535)
        readonly Native.HookProc proc;
        IntPtr hook = IntPtr.Zero;
        int blockUntil;

        public EdgeWatch(Config cfg, Func<bool> canCross, Action<int> crossed)
        {
            this.cfg = cfg;
            this.canCross = canCross;
            this.crossed = crossed;
            proc = Proc;
        }

        public static Rectangle Bounds(Config cfg)
        {
            Screen[] all = Screen.AllScreens;
            return all[cfg.EdgeMonitor < all.Length ? cfg.EdgeMonitor : 0].Bounds;
        }

        // 가장자리에서의 위치(0~65535)에 해당하는, 끝에서 살짝 안쪽의 화면 좌표
        public static Point PointOnEdge(Config cfg, int frac)
        {
            Rectangle r = Bounds(cfg);
            int along = cfg.EdgeSide < 2 ? r.Top + (int)((long)frac * (r.Height - 1) / 65535) : r.Left + (int)((long)frac * (r.Width - 1) / 65535);
            switch (cfg.EdgeSide)
            {
                case 0: return new Point(r.Left + 2, along);
                case 1: return new Point(r.Right - 3, along);
                case 2: return new Point(along, r.Top + 2);
                default: return new Point(along, r.Bottom - 3);
            }
        }

        // 설정이 바뀌면 호출한다 (UI 스레드)
        public void Update()
        {
            if (cfg.EdgeEnabled && hook == IntPtr.Zero)
            {
                hook = Native.SetWindowsHookEx(14, proc, Native.GetModuleHandle(null), 0);
                if (hook == IntPtr.Zero) Log.Write("화면 끝 감시 훅 설치 실패. 오류 " + Marshal.GetLastWin32Error());
            }
            else if (!cfg.EdgeEnabled && hook != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(hook);
                hook = IntPtr.Zero;
            }
        }

        // 방금 돌아온 직후에 곧바로 다시 넘어가지 않게
        public void Cooldown() { blockUntil = Environment.TickCount + 400; }

        IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && wParam.ToInt32() == 0x200 && cfg.EdgeEnabled && Environment.TickCount - blockUntil >= 0)
            {
                Native.MSLLHOOKSTRUCT m = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                // 실제 마우스가 움직였고, 버튼을 누른 채 끄는 중이 아닐 때만
                if ((m.flags & 1) == 0 && GetAsyncKeyState(1) >= 0 && GetAsyncKeyState(2) >= 0 && canCross())
                {
                    Rectangle r = Bounds(cfg);
                    Native.POINT cur;
                    Native.GetCursorPos(out cur);
                    if (r.Contains(cur.x, cur.y))
                    {
                        bool beyond;
                        switch (cfg.EdgeSide)
                        {
                            case 0: beyond = m.pt.x < r.Left; break;
                            case 1: beyond = m.pt.x >= r.Right; break;
                            case 2: beyond = m.pt.y < r.Top; break;
                            default: beyond = m.pt.y >= r.Bottom; break;
                        }
                        if (beyond)
                        {
                            int frac = cfg.EdgeSide < 2
                                ? (int)((long)(cur.y - r.Top) * 65535 / Math.Max(1, r.Height - 1))
                                : (int)((long)(cur.x - r.Left) * 65535 / Math.Max(1, r.Width - 1));
                            try { crossed(Math.Min(65535, Math.Max(0, frac))); }
                            catch (Exception e) { Log.Write("화면 끝 넘기기 오류: " + e.Message); }
                            return (IntPtr)1;
                        }
                    }
                }
            }
            return Native.CallNextHookEx(hook, code, wParam, lParam);
        }
    }

    // 데스크탑 역할: 마우스가 노트북에 가 있는 동안 이 PC 의 키보드도 노트북으로 보낸다
    sealed class KeyCapture
    {
        readonly Config cfg;
        readonly Func<byte, byte[], bool> send;
        readonly Action hotkey;           // 전환 단축키가 눌렸을 때 (키를 삼키므로 직접 알아채야 한다)
        readonly Native.HookProc proc;
        readonly HashSet<uint> sent = new HashSet<uint>();   // 노트북으로 '눌림'을 보낸 키
        readonly HashSet<uint> held = new HashSet<uint>();   // 지금 눌려 있는 수정 키
        IntPtr hook = IntPtr.Zero;

        public bool Active { get { return hook != IntPtr.Zero; } }

        public KeyCapture(Config cfg, Func<byte, byte[], bool> send, Action hotkey)
        {
            this.cfg = cfg;
            this.send = send;
            this.hotkey = hotkey;
            proc = Proc;
        }

        public void Start()
        {
            if (hook != IntPtr.Zero) return;
            sent.Clear();
            held.Clear();
            hook = Native.SetWindowsHookEx(13, proc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) Log.Write("키보드 훅 설치 실패. 오류 " + Marshal.GetLastWin32Error());
        }

        public void Stop()
        {
            if (hook == IntPtr.Zero) return;
            Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
            sent.Clear();
            held.Clear();
            send(Msg.ReleaseAll, new byte[0]);   // 노트북에 키가 눌린 채로 남지 않게
        }

        uint Mods()
        {
            uint m = 0;
            foreach (uint vk in held)
            {
                if (vk == 0xA4 || vk == 0xA5 || vk == 0x12) m |= 1;
                else if (vk == 0xA2 || vk == 0xA3 || vk == 0x11) m |= 2;
                else if (vk == 0xA0 || vk == 0xA1 || vk == 0x10) m |= 4;
                else if (vk == 0x5B || vk == 0x5C) m |= 8;
            }
            return m;
        }

        static bool IsModifier(uint vk)
        {
            return (vk >= 0xA0 && vk <= 0xA5) || vk == 0x10 || vk == 0x11 || vk == 0x12 || vk == 0x5B || vk == 0x5C;
        }

        IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                Native.KBDLLHOOKSTRUCT k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                if ((k.flags & 0x10) == 0) // 프로그램이 넣은 입력(노트북에서 온 것 포함)은 건드리지 않는다
                {
                    uint vk = k.vkCode;
                    bool down = (k.flags & 0x80) == 0, ext = (k.flags & 1) != 0;
                    if (IsModifier(vk)) { if (down) held.Add(vk); else held.Remove(vk); }
                    else if (down && cfg.PmHotkeyVk != 0 && vk == cfg.PmHotkeyVk && Mods() == cfg.PmHotkeyMods)
                    {
                        try { hotkey(); } catch { }
                        return (IntPtr)1;
                    }
                    // 넘어가기 전부터 눌려 있던 키의 '뗌'은 이 PC 에 그대로 전달한다
                    if (!down && !sent.Contains(vk)) return Native.CallNextHookEx(hook, code, wParam, lParam);
                    if (down) sent.Add(vk); else sent.Remove(vk);

                    int raw;
                    // 한/영·한자·PrtSc 키와 스캔코드가 없는 키는 가상키로, 나머지는 스캔코드로 보낸다
                    // (PrtSc 는 Alt 와 함께 누르면 스캔코드가 달라져서 가상키로 통일한다)
                    if (vk == 0x15 || vk == 0x19 || vk == 0x2C || (k.scanCode & 0xFF) == 0) raw = KeyMap.Vk | (int)(vk & 0xFF);
                    else raw = (int)(k.scanCode & 0xFF) | (ext ? KeyMap.Ext : 0);
                    send(Msg.RawKey, new byte[] { (byte)(raw >> 8), (byte)raw, (byte)(down ? 1 : 0) });
                    if (down) Awake.Note();
                    return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(hook, code, wParam, lParam);
        }
    }

    // 트레이 아이콘: 캐릭터 머리 + 상태 색 점 (head.png 는 실행 파일에 포함된다)
    static class Logo
    {
        static Image head;

        public static Image Head()
        {
            if (head == null)
            {
                try
                {
                    using (Stream st = typeof(Logo).Assembly.GetManifestResourceStream("KeyHop.head.png"))
                        if (st != null) head = Image.FromStream(st);
                }
                catch { }
            }
            return head;
        }

        static Image blank;

        // 눈을 지운 머리 (화면 구석 캐릭터용: 눈은 표정에 따라 직접 그린다)
        public static Image Blank()
        {
            if (blank == null)
            {
                try
                {
                    using (Stream st = typeof(Logo).Assembly.GetManifestResourceStream("KeyHop.head-blank.png"))
                        if (st != null) blank = Image.FromStream(st);
                }
                catch { }
            }
            return blank;
        }

        public static Bitmap Render(int size, Color color)
        {
            Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                // 캐릭터를 바탕 없이 크게 그리고, 상태는 오른쪽 아래의 색 점으로 알린다
                Image h = Head();
                if (h != null)
                {
                    float w = size, hh = w * h.Height / h.Width;
                    g.DrawImage(h, 0, (size - hh) / 2, w, hh);
                }
                float dot = size * 0.40f, ring = Math.Max(1f, size * 0.05f);
                using (SolidBrush wb = new SolidBrush(Color.White))
                    g.FillEllipse(wb, size - dot - ring, size - dot - ring, dot + ring, dot + ring);
                using (SolidBrush cb = new SolidBrush(color))
                    g.FillEllipse(cb, size - dot - ring / 2, size - dot - ring / 2, dot, dot);
            }
            return bmp;
        }
    }

    // 화면 구석 캐릭터를 그리는 창. 클릭이 통과하고 포커스를 가져가지 않는다.
    sealed class BadgeWindow : Form
    {
        [StructLayout(LayoutKind.Sequential)] struct PT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct SZ { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref PT pos, ref SZ size, IntPtr src, ref PT srcPos, int key, ref BLEND blend, int flags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

        public BadgeWindow()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // LAYERED | TRANSPARENT(클릭 통과) | TOOLWINDOW | NOACTIVATE | TOPMOST
                cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8000000 | 0x8;
                return cp;
            }
        }

        public void SetImage(Bitmap bmp, int x, int y)
        {
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hbmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hbmp = bmp.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(mem, hbmp);
                PT pos = new PT(), src = new PT();
                pos.x = x; pos.y = y;
                SZ size = new SZ();
                size.cx = bmp.Width; size.cy = bmp.Height;
                BLEND blend = new BLEND();
                blend.Alpha = 240; blend.Format = 1; // AC_SRC_ALPHA
                UpdateLayeredWindow(Handle, screen, ref pos, ref size, mem, ref src, 0, ref blend, 2);
            }
            finally
            {
                if (hbmp != IntPtr.Zero) { SelectObject(mem, old); DeleteObject(hbmp); }
                DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    // 이 기기가 원격으로 조작되고 있는 동안, 모니터마다 오른쪽 아래에서 캐릭터가 둥실거린다
    static class Badge
    {
        static readonly List<BadgeWindow> windows = new List<BadgeWindow>();
        static readonly List<Point> positions = new List<Point>();
        static System.Windows.Forms.Timer timer;
        static string shown;
        static float scale = 1f;
        static readonly Stopwatch clock = Stopwatch.StartNew();

        public static void Hide()
        {
            if (shown == null) return;
            shown = null;
            if (timer != null) timer.Stop();
            foreach (BadgeWindow w in windows) w.Close();
            windows.Clear();
            positions.Clear();
        }

        public static void Show()
        {
            Screen[] screens = Screen.AllScreens;
            string key = "";
            foreach (Screen s in screens) key += "|" + s.WorkingArea;
            if (key == shown) return;
            Hide();
            shown = key;

            using (Graphics g0 = Graphics.FromHwnd(IntPtr.Zero)) scale = g0.DpiX / 96f;
            int size = (int)(84 * scale), margin = (int)(8 * scale);
            foreach (Screen s in screens)
            {
                BadgeWindow w = new BadgeWindow();
                w.Show();
                windows.Add(w);
                positions.Add(new Point(s.WorkingArea.Right - size - margin, s.WorkingArea.Bottom - size - margin));
            }
            if (timer == null)
            {
                timer = new System.Windows.Forms.Timer();
                timer.Interval = 40;
                timer.Tick += delegate { Paint(); };
            }
            Paint();
            timer.Start();
        }

        static void Paint()
        {
            using (Bitmap bmp = Frame(clock.Elapsed.TotalSeconds))
                for (int i = 0; i < windows.Count; i++)
                    windows[i].SetImage(bmp, positions[i].X, positions[i].Y);
        }

        // 한 장면: 머리가 둥실거리며 갸웃하고, 눈이 깜빡이거나 웃고, 머리 위 무선 표시가 차례로 켜진다
        static Bitmap Frame(double t)
        {
            int size = (int)(84 * scale);
            Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            Image head = Logo.Blank();
            if (head == null) return bmp;
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                float hw = 56 * scale, hh = hw * head.Height / head.Width;
                float bob = (float)Math.Sin(t * 2 * Math.PI / 2.4) * 3f * scale;
                float tilt = (float)Math.Sin(t * 2 * Math.PI / 3.6) * 4f;
                g.TranslateTransform(size / 2f, size * 0.62f + bob);
                g.RotateTransform(tilt);
                float hx = -hw / 2 - 5 * scale, hy = -hh / 2;
                g.DrawImage(head, hx, hy, hw, hh);

                // 눈 (12초 주기): 평소엔 동그란 눈, 가끔 깜빡임, 웃는 눈(^ ^), 윙크, 놀란 눈
                double e = t % 12.0;
                bool happy = e >= 4.2 && e < 5.6;
                bool wink = e >= 7.6 && e < 8.4;
                bool surprised = e >= 9.6 && e < 10.65;
                double open = 1;
                foreach (double at in new double[] { 2.6, 6.4, 11.3 })
                    if (e >= at && e < at + 0.2) open = Math.Max(0.12, Math.Abs(e - at - 0.1) / 0.1);
                Color eyeColor = Color.FromArgb(255, 186, 58);
                float rx = hw * 0.061f, ry = hw * 0.087f;
                if (surprised) { rx *= 1.4f; ry *= 1.15f; }
                float[] eyeX = { 0.333f, 0.644f };
                for (int n = 0; n < 2; n++)
                {
                    float ex = hx + hw * eyeX[n], ey = hy + hh * 0.47f;
                    if (happy || (wink && n == 1))
                    {
                        using (Pen ep = new Pen(eyeColor, hw * 0.045f))
                        {
                            ep.StartCap = LineCap.Round; ep.EndCap = LineCap.Round;
                            g.DrawArc(ep, ex - rx * 1.15f, ey - ry * 0.55f, rx * 2.3f, ry * 1.5f, 200f, 140f);
                        }
                    }
                    else
                    {
                        float r2 = ry * (float)open;
                        using (SolidBrush glow = new SolidBrush(Color.FromArgb(55, eyeColor)))
                            g.FillEllipse(glow, ex - rx * 1.3f, ey - r2 * 1.25f, rx * 2.6f, r2 * 2.5f);
                        using (SolidBrush eb = new SolidBrush(eyeColor))
                            g.FillEllipse(eb, ex - rx, ey - r2, rx * 2, r2 * 2);
                    }
                }

                Color orange = Color.FromArgb(247, 140, 30);
                float cx = hw * 0.26f, cy = -hh / 2 - 6 * scale;
                using (SolidBrush ob = new SolidBrush(orange))
                    g.FillEllipse(ob, cx - 2.3f * scale, cy - 2.3f * scale, 4.6f * scale, 4.6f * scale);
                double phase = (t % 1.8) / 1.8;
                float[] radii = { 6f, 11f, 16f };
                for (int i = 0; i < radii.Length; i++)
                {
                    double start = 0.15 + 0.2 * i;
                    double alpha = phase < start ? 0 : phase < start + 0.08 ? (phase - start) / 0.08 : phase < 0.85 ? 1 : (1 - phase) / 0.15;
                    if (alpha <= 0) continue;
                    float r = radii[i] * scale;
                    using (Pen pen = new Pen(Color.FromArgb((int)(255 * alpha), orange), 2.6f * scale))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                        g.DrawArc(pen, cx - r, cy - r, r * 2, r * 2, 228f, 84f);
                    }
                }
            }
            return bmp;
        }
    }

    // GitHub 릴리스에서 새 버전을 확인하고, 사용자가 누르면 설치 파일을 받아 실행한다.
    static class Updater
    {
        const string Api = "https://api.github.com/repos/chaeyoojun/keyhop/releases/latest";
        const string DownloadPrefix = "https://github.com/chaeyoojun/keyhop/releases/download/";
        public const string ReleasePage = "https://github.com/chaeyoojun/keyhop/releases/latest";

        public static string Latest;     // 새 버전이 있으면 그 버전, 없으면 null
        static string url, digest;

        // 개발용 빌드(0.0.0)는 업데이트를 확인하지 않는다
        public static bool Enabled { get { return BuildInfo.Version != "0.0.0"; } }

        static bool Newer(string candidate)
        {
            Version a, b;
            return Version.TryParse(candidate, out a) && Version.TryParse(BuildInfo.Version, out b) && a > b;
        }

        // 새 버전이 있으면 true. 실패하면 예외.
        public static bool Check()
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(Api);
            req.UserAgent = "KeyHop-Updater";
            req.Accept = "application/vnd.github+json";
            req.Timeout = 15000;
            string json;
            using (WebResponse resp = req.GetResponse())
            using (StreamReader r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                json = r.ReadToEnd();
            Dictionary<string, object> o = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            string tag = Convert.ToString(o["tag_name"]).TrimStart('v');
            if (!Newer(tag)) { Latest = null; return false; }
            string foundUrl = null, foundDigest = null;
            IList assets = o.ContainsKey("assets") ? o["assets"] as IList : null;
            if (assets != null)
                foreach (object item in assets)
                {
                    Dictionary<string, object> a = item as Dictionary<string, object>;
                    if (a == null || Convert.ToString(a["name"]) != "KeyHop-Setup.exe") continue;
                    foundUrl = Convert.ToString(a["browser_download_url"]);
                    if (a.ContainsKey("digest") && a["digest"] != null) foundDigest = Convert.ToString(a["digest"]);
                }
            // 이 저장소의 릴리스 파일이 아니면 받지 않는다
            if (foundUrl == null || !foundUrl.StartsWith(DownloadPrefix, StringComparison.Ordinal)) { Latest = null; return false; }
            url = foundUrl; digest = foundDigest; Latest = tag;
            return true;
        }

        // 설치 파일을 받아(가능하면 SHA-256 확인) 실행한다. 설치 파일이 이 프로그램을 종료시키고 새 버전을 다시 띄운다.
        public static void DownloadAndRun()
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            string file = Path.Combine(Path.GetTempPath(), "KeyHop-Setup-" + Latest + ".exe");
            using (WebClient wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "KeyHop-Updater";
                wc.DownloadFile(url, file);
            }
            if (digest != null && digest.StartsWith("sha256:"))
            {
                string actual;
                using (SHA256 sha = SHA256.Create())
                using (FileStream fs = File.OpenRead(file))
                    actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                if (actual != digest.Substring(7).ToLowerInvariant())
                {
                    File.Delete(file);
                    throw new Exception("내려받은 파일이 릴리스의 파일과 다릅니다.");
                }
            }
            Process.Start(file, "/SILENT /NORESTART");
        }
    }

    // 단축키(WM_HOTKEY)를 받는 보이지 않는 창
    sealed class MessageWindow : Control
    {
        public event Action Hotkey;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312)
            {
                Action h = Hotkey;
                if (h != null) h();
            }
            base.WndProc(ref m);
        }
    }

    // 노트북 역할: 데스크탑에 접속한다
    sealed class Client
    {
        readonly Config cfg;
        readonly BlockingCollection<KeyValuePair<byte, byte[]>> outbox = new BlockingCollection<KeyValuePair<byte, byte[]>>();
        volatile Session current;
        volatile TcpClient socket;
        public event Action StateChanged;
        public event Action<byte, byte[]> Received;

        public Client(Config cfg) { this.cfg = cfg; }

        public bool Connected { get { return current != null; } }
        public string Peer { get { Session s = current; return s == null ? null : s.Peer; } }
        public volatile string PeerName;   // 연결된 데스크탑의 이름

        // 보낼 메시지를 줄에 세운다 (키보드 훅 안에서도 멈추지 않도록 실제 전송은 다른 스레드가 한다)
        public bool Post(byte type, byte[] data)
        {
            if (current == null) return false;
            outbox.Add(new KeyValuePair<byte, byte[]>(type, data));
            return true;
        }

        // 줄을 세우지 않고 다 나갈 때까지 기다려 보낸다 (파일처럼 큰 것을 보낼 때: 줄에 쌓아 두면 메모리가 넘친다)
        public bool SendNow(byte type, byte[] data)
        {
            Session s = current;
            return s != null && s.Send(type, data);
        }

        // 연결 정보가 바뀌었을 때 지금 연결을 끊고 다시 붙는다
        public void Reconnect()
        {
            TcpClient c = socket;
            if (c != null) try { c.Close(); } catch { }
        }

        public void Start()
        {
            Thread t = new Thread(ConnectLoop);
            t.IsBackground = true;
            t.Start();
            Thread w = new Thread(SendLoop);
            w.IsBackground = true;
            w.Start();
        }

        void Notify()
        {
            Action h = StateChanged;
            if (h != null) h();
        }

        void SendLoop()
        {
            foreach (KeyValuePair<byte, byte[]> item in outbox.GetConsumingEnumerable())
            {
                Session s = current;
                if (s != null) s.Send(item.Key, item.Value);
            }
        }

        void ConnectLoop()
        {
            int index = 0;
            while (true)
            {
                List<KeyValuePair<Peer, string>> targets = cfg.Targets();
                if (targets.Count == 0) { Thread.Sleep(1000); continue; }
                KeyValuePair<Peer, string> target = targets[index++ % targets.Count];
                string host = target.Value;
                try { Run(target.Key, host); }
                catch (Exception e) { Log.Write("데스크탑 연결 실패: " + host + " (" + e.Message + ")"); }
                Thread.Sleep(1000);
            }
        }

        void Run(Peer peer, string host)
        {
            TcpClient c = new TcpClient();
            socket = c;
            bool authed = false;
            System.Threading.Timer ping = null;
            try
            {
                IAsyncResult ar = c.BeginConnect(host, peer.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(3000)) throw new Exception("응답 없음");
                c.EndConnect(ar);
                c.NoDelay = true;
                c.ReceiveTimeout = 5000;
                c.SendTimeout = 3000;
                NetworkStream s = c.GetStream();

                byte[] hello = new byte[20];
                hello[0] = (byte)'K'; hello[1] = (byte)'B'; hello[2] = (byte)'S'; hello[3] = (byte)'2';
                byte[] cn = new byte[16];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(cn);
                Buffer.BlockCopy(cn, 0, hello, 4, 16);
                s.Write(hello, 0, 20);
                byte[] sn = Session.ReadExact(s, 16);
                byte[] nonces = new byte[32];
                Buffer.BlockCopy(cn, 0, nonces, 0, 16);
                Buffer.BlockCopy(sn, 0, nonces, 16, 16);

                Session sess = new Session(host, s, peer.Key, nonces, true);
                sess.Send(Msg.Ping, new byte[0]);
                ping = new System.Threading.Timer(delegate(object st) { sess.Send(Msg.Ping, new byte[0]); }, null, 1000, 1000);

                while (true)
                {
                    byte[] m = sess.Receive();
                    if (!authed)
                    {
                        // 데스크탑이 같은 키로 서명한 신호를 보냈다 = 서로 확인됨
                        authed = true;
                        PeerName = peer.Name;
                        current = sess;
                        Log.Write("데스크탑 연결됨: " + peer.Name + " (" + host + ")");
                        Notify();
                    }
                    if (m[0] != Msg.Ping)
                    {
                        Action<byte, byte[]> h = Received;
                        if (h != null)
                        {
                            byte[] d = new byte[m.Length - 1];
                            Buffer.BlockCopy(m, 1, d, 0, d.Length);
                            h(m[0], d);
                        }
                    }
                }
            }
            finally
            {
                if (ping != null) ping.Dispose();
                try { c.Close(); } catch { }
                if (authed)
                {
                    current = null;
                    Log.Write("데스크탑 연결 끊김: " + host);
                    Notify();
                }
            }
        }
    }

    // 노트북 역할: 키보드를 가로채 데스크탑으로 보내고, 전환 단축키를 처리한다.
    // 기능 번호: 0 키보드 -> 데스크탑, 1 트랙패드 -> 데스크탑, 2 데스크탑 마우스 -> 노트북
    sealed class LaptopInput
    {
        readonly Config cfg;
        readonly Client client;
        readonly MouseCapture capture;
        readonly Native.HookProc proc;
        IntPtr hook = IntPtr.Zero;

        public bool KbRemote;
        public volatile bool PcMouse;
        public int Recording = -1; // 설정 창에서 단축키 입력을 기다리는 기능 번호
        public event Action Changed;
        public event Action Leaving;   // 입력이 데스크탑으로 넘어간다 (클립보드를 넘겨줄 때)

        void RaiseLeaving()
        {
            Action h = Leaving;
            if (h != null) h();
        }

        readonly HashSet<uint> modsDown = new HashSet<uint>();
        readonly HashSet<uint> remoteDown = new HashSet<uint>(); // 데스크탑으로 '누름'을 보낸 키
        readonly HashSet<uint> swallowed = new HashSet<uint>();
        uint tapVk, lastTapVk;
        int tapAt, lastTapAt;

        public LaptopInput(Config cfg, Client client)
        {
            this.cfg = cfg;
            this.client = client;
            capture = new MouseCapture(client.Post, delegate { return client.Connected; }, false);
            proc = KeyProc; // GC 가 수거하지 않도록 필드로 유지
        }

        public bool PtrRemote { get { return capture.Active; } }

        public void Install()
        {
            hook = Native.SetWindowsHookEx(13, proc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) Log.Write("키보드 훅 설치 실패. 오류 " + Marshal.GetLastWin32Error());
        }

        public void Uninstall()
        {
            capture.Stop();
            if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
        }

        void Raise()
        {
            Action h = Changed;
            if (h != null) h();
        }

        void SendState()
        {
            client.Post(Msg.MacState, new byte[] { (byte)((KbRemote ? 1 : 0) | (capture.Active ? 2 : 0)) });
        }

        public void SetKeyboard(bool on)
        {
            if (on == KbRemote) return;
            if (on && !client.Connected) { System.Media.SystemSounds.Beep.Play(); return; }
            KbRemote = on;
            Log.Write(on ? "키보드 -> 데스크탑" : "키보드 -> 노트북");
            if (on) RaiseLeaving();
            if (!on)
            {
                remoteDown.Clear();
                client.Post(Msg.ReleaseAll, new byte[0]);
            }
            SendState();
            if (cfg.LinkPointer) SetPointer(on);
            Raise();
        }

        public void SetPointer(bool on)
        {
            if (on == capture.Active) return;
            if (on)
            {
                if (PcMouse) client.Post(Msg.PcMouseRequest, new byte[] { 0 });
                if (!capture.Start()) { System.Media.SystemSounds.Beep.Play(); return; }
            }
            else capture.Stop();
            if (on) RaiseLeaving();
            SendState();
            Raise();
        }

        public void Fire(int action)
        {
            if (action == 0) SetKeyboard(!KbRemote);
            else if (action == 1) SetPointer(!capture.Active);
            else if (!client.Connected) System.Media.SystemSounds.Beep.Play();
            else client.Post(Msg.PcMouseRequest, new byte[] { 2 }); // 데스크탑이 켜고 끈 뒤 결과를 알려 준다
        }

        public void SetHotkey(int action, Hotkey h)
        {
            if (h.Kind != 0)
                for (int i = 0; i < cfg.LaptopHotkeys.Length; i++)
                    if (i != action && cfg.LaptopHotkeys[i].Same(h)) cfg.LaptopHotkeys[i] = new Hotkey(0, 0, 0);
            cfg.LaptopHotkeys[action] = h;
            try { cfg.Save(); } catch (Exception e) { Log.Write("설정 저장 실패: " + e.Message); }
            Raise();
        }

        // 데스크탑이 '마우스를 보내기 시작/중지했다'고 알려 왔을 때 (UI 스레드)
        public void SetPcMouse(bool on)
        {
            if (on == PcMouse) return;
            if (on && capture.Active) SetPointer(false);
            PcMouse = on;
            if (!on) { Injector.ReleaseButtons(); Injector.ReleaseKeys(); edgeSide = -1; RaiseLeaving(); }
            // 키보드가 마우스를 따라간다: 마우스가 이 노트북에 오면 키보드도 여기, 데스크탑으로 가면 키보드도 데스크탑
            if (cfg.KbFollow && client.Connected) SetKeyboard(!on);
            Log.Write(on ? "데스크탑 마우스 -> 노트북 시작" : "데스크탑 마우스 -> 노트북 종료");
            Raise();
        }

        // 데스크탑의 마우스가 화면 끝을 넘어 들어왔다: 맞은편 끝에 커서를 놓는다.
        // side 는 데스크탑에서 본 이 노트북의 위치 (0 왼쪽, 1 오른쪽, 2 위, 3 아래)
        volatile int edgeSide = -1;
        int overshoot;

        public void EdgeEnter(int side, int frac)
        {
            Rectangle b = SystemInformation.VirtualScreen;
            int alongY = b.Top + (int)((long)frac * (b.Height - 1) / 65535), alongX = b.Left + (int)((long)frac * (b.Width - 1) / 65535);
            switch (side)
            {
                case 0: Native.SetCursorPos(b.Right - 3, alongY); break;
                case 1: Native.SetCursorPos(b.Left + 2, alongY); break;
                case 2: Native.SetCursorPos(alongX, b.Bottom - 3); break;
                default: Native.SetCursorPos(alongX, b.Top + 2); break;
            }
            overshoot = 0;
            edgeSide = side;
        }

        // 들어온 쪽 끝에서 계속 바깥으로 밀면 데스크탑으로 돌아간다
        void CheckEdgeLeave(int dx, int dy)
        {
            int side = edgeSide;
            if (side < 0) return;
            Rectangle b = SystemInformation.VirtualScreen;
            Native.POINT cur;
            Native.GetCursorPos(out cur);
            int push; bool atEdge;
            switch (side)
            {
                case 0: push = dx; atEdge = cur.x >= b.Right - 1; break;
                case 1: push = -dx; atEdge = cur.x <= b.Left; break;
                case 2: push = dy; atEdge = cur.y >= b.Bottom - 1; break;
                default: push = -dy; atEdge = cur.y <= b.Top; break;
            }
            if (atEdge && push > 0) overshoot += push;
            else if (push < 0 || !atEdge) overshoot = 0;
            if (overshoot < 24) return;
            edgeSide = -1;
            int frac = side < 2
                ? (int)((long)(cur.y - b.Top) * 65535 / Math.Max(1, b.Height - 1))
                : (int)((long)(cur.x - b.Left) * 65535 / Math.Max(1, b.Width - 1));
            frac = Math.Min(65535, Math.Max(0, frac));
            client.Post(Msg.EdgeLeave, new byte[] { (byte)(frac >> 8), (byte)frac });
        }

        // 데스크탑 마우스·키보드 입력을 이 노트북에 넣는다 (수신 스레드에서 바로 호출)
        public void InjectMouse(byte type, byte[] d)
        {
            if (type == Msg.ReleaseAll) { Injector.ReleaseKeys(); return; }
            if (!PcMouse) return;
            if (type == Msg.RawKey && d.Length >= 3) Injector.RawKey((d[0] << 8) | d[1], d[2] != 0);
            else if (type == Msg.EdgeEnter && d.Length >= 3) EdgeEnter(d[0], (d[1] << 8) | d[2]);
            else if (type == Msg.MouseMove && d.Length >= 4)
            {
                int dx = S16(d, 0), dy = S16(d, 2);
                Injector.MouseMove(dx, dy);
                CheckEdgeLeave(dx, dy);
            }
            else if (type == Msg.MouseButton && d.Length >= 2) Injector.MouseButton(d[0], d[1] != 0);
            else if (type == Msg.Scroll && d.Length >= 4) Injector.Scroll(S16(d, 0), S16(d, 2));
        }

        static int S16(byte[] m, int off) { return (short)((m[off] << 8) | m[off + 1]); }

        // 연결이 끊기면 모든 입력을 이 노트북으로 되돌린다 (UI 스레드)
        public void OnDisconnected()
        {
            KbRemote = false;
            remoteDown.Clear();
            capture.Stop();
            if (PcMouse) { PcMouse = false; edgeSide = -1; Injector.ReleaseButtons(); Injector.ReleaseKeys(); }
            Raise();
        }

        static bool IsModifier(uint vk)
        {
            return (vk >= 0xA0 && vk <= 0xA5) || vk == 0x5B || vk == 0x5C;
        }

        uint CurrentMods()
        {
            uint m = 0;
            if (modsDown.Contains(0xA4) || modsDown.Contains(0xA5)) m |= 1;
            if (modsDown.Contains(0xA2) || modsDown.Contains(0xA3)) m |= 2;
            if (modsDown.Contains(0xA0) || modsDown.Contains(0xA1)) m |= 4;
            if (modsDown.Contains(0x5B) || modsDown.Contains(0x5C)) m |= 8;
            return m;
        }

        void SendRaw(uint vk, uint scan, bool ext, bool down)
        {
            int code;
            // 한/영·한자 키와 스캔코드가 없는 키는 가상키로, 나머지는 스캔코드로 보낸다
            if (vk == 0x15 || vk == 0x19 || (scan & 0xFF) == 0) code = KeyMap.Vk | (int)(vk & 0xFF);
            else code = (int)(scan & 0xFF) | (ext ? KeyMap.Ext : 0);
            client.Post(Msg.RawKey, new byte[] { (byte)(code >> 8), (byte)code, (byte)(down ? 1 : 0) });
            if (down) Awake.Note();
        }

        void ResetTaps() { tapVk = 0; lastTapVk = 0; }

        IntPtr KeyProc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                Native.KBDLLHOOKSTRUCT k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                if ((k.flags & 0x10) == 0) // 프로그램이 넣은 입력은 건드리지 않는다
                {
                    bool swallow;
                    try { swallow = HandleKey(k.vkCode, k.scanCode, (k.flags & 1) != 0, (k.flags & 0x80) == 0); }
                    catch (Exception e) { Log.Write("키 처리 오류: " + e.Message); swallow = false; }
                    if (swallow) return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(hook, code, wParam, lParam);
        }

        // true 를 돌려주면 이 노트북에는 입력되지 않는다.
        // 이 노트북에서 눌린 채 전환된 키의 '뗌'은 그대로 통과시킨다 (그러지 않으면 키가 눌린 채로 남는다).
        bool HandleKey(uint vk, uint scan, bool ext, bool down)
        {
            int now = Environment.TickCount;

            if (IsModifier(vk))
            {
                bool wasDown = modsDown.Contains(vk);
                if (down) modsDown.Add(vk); else modsDown.Remove(vk);

                bool swallow = false;
                if (KbRemote)
                {
                    if (down) { remoteDown.Add(vk); SendRaw(vk, scan, ext, true); swallow = true; }
                    else if (remoteDown.Remove(vk)) { SendRaw(vk, scan, ext, false); swallow = true; }
                }

                // 수정 키 하나를 빠르게 두 번 누르는 단축키
                if (down)
                {
                    if (!wasDown)
                    {
                        if (modsDown.Count == 1) { tapVk = vk; tapAt = now; }
                        else ResetTaps();
                    }
                }
                else if (tapVk == vk && now - tapAt < 300)
                {
                    tapVk = 0;
                    if (lastTapVk == vk && now - lastTapAt < 450)
                    {
                        lastTapVk = 0;
                        Hotkey h = new Hotkey(1, vk, 0);
                        if (Recording >= 0)
                        {
                            int target = Recording;
                            Recording = -1;
                            SetHotkey(target, h);
                        }
                        else
                        {
                            for (int i = 0; i < cfg.LaptopHotkeys.Length; i++)
                                if (cfg.LaptopHotkeys[i].Same(h)) Fire(i);
                        }
                    }
                    else { lastTapVk = vk; lastTapAt = now; }
                }
                else ResetTaps();
                return swallow;
            }

            ResetTaps();
            if (!down)
            {
                if (swallowed.Remove(vk)) return true;
                if (remoteDown.Remove(vk)) { SendRaw(vk, scan, ext, false); return true; }
                return false;
            }

            if (swallowed.Contains(vk)) return true; // 단축키로 쓴 키의 자동 반복
            uint mods = CurrentMods();
            bool functionKey = vk >= 0x70 && vk <= 0x87;

            if (Recording >= 0)
            {
                if (vk == 0x1B) { Recording = -1; Raise(); }
                else if (mods != 0 || functionKey)
                {
                    int target = Recording;
                    Recording = -1;
                    SetHotkey(target, new Hotkey(2, vk, mods));
                }
                else System.Media.SystemSounds.Beep.Play(); // 글자 키 하나만으로는 단축키를 만들지 않는다
                swallowed.Add(vk);
                return true;
            }

            if (mods != 0 || functionKey)
            {
                bool fired = false;
                for (int i = 0; i < cfg.LaptopHotkeys.Length; i++)
                {
                    Hotkey h = cfg.LaptopHotkeys[i];
                    if (h.Kind == 2 && h.Vk == vk && h.Mods == mods) { Fire(i); fired = true; }
                }
                if (fired) { swallowed.Add(vk); return true; }
            }

            if (!KbRemote) return false;
            remoteDown.Add(vk);
            SendRaw(vk, scan, ext, true);
            return true;
        }
    }

    sealed class SettingsForm : Form
    {
        static readonly string[] ActionNames = { "키보드 → 데스크탑", "트랙패드 → 데스크탑", "데스크탑 마우스 → 노트북" };

        readonly TrayApp app;
        readonly Label status = new Label();
        readonly RadioButton roleDesktop = new RadioButton();
        readonly RadioButton roleLaptop = new RadioButton();
        readonly TextBox hotkey = new TextBox();
        readonly CheckBox auto = new CheckBox();
        readonly Label copied = new Label();
        readonly Label peer = new Label();
        readonly Label pasteResult = new Label();
        readonly Label[] hkLabels = new Label[3];
        readonly Button[] hkButtons = new Button[3];
        readonly CheckBox link = new CheckBox();
        readonly CheckBox pmKeyboard = new CheckBox();
        readonly CheckBox edgeOn = new CheckBox();
        readonly ComboBox edgeMonitor = new ComboBox();
        readonly ComboBox edgeSide = new ComboBox();

        public SettingsForm(TrayApp app)
        {
            this.app = app;
            bool laptop = app.Config.IsLaptop;
            SuspendLayout();
            Text = "KeyHop 설정";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Malgun Gothic", 9F);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            status.SetBounds(16, 14, 428, 22);
            status.Font = new Font(Font, FontStyle.Bold);
            Controls.Add(status);

            GroupBox role = new GroupBox();
            role.Text = "이 PC 의 역할";
            role.SetBounds(16, 44, 428, 76);
            roleDesktop.Text = "데스크탑 — 노트북의 키보드·트랙패드 입력을 받습니다";
            roleDesktop.SetBounds(12, 22, 404, 22);
            roleLaptop.Text = "노트북 — 이 PC 의 키보드·트랙패드를 데스크탑에 빌려줍니다";
            roleLaptop.SetBounds(12, 46, 404, 22);
            roleDesktop.Checked = !laptop;
            roleLaptop.Checked = laptop;
            roleDesktop.Click += delegate { OnRoleClicked(); };
            roleLaptop.Click += delegate { OnRoleClicked(); };
            role.Controls.Add(roleDesktop);
            role.Controls.Add(roleLaptop);
            Controls.Add(role);

            int y = 128;
            if (!laptop)
            {
                GroupBox pair = new GroupBox();
                pair.Text = "노트북 연결";
                pair.SetBounds(16, y, 428, 108);
                Label pairHelp = new Label();
                pairHelp.Text = "연결 코드를 복사해 노트북으로 보낸 뒤, 노트북의 KeyHop 설정에서\r\n'클립보드에서 연결 코드 붙여넣기'를 누르세요.\r\n코드에 암호화 키가 들어 있으니 다른 사람과 공유하지 마세요.";
                pairHelp.SetBounds(12, 22, 404, 50);
                Button copy = new Button();
                copy.Text = "연결 코드 복사";
                copy.SetBounds(12, 74, 130, 26);
                copy.Click += delegate
                {
                    Clipboard.SetText(app.Config.PairingCode());
                    copied.Text = "복사했습니다";
                };
                copied.SetBounds(152, 79, 200, 20);
                pair.Controls.Add(pairHelp);
                pair.Controls.Add(copy);
                pair.Controls.Add(copied);
                Controls.Add(pair);
                y += 116;

                GroupBox mouse = new GroupBox();
                mouse.Text = "이 PC 의 마우스로 노트북 조작";
                mouse.SetBounds(16, y, 428, 216);
                Label hkLabel = new Label();
                hkLabel.Text = "전환 단축키";
                hkLabel.SetBounds(12, 27, 80, 20);
                hotkey.SetBounds(96, 24, 170, 23);
                hotkey.ReadOnly = true;
                hotkey.BackColor = SystemColors.Window;
                hotkey.KeyDown += OnHotkeyKeyDown;
                Button clear = new Button();
                clear.Text = "지우기";
                clear.SetBounds(276, 23, 70, 26);
                clear.Click += delegate { app.SetPcMouseHotkey(0, 0); RefreshAll(); };
                Label hkHelp = new Label();
                hkHelp.Text = "칸을 클릭하고 원하는 조합을 누르세요 (예: Ctrl+Alt+M).\r\n켜면 이 PC 의 마우스가 노트북을 조작하고, 다시 누르면 돌아옵니다.";
                hkHelp.SetBounds(12, 56, 404, 40);
                mouse.Controls.Add(hkLabel);
                mouse.Controls.Add(hotkey);
                mouse.Controls.Add(clear);
                mouse.Controls.Add(hkHelp);

                pmKeyboard.Text = "마우스가 노트북에 가 있는 동안 이 PC 의 키보드도 노트북으로";
                pmKeyboard.SetBounds(12, 100, 404, 22);
                pmKeyboard.Checked = app.Config.PmKeyboard;
                pmKeyboard.Click += delegate { app.Config.PmKeyboard = pmKeyboard.Checked; app.EdgeSettingsChanged(); };
                edgeOn.Text = "마우스를 화면 끝으로 넘기면 노트북으로 이동";
                edgeOn.SetBounds(12, 126, 404, 22);
                edgeOn.Checked = app.Config.EdgeEnabled;
                Label edgeLabel = new Label();
                edgeLabel.Text = "노트북 위치";
                edgeLabel.SetBounds(30, 155, 76, 20);
                edgeMonitor.DropDownStyle = ComboBoxStyle.DropDownList;
                edgeMonitor.SetBounds(108, 152, 176, 23);
                Screen[] screens = Screen.AllScreens;
                for (int i = 0; i < screens.Length; i++)
                    edgeMonitor.Items.Add("모니터 " + screens[i].DeviceName.TrimEnd('\0').Replace("\\\\.\\DISPLAY", "") + (screens[i].Primary ? " (주)" : "") + "  " + screens[i].Bounds.Width + "×" + screens[i].Bounds.Height);
                edgeMonitor.SelectedIndex = app.Config.EdgeMonitor < screens.Length ? app.Config.EdgeMonitor : 0;
                Label edgeOf = new Label();
                edgeOf.Text = "의";
                edgeOf.SetBounds(288, 155, 18, 20);
                edgeSide.DropDownStyle = ComboBoxStyle.DropDownList;
                edgeSide.SetBounds(308, 152, 84, 23);
                edgeSide.Items.AddRange(new object[] { "왼쪽", "오른쪽", "위", "아래" });
                edgeSide.SelectedIndex = app.Config.EdgeSide;
                Label edgeHelp = new Label();
                edgeHelp.Text = "그 끝을 넘으면 노트북으로 가고, 노트북의 반대쪽 끝을 넘으면 돌아옵니다.";
                edgeHelp.ForeColor = SystemColors.GrayText;
                edgeHelp.SetBounds(12, 184, 410, 20);
                EventHandler edgeChanged = delegate
                {
                    app.Config.EdgeEnabled = edgeOn.Checked;
                    app.Config.EdgeMonitor = Math.Max(0, edgeMonitor.SelectedIndex);
                    app.Config.EdgeSide = Math.Max(0, edgeSide.SelectedIndex);
                    edgeMonitor.Enabled = edgeSide.Enabled = edgeOn.Checked;
                    app.EdgeSettingsChanged();
                };
                edgeMonitor.Enabled = edgeSide.Enabled = edgeOn.Checked;
                edgeOn.Click += edgeChanged;
                edgeMonitor.SelectionChangeCommitted += edgeChanged;
                edgeSide.SelectionChangeCommitted += edgeChanged;
                mouse.Controls.Add(pmKeyboard);
                mouse.Controls.Add(edgeOn);
                mouse.Controls.Add(edgeLabel);
                mouse.Controls.Add(edgeMonitor);
                mouse.Controls.Add(edgeOf);
                mouse.Controls.Add(edgeSide);
                mouse.Controls.Add(edgeHelp);
                Controls.Add(mouse);
                y += 224;
            }
            else
            {
                GroupBox conn = new GroupBox();
                conn.Text = "데스크탑 연결 (최대 " + Config.MaxPeers + "대)";
                conn.SetBounds(16, y, 428, 158);
                peer.SetBounds(12, 22, 404, 58);   // 저장된 데스크탑을 한 줄에 하나씩
                Button paste = new Button();
                paste.Text = "클립보드에서 연결 코드 붙여넣기";
                paste.SetBounds(12, 84, 220, 26);
                paste.Click += delegate
                {
                    string text = "";
                    try { text = Clipboard.GetText(); } catch { }
                    switch (app.Config.ApplyPairingCode(text))
                    {
                        case 1: pasteResult.Text = "데스크탑을 추가했습니다"; app.Reconnect(); break;
                        case 2: pasteResult.Text = "저장된 주소를 고쳤습니다"; app.Reconnect(); break;
                        case 3: pasteResult.Text = "자리가 없습니다 (하나를 지우세요)"; break;
                        default: pasteResult.Text = "연결 코드가 아닙니다"; break;
                    }
                    RefreshAll();
                };
                pasteResult.SetBounds(242, 89, 174, 20);
                Label connHelp = new Label();
                connHelp.Text = "데스크탑의 KeyHop 설정에서 '연결 코드 복사'로 복사한 코드를 가져오세요.\r\n고르거나 지우려면 트레이 메뉴의 '연결할 데스크탑'을 쓰세요.";
                connHelp.ForeColor = SystemColors.GrayText;
                connHelp.SetBounds(12, 116, 404, 36);
                conn.Controls.Add(peer);
                conn.Controls.Add(paste);
                conn.Controls.Add(pasteResult);
                conn.Controls.Add(connHelp);
                Controls.Add(conn);
                y += 166;

                GroupBox keys = new GroupBox();
                keys.Text = "전환 단축키";
                keys.SetBounds(16, y, 428, 158);
                for (int i = 0; i < 3; i++)
                {
                    int idx = i;
                    Label name = new Label();
                    name.Text = ActionNames[i];
                    name.SetBounds(12, 26 + i * 30, 150, 20);
                    hkLabels[i] = new Label();
                    hkLabels[i].SetBounds(164, 26 + i * 30, 126, 20);
                    hkButtons[i] = new Button();
                    hkButtons[i].Text = "변경";
                    hkButtons[i].SetBounds(292, 22 + i * 30, 58, 26);
                    hkButtons[i].Click += delegate { app.ToggleRecording(idx); };
                    Button clear = new Button();
                    clear.Text = "지우기";
                    clear.SetBounds(354, 22 + i * 30, 62, 26);
                    clear.Click += delegate { app.ClearLaptopHotkey(idx); };
                    keys.Controls.Add(name);
                    keys.Controls.Add(hkLabels[i]);
                    keys.Controls.Add(hkButtons[i]);
                    keys.Controls.Add(clear);
                }
                Label keysHelp = new Label();
                keysHelp.Text = "'변경'을 누른 뒤 조합(예: Ctrl+Alt+M)을 누르거나, Ctrl·Alt·Shift 중 하나를\r\n빠르게 두 번 누르세요. Esc 로 취소합니다.";
                keysHelp.ForeColor = SystemColors.GrayText;
                keysHelp.SetBounds(12, 116, 404, 36);
                keys.Controls.Add(keysHelp);
                Controls.Add(keys);
                y += 166;

                link.Text = "키보드를 전환할 때 트랙패드도 함께 전환";
                link.SetBounds(18, y, 400, 22);
                link.Click += delegate
                {
                    app.Config.LinkPointer = link.Checked;
                    try { app.Config.Save(); } catch { }
                };
                Controls.Add(link);
                y += 28;
            }

            auto.Text = "Windows 시작 시 자동 실행";
            auto.SetBounds(18, y, 300, 22);
            auto.Click += delegate { app.SetAutoStart(auto.Checked); };
            Controls.Add(auto);
            y += 30;

            Button close = new Button();
            close.Text = "닫기";
            close.SetBounds(364, y, 80, 28);
            close.Click += delegate { Close(); };
            Controls.Add(close);
            y += 40;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(460, y);
            ResumeLayout(false);
            PerformLayout();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            copied.Text = "";
            pasteResult.Text = "";
            auto.Checked = TrayApp.AutoStartEnabled();
            RefreshAll();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            app.CancelRecording();
            base.OnFormClosed(e);
        }

        public void RefreshAll()
        {
            Config c = app.Config;
            status.Text = app.StatusText;
            if (!c.IsLaptop)
            {
                hotkey.Text = TrayApp.HotkeyText(c.PmHotkeyMods, c.PmHotkeyVk);
                return;
            }
            peer.Text = c.Paired ? app.PeerList() : "아직 데스크탑과 연결하지 않았습니다.";
            link.Checked = c.LinkPointer;
            for (int i = 0; i < 3; i++)
            {
                bool rec = app.RecordingAction == i;
                hkLabels[i].Text = rec ? "입력 대기 중…" : c.LaptopHotkeys[i].Text;
                hkButtons[i].Text = rec ? "취소" : "변경";
            }
        }

        void OnRoleClicked()
        {
            bool wantLaptop = roleLaptop.Checked;
            if (wantLaptop == app.Config.IsLaptop) return;
            DialogResult r = MessageBox.Show(this,
                "역할을 바꾸면 KeyHop 가 다시 시작됩니다. 계속할까요?", "KeyHop",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (r != DialogResult.OK)
            {
                roleDesktop.Checked = !app.Config.IsLaptop;
                roleLaptop.Checked = app.Config.IsLaptop;
                return;
            }
            app.ChangeRole(wantLaptop ? "laptop" : "desktop");
        }

        void OnHotkeyKeyDown(object sender, KeyEventArgs e)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            Keys k = e.KeyCode;
            if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin) return;
            uint mods = (uint)((e.Alt ? 1 : 0) | (e.Control ? 2 : 0) | (e.Shift ? 4 : 0));
            bool functionKey = k >= Keys.F1 && k <= Keys.F24;
            if (mods == 0 && !functionKey) return; // 글자 키 하나만으로는 단축키를 만들지 않는다
            if (!app.SetPcMouseHotkey(mods, (uint)k))
                MessageBox.Show(this, "다른 프로그램이 이미 쓰는 단축키입니다. 다른 조합을 눌러 주세요.", "KeyHop");
            RefreshAll();
        }
    }

    sealed class TrayApp : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "KeyHop";

        public readonly Config Config;
        public string StatusText = "";

        readonly NotifyIcon tray = new NotifyIcon();
        readonly MessageWindow ui = new MessageWindow();
        readonly string dir;
        readonly MenuItem stateItem = new MenuItem("대기 중");
        readonly MenuItem[] toggleItems;

        // 데스크탑 역할
        readonly Server server;
        readonly MouseCapture pcMouse;
        // 노트북 역할
        readonly Client client;
        readonly LaptopInput laptop;

        SettingsForm settings;
        IntPtr iconHandle = IntPtr.Zero;
        bool hotkeyRegistered;
        object pmTarget;       // 마우스를 보내고 있는 상대 연결
        System.Windows.Forms.Timer hotkeyRetry;
        int hotkeyRetries;
        EdgeWatch edge;
        KeyCapture keyCap;
        readonly MenuItem updateItem = new MenuItem("");
        bool updateBusy, updateNotified;
        // 클립보드·파일·잠금
        Transfers transfers;
        uint clipSeq;                   // 마지막으로 주고받았을 때의 클립보드 순번
        int lastRemoteLock = Environment.TickCount - 60000;
        string lastReceived;            // 마지막으로 받은 파일
        int fileBalloonAt = Environment.TickCount - 60000;

        public TrayApp(Config cfg, string dir)
        {
            Config = cfg;
            this.dir = dir;
            IntPtr force = ui.Handle; // UI 스레드로 호출을 넘기고 단축키를 받기 위한 핸들 생성

            stateItem.Enabled = false;
            List<MenuItem> items = new List<MenuItem>();
            items.Add(stateItem);
            items.Add(new MenuItem("-"));
            if (cfg.IsLaptop)
            {
                string[] names = { "키보드 → 데스크탑", "트랙패드 → 데스크탑", "데스크탑 마우스 → 노트북" };
                toggleItems = new MenuItem[3];
                for (int i = 0; i < 3; i++)
                {
                    int idx = i;
                    toggleItems[i] = new MenuItem(names[i]);
                    toggleItems[i].Click += delegate { laptop.Fire(idx); };
                    items.Add(toggleItems[i]);
                }
            }
            else
            {
                toggleItems = new MenuItem[] { new MenuItem("이 PC 의 마우스로 노트북 조작") };
                toggleItems[0].Click += delegate { SetPcMouse(2); };
                items.Add(toggleItems[0]);
            }
            items.Add(new MenuItem("-"));
            if (cfg.IsLaptop)
            {
                MenuItem followItem = new MenuItem("키보드가 데스크탑 마우스를 따라가기");
                followItem.Checked = cfg.KbFollow;
                followItem.Click += delegate
                {
                    cfg.KbFollow = !cfg.KbFollow;
                    followItem.Checked = cfg.KbFollow;
                    cfg.Save();
                };
                items.Add(followItem);
            }
            MenuItem badgeItem = new MenuItem("원격 조작 중일 때 화면 구석에 캐릭터 표시");
            badgeItem.Checked = cfg.ShowBadge;
            badgeItem.Click += delegate
            {
                cfg.ShowBadge = !cfg.ShowBadge;
                badgeItem.Checked = cfg.ShowBadge;
                cfg.Save();
                Refresh();
            };
            items.Add(badgeItem);

            MenuItem extras = new MenuItem("추가 기능");
            extras.MenuItems.Add(Toggle("클립보드 공유", delegate { return cfg.Clipboard; }, delegate(bool v) { cfg.Clipboard = v; }));
            extras.MenuItems.Add(Toggle("화면을 잠그면 상대 기기도 함께 잠그기", delegate { return cfg.LockTogether; }, delegate(bool v) { cfg.LockTogether = v; }));
            extras.MenuItems.Add(Toggle("입력을 보내는 동안 잠들지 않기", delegate { return cfg.KeepAwake; }, delegate(bool v) { cfg.KeepAwake = v; }));
            extras.MenuItems.Add(Toggle("상대 기기가 보낸 파일 받기", delegate { return cfg.ReceiveFiles; }, delegate(bool v) { cfg.ReceiveFiles = v; }));
            items.Add(extras);
            if (cfg.IsLaptop)
            {
                // 저장된 데스크탑 고르기·지우기. 목록이 바뀔 수 있어서 펼칠 때마다 다시 만든다
                MenuItem peerMenu = new MenuItem("연결할 데스크탑");
                peerMenu.MenuItems.Add(new MenuItem("-"));   // 하위 항목이 있어야 펼칠 수 있다
                peerMenu.Popup += delegate { BuildPeerMenu(peerMenu); };
                items.Add(peerMenu);
                // 데스크탑 키보드의 Ctrl·Alt·Win 을 이 노트북에서 어떤 키로 받을지
                MenuItem modMenu = new MenuItem("데스크탑 키보드의 수정 키");
                string[] modNames = { "Ctrl", "Alt", "Win" }, modIds = { "ctrl", "alt", "win" };
                for (int i = 0; i < 3; i++)
                {
                    int src = i;
                    MenuItem row = new MenuItem(modNames[i] + " →");
                    for (int k = 0; k < 3; k++)
                    {
                        int dst = k;
                        MenuItem choice = new MenuItem(modNames[k]);
                        choice.RadioCheck = true;
                        choice.Checked = cfg.LaptopModifiers[src] == modIds[dst];
                        choice.Click += delegate
                        {
                            cfg.LaptopModifiers[src] = modIds[dst];
                            foreach (MenuItem other in row.MenuItems) other.Checked = other == choice;
                            Injector.ConfigureRaw(cfg.LaptopModifiers);
                            SaveConfig();
                        };
                        row.MenuItems.Add(choice);
                    }
                    modMenu.MenuItems.Add(row);
                }
                items.Add(modMenu);
            }
            else
            {
                // 맥북 키보드로 누른 맥 단축키를 Windows 의 키로 바꾸는 항목들
                MenuItem scMenu = new MenuItem("맥 단축키 변환");
                scMenu.MenuItems.Add(Toggle("한/A 키 → 한/영 (Shift+한/A 는 Caps Lock)",
                    delegate { return cfg.Modifiers.ContainsKey("caps") && cfg.Modifiers["caps"] == "hangul"; },
                    delegate(bool v)
                    {
                        cfg.Modifiers["caps"] = v ? "hangul" : "caps";
                        KeyMap.Configure(cfg.Modifiers);
                    }));
                scMenu.MenuItems.Add(new MenuItem("-"));
                List<string> seen = new List<string>();
                foreach (MacShortcut sc in MacShortcuts.All)
                {
                    if (seen.Contains(sc.Id)) continue;
                    seen.Add(sc.Id);
                    string id = sc.Id;
                    scMenu.MenuItems.Add(Toggle(sc.Title,
                        delegate { return !cfg.ShortcutsOff.Contains(id); },
                        delegate(bool v)
                        {
                            cfg.ShortcutsOff.Remove(id);
                            if (!v) cfg.ShortcutsOff.Add(id);
                            MacShortcuts.SetOff(cfg.ShortcutsOff);
                        }));
                }
                items.Add(scMenu);
            }
            MenuItem sendFile = new MenuItem(cfg.IsLaptop ? "데스크탑으로 파일 보내기..." : "노트북으로 파일 보내기...");
            sendFile.Click += delegate { ChooseFiles(); };
            items.Add(sendFile);
            MenuItem downloads = new MenuItem("받은 파일 보기");
            downloads.Click += delegate { RevealReceived(); };
            items.Add(downloads);
            items.Add(new MenuItem("-"));
            updateItem.Click += delegate { UpdateClicked(); };
            items.Add(updateItem);
            ShowUpdateState();
            MenuItem open = new MenuItem("설정...");
            open.Click += delegate { ShowSettings(); };
            MenuItem folder = new MenuItem("설정 폴더 열기");
            folder.Click += delegate { Process.Start(dir); };
            MenuItem quit = new MenuItem("종료");
            quit.Click += delegate { Quit(); };
            items.Add(open);
            items.Add(folder);
            items.Add(new MenuItem("-"));
            items.Add(quit);
            tray.ContextMenu = new ContextMenu(items.ToArray());
            tray.DoubleClick += delegate { ShowSettings(); };
            tray.Visible = true;
            StartUpdateChecks();
            if (Program.ShowSettingsAtStart)
            {
                System.Windows.Forms.Timer st = new System.Windows.Forms.Timer();
                st.Interval = 500;
                st.Tick += delegate { st.Stop(); ShowSettings(); };
                st.Start();
            }

            if (cfg.IsLaptop)
            {
                client = new Client(cfg);
                laptop = new LaptopInput(cfg, client);
                laptop.Changed += delegate { Refresh(); };
                transfers = new Transfers(client.SendNow);
                laptop.Leaving += QueueClipboard;
                client.StateChanged += delegate
                {
                    if (!client.Connected) transfers.Reset();
                    try { ui.BeginInvoke((MethodInvoker)delegate { if (!client.Connected) laptop.OnDisconnected(); Refresh(); }); } catch { }
                };
                client.Received += delegate(byte type, byte[] d)
                {
                    if (type == Msg.Blob) transfers.Handle(d, 0);
                    else if (type == Msg.Lock) RemoteLock();
                    else if (type == Msg.PcMouseState)
                    {
                        bool on = d.Length > 0 && d[0] != 0;
                        try { ui.BeginInvoke((MethodInvoker)delegate { laptop.SetPcMouse(on); }); } catch { }
                    }
                    else laptop.InjectMouse(type, d);
                };
                laptop.Install();
                SetupTransfers();
                Refresh();
                client.Start();
                if (!cfg.Paired) ShowSettings();
            }
            else
            {
                server = new Server(cfg);
                pcMouse = new MouseCapture(server.Send, delegate { return server.Connected; }, true);
                server.StateChanged += delegate
                {
                    try { ui.BeginInvoke((MethodInvoker)OnServerState); } catch { }
                };
                server.PcMouseRequested += delegate(int mode)
                {
                    try { ui.BeginInvoke((MethodInvoker)delegate { SetPcMouse(mode); }); } catch { }
                };
                server.EdgeLeft += delegate(int frac)
                {
                    try { ui.BeginInvoke((MethodInvoker)delegate { ReturnByEdge(frac); }); } catch { }
                };
                transfers = new Transfers(server.Send);
                server.BlobReceived += delegate(byte[] m) { transfers.Handle(m, 1); };
                server.InputReturned += QueueClipboard;   // 노트북이 입력을 거둬 갔다: 이 PC 에서 복사한 것을 넘겨준다
                server.LockRequested += RemoteLock;
                SetupTransfers();
                keyCap = new KeyCapture(cfg, server.Send, delegate
                {
                    try { ui.BeginInvoke((MethodInvoker)delegate { SetPcMouse(0); }); } catch { }
                });
                edge = new EdgeWatch(cfg, delegate { return server.Connected && !pcMouse.Active; }, EnterByEdge);
                edge.Update();
                ui.Hotkey += delegate { SetPcMouse(2); };
                if (!RegisterHotkey())
                {
                    hotkeyRetry = new System.Windows.Forms.Timer();
                    hotkeyRetry.Interval = 2000;
                    hotkeyRetry.Tick += delegate
                    {
                        if (RegisterHotkey() || ++hotkeyRetries >= 15) hotkeyRetry.Stop();
                    };
                    hotkeyRetry.Start();
                }
                Refresh();
                server.Start();
            }
        }

        void Quit()
        {
            Cleanup();
            Application.Exit();
        }

        // ---- 추가 기능
        void SaveConfig()
        {
            try { Config.Save(); } catch (Exception e) { Log.Write("설정 저장 실패: " + e.Message); }
        }

        // 켜고 끄는 메뉴 항목
        MenuItem Toggle(string text, Func<bool> get, Action<bool> set)
        {
            MenuItem item = new MenuItem(text);
            item.Checked = get();
            item.Click += delegate
            {
                set(!get());
                item.Checked = get();
                SaveConfig();
            };
            return item;
        }

        bool PeerConnected { get { return server != null ? server.Connected : client.Connected; } }

        // 설정 창에 보여 줄 저장된 데스크탑 목록 (한 줄에 하나)
        public string PeerList()
        {
            StringBuilder sb = new StringBuilder();
            string live = client != null && client.Connected ? client.PeerName : null;
            foreach (Peer p in Config.Peers)
                sb.Append((p.Name == live ? "● " : "○ ") + p.Name + "  (" + string.Join(", ", p.Hosts.ToArray()) + ")\r\n");
            return sb.ToString();
        }

        void BuildPeerMenu(MenuItem menu)
        {
            menu.MenuItems.Clear();
            List<Peer> peers = Config.Peers;
            MenuItem auto = new MenuItem("자동 (저장된 데스크탑을 차례로 찾기)");
            auto.RadioCheck = true;
            auto.Checked = Config.PeerSelected < 0;
            auto.Click += delegate { SelectPeer(-1); };
            menu.MenuItems.Add(auto);
            string live = client != null && client.Connected ? client.PeerName : null;
            for (int i = 0; i < peers.Count; i++)
            {
                int index = i;
                MenuItem item = new MenuItem(peers[i].Name + (peers[i].Name == live ? " — 연결됨" : ""));
                item.RadioCheck = true;
                item.Checked = Config.PeerSelected == i;
                item.Click += delegate { SelectPeer(index); };
                menu.MenuItems.Add(item);
            }
            if (peers.Count == 0) return;
            menu.MenuItems.Add(new MenuItem("-"));
            for (int i = 0; i < peers.Count; i++)
            {
                int index = i;
                MenuItem remove = new MenuItem("지우기: " + peers[i].Name);
                remove.Click += delegate
                {
                    try { Config.RemovePeer(index); } catch (Exception e) { Log.Write("설정 저장 실패: " + e.Message); }
                    Reconnect();
                    Refresh();
                };
                menu.MenuItems.Add(remove);
            }
        }

        void SelectPeer(int index)
        {
            Config.PeerSelected = index;
            SaveConfig();
            Reconnect();
            Refresh();
        }

        void SetupTransfers()
        {
            clipSeq = Native.GetClipboardSequenceNumber();
            transfers.AcceptClipboard = delegate { return Config.Clipboard; };
            transfers.AcceptFiles = delegate { return Config.ReceiveFiles; };
            transfers.ClipboardReceived += delegate(byte kind, byte[] data)
            {
                try { ui.BeginInvoke((MethodInvoker)delegate { ApplyClipboard(kind, data); }); } catch { }
            };
            transfers.FileReceived += delegate(string path)
            {
                try { ui.BeginInvoke((MethodInvoker)delegate { FileArrived(path); }); } catch { }
            };
            transfers.FileSent += delegate(string name, bool ok)
            {
                try
                {
                    ui.BeginInvoke((MethodInvoker)delegate
                    {
                        tray.ShowBalloonTip(4000, "KeyHop", (ok ? "파일을 보냈습니다: " : "파일을 보내지 못했습니다: ") + name,
                            ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
                    });
                }
                catch { }
            };
            tray.BalloonTipClicked += delegate
            {
                if (Environment.TickCount - fileBalloonAt < 15000) RevealReceived();
            };
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }

        // 입력이 상대 기기로 넘어갈 때 부른다. 키보드·마우스 훅 안에서는 클립보드를 열 수 없어서 한 박자 뒤에 읽는다.
        void QueueClipboard()
        {
            try { ui.BeginInvoke((MethodInvoker)SendClipboard); } catch { }
        }

        // 마지막으로 주고받은 뒤에 클립보드가 바뀌었으면 상대 기기로 보낸다 (UI 스레드)
        void SendClipboard()
        {
            if (!Config.Clipboard || !PeerConnected) return;
            uint seq = Native.GetClipboardSequenceNumber();
            if (seq == clipSeq) return;
            clipSeq = seq;
            try
            {
                IDataObject data = Clipboard.GetDataObject();
                if (data == null) return;
                // 암호 관리 프로그램 등이 '기록하지 말라'고 표시해 둔 내용은 보내지 않는다
                if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return;
                if (data.GetDataPresent(DataFormats.UnicodeText))
                {
                    string text = data.GetData(DataFormats.UnicodeText) as string;
                    if (!string.IsNullOrEmpty(text))
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"));
                        if (bytes.Length <= Blob.MaxText) transfers.SendBytes(Blob.Text, bytes);
                        return;
                    }
                }
                if (data.GetDataPresent(DataFormats.Bitmap))
                {
                    using (Image img = data.GetData(DataFormats.Bitmap) as Image)
                    {
                        if (img == null) return;
                        using (MemoryStream ms = new MemoryStream())
                        {
                            img.Save(ms, ImageFormat.Png);
                            if (ms.Length <= Blob.MaxImage) transfers.SendBytes(Blob.Image, ms.ToArray());
                        }
                    }
                }
            }
            catch (Exception e) { Log.Write("클립보드를 읽을 수 없음: " + e.Message); }
        }

        // 상대 기기가 보낸 클립보드 내용을 넣는다 (UI 스레드)
        void ApplyClipboard(byte kind, byte[] data)
        {
            try
            {
                if (kind == Blob.Text)
                {
                    string text = Encoding.UTF8.GetString(data).Replace("\r\n", "\n").Replace("\n", "\r\n");
                    if (text.Length == 0) return;
                    Clipboard.SetText(text, TextDataFormat.UnicodeText);
                }
                else
                {
                    using (MemoryStream ms = new MemoryStream(data))
                    using (Image img = Image.FromStream(ms))
                        Clipboard.SetImage(img);
                }
            }
            catch (Exception e) { Log.Write("클립보드에 넣을 수 없음: " + e.Message); }
            clipSeq = Native.GetClipboardSequenceNumber();
        }

        void ChooseFiles()
        {
            if (!PeerConnected) { System.Media.SystemSounds.Beep.Play(); return; }
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = Config.IsLaptop ? "데스크탑으로 보낼 파일" : "노트북으로 보낼 파일";
                dlg.Multiselect = true;
                if (dlg.ShowDialog() != DialogResult.OK) return;
                foreach (string path in dlg.FileNames) transfers.SendFile(path);
            }
        }

        void FileArrived(string path)
        {
            if (path == null)
            {
                tray.ShowBalloonTip(4000, "KeyHop", "파일을 받지 못했습니다.", ToolTipIcon.Warning);
                return;
            }
            lastReceived = path;
            fileBalloonAt = Environment.TickCount;
            tray.ShowBalloonTip(6000, "KeyHop", "파일을 받았습니다: " + Path.GetFileName(path) + "\n눌러서 폴더에서 보기", ToolTipIcon.Info);
        }

        void RevealReceived()
        {
            try
            {
                if (lastReceived != null && File.Exists(lastReceived)) Process.Start("explorer.exe", "/select,\"" + lastReceived + "\"");
                else System.Media.SystemSounds.Beep.Play();
            }
            catch { }
        }

        // 상대 기기가 잠겼다 (수신 스레드)
        void RemoteLock()
        {
            if (!Config.LockTogether) return;
            Log.Write("상대 기기가 잠김 -> 이 PC 도 잠금");
            lastRemoteLock = Environment.TickCount;
            Injector.ReleaseKeys();
            Injector.ReleaseButtons();
            Native.LockWorkStation();
        }

        // 이 PC 가 잠기면 상대 기기도 잠근다
        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason != SessionSwitchReason.SessionLock || !Config.LockTogether) return;
            if (Environment.TickCount - lastRemoteLock < 5000) return; // 상대가 잠겨서 따라 잠근 직후라면 다시 알리지 않는다
            Log.Write("이 PC 가 잠김 -> 상대 기기도 잠금");
            if (server != null) server.Send(Msg.Lock, new byte[0]);
            else client.Post(Msg.Lock, new byte[0]);
        }

        // ---- 업데이트
        void ShowUpdateState()
        {
            if (updateBusy) return;
            updateItem.Enabled = true;
            updateItem.Text = Updater.Latest != null
                ? "새 버전 " + Updater.Latest + " 으로 업데이트"
                : "업데이트 확인 (현재 " + BuildInfo.Version + ")";
        }

        // 시작할 때와 6시간마다 조용히 확인한다
        void StartUpdateChecks()
        {
            if (!Updater.Enabled) return;
            Thread t = new Thread(delegate ()
            {
                Thread.Sleep(20000);
                while (true)
                {
                    try { Updater.Check(); } catch { }
                    try { ui.BeginInvoke((MethodInvoker)delegate { UpdateChecked(false); }); } catch { }
                    Thread.Sleep(6 * 3600 * 1000);
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        void UpdateChecked(bool manual)
        {
            ShowUpdateState();
            if (Updater.Latest != null && (manual || !updateNotified))
            {
                updateNotified = true;
                tray.ShowBalloonTip(8000, "KeyHop", "새 버전 " + Updater.Latest + " 이 있습니다. 트레이 메뉴에서 업데이트할 수 있습니다.", ToolTipIcon.Info);
            }
            else if (manual)
                tray.ShowBalloonTip(4000, "KeyHop", "최신 버전입니다 (" + BuildInfo.Version + ").", ToolTipIcon.Info);
        }

        void UpdateClicked()
        {
            if (updateBusy) return;
            bool install = Updater.Latest != null;
            if (install && File.Exists(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "config.json")))
            {
                // 설치하지 않고 폴더에서 바로 쓰는 경우에는 내려받기 페이지만 연다
                Process.Start(Updater.ReleasePage);
                return;
            }
            updateBusy = true;
            updateItem.Enabled = false;
            updateItem.Text = install ? "새 버전을 내려받는 중..." : "업데이트 확인 중...";
            Thread t = new Thread(delegate ()
            {
                string error = null;
                try
                {
                    if (install) Updater.DownloadAndRun();
                    else Updater.Check();
                }
                catch (Exception ex) { error = ex.Message; }
                try
                {
                    ui.BeginInvoke((MethodInvoker)delegate
                    {
                        updateBusy = false;
                        if (error != null)
                        {
                            Log.Write("업데이트 실패: " + error);
                            ShowUpdateState();
                            tray.ShowBalloonTip(6000, "KeyHop", (install ? "업데이트하지 못했습니다: " : "업데이트를 확인하지 못했습니다: ") + error, ToolTipIcon.Warning);
                        }
                        else if (install) updateItem.Text = "설치 중...";   // 설치 파일이 곧 이 프로그램을 종료시킨다
                        else UpdateChecked(true);
                    });
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        void Cleanup()
        {
            if (pcMouse != null) StopPcMouse();
            if (laptop != null) laptop.Uninstall();
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            tray.Visible = false;
        }

        public void ChangeRole(string role)
        {
            Config.Role = role;
            try { Config.Save(); } catch (Exception e) { Log.Write("설정 저장 실패: " + e.Message); }
            Cleanup();
            Program.ReleaseInstance();
            Application.Restart();
        }

        void ShowSettings()
        {
            if (settings == null || settings.IsDisposed) settings = new SettingsForm(this);
            settings.Show();
            settings.Activate();
        }

        // ---- 노트북 역할에서 설정 창이 쓰는 것들
        public int RecordingAction { get { return laptop == null ? -1 : laptop.Recording; } }

        public void ToggleRecording(int action)
        {
            if (laptop == null) return;
            laptop.Recording = laptop.Recording == action ? -1 : action;
            Refresh();
        }

        public void CancelRecording()
        {
            if (laptop != null) laptop.Recording = -1;
        }

        public void ClearLaptopHotkey(int action)
        {
            if (laptop == null) return;
            laptop.Recording = -1;
            laptop.SetHotkey(action, new Hotkey(0, 0, 0));
        }

        public void Reconnect()
        {
            if (client != null) client.Reconnect();
        }

        // ---- 데스크탑 역할
        void OnServerState()
        {
            // 마우스를 보내던 상대가 끊기거나 바뀌면 마우스를 이 PC 로 되돌린다
            if (pcMouse.Active && server.Current != pmTarget) StopPcMouse();
            if (!server.Connected) transfers.Reset();
            Refresh();
        }

        // mode: 0 끄기, 1 켜기, 2 전환
        void SetPcMouse(int mode)
        {
            bool want = mode == 2 ? !pcMouse.Active : mode == 1;
            if (want)
            {
                pmTarget = server.Current;
                if (!pcMouse.Start()) System.Media.SystemSounds.Beep.Play();
                else
                {
                    if (Config.PmKeyboard) keyCap.Start();
                    QueueClipboard();   // 마우스가 노트북으로 간다: 이 PC 에서 복사한 것을 넘겨준다
                }
            }
            else StopPcMouse();
            Refresh();
        }

        void StopPcMouse()
        {
            if (keyCap != null) keyCap.Stop();
            pcMouse.Stop();
            if (edge != null) edge.Cooldown();
        }

        // 마우스가 화면 끝을 넘어갔다: 마우스(와 키보드)를 노트북으로 보내고, 어디로 들어갈지 알려 준다
        void EnterByEdge(int frac)
        {
            SetPcMouse(1);
            if (pcMouse.Active)
                server.Send(Msg.EdgeEnter, new byte[] { (byte)Config.EdgeSide, (byte)(frac >> 8), (byte)frac });
        }

        // 노트북 화면 끝을 넘어 돌아왔다: 넘어갔던 끝의 같은 높이에 커서를 놓는다
        void ReturnByEdge(int frac)
        {
            if (!pcMouse.Active) return;
            Point p = EdgeWatch.PointOnEdge(Config, frac);
            if (keyCap != null) keyCap.Stop();
            pcMouse.StopAt(p.X, p.Y);
            edge.Cooldown();
            Refresh();
        }

        // 설정 창에서 화면 끝 넘기기 설정을 바꿨을 때
        public void EdgeSettingsChanged()
        {
            try { Config.Save(); } catch (Exception e) { Log.Write("설정 저장 실패: " + e.Message); }
            if (edge != null) edge.Update();
            if (keyCap != null && pcMouse.Active)
            {
                if (Config.PmKeyboard) keyCap.Start(); else keyCap.Stop();
            }
        }

        public bool SetPcMouseHotkey(uint mods, uint vk)
        {
            uint oldMods = Config.PmHotkeyMods, oldVk = Config.PmHotkeyVk;
            Config.PmHotkeyMods = mods;
            Config.PmHotkeyVk = vk;
            if (!RegisterHotkey())
            {
                Config.PmHotkeyMods = oldMods;
                Config.PmHotkeyVk = oldVk;
                RegisterHotkey();
                return false;
            }
            try { Config.Save(); } catch (Exception e) { Log.Write("설정 저장 실패: " + e.Message); }
            Refresh();
            return true;
        }

        bool RegisterHotkey()
        {
            if (hotkeyRegistered) { Native.UnregisterHotKey(ui.Handle, 1); hotkeyRegistered = false; }
            if (Config.PmHotkeyVk == 0) return true;
            hotkeyRegistered = Native.RegisterHotKey(ui.Handle, 1, Config.PmHotkeyMods | 0x4000, Config.PmHotkeyVk);
            int err = Marshal.GetLastWin32Error();
            string name = HotkeyText(Config.PmHotkeyMods, Config.PmHotkeyVk);
            if (hotkeyRegistered) Log.Write("단축키 등록됨: " + name);
            else Log.Write("단축키 등록 실패: " + name + (err == 1409 ? " (다른 프로그램이 이미 쓰고 있습니다)" : " (오류 " + err + ")"));
            return hotkeyRegistered;
        }

        public static string HotkeyText(uint mods, uint vk)
        {
            if (vk == 0) return "(없음)";
            string s = "";
            if ((mods & 2) != 0) s += "Ctrl+";
            if ((mods & 1) != 0) s += "Alt+";
            if ((mods & 4) != 0) s += "Shift+";
            if ((mods & 8) != 0) s += "Win+";
            return s + ((Keys)vk).ToString();
        }

        void Refresh()
        {
            string text;
            Color gray = Color.FromArgb(130, 130, 130), blue = Color.FromArgb(50, 120, 220),
                green = Color.FromArgb(40, 170, 80), orange = Color.FromArgb(230, 140, 30);
            Color color;

            if (Config.IsLaptop)
            {
                bool[] on = { laptop.KbRemote, laptop.PtrRemote, laptop.PcMouse };
                if (!Config.Paired) { text = "데스크탑과 연결되지 않음 — 설정에서 연결 코드를 넣어 주세요"; color = gray; }
                else if (!client.Connected) { text = "데스크탑을 찾는 중…"; color = gray; }
                else
                {
                    List<string> parts = new List<string>();
                    if (on[0]) parts.Add("키보드 → 데스크탑");
                    if (on[1]) parts.Add("트랙패드 → 데스크탑");
                    if (on[2]) parts.Add("데스크탑 마우스 → 노트북");
                    text = parts.Count == 0 ? "데스크탑 연결됨 (" + client.PeerName + ")" : string.Join(", ", parts.ToArray());
                    color = on[2] ? orange : (on[0] || on[1]) ? green : blue;
                }
                string[] names = { "키보드 → 데스크탑", "트랙패드 → 데스크탑", "데스크탑 마우스 → 노트북" };
                for (int i = 0; i < 3; i++)
                {
                    toggleItems[i].Checked = on[i];
                    Hotkey h = Config.LaptopHotkeys[i];
                    toggleItems[i].Text = names[i] + (h.Kind != 0 ? "\t" + h.Text : "");
                }
            }
            else
            {
                int remote = server.MacState;
                if (server.Error != null) { text = server.Error; color = Color.FromArgb(200, 60, 60); }
                else if (pcMouse.Active) { text = "이 PC 의 마우스로 노트북 조작 중"; color = orange; }
                else if (remote == 3) { text = "노트북 키보드·트랙패드 사용 중"; color = green; }
                else if (remote == 1) { text = "노트북 키보드 사용 중"; color = green; }
                else if (remote == 2) { text = "노트북 트랙패드 사용 중"; color = green; }
                else if (server.Connected) { text = "노트북 연결됨 (" + server.Peer + ")"; color = blue; }
                else { text = "노트북 연결 대기 중 (포트 " + Config.Port + ")"; color = gray; }
                toggleItems[0].Checked = pcMouse.Active;
                toggleItems[0].Text = "이 PC 의 마우스로 노트북 조작" + (Config.PmHotkeyVk != 0 ? "\t" + HotkeyText(Config.PmHotkeyMods, Config.PmHotkeyVk) : "");
            }

            StatusText = text;
            stateItem.Text = text;
            string tip = "KeyHop - " + text;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            if (settings != null && !settings.IsDisposed) settings.RefreshAll();

            using (Bitmap bmp = Logo.Render(32, color))
            {
                IntPtr h = bmp.GetHicon();
                tray.Icon = Icon.FromHandle(h);
                if (iconHandle != IntPtr.Zero) Native.DestroyIcon(iconHandle);
                iconHandle = h;
            }

// 이 기기가 원격으로 조작되고 있을 때만 화면 구석에 캐릭터를 띄운다
            bool controlled = Config.IsLaptop ? laptop.PcMouse : server.MacState != 0;
            if (Config.ShowBadge && controlled) Badge.Show(); else Badge.Hide();
        }

        public static bool AutoStartEnabled()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        public void SetAutoStart(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                else if (k.GetValue(RunName) != null) k.DeleteValue(RunName);
            }
        }
    }

    static class Program
    {
        static Mutex instance;

        // 역할을 바꿔 다시 시작할 때, 새 프로세스가 '이미 실행 중'으로 막히지 않게 먼저 놓아 준다
        public static void ReleaseInstance()
        {
            if (instance == null) return;
            try { instance.ReleaseMutex(); } catch { }
            instance.Dispose();
            instance = null;
        }

        public static bool ShowSettingsAtStart;   // --settings: 시작하자마자 설정 창을 연다

        [STAThread]
        static void Main(string[] args)
        {
            // --config-dir <폴더>: 설정 폴더를 따로 지정 (시험용. 한 PC 에서 두 역할을 동시에 띄울 수 있다)
            string customDir = null;
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "--config-dir") customDir = Path.GetFullPath(args[i + 1]);
            ShowSettingsAtStart = Array.IndexOf(args, "--settings") >= 0;

            bool first;
            string name = "KeyHop.SingleInstance" + (customDir == null ? "" : "." + customDir.ToLowerInvariant().GetHashCode());
            instance = new Mutex(true, name, out first);
            if (!first) return;
            try
            {
                Native.SetProcessDPIAware(); // 마우스 좌표를 실제 픽셀 기준으로 받기 위해

                // 실행 파일 옆에 config.json 이 있으면 그 폴더를 쓰고(휴대용), 없으면 사용자 폴더를 쓴다
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                string dir = customDir ?? exeDir;
                if (customDir == null && !File.Exists(Path.Combine(exeDir, "config.json")))
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KeyHop");
                Directory.CreateDirectory(dir);
                // 예전 이름(KBShare)으로 쓰던 설정이 있으면 이어받는다 (암호화 키가 유지되어 다시 연결하지 않아도 된다)
                try
                {
                    string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KBShare", "config.json");
                    string cur = Path.Combine(dir, "config.json");
                    if (customDir == null && !File.Exists(cur) && File.Exists(old)) File.Copy(old, cur);
                }
                catch { }
                Log.PathName = Path.Combine(dir, "keyhop.log");
                try
                {
                    FileInfo fi = new FileInfo(Log.PathName);
                    if (fi.Exists && fi.Length > 1024 * 1024) fi.Delete();
                }
                catch { }

                Config cfg;
                try
                {
                    cfg = Config.LoadOrCreate(Path.Combine(dir, "config.json"));
                }
                catch (Exception e)
                {
                    MessageBox.Show("config.json 을 읽을 수 없습니다.\n" + e.Message, "KeyHop");
                    return;
                }
                KeyMap.Configure(cfg.Modifiers);
                MacShortcuts.SetOff(cfg.ShortcutsOff);
                if (cfg.IsLaptop) Injector.ConfigureRaw(cfg.LaptopModifiers);
                Awake.Cfg = cfg;
                Application.EnableVisualStyles();
                Application.Run(new TrayApp(cfg, dir));
            }
            finally
            {
                ReleaseInstance();
            }
        }
    }
}
