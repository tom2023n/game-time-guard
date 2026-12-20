// =====================================================================
//  GameGuard 游戏时间守护 —— Windows 10/11 儿童游戏时长限制小工具
//  编译：运行 build.bat（使用 Windows 自带的 .NET Framework 4.x 编译器，无需安装任何东西）
//  语法刻意保持在 C# 5 以内，以兼容系统自带的 csc.exe
// =====================================================================
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Media;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Reflection;
using Microsoft.Win32;

[assembly: AssemblyTitle("游戏时间守护 GameGuard")]
[assembly: AssemblyProduct("游戏时间守护 GameGuard")]
[assembly: AssemblyDescription("限制孩子在电脑上玩游戏的时间")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]

namespace GameGuard
{
    // ------------------------------------------------------------------
    //  Win32 API
    // ------------------------------------------------------------------
    static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr memory);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        public static extern bool WTSLogoffSession(IntPtr server, int sessionId, bool wait);

        /// <summary>某个会话里登录的 Windows 用户名（没有人登录返回 null）</summary>
        public static string SessionUser(int sessionId)
        {
            IntPtr buf;
            int bytes;
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, 5 /*WTSUserName*/, out buf, out bytes)) return null;
            try
            {
                string s = Marshal.PtrToStringUni(buf);
                return string.IsNullOrEmpty(s) ? null : s;
            }
            finally { WTSFreeMemory(buf); }
        }

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        public static string GetProcessPath(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref size)) return sb.ToString(0, size);
                return null;
            }
            finally { CloseHandle(h); }
        }
    }

    // ------------------------------------------------------------------
    //  路径
    // ------------------------------------------------------------------
    static class Paths
    {
        public static string DataDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GameGuard"); }
        }
        public static string ConfigFile { get { return Path.Combine(DataDir, "config.ini"); } }
        public static string UsageDir { get { return Path.Combine(DataDir, "usage"); } }

        public static string SafeName(string user)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in user.ToLowerInvariant())
                sb.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            return sb.ToString();
        }
        public static string UsageFile(string user) { return Path.Combine(UsageDir, SafeName(user) + ".dat"); }
        public static string LogFile(string user) { return Path.Combine(UsageDir, SafeName(user) + ".log"); }
    }

    // ------------------------------------------------------------------
    //  防篡改签名（配置文件和用时记录都带签名，孩子手动改文件会被识别）
    // ------------------------------------------------------------------
    static class Crypto
    {
        // ★ 建议编译前把这串文字改成你自己随便打的一串字符，让签名独一无二
        const string Secret = "GameGuard-change-me-7f3a91c2-d84e";

        static byte[] Key()
        {
            using (SHA256 sha = SHA256.Create())
                return sha.ComputeHash(Encoding.UTF8.GetBytes(Secret + "|" + Environment.MachineName.ToUpperInvariant()));
        }

        public static string Sign(string data)
        {
            using (HMACSHA256 h = new HMACSHA256(Key()))
                return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(data)));
        }

        public static bool Verify(string data, string sig)
        {
            return !string.IsNullOrEmpty(sig) && Sign(data) == sig;
        }
    }

    // 家长输入密码退出后，记录“暂停到明天 0 点”（存在 usage 目录里，带签名）
    static class Pause
    {
        static string FileOf(string user) { return Path.Combine(Paths.UsageDir, Paths.SafeName(user) + ".pause"); }

        public static DateTime Until(string user)
        {
            try
            {
                string f = FileOf(user);
                if (!File.Exists(f)) return DateTime.MinValue;
                string[] p = File.ReadAllText(f).Trim().Split('|');
                if (p.Length != 3) return DateTime.MinValue;
                string body = p[0] + "|" + p[1];
                if (!Crypto.Verify(body, p[2]) || !string.Equals(p[0], user, StringComparison.OrdinalIgnoreCase))
                    return DateTime.MinValue;
                long ticks;
                return long.TryParse(p[1], out ticks) ? new DateTime(ticks) : DateTime.MinValue;
            }
            catch { return DateTime.MinValue; }
        }

        public static void Set(string user, DateTime until)
        {
            try
            {
                Directory.CreateDirectory(Paths.UsageDir);
                string body = user.ToLowerInvariant() + "|" + until.Ticks;
                File.WriteAllText(FileOf(user), body + "|" + Crypto.Sign(body));
            }
            catch { }
        }
    }

    // 监控程序每 5 秒写一次自己的状态，系统级“执行者”据此关闭游戏
    static class GuardState
    {
        static string FileOf(string user) { return Path.Combine(Paths.UsageDir, Paths.SafeName(user) + ".state"); }

        public static void Write(string user, int session, string mode)
        {
            try
            {
                string body = user.ToLowerInvariant() + "|" + session + "|" + mode + "|" + DateTime.UtcNow.Ticks;
                File.WriteAllText(FileOf(user), body + "|" + Crypto.Sign(body));
            }
            catch { }
        }

        /// <summary>读取监控程序的最新状态；30 秒内没更新（监控被关掉了）返回 null</summary>
        public static string ReadFreshMode(string user, int session)
        {
            try
            {
                string f = FileOf(user);
                if (!File.Exists(f)) return null;
                string[] p = File.ReadAllText(f).Trim().Split('|');
                if (p.Length != 5) return null;
                string body = p[0] + "|" + p[1] + "|" + p[2] + "|" + p[3];
                if (!Crypto.Verify(body, p[4])) return null;
                if (!string.Equals(p[0], user, StringComparison.OrdinalIgnoreCase) || p[1] != session.ToString()) return null;
                long ticks;
                if (!long.TryParse(p[3], out ticks)) return null;
                double age = (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalSeconds;
                return (age >= -5 && age <= 30) ? p[2] : null;
            }
            catch { return null; }
        }
    }

    // 监控程序和执行者共用的规则计算
    static class Rules
    {
        public const int None = 0, Game = 1, Launcher = 2;

        public static int Classify(Config cfg, Process p)
        {
            string exe = (p.ProcessName + ".exe").ToLowerInvariant();
            bool isLauncher = cfg.Launchers.Contains(exe);
            if (isLauncher) return cfg.CountLaunchers ? Game : Launcher;
            if (cfg.Games.Contains(exe)) return Game;
            if (cfg.PathKeywords.Count > 0)
            {
                string path = Native.GetProcessPath(p.Id);
                if (path != null)
                {
                    path = path.ToLowerInvariant();
                    if (cfg.PathKeywords.Any(k => path.Contains(k)) && !cfg.ExcludePaths.Any(k => path.Contains(k)))
                        return Game;
                }
            }
            return None;
        }

        public static void Window(Config cfg, DateTime now, out bool inWindow, out double untilEnd)
        {
            inWindow = true;
            untilEnd = double.MaxValue;
            if (!cfg.WindowEnabled) return;
            TimeSpan t = now.TimeOfDay, s = cfg.WindowStart, e = cfg.WindowEnd;
            if (s < e)
            {
                inWindow = t >= s && t < e;
                untilEnd = (e - t).TotalSeconds;
            }
            else if (s > e) // 跨午夜，例如 20:00 - 01:00
            {
                inWindow = t >= s || t < e;
                untilEnd = t >= s ? (TimeSpan.FromDays(1) - t + e).TotalSeconds : (e - t).TotalSeconds;
            }
        }

        /// <summary>今天还能玩多少秒（同时考虑额度和允许时段）</summary>
        public static double SecondsLeft(Config cfg, string user, DateTime now, double usedSeconds)
        {
            double quota = Math.Max(0, cfg.DailyMinutes[(int)now.DayOfWeek]) * 60.0
                         + cfg.BonusMinutes(user, now.Date) * 60.0 - usedSeconds;
            bool inWin;
            double untilEnd;
            Window(cfg, now, out inWin, out untilEnd);
            if (!inWin) return 0;
            return Math.Min(quota, untilEnd);
        }
    }

    static class Log
    {
        public static void Write(string user, string msg)
        {
            try
            {
                Directory.CreateDirectory(Paths.UsageDir);
                File.AppendAllText(Paths.LogFile(user),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + "\r\n", Encoding.UTF8);
            }
            catch { }
        }
    }

    static class Fmt
    {
        public static readonly string[] DayNames = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

        public static string Span(double seconds)
        {
            if (seconds <= 0) return "0分钟";
            int total = (int)Math.Ceiling(seconds / 60.0);
            int h = total / 60, m = total % 60;
            if (h > 0 && m > 0) return h + "小时" + m + "分钟";
            if (h > 0) return h + "小时";
            return m + "分钟";
        }

        public static string Time(TimeSpan t)
        {
            return string.Format("{0:00}:{1:00}", t.Hours, t.Minutes);
        }
    }

    // 手动按屏幕 DPI 缩放（不用 WinForms 自动缩放，避免控件错位）
    static class Dpi
    {
        static float f = 0;
        public static float F
        {
            get
            {
                if (f == 0)
                {
                    try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) f = g.DpiX / 96f; }
                    catch { f = 1f; }
                    if (f < 1f) f = 1f;
                }
                return f;
            }
        }
        public static int S(int v) { return (int)Math.Round(v * F); }
        public static Point P(int x, int y) { return new Point(S(x), S(y)); }
        public static Size Z(int w, int h) { return new Size(S(w), S(h)); }
    }

    // ------------------------------------------------------------------
    //  配置
    // ------------------------------------------------------------------
    class Config
    {
        public int[] DailyMinutes = new int[7];          // 下标 = DayOfWeek（0 = 周日）
        public bool WindowEnabled;
        public TimeSpan WindowStart, WindowEnd;
        public List<int> WarnMinutes = new List<int>();
        public int GraceSeconds;
        public bool KillLaunchers, CountLaunchers, LogoffFallback;
        public List<string> Games = new List<string>();
        public List<string> PathKeywords = new List<string>();
        public List<string> ExcludePaths = new List<string>();
        public List<string> Launchers = new List<string>();
        public List<string> ExemptUsers = new List<string>();
        public Dictionary<string, string> Bonus = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public bool Tampered;
        public string PasswordHash = "";

        public bool HasPassword { get { return !string.IsNullOrEmpty(PasswordHash); } }

        public void SetPassword(string pw)
        {
            byte[] salt = new byte[16];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(salt);
            using (Rfc2898DeriveBytes kdf = new Rfc2898DeriveBytes(pw, salt, 20000))
                PasswordHash = Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(kdf.GetBytes(32));
        }

        public bool CheckPassword(string pw)
        {
            if (!HasPassword) return true;
            try
            {
                string[] p = PasswordHash.Split(':');
                byte[] salt = Convert.FromBase64String(p[0]);
                using (Rfc2898DeriveBytes kdf = new Rfc2898DeriveBytes(pw, salt, 20000))
                    return Convert.ToBase64String(kdf.GetBytes(32)) == p[1];
            }
            catch { return false; }
        }

        public static Config Defaults()
        {
            Config c = new Config();
            c.DailyMinutes = new int[] { 180, 120, 120, 120, 120, 120, 180 }; // 周日..周六
            c.WindowEnabled = false;
            c.WindowStart = new TimeSpan(8, 0, 0);
            c.WindowEnd = new TimeSpan(21, 30, 0);
            c.WarnMinutes = new List<int> { 15, 5, 1 };
            c.GraceSeconds = 60;
            c.KillLaunchers = true;
            c.CountLaunchers = false;
            c.LogoffFallback = true;
            c.Games = SplitList(
                "cs2.exe;dota2.exe;League of Legends.exe;VALORANT-Win64-Shipping.exe;TslGame.exe;NarakaBladepoint.exe;" +
                "YuanShen.exe;GenshinImpact.exe;StarRail.exe;ZenlessZoneZero.exe;Minecraft.Windows.exe;" +
                "RobloxPlayerBeta.exe;FortniteClient-Win64-Shipping.exe;crossfire.exe;DNF.exe;Overwatch.exe;" +
                "Wow.exe;Hearthstone.exe;GTA5.exe;eldenring.exe;Terraria.exe;deltaforce.exe;DeltaForceClient-Win64-Shipping.exe");
            c.PathKeywords = SplitList(@"\steamapps\common\;\WeGameApps\;\Epic Games\;\Riot Games\;\XboxGames\;\Delta Force\;\三角洲行动\");
            c.ExcludePaths = SplitList(@"\Epic Games\Launcher\;\Riot Games\Riot Client\;\steamapps\common\Steamworks Shared\");
            c.Launchers = SplitList(
                "steam.exe;steamwebhelper.exe;wegame.exe;tgp_daemon.exe;EpicGamesLauncher.exe;EpicWebHelper.exe;" +
                "RiotClientServices.exe;Battle.net.exe;EADesktop.exe;upc.exe;UbisoftConnect.exe;GalaxyClient.exe;HYP.exe;MinecraftLauncher.exe;xunyou.exe");
            return c;
        }

        public static List<string> SplitList(string s)
        {
            List<string> r = new List<string>();
            foreach (string part in s.Split(new char[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = part.Trim().ToLowerInvariant();
                if (t.Length > 0 && !r.Contains(t)) r.Add(t);
            }
            return r;
        }

        static TimeSpan ParseTime(string s, TimeSpan fallback)
        {
            string[] p = s.Split(':');
            int h, m;
            if (p.Length == 2 && int.TryParse(p[0], out h) && int.TryParse(p[1], out m) && h >= 0 && h < 24 && m >= 0 && m < 60)
                return new TimeSpan(h, m, 0);
            return fallback;
        }

        static int ParseInt(string s, int fallback)
        {
            int v;
            return int.TryParse(s, out v) ? v : fallback;
        }

        public bool IsExempt(string user)
        {
            return ExemptUsers.Contains(user.ToLowerInvariant());
        }

        public int BonusMinutes(string user, DateTime day)
        {
            string v;
            if (!Bonus.TryGetValue(user, out v)) return 0;
            string[] p = v.Split('|');
            if (p.Length != 2 || p[0] != day.ToString("yyyy-MM-dd")) return 0;
            return ParseInt(p[1], 0);
        }

        public void SetBonus(string user, DateTime day, int minutes)
        {
            if (minutes == 0) Bonus.Remove(user);
            else Bonus[user] = day.ToString("yyyy-MM-dd") + "|" + minutes;
        }

        public static DateTime ConfigStamp()
        {
            try { return File.Exists(Paths.ConfigFile) ? File.GetLastWriteTimeUtc(Paths.ConfigFile) : DateTime.MinValue; }
            catch { return DateTime.MinValue; }
        }

        public static Config Load()
        {
            Config c = Defaults();
            if (!File.Exists(Paths.ConfigFile)) return c;
            string text;
            try { text = File.ReadAllText(Paths.ConfigFile, Encoding.UTF8); }
            catch { return c; }

            int idx = text.LastIndexOf("\nsig=", StringComparison.Ordinal);
            if (idx < 0) { c.Tampered = true; return c; }
            string body = text.Substring(0, idx + 1);
            string sig = text.Substring(idx + 5).Trim();
            if (!Crypto.Verify(body, sig)) { c.Tampered = true; return c; }

            foreach (string raw in body.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                c.Apply(line.Substring(0, eq).Trim(), line.Substring(eq + 1).Trim());
            }
            return c;
        }

        void Apply(string key, string val)
        {
            switch (key)
            {
                case "window.enabled": WindowEnabled = val == "1"; break;
                case "window.start": WindowStart = ParseTime(val, WindowStart); break;
                case "window.end": WindowEnd = ParseTime(val, WindowEnd); break;
                case "warn":
                    WarnMinutes = new List<int>();
                    foreach (string p in val.Split(new char[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        int w;
                        if (int.TryParse(p.Trim(), out w) && w > 0 && !WarnMinutes.Contains(w)) WarnMinutes.Add(w);
                    }
                    break;
                case "grace": GraceSeconds = Math.Max(0, ParseInt(val, GraceSeconds)); break;
                case "killLaunchers": KillLaunchers = val == "1"; break;
                case "countLaunchers": CountLaunchers = val == "1"; break;
                case "logoffFallback": LogoffFallback = val == "1"; break;
                case "games": Games = SplitList(val); break;
                case "paths": PathKeywords = SplitList(val); break;
                case "excludePaths": ExcludePaths = SplitList(val); break;
                case "launchers": Launchers = SplitList(val); break;
                case "exempt": ExemptUsers = SplitList(val); break;
                case "password": PasswordHash = val; break;
                default:
                    if (key.StartsWith("limit."))
                    {
                        int d;
                        if (int.TryParse(key.Substring(6), out d) && d >= 0 && d < 7)
                            DailyMinutes[d] = Math.Max(0, ParseInt(val, DailyMinutes[d]));
                    }
                    else if (key.StartsWith("bonus."))
                    {
                        Bonus[key.Substring(6)] = val;
                    }
                    break;
            }
        }

        public void Save()
        {
            // 清理过期的加时记录
            string today = DateTime.Today.ToString("yyyy-MM-dd");
            foreach (string k in Bonus.Keys.ToList())
                if (!Bonus[k].StartsWith(today + "|")) Bonus.Remove(k);

            StringBuilder sb = new StringBuilder();
            sb.Append("# GameGuard 配置文件。请通过程序的【家长设置】修改，手动修改会导致校验失败并恢复默认规则。\n");
            for (int d = 0; d < 7; d++) sb.Append("limit.").Append(d).Append('=').Append(DailyMinutes[d]).Append('\n');
            sb.Append("window.enabled=").Append(WindowEnabled ? "1" : "0").Append('\n');
            sb.Append("window.start=").Append(Fmt.Time(WindowStart)).Append('\n');
            sb.Append("window.end=").Append(Fmt.Time(WindowEnd)).Append('\n');
            sb.Append("warn=").Append(string.Join(",", WarnMinutes.Select(x => x.ToString()).ToArray())).Append('\n');
            sb.Append("grace=").Append(GraceSeconds).Append('\n');
            sb.Append("killLaunchers=").Append(KillLaunchers ? "1" : "0").Append('\n');
            sb.Append("countLaunchers=").Append(CountLaunchers ? "1" : "0").Append('\n');
            sb.Append("logoffFallback=").Append(LogoffFallback ? "1" : "0").Append('\n');
            sb.Append("games=").Append(string.Join(";", Games.ToArray())).Append('\n');
            sb.Append("paths=").Append(string.Join(";", PathKeywords.ToArray())).Append('\n');
            sb.Append("excludePaths=").Append(string.Join(";", ExcludePaths.ToArray())).Append('\n');
            sb.Append("launchers=").Append(string.Join(";", Launchers.ToArray())).Append('\n');
            sb.Append("exempt=").Append(string.Join(";", ExemptUsers.ToArray())).Append('\n');
            sb.Append("password=").Append(PasswordHash).Append('\n');
            foreach (KeyValuePair<string, string> kv in Bonus)
                sb.Append("bonus.").Append(kv.Key).Append('=').Append(kv.Value).Append('\n');

            string body = sb.ToString();
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(Paths.ConfigFile, body + "sig=" + Crypto.Sign(body) + "\n", new UTF8Encoding(false));
        }
    }

    // ------------------------------------------------------------------
    //  今日用时记录（文件 + 注册表双份，带签名）
    // ------------------------------------------------------------------
    class UsageStore
    {
        readonly string user;
        public DateTime Day;
        public double Seconds;

        public UsageStore(string user) { this.user = user; }

        string Encode()
        {
            string body = user.ToLowerInvariant() + "|" + Day.ToString("yyyy-MM-dd") + "|" + (long)Seconds;
            return body + "|" + Crypto.Sign(body);
        }

        // 返回值：-1 = 不是今天的/不存在；-2 = 被篡改；>=0 = 今天已用秒数
        static long Decode(string s, string user, DateTime day)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            string[] p = s.Trim().Split('|');
            if (p.Length != 4) return -2;
            string body = p[0] + "|" + p[1] + "|" + p[2];
            if (!Crypto.Verify(body, p[3])) return -2;
            if (!string.Equals(p[0], user, StringComparison.OrdinalIgnoreCase)) return -2;
            if (p[1] != day.ToString("yyyy-MM-dd")) return -1;
            long v;
            return long.TryParse(p[2], out v) && v >= 0 ? v : -2;
        }

        public static string ReadFile(string user)
        {
            try { string f = Paths.UsageFile(user); return File.Exists(f) ? File.ReadAllText(f) : null; }
            catch { return null; }
        }

        static string ReadRegistry()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\GameGuard"))
                    return k == null ? null : k.GetValue("usage") as string;
            }
            catch { return null; }
        }

        /// <summary>读取今天的已用时间。若发现被篡改，按“今天额度已用完”处理。</summary>
        public bool Load(DateTime today, double limitSeconds)
        {
            Day = today.Date;
            long best = 0;
            bool tampered = false;
            foreach (string s in new string[] { ReadFile(user), ReadRegistry() })
            {
                long v = Decode(s, user, Day);
                if (v == -2) tampered = true;
                else if (v > best) best = v;
            }
            Seconds = tampered ? Math.Max(best, limitSeconds) : best;
            return tampered;
        }

        /// <summary>家长设置窗口用：只读文件里的记录</summary>
        public static double PeekFile(string user, DateTime today)
        {
            long v = Decode(ReadFile(user), user, today.Date);
            return v < 0 ? 0 : v;
        }

        public void Save()
        {
            string s = Encode();
            try
            {
                Directory.CreateDirectory(Paths.UsageDir);
                File.WriteAllText(Paths.UsageFile(user), s);
            }
            catch { }
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\GameGuard"))
                    k.SetValue("usage", s);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    //  提醒弹窗（置顶，不抢焦点；可带倒计时）
    // ------------------------------------------------------------------
    class AlertForm : Form
    {
        readonly bool activate;
        readonly Label lblMsg;
        readonly System.Windows.Forms.Timer timer;
        readonly DateTime? countdownTo;
        readonly string countdownTemplate;
        readonly DateTime? autoCloseAt;
        readonly Color accent;

        public AlertForm(string title, string message, Color accent, bool activate,
                         int autoCloseSeconds, DateTime? countdownTo, string countdownTemplate)
        {
            this.activate = activate;
            this.accent = accent;
            this.countdownTo = countdownTo;
            this.countdownTemplate = countdownTemplate;
            if (autoCloseSeconds > 0) autoCloseAt = DateTime.Now.AddSeconds(autoCloseSeconds);

            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 10F);
            ClientSize = Dpi.Z(420, 180);

            Panel bar = new Panel();
            bar.BackColor = accent;
            bar.Location = Dpi.P(0, 0);
            bar.Size = Dpi.Z(10, 180);
            Controls.Add(bar);

            Label lblTitle = new Label();
            lblTitle.Text = title;
            lblTitle.Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold);
            lblTitle.ForeColor = accent;
            lblTitle.Location = Dpi.P(28, 16);
            lblTitle.Size = Dpi.Z(380, 34);
            Controls.Add(lblTitle);

            lblMsg = new Label();
            lblMsg.Text = message;
            lblMsg.Location = Dpi.P(28, 56);
            lblMsg.Size = Dpi.Z(380, 72);
            Controls.Add(lblMsg);

            Button ok = new Button();
            ok.Text = "知道了";
            ok.Location = Dpi.P(308, 134);
            ok.Size = Dpi.Z(96, 34);
            ok.Click += delegate { Close(); };
            Controls.Add(ok);
            ResumeLayout(false);

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 500;
            timer.Tick += OnTimer;
            timer.Start();
            OnTimer(null, null);
        }

        void OnTimer(object sender, EventArgs e)
        {
            if (countdownTo.HasValue && countdownTemplate != null)
            {
                int left = (int)Math.Max(0, Math.Ceiling((countdownTo.Value - DateTime.Now).TotalSeconds));
                lblMsg.Text = string.Format(countdownTemplate, left);
            }
            if (autoCloseAt.HasValue && DateTime.Now >= autoCloseAt.Value) Close();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            if (activate)
                Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 3);
            else
                Location = new Point(wa.Right - Width - 16, wa.Bottom - Height - 16);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (activate) { Activate(); BringToFront(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen p = new Pen(accent, 2))
                e.Graphics.DrawRectangle(p, 1, 1, ClientSize.Width - 2, ClientSize.Height - 2);
        }

        protected override bool ShowWithoutActivation { get { return !activate; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000008 /*WS_EX_TOPMOST*/ | 0x00000080 /*WS_EX_TOOLWINDOW*/;
                return cp;
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            timer.Dispose();
            base.OnFormClosed(e);
        }
    }

    // ------------------------------------------------------------------
    //  后台监控（托盘程序，在孩子的账户里运行）
    // ------------------------------------------------------------------
    class Monitor : ApplicationContext
    {
        static readonly Color Green = Color.FromArgb(46, 160, 67);
        static readonly Color Orange = Color.FromArgb(230, 140, 20);
        static readonly Color Red = Color.FromArgb(210, 50, 50);

        readonly string user = Environment.UserName;
        readonly int sessionId;
        readonly int myPid;

        Config cfg;
        DateTime cfgStamp;
        readonly UsageStore usage;
        readonly NotifyIcon tray;
        readonly ToolStripMenuItem statusItem;
        readonly System.Windows.Forms.Timer timer;
        readonly Icon iconGreen, iconOrange, iconRed;

        DateTime lastTick, lastSave, lastBlockedNotice = DateTime.MinValue;
        readonly HashSet<int> warned = new HashSet<int>();
        DateTime? graceDeadline;
        bool prevGamingUnblocked;
        bool firstTick = true;
        AlertForm graceForm, warnForm, blockForm;
        List<string> currentGames = new List<string>();
        double lastLeft;
        string lastBlockReason = "";

        public Monitor()
        {
            using (Process me = Process.GetCurrentProcess()) { sessionId = me.SessionId; myPid = me.Id; }

            cfg = Config.Load();
            cfgStamp = Config.ConfigStamp();
            usage = new UsageStore(user);
            if (usage.Load(DateTime.Today, LimitSeconds(DateTime.Today)))
                Log.Write(user, "检测到用时记录被修改，今天的基础额度按已用完处理");

            iconGreen = MakeIcon(Green);
            iconOrange = MakeIcon(Orange);
            iconRed = MakeIcon(Red);

            ContextMenuStrip menu = new ContextMenuStrip();
            statusItem = new ToolStripMenuItem("正在计算…");
            statusItem.Enabled = false;
            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("查看今日详情", null, delegate { ShowDetails(); });
            menu.Items.Add("家长设置 / 临时加时（需要家长密码）", null, delegate { OpenSettings(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出（需要家长密码）", null, delegate { ExitWithPassword(); });

            tray = new NotifyIcon();
            tray.Icon = iconGreen;
            tray.Text = "游戏时间守护";
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowDetails(); };
            tray.Visible = true;

            if (cfg.Tampered)
            {
                Log.Write(user, "配置文件校验失败，已使用默认规则");
                ShowAlert(ref warnForm, "配置异常", "配置文件被改动过，已自动使用默认规则。\n请家长重新打开【家长设置】保存一次。", Red, false, 30);
            }

            lastTick = lastSave = DateTime.Now;
            timer = new System.Windows.Forms.Timer();
            timer.Interval = 1000; // 第一次快速检查，之后每 5 秒
            timer.Tick += OnTick;
            timer.Start();
        }

        double LimitSeconds(DateTime day) { return Math.Max(0, cfg.DailyMinutes[(int)day.DayOfWeek]) * 60.0; }
        double BonusSeconds(DateTime day) { return cfg.BonusMinutes(user, day) * 60.0; }

        void WindowState(DateTime now, out bool inWindow, out double untilEnd)
        {
            TimeSpan t = now.TimeOfDay, s = cfg.WindowStart, e = cfg.WindowEnd;
            if (s < e)
            {
                inWindow = t >= s && t < e;
                untilEnd = (e - t).TotalSeconds;
            }
            else if (s > e) // 跨午夜，例如 20:00 - 01:00
            {
                inWindow = t >= s || t < e;
                untilEnd = t >= s ? (TimeSpan.FromDays(1) - t + e).TotalSeconds : (e - t).TotalSeconds;
            }
            else { inWindow = true; untilEnd = double.MaxValue; }
        }

        void OnTick(object sender, EventArgs e)
        {
            timer.Interval = 5000;
            DateTime now = DateTime.Now;

            // 1. 配置有变化就重新读取
            DateTime st = Config.ConfigStamp();
            if (st != cfgStamp) { cfgStamp = st; cfg = Config.Load(); }
            if (cfg.IsExempt(user)) { ExitThread(); return; }

            // 2. 跨天重置
            if (now.Date != usage.Day)
            {
                usage.Day = now.Date;
                usage.Seconds = 0;
                warned.Clear();
                graceDeadline = null;
            }

            // 3. 扫描进程
            List<Process> games, launchers;
            Scan(out games, out launchers);
            try
            {
                bool gaming = games.Count > 0;
                currentGames = games.Select(p => SafeName(p)).Distinct().ToList();

                double delta = (now - lastTick).TotalSeconds;
                lastTick = now;
                if (delta < 0 || delta > 120) delta = 0; // 睡眠/休眠后的间隔不计
                if (gaming) usage.Seconds += delta;

                // 4. 计算剩余时间
                DateTime today = now.Date;
                double quotaLeft = LimitSeconds(today) + BonusSeconds(today) - usage.Seconds;
                bool inWin;
                double untilWinEnd;
                Rules.Window(cfg, now, out inWin, out untilWinEnd);
                double left = cfg.WindowEnabled ? (inWin ? Math.Min(quotaLeft, untilWinEnd) : 0) : quotaLeft;
                bool windowLimited = cfg.WindowEnabled && (!inWin || untilWinEnd < quotaLeft);
                bool blocked = left <= 0;
                lastLeft = left;
                lastBlockReason = !inWin
                    ? string.Format("现在不是允许玩游戏的时间。\n允许时段：{0} - {1}", Fmt.Time(cfg.WindowStart), Fmt.Time(cfg.WindowEnd))
                    : (windowLimited ? string.Format("已经到了今天允许玩游戏的结束时间（{0}）。", Fmt.Time(cfg.WindowEnd))
                                     : "今天的游戏时间已经用完啦，明天再玩吧！");

                // 家长加时后，重新允许提醒
                warned.RemoveWhere(w => left > w * 60 + 30);

                if (!blocked)
                {
                    graceDeadline = null;
                    CloseForm(ref graceForm);
                    CloseForm(ref blockForm);
                    if (gaming)
                    {
                        List<int> due = cfg.WarnMinutes.Where(w => left <= w * 60 && !warned.Contains(w)).ToList();
                        if (due.Count > 0)
                        {
                            int wm = due.Min();
                            foreach (int w2 in cfg.WarnMinutes) if (w2 >= wm) warned.Add(w2);
                            string msg = windowLimited
                                ? string.Format("距离今天允许玩游戏的结束时间（{0}）还有 {1}。\n请准备保存游戏进度。", Fmt.Time(cfg.WindowEnd), Fmt.Span(left))
                                : string.Format("今天的游戏时间还剩 {0}。\n请准备保存游戏进度。", Fmt.Span(left));
                            SystemSounds.Exclamation.Play();
                            ShowAlert(ref warnForm, "⏰ 游戏时间提醒", msg, wm <= 1 ? Red : Orange, false, 20);
                            tray.ShowBalloonTip(5000, "游戏时间提醒", msg, ToolTipIcon.Warning);
                        }
                    }
                }
                else
                {
                    // 正在玩的时候时间到了：先给一段保存时间
                    if (graceDeadline == null && gaming && prevGamingUnblocked && cfg.GraceSeconds > 0 && !firstTick)
                    {
                        graceDeadline = now.AddSeconds(cfg.GraceSeconds);
                        Log.Write(user, "时间到，开始 " + cfg.GraceSeconds + " 秒保存倒计时：" + string.Join(", ", currentGames.ToArray()));
                        SystemSounds.Hand.Play();
                        CloseForm(ref warnForm);
                        CloseForm(ref graceForm);
                        graceForm = new AlertForm("⏰ 时间到！", "", Red, true, 0, graceDeadline,
                            lastBlockReason.Split('\n')[0] + "\n游戏将在 {0} 秒后自动关闭，请马上保存进度！");
                        graceForm.Show();
                    }

                    if (graceDeadline.HasValue && now < graceDeadline.Value)
                    {
                        // 倒计时中，等待
                    }
                    else
                    {
                        graceDeadline = null;
                        CloseForm(ref graceForm);
                        bool hasTargets = gaming || (cfg.KillLaunchers && launchers.Count > 0);
                        if (hasTargets)
                        {
                            List<string> killed = KillAll(games, cfg.KillLaunchers ? launchers : new List<Process>());
                            if (killed.Count > 0) Log.Write(user, "已关闭：" + string.Join(", ", killed.ToArray()));
                            if ((now - lastBlockedNotice).TotalSeconds > 15)
                            {
                                lastBlockedNotice = now;
                                SystemSounds.Hand.Play();
                                ShowAlert(ref blockForm, "🚫 时间到了", lastBlockReason + "\n游戏会被自动关闭。", Red, true, 30);
                            }
                        }
                    }
                }
                prevGamingUnblocked = gaming && !blocked;

                // 告诉系统级执行者现在的状态（游戏如果是管理员权限运行，由执行者负责关闭）
                string mode = !blocked ? "ok" : (graceDeadline.HasValue && now < graceDeadline.Value ? "grace" : "kill");
                GuardState.Write(user, sessionId, mode);

                // 5. 更新托盘
                UpdateTray(left, gaming, blocked);

                // 6. 保存用时
                if ((now - lastSave).TotalSeconds >= 30 || firstTick)
                {
                    usage.Save();
                    lastSave = now;
                }
                firstTick = false;
            }
            finally
            {
                foreach (Process p in games) p.Dispose();
                foreach (Process p in launchers) p.Dispose();
            }
        }

        static string SafeName(Process p)
        {
            try { return p.ProcessName + ".exe"; } catch { return "?"; }
        }

        void Scan(out List<Process> games, out List<Process> launchers)
        {
            games = new List<Process>();
            launchers = new List<Process>();
            foreach (Process p in Process.GetProcesses())
            {
                bool keep = false;
                try
                {
                    if (p.Id != myPid && p.SessionId == sessionId)
                    {
                        int kind = Rules.Classify(cfg, p);
                        if (kind == Rules.Game) { games.Add(p); keep = true; }
                        else if (kind == Rules.Launcher) { launchers.Add(p); keep = true; }
                    }
                }
                catch { }
                if (!keep) p.Dispose();
            }
        }

        static List<string> KillAll(List<Process> a, List<Process> b)
        {
            List<string> killed = new List<string>();
            foreach (Process p in a.Concat(b))
            {
                string name = SafeName(p);
                try
                {
                    if (p.HasExited) continue;
                    p.Kill();
                    killed.Add(name);
                }
                catch
                {
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo("taskkill.exe", "/F /T /PID " + p.Id);
                        psi.CreateNoWindow = true;
                        psi.UseShellExecute = false;
                        using (Process tk = Process.Start(psi)) tk.WaitForExit(3000);
                        killed.Add(name);
                    }
                    catch { }
                }
            }
            return killed.Distinct().ToList();
        }

        void UpdateTray(double left, bool gaming, bool blocked)
        {
            string status = blocked ? "今天不能再玩游戏了" : "今日剩余：" + Fmt.Span(left);
            if (gaming && !blocked) status += "（游戏中）";
            statusItem.Text = status;
            string tip = "游戏时间守护 - " + status;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            Icon want = blocked ? iconRed : (left <= 15 * 60 ? iconOrange : iconGreen);
            if (tray.Icon != want) tray.Icon = want;
        }

        void ShowDetails()
        {
            DateTime today = DateTime.Today;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("账户：" + user);
            sb.AppendLine("今天：" + today.ToString("yyyy-MM-dd") + " " + Fmt.DayNames[(int)today.DayOfWeek]);
            sb.AppendLine();
            sb.AppendLine("今日额度：" + Fmt.Span(LimitSeconds(today)));
            int bonus = cfg.BonusMinutes(user, today);
            if (bonus != 0) sb.AppendLine("家长加时：" + bonus + " 分钟");
            sb.AppendLine("今天已玩：" + Fmt.Span(usage.Seconds));
            sb.AppendLine("现在剩余：" + Fmt.Span(lastLeft));
            if (cfg.WindowEnabled)
                sb.AppendLine("允许时段：" + Fmt.Time(cfg.WindowStart) + " - " + Fmt.Time(cfg.WindowEnd));
            sb.AppendLine();
            sb.AppendLine("每周安排：");
            int[] order = { 1, 2, 3, 4, 5, 6, 0 };
            foreach (int d in order)
                sb.AppendLine("   " + Fmt.DayNames[d] + "  " + Fmt.Span(cfg.DailyMinutes[d] * 60.0));
            sb.AppendLine();
            sb.AppendLine("正在运行的游戏：" + (currentGames.Count == 0 ? "无" : string.Join(", ", currentGames.ToArray())));
            MessageBox.Show(sb.ToString(), "游戏时间守护 - 今日详情", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void ExitWithPassword()
        {
            Config c = Config.Load();
            if (!c.HasPassword)
            {
                MessageBox.Show("还没有设置家长密码，不能退出。\n请先打开【家长设置】设置密码。", "游戏时间守护",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string pw = PasswordForm.Ask("请输入家长密码。\n退出后今天不再限制，明天 0 点自动恢复：", false);
            if (pw == null) return;
            if (!c.CheckPassword(pw))
            {
                Log.Write(user, "有人尝试退出程序，密码错误");
                MessageBox.Show("密码不对。", "游戏时间守护", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Pause.Set(user, DateTime.Today.AddDays(1));
            GuardState.Write(user, sessionId, "ok");
            Log.Write(user, "家长输入密码退出，暂停到明天 0 点");
            ExitThread();
        }

        void OpenSettings()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, "/settings \"" + user + "\"");
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Win32Exception) { } // 取消了 UAC
        }

        static void CloseForm(ref AlertForm f)
        {
            if (f != null && !f.IsDisposed) f.Close();
            f = null;
        }

        static void ShowAlert(ref AlertForm slot, string title, string msg, Color c, bool activate, int autoClose)
        {
            CloseForm(ref slot);
            slot = new AlertForm(title, msg, c, activate, autoClose, null, null);
            slot.Show();
        }

        static Icon MakeIcon(Color c)
        {
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                using (Pen pen = new Pen(Color.White, 3.5f))
                {
                    pen.StartCap = pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, 16, 16, 16, 7);
                    g.DrawLine(pen, 16, 16, 23, 19);
                }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        protected override void ExitThreadCore()
        {
            try { usage.Save(); } catch { }
            timer.Stop();
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
        }
    }

    // ------------------------------------------------------------------
    //  家长密码输入框
    // ------------------------------------------------------------------
    class PasswordForm : Form
    {
        readonly TextBox t1, t2;
        public string Value;

        public PasswordForm(string prompt, bool confirm)
        {
            AutoScaleMode = AutoScaleMode.None;
            Text = "游戏时间守护 - 家长密码";
            Font = new Font("Microsoft YaHei UI", 9.5F);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = Dpi.Z(360, confirm ? 205 : 140);

            Label l1 = new Label();
            l1.Text = prompt;
            l1.Location = Dpi.P(16, 12);
            l1.Size = Dpi.Z(330, 40);
            Controls.Add(l1);

            t1 = new TextBox();
            t1.UseSystemPasswordChar = true;
            t1.Location = Dpi.P(16, 56);
            t1.Width = Dpi.S(328);
            Controls.Add(t1);

            if (confirm)
            {
                Label l2 = new Label();
                l2.Text = "再输入一次：";
                l2.Location = Dpi.P(16, 92);
                l2.Size = Dpi.Z(330, 24);
                Controls.Add(l2);

                t2 = new TextBox();
                t2.UseSystemPasswordChar = true;
                t2.Location = Dpi.P(16, 118);
                t2.Width = Dpi.S(328);
                Controls.Add(t2);
            }

            int by = confirm ? 160 : 95;
            Button ok = new Button();
            ok.Text = "确定";
            ok.Location = Dpi.P(160, by);
            ok.Size = Dpi.Z(88, 32);
            ok.Click += delegate
            {
                if (t1.Text.Length < 4)
                {
                    MessageBox.Show(confirm ? "密码至少 4 位。" : "请输入密码。", "提示");
                    return;
                }
                if (confirm && t1.Text != t2.Text)
                {
                    MessageBox.Show("两次输入的密码不一样。", "提示");
                    return;
                }
                Value = t1.Text;
                DialogResult = DialogResult.OK;
            };
            Controls.Add(ok);

            Button cancel = new Button();
            cancel.Text = "取消";
            cancel.Location = Dpi.P(256, by);
            cancel.Size = Dpi.Z(88, 32);
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;
        }

        /// <summary>弹出输入框，返回输入的内容；取消返回 null</summary>
        public static string Ask(string prompt, bool confirm)
        {
            using (PasswordForm f = new PasswordForm(prompt, confirm))
                return f.ShowDialog() == DialogResult.OK ? f.Value : null;
        }
    }

    // ------------------------------------------------------------------
    //  家长设置窗口（以管理员身份运行）
    // ------------------------------------------------------------------
    class SettingsForm : Form
    {
        readonly Config cfg;
        readonly NumericUpDown[] dayBoxes = new NumericUpDown[7];
        readonly Label[] dayHints = new Label[7];
        CheckBox chkWindow, chkKillLaunchers, chkCountLaunchers, chkLogoff;
        DateTimePicker dtStart, dtEnd;
        TextBox txtWarn, txtGames, txtPaths, txtExclude, txtLaunchers, txtExempt;
        NumericUpDown numGrace, numBonus;
        ComboBox cboUser;
        Label lblUsed, lblPwd;

        public SettingsForm(string childUser)
        {
            cfg = Config.Load();

            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            Text = "游戏时间守护 - 家长设置";
            Font = new Font("Microsoft YaHei UI", 9.5F);
            ClientSize = Dpi.Z(680, 600);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            TabControl tabs = new TabControl();
            tabs.Location = Dpi.P(10, 10);
            tabs.Size = Dpi.Z(660, 530);
            Controls.Add(tabs);

            tabs.TabPages.Add(BuildTimeTab());
            tabs.TabPages.Add(BuildGamesTab());
            tabs.TabPages.Add(BuildPlatformTab());
            tabs.TabPages.Add(BuildBonusTab(childUser));

            Button uninstall = new Button();
            uninstall.Text = "卸载本软件…";
            uninstall.Location = Dpi.P(10, 552);
            uninstall.Size = Dpi.Z(130, 36);
            uninstall.ForeColor = Color.DarkRed;
            uninstall.Click += delegate { DoUninstall(); };
            Controls.Add(uninstall);

            Button save = new Button();
            save.Text = "保存";
            save.Location = Dpi.P(460, 552);
            save.Size = Dpi.Z(100, 36);
            save.Click += delegate { DoSave(); };
            Controls.Add(save);

            Button cancel = new Button();
            cancel.Text = "取消";
            cancel.Location = Dpi.P(570, 552);
            cancel.Size = Dpi.Z(100, 36);
            cancel.Click += delegate { Close(); };
            Controls.Add(cancel);
            AcceptButton = save;
            CancelButton = cancel;
            ResumeLayout(false);

            if (cfg.Tampered)
                MessageBox.Show("配置文件校验失败（可能被手动改过），下面显示的是默认规则。\n请检查后点【保存】。",
                    "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        static Label AddLabel(Control parent, string text, int x, int y, int w, int h)
        {
            Label l = new Label();
            l.Text = text;
            l.Location = Dpi.P(x, y);
            l.Size = Dpi.Z(w, h);
            parent.Controls.Add(l);
            return l;
        }

        static TextBox AddMultiline(Control parent, List<string> items, int x, int y, int w, int h)
        {
            TextBox t = new TextBox();
            t.Multiline = true;
            t.AcceptsReturn = true;   // 回车换行，而不是触发“保存”按钮
            t.ScrollBars = ScrollBars.Vertical;
            t.WordWrap = false;
            t.Location = Dpi.P(x, y);
            t.Size = Dpi.Z(w, h);
            t.Text = string.Join("\r\n", items.ToArray());
            parent.Controls.Add(t);
            return t;
        }

        TabPage BuildTimeTab()
        {
            TabPage tp = new TabPage("时间规则");
            tp.Padding = new Padding(Dpi.S(10));

            GroupBox g1 = new GroupBox();
            g1.Text = "每天可以玩多久（单位：分钟）";
            g1.Location = Dpi.P(12, 10);
            g1.Size = Dpi.Z(620, 250);
            tp.Controls.Add(g1);

            int[] order = { 1, 2, 3, 4, 5, 6, 0 };
            for (int i = 0; i < 7; i++)
            {
                int d = order[i];
                AddLabel(g1, Fmt.DayNames[d], 20, 30 + i * 30, 50, 24);
                NumericUpDown n = new NumericUpDown();
                n.Minimum = 0; n.Maximum = 1440; n.Increment = 10;
                n.Location = Dpi.P(75, 27 + i * 30);
                n.Size = Dpi.Z(90, 26);
                n.Value = Math.Min(1440, Math.Max(0, cfg.DailyMinutes[d]));
                g1.Controls.Add(n);
                dayBoxes[d] = n;
                Label hint = AddLabel(g1, "", 175, 30 + i * 30, 160, 24);
                hint.ForeColor = Color.DimGray;
                dayHints[d] = hint;
                int dd = d;
                n.ValueChanged += delegate { UpdateHint(dd); };
                UpdateHint(d);
            }

            Button weekdays = new Button();
            weekdays.Text = "工作日统一设为 2 小时";
            weekdays.Location = Dpi.P(360, 30);
            weekdays.Size = Dpi.Z(230, 32);
            weekdays.Click += delegate { for (int d = 1; d <= 5; d++) dayBoxes[d].Value = 120; };
            g1.Controls.Add(weekdays);

            Button weekend = new Button();
            weekend.Text = "周末统一设为 3 小时";
            weekend.Location = Dpi.P(360, 70);
            weekend.Size = Dpi.Z(230, 32);
            weekend.Click += delegate { dayBoxes[6].Value = 180; dayBoxes[0].Value = 180; };
            g1.Controls.Add(weekend);

            Label tip = AddLabel(g1, "设为 0 表示这一天不能玩游戏。\n只有游戏真正在运行时才计时，\n只开着 Steam / WeGame 不算。", 360, 120, 250, 80);
            tip.ForeColor = Color.DimGray;

            GroupBox g2 = new GroupBox();
            g2.Text = "允许玩游戏的时段（可选）";
            g2.Location = Dpi.P(12, 270);
            g2.Size = Dpi.Z(620, 75);
            tp.Controls.Add(g2);

            chkWindow = new CheckBox();
            chkWindow.Text = "只允许在这个时段内玩：";
            chkWindow.Location = Dpi.P(20, 30);
            chkWindow.Size = Dpi.Z(200, 26);
            chkWindow.Checked = cfg.WindowEnabled;
            g2.Controls.Add(chkWindow);

            dtStart = MakeTimePicker(cfg.WindowStart, 230, 28);
            g2.Controls.Add(dtStart);
            AddLabel(g2, "到", 335, 31, 30, 24);
            dtEnd = MakeTimePicker(cfg.WindowEnd, 370, 28);
            g2.Controls.Add(dtEnd);

            GroupBox g3 = new GroupBox();
            g3.Text = "提醒";
            g3.Location = Dpi.P(12, 355);
            g3.Size = Dpi.Z(620, 130);
            tp.Controls.Add(g3);

            AddLabel(g3, "剩余多少分钟时弹窗提醒（用逗号分隔）：", 20, 32, 300, 24);
            txtWarn = new TextBox();
            txtWarn.Location = Dpi.P(320, 29);
            txtWarn.Size = Dpi.Z(150, 26);
            txtWarn.Text = string.Join(",", cfg.WarnMinutes.Select(x => x.ToString()).ToArray());
            g3.Controls.Add(txtWarn);

            AddLabel(g3, "时间到后，给孩子多少秒保存游戏：", 20, 72, 300, 24);
            numGrace = new NumericUpDown();
            numGrace.Minimum = 0; numGrace.Maximum = 600; numGrace.Increment = 10;
            numGrace.Location = Dpi.P(320, 69);
            numGrace.Size = Dpi.Z(90, 26);
            numGrace.Value = Math.Min(600, cfg.GraceSeconds);
            g3.Controls.Add(numGrace);
            AddLabel(g3, "秒（之后自动关闭游戏）", 415, 72, 190, 24);

            return tp;
        }

        void UpdatePwdLabel()
        {
            lblPwd.Text = cfg.HasPassword ? "已设置（点保存后生效）" : "还没有设置，请务必设置！";
            lblPwd.ForeColor = cfg.HasPassword ? Color.DarkGreen : Color.Red;
        }

        void UpdateHint(int d)
        {
            int v = (int)dayBoxes[d].Value;
            dayHints[d].Text = v == 0 ? "不能玩" : "= " + Fmt.Span(v * 60.0);
        }

        static DateTimePicker MakeTimePicker(TimeSpan t, int x, int y)
        {
            DateTimePicker p = new DateTimePicker();
            p.Format = DateTimePickerFormat.Custom;
            p.CustomFormat = "HH:mm";
            p.ShowUpDown = true;
            p.Location = Dpi.P(x, y);
            p.Size = Dpi.Z(95, 26);
            p.Value = DateTime.Today.Add(t);
            return p;
        }

        TabPage BuildGamesTab()
        {
            TabPage tp = new TabPage("游戏识别");

            AddLabel(tp, "游戏进程名（每行一个，例如 cs2.exe）：\n可在任务管理器 →【详细信息】里看到", 12, 10, 300, 44);
            txtGames = AddMultiline(tp, cfg.Games, 12, 58, 300, 385);

            Button scan = new Button();
            scan.Text = "🔍 自动扫描本机游戏";
            scan.Location = Dpi.P(12, 452);
            scan.Size = Dpi.Z(300, 36);
            scan.Click += delegate
            {
                Cursor = Cursors.WaitCursor;
                List<GameScanner.Found> found;
                try { found = GameScanner.Scan(); }
                finally { Cursor = Cursors.Default; }
                using (ScanForm f = new ScanForm(found, Config.SplitList(txtGames.Text)))
                {
                    if (f.ShowDialog(this) == DialogResult.OK && f.Selected.Count > 0)
                    {
                        string t = txtGames.Text.TrimEnd();
                        txtGames.Text = (t.Length > 0 ? t + "\r\n" : "") + string.Join("\r\n", f.Selected.ToArray());
                        MessageBox.Show("已添加 " + f.Selected.Count + " 个游戏，记得点【保存】。", "提示");
                    }
                }
            };
            tp.Controls.Add(scan);

            AddLabel(tp, "游戏安装目录关键字（每行一个）：\n路径里包含这些文字的程序都算游戏", 330, 10, 300, 44);
            txtPaths = AddMultiline(tp, cfg.PathKeywords, 330, 58, 305, 200);

            AddLabel(tp, "排除的目录关键字（每行一个）：\n例如启动器自己的目录，不算游戏", 330, 270, 300, 44);
            txtExclude = AddMultiline(tp, cfg.ExcludePaths, 330, 318, 305, 170);
            return tp;
        }

        TabPage BuildPlatformTab()
        {
            TabPage tp = new TabPage("平台与账户");

            AddLabel(tp, "游戏平台 / 启动器（每行一个）：", 12, 10, 300, 24);
            txtLaunchers = AddMultiline(tp, cfg.Launchers, 12, 38, 300, 330);

            chkKillLaunchers = new CheckBox();
            chkKillLaunchers.Text = "时间用完后，同时关闭并禁止打开这些平台";
            chkKillLaunchers.Location = Dpi.P(12, 380);
            chkKillLaunchers.Size = Dpi.Z(620, 26);
            chkKillLaunchers.Checked = cfg.KillLaunchers;
            tp.Controls.Add(chkKillLaunchers);

            chkCountLaunchers = new CheckBox();
            chkCountLaunchers.Text = "只要打开平台就算游戏时间（不推荐，一般只统计真正运行游戏的时间）";
            chkCountLaunchers.Location = Dpi.P(12, 412);
            chkCountLaunchers.Size = Dpi.Z(620, 26);
            chkCountLaunchers.Checked = cfg.CountLaunchers;
            tp.Controls.Add(chkCountLaunchers);

            chkLogoff = new CheckBox();
            chkLogoff.Text = "游戏关不掉时（例如有反作弊保护），20 秒后自动注销当前账户";
            chkLogoff.Location = Dpi.P(12, 444);
            chkLogoff.Size = Dpi.Z(620, 26);
            chkLogoff.Checked = cfg.LogoffFallback;
            tp.Controls.Add(chkLogoff);

            AddLabel(tp, "不受限制的 Windows 账户\n（每行一个，填家长账户名）：", 330, 10, 300, 44);
            txtExempt = AddMultiline(tp, cfg.ExemptUsers, 330, 58, 305, 150);
            Label hint = AddLabel(tp, "当前账户：" + Environment.UserName +
                "\n孩子用来玩游戏的账户不要填在这里。", 330, 213, 305, 48);
            hint.ForeColor = Color.DimGray;

            GroupBox gp = new GroupBox();
            gp.Text = "家长密码（打开设置时需要输入）";
            gp.Location = Dpi.P(330, 268);
            gp.Size = Dpi.Z(305, 100);
            tp.Controls.Add(gp);
            lblPwd = AddLabel(gp, "", 15, 26, 280, 24);
            Button btnPwd = new Button();
            btnPwd.Text = "设置 / 修改密码";
            btnPwd.Location = Dpi.P(15, 54);
            btnPwd.Size = Dpi.Z(180, 32);
            btnPwd.Click += delegate
            {
                string pw = PasswordForm.Ask("请输入新的家长密码（至少 4 位）：", true);
                if (pw != null) { cfg.SetPassword(pw); UpdatePwdLabel(); }
            };
            gp.Controls.Add(btnPwd);
            UpdatePwdLabel();
            return tp;
        }

        TabPage BuildBonusTab(string childUser)
        {
            TabPage tp = new TabPage("今日加时");

            AddLabel(tp, "孩子的账户名：", 20, 25, 130, 24);
            cboUser = new ComboBox();
            cboUser.Location = Dpi.P(150, 22);
            cboUser.Size = Dpi.Z(220, 26);
            foreach (string u in KnownUsers(childUser)) cboUser.Items.Add(u);
            cboUser.Text = !string.IsNullOrEmpty(childUser) ? childUser : (cboUser.Items.Count > 0 ? cboUser.Items[0].ToString() : "");
            tp.Controls.Add(cboUser);

            lblUsed = AddLabel(tp, "", 20, 65, 600, 24);

            AddLabel(tp, "今天额外增加：", 20, 108, 130, 24);
            numBonus = new NumericUpDown();
            numBonus.Minimum = -600; numBonus.Maximum = 600; numBonus.Increment = 10;
            numBonus.Location = Dpi.P(150, 105);
            numBonus.Size = Dpi.Z(90, 26);
            tp.Controls.Add(numBonus);
            AddLabel(tp, "分钟（只在今天有效，填负数可以扣时间，0 = 取消加时）", 248, 108, 390, 24);

            Button log = new Button();
            log.Text = "查看这个账户的游戏记录";
            log.Location = Dpi.P(20, 160);
            log.Size = Dpi.Z(230, 34);
            log.Click += delegate
            {
                string f = Paths.LogFile(cboUser.Text.Trim());
                if (File.Exists(f)) Process.Start("notepad.exe", "\"" + f + "\"");
                else MessageBox.Show("暂时还没有记录。", "提示");
            };
            tp.Controls.Add(log);

            cboUser.TextChanged += delegate { RefreshBonus(); };
            RefreshBonus();
            return tp;
        }

        static List<string> KnownUsers(string childUser)
        {
            List<string> r = new List<string>();
            if (!string.IsNullOrEmpty(childUser)) r.Add(childUser);
            try
            {
                if (Directory.Exists(Paths.UsageDir))
                    foreach (string f in Directory.GetFiles(Paths.UsageDir, "*.dat"))
                    {
                        string s = File.ReadAllText(f).Split('|')[0].Trim();
                        if (s.Length > 0 && !r.Any(x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase))) r.Add(s);
                    }
            }
            catch { }
            return r;
        }

        void RefreshBonus()
        {
            string u = cboUser.Text.Trim();
            if (u.Length == 0) { lblUsed.Text = ""; return; }
            DateTime today = DateTime.Today;
            double used = UsageStore.PeekFile(u, today);
            int limit = cfg.DailyMinutes[(int)today.DayOfWeek];
            lblUsed.Text = string.Format("今天（{0}）额度 {1}，已玩 {2}", Fmt.DayNames[(int)today.DayOfWeek],
                Fmt.Span(limit * 60.0), Fmt.Span(used));
            numBonus.Value = Math.Max(-600, Math.Min(600, cfg.BonusMinutes(u, today)));
        }

        void DoUninstall()
        {
            if (MessageBox.Show("确定要卸载游戏时间守护吗？\n卸载后所有账户都不再受限制。", "卸载",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            bool del = MessageBox.Show("要同时删除规则设置和游戏记录吗？\n（选“否”会保留，以后重新安装可以继续用）", "卸载",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
            Installer.Uninstall(del);
            MessageBox.Show("已卸载。", "游戏时间守护", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }

        void DoSave()
        {
            List<int> warn = new List<int>();
            foreach (string p in txtWarn.Text.Split(new char[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int w;
                if (!int.TryParse(p.Trim(), out w) || w <= 0)
                {
                    MessageBox.Show("提醒时间格式不对，请填类似：15,5,1", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (!warn.Contains(w)) warn.Add(w);
            }

            if (!cfg.HasPassword)
            {
                string pw = PasswordForm.Ask("第一次使用，请设置家长密码（至少 4 位）。\n以后打开设置都要输入它：", true);
                if (pw == null) return;
                cfg.SetPassword(pw);
                UpdatePwdLabel();
            }

            for (int d = 0; d < 7; d++) cfg.DailyMinutes[d] = (int)dayBoxes[d].Value;
            cfg.WindowEnabled = chkWindow.Checked;
            cfg.WindowStart = new TimeSpan(dtStart.Value.Hour, dtStart.Value.Minute, 0);
            cfg.WindowEnd = new TimeSpan(dtEnd.Value.Hour, dtEnd.Value.Minute, 0);
            cfg.WarnMinutes = warn;
            cfg.GraceSeconds = (int)numGrace.Value;
            cfg.Games = Config.SplitList(txtGames.Text);
            cfg.PathKeywords = Config.SplitList(txtPaths.Text);
            cfg.ExcludePaths = Config.SplitList(txtExclude.Text);
            cfg.Launchers = Config.SplitList(txtLaunchers.Text);
            cfg.KillLaunchers = chkKillLaunchers.Checked;
            cfg.CountLaunchers = chkCountLaunchers.Checked;
            cfg.LogoffFallback = chkLogoff.Checked;
            cfg.ExemptUsers = Config.SplitList(txtExempt.Text);

            string u = cboUser.Text.Trim();
            if (u.Length > 0) cfg.SetBonus(u, DateTime.Today, (int)numBonus.Value);

            if (u.Length > 0 && cfg.IsExempt(u))
            {
                if (MessageBox.Show("账户“" + u + "”在【不受限制的账户】列表里，它不会被限制。确定要这样保存吗？",
                    "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }

            try
            {
                cfg.Save();
                MessageBox.Show("已保存，几秒钟内自动生效。", "游戏时间守护", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show("保存失败：" + ex.Message + "\n请确认是以管理员身份打开的设置。", "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    // ------------------------------------------------------------------
    //  系统级执行者：以 SYSTEM 身份运行，负责关闭普通权限关不掉的游戏
    //  （带反作弊的游戏通常以管理员权限运行，例如三角洲行动）
    // ------------------------------------------------------------------
    static class Enforcer
    {
        public static void Run()
        {
            bool created;
            using (Mutex m = new Mutex(true, @"Global\GameGuard_Enforcer_6c2f", out created))
            {
                if (!created) return;
                Config cfg = Config.Load();
                DateTime stamp = Config.ConfigStamp();
                Dictionary<int, DateTime> firstFail = new Dictionary<int, DateTime>();

                while (true)
                {
                    List<Process> all = new List<Process>();
                    try
                    {
                        DateTime st = Config.ConfigStamp();
                        if (st != stamp) { stamp = st; cfg = Config.Load(); }
                        DateTime now = DateTime.Now;

                        Dictionary<int, List<Process>> bySession = new Dictionary<int, List<Process>>();
                        foreach (Process p in Process.GetProcesses())
                        {
                            all.Add(p);
                            int sid;
                            try { sid = p.SessionId; } catch { continue; }
                            if (sid == 0) continue;
                            List<Process> list;
                            if (!bySession.TryGetValue(sid, out list)) { list = new List<Process>(); bySession[sid] = list; }
                            list.Add(p);
                        }

                        foreach (KeyValuePair<int, List<Process>> kv in bySession)
                        {
                            int sid = kv.Key;
                            try
                            {
                                string user = Native.SessionUser(sid);
                                if (user == null || cfg.IsExempt(user) || now < Pause.Until(user)) { firstFail.Remove(sid); continue; }

                                string mode = GuardState.ReadFreshMode(user, sid);
                                bool kill;
                                if (mode != null) kill = mode == "kill";        // 监控程序在运行：听它的（包括保存倒计时）
                                else kill = Rules.SecondsLeft(cfg, user, now, UsageStore.PeekFile(user, now.Date)) <= 0; // 监控被关掉了：自己判断
                                if (!kill) { firstFail.Remove(sid); continue; }

                                Config c = cfg;
                                List<Process> targets = kv.Value.Where(x => IsTarget(c, x)).ToList();
                                if (targets.Count == 0) { firstFail.Remove(sid); continue; }

                                List<string> killed = new List<string>(), failed = new List<string>();
                                foreach (Process t in targets)
                                {
                                    string n = "?";
                                    try { n = t.ProcessName + ".exe"; t.Kill(); killed.Add(n); }
                                    catch { failed.Add(n); }
                                }
                                if (killed.Count > 0) Log.Write(user, "[系统] 已关闭：" + string.Join(", ", killed.Distinct().ToArray()));

                                if (failed.Count == 0) { firstFail.Remove(sid); continue; }
                                DateTime f;
                                if (!firstFail.TryGetValue(sid, out f))
                                {
                                    firstFail[sid] = now;
                                    Log.Write(user, "[系统] 关不掉（可能有反作弊保护）：" + string.Join(", ", failed.Distinct().ToArray()));
                                }
                                else if ((now - f).TotalSeconds >= 20 && cfg.LogoffFallback)
                                {
                                    Log.Write(user, "[系统] 游戏一直关不掉，注销账户 " + user);
                                    Native.WTSLogoffSession(IntPtr.Zero, sid, false);
                                    firstFail.Remove(sid);
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                    finally
                    {
                        foreach (Process p in all) p.Dispose();
                    }
                    Thread.Sleep(3000);
                }
            }
        }

        static bool IsTarget(Config cfg, Process p)
        {
            try
            {
                int k = Rules.Classify(cfg, p);
                return k == Rules.Game || (k == Rules.Launcher && cfg.KillLaunchers);
            }
            catch { return false; }
        }
    }

    // ------------------------------------------------------------------
    //  自动扫描本机已安装的游戏
    // ------------------------------------------------------------------
    static class GameScanner
    {
        public class Found
        {
            public string Exe;    // 小写的 exe 文件名
            public string Folder; // 所在游戏文件夹
        }

        static readonly string[] Junk = {
            "unins", "uninstall", "setup", "install", "redist", "vcredist", "vc_redist", "dxsetup", "directx",
            "crash", "report", "updater", "update", "patcher", "repair", "helper", "cefprocess", "cefsharp",
            "webhelper", "easyanticheat", "beservice", "battleye", "ace-", "anticheat", "dotnet", "python",
            "notification", "werfault", "7z", "unitycrashhandler", "touchup", "cleanup", "uninst", "feedback",
            "dumper", "bugreport", "prereq", "ue4prereq", "uep", "elevate", "service", "tool", "sdk",
            "nvidia", "nvngx", "steamerrorreporter", "obs", "upload", "server", "editor", "benchmark"
        };

        public static List<Found> Scan()
        {
            List<string> gameDirs = new List<string>();

            // 1) Steam：读取所有游戏库
            foreach (string lib in SteamLibraries())
                AddSubDirs(gameDirs, Path.Combine(lib, @"steamapps\common"));

            // 2) Epic：读取安装清单
            try
            {
                string man = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
                if (Directory.Exists(man))
                    foreach (string f in Directory.GetFiles(man, "*.item"))
                    {
                        System.Text.RegularExpressions.Match mt = System.Text.RegularExpressions.Regex.Match(
                            File.ReadAllText(f), "\"InstallLocation\"\\s*:\\s*\"(.+?)\"");
                        if (mt.Success) AddDir(gameDirs, mt.Groups[1].Value.Replace("\\\\", "\\"));
                    }
            }
            catch { }

            // 3) 各个硬盘上的常见游戏目录（WeGame、Riot、Xbox、三角洲等）
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                    List<string> roots = new List<string> { d.RootDirectory.FullName,
                        Path.Combine(d.RootDirectory.FullName, "Program Files"),
                        Path.Combine(d.RootDirectory.FullName, "Program Files (x86)") };
                    foreach (string r in roots)
                    {
                        string wg = Path.Combine(r, "WeGameApps");
                        if (Directory.Exists(Path.Combine(wg, "rail_apps"))) AddSubDirs(gameDirs, Path.Combine(wg, "rail_apps"));
                        AddSubDirs(gameDirs, wg);
                        AddSubDirs(gameDirs, Path.Combine(r, "Riot Games"));
                        AddSubDirs(gameDirs, Path.Combine(r, "XboxGames"));
                        AddSubDirs(gameDirs, Path.Combine(r, "Epic Games"));
                        AddSubDirs(gameDirs, Path.Combine(r, "Games"));
                        AddDir(gameDirs, Path.Combine(r, "Delta Force"));
                        AddDir(gameDirs, Path.Combine(r, "三角洲行动"));
                        AddDir(gameDirs, Path.Combine(r, "Genshin Impact"));
                        AddDir(gameDirs, Path.Combine(r, "Star Rail"));
                    }
                }
                catch { }
            }

            List<Found> result = new List<Found>();
            HashSet<string> seen = new HashSet<string>();
            foreach (string dir in gameDirs)
            {
                string folderName = Path.GetFileName(dir.TrimEnd('\\'));
                if (folderName.ToLowerInvariant() == "rail_apps" || folderName.ToLowerInvariant() == "steamworks shared") continue;
                int budget = 4000;
                foreach (string exe in FindExes(dir, 0, ref budget))
                {
                    string name = Path.GetFileName(exe).ToLowerInvariant();
                    if (Junk.Any(j => name.Contains(j))) continue;
                    if (!seen.Add(name)) continue;
                    Found f = new Found();
                    f.Exe = name;
                    f.Folder = folderName;
                    result.Add(f);
                }
            }
            return result.OrderBy(x => x.Folder).ThenBy(x => x.Exe).ToList();
        }

        static IEnumerable<string> SteamLibraries()
        {
            List<string> libs = new List<string>();
            string steam = null;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                    if (k != null) steam = k.GetValue("SteamPath") as string;
                if (steam == null)
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
                        if (k != null) steam = k.GetValue("InstallPath") as string;
            }
            catch { }
            if (steam == null) return libs;
            steam = steam.Replace('/', '\\');
            libs.Add(steam);
            try
            {
                string vdf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (System.Text.RegularExpressions.Match mt in System.Text.RegularExpressions.Regex.Matches(
                        File.ReadAllText(vdf), "\"path\"\\s+\"(.+?)\""))
                    {
                        string pth = mt.Groups[1].Value.Replace("\\\\", "\\");
                        if (!libs.Any(x => string.Equals(x, pth, StringComparison.OrdinalIgnoreCase))) libs.Add(pth);
                    }
            }
            catch { }
            return libs;
        }

        static void AddDir(List<string> list, string dir)
        {
            try
            {
                if (Directory.Exists(dir) && !list.Any(x => string.Equals(x, dir, StringComparison.OrdinalIgnoreCase))) list.Add(dir);
            }
            catch { }
        }

        static void AddSubDirs(List<string> list, string parent)
        {
            try
            {
                if (!Directory.Exists(parent)) return;
                foreach (string d in Directory.GetDirectories(parent)) AddDir(list, d);
            }
            catch { }
        }

        static List<string> FindExes(string dir, int depth, ref int budget)
        {
            List<string> r = new List<string>();
            if (depth > 4 || budget <= 0) return r;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*.exe")) { r.Add(f); budget--; }
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string n = Path.GetFileName(sub).ToLowerInvariant();
                    if (n == "_commonredist" || n == "redist" || n == "directx" || n == "vcredist" || n == "prerequisites"
                        || n == "easyanticheat" || n == "battleye" || n == "engine" && depth > 0) continue;
                    r.AddRange(FindExes(sub, depth + 1, ref budget));
                    if (budget <= 0) break;
                }
            }
            catch { }
            return r;
        }
    }

    // 扫描结果选择窗口
    class ScanForm : Form
    {
        readonly CheckedListBox list;
        readonly List<GameScanner.Found> found;
        public List<string> Selected = new List<string>();

        public ScanForm(List<GameScanner.Found> found, List<string> existing)
        {
            this.found = found.Where(f => !existing.Contains(f.Exe)).ToList();
            AutoScaleMode = AutoScaleMode.None;
            Text = "自动扫描本机游戏";
            Font = new Font("Microsoft YaHei UI", 9.5F);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = Dpi.Z(560, 520);

            Label l = new Label();
            l.Text = this.found.Count == 0
                ? "没有找到新的游戏程序（已经在列表里的不会重复显示）。"
                : "找到 " + this.found.Count + " 个可能是游戏的程序。请去掉不是游戏的（例如工具、启动器补丁），然后点“添加选中的”：";
            l.Location = Dpi.P(12, 10);
            l.Size = Dpi.Z(536, 44);
            Controls.Add(l);

            list = new CheckedListBox();
            list.CheckOnClick = true;
            list.Location = Dpi.P(12, 58);
            list.Size = Dpi.Z(536, 400);
            list.HorizontalScrollbar = true;
            foreach (GameScanner.Found f in this.found) list.Items.Add(f.Exe + "      （" + f.Folder + "）", true);
            Controls.Add(list);

            Button all = new Button(); all.Text = "全选"; all.Location = Dpi.P(12, 472); all.Size = Dpi.Z(80, 34);
            all.Click += delegate { for (int i = 0; i < list.Items.Count; i++) list.SetItemChecked(i, true); };
            Controls.Add(all);
            Button none = new Button(); none.Text = "全不选"; none.Location = Dpi.P(100, 472); none.Size = Dpi.Z(80, 34);
            none.Click += delegate { for (int i = 0; i < list.Items.Count; i++) list.SetItemChecked(i, false); };
            Controls.Add(none);

            Button ok = new Button(); ok.Text = "添加选中的"; ok.Location = Dpi.P(330, 472); ok.Size = Dpi.Z(120, 34);
            ok.Click += delegate
            {
                foreach (int i in list.CheckedIndices) Selected.Add(this.found[i].Exe);
                DialogResult = DialogResult.OK;
            };
            Controls.Add(ok);
            Button cancel = new Button(); cancel.Text = "取消"; cancel.Location = Dpi.P(458, 472); cancel.Size = Dpi.Z(90, 34);
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);
            CancelButton = cancel;
        }
    }

    // ------------------------------------------------------------------
    //  安装 / 卸载（让家长下载一个 exe 双击就能装好）
    // ------------------------------------------------------------------
    static class Installer
    {
        public const string Version = "1.2";

        public static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GameGuard"); }
        }
        public static string InstalledExe { get { return Path.Combine(InstallDir, "GameGuard.exe"); } }
        public static bool IsInstalled { get { return File.Exists(InstalledExe); } }

        public static bool RunningFromInstallDir
        {
            get
            {
                return string.Equals(Path.GetFullPath(Application.ExecutablePath), Path.GetFullPath(InstalledExe),
                    StringComparison.OrdinalIgnoreCase);
            }
        }

        static string ShortcutPath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                    "游戏时间守护 - 家长设置.lnk");
            }
        }

        public static int Run(string exe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(30000);
                    return p.HasExited ? p.ExitCode : -1;
                }
            }
            catch { return -1; }
        }

        static string Sys(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }

        static void KillOtherInstances()
        {
            Run(Sys("schtasks.exe"), "/end /tn GameGuard");
            Run(Sys("schtasks.exe"), "/end /tn GameGuardEnforcer");
            int me = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcessesByName("GameGuard"))
            {
                try { if (p.Id != me) { p.Kill(); p.WaitForExit(3000); } } catch { }
                p.Dispose();
            }
        }

        static string TaskXml(bool system, string exe, string args)
        {
            string start = DateTime.Now.AddMinutes(1).ToString("yyyy-MM-dd'T'HH:mm:ss");
            string trigger1 = system ? "<BootTrigger><Enabled>true</Enabled></BootTrigger>"
                                     : "<LogonTrigger><Enabled>true</Enabled></LogonTrigger>";
            string principal = system
                ? "<Principal id=\"Author\"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal>"
                : "<Principal id=\"Author\"><GroupId>S-1-5-32-545</GroupId><RunLevel>LeastPrivilege</RunLevel></Principal>";
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<RegistrationInfo><Description>游戏时间守护</Description></RegistrationInfo>" +
                "<Triggers>" + trigger1 +
                "<TimeTrigger><Repetition><Interval>PT1M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>" +
                "<StartBoundary>" + start + "</StartBoundary><Enabled>true</Enabled></TimeTrigger>" +
                "</Triggers>" +
                "<Principals>" + principal + "</Principals>" +
                "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" +
                "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                "<StartWhenAvailable>true</StartWhenAvailable><AllowStartOnDemand>true</AllowStartOnDemand>" +
                "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Enabled>true</Enabled><Hidden>false</Hidden></Settings>" +
                "<Actions Context=\"Author\"><Exec><Command>" + System.Security.SecurityElement.Escape(exe) + "</Command>" +
                "<Arguments>" + args + "</Arguments></Exec></Actions>" +
                "</Task>";
        }

        static void CreateTask(string name, bool system, string args)
        {
            string xml = Path.Combine(Path.GetTempPath(), "GameGuard_" + name + ".xml");
            File.WriteAllText(xml, TaskXml(system, InstalledExe, args), Encoding.Unicode);
            int rc = Run(Sys("schtasks.exe"), "/create /tn " + name + " /xml \"" + xml + "\" /f");
            try { File.Delete(xml); } catch { }
            if (rc != 0) throw new Exception("创建计划任务 " + name + " 失败（代码 " + rc + "）");
        }

        static void CreateShortcut()
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { ShortcutPath });
                Type lt = lnk.GetType();
                lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { InstalledExe });
                lt.InvokeMember("Arguments", BindingFlags.SetProperty, null, lnk, new object[] { "/settings" });
                lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { "游戏时间守护 - 家长设置" });
                lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            }
            catch { }
        }

        /// <summary>在管理员权限下执行安装。limitUser = true：这个账户也要限制</summary>
        public static void Install(bool limitUser, string user)
        {
            KillOtherInstances();

            Directory.CreateDirectory(InstallDir);
            if (!RunningFromInstallDir)
            {
                Exception last = null;
                for (int i = 0; i < 10; i++)
                {
                    try { File.Copy(Application.ExecutablePath, InstalledExe, true); last = null; break; }
                    catch (Exception ex) { last = ex; Thread.Sleep(500); }
                }
                if (last != null) throw new Exception("复制程序失败：" + last.Message);
            }

            Directory.CreateDirectory(Paths.UsageDir);
            Run(Sys("icacls.exe"), "\"" + Paths.UsageDir + "\" /grant *S-1-5-32-545:(OI)(CI)M");

            Config c = Config.Load();
            string who = user.ToLowerInvariant();
            c.ExemptUsers.Remove(who);
            if (!limitUser) c.ExemptUsers.Add(who);
            c.Save();

            CreateTask("GameGuard", false, "/monitor");
            CreateTask("GameGuardEnforcer", true, "/enforce");
            Run(Sys("schtasks.exe"), "/run /tn GameGuardEnforcer");
            CreateShortcut();
            Log.Write(user, "安装 / 更新 游戏时间守护 " + Version);
        }

        /// <summary>在管理员权限下卸载</summary>
        public static void Uninstall(bool deleteData)
        {
            Run(Sys("schtasks.exe"), "/delete /tn GameGuard /f");
            Run(Sys("schtasks.exe"), "/delete /tn GameGuardEnforcer /f");
            KillOtherInstances();
            try { if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath); } catch { }
            if (deleteData) { try { Directory.Delete(Paths.DataDir, true); } catch { } }

            // 程序自己正在运行，删不掉自己：交给一个延迟执行的命令
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Sys("cmd.exe"),
                    "/c ping 127.0.0.1 -n 4 >nul & rmdir /s /q \"" + InstallDir + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
            }
            catch { }
        }
    }

    // 安装向导（家长双击下载的 exe 时出现）
    class SetupForm : Form
    {
        readonly RadioButton rbLimit, rbExempt;

        public SetupForm()
        {
            AutoScaleMode = AutoScaleMode.None;
            Text = "游戏时间守护 " + Installer.Version + " - 安装";
            Font = new Font("Microsoft YaHei UI", 10F);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            ClientSize = Dpi.Z(560, 440);

            Label title = new Label();
            title.Text = "⏰ 游戏时间守护";
            title.Font = new Font("Microsoft YaHei UI", 18F, FontStyle.Bold);
            title.ForeColor = Color.FromArgb(46, 120, 67);
            title.Location = Dpi.P(24, 18);
            title.Size = Dpi.Z(510, 44);
            Controls.Add(title);

            Label sub = new Label();
            sub.Text = "限制孩子在电脑上玩游戏的时间：按星期设置时长、到点前提醒、时间到自动关闭游戏。";
            sub.ForeColor = Color.DimGray;
            sub.Location = Dpi.P(26, 66);
            sub.Size = Dpi.Z(510, 48);
            Controls.Add(sub);

            if (Installer.IsInstalled)
            {
                Label inst = new Label();
                inst.Text = "这台电脑已经装过游戏时间守护。点“安装”会更新程序，原来的规则和家长密码都会保留。";
                inst.ForeColor = Color.FromArgb(180, 100, 0);
                inst.Location = Dpi.P(26, 116);
                inst.Size = Dpi.Z(510, 48);
                Controls.Add(inst);
            }

            GroupBox g = new GroupBox();
            g.Text = "孩子用哪个 Windows 账户玩游戏？";
            g.Location = Dpi.P(24, 170);
            g.Size = Dpi.Z(512, 130);
            Controls.Add(g);

            rbLimit = new RadioButton();
            rbLimit.Text = "就是现在登录的这个账户（" + Environment.UserName + "）\n—— 这个账户也要限制";
            rbLimit.Location = Dpi.P(18, 30);
            rbLimit.Size = Dpi.Z(480, 46);
            rbLimit.Checked = true;
            g.Controls.Add(rbLimit);

            rbExempt = new RadioButton();
            rbExempt.Text = "孩子有自己的账户 —— 现在这个是家长账户，不限制";
            rbExempt.Location = Dpi.P(18, 82);
            rbExempt.Size = Dpi.Z(480, 30);
            g.Controls.Add(rbExempt);

            Label note = new Label();
            note.Text = "点“安装”后 Windows 会询问是否允许更改，请点“是”。\n安装完成后会让你设置规则和家长密码。";
            note.ForeColor = Color.DimGray;
            note.Location = Dpi.P(26, 312);
            note.Size = Dpi.Z(510, 50);
            Controls.Add(note);

            Button ok = new Button();
            ok.Text = "安装";
            ok.Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold);
            ok.Location = Dpi.P(310, 380);
            ok.Size = Dpi.Z(110, 40);
            ok.Click += delegate { StartInstall(); };
            Controls.Add(ok);

            Button cancel = new Button();
            cancel.Text = "取消";
            cancel.Location = Dpi.P(428, 380);
            cancel.Size = Dpi.Z(108, 40);
            cancel.Click += delegate { Close(); };
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        void StartInstall()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath,
                    "/install " + (rbLimit.Checked ? "limit" : "exempt") + " \"" + Environment.UserName + "\"");
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                Process.Start(psi);
                Close();
            }
            catch (Win32Exception)
            {
                MessageBox.Show("需要点“是”允许安装才能继续。", "游戏时间守护", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }

    // ------------------------------------------------------------------
    //  入口
    // ------------------------------------------------------------------
    static class Program
    {
        static bool IsAdmin()
        {
            return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        }

        [STAThread]
        static void Main(string[] args)
        {
            try { Native.SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
            {
                Log.Write(Environment.UserName, "程序错误：" + e.Exception.Message);
            };

            string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";

            if (mode == "/install")
            {
                bool limit = args.Length > 1 && args[1].ToLowerInvariant() == "limit";
                string instUser = args.Length > 2 ? args[2] : Environment.UserName;
                if (!IsAdmin())
                {
                    MessageBox.Show("安装需要管理员权限。", "游戏时间守护", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                try
                {
                    Installer.Install(limit, instUser);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("安装没有完成：\n" + ex.Message, "游戏时间守护", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                Config ic = Config.Load();
                if (ic.HasPassword)
                {
                    // 更新安装：规则和家长密码都保留
                    MessageBox.Show("更新完成！原来的规则和家长密码都保留了。", "游戏时间守护",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Installer.Run(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), "/run /tn GameGuard");
                    return;
                }
                MessageBox.Show("安装完成！\n\n接下来请设置每天能玩多久，保存时会让你设置家长密码。\n\n" +
                    "以后打开设置：开始菜单 →“游戏时间守护 - 家长设置”，\n或者右键屏幕右下角的时钟图标。",
                    "游戏时间守护", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Application.Run(new SettingsForm(instUser));
                Installer.Run(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), "/run /tn GameGuard");
                return;
            }

            // 家长双击下载的 exe（不是装好的那份）：显示安装向导
            if (mode == "" && !Installer.RunningFromInstallDir)
            {
                Application.Run(new SetupForm());
                return;
            }

            if (mode == "/enforce")
            {
                Enforcer.Run(); // 以 SYSTEM 身份运行，没有界面
                return;
            }

            if (mode == "/init")
            {
                // 安装时调用：/init exempt = 安装者账户不受限制；/init limit = 安装者账户也要限制
                Directory.CreateDirectory(Paths.UsageDir);
                string how = args.Length > 1 ? args[1].ToLowerInvariant() : "exempt";
                string who = Environment.UserName.ToLowerInvariant();
                Config c = Config.Load();
                c.ExemptUsers.Remove(who);
                if (how == "exempt") c.ExemptUsers.Add(who);
                c.Save();
                return;
            }

            if (mode == "/settings")
            {
                string child = args.Length > 1 ? args[1] : "";
                if (!IsAdmin())
                {
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, "/settings \"" + child + "\"");
                        psi.Verb = "runas";
                        psi.UseShellExecute = true;
                        Process.Start(psi);
                    }
                    catch (Win32Exception) { }
                    return;
                }
                Config pc = Config.Load();
                if (pc.HasPassword)
                {
                    bool ok = false;
                    for (int i = 0; i < 3 && !ok; i++)
                    {
                        string pw = PasswordForm.Ask(i == 0 ? "请输入家长密码：" : "密码不对，请重新输入：", false);
                        if (pw == null) return;
                        ok = pc.CheckPassword(pw);
                    }
                    if (!ok)
                    {
                        Log.Write(string.IsNullOrEmpty(child) ? Environment.UserName : child, "家长设置：密码连续输错 3 次");
                        return;
                    }
                }
                Application.Run(new SettingsForm(child));
                return;
            }

            // 计划任务启动时带 /monitor 参数（静默）；用户自己双击时没有参数（要给出反应）
            bool silent = mode == "/monitor";
            string me = Environment.UserName;

            if (Config.Load().IsExempt(me))
            {
                if (silent) return;
                // 家长账户双击：直接打开家长设置
                if (MessageBox.Show("当前账户“" + me + "”是不受限制的家长账户，这里不会显示计时图标。\n\n" +
                    "要打开【家长设置】吗？\n\n（想看实际效果，请登录孩子的账户。）",
                    "游戏时间守护", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, "/settings");
                        psi.Verb = "runas";
                        psi.UseShellExecute = true;
                        Process.Start(psi);
                    }
                    catch (Win32Exception) { }
                }
                return;
            }

            if (DateTime.Now < Pause.Until(me))
            {
                if (!silent)
                {
                    if (MessageBox.Show("家长已暂停今天的限制（明天 0 点自动恢复）。\n\n要现在就恢复限制吗？",
                        "游戏时间守护", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes) return;
                    Pause.Set(me, DateTime.MinValue);
                }
                else return;
            }

            bool created;
            using (Mutex mutex = new Mutex(true, @"Local\GameGuard_Monitor_6c2f", out created))
            {
                if (!created)
                {
                    if (!silent)
                        MessageBox.Show("游戏时间守护已经在运行了。\n\n图标在屏幕右下角；如果看不到，点任务栏右边的 ^ 小箭头找一找（时钟样子的圆形图标）。",
                            "游戏时间守护", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.Run(new Monitor());
                GC.KeepAlive(mutex);
            }
        }
    }
}
