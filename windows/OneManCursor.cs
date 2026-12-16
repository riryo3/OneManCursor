// ワンマンカーソル (試作) - Windows 側の参加者
// Mac 側のワンマンカーソル / FinderSwipe と合図をやり取りする。
// 役割は2つ:
//  1) スワイプの合図 → エクスプローラー / Chromium 系ブラウザのショートカットに変換
//       エクスプローラー: 戻る = Alt+← / 進む = Alt+→ / 上の階層 = Alt+↑ / 開く = Enter
//       Chromium 系: 戻る = Alt+← / 進む = Alt+→ (履歴移動のみ)
//  2) カーソル共有の参加者 → 合図でカーソルを受け取り、自分の画面で再現する。
//     隣がいる端を越えたら次の相手へ中継し、来た相手の側の端を越えたら返す。
// 設定は %APPDATA%\OneManCursor\OneManCursor.ini に書く(初回だけ、exe と同じフォルダの ini を引き継ぐ):
//   name=表示名 / id=自分のID(自動生成) / links=隣の割り当て(自動) / push=端の押し込み量(px、0=即時)

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal static class Program
{
    private const int Port = 45987;
    private const string Magic = "FSWIPE1 ";

    // ---- 設定と自分の情報 ----
    private static string myId;
    private static string myName;
    private static readonly Dictionary<string, string> configKv = new Dictionary<string, string>();
    // 隣接リンク(dir + spec)。spec は "相手ID" または "相手ID@開始@終了"(辺の重なり)
    private sealed class PeerLinkC
    {
        public string Dir;
        public string Spec;
        public string Id { get { return SpecId(Spec); } }
    }
    private static readonly List<PeerLinkC> links = new List<PeerLinkC>();
    // マシンの色(ID → "#RRGGBB")。Mac 側の割り当てで配られる(将来のボーダー表示用に保持)
    private static Dictionary<string, string> colorMap = new Dictionary<string, string>();
    // ビルド番号(版の確認用。機能を変えたら上げる)
    private const string BuildTag = "Build 20261217-85";

    private static string SpecId(string spec)
    {
        int at = spec.IndexOf('@');
        return at < 0 ? spec : spec.Substring(0, at);
    }

    private static void SpecSpan(string spec, out double s, out double e)
    {
        s = 0; e = 1;
        string[] p = spec.Split('@');
        double a, b;
        if (p.Length == 3
            && double.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out a)
            && double.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out b))
        { s = Math.Min(a, b); e = Math.Max(a, b); }
    }

    private static PeerLinkC FindLink(string dir, double ratio)
    {
        foreach (PeerLinkC l in links)
        {
            if (l.Dir != dir) continue;
            double s, e;
            SpecSpan(l.Spec, out s, out e);
            if (ratio >= s - 0.001 && ratio <= e + 0.001) return l;
        }
        return null;
    }

    private static PeerLinkC FindLinkTo(string id)
    {
        foreach (PeerLinkC l in links) if (l.Id == id) return l;
        return null;
    }

    private static void SaveLinks()
    {
        List<string> parts = new List<string>();
        foreach (PeerLinkC l in links) parts.Add(l.Dir + "=" + l.Spec);
        configKv["links"] = string.Join(";", parts.ToArray());
    }
    private static readonly Dictionary<long, DateTime> seenActions = new Dictionary<long, DateTime>();
    private static readonly Dictionary<string, DateTime> seenCursor = new Dictionary<string, DateTime>();
    private static readonly Dictionary<string, string> peers = new Dictionary<string, string>();
    private static readonly Dictionary<string, IPAddress> peerIps = new Dictionary<string, IPAddress>();
    private static readonly Dictionary<string, long> peerSeenTick = new Dictionary<string, long>();
    /// 相手が今動いているか(合図が15秒以内に届いている。hello は5秒ごと)
    private static bool PeerAlive(string id)
    {
        long t;
        lock (peerSeenTick) { if (!peerSeenTick.TryGetValue(id, out t)) return false; }
        return Environment.TickCount - t < 15000;
    }
    private static long fastSeq = 0;
    private static UdpClient sender;

    // ---- カーソル共有の状態 ----
    private static bool holding = false;
    private static string cameFrom = null;
    private static string forwardTo = null;
    private static string cursorAt = null; // カーソルが今いるマシン
    private static System.Threading.SynchronizationContext uiCtx;
    // 切り替え画面の連動(タスクビュー / Alt+Tab)
    private static bool switching = false;
    private static bool searching = false;
    private static bool soloMode = false;   // 単独モード: 届いたカーソルを受け取らず送り返す
    private static DateTime searchAt = DateTime.MinValue;
    private static DateTime switchAt = DateTime.MinValue;
    private static bool winTabArmed = false;
    private static IntPtr kbHook = IntPtr.Zero;
    private static IntPtr fgHook = IntPtr.Zero;
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
    private static LowLevelKeyboardProc kbProc;
    private static WinEventDelegate fgProc;
    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string lpModuleName);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    private static double vx = 0, vy = 0;
    private static int pushPx = 0;
    private static double pushAccR = 0, pushAccL = 0, pushAccD = 0, pushAccU = 0;

    // ---- クリップボード共有 ----

    // ---- user32 ----
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, StringBuilder text, ref uint size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    private static bool IsForegroundSearch()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            uint pid;
            GetWindowThreadProcessId(fg, out pid);
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return false;
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            bool ok = QueryFullProcessImageName(h, 0, sb, ref size);
            CloseHandle(h);
            if (!ok) return false;
            string exe = sb.ToString();
            return exe.IndexOf("SearchHost", StringComparison.OrdinalIgnoreCase) >= 0
                || exe.IndexOf("SearchApp", StringComparison.OrdinalIgnoreCase) >= 0
                || exe.IndexOf("SearchUI", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch (Exception) { return false; }
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr hDesktop);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public INPUTUNION u; }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    private const uint INPUT_KEYBOARD = 1;
    private const uint INPUT_MOUSE = 0;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_LEFT = 0x25, VK_UP = 0x26, VK_RIGHT = 0x27, VK_RETURN = 0x0D;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    // 画面全体の外形(仮想スクリーン)
    private static int ScrX { get { return GetSystemMetrics(76); } }
    private static int ScrY { get { return GetSystemMetrics(77); } }
    private static int ScrW { get { return GetSystemMetrics(78); } }
    private static int ScrH { get { return GetSystemMetrics(79); } }

    // ---- 入力の合成 ----
    // 拡張キー(カーソルキー・Home/End など)は拡張の印を付けて送る。付けないとテンキー扱いになり、
    // Shift を押したままだと Windows が Shift を一瞬外した扱いにして、Shift+矢印が効かなくなる
    private static bool IsExtendedKey(ushort vk)
    {
        return (vk >= 0x21 && vk <= 0x28) || vk == 0x2D || vk == 0x2E || vk == 0x5B || vk == 0x5C;
    }

    private static INPUT MakeKey(ushort vk, bool keyUp)
    {
        INPUT i = new INPUT();
        i.type = INPUT_KEYBOARD;
        i.u.ki.wVk = vk;
        i.u.ki.dwFlags = (keyUp ? KEYEVENTF_KEYUP : 0) | (IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0);
        return i;
    }

    private static INPUT MakeUnicode(char ch, bool keyUp)
    {
        INPUT i = new INPUT();
        i.type = INPUT_KEYBOARD;
        i.u.ki.wVk = 0;
        i.u.ki.wScan = ch;
        i.u.ki.dwFlags = 0x0004 | (keyUp ? KEYEVENTF_KEYUP : 0u);
        return i;
    }

    private static INPUT MakeMouse(uint flags, int data)
    {
        INPUT i = new INPUT();
        i.type = INPUT_MOUSE;
        i.u.mi.dwFlags = flags;
        i.u.mi.mouseData = unchecked((uint)data);
        return i;
    }

    private static void SendInputs(params INPUT[] inputs)
    {
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
    }

    private static void AltCombo(ushort vk)
    {
        SendInputs(MakeKey(VK_MENU, false), MakeKey(vk, false), MakeKey(vk, true), MakeKey(VK_MENU, true));
    }

    private static void PressKey(ushort vk) { SendInputs(MakeKey(vk, false), MakeKey(vk, true)); }

    // ---- 合図の送信 ----
    private static void SendBytes(byte[] data, string body)
    {
        // 宛先の IP が分かればユニキャスト、無ければブロードキャスト。
        // ブロードキャストは Wi-Fi で遅延・落下が多く、カクつきと合図落ちの原因になる
        IPAddress ip = IPAddress.Broadcast;
        string[] bp = body.Split(' ');
        IPAddress known;
        if (bp.Length >= 2 && peerIps.TryGetValue(bp[1], out known)) ip = known;
        try { sender.Send(data, data.Length, new IPEndPoint(ip, Port)); }
        catch (Exception) { /* 送れなくても落とさない */ }
    }

    private static void SendRaw(string body)
    {
        byte[] data = Encoding.UTF8.GetBytes(LinkSign(Magic + myId + " " + Interlocked.Increment(ref fastSeq) + " " + body));
        SendBytes(data, body);
    }

    private static void SendFast(string body)
    {
        byte[] data = Encoding.UTF8.GetBytes(LinkSign(Magic + myId + " " + Interlocked.Increment(ref fastSeq) + " " + body));
        if (body.StartsWith("mv ")) { SendBytes(data, body); return; }
        // 出来事系(enter/leave/キー/クリック等)は落とすと致命的なので、同じデータを3回送る(受け側で重複を捨てる)
        ThreadPool.QueueUserWorkItem(delegate
        {
            for (int i = 0; i < 3; i++)
            {
                SendBytes(data, body);
                if (i < 2) Thread.Sleep(10);
            }
        });
    }

    private static void SendHello()
    {
        byte[] data = Encoding.UTF8.GetBytes(LinkSign(Magic + myId + " 0 hello " + myName + " " + ScrW + "x" + ScrH));
        try { sender.Send(data, data.Length, new IPEndPoint(IPAddress.Broadcast, Port)); }
        catch (Exception) { }
    }

    // ---- 設定ファイル ----
    private static string configPathCache;
    /// 設定ファイルは %APPDATA%\OneManCursor に置く。zip を新しいフォルダへ展開したり、exe を移したりしても、
    /// ID とレイアウトが消えない(Mac 側で別の端末に見えるのを防ぐ)。初回だけ、exe のフォルダの ini を引き継ぐ
    private static string ConfigPath()
    {
        if (configPathCache != null) return configPathCache;
        string ad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OneManCursor");
        string path = Path.Combine(ad, "OneManCursor.ini");
        try
        {
            Directory.CreateDirectory(ad);
            if (!File.Exists(path))
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                foreach (string old in new string[] { "OneManCursor.ini", "FinderSwipePeer.ini" })
                {
                    string src = Path.Combine(dir, old);
                    if (File.Exists(src)) { File.Copy(src, path); break; }
                }
            }
        }
        catch (Exception) { }
        configPathCache = path;
        return path;
    }

    private static void LoadConfig()
    {
        string path = ConfigPath();
        Dictionary<string, string> kv = configKv;
        if (File.Exists(path))
        {
            foreach (string line in File.ReadAllLines(path))
            {
                string t = line.Trim();
                if (t.Length == 0 || t.StartsWith(";") || t.StartsWith("#")) continue;
                int eq = t.IndexOf('=');
                if (eq > 0) kv[t.Substring(0, eq).Trim().ToLower()] = t.Substring(eq + 1).Trim();
            }
        }
        string id;
        if (!kv.TryGetValue("id", out id) || id.Length == 0)
        {
            id = Guid.NewGuid().ToString("N").Substring(0, 8);
            kv["id"] = id;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("; ワンマンカーソル Windows 設定 (相手のIDは各マシンの表示に合わせて書き換える)");
            foreach (KeyValuePair<string, string> p in kv) sb.AppendLine(p.Key + "=" + p.Value);
            if (!kv.ContainsKey("name")) sb.AppendLine("name=" + Environment.MachineName);
            if (!kv.ContainsKey("left")) sb.AppendLine("left=");
            if (!kv.ContainsKey("right")) sb.AppendLine("right=");
            try { File.WriteAllText(path, sb.ToString()); } catch (Exception) { }
        }
        myId = id;
        string nm;
        myName = kv.TryGetValue("name", out nm) && nm.Length > 0 ? nm : Environment.MachineName;
        string lv;
        if (kv.TryGetValue("links", out lv) && lv.Length > 0)
        {
            foreach (string tok in lv.Split(';'))
            {
                int eq = tok.IndexOf('=');
                if (eq <= 0) continue;
                PeerLinkC l = new PeerLinkC();
                l.Dir = tok.Substring(0, eq);
                l.Spec = tok.Substring(eq + 1);
                if (l.Spec.Length > 0) links.Add(l);
            }
        }
        else
        {
            foreach (string d in new string[] { "left", "right", "up", "down" })
            {
                string v;
                if (kv.TryGetValue(d, out v) && v.Length > 0)
                {
                    PeerLinkC l = new PeerLinkC();
                    l.Dir = d;
                    l.Spec = v;
                    links.Add(l);
                }
            }
        }
        string pv;
        string colorsV;
        if (kv.TryGetValue("colors", out colorsV) && colorsV.Length > 0)
        {
            foreach (string tok in colorsV.Split(';'))
            {
                int eq = tok.IndexOf('=');
                if (eq > 0) colorMap[tok.Substring(0, eq)] = tok.Substring(eq + 1);
            }
        }
        if (kv.TryGetValue("push", out pv)) int.TryParse(pv, out pushPx);
        string soloV;
        if (kv.TryGetValue("solo", out soloV)) soloMode = (soloV == "1");
    }

    private static string OppositeDir(string d)
    {
        if (d == "right") return "left";
        if (d == "left") return "right";
        if (d == "up") return "down";
        if (d == "down") return "up";
        return null;
    }

    // 学習した隣を ini にも書き戻す(次回起動でも覚えているように)
    private static void SaveConfig()
    {
        try
        {
            string path = ConfigPath();
            SaveLinks();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("; ワンマンカーソル Windows 設定 (隣は自動でも覚えます)");
            string v;
            sb.AppendLine("name=" + (configKv.TryGetValue("name", out v) ? v : ""));
            sb.AppendLine("id=" + myId);
            sb.AppendLine("links=" + (configKv.TryGetValue("links", out v) ? v : ""));
            sb.AppendLine("colors=" + (configKv.TryGetValue("colors", out v) ? v : ""));
            sb.AppendLine("push=" + (configKv.TryGetValue("push", out v) ? v : ""));
            sb.AppendLine("solo=" + (soloMode ? "1" : ""));
            sb.AppendLine("admin=" + (configKv.TryGetValue("admin", out v) ? v : ""));
            sb.AppendLine("fakecursor=" + (configKv.TryGetValue("fakecursor", out v) ? v : ""));
            sb.AppendLine("updatecheck=" + (configKv.TryGetValue("updatecheck", out v) ? v : ""));
            sb.AppendLine("paircodes=" + (configKv.TryGetValue("paircodes", out v) ? v : ""));
            sb.AppendLine("pairlastts=" + (configKv.TryGetValue("pairlastts", out v) ? v : ""));
            sb.AppendLine("secure=" + (configKv.TryGetValue("secure", out v) ? v : ""));
            File.WriteAllText(path, sb.ToString());
        }
        catch (Exception) { }
    }

    private static void LearnNeighbor(string dir, string id)
    {
        foreach (PeerLinkC l in links) if (l.Dir == dir && l.Id == id) return; // 割り当て済み(スパン付き含む)は壊さない
        links.RemoveAll(l => l.Id == id || l.Dir == dir);
        PeerLinkC nl = new PeerLinkC();
        nl.Dir = dir;
        nl.Spec = id;
        links.Add(nl);
        SaveConfig();
        Log("カーソル共有: 隣 (" + dir + ") に " + PeerName(id) + " を覚えました");
    }

    private static string DirOf(string id)
    {
        PeerLinkC l = FindLinkTo(id);
        return l != null ? l.Dir : null;
    }

    private static string PeerName(string id)
    {
        string n;
        return peers.TryGetValue(id, out n) ? n : "相手";
    }

    // ---- カーソル共有 ----
    private static void PositionAtEdge(string dir, double ratio, string peerId)
    {
        // 届いた位置は「共有辺の中の割合」なので、自分の辺の割合に直す
        PeerLinkC l = FindLinkTo(peerId);
        if (l != null)
        {
            double s, e;
            SpecSpan(l.Spec, out s, out e);
            ratio = s + ratio * (e - s);
        }
        if (dir == "right") { vx = ScrX + ScrW - 1; vy = ScrY + ratio * ScrH; }
        else if (dir == "left") { vx = ScrX; vy = ScrY + ratio * ScrH; }
        else if (dir == "down") { vy = ScrY + ScrH - 1; vx = ScrX + ratio * ScrW; }
        else { vy = ScrY; vx = ScrX + ratio * ScrW; } // up
        Warp();
    }

    private static void Warp() { SetCursorPos((int)vx, (int)vy); }

    private static void ClearPush() { pushAccR = 0; pushAccL = 0; pushAccD = 0; pushAccU = 0; }

    private static bool Cross(string dir, double ratio)
    {
        HideGlow();
        PeerLinkC l = FindLink(dir, ratio);
        if (l == null) return false;
        double s, e;
        SpecSpan(l.Spec, out s, out e);
        double seg = e > s ? Math.Min(1, Math.Max(0, (ratio - s) / (e - s))) : 0.5;
        string next = l.Id;
        // 先へ渡すとき、相手が動いていなければ渡さない(起点へ返すときは、そのまま通す)
        if (next != cameFrom && !PeerAlive(next)) return false;
        string segText = seg.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (next == cameFrom)
        {
            SendFast("leave " + next + " " + segText);
            ReleaseHeldInput("カーソルを返した");
            holding = false;
            cameFrom = null;
            Log("カーソル共有: 手元に返しました");
        }
        else
        {
            SendFast("enter " + next + " " + segText + " " + dir);
            ReleaseHeldInput("カーソルを先へ渡した");
            forwardTo = next;
            holding = false;
            Log("カーソル共有: " + PeerName(next) + " へ渡しました");
        }
        return true;
    }

    // ---- 押されたままの入力の掃除 ----
    // 起点との通信が途切れたり、セッションが終わったりしたときに、注入したキー・修飾キー・
    // マウスボタンの離し忘れが残らないよう、押している間は記録しておく
    private static readonly object heldLock = new object();
    private static readonly HashSet<int> heldModCodes = new HashSet<int>();
    private static readonly HashSet<ushort> heldKeyVks = new HashSet<ushort>();
    private static readonly HashSet<int> heldButtons = new HashSet<int>();
    private static DateTime lastRemoteInput = DateTime.UtcNow;
    // 起点から何も届かないまま、キーが押されたままこの秒数を超えたら離す
    private const double HeldTimeoutSec = 6;

    private static long ModBit(int code)
    {
        return code == 56 || code == 60 ? 0x20000L
             : code == 59 || code == 62 ? 0x40000L
             : code == 58 || code == 61 ? 0x80000L
             : code == 55 || code == 54 ? 0x100000L : 0L;
    }

    private static void ReleaseModCodes(List<int> codes, string reason)
    {
        foreach (int c in codes)
        {
            ushort vk;
            if (MacKeyToVK.TryGetValue(c, out vk)) SendInputs(MakeKey(vk, true));
        }
        lock (heldLock) { foreach (int c in codes) heldModCodes.Remove(c); }
        Log("押されたままの修飾キーを離しました(" + reason + ")");
    }

    /// 届いたキー操作を記録する。起点の最新の修飾状態(flags)にもう無い修飾キーは離す
    /// (「離す」の合図が落ちても、次のキー操作で自然に直る)
    private static void TrackHeld(string kind, int code, long flags, ushort vk)
    {
        List<int> stale = new List<int>();
        lock (heldLock)
        {
            foreach (int c in heldModCodes)
                if ((ModBit(c) & flags) == 0 && !(kind == "fl" && c == code)) stale.Add(c);
        }
        if (stale.Count > 0) ReleaseModCodes(stale, "起点の修飾状態と食い違い");
        lock (heldLock)
        {
            if (kind == "fl")
            {
                long bit = ModBit(code);
                if (bit != 0) { if ((flags & bit) != 0) heldModCodes.Add(code); else heldModCodes.Remove(code); }
            }
        }
    }

    /// 押されたままの入力(キー・修飾キー・マウスボタン)をすべて離す
    private static void ReleaseHeldInput(string reason)
    {
        List<int> mods; List<ushort> keys; List<int> buttons;
        lock (heldLock)
        {
            mods = new List<int>(heldModCodes);
            keys = new List<ushort>(heldKeyVks);
            buttons = new List<int>(heldButtons);
            heldModCodes.Clear(); heldKeyVks.Clear(); heldButtons.Clear();
        }
        if (mods.Count == 0 && keys.Count == 0 && buttons.Count == 0) return;
        foreach (ushort k in keys) SendInputs(MakeKey(k, true));
        if (mods.Count > 0) ReleaseModifiers();
        foreach (int b in buttons)
        {
            uint f = b == 1 ? MOUSEEVENTF_RIGHTUP : b == 2 ? MOUSEEVENTF_MIDDLEUP : MOUSEEVENTF_LEFTUP;
            SendInputs(MakeMouse(f, 0));
        }
        Log("押されたままの入力を離しました(" + reason + "): キー" + keys.Count + " 修飾" + mods.Count + " ボタン" + buttons.Count);
    }

    /// 一定時間、起点から入力が来ないまま押されたままのものがあれば離す(UI タイマーから呼ぶ)
    private static void CheckHeldTimeout()
    {
        bool any;
        lock (heldLock) { any = heldModCodes.Count > 0 || heldKeyVks.Count > 0; }
        if (!any) return;
        if (!holding) ReleaseHeldInput("セッション外");
        else if ((DateTime.UtcNow - lastRemoteInput).TotalSeconds > HeldTimeoutSec) ReleaseHeldInput("起点から" + (int)HeldTimeoutSec + "秒以上入力が無い");
    }

    // ---- ペアリングとリモート再起動 ----
    // 親(Mac)が発行したコードを子に入力しておくと、親から子のアプリを再起動できる。
    // コードは通信に流さない。再起動の合図に、コードを鍵にした署名(HMAC-SHA256)が付く。
    // 署名が合わない・時刻が古い・使い回された合図は無視する(Mac 側と同じ仕様)
    private const string PairAlphabet = "23456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int PairCodeLength = 10;
    private const int PairTolerance = 90;
    private static Action restartAction;

    private static string PairNormalize(string input)
    {
        StringBuilder sb = new StringBuilder();
        foreach (char ch in input.ToUpperInvariant())
        {
            if (ch == '-' || char.IsWhiteSpace(ch)) continue;
            if (PairAlphabet.IndexOf(ch) < 0) return null;
            sb.Append(ch);
        }
        return sb.Length == PairCodeLength ? sb.ToString() : null;
    }

    private static List<string> PairCodes()
    {
        string v;
        List<string> l = new List<string>();
        if (configKv.TryGetValue("paircodes", out v))
            foreach (string c in v.Split(';')) if (c.Length > 0) l.Add(c);
        return l;
    }

    private static void PairAdd(string code)
    {
        List<string> l = PairCodes();
        if (!l.Contains(code)) l.Add(code);
        if (l.Count > 8) l.RemoveRange(0, l.Count - 8);
        configKv["paircodes"] = string.Join(";", l.ToArray());
        SaveConfig();
    }

    private static void PairClear()
    {
        configKv["paircodes"] = "";
        SaveConfig();
    }

    // ---- 通信の署名 ----
    // 合図の末尾に " ~<時刻>.<署名>" を付ける。署名は HMAC-SHA256(コード, 本文|時刻) の先頭12バイト(24桁)。
    // オンでコードがあるとき、署名の無い・合わない・時刻が±45秒以上ずれた合図は捨てる。
    // オフのときは、付いている署名を外して今まで通りに読む。限界: 有効な時間内(45秒)の使い回しは防げない
    private const int LinkTolerance = 45;
    private static readonly object linkLock = new object();
    private static long linkCacheTick = -100000;
    private static bool linkOn;
    private static byte[] linkSignKey;
    private static List<byte[]> linkVerifyKeys = new List<byte[]>();
    private static long linkLastWarn = -100000;

    private static void LinkRefresh()
    {
        lock (linkLock)
        {
            long now = Environment.TickCount;
            if (now - linkCacheTick < 1000) return;
            linkCacheTick = now;
            List<string> codes = PairCodes();
            string v;
            linkOn = codes.Count > 0 && configKv.TryGetValue("secure", out v) && v == "1";
            linkSignKey = codes.Count > 0 ? Encoding.UTF8.GetBytes(codes[codes.Count - 1]) : null;
            List<byte[]> keys = new List<byte[]>();
            foreach (string c in codes) keys.Add(Encoding.UTF8.GetBytes(c));
            linkVerifyKeys = keys;
        }
    }

    private static string LinkMac(byte[] key, string core, long ts)
    {
        using (HMACSHA256 h = new HMACSHA256(key))
        {
            byte[] m = h.ComputeHash(Encoding.UTF8.GetBytes(core + "|" + ts));
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 12; i++) sb.Append(m[i].ToString("x2"));
            return sb.ToString();
        }
    }

    private static bool LinkSecure() { LinkRefresh(); return linkOn; }
    private static void LinkInvalidate() { lock (linkLock) { linkCacheTick = -100000; } }

    private static string LinkSign(string text)
    {
        LinkRefresh();
        byte[] key; bool on;
        lock (linkLock) { key = linkSignKey; on = linkOn; }
        if (!on || key == null) return text;
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return text + " ~" + ts + "." + LinkMac(key, text, ts);
    }

    /// 受信した合図から署名を外す。null = 捨てる
    private static string LinkOpen(string s)
    {
        string core = s; long ts = 0; string sig = ""; bool signed = false;
        int i = s.LastIndexOf(" ~", StringComparison.Ordinal);
        if (i >= 0)
        {
            string tok = s.Substring(i + 2);
            int dot = tok.IndexOf('.');
            long t;
            if (dot > 0 && long.TryParse(tok.Substring(0, dot), out t) && tok.Length - dot - 1 == 24)
            {
                core = s.Substring(0, i); ts = t; sig = tok.Substring(dot + 1); signed = true;
            }
        }
        LinkRefresh();
        List<byte[]> keys; bool on;
        lock (linkLock) { keys = linkVerifyKeys; on = linkOn; }
        if (!on) return core;
        if (!signed || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > LinkTolerance) return null;
        foreach (byte[] k in keys) if (LinkMac(k, core, ts) == sig) return core;
        return null;
    }

    private static void LinkNoteRejected(string ip)
    {
        long now = Environment.TickCount;
        if (now - linkLastWarn < 10000) return;
        linkLastWarn = now;
        Log("署名の無い/合わない合図を捨てました (" + ip + ")");
    }

    private static string PairSign(string code, string from, string target, long ts)
    {
        string msg = "restart|" + from + "|" + target + "|" + ts;
        using (HMACSHA256 h = new HMACSHA256(Encoding.UTF8.GetBytes(code)))
        {
            StringBuilder sb = new StringBuilder();
            foreach (byte b in h.ComputeHash(Encoding.UTF8.GetBytes(msg))) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    /// 受けた再起動の合図を確かめる。問題があれば理由を返す(null = 受け付ける)
    private static string PairVerify(string from, string target, long ts, string sig)
    {
        List<string> codes = PairCodes();
        if (codes.Count == 0) return "この端末はペアリングされていません";
        long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        if (Math.Abs(now - ts) > PairTolerance) return "時刻が " + PairTolerance + " 秒以上ずれています(親と子の時計を確認してください)";
        bool ok = false;
        foreach (string c in codes) if (PairSign(c, from, target, ts) == sig) { ok = true; break; }
        if (!ok) return "署名が合いません(コードが違う可能性があります)";
        string last;
        long lastTs;
        if (configKv.TryGetValue("pairlastts", out last) && long.TryParse(last, out lastTs) && ts <= lastTs) return "古い合図です";
        configKv["pairlastts"] = ts.ToString();
        SaveConfig();
        return null;
    }

    private static void HandleRestart(string[] rest, string from)
    {
        // rest: 宛先ID ts 署名
        long ts;
        if (rest.Length < 3 || rest[0] != myId || !long.TryParse(rest[1], out ts)) return;
        string why = PairVerify(from, myId, ts, rest[2]);
        if (why != null) { Log("リモート再起動を拒否: " + why); return; }
        Log("リモート再起動: " + PeerName(from) + " の指示で再起動します");
        if (uiCtx != null && restartAction != null) uiCtx.Post(delegate { restartAction(); }, null);
    }

    private static void ApplyCursor(string kind, string[] args)
    {
        lastRemoteInput = DateTime.UtcNow;
        if (kind == "mv")
        {
            double dx, dy;
            if (args.Length < 2 || !double.TryParse(args[0], out dx) || !double.TryParse(args[1], out dy)) return;
            vx += dx; vy += dy;
            double ry = (vy - ScrY) / ScrH;
            double rx = (vx - ScrX) / ScrW;
            if (pushPx <= 0)
            {
                if (vx >= ScrX + ScrW && Cross("right", ry)) return;
                if (vx < ScrX && Cross("left", ry)) return;
                if (vy >= ScrY + ScrH && Cross("down", rx)) return;
                if (vy < ScrY && Cross("up", rx)) return;
            }
            else
            {
                // 端に張り付いたまま押し込んだ量が push= の値に達したら渡す
                if (vx >= ScrX + ScrW) { pushAccR += vx - (ScrX + ScrW - 1); vx = ScrX + ScrW - 1; if (pushAccR >= pushPx) { ClearPush(); if (Cross("right", ry)) return; } }
                else pushAccR = 0;
                if (vx < ScrX) { pushAccL += ScrX - vx; vx = ScrX; if (pushAccL >= pushPx) { ClearPush(); if (Cross("left", ry)) return; } }
                else pushAccL = 0;
                if (vy >= ScrY + ScrH) { pushAccD += vy - (ScrY + ScrH - 1); vy = ScrY + ScrH - 1; if (pushAccD >= pushPx) { ClearPush(); if (Cross("down", rx)) return; } }
                else pushAccD = 0;
                if (vy < ScrY) { pushAccU += ScrY - vy; vy = ScrY; if (pushAccU >= pushPx) { ClearPush(); if (Cross("up", rx)) return; } }
                else pushAccU = 0;
            }
            if (vx < ScrX) vx = ScrX;
            if (vx > ScrX + ScrW - 1) vx = ScrX + ScrW - 1;
            if (vy < ScrY) vy = ScrY;
            if (vy > ScrY + ScrH - 1) vy = ScrY + ScrH - 1;
            Warp();
            UpdateGlow();
        }
        else if (kind == "dn" || kind == "up")
        {
            int b;
            if (args.Length < 1 || !int.TryParse(args[0], out b)) return;
            bool down = kind == "dn";
            uint f = b == 1 ? (down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP)
                   : b == 2 ? (down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP)
                   : (down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP);
            SendInputs(MakeMouse(f, 0));
            lock (heldLock) { if (down) heldButtons.Add(b); else heldButtons.Remove(b); }
        }
        else if (kind == "sc")
        {
            int dy;
            if (args.Length < 2 || !int.TryParse(args[0], out dy)) return;
            SendInputs(MakeMouse(MOUSEEVENTF_WHEEL, dy * 6)); // 倍率は感触に合わせて調整
        }
        else if (kind == "kd" || kind == "ku")
        {
            int code; long flags;
            if (args.Length < 2 || !int.TryParse(args[0], out code) || !long.TryParse(args[1], out flags)) return;
            bool down = kind == "kd";
            bool cmd = (flags & 0x100000L) != 0;
            // ⌘[ / ⌘] は文字キーではなく、Windows のブラウザ「戻る/進む」専用キーへ割り振る
            if (cmd && code == 33) { SendInputs(MakeKey(0xA6, !down)); return; }
            if (cmd && code == 30) { SendInputs(MakeKey(0xA7, !down)); return; }
            if (cmd && code == 126 && ForegroundKind() == Foreground.Explorer)
            {
                // エクスプローラーの「上の階層へ」= Alt+↑
                if (down) SendInputs(MakeKey(0x12, false), MakeKey(0x26, false));
                else SendInputs(MakeKey(0x26, true), MakeKey(0x12, true));
                return;
            }
            if (cmd && code == 31 && ForegroundKind() == Foreground.Explorer)
            {
                // エクスプローラーの「開く」= Enter
                SendInputs(MakeKey(0x0D, !down));
                return;
            }
            ushort vk;
            TrackHeld(kind, code, flags, 0);
            if (MacKeyToVK.TryGetValue(code, out vk))
            {
                SendInputs(MakeKey(vk, kind == "ku"));
                lock (heldLock) { if (kind == "kd") heldKeyVks.Add(vk); else heldKeyVks.Remove(vk); }
            }
        }
        else if (kind == "fl")
        {
            int code; long flags;
            if (args.Length < 2 || !int.TryParse(args[0], out code) || !long.TryParse(args[1], out flags)) return;
            long bit = code == 56 || code == 60 ? 0x20000L
                     : code == 59 || code == 62 ? 0x40000L
                     : code == 58 || code == 61 ? 0x80000L
                     : code == 55 || code == 54 ? 0x100000L : 0L;
            ushort vk;
            TrackHeld("fl", code, flags, 0);
            if (bit != 0 && MacKeyToVK.TryGetValue(code, out vk))
                SendInputs(MakeKey(vk, (flags & bit) == 0));
        }
    }

    /// 注入したまま離し忘れた修飾キーが残らないよう、全部まとめて離す(押しっぱなし事故の掃除)
    private static void ReleaseModifiers()
    {
        SendInputs(MakeKey(0x10, true), MakeKey(0x11, true), MakeKey(0x12, true), MakeKey(0x5B, true), MakeKey(0x5C, true));
    }

    // ---- セキュリティ確認画面(UAC 等のセキュアデスクトップ)への対処 ----
    // セキュアデスクトップやロック画面が出ている間、通常権限のアプリは入力を注入できない。
    // 注入できないのに保持したままだと、送り手側ではカーソルが消えてキーも飲まれたままになる
    private static bool secureDesktop = false;

    private static bool InputDesktopBlocked()
    {
        IntPtr d = OpenInputDesktop(0, false, 0x0100); // DESKTOP_SWITCHDESKTOP
        if (d == IntPtr.Zero) return true;
        CloseDesktop(d);
        return false;
    }

    private static bool IsElevated()
    {
        try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
        catch (Exception) { return false; }
    }

    /// 受け取っているカーソルを送り手に返す(戻す先が無ければ何もしない)
    private static void ReturnCursor(string reason)
    {
        if (!holding || cameFrom == null) return;
        string back = cameFrom;
        ReleaseHeldInput(reason);
        holding = false; cameFrom = null;
        HideGlow();
        SendFast("leave " + back + " 0.5");
        Log("カーソル共有: " + reason + "のため、" + PeerName(back) + " へカーソルを返しました");
    }

    private static void WatchDesktop()
    {
        bool blocked = InputDesktopBlocked();
        if (blocked == secureDesktop) return;
        secureDesktop = blocked;
        if (blocked)
        {
            Log("セキュリティ確認画面を検出: 入力の再現を止めます");
            ReturnCursor("セキュリティ確認画面");
        }
        else
        {
            Log("通常の画面に戻りました");
            ReleaseModifiers(); // 確認画面の間に離せなかった修飾キーの掃除
        }
    }

    /// 通常権限 / 管理者権限で自分自身を起動し直す。起動できたら true(呼び出し側が終了する)
    private static bool Relaunch(bool elevated)
    {
        // 二重起動防止の Mutex を先に手放さないと、新しいプロセスが弾かれる
        try { singleMutex.ReleaseMutex(); singleMutex.Close(); } catch { }
        try
        {
            ProcessStartInfo psi;
            if (elevated)
            {
                psi = new ProcessStartInfo(Application.ExecutablePath);
                psi.Verb = "runas";
            }
            else
            {
                // 管理者権限を引き継がないよう、エクスプローラー経由で通常権限として起動する
                psi = new ProcessStartInfo("explorer.exe", "\"" + Application.ExecutablePath + "\"");
            }
            psi.UseShellExecute = true;
            Process.Start(psi);
            return true;
        }
        catch (Exception)
        {
            // 管理者の確認を取り消したときなどは、このまま動かし続ける
            bool created;
            singleMutex = new Mutex(true, "OneManCursor.WindowsPeer", out created);
            return false;
        }
    }

    private static void HandleAssign(string[] args)
    {
        links.Clear();
        Dictionary<string, string> newColors = new Dictionary<string, string>();
        foreach (string t in args)
        {
            if (t.StartsWith("c:"))
            {
                string kv = t.Substring(2);
                int ceq = kv.IndexOf('=');
                if (ceq > 0) newColors[kv.Substring(0, ceq)] = kv.Substring(ceq + 1);
                continue;
            }
            int eq = t.IndexOf('=');
            if (eq <= 0) continue;
            string d = t.Substring(0, eq);
            if (d != "left" && d != "right" && d != "up" && d != "down") continue;
            PeerLinkC l = new PeerLinkC();
            l.Dir = d;
            l.Spec = t.Substring(eq + 1);
            if (l.Spec.Length > 0) links.Add(l);
        }
        if (newColors.Count > 0)
        {
            colorMap = newColors;
            List<string> cparts = new List<string>();
            foreach (KeyValuePair<string, string> p in colorMap) cparts.Add(p.Key + "=" + p.Value);
            configKv["colors"] = string.Join(";", cparts.ToArray());
        }
        SaveConfig();
        Log("レイアウト: 割り当てを受けました");
    }

    // カーソルの現在地を全マシンへ知らせる(自分が保持者になったとき)
    private static void SendAtSelf()
    {
        cursorAt = myId;
        List<string> ids = new List<string>(peers.Keys);
        foreach (string pid in ids)
        {
            if (pid != myId) SendFast("at " + pid + " " + myId);
        }
    }

    // ---- 切り替え画面の連動 ----
    private static bool SwitchAlive()
    {
        return switching && (DateTime.Now - switchAt).TotalSeconds < 20;
    }

    private static void SetSwitching(bool on)
    {
        switching = on;
        if (on) switchAt = DateTime.Now;
    }

    private static void SendSwitchAll(string kind)
    {
        Log("送信 " + kind);
        List<string> ids = new List<string>(peers.Keys);
        foreach (string pid in ids)
        {
            if (pid != myId) SendFast(kind + " " + pid);
        }
    }

    /// 合図を受けて自分のタスクビューを開く
    private static void OpenSwitchLocal()
    {
        if (SwitchAlive()) return; // 既に開いているときに Win+Tab を送るとトグルで閉じてしまう
        Log("切り替え連動: 合図でタスクビューを開きます");
        SetSwitching(true);
        SendInputs(MakeKey(0x5B, false), MakeKey(0x09, false), MakeKey(0x09, true), MakeKey(0x5B, true));
    }

    /// 他端末から「確定」を受けた: 一覧を開いているときだけ Esc で閉じる
    private static void ReceiveDoneSwitch()
    {
        if (!SwitchAlive()) return;
        Log("切り替え連動: 確定を受けて閉じます");
        switching = false;
        SendInputs(MakeKey(0x1B, false), MakeKey(0x1B, true));
    }

    /// 自分が確定した: 他端末へ知らせる(自分は閉じなくてよい)
    private static void DecideSwitch()
    {
        if (!SwitchAlive()) return;
        Log("切り替え連動: 確定を送信");
        switching = false;
        SendSwitchAll("swdone");
    }

    private static void InstallSwitchHooks()
    {
        kbProc = KbHookCallback;
        fgProc = FgCallback;
        kbHook = SetWindowsHookEx(13, kbProc, GetModuleHandle(null), 0);
        fgHook = SetWinEventHook(0x0003, 0x0003, IntPtr.Zero, fgProc, 0, 0, 0);
        Log("切り替え連動: フック開始 kb=" + kbHook + " fg=" + fgHook);
    }

    private static IntPtr KbHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                int vk = System.Runtime.InteropServices.Marshal.ReadInt32(lParam);
                int flags = System.Runtime.InteropServices.Marshal.ReadInt32(lParam, 8);
                if ((flags & 0x10) != 0) return CallNextHookEx(kbHook, nCode, wParam, lParam); // 注入されたキー(自分の合図など)は物理キーと誤認しない
                int msg = wParam.ToInt32();
                bool down = msg == 0x0100 || msg == 0x0104;
                bool up = msg == 0x0101 || msg == 0x0105;
                if (down && vk == 0x09)
                {
                    if ((GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0)
                    {
                        // Win+Tab(タスクビュー)開始: 他端末へ「開く」合図(Win を離すまで再送しない)
                        if (!winTabArmed) { winTabArmed = true; Log("切り替え連動: Win+Tab 開始"); SetSwitching(true); SendSwitchAll("swopen"); }
                    }
                }
                else if (up && (vk == 0x5B || vk == 0x5C))
                {
                    winTabArmed = false;
                }
                else if (down && vk == 0x1B)
                {
                    // Esc で一覧を閉じたときも確定と同じ扱い
                    DecideSwitch();
                }
            }
            catch (Exception) { }
        }
        return CallNextHookEx(kbHook, nCode, wParam, lParam);
    }

    private static void FgCallback(IntPtr h, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // 最前面ウィンドウの変化 = タスクビューでの確定(開いた直後の変化は除く)
        if (!SwitchAlive()) return;
        if ((DateTime.Now - switchAt).TotalMilliseconds < 1200) return;
        DecideSwitch();
    }

    /// 画面確認: 自分の色で画面全体を薄く光らせる
    private static Form identifyForm;
    private static void ShowIdentify()
    {
        if (uiCtx == null) return;
        uiCtx.Post(delegate
        {
            try
            {
                if (identifyForm == null)
                {
                    identifyForm = new Form();
                    identifyForm.FormBorderStyle = FormBorderStyle.None;
                    identifyForm.ShowInTaskbar = false;
                    identifyForm.TopMost = true;
                    identifyForm.StartPosition = FormStartPosition.Manual;
                    Label lb = new Label();
                    lb.Name = "lb";
                    lb.Dock = DockStyle.Fill;
                    lb.TextAlign = ContentAlignment.MiddleCenter;
                    lb.Font = new Font("Yu Gothic UI", 48, FontStyle.Bold);
                    lb.ForeColor = Color.White;
                    identifyForm.Controls.Add(lb);
                }
                Color c = Color.FromArgb(0, 120, 215);
                string hex;
                if (colorMap.TryGetValue(myId, out hex))
                {
                    try { c = ColorTranslator.FromHtml(hex); } catch (Exception) { }
                }
                identifyForm.BackColor = c;
                identifyForm.Opacity = 0.35;
                identifyForm.Bounds = SystemInformation.VirtualScreen;
                ((Label)identifyForm.Controls["lb"]).Text = myName;
                identifyForm.Show();
                identifyForm.BringToFront();
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 1600;
                t.Tick += delegate { t.Stop(); identifyForm.Hide(); t.Dispose(); };
                t.Start();
            }
            catch (Exception) { }
        }, null);
    }

    // ---- 偽カーソル(マウスが無い PC 向け) ----
    // マウスをつないでいない Windows は、画面にカーソルを描かない。Mac から操作を渡しても
    // どこにカーソルがあるか見えないので、保持中は代わりの矢印を自分で重ねて描く。
    // クリックは素通りする。設定(ini の fakecursor): 空 = 自動(マウスが無いときだけ) / on = 常に / off = 出さない
    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public int ptX; public int ptY; }
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    private static int fakeRaiseTick;

    // ---- Windows 起動時の自動起動 (HKCU\\...\\Run。管理者権限は不要) ----
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "OneManCursor";
    private static string RunCommand() { return "\"" + Application.ExecutablePath + "\""; }
    private static bool StartupEnabled()
    {
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath))
                return k != null && k.GetValue(RunValueName) != null;
        }
        catch (Exception) { return false; }
    }
    private static bool SetStartup(bool on)
    {
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (on) k.SetValue(RunValueName, RunCommand());
                else k.DeleteValue(RunValueName, false);
            }
            return true;
        }
        catch (Exception) { return false; }
    }

    private static Form fakeCur;
    private static int fakeX = int.MinValue, fakeY = int.MinValue;

    private static string FakeCursorMode()
    {
        string v;
        return configKv.TryGetValue("fakecursor", out v) && (v == "on" || v == "off") ? v : "auto";
    }

    /// 本物のカーソルが画面に出ていないか(マウスが無い、またはカーソルが非表示)
    private static bool SystemCursorMissing()
    {
        if (GetSystemMetrics(19) == 0) return true; // SM_MOUSEPRESENT: マウスが1つも無い
        CURSORINFO ci = new CURSORINFO();
        ci.cbSize = Marshal.SizeOf(typeof(CURSORINFO));
        return GetCursorInfo(ref ci) && (ci.flags & 1) == 0; // CURSOR_SHOWING が立っていない
    }

    private static Form MakeFakeCursor()
    {
        GlowForm f = new GlowForm();
        f.FormBorderStyle = FormBorderStyle.None;
        f.ShowInTaskbar = false;
        f.TopMost = true;
        f.StartPosition = FormStartPosition.Manual;
        f.BackColor = Color.Magenta;
        f.TransparencyKey = Color.Magenta;
        float scale;
        using (Graphics g0 = f.CreateGraphics()) scale = g0.DpiX / 96f;
        f.ClientSize = new Size((int)(16 * scale) + 2, (int)(24 * scale) + 2);
        f.Paint += delegate(object sender, PaintEventArgs e)
        {
            // 標準の矢印に近い形。先端が (1,1) になるよう、輪郭の分だけずらして描く
            float[][] pts = new float[][] {
                new float[] { 0, 0 }, new float[] { 0, 17 }, new float[] { 4, 13 }, new float[] { 7, 20 },
                new float[] { 10, 19 }, new float[] { 7, 12 }, new float[] { 12, 12 } };
            Point[] poly = new Point[pts.Length];
            for (int i = 0; i < pts.Length; i++) poly[i] = new Point((int)(pts[i][0] * scale) + 1, (int)(pts[i][1] * scale) + 1);
            e.Graphics.FillPolygon(Brushes.White, poly);
            using (Pen pen = new Pen(Color.Black, Math.Max(1f, scale)))
                e.Graphics.DrawPolygon(pen, poly);
        };
        return f;
    }

    /// UI スレッドのタイマーから呼ぶ。保持中(Mac から操作を受けている間)だけ、カーソルの位置に矢印を出す
    private static void UpdateFakeCursor()
    {
        string mode = FakeCursorMode();
        bool want = holding && !secureDesktop && mode != "off" && (mode == "on" || SystemCursorMissing());
        if (!want)
        {
            if (fakeCur != null && fakeCur.Visible) { fakeCur.Hide(); fakeX = int.MinValue; }
            return;
        }
        if (fakeCur == null) fakeCur = MakeFakeCursor();
        int x = (int)vx - 1, y = (int)vy - 1;
        if (!fakeCur.Visible) { fakeCur.Show(); fakeX = int.MinValue; }
        if (x != fakeX || y != fakeY)
        {
            fakeCur.Location = new Point(x, y);
            fakeX = x; fakeY = y;
        }
        // タスクバーや右クリックメニューも最前面なので、後から出たものの下に潜らないよう、
        // 定期的に最前面の一番上へ引き上げ直す(約50msごと。アクティブ化はしない)
        if (++fakeRaiseTick >= 3)
        {
            fakeRaiseTick = 0;
            SetWindowPos(fakeCur.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x13 | 0x40); // NOMOVE|NOSIZE|NOACTIVATE|SHOWWINDOW
        }
    }

    // ---- 端ボーダー表示 (Mac 版 EdgeGlow と同じ見た目) ----
    // 保持中にカーソルがいずれかの移動先 (リンクのある端) の56px以内に入ると、移動できる
    // 区間が全部、それぞれの行き先マシンの色ではっきり光る (95%)。輪郭全体を一番近い色で
    // 光らせることはしない。
    // クリックは素通りする
    private sealed class GlowForm : Form
    {
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x20 | 0x8000000 | 0x80; // WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return cp;
            }
        }
    }

    private static GlowForm glowT, glowB, glowL, glowR;
    private static GlowForm[] glowSegs;
    private static string glowKey = "";

    private static GlowForm MakeGlowStrip()
    {
        GlowForm f = new GlowForm();
        f.FormBorderStyle = FormBorderStyle.None;
        f.ShowInTaskbar = false;
        f.TopMost = true;
        f.StartPosition = FormStartPosition.Manual;
        return f;
    }

    private struct GlowSegInfo { public string Dir; public double S; public double E; public Color C; }

    private static void HideGlow() { SetGlow("", Color.Black, null); }

    private static void SetGlow(string key, Color outlineColor, GlowSegInfo[] segs)
    {
        if (uiCtx == null) return;
        if (key == glowKey) return;
        glowKey = key;
        uiCtx.Post(delegate
        {
            try
            {
                if (glowT == null)
                {
                    glowT = MakeGlowStrip(); glowB = MakeGlowStrip();
                    glowL = MakeGlowStrip(); glowR = MakeGlowStrip();
                    glowSegs = new GlowForm[12];
                    for (int gi = 0; gi < glowSegs.Length; gi++) glowSegs[gi] = MakeGlowStrip();
                }
                if (key.Length == 0 || segs == null)
                {
                    glowT.Hide(); glowB.Hide(); glowL.Hide(); glowR.Hide();
                    foreach (GlowForm f in glowSegs) f.Hide();
                    return;
                }
                int bx = ScrX, by = ScrY, bw = ScrW, bh = ScrH;
                // 輪郭全体は光らせない。移動できる区間だけを光らせる
                glowT.Hide(); glowB.Hide(); glowL.Hide(); glowR.Hide();
                for (int i = 0; i < glowSegs.Length; i++)
                {
                    GlowForm f = glowSegs[i];
                    if (i >= segs.Length) { f.Hide(); continue; }
                    GlowSegInfo g = segs[i];
                    f.BackColor = g.C; f.Opacity = 0.95;
                    // 区間の両端に余白を空け、隣同士の色が混ざらないようにする
                    if (g.Dir == "left" || g.Dir == "right")
                    {
                        int y0 = by + (int)(g.S * bh), len = (int)((g.E - g.S) * bh);
                        if (len > 24) { y0 += 10; len -= 20; }
                        f.Bounds = new Rectangle(g.Dir == "left" ? bx : bx + bw - 7, y0, 7, Math.Max(2, len));
                    }
                    else
                    {
                        int x0 = bx + (int)(g.S * bw), len = (int)((g.E - g.S) * bw);
                        if (len > 24) { x0 += 10; len -= 20; }
                        f.Bounds = new Rectangle(x0, g.Dir == "up" ? by : by + bh - 7, Math.Max(2, len), 7);
                    }
                    f.Show();
                    f.BringToFront();
                }
            }
            catch (Exception) { }
        }, null);
    }

    private static Color PeerColor(string id)
    {
        string hex;
        if (colorMap.TryGetValue(id, out hex))
        {
            try { return ColorTranslator.FromHtml(hex); } catch (Exception) { }
        }
        // Mac 版と同じ既定色: ID の djb2 ハッシュ → 色相、彩度 0.65・明度 0.95
        ulong h = 5381;
        foreach (char ch in id) h = h * 33 + ch;
        double hue = (h % 360) / 360.0;
        double cc = 0.95 * 0.65;
        double xx = cc * (1 - Math.Abs((hue * 6) % 2 - 1));
        double mm = 0.95 - cc;
        double r, g, b;
        if (hue < 1.0 / 6) { r = cc; g = xx; b = 0; }
        else if (hue < 2.0 / 6) { r = xx; g = cc; b = 0; }
        else if (hue < 3.0 / 6) { r = 0; g = cc; b = xx; }
        else if (hue < 4.0 / 6) { r = 0; g = xx; b = cc; }
        else if (hue < 5.0 / 6) { r = xx; g = 0; b = cc; }
        else { r = cc; g = 0; b = xx; }
        return Color.FromArgb((int)((r + mm) * 255), (int)((g + mm) * 255), (int)((b + mm) * 255));
    }

    private static void UpdateGlow()
    {
        if (!holding || forwardTo != null) { HideGlow(); return; }
        double x = vx - ScrX, y = vy - ScrY;
        // いずれかの移動先 (リンクのある端) に近づいたら、移動先を全部光らせる
        bool near = false;
        foreach (PeerLinkC l in links)
        {
            double dist;
            if (l.Dir == "left") dist = x;
            else if (l.Dir == "right") dist = ScrW - x;
            else if (l.Dir == "up") dist = y;
            else dist = ScrH - y;
            if (dist <= 56) { near = true; break; }
        }
        if (!near || links.Count == 0) { HideGlow(); return; }
        List<GlowSegInfo> found = new List<GlowSegInfo>();
        foreach (PeerLinkC l in links)
        {
            double s, e;
            SpecSpan(l.Spec, out s, out e);
            GlowSegInfo g;
            g.Dir = l.Dir; g.S = s; g.E = e; g.C = PeerColor(l.Id);
            found.Add(g);
        }
        string key = "";
        foreach (GlowSegInfo g in found) key += g.Dir + "|" + g.S + "|" + g.E + "|" + g.C.ToArgb() + ";";
        SetGlow(key, Color.Black, found.ToArray());
    }

    private static DateTime lastThumbAt = DateTime.MinValue;
    // レイアウト編集を開いている Mac から threq が来たら、自分の画面の縮小 JPEG を断片で返す
    private static void SendThumb(string to)
    {
        DateTime now = DateTime.Now;
        if ((now - lastThumbAt).TotalSeconds < 2) return;
        lastThumbAt = now;
        try
        {
            Rectangle b = Screen.PrimaryScreen.Bounds;
            using (Bitmap bmp = new Bitmap(b.Width, b.Height))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(b.Location, Point.Empty, b.Size);
                int tw = 320;
                int th = Math.Max(1, (int)(320.0 * b.Height / Math.Max(1, b.Width)));
                using (Bitmap small = new Bitmap(bmp, new Size(tw, th)))
                using (MemoryStream ms = new MemoryStream())
                {
                    ImageCodecInfo codec = null;
                    foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                        if (c.MimeType == "image/jpeg") { codec = c; break; }
                    EncoderParameters eps = new EncoderParameters(1);
                    eps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 55L);
                    if (codec != null) small.Save(ms, codec, eps); else small.Save(ms, ImageFormat.Jpeg);
                    string b64 = Convert.ToBase64String(ms.ToArray());
                    string tid = Guid.NewGuid().ToString("N").Substring(0, 8);
                    int total = (b64.Length + 799) / 800;
                    for (int i = 0; i < total; i++)
                    {
                        string chunk = b64.Substring(i * 800, Math.Min(800, b64.Length - i * 800));
                        SendFast("thimg " + to + " " + tid + " " + i + " " + total + " " + chunk);
                    }
                }
            }
        }
        catch (Exception ex) { Log("サムネ送信に失敗: " + ex.Message); }
    }

    private static void ReceiveCursor(string kind, string[] rest, string from)
    {
        if (kind == "restart") { HandleRestart(rest, from); return; }
        // rest[0] は宛先ID
        if (rest.Length < 1 || rest[0] != myId) return;
        string[] args = new string[rest.Length - 1];
        Array.Copy(rest, 1, args, 0, args.Length);

        if (kind == "assign") { HandleAssign(args); return; }
        if (kind == "at") { if (args.Length >= 1) cursorAt = args[0]; return; }
        if (kind == "swopen") { OpenSwitchLocal(); return; }
        if (kind == "swdone") { ReceiveDoneSwitch(); return; }
        if (kind == "srch")
        {
            if (!searching)
            {
                searching = true; searchAt = DateTime.Now;
                Log("検索連動: 検索を開きます");
                SendInputs(MakeKey(0x5B, false), MakeKey(0x53, false), MakeKey(0x53, true), MakeKey(0x5B, true)); // Win+S
            }
            return;
        }
        if (kind == "sqry" && args.Length >= 3 && searching)
        {
            if (!IsForegroundSearch()) { searching = false; ReleaseModifiers(); return; }
            string text = "";
            if (args[2] != "~")
            {
                try { text = Encoding.UTF8.GetString(Convert.FromBase64String(args[2])); }
                catch (Exception) { text = ""; }
            }
            var qlist = new List<INPUT>();
            qlist.Add(MakeKey(0x11, false)); qlist.Add(MakeKey(0x41, false)); qlist.Add(MakeKey(0x41, true)); qlist.Add(MakeKey(0x11, true)); // Ctrl+A
            if (text.Length == 0)
            {
                qlist.Add(MakeKey(0x08, false)); qlist.Add(MakeKey(0x08, true));
            }
            else
            {
                foreach (char ch in text) { qlist.Add(MakeUnicode(ch, false)); qlist.Add(MakeUnicode(ch, true)); }
            }
            SendInputs(qlist.ToArray());
            return;
        }
        if (kind == "skey" && args.Length >= 3 && searching)
        {
            if (args[2] == "bs") PressKey(0x08);
            else if (args[2] == "ret") { PressKey(0x0D); searching = false; }
            return;
        }
        if (kind == "sdone")
        {
            if (searching) { searching = false; ReleaseModifiers(); PressKey(0x1B); }
            return;
        }
        if ((kind == "kd" || kind == "ku" || kind == "fl") && searching)
        {
            // 検索の連動: 起点の打鍵をそのまま再現する。検索が最前面でなければ事故防止に終了
            if (!IsForegroundSearch()) { searching = false; ReleaseModifiers(); return; }
            ApplyCursor(kind, args);
            return;
        }
        if (kind == "fl" && !holding && forwardTo == null && args.Length >= 2)
        {
            // 連動中でなくても、修飾キーの「離す」だけは必ず通す。
            // 終了合図と前後して届いた「離す」を落とすと、キーが押されたままになる事故になる
            int fcode; long fflags;
            if (int.TryParse(args[0], out fcode) && long.TryParse(args[1], out fflags))
            {
                long bit = fcode == 56 || fcode == 60 ? 0x20000L
                         : fcode == 59 || fcode == 62 ? 0x40000L
                         : fcode == 58 || fcode == 61 ? 0x80000L
                         : fcode == 55 || fcode == 54 ? 0x100000L : 0L;
                ushort vk;
                if (bit != 0 && (fflags & bit) == 0 && MacKeyToVK.TryGetValue(fcode, out vk))
                    SendInputs(MakeKey(vk, true));
            }
            return;
        }
        if (kind == "identify") { ShowIdentify(); return; }
        if (kind == "threq") { SendThumb(from); return; }
        if (kind == "enter")
        {
            if (holding || forwardTo != null || args.Length < 1) return;
            double ratio;
            if (!double.TryParse(args[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out ratio)) ratio = 0.5;
            if (soloMode || secureDesktop)
            {
                // 単独モード / セキュリティ確認画面の間: 受け取らず、そのまま送り返す(送り手は「手元に戻ってきた」として処理する)
                SendFast("leave " + from + " " + args[0]);
                Log((soloMode ? "単独モード" : "セキュリティ確認画面") + ": " + PeerName(from) + " からのカーソルを返送しました");
                return;
            }
            holding = true;
            cameFrom = from;
            string d = null;
            if (args.Length > 1)
            {
                // 送り手が「出た方向」を付けていれば、その反対側の隣として自動で覚える(ini 編集は不要になる)
                string od = OppositeDir(args[1]);
                if (od != null) { LearnNeighbor(od, from); d = od; }
            }
            if (d == null) d = DirOf(from);
            if (d != null) PositionAtEdge(d, ratio, from);
            Log("カーソル共有: " + PeerName(from) + " から受け取りました");
            SendAtSelf();
            UpdateGlow();
        }
        else if (kind == "leave")
        {
            if (forwardTo == from && args.Length >= 1)
            {
                double ratio;
                if (!double.TryParse(args[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out ratio)) ratio = 0.5;
                forwardTo = null;
                holding = true; // cameFrom は元の相手のまま
                string d = DirOf(from);
                if (d != null) PositionAtEdge(d, ratio, from);
                Log("カーソル共有: 戻ってきました");
                SendAtSelf();
            }
        }
        else
        {
            if (holding) ApplyCursor(kind, args);
            else if (forwardTo != null) SendFast(kind + " " + forwardTo + " " + string.Join(" ", args));
        }
    }

    // Mac のキーコード → Windows の仮想キーコード(主なものだけ)
    private static readonly Dictionary<int, ushort> MacKeyToVK = new Dictionary<int, ushort>
    {
        {0,0x41},{1,0x53},{2,0x44},{3,0x46},{4,0x48},{5,0x47},{6,0x5A},{7,0x58},{8,0x43},{9,0x56},
        {11,0x42},{12,0x51},{13,0x57},{14,0x45},{15,0x52},{16,0x59},{17,0x54},{31,0x4F},{32,0x55},
        {34,0x49},{35,0x50},{37,0x4C},{38,0x4A},{40,0x4B},{45,0x4E},{46,0x4D},
        {18,0x31},{19,0x32},{20,0x33},{21,0x34},{23,0x35},{22,0x36},{26,0x37},{28,0x38},{25,0x39},{29,0x30},
        {49,0x20},{36,0x0D},{53,0x1B},{48,0x09},{51,0x08},{117,0x2E},{115,0x24},{119,0x23},{116,0x21},{121,0x22},
        {123,0x25},{124,0x27},{125,0x28},{126,0x26},
        {33,0xDB},{30,0xDD},{41,0xBA},{39,0xDE},{43,0xBC},{47,0xBE},{44,0xBF},{42,0xDC},{27,0xBD},{24,0xBB},{50,0xC0},
        {122,0x70},{120,0x71},{99,0x72},{118,0x73},{96,0x74},{97,0x75},{98,0x76},{100,0x77},{101,0x78},{109,0x79},{103,0x7A},{111,0x7B},
        {57,0x14},{55,0x5B},{54,0x5B},{56,0x10},{60,0x10},{58,0x12},{61,0x12},{59,0x11},{62,0x11},
    };

    // ---- スワイプの合図 ----
    private enum Foreground { None, Explorer, Chromium }

    private static Foreground ForegroundKind()
    {
        StringBuilder sb = new StringBuilder(256);
        GetClassName(GetForegroundWindow(), sb, sb.Capacity);
        string cls = sb.ToString();
        if (cls == "CabinetWClass" || cls == "ExploreWClass") return Foreground.Explorer;
        if (cls == "Chrome_WidgetWin_1") return Foreground.Chromium;
        return Foreground.None;
    }

    private static void ActSwipe(string action)
    {
        switch (action)
        {
            case "back": AltCombo(VK_LEFT); break;
            case "forward": AltCombo(VK_RIGHT); break;
            case "parent": AltCombo(VK_UP); break;
            case "open": PressKey(VK_RETURN); break;
            default: return;
        }
        Log("実行: " + action);
    }

    private static void ReceiveSwipe(string action, long seq)
    {
        DateTime now = DateTime.UtcNow;
        DateTime seenAt;
        if (seenActions.TryGetValue(seq, out seenAt) && (now - seenAt).TotalSeconds < 2) return;
        seenActions[seq] = now;

        Foreground kind = ForegroundKind();
        if (kind == Foreground.None)
        {
            Log("受信: " + action + " (対応アプリが最前面ではないので実行しません)");
            return;
        }
        if (kind == Foreground.Chromium && action != "back" && action != "forward")
        {
            Log("受信: " + action + " (Chromium 系では履歴移動だけ対応)");
            return;
        }
        Log("受信: " + action);
        ActSwipe(action);
    }

    private static Mutex singleMutex;

    // ---- ログ(常駐アプリなのでコンソールではなくメモリに貯め、必要なときだけ窓で見る) ----
    private static readonly List<string> logLines = new List<string>();
    private static TextBox logBox;
    private static Form logForm;

    private static void Log(string s)
    {
        string line = DateTime.Now.ToString("HH:mm:ss") + " " + s;
        lock (logLines)
        {
            logLines.Add(line);
            if (logLines.Count > 300) logLines.RemoveAt(0);
        }
        TextBox tb = logBox;
        if (tb != null && !tb.IsDisposed)
        {
            try { tb.BeginInvoke((MethodInvoker)delegate { if (logBox != null) logBox.AppendText(line + "\r\n"); }); }
            catch (Exception) { }
        }
    }

    private static void ShowLogWindow()
    {
        if (logForm != null && !logForm.IsDisposed) { logForm.Activate(); return; }
        logForm = new Form();
        logForm.Text = "ワンマンカーソル - ログ (自分の ID: " + myId + ")";
        logForm.Width = 680;
        logForm.Height = 380;
        TextBox tb = new TextBox();
        tb.Multiline = true;
        tb.ReadOnly = true;
        tb.Dock = DockStyle.Fill;
        tb.ScrollBars = ScrollBars.Vertical;
        tb.Font = new Font("Consolas", 9);
        lock (logLines) { tb.Text = string.Join("\r\n", logLines.ToArray()) + "\r\n"; }
        logBox = tb;
        logForm.Controls.Add(tb);
        logForm.FormClosed += delegate { logBox = null; logForm = null; };
        logForm.Show();
    }

    private static Icon MakeWaIcon()
    {
        Bitmap bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(64, 100, 220));
            using (Font f = new Font("Meiryo UI", 17, FontStyle.Bold))
            using (Brush b = new SolidBrush(Color.White))
            {
                g.DrawString("ワ", f, b, 1, 3);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    // ---- 更新の確認と入れ替え(GitHub Releases) ----
    // 新しい版があればトレイのメニューで知らせる。入れ替えはユーザーが「更新」を押したときだけ。
    // zip は GitHub が付ける SHA-256 と照合してから使う。動作中の exe は上書きできないが
    // 名前の変更はできるので、古い exe を .old にして新しい exe を置き、再起動する
    private const string AppVersion = "1.1.11";
    private const string ReleaseApi = "https://api.github.com/repos/riryo3/OneManCursor/releases/latest";
    private const string WinAsset = "OneManCursor-Windows.zip";

    private sealed class UpdateInfo
    {
        public string Version;
        public string ZipUrl;
        public string Sha256;
        public string PageUrl;
    }

    private static UpdateInfo updateAvailable;
    private static bool updating;

    private static bool IsNewerVersion(string a, string b)
    {
        string[] x = a.Split('.');
        string[] y = b.Split('.');
        int n = Math.Max(x.Length, y.Length);
        for (int i = 0; i < n; i++)
        {
            int p = 0, q = 0;
            if (i < x.Length) int.TryParse(x[i], out p);
            if (i < y.Length) int.TryParse(y[i], out q);
            if (p != q) return p > q;
        }
        return false;
    }

    private static object JsonGet(object o, string key)
    {
        Dictionary<string, object> d = o as Dictionary<string, object>;
        object v;
        if (d != null && d.TryGetValue(key, out v)) return v;
        return null;
    }

    /// 最新リリースを調べる。失敗したら理由を返す(null = 成功)。新しい版が無ければ info は null
    private static string QueryLatestRelease(out UpdateInfo info)
    {
        info = null;
        try
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(ReleaseApi);
            req.UserAgent = "OneManCursor/" + AppVersion;
            req.Accept = "application/vnd.github+json";
            req.Timeout = 20000;
            string json;
            using (WebResponse resp = req.GetResponse())
            using (StreamReader r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                json = r.ReadToEnd();
            JavaScriptSerializer ser = new JavaScriptSerializer();
            object root = ser.DeserializeObject(json);
            string tag = JsonGet(root, "tag_name") as string;
            if (tag == null) return "リリース情報を読めませんでした";
            string version = tag.StartsWith("v") ? tag.Substring(1) : tag;
            if (!IsNewerVersion(version, AppVersion)) return null;
            string page = JsonGet(root, "html_url") as string;
            if (page == null) page = "https://github.com/riryo3/OneManCursor/releases/latest";
            System.Collections.IEnumerable assets = JsonGet(root, "assets") as System.Collections.IEnumerable;
            if (assets != null)
            {
                foreach (object a in assets)
                {
                    if ((JsonGet(a, "name") as string) != WinAsset) continue;
                    string url = JsonGet(a, "browser_download_url") as string;
                    string digest = JsonGet(a, "digest") as string;
                    if (url == null || !url.StartsWith("https://") || digest == null || !digest.StartsWith("sha256:")) break;
                    UpdateInfo u = new UpdateInfo();
                    u.Version = version;
                    u.ZipUrl = url;
                    u.Sha256 = digest.Substring(7).ToLowerInvariant();
                    u.PageUrl = page;
                    info = u;
                    return null;
                }
            }
            return "v" + version + " の更新ファイルまたは SHA-256 が見つかりません。リリースのページから手動で更新してください";
        }
        catch (Exception e)
        {
            return "GitHub に接続できませんでした: " + e.Message;
        }
    }

    /// 前回の更新で残った古い exe を片付ける(起動時)
    private static void CleanOldExe()
    {
        try { File.Delete(Application.ExecutablePath + ".old"); } catch (Exception) { }
    }

    /// ダウンロード → SHA-256 照合 → 展開 → 入れ替え。成功したら null、失敗したら理由を返す
    private static string DownloadAndSwap(UpdateInfo info)
    {
        string exe = Application.ExecutablePath;
        string dir = Path.GetDirectoryName(exe);
        string work = Path.Combine(Path.GetTempPath(), "OneManCursor-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 置き場所に書き込めるか(Program Files などでは自動入れ替えできない)
            string probe = Path.Combine(dir, ".update-probe");
            try { File.WriteAllText(probe, ""); File.Delete(probe); }
            catch (Exception)
            {
                return "この場所(" + dir + ")には書き込めないため、自動で入れ替えできません。リリースのページからダウンロードして、手動で入れ替えてください";
            }
            Directory.CreateDirectory(work);
            string zip = Path.Combine(work, "update.zip");
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            using (WebClient wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "OneManCursor/" + AppVersion;
                wc.DownloadFile(info.ZipUrl, zip);
            }
            string hash;
            using (FileStream fs = File.OpenRead(zip))
            using (SHA256 sha = SHA256.Create())
            {
                StringBuilder sb = new StringBuilder();
                foreach (byte b in sha.ComputeHash(fs)) sb.Append(b.ToString("x2"));
                hash = sb.ToString();
            }
            if (hash != info.Sha256) return "ダウンロードしたファイルの SHA-256 が一致しません。更新を中止しました";
            string ex = Path.Combine(work, "x");
            ZipFile.ExtractToDirectory(zip, ex);
            string newExe = Path.Combine(ex, "OneManCursor.exe");
            if (!File.Exists(newExe) || new FileInfo(newExe).Length < 10000) return "展開したアプリの検証に失敗しました。更新を中止しました";

            string old = exe + ".old";
            try { if (File.Exists(old)) File.Delete(old); } catch (Exception) { }
            File.Move(exe, old);
            try
            {
                File.Move(newExe, exe);
            }
            catch (Exception)
            {
                File.Move(old, exe); // 置けなかったら元に戻す
                throw;
            }
            // ソースや説明は、あれば上書きする(失敗しても更新は続ける)
            foreach (string name in new string[] { "OneManCursor.cs", "README-Windows.txt", "build.bat" })
            {
                try
                {
                    string src = Path.Combine(ex, name);
                    if (File.Exists(src)) File.Copy(src, Path.Combine(dir, name), true);
                }
                catch (Exception) { }
            }
            return null;
        }
        catch (Exception e)
        {
            return "更新に失敗しました: " + e.Message;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (Exception) { }
        }
    }

    /// ペアリングコードの入力ダイアログ。OK で入力された文字列、キャンセルで null
    private static string PromptPairCode()
    {
        using (Form f = new Form())
        {
            f.Text = "ペアリングコードを入力";
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.StartPosition = FormStartPosition.CenterScreen;
            f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = true;
            f.ClientSize = new Size(380, 120);
            Label l = new Label();
            l.Text = "親の Mac に表示されたコード(例: ABCDE-FGHJK)を入力してください。";
            l.SetBounds(12, 12, 356, 36);
            TextBox t = new TextBox();
            t.SetBounds(12, 52, 356, 24);
            Button ok = new Button();
            ok.Text = "ペアリング"; ok.DialogResult = DialogResult.OK;
            ok.SetBounds(188, 86, 88, 26);
            Button cancel = new Button();
            cancel.Text = "キャンセル"; cancel.DialogResult = DialogResult.Cancel;
            cancel.SetBounds(282, 86, 88, 26);
            f.Controls.Add(l); f.Controls.Add(t); f.Controls.Add(ok); f.Controls.Add(cancel);
            f.AcceptButton = ok; f.CancelButton = cancel;
            f.TopMost = true;
            return f.ShowDialog() == DialogResult.OK ? t.Text : null;
        }
    }

    private sealed class TrayContext : ApplicationContext
    {
        private readonly NotifyIcon icon;
        private readonly ToolStripMenuItem cursorItem;
        private ToolStripMenuItem updateItem;
        private ToolStripMenuItem updateAutoItem;

        /// 二重起動防止の Mutex を先に手放してから、自分を起動し直す
        private void RestartSelf()
        {
            try { singleMutex.ReleaseMutex(); singleMutex.Close(); } catch { }
            icon.Visible = false;
            Application.Restart();
        }

        private void RefreshUpdateItem()
        {
            if (updateAvailable != null)
            {
                updateItem.Text = "新しい版があります: v" + updateAvailable.Version + "（更新…）";
                updateItem.Visible = true;
            }
            else updateItem.Visible = false;
        }

        /// 最新リリースを確認する。manual のときは結果をダイアログで知らせる
        private void CheckUpdate(bool manual)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                UpdateInfo info;
                string err = QueryLatestRelease(out info);
                uiCtx.Post(delegate
                {
                    if (err == null) updateAvailable = info;
                    Log("更新確認: " + (err != null ? "失敗 " + err : info != null ? "新しい版 v" + info.Version : "最新です (v" + AppVersion + ")"));
                    RefreshUpdateItem();
                    if (!manual) return;
                    if (err != null) MessageBox.Show(err, "更新を確認できませんでした");
                    else if (info == null) MessageBox.Show("v" + AppVersion + " は最新です。", "最新の版です");
                    else InstallUpdate();
                }, null);
            });
        }

        private void InstallUpdate()
        {
            UpdateInfo info = updateAvailable;
            if (info == null || updating) return;
            DialogResult r = MessageBox.Show(
                "v" + AppVersion + " → v" + info.Version + "\r\nダウンロードして入れ替え、アプリを再起動します。\r\n\r\n[はい] 更新して再起動 / [いいえ] リリースのページを開く / [キャンセル] あとで",
                "v" + info.Version + " に更新しますか?", MessageBoxButtons.YesNoCancel);
            if (r == DialogResult.No) { try { Process.Start(info.PageUrl); } catch (Exception) { } return; }
            if (r != DialogResult.Yes) return;
            updating = true;
            Log("更新: v" + info.Version + " をダウンロードしています");
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = DownloadAndSwap(info);
                uiCtx.Post(delegate
                {
                    if (err != null)
                    {
                        updating = false;
                        Log("更新: " + err);
                        MessageBox.Show(err, "更新できませんでした");
                        return;
                    }
                    Log("更新: v" + info.Version + " へ入れ替えて再起動します");
                    if (Relaunch(IsElevated())) { icon.Visible = false; Environment.Exit(0); }
                    updating = false;
                    MessageBox.Show("入れ替えは終わりました。アプリを終了して、もう一度起動してください。", "更新");
                }, null);
            });
        }

        public TrayContext()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("ログを表示", null, delegate { ShowLogWindow(); });
            menu.Items.Add(BuildTag, null, null).Enabled = false;
            cursorItem = new ToolStripMenuItem("カーソル: 自分");
            cursorItem.Enabled = false;
            menu.Items.Add(cursorItem);
            menu.Opening += delegate
            {
                cursorItem.Text = (cursorAt == null || cursorAt == myId) ? "カーソル: 自分" : "カーソル: " + PeerName(cursorAt);
            };
            menu.Items.Add("自分の ID: " + myId, null, null).Enabled = false;
            ToolStripMenuItem soloItem = new ToolStripMenuItem("単独モード");
            soloItem.Checked = soloMode;
            soloItem.Click += delegate
            {
                soloMode = !soloMode;
                soloItem.Checked = soloMode;
                if (soloMode && holding && cameFrom != null)
                {
                    SendFast("leave " + cameFrom + " 0.5");
                    ReleaseHeldInput("単独モード");
                    holding = false; cameFrom = null;
                    Log("単独モード: カーソルを返しました");
                }
                Log(soloMode ? "単独モード: オン" : "単独モード: オフ");
                SaveConfig();
            };
            menu.Items.Add(soloItem);
            ToolStripMenuItem fakeParent = new ToolStripMenuItem("偽カーソル（マウスが無い PC 向け）");
            string[] fakeKeys = new string[] { "auto", "on", "off" };
            string[] fakeNames = new string[] { "自動（マウスが無いときだけ表示）", "常に表示", "表示しない" };
            ToolStripMenuItem[] fakeItems = new ToolStripMenuItem[3];
            for (int fi = 0; fi < 3; fi++)
            {
                string key = fakeKeys[fi];
                ToolStripMenuItem it = new ToolStripMenuItem(fakeNames[fi]);
                it.Checked = FakeCursorMode() == key;
                fakeItems[fi] = it;
                it.Click += delegate
                {
                    configKv["fakecursor"] = key == "auto" ? "" : key;
                    SaveConfig();
                    for (int k = 0; k < 3; k++) fakeItems[k].Checked = fakeKeys[k] == key;
                };
                fakeParent.DropDownItems.Add(it);
            }
            menu.Items.Add(fakeParent);
            ToolStripMenuItem adminItem = new ToolStripMenuItem("管理者権限で実行 (管理者のアプリにも入力できる)");
            adminItem.Checked = IsElevated();
            adminItem.Click += delegate
            {
                bool want = !IsElevated();
                configKv["admin"] = want ? "1" : "";
                SaveConfig();
                if (Relaunch(want)) { icon.Visible = false; Environment.Exit(0); }
                configKv["admin"] = IsElevated() ? "1" : "";
                SaveConfig();
            };
            menu.Items.Add(adminItem);
            menu.Items.Add(new ToolStripSeparator());
            updateItem = new ToolStripMenuItem("");
            updateItem.Visible = false;
            updateItem.Click += delegate { InstallUpdate(); };
            menu.Items.Add(updateItem);
            menu.Items.Add("更新を確認", null, delegate { CheckUpdate(true); });
            updateAutoItem = new ToolStripMenuItem("更新を自動で確認（1日1回）");
            string uc;
            updateAutoItem.Checked = !(configKv.TryGetValue("updatecheck", out uc) && uc == "0");
            updateAutoItem.Click += delegate
            {
                updateAutoItem.Checked = !updateAutoItem.Checked;
                configKv["updatecheck"] = updateAutoItem.Checked ? "" : "0";
                SaveConfig();
            };
            menu.Items.Add(updateAutoItem);
            // 登録済みなら、exe を移動していても今の場所へ登録し直す
            if (StartupEnabled()) SetStartup(true);
            ToolStripMenuItem startupItem = new ToolStripMenuItem("Windows 起動時に自動で起動");
            startupItem.Checked = StartupEnabled();
            startupItem.Click += delegate
            {
                bool want = !startupItem.Checked;
                if (!SetStartup(want))
                    MessageBox.Show("スタートアップの設定を変更できませんでした。", "ワンマンカーソル");
                startupItem.Checked = StartupEnabled();
            };
            menu.Items.Add(startupItem);
            menu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem pairParent = new ToolStripMenuItem("ペアリング（リモート再起動）");
            pairParent.DropDownItems.Add("ペアリングコードを入力…", null, delegate
            {
                string input = PromptPairCode();
                if (input == null) return;
                string code = PairNormalize(input);
                if (code == null)
                {
                    MessageBox.Show("10文字のコード(例: ABCDE-FGHJK)を入力してください。", "コードが正しくありません");
                    return;
                }
                PairAdd(code);
                Log("ペアリングしました");
                MessageBox.Show("この端末は、コードを発行した Mac から再起動できるようになりました。", "ペアリングしました");
            });
            ToolStripMenuItem secureItem = new ToolStripMenuItem("通信に署名する（全端末で同じコードのとき）");
            string sv;
            secureItem.Checked = configKv.TryGetValue("secure", out sv) && sv == "1";
            secureItem.Click += delegate
            {
                if (!secureItem.Checked)
                {
                    if (PairCodes().Count == 0)
                    {
                        MessageBox.Show("先に「ペアリングコードを入力…」で、Mac に表示されたコードを入れてください。", "コードがありません");
                        return;
                    }
                    if (MessageBox.Show("オンにすると、この端末は合図に署名を付け、署名の無い合図や、コードが違う合図は捨てます。\r\n全端末(Mac・Windows・Linux)で、同じコードを使い、同じようにオンにしてください。オンにしていない端末とは、つながらなくなります。",
                        "通信に署名しますか?", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
                }
                secureItem.Checked = !secureItem.Checked;
                configKv["secure"] = secureItem.Checked ? "1" : "";
                SaveConfig();
                LinkInvalidate();
                Log("通信の署名: " + (secureItem.Checked ? "オン" : "オフ"));
            };
            pairParent.DropDownItems.Add(secureItem);
            pairParent.DropDownItems.Add("ペアリングを解除", null, delegate
            {
                PairClear();
                Log("ペアリングを解除しました");
                MessageBox.Show("この端末は、リモート再起動を受け付けません。", "ペアリングを解除しました");
            });
            menu.Items.Add(pairParent);
            restartAction = delegate { RestartSelf(); };
            menu.Items.Add("再起動", null, delegate { RestartSelf(); });
            menu.Items.Add("終了", null, delegate { Exit(); });
            InstallSwitchHooks();
            uiCtx = System.Threading.SynchronizationContext.Current;
            icon = new NotifyIcon();
            icon.Text = "ワンマンカーソル " + BuildTag + " (ID: " + myId + ")";
            icon.Icon = MakeWaIcon();
            icon.ContextMenuStrip = menu;
            icon.Visible = true;
            icon.DoubleClick += delegate { ShowLogWindow(); };
            // セキュリティ確認画面の出入りを見張る
            System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer();
            watch.Interval = 250;
            watch.Tick += delegate { try { WatchDesktop(); } catch (Exception) { } };
            watch.Start();
            // 偽カーソルの位置合わせ(約60回/秒)
            System.Windows.Forms.Timer fakeTimer = new System.Windows.Forms.Timer();
            fakeTimer.Interval = 16;
            fakeTimer.Tick += delegate { try { UpdateFakeCursor(); } catch (Exception) { } };
            fakeTimer.Start();
            // 押されたままの入力の掃除(起点から入力が途絶えたとき)
            System.Windows.Forms.Timer heldTimer = new System.Windows.Forms.Timer();
            heldTimer.Interval = 2000;
            heldTimer.Tick += delegate { try { CheckHeldTimeout(); } catch (Exception) { } };
            heldTimer.Start();
            // 更新の確認: 起動の少しあとに1回、その後は1日1回
            System.Windows.Forms.Timer updTimer = new System.Windows.Forms.Timer();
            updTimer.Interval = 15000;
            updTimer.Tick += delegate
            {
                updTimer.Interval = 24 * 3600 * 1000;
                if (updateAutoItem.Checked) CheckUpdate(false);
            };
            updTimer.Start();
        }

        private void Exit()
        {
            icon.Visible = false;
            Environment.Exit(0);
        }
    }

    [STAThread]
    private static void Main()
    {
        // 二重起動の防止(複数動くと合図が重なって競合するため)
        bool createdNew;
        singleMutex = new Mutex(true, "OneManCursor.WindowsPeer", out createdNew);
        if (!createdNew)
        {
            MessageBox.Show("すでに起動しています。二重には起動しません。", "ワンマンカーソル");
            return;
        }
        LoadConfig();
        CleanOldExe();
        string adm;
        if (configKv.TryGetValue("admin", out adm) && adm == "1" && !IsElevated() && Relaunch(true)) return;
        sender = new UdpClient();
        sender.EnableBroadcast = true;

        Log("ワンマンカーソル OneManCursor (Windows)");
        Log("  名前: " + myName + " / 自分のID: " + myId);
        Log("  画面: " + ScrW + "x" + ScrH + " (原点 " + ScrX + "," + ScrY + ")");
        foreach (PeerLinkC l in links)
            Log("  隣 (" + l.Dir + "): " + l.Spec);
        Log("  UDP " + Port + " で合図を待っています (終了はトレイのアイコンから)");
        Log("  ※ レイアウトは Mac 側の「レイアウトを編集」で自動設定されます");

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Thread helloThread = new Thread(() =>
        {
            while (true) { SendHello(); Thread.Sleep(5000); }
        });
        helloThread.IsBackground = true;
        helloThread.Start();

        Thread netThread = new Thread(ReceiveLoop);
        netThread.IsBackground = true;
        netThread.Start();

        Application.Run(new TrayContext());
    }

    private static void ReceiveLoop()
    {
        UdpClient udp = new UdpClient(Port);
        IPEndPoint fromEp = new IPEndPoint(IPAddress.Any, 0);
        while (true)
        {
            byte[] data = udp.Receive(ref fromEp);
            string s = Encoding.UTF8.GetString(data);
            if (!s.StartsWith(Magic)) continue;
            s = LinkOpen(s);
            if (s == null) { LinkNoteRejected(fromEp.Address.ToString()); continue; }
            // 形式: FSWIPE1 <送信元ID> <連番> <種類> [引数...]
            string[] parts = s.Substring(Magic.Length).Split(' ');
            if (parts.Length < 3) continue;
            string from = parts[0];
            if (from == myId) continue;
            peerIps[from] = fromEp.Address;
            lock (peerSeenTick) { peerSeenTick[from] = Environment.TickCount; }
            string kind = parts[2];
            string[] rest = new string[parts.Length - 3];
            Array.Copy(parts, 3, rest, 0, rest.Length);

            if (kind == "hello")
            {
                string name = string.Join(" ", rest);
                // 末尾の解像度トークン(例 1920x1080)は名前ではないので落とす
                if (rest.Length > 0)
                {
                    string lastTok = rest[rest.Length - 1];
                    int xi = lastTok.IndexOf('x');
                    int hw, hh;
                    if (xi > 0 && int.TryParse(lastTok.Substring(0, xi), out hw) && int.TryParse(lastTok.Substring(xi + 1), out hh))
                        name = string.Join(" ", rest, 0, rest.Length - 1);
                }
                if (!peers.ContainsKey(from)) Log("相方を発見: " + name + " (ID: " + from + ")");
                peers[from] = name.Length > 0 ? name : "Mac";
                continue;
            }
            if (kind == "reset")
            {
                bool wasInSession = holding || forwardTo != null;
                ReleaseHeldInput("リセット");
                holding = false; cameFrom = null; forwardTo = null;
                HideGlow();
                if (wasInSession)
                {
                    // セッション中だったマシンは、遠くからのリセットでカーソルも真ん中へ戻す
                    vx = ScrX + ScrW / 2; vy = ScrY + ScrH / 2; Warp();
                }
                Log("カーソル共有: リセットされました");
                continue;
            }
            if (kind == "back" || kind == "forward" || kind == "parent" || kind == "open")
            {
                Log("受信 " + kind + " → スワイプ振り分け (要素数 " + parts.Length + ")");
                long seq;
                if (parts.Length == 3 && long.TryParse(parts[1], out seq)) ReceiveSwipe(kind, seq);
                continue;
            }
            // 出来事系は送り手が同じ連番で3回送ってくる(落下対策)。Mac 側は重複を捨てているが
            // Windows 側は捨てていなかったため、キーやクリックが3回ずつ実行されてチャタリングしていた
            long cseq;
            if (long.TryParse(parts[1], out cseq))
            {
                string dupKey = from + "|" + cseq;
                DateTime seenAt;
                if (seenCursor.TryGetValue(dupKey, out seenAt) && (DateTime.UtcNow - seenAt).TotalSeconds < 2) continue;
                seenCursor[dupKey] = DateTime.UtcNow;
                if (seenCursor.Count > 512)
                {
                    List<string> old = new List<string>();
                    foreach (KeyValuePair<string, DateTime> p in seenCursor)
                        if ((DateTime.UtcNow - p.Value).TotalSeconds >= 10) old.Add(p.Key);
                    foreach (string k in old) seenCursor.Remove(k);
                }
            }
            if (kind != "mv" && kind != "dn" && kind != "up" && kind != "sc" && kind != "kd" && kind != "ku" && kind != "fl") Log("受信 " + kind + " from=" + from + " → 共有処理");
            ReceiveCursor(kind, rest, from);
        }
    }
}
