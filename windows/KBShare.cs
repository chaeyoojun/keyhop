// KBShare (Windows 수신기): 맥북에서 보낸 키 입력을 받아 이 PC에 그대로 입력한다.
// 빌드: build.cmd  (Windows 기본 내장 .NET Framework 컴파일러 사용, 추가 설치 없음)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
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

namespace KBShare
{
    static class Log
    {
        static readonly object Gate = new object();
        public static string PathName;

        public static void Write(string msg)
        {
            try
            {
                lock (Gate)
                {
                    File.AppendAllText(PathName, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + "\r\n");
                }
            }
            catch { }
        }
    }

    sealed class Config
    {
        public int Port = 24900;
        public byte[] Key;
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
            m["caps"] = "hangul";
            return m;
        }

        public static Config LoadOrCreate(string path)
        {
            Config c = new Config();
            if (!File.Exists(path))
            {
                c.Key = new byte[32];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(c.Key);
                StringBuilder sb = new StringBuilder();
                sb.Append("{\r\n");
                sb.Append("  \"port\": " + c.Port + ",\r\n");
                sb.Append("  \"key\": \"" + Hex(c.Key) + "\",\r\n");
                sb.Append("  \"modifiers\": {\r\n");
                int i = 0;
                foreach (KeyValuePair<string, string> kv in c.Modifiers)
                {
                    i++;
                    sb.Append("    \"" + kv.Key + "\": \"" + kv.Value + "\"" + (i < c.Modifiers.Count ? "," : "") + "\r\n");
                }
                sb.Append("  }\r\n}\r\n");
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                return c;
            }

            Dictionary<string, object> o = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
            if (o.ContainsKey("port")) c.Port = Convert.ToInt32(o["port"]);
            c.Key = Unhex(Convert.ToString(o["key"]));
            if (c.Key.Length != 32) throw new Exception("config.json 의 key 는 64자리 16진수여야 합니다.");
            if (o.ContainsKey("modifiers"))
            {
                Dictionary<string, object> m = o["modifiers"] as Dictionary<string, object>;
                if (m != null)
                    foreach (KeyValuePair<string, object> kv in m)
                        c.Modifiers[kv.Key.ToLowerInvariant()] = Convert.ToString(kv.Value).ToLowerInvariant();
            }
            return c;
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
        static readonly Dictionary<int, int> Mods = new Dictionary<int, int>();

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
                92, 0x49, 65, 0x53, 67, 0x37, 69, 0x4E, 78, 0x4A, 75, 0x35 | Ext, 76, 0x1C | Ext, 71, 0x45
            };
            for (int i = 0; i < t.Length; i += 2) Keys[t[i]] = t[i + 1];
        }

        public static void Configure(Dictionary<string, string> modifiers)
        {
            Mods.Clear();
            foreach (KeyValuePair<string, string> kv in modifiers)
            {
                int mac, target;
                if (!MacModifier.TryGetValue(kv.Key, out mac)) { Log.Write("알 수 없는 수정 키: " + kv.Key); continue; }
                if (!Target.TryGetValue(kv.Value, out target)) { Log.Write("알 수 없는 대상 키: " + kv.Value); continue; }
                Mods[mac] = target;
            }
        }

        public static int Lookup(int macCode)
        {
            int v;
            if (Mods.TryGetValue(macCode, out v)) return v;
            if (Keys.TryGetValue(macCode, out v)) return v;
            return 0;
        }
    }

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

        static readonly object Gate = new object();
        static readonly HashSet<int> Down = new HashSet<int>();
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

        public static void Key(int macCode, bool down)
        {
            int code = KeyMap.Lookup(macCode);
            if (code == 0) return;
            lock (Gate)
            {
                if (down) Down.Add(code);
                else if (!Down.Remove(code)) return; // 누른 적 없는 키의 떼기는 무시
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
                DateTime now = DateTime.UtcNow;
                if ((now - lastTap).TotalMilliseconds < 250) return;
                lastTap = now;
                Send(code, true);
                Send(code, false);
            }
        }

        public static void ReleaseAll()
        {
            lock (Gate)
            {
                foreach (int code in Down) Send(code, false);
                Down.Clear();
            }
        }
    }

    sealed class Server
    {
        readonly Config cfg;
        public event Action StateChanged;
        int connected;   // 인증된 연결 수
        int remoteMode;  // 맥북 키보드를 넘겨받는 중인 연결 수

        public bool Connected { get { return Thread.VolatileRead(ref connected) > 0; } }
        public bool RemoteMode { get { return Thread.VolatileRead(ref remoteMode) > 0; } }
        public string Error;

        public Server(Config cfg) { this.cfg = cfg; }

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

        static byte[] ReadExact(Stream s, int n)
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

        static byte[] Mac(byte[] key, byte[] label, byte[] a, int aLen)
        {
            using (HMACSHA256 h = new HMACSHA256(key))
            {
                if (label != null) h.TransformBlock(label, 0, label.Length, null, 0);
                h.TransformFinalBlock(a, 0, aLen);
                return h.Hash;
            }
        }

        void Handle(TcpClient client)
        {
            string peer = "?";
            bool authed = false, remote = false;
            System.Threading.Timer keepalive = null;
            try
            {
                peer = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                client.NoDelay = true;
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 3000;
                NetworkStream s = client.GetStream();

                // 핸드셰이크: "KBS1" + 클라이언트 난수 16바이트 -> 서버 난수 16바이트
                byte[] hello = ReadExact(s, 20);
                if (hello[0] != 'K' || hello[1] != 'B' || hello[2] != 'S' || hello[3] != '1')
                    throw new Exception("프로토콜 불일치");
                byte[] nonces = new byte[32];
                Buffer.BlockCopy(hello, 4, nonces, 0, 16);
                byte[] sn = new byte[16];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(sn);
                Buffer.BlockCopy(sn, 0, nonces, 16, 16);
                object wlock = new object();
                lock (wlock) s.Write(sn, 0, 16);

                byte[] encKey = Mac(cfg.Key, Encoding.ASCII.GetBytes("enc"), nonces, 32);
                byte[] macKey = Mac(cfg.Key, Encoding.ASCII.GetBytes("mac"), nonces, 32);

                // 맥북 쪽이 연결 끊김을 빨리 알아채도록 1초마다 1바이트를 보낸다
                keepalive = new System.Threading.Timer(delegate(object st)
                {
                    try { lock (wlock) s.WriteByte(0); } catch { }
                }, null, 1000, 1000);

                ulong lastSeq = 0;
                while (true)
                {
                    byte[] hdr = ReadExact(s, 2);
                    int len = (hdr[0] << 8) | hdr[1];
                    if (len < 16 + 16 + 32 || len > 512 || (len - 48) % 16 != 0) throw new Exception("잘못된 프레임");
                    byte[] body = ReadExact(s, len);

                    byte[] tag = Mac(macKey, null, body, len - 32);
                    int diff = 0;
                    for (int i = 0; i < 32; i++) diff |= tag[i] ^ body[len - 32 + i];
                    if (diff != 0) throw new Exception("인증 실패 (키가 다릅니다)");

                    byte[] pt;
                    using (Aes aes = Aes.Create())
                    {
                        aes.Mode = CipherMode.CBC;
                        aes.Padding = PaddingMode.PKCS7;
                        aes.Key = encKey;
                        byte[] iv = new byte[16];
                        Buffer.BlockCopy(body, 0, iv, 0, 16);
                        aes.IV = iv;
                        using (ICryptoTransform d = aes.CreateDecryptor())
                            pt = d.TransformFinalBlock(body, 16, len - 48);
                    }
                    if (pt.Length < 9) throw new Exception("잘못된 메시지");
                    ulong seq = 0;
                    for (int i = 0; i < 8; i++) seq = (seq << 8) | pt[i];
                    if (seq <= lastSeq) throw new Exception("순서 오류 (재전송 차단)");
                    lastSeq = seq;

                    if (!authed)
                    {
                        authed = true;
                        Interlocked.Increment(ref connected);
                        Log.Write("연결됨: " + peer);
                        Notify();
                    }

                    switch (pt[8])
                    {
                        case 0: break; // ping
                        case 1:
                            if (pt.Length >= 12) Injector.Key((pt[9] << 8) | pt[10], pt[11] != 0);
                            break;
                        case 2:
                            if (pt.Length >= 11) Injector.Tap((pt[9] << 8) | pt[10]);
                            break;
                        case 3:
                            Injector.ReleaseAll();
                            break;
                        case 4:
                            bool on = pt.Length >= 10 && pt[9] != 0;
                            if (on != remote)
                            {
                                remote = on;
                                if (on) Interlocked.Increment(ref remoteMode); else Interlocked.Decrement(ref remoteMode);
                                if (!on) Injector.ReleaseAll();
                                Notify();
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
                if (keepalive != null) keepalive.Dispose();
                try { client.Close(); } catch { }
                Injector.ReleaseAll(); // 키가 눌린 채로 남지 않게
                if (remote) Interlocked.Decrement(ref remoteMode);
                if (authed) Interlocked.Decrement(ref connected);
                if (authed) Notify();
            }
        }
    }

    sealed class TrayApp : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "KBShare";

        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr h);

        readonly NotifyIcon tray = new NotifyIcon();
        readonly Control ui = new Control();
        readonly Server server;
        readonly Config cfg;
        readonly string dir;
        readonly MenuItem stateItem = new MenuItem("대기 중");
        readonly MenuItem autoItem = new MenuItem("Windows 시작 시 자동 실행");
        IntPtr iconHandle = IntPtr.Zero;

        public TrayApp(Config cfg, string dir)
        {
            this.cfg = cfg;
            this.dir = dir;
            IntPtr force = ui.Handle; // UI 스레드로 호출을 넘기기 위한 핸들 생성

            stateItem.Enabled = false;
            autoItem.Click += delegate { ToggleAutoStart(); };
            MenuItem export = new MenuItem("맥북용 설정 파일(config.json) 저장...");
            export.Click += delegate { ExportMacConfig(); };
            MenuItem open = new MenuItem("설정 폴더 열기");
            open.Click += delegate { Process.Start(dir); };
            MenuItem quit = new MenuItem("종료");
            quit.Click += delegate { tray.Visible = false; Application.Exit(); };
            tray.ContextMenu = new ContextMenu(new MenuItem[] { stateItem, new MenuItem("-"), export, autoItem, open, new MenuItem("-"), quit });
            tray.Visible = true;

            server = new Server(cfg);
            server.StateChanged += delegate
            {
                try { ui.BeginInvoke((MethodInvoker)Refresh); } catch { }
            };
            Refresh();
            server.Start();
        }

        void Refresh()
        {
            string text;
            Color color;
            if (server.Error != null) { text = server.Error; color = Color.FromArgb(200, 60, 60); }
            else if (server.RemoteMode) { text = "맥북 키보드 사용 중"; color = Color.FromArgb(40, 170, 80); }
            else if (server.Connected) { text = "맥북 연결됨 (맥북에서 전환 가능)"; color = Color.FromArgb(50, 120, 220); }
            else { text = "맥북 연결 대기 중 (포트 " + cfg.Port + ")"; color = Color.FromArgb(130, 130, 130); }

            stateItem.Text = text;
            string tip = "KBShare - " + text;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            autoItem.Checked = AutoStartEnabled();

            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (GraphicsPath p = new GraphicsPath())
                    {
                        int r = 8;
                        Rectangle rc = new Rectangle(1, 5, 30, 22);
                        p.AddArc(rc.X, rc.Y, r, r, 180, 90);
                        p.AddArc(rc.Right - r, rc.Y, r, r, 270, 90);
                        p.AddArc(rc.Right - r, rc.Bottom - r, r, r, 0, 90);
                        p.AddArc(rc.X, rc.Bottom - r, r, r, 90, 90);
                        p.CloseFigure();
                        using (SolidBrush b = new SolidBrush(color)) g.FillPath(b, p);
                    }
                    using (SolidBrush w = new SolidBrush(Color.White))
                    {
                        for (int row = 0; row < 2; row++)
                            for (int col = 0; col < 5; col++)
                                g.FillRectangle(w, 5 + col * 5, 10 + row * 5, 3, 3);
                        g.FillRectangle(w, 9, 20, 14, 3);
                    }
                }
                IntPtr h = bmp.GetHicon();
                tray.Icon = Icon.FromHandle(h);
                if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
                iconHandle = h;
            }
        }

        // 맥북 앱이 이 PC 를 찾아 접속하는 데 필요한 주소·포트·암호화 키를 파일로 내보낸다
        void ExportMacConfig()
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

            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Title = "맥북용 설정 파일 저장 (암호화 키가 들어 있으니 공유하지 마세요)";
                d.FileName = "config.json";
                d.Filter = "JSON (*.json)|*.json";
                if (d.ShowDialog() != DialogResult.OK) return;
                StringBuilder sb = new StringBuilder();
                sb.Append("{\n  \"hosts\": [");
                for (int i = 0; i < hosts.Count; i++) sb.Append((i > 0 ? ", " : "") + "\"" + hosts[i] + "\"");
                sb.Append("],\n  \"port\": " + cfg.Port + ",\n  \"key\": \"" + Config.Hex(cfg.Key) + "\"\n}\n");
                File.WriteAllText(d.FileName, sb.ToString(), new UTF8Encoding(false));
            }
        }

        static bool AutoStartEnabled()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        void ToggleAutoStart()
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (k.GetValue(RunName) != null) k.DeleteValue(RunName);
                else k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
            }
            Refresh();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (Mutex m = new Mutex(true, "KBShare.SingleInstance", out first))
            {
                if (!first) return;
                string dir = Path.GetDirectoryName(Application.ExecutablePath);
                Log.PathName = Path.Combine(dir, "kbshare.log");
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
                    MessageBox.Show("config.json 을 읽을 수 없습니다.\n" + e.Message, "KBShare");
                    return;
                }
                KeyMap.Configure(cfg.Modifiers);
                Application.EnableVisualStyles();
                Application.Run(new TrayApp(cfg, dir));
            }
        }
    }
}
