// Agent 额度小组件 · Windows 版
// 把 Claude / Gemini（Antigravity）/ ChatGPT（Codex）的剩余额度画成苹果电量风格的圆环，贴在桌面上。
//
// 单文件，用 Windows 自带的 .NET Framework 4 编译器（csc.exe）编译，不需要装 Visual Studio 或 Python。
// 只用 C# 5 语法，因为系统自带的 csc 只支持到 C# 5。
//
// 三个查询接口都是非官方的（没有公开文档），随时可能失效，失效时圆环显示“—”，程序不会崩。
//   Claude：读取 %USERPROFILE%\.claude\.credentials.json 里的登录令牌，查询 api.anthropic.com/api/oauth/usage
//   Codex ：读取 %USERPROFILE%\.codex\auth.json（或凭据管理器里的 Codex Auth），查询 chatgpt.com/backend-api/wham/usage
//   Gemini：找到本机正在运行的 Antigravity 本地服务，只连 127.0.0.1，不对外发请求
// 令牌只在内存里用，不写盘、不打印；只读不改，不刷新令牌。
//
// 数据格式和 Mac 版一样，放在 %USERPROFILE%\.agent-widget\，并同步一份到 iCloud 云盘\AgentWidget\ 给 iPhone 小组件用。

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace AgentWidget
{
    // ===================== 小型 JSON 读写（不依赖额外的库） =====================
    static class Json
    {
        public static object Parse(string s)
        {
            int i = 0;
            object v = Val(s, ref i);
            return v;
        }

        static void Ws(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        static bool Lit(string s, ref int i, string word)
        {
            if (s.Length - i >= word.Length && string.CompareOrdinal(s, i, word, 0, word.Length) == 0)
            {
                i += word.Length;
                return true;
            }
            return false;
        }

        static object Val(string s, ref int i)
        {
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("JSON 意外结束");
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++;
                Ws(s, ref i);
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Ws(s, ref i);
                    string k = Str(s, ref i);
                    Ws(s, ref i);
                    if (s[i] != ':') throw new FormatException("缺少冒号");
                    i++;
                    d[k] = Val(s, ref i);
                    Ws(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return d; }
                    throw new FormatException("缺少逗号");
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++;
                Ws(s, ref i);
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Val(s, ref i));
                    Ws(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return l; }
                    throw new FormatException("缺少逗号");
                }
            }
            if (c == '"') return Str(s, ref i);
            if (Lit(s, ref i, "true")) return true;
            if (Lit(s, ref i, "false")) return false;
            if (Lit(s, ref i, "null")) return null;
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (st == i) throw new FormatException("无法识别的字符");
            return double.Parse(s.Substring(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        static string Str(string s, ref int i)
        {
            if (s[i] != '"') throw new FormatException("缺少引号");
            i++;
            var sb = new StringBuilder();
            while (true)
            {
                char c = s[i++];
                if (c == '"') break;
                if (c != '\\') { sb.Append(c); continue; }
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
            return sb.ToString();
        }

        public static string Stringify(object o, bool sortKeys)
        {
            var sb = new StringBuilder();
            W(sb, o, sortKeys);
            return sb.ToString();
        }

        static void W(StringBuilder sb, object o, bool sortKeys)
        {
            if (o == null) { sb.Append("null"); return; }
            if (o is string) { Q(sb, (string)o); return; }
            if (o is bool) { sb.Append((bool)o ? "true" : "false"); return; }
            if (o is double || o is float || o is int || o is long || o is decimal)
            {
                double d = Convert.ToDouble(o, CultureInfo.InvariantCulture);
                sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            var dict = o as IDictionary<string, object>;
            if (dict != null)
            {
                sb.Append('{');
                IEnumerable<string> keys = dict.Keys;
                if (sortKeys) keys = keys.OrderBy(k => k, StringComparer.Ordinal);
                bool first = true;
                foreach (string k in keys)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Q(sb, k);
                    sb.Append(':');
                    W(sb, dict[k], sortKeys);
                }
                sb.Append('}');
                return;
            }
            var list = o as IEnumerable;
            if (list != null)
            {
                sb.Append('[');
                bool first = true;
                foreach (object x in list)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    W(sb, x, sortKeys);
                }
                sb.Append(']');
                return;
            }
            Q(sb, o.ToString());
        }

        static void Q(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u" + ((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // ---- 取值小工具 ----
        public static object Get(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v;
            return null;
        }

        public static double? Num(object o)
        {
            if (o is double) return (double)o;
            if (o is int) return (int)o;
            if (o is long) return (long)o;
            var s = o as string;
            double d;
            if (s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            return null;
        }

        public static string Str(object o)
        {
            return o as string;
        }
    }

    // ===================== 工具 =====================
    static class Util
    {
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static double Now()
        {
            return (DateTime.UtcNow - Epoch).TotalSeconds;
        }

        public static double? IsoToEpoch(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            s = Regex.Replace(s, @"\.(\d{7})\d+", ".$1");   // 小数秒太长会解析失败
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
                return (dto.UtcDateTime - Epoch).TotalSeconds;
            return null;
        }

        public static string Countdown(double? t)
        {
            if (t == null) return "";
            int s = (int)Math.Floor(t.Value - Now());
            if (s <= 0) return "已重置";
            int h = s / 3600, m = (s % 3600) / 60;
            if (h >= 24) return (h / 24) + "天" + (h % 24) + "时后";
            if (h > 0) return h + "时" + m + "分后";
            return m + "分后";
        }

        public static string RunProcess(string exe, string args, string stdin, int timeoutMs, out int exitCode)
        {
            exitCode = -1;
            var psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = stdin != null;
            psi.StandardOutputEncoding = Encoding.UTF8;
            using (var p = Process.Start(psi))
            {
                if (stdin != null)
                {
                    p.StandardInput.Write(stdin);
                    p.StandardInput.Close();
                }
                var outTask = p.StandardOutput.ReadToEndAsync();
                p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    return null;
                }
                exitCode = p.ExitCode;
                return outTask.Result;
            }
        }
    }

    // ===================== 数据文件 =====================
    static class Store
    {
        public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static readonly string Dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");

        public static Dictionary<string, object> Load(string name)
        {
            try
            {
                var d = Json.Parse(File.ReadAllText(Path.Combine(Dir, name), Encoding.UTF8)) as Dictionary<string, object>;
                if (d != null) return d;
            }
            catch { }
            return new Dictionary<string, object>();
        }

        // 原子写入，避免小组件读到写了一半的文件
        public static void Save(string name, object o)
        {
            Directory.CreateDirectory(Dir);
            WriteAtomic(Path.Combine(Dir, name), Json.Stringify(o, false));
        }

        public static void WriteAtomic(string path, string text)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
        }

        static object Strip(object o)
        {
            var d = o as Dictionary<string, object>;
            if (d == null) return o;
            var r = new Dictionary<string, object>();
            foreach (var kv in d)
                if (kv.Key != "updated" && kv.Key != "reset_in_seconds" && kv.Key != "source") r[kv.Key] = Strip(kv.Value);
            return r;
        }

        // 同步一份到 iCloud 云盘（装了 iCloud for Windows 才有这个文件夹），给 iPhone 小组件用。只在数据变化时写
        //   iCloud 云盘\AgentWidget\                       iPhone 上用 Scriptable 的“文件书签”指向这里
        //   iCloud 云盘\iCloud~dk~simonbs~Scriptable\     Scriptable 自己的文件夹（有就顺便写一份）
        public static void SyncICloud()
        {
            string root = Path.Combine(Home, "iCloudDrive");
            if (!Directory.Exists(root)) return;
            var combined = new Dictionary<string, object>();
            combined["claude"] = Load("claude.json");
            combined["gemini"] = Load("gemini.json");
            combined["codex"] = Load("codex.json");
            var targets = new List<string>();
            try
            {
                string dir = Path.Combine(root, "AgentWidget");
                Directory.CreateDirectory(dir);
                targets.Add(dir);
            }
            catch { }
            string scriptable = Path.Combine(root, "iCloud~dk~simonbs~Scriptable");
            if (Directory.Exists(scriptable)) targets.Add(scriptable);
            foreach (string dir in targets)
            {
                try
                {
                    string target = Path.Combine(dir, "agent-usage.json");
                    try
                    {
                        var old = Json.Parse(File.ReadAllText(target, Encoding.UTF8));
                        if (Json.Stringify(Strip(old), true) == Json.Stringify(Strip(combined), true)) continue;
                    }
                    catch { }
                    WriteAtomic(target, Json.Stringify(combined, false));
                }
                catch { }
            }
        }
    }

    // ===================== 凭据管理器（Codex 设成存系统钥匙串时用） =====================
    static class CredStore
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public IntPtr TargetName;
            public IntPtr Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public IntPtr TargetAlias;
            public IntPtr UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CredEnumerate(string filter, int flags, out int count, out IntPtr credentials);

        [DllImport("advapi32.dll")]
        static extern void CredFree(IntPtr buffer);

        public static List<string> Find(string filter)
        {
            var res = new List<string>();
            int n;
            IntPtr p;
            if (!CredEnumerate(filter, 0, out n, out p)) return res;
            try
            {
                for (int i = 0; i < n; i++)
                {
                    IntPtr cp = Marshal.ReadIntPtr(p, i * IntPtr.Size);
                    var c = (CREDENTIAL)Marshal.PtrToStructure(cp, typeof(CREDENTIAL));
                    if (c.CredentialBlobSize <= 0 || c.CredentialBlob == IntPtr.Zero) continue;
                    var b = new byte[c.CredentialBlobSize];
                    Marshal.Copy(c.CredentialBlob, b, 0, b.Length);
                    bool utf16 = b.Length >= 2 && b[1] == 0;
                    res.Add(utf16 ? Encoding.Unicode.GetString(b) : Encoding.UTF8.GetString(b));
                }
            }
            finally
            {
                CredFree(p);
            }
            return res;
        }
    }

    // ===================== 查询额度 =====================
    class Fetcher
    {
        const double ClaudeInterval = 120;   // Claude 接口每 2 分钟最多查一次（太频繁会被限流）
        const double GeminiInterval = 60;    // 本地服务每分钟最多查一次
        const double CodexInterval = 120;    // ChatGPT 接口每 2 分钟最多查一次
        const double Backoff = 600;          // 出错（如 429 / 401）后等 10 分钟再试

        public static bool Debug;
        public static readonly string LogPath = Path.Combine(Store.Dir, "debug.log");

        readonly Dictionary<string, double> last = new Dictionary<string, double>();
        readonly Dictionary<string, double> next = new Dictionary<string, double>();
        readonly object gate = new object();
        bool running;
        LocalConn agConn;

        static Fetcher()
        {
            // .NET Framework 默认可能不开 TLS 1.2
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            // 本地 Antigravity 服务用的是自签名证书：只对 127.0.0.1 放行，其他地址照常校验
            ServicePointManager.ServerCertificateValidationCallback = delegate (object sender, System.Security.Cryptography.X509Certificates.X509Certificate cert, System.Security.Cryptography.X509Certificates.X509Chain chain, SslPolicyErrors errors)
            {
                if (errors == SslPolicyErrors.None) return true;
                var req = sender as HttpWebRequest;
                return req != null && req.RequestUri.Host == "127.0.0.1";
            };
        }

        public static void Log(string s)
        {
            if (!Debug) return;
            try
            {
                Directory.CreateDirectory(Store.Dir);
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss") + "  " + s + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        public void Run(bool force)
        {
            lock (gate)
            {
                if (running) return;
                running = true;
            }
            try
            {
                if (force) { last.Clear(); next.Clear(); }
                if (Due("claude", ClaudeInterval)) Safe("claude", FetchClaude);
                if (Due("gemini", GeminiInterval)) Safe("gemini", FetchGemini);
                if (Due("codex", CodexInterval)) Safe("codex", FetchCodex);
                Store.SyncICloud();
            }
            finally
            {
                lock (gate) running = false;
            }
        }

        bool Due(string key, double interval)
        {
            double now = Util.Now(), n, l;
            next.TryGetValue(key, out n);
            last.TryGetValue(key, out l);
            if (now >= n && now - l >= interval)
            {
                last[key] = now;
                return true;
            }
            return false;
        }

        static void Safe(string name, Action a)
        {
            try { a(); }
            catch (Exception e) { Log(name + ": " + e.GetType().Name + " " + e.Message); }
        }

        static string HttpGet(string url, Dictionary<string, string> headers, out int code)
        {
            code = 0;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 10000;
            req.ReadWriteTimeout = 10000;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            foreach (var kv in headers)
            {
                if (kv.Key == "User-Agent") req.UserAgent = kv.Value;
                else if (kv.Key == "Accept") req.Accept = kv.Value;
                else req.Headers[kv.Key] = kv.Value;
            }
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    code = (int)resp.StatusCode;
                    return sr.ReadToEnd();
                }
            }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                if (r != null)
                {
                    code = (int)r.StatusCode;
                    r.Close();
                }
                else
                {
                    Log("  " + e.Status + " " + e.Message);
                }
                return null;
            }
        }

        // ---------------- Claude ----------------
        static string ClaudeToken()
        {
            string dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Store.Home, ".claude");
            try
            {
                var o = Json.Parse(File.ReadAllText(Path.Combine(dir, ".credentials.json"), Encoding.UTF8));
                return Json.Str(Json.Get(Json.Get(o, "claudeAiOauth"), "accessToken"));
            }
            catch
            {
                return null;
            }
        }

        static object ClaudeWindow(object w)
        {
            var used = Json.Num(Json.Get(w, "utilization"));
            if (used == null) return null;
            var d = new Dictionary<string, object>();
            d["used_percentage"] = used.Value;
            d["resets_at"] = Util.IsoToEpoch(Json.Str(Json.Get(w, "resets_at")));
            return d;
        }

        void FetchClaude()
        {
            string token = ClaudeToken();
            if (token == null) { Log("claude: 没有找到登录令牌（.claude\\.credentials.json）"); return; }
            var h = new Dictionary<string, string>();
            h["Authorization"] = "Bearer " + token;
            h["anthropic-beta"] = "oauth-2025-04-20";
            h["User-Agent"] = "agent-widget";
            int code;
            string body = HttpGet("https://api.anthropic.com/api/oauth/usage", h, out code);
            if (body == null)
            {
                Log("claude: http " + code + (code == 401 ? "（令牌过期：打开一次 Claude Code 就会续上）" : ""));
                if (code > 0) next["claude"] = Util.Now() + Backoff;
                return;
            }
            var data = Json.Parse(body);
            object five = ClaudeWindow(Json.Get(data, "five_hour"));
            object seven = ClaudeWindow(Json.Get(data, "seven_day"));
            if (five == null && seven == null) { Log("claude: 返回里没有额度数据"); return; }
            var old = Store.Load("claude.json");
            var o = new Dictionary<string, object>();
            o["updated"] = Util.Now();
            o["source"] = "api";
            o["model"] = Json.Get(old, "model");
            o["five_hour"] = five ?? Json.Get(old, "five_hour");
            o["seven_day"] = seven ?? Json.Get(old, "seven_day");
            Store.Save("claude.json", o);
            Log("claude: ok");
        }

        // ---------------- Codex（ChatGPT） ----------------
        static string[] CodexFromBlob(object d)
        {
            var t = Json.Get(d, "tokens");
            string tok = Json.Str(Json.Get(t, "access_token")) ?? Json.Str(Json.Get(t, "accessToken"));
            if (tok == null) return null;
            return new string[] { tok, Json.Str(Json.Get(t, "account_id")) ?? Json.Str(Json.Get(t, "accountId")) };
        }

        static string[] CodexAuth()
        {
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrEmpty(home)) home = Path.Combine(Store.Home, ".codex");
            try
            {
                var r = CodexFromBlob(Json.Parse(File.ReadAllText(Path.Combine(home, "auth.json"), Encoding.UTF8)));
                if (r != null) return r;
            }
            catch { }
            try
            {
                foreach (string blob in CredStore.Find("*Codex Auth*"))
                {
                    try
                    {
                        var r = CodexFromBlob(Json.Parse(blob));
                        if (r != null) return r;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        void FetchCodex()
        {
            var auth = CodexAuth();
            if (auth == null) { Log("codex: 没有登录 Codex"); return; }
            var h = new Dictionary<string, string>();
            h["Authorization"] = "Bearer " + auth[0];
            h["User-Agent"] = "codex-cli";
            h["Accept"] = "application/json";
            if (auth[1] != null) h["ChatGPT-Account-Id"] = auth[1];
            int code;
            string body = HttpGet("https://chatgpt.com/backend-api/wham/usage", h, out code);
            if (body == null)
            {
                Log("codex: http " + code + (code == 401 ? "（令牌过期：打开一次 Codex 就会续上）" : ""));
                if (code > 0) next["codex"] = Util.Now() + Backoff;
                return;
            }
            var data = Json.Parse(body);
            if (Debug) Store.Save("codex_last_payload.json", data);
            var rl = Json.Get(data, "rate_limit");
            var o = new Dictionary<string, object>();
            o["updated"] = Util.Now();
            o["source"] = "api";
            o["plan"] = Json.Get(data, "plan_type");
            int found = 0;
            // 按窗口长度归类：一天以内算“5 小时”，更长的算“每周”。免费账号可能只有其中一个窗口
            foreach (string key in new string[] { "primary_window", "secondary_window" })
            {
                var w = Json.Get(rl, key);
                var used = Json.Num(Json.Get(w, "used_percent"));
                if (used == null) continue;
                double secs = Json.Num(Json.Get(w, "limit_window_seconds")) ?? 0;
                double? reset = Json.Num(Json.Get(w, "reset_at"));
                if (reset == null)
                {
                    var after = Json.Num(Json.Get(w, "reset_after_seconds"));
                    if (after != null) reset = Util.Now() + after.Value;
                }
                if (reset != null && reset.Value > 1e12) reset = reset.Value / 1000;
                var win = new Dictionary<string, object>();
                win["used_percentage"] = used.Value;
                win["resets_at"] = reset;
                win["window_seconds"] = secs;
                o[secs > 0 && secs <= 86400 ? "five_hour" : "weekly"] = win;
                found++;
            }
            if (found == 0) { Log("codex: 返回里没有 rate_limit"); return; }
            Store.Save("codex.json", o);
            Log("codex: ok, plan " + Json.Get(data, "plan_type"));
        }

        // ---------------- Gemini（Antigravity 本地服务） ----------------
        class LocalConn
        {
            public int Port;
            public bool Tls;
            public string Token;
        }

        class Candidate
        {
            public int Pid;
            public bool Hub;
            public List<string> Tokens = new List<string>();
            public List<int> Ports = new List<int>();
        }

        const string Svc = "/exa.language_server_pb.LanguageServerService/";
        const string Meta = "{\"metadata\":{\"ideName\":\"antigravity\",\"extensionName\":\"antigravity\",\"locale\":\"en\",\"ideVersion\":\"unknown\"}}";

        static bool Alive(int pid)
        {
            try { Process.GetProcessById(pid); return true; }
            catch { return false; }
        }

        // 新版 Antigravity 会把本地服务的端口和令牌写在 %USERPROFILE%\.gemini\antigravity\daemon\hub_<端口>.json
        static List<Candidate> HubCandidates()
        {
            var res = new List<Candidate>();
            string dir = Path.Combine(Path.Combine(Path.Combine(Store.Home, ".gemini"), "antigravity"), "daemon");
            if (!Directory.Exists(dir)) return res;
            var files = new DirectoryInfo(dir).GetFiles("hub_*.json").OrderByDescending(f => f.LastWriteTimeUtc);
            foreach (var f in files)
            {
                var m = Regex.Match(f.Name, @"hub_(\d+)\.json$");
                if (!m.Success) continue;
                try
                {
                    var d = Json.Parse(File.ReadAllText(f.FullName, Encoding.UTF8));
                    string token = Json.Str(Json.Get(d, "csrfToken"));
                    int pid = (int)(Json.Num(Json.Get(d, "pid")) ?? 0);
                    if (token == null || (pid > 0 && !Alive(pid))) continue;
                    var c = new Candidate();
                    c.Pid = pid;
                    c.Hub = true;
                    c.Tokens.Add(token);
                    c.Ports.Add(int.Parse(m.Groups[1].Value));
                    res.Add(c);
                }
                catch { }
            }
            Log("gemini: hub 文件 " + res.Count + " 个");
            return res;
        }

        // 找 Antigravity 的语言服务进程（Windows 上叫 language_server_windows_x64.exe），从命令行参数里取端口和令牌
        static List<Candidate> ProcessCandidates()
        {
            var res = new List<Candidate>();
            using (var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name LIKE 'language_server%' OR Name LIKE 'agy%'"))
            {
                foreach (ManagementObject mo in searcher.Get())
                {
                    string cmd = mo["CommandLine"] as string;
                    if (string.IsNullOrEmpty(cmd)) continue;
                    string low = cmd.ToLowerInvariant();
                    bool isHub = Regex.IsMatch(cmd, @"(^|\s)--hub(\s|=|$)");
                    if (!low.Contains("antigravity") && !isHub) continue;   // 排除 Windsurf 等同名进程
                    var c = new Candidate();
                    c.Pid = Convert.ToInt32(mo["ProcessId"]);
                    c.Hub = isHub;
                    foreach (Match m in Regex.Matches(cmd, @"--(?:csrf_token|extension_server_csrf_token)[=\s]+""?([A-Za-z0-9-]+)"))
                        if (!c.Tokens.Contains(m.Groups[1].Value)) c.Tokens.Add(m.Groups[1].Value);
                    var hubPort = Regex.Match(cmd, @"--hub-port[=\s]+(\d+)");
                    if (c.Tokens.Count == 0 && hubPort.Success)
                    {
                        try
                        {
                            string f = Path.Combine(Path.Combine(Path.Combine(Path.Combine(Store.Home, ".gemini"), "antigravity"), "daemon"), "hub_" + hubPort.Groups[1].Value + ".json");
                            string t = Json.Str(Json.Get(Json.Parse(File.ReadAllText(f, Encoding.UTF8)), "csrfToken"));
                            if (t != null) c.Tokens.Add(t);
                        }
                        catch { }
                    }
                    if (c.Tokens.Count == 0) continue;
                    foreach (Match m in Regex.Matches(cmd, @"--(?:extension_server_port|https_server_port|http_server_port|hub-port|server_port)[=\s]+(\d+)"))
                    {
                        int port = int.Parse(m.Groups[1].Value);
                        if (port > 0 && !c.Ports.Contains(port)) c.Ports.Add(port);
                    }
                    res.Add(c);
                }
            }
            Log("gemini: 进程 " + res.Count + " 个");
            return res;
        }

        // 用 netstat 找每个进程正在监听的端口（只看“外部地址”是 :0 的行，不依赖系统语言）
        static Dictionary<int, List<int>> ListeningPorts()
        {
            var res = new Dictionary<int, List<int>>();
            int code;
            string outp = Util.RunProcess("netstat.exe", "-ano -p TCP", null, 5000, out code);
            if (outp == null) return res;
            foreach (string line in outp.Split('\n'))
            {
                var t = line.Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (t.Length < 5 || !t[0].StartsWith("TCP", StringComparison.OrdinalIgnoreCase)) continue;
                if (!t[2].EndsWith(":0")) continue;
                int pid, port;
                string local = t[1];
                if (!int.TryParse(t[t.Length - 1], out pid)) continue;
                if (!int.TryParse(local.Substring(local.LastIndexOf(':') + 1), out port)) continue;
                List<int> l;
                if (!res.TryGetValue(pid, out l)) { l = new List<int>(); res[pid] = l; }
                if (!l.Contains(port)) l.Add(port);
            }
            return res;
        }

        static string PostLocal(LocalConn c, string method)
        {
            string url = (c.Tls ? "https" : "http") + "://127.0.0.1:" + c.Port + Svc + method;
            if (!c.Tls)
            {
                // 明文端口只接受 HTTP/2，.NET Framework 不支持，交给 Windows 自带的 curl
                string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
                if (!File.Exists(curl)) return null;
                string headers = "Content-Type: application/json\nConnect-Protocol-Version: 1\nX-Codeium-Csrf-Token: " + c.Token + "\n";
                string args = "-sS --http2-prior-knowledge --max-time 5 -X POST -H @- --data-binary \"" + Meta.Replace("\"", "\\\"") + "\" -w \"\\n%{http_code}\" " + url;
                int exit;
                string outp = Util.RunProcess(curl, args, headers, 8000, out exit);
                if (outp == null || exit != 0) return null;
                int nl = outp.LastIndexOf('\n');
                if (nl < 0 || outp.Substring(nl + 1).Trim() != "200") return null;
                return outp.Substring(0, nl);
            }
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.Proxy = null;
            req.Timeout = 5000;
            req.ReadWriteTimeout = 5000;
            req.ContentType = "application/json";
            req.Headers["Connect-Protocol-Version"] = "1";
            req.Headers["X-Codeium-Csrf-Token"] = c.Token;
            byte[] body = Encoding.UTF8.GetBytes(Meta);
            req.ContentLength = body.Length;
            try
            {
                using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch (WebException e)
            {
                if (e.Response != null) e.Response.Close();
                return null;
            }
        }

        static Dictionary<string, object> ParseSummary(object data)
        {
            var quota = new Dictionary<string, object>();
            var groups = Json.Get(Json.Get(data, "response"), "groups") as List<object>;
            if (groups == null) return quota;
            foreach (object g in groups)
            {
                var buckets = Json.Get(g, "buckets") as List<object>;
                if (buckets == null) continue;
                foreach (object b in buckets)
                {
                    string id = Json.Str(Json.Get(b, "bucketId")) ?? Json.Str(Json.Get(b, "bucket_id"));
                    if (id == null) continue;
                    string reset = Json.Str(Json.Get(b, "resetTime")) ?? Json.Str(Json.Get(b, "reset_time")) ?? "";
                    double? frac = Json.Num(Json.Get(b, "remainingFraction")) ?? Json.Num(Json.Get(b, "remaining_fraction"));
                    double? ts = Util.IsoToEpoch(reset);
                    if (frac == null) frac = ts != null && ts.Value > 0 ? 0.0 : 1.0;   // proto3 省略了 0：有重置时间 = 用完了
                    var e = new Dictionary<string, object>();
                    e["remaining_fraction"] = frac.Value;
                    if (reset != "") e["reset_time"] = reset;
                    if (ts != null) e["reset_epoch"] = ts.Value;
                    quota[id] = e;
                }
            }
            return quota;
        }

        static Dictionary<string, object> TryConn(LocalConn c)
        {
            string body = PostLocal(c, "RetrieveUserQuotaSummary");
            if (body == null) return null;
            var q = ParseSummary(Json.Parse(body));
            return q.Count > 0 ? q : null;
        }

        void FetchGemini()
        {
            Dictionary<string, object> quota = null;
            if (agConn != null)
            {
                quota = TryConn(agConn);
                if (quota == null) agConn = null;
            }
            if (quota == null)
            {
                var cands = new List<Candidate>();
                try { cands.AddRange(HubCandidates()); } catch (Exception e) { Log("gemini: 读 hub 文件出错 " + e.Message); }
                try { cands.AddRange(ProcessCandidates()); } catch (Exception e) { Log("gemini: 查进程出错 " + e.Message); }
                Dictionary<int, List<int>> listening = null;
                foreach (var c in cands)
                {
                    var ports = new List<int>(c.Ports);
                    if (c.Pid > 0)
                    {
                        if (listening == null) listening = ListeningPorts();
                        List<int> l;
                        if (listening.TryGetValue(c.Pid, out l))
                            foreach (int p in l) if (!ports.Contains(p)) ports.Add(p);
                    }
                    foreach (int port in ports)
                    {
                        foreach (string token in c.Tokens)
                        {
                            foreach (bool tls in (c.Hub ? new bool[] { false, true } : new bool[] { true, false }))
                            {
                                var conn = new LocalConn();
                                conn.Port = port;
                                conn.Tls = tls;
                                conn.Token = token;
                                var q = TryConn(conn);
                                Log("gemini: pid " + c.Pid + " 端口 " + port + (tls ? " https" : " http") + (q != null ? " -> ok" : " -> 不行"));
                                if (q != null) { quota = q; agConn = conn; break; }
                            }
                            if (quota != null) break;
                        }
                        if (quota != null) break;
                    }
                    if (quota != null) break;
                }
            }
            if (quota == null) { Log("gemini: 没找到 Antigravity 本地服务（Antigravity 要开着）"); return; }
            var o = new Dictionary<string, object>();
            o["updated"] = Util.Now();
            o["source"] = "local";
            o["model"] = Json.Get(Store.Load("gemini.json"), "model");
            o["quota"] = quota;
            Store.Save("gemini.json", o);
            Log("gemini: ok, " + string.Join(", ", quota.Keys.ToArray()));
        }
    }

    // ===================== 圆环数据（逻辑同 Mac 版） =====================
    class Ring
    {
        public string Id, Label, Sub, Icon;
        public double? Pct;   // 剩余百分比，null = 还没有数据
        public Color Color;

        public Ring(string id, string label, string icon, double? pct, Color color, string sub)
        {
            Id = id; Label = label; Icon = icon; Pct = pct; Color = color; Sub = sub;
        }
    }

    static class Model
    {
        public static readonly Color Clay = Color.FromArgb(217, 120, 87);
        public static readonly Color GeminiBlue = Color.FromArgb(77, 140, 245);
        public static readonly Color CodexSilver = Color.FromArgb(219, 224, 235);
        public static readonly Color Green = Color.FromArgb(48, 209, 89);
        public static readonly Color LowRed = Color.FromArgb(255, 69, 59);

        static Ring ClaudeRing(Dictionary<string, object> c, string key, string label)
        {
            var w = Json.Get(c, key);
            double? reset = Json.Num(Json.Get(w, "resets_at"));
            double? used = Json.Num(Json.Get(w, "used_percentage"));
            double? pct = null;
            if (used != null) pct = (reset ?? double.MaxValue) < Util.Now() ? 100 : Math.Max(0, 100 - used.Value);
            return new Ring("c-" + key, label, "claude", pct, Clay, Util.Countdown(reset));
        }

        static Ring GeminiRing(Dictionary<string, object> g, string[] match, string label, string id)
        {
            var quota = Json.Get(g, "quota") as Dictionary<string, object>;
            double updated = Json.Num(Json.Get(g, "updated")) ?? 0;
            double? pct = null, reset = null;
            if (quota != null)
            {
                var keys = quota.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                string pick = keys.FirstOrDefault(k => k.ToLowerInvariant().Contains("gemini") && match.Any(m => k.ToLowerInvariant().Contains(m)))
                    ?? keys.FirstOrDefault(k => match.Any(m => k.ToLowerInvariant().Contains(m)));
                if (pick != null)
                {
                    var b = quota[pick];
                    var f = Json.Num(Json.Get(b, "remaining_fraction"));
                    if (f != null) pct = f.Value * 100;
                    reset = Json.Num(Json.Get(b, "reset_epoch"))
                        ?? Util.IsoToEpoch(Json.Str(Json.Get(b, "reset_time")));
                    if (reset == null)
                    {
                        var r = Json.Num(Json.Get(b, "reset_in_seconds"));
                        if (r != null) reset = updated + r.Value;
                    }
                    // 本地服务偶尔给出已经过去的重置时间，这时以剩余比例为准，只是不显示倒计时
                    if (reset != null && reset.Value < Util.Now()) reset = null;
                }
            }
            return new Ring(id, label, "gemini", pct, GeminiBlue, Util.Countdown(reset));
        }

        static Ring CodexRing(Dictionary<string, object> x, string key, string label)
        {
            var w = Json.Get(x, key);
            double? used = Json.Num(Json.Get(w, "used_percentage"));
            if (used == null) return null;
            double? reset = Json.Num(Json.Get(w, "resets_at"));
            double pct = (reset ?? double.MaxValue) < Util.Now() ? 100 : Math.Max(0, 100 - used.Value);
            return new Ring("x-" + key, label, "codex", pct, CodexSilver, Util.Countdown(reset));
        }

        // 显示哪几家：%USERPROFILE%\.agent-widget\config.json 写 {"show": ["pc", "claude", "codex"]} 可以手动指定（按写的顺序）；
        // 没有这个文件就自动：哪家有数据显示哪家，再加上电脑电量。一家数据都没有（刚装好）就三家都显示“—”。
        public static List<Ring> Build()
        {
            var claudeData = Store.Load("claude.json");
            var geminiData = Store.Load("gemini.json");
            var codexData = Store.Load("codex.json");

            var claude = new List<Ring> { ClaudeRing(claudeData, "five_hour", "Claude 5h"), ClaudeRing(claudeData, "seven_day", "Claude 7天") };
            var gemini = new List<Ring> {
                GeminiRing(geminiData, new[] { "5h", "five" }, "Gemini 5h", "g-5h"),
                GeminiRing(geminiData, new[] { "week", "7d" }, "Gemini 周", "g-week") };
            var codexReal = new List<Ring> { CodexRing(codexData, "five_hour", "Codex 5h"), CodexRing(codexData, "weekly", "Codex 周") }
                .Where(r => r != null).ToList();
            var codex = codexReal.Count > 0 ? codexReal : new List<Ring> {
                new Ring("x-five_hour", "Codex 5h", "codex", null, CodexSilver, ""),
                new Ring("x-weekly", "Codex 周", "codex", null, CodexSilver, "") };

            var groups = new Dictionary<string, List<Ring>>();
            groups["claude"] = claude;
            groups["gemini"] = gemini;
            groups["codex"] = codex;
            var has = new Dictionary<string, bool>();
            has["claude"] = claude.Any(r => r.Pct != null);
            has["gemini"] = gemini.Any(r => r.Pct != null);
            has["codex"] = codexReal.Count > 0;
            var all = new[] { "claude", "gemini", "codex" };

            var want = new List<string>();
            var show = Json.Get(Store.Load("config.json"), "show") as List<object>;
            if (show != null) foreach (object s in show) if (s is string) want.Add(((string)s).ToLowerInvariant());
            var order = want.Where(k => groups.ContainsKey(k)).ToList();
            bool showPc = want.Contains("pc") || want.Contains("mac") || want.Contains("device");
            if (order.Count == 0 && !showPc)
            {
                showPc = true;
                order = all.Where(k => has[k]).ToList();
                if (order.Count == 0) order = all.ToList();
            }

            var rings = new List<Ring>();
            if (showPc)
            {
                try
                {
                    var ps = SystemInformation.PowerStatus;
                    bool noBattery = (ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) != 0;
                    if (!noBattery)   // 台式机没有电池，就不显示电量环
                    {
                        bool onAC = ps.PowerLineStatus == PowerLineStatus.Online;
                        double? bat = ps.BatteryLifePercent <= 1 ? (double?)(ps.BatteryLifePercent * 100) : null;
                        rings.Add(new Ring("pc", "电脑", onAC ? "bolt" : "pc", bat, Green, onAC ? "充电中" : ""));
                    }
                }
                catch { }   // 读不到电池信息就不显示电量环
            }
            foreach (string k in order) rings.AddRange(groups[k]);
            return rings;
        }

        public static List<Ring> Demo()
        {
            double now = Util.Now();
            return new List<Ring> {
                new Ring("pc", "电脑", "bolt", 91, Green, "充电中"),
                new Ring("c-five_hour", "Claude 5h", "claude", 82, Clay, Util.Countdown(now + 17 * 60)),
                new Ring("c-seven_day", "Claude 7天", "claude", 18, Clay, Util.Countdown(now + 3 * 86400 + 10 * 3600)),
                new Ring("g-5h", "Gemini 5h", "gemini", 100, GeminiBlue, Util.Countdown(now + 4 * 3600 + 59 * 60)),
                new Ring("g-week", "Gemini 周", "gemini", 58, GeminiBlue, Util.Countdown(now + 2 * 86400 + 4 * 3600)),
                new Ring("x-five_hour", "Codex 5h", "codex", 65, CodexSilver, Util.Countdown(now + 2 * 3600 + 9 * 60)),
                new Ring("x-weekly", "Codex 周", "codex", 12, CodexSilver, Util.Countdown(now + 2 * 86400 + 23 * 3600)),
            };
        }
    }

    // ===================== 画图（尺寸和 Mac 版一致） =====================
    static class Renderer
    {
        const float ColW = 64, Gap = 8, PadX = 16, PadY = 16, RingD = 54, LineW = 6, Radius = 24;
        static string fontName;

        static string FontName()
        {
            if (fontName != null) return fontName;
            var names = new HashSet<string>(FontFamily.Families.Select(f => f.Name));
            foreach (string n in new[] { "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI", "PingFang SC", "Noto Sans CJK SC", "DejaVu Sans" })
                if (names.Contains(n)) { fontName = n; return n; }
            fontName = FontFamily.GenericSansSerif.Name;
            return fontName;
        }

        static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static SizeF LogicalSize(List<Ring> rings)
        {
            int n = Math.Max(1, rings.Count);
            bool sep = rings.Count > 1 && rings[0].Id == "pc";
            float w = PadX * 2 + n * ColW + (n - 1) * Gap + (sep ? Gap + 0.5f : 0);
            float h = PadY * 2 + RingD + 4 + 20 + 2 + 14 + 1 + 12;
            return new SizeF(w, h);
        }

        public static Bitmap Render(List<Ring> rings, float scale)
        {
            SizeF size = LogicalSize(rings);
            var bmp = new Bitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale), PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;   // 透明背景上不能用 ClearType
                g.ScaleTransform(scale, scale);

                var bg = new RectangleF(0.5f, 0.5f, size.Width - 1, size.Height - 1);
                using (var path = RoundRect(bg, Radius))
                {
                    using (var b = new SolidBrush(Color.FromArgb(240, 28, 28, 28))) g.FillPath(b, path);
                    using (var p = new Pen(Color.FromArgb(22, 255, 255, 255), 1)) g.DrawPath(p, path);
                }

                string fn = FontName();
                using (var fPct = new Font(fn, 16, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fLabel = new Font(fn, 10, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var fSub = new Font(fn, 9, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Near;
                    sf.Trimming = StringTrimming.EllipsisCharacter;
                    sf.FormatFlags = StringFormatFlags.NoWrap;

                    float x = PadX;
                    for (int i = 0; i < rings.Count; i++)
                    {
                        var r = rings[i];
                        float cx = x + ColW / 2, cy = PadY + RingD / 2;
                        float rad = (RingD - LineW) / 2;
                        var rect = new RectangleF(cx - rad, cy - rad, rad * 2, rad * 2);
                        using (var track = new Pen(Color.FromArgb(33, 255, 255, 255), LineW)) g.DrawEllipse(track, rect);
                        if (r.Pct != null && r.Pct.Value > 0.2)
                        {
                            Color tint = r.Pct.Value <= 20 ? Model.LowRed : r.Color;
                            using (var pen = new Pen(tint, LineW))
                            {
                                pen.StartCap = LineCap.Round;
                                pen.EndCap = LineCap.Round;
                                float sweep = (float)Math.Min(359.99, 360 * r.Pct.Value / 100);
                                g.DrawArc(pen, rect, -90, sweep);
                            }
                        }
                        DrawIcon(g, r.Icon, cx, cy);

                        float ty = PadY + RingD + 4;
                        string pctText = r.Pct == null ? "—" : ((int)Math.Round(r.Pct.Value)) + "%";
                        using (var b = new SolidBrush(Color.White)) g.DrawString(pctText, fPct, b, new RectangleF(x - 2, ty, ColW + 4, 22), sf);
                        ty += 22;
                        using (var b = new SolidBrush(Color.FromArgb(158, 255, 255, 255))) g.DrawString(r.Label, fLabel, b, new RectangleF(x - 2, ty, ColW + 4, 14), sf);
                        ty += 15;
                        using (var b = new SolidBrush(Color.FromArgb(107, 255, 255, 255))) g.DrawString(r.Sub ?? "", fSub, b, new RectangleF(x - 2, ty, ColW + 4, 13), sf);

                        x += ColW + Gap;
                        if (i == 0 && r.Id == "pc" && rings.Count > 1)
                        {
                            float sh = 70, sy = PadY + (size.Height - PadY * 2 - sh) / 2;
                            using (var b = new SolidBrush(Color.FromArgb(26, 255, 255, 255))) g.FillRectangle(b, x, sy, 0.6f, sh);
                            x += 0.5f + Gap;
                        }
                    }
                }
            }
            return bmp;
        }

        // 图标全部用线条画，不依赖系统字体里有没有这个符号
        public const int TaskbarSlotWidth = 106;

        public static Bitmap RenderTaskbar(List<Ring> rings, Rectangle area, float scale)
        {
            var bitmap = new Bitmap(Math.Max(1, area.Width), Math.Max(1, area.Height), PixelFormat.Format32bppArgb);
            if (area.IsEmpty || rings.Count == 0) return bitmap;
            using (var g = Graphics.FromImage(bitmap))
            using (var font = new FontFamily(FontName()))
            using (var format = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            using (var outline = new Pen(Color.FromArgb(230, 19, 24, 33), 2.2f) { LineJoin = LineJoin.Round })
            {
                // 禁止铺底色，任务栏原本的透明背景保持可见。
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.ScaleTransform(scale, scale);
                float width = area.Width / scale;
                float height = area.Height / scale;
                float slot = width / rings.Count;
                for (int i = 0; i < rings.Count; i++)
                {
                    Ring ring = rings[i];
                    float x = slot * i;
                    float cy = height / 2;
                    var circle = new RectangleF(x + 3, cy - 10, 20, 20);
                    g.DrawEllipse(outline, circle);
                    using (var track = new Pen(Color.FromArgb(160, 115, 129, 147), 2.4f)) g.DrawEllipse(track, circle);
                    if (ring.Pct.HasValue && ring.Pct.Value > 0)
                    {
                        Color color = ring.Pct.Value <= 20 ? Model.LowRed : ring.Color;
                        using (var arc = new Pen(color, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(arc, circle, -90, (float)Math.Min(359.99, ring.Pct.Value * 3.6));
                    }
                    var state = g.Save();
                    g.TranslateTransform(x + 13, cy);
                    g.ScaleTransform(0.54f, 0.54f);
                    DrawIcon(g, ring.Icon, 0, 0);
                    g.Restore(state);
                    string percent = ring.Pct.HasValue ? Math.Round(ring.Pct.Value) + "%" : "—";
                    using (var text = new GraphicsPath())
                    {
                        string label = ring.Label;
                        if (ring.Id == "x-five_hour") label = "Codex 5 小时";
                        if (ring.Id == "x-weekly") label = "Codex 周额度";
                        text.AddString(label, font, (int)FontStyle.Regular, 11f,
                            new RectangleF(x + 29, cy - 14, slot - 31, 13), format);
                        text.AddString(percent, font, (int)FontStyle.Bold, 13f,
                            new RectangleF(x + 29, cy, slot - 31, 14), format);
                        g.DrawPath(outline, text);
                        g.FillPath(Brushes.White, text);
                    }
                }
            }
            return bitmap;
        }

        static void DrawIcon(Graphics g, string icon, float cx, float cy)
        {
            var st = g.Save();
            g.TranslateTransform(cx, cy);
            using (var pen = new Pen(Color.White, 1.9f))
            using (var brush = new SolidBrush(Color.White))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                switch (icon)
                {
                    case "claude":   // 六角星号
                        for (int a = 0; a < 3; a++)
                        {
                            double ang = Math.PI / 2 + a * Math.PI / 3;
                            float dx = (float)(8 * Math.Cos(ang)), dy = (float)(8 * Math.Sin(ang));
                            g.DrawLine(pen, -dx, -dy, dx, dy);
                        }
                        break;
                    case "gemini":   // 四角闪光
                        using (var p = new GraphicsPath())
                        {
                            float R = 9, k = 1.1f;
                            p.AddBezier(0, -R, k, -k, k, -k, R, 0);
                            p.AddBezier(R, 0, k, k, k, k, 0, R);
                            p.AddBezier(0, R, -k, k, -k, k, -R, 0);
                            p.AddBezier(-R, 0, -k, -k, -k, -k, 0, -R);
                            p.CloseFigure();
                            g.FillPath(brush, p);
                        }
                        break;
                    case "codex":    // </>
                        pen.Width = 1.7f;
                        g.DrawLines(pen, new[] { new PointF(-4.5f, -4.5f), new PointF(-9, 0), new PointF(-4.5f, 4.5f) });
                        g.DrawLines(pen, new[] { new PointF(4.5f, -4.5f), new PointF(9, 0), new PointF(4.5f, 4.5f) });
                        g.DrawLine(pen, 1.8f, -6, -1.8f, 6);
                        break;
                    case "bolt":     // 闪电（充电中）
                        g.FillPolygon(brush, new[] {
                            new PointF(1.8f, -9), new PointF(-5.5f, 1.2f), new PointF(-0.6f, 1.2f),
                            new PointF(-1.8f, 9), new PointF(5.5f, -1.2f), new PointF(0.6f, -1.2f) });
                        break;
                    default:         // 笔记本电脑
                        pen.Width = 1.6f;
                        using (var p = RoundRect(new RectangleF(-7.5f, -6.5f, 15, 10), 1.6f)) g.DrawPath(pen, p);
                        pen.Width = 1.9f;
                        g.DrawLine(pen, -10, 6, 10, 6);
                        break;
                }
            }
            g.Restore(st);
        }
    }

    // ===================== 桌面窗口（分层窗口：圆角 + 半透明） =====================
    class WidgetForm : Form
    {
        const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TRANSPARENT = 0x20, WS_EX_NOACTIVATE = 0x8000000;
        const int WM_DISPLAYCHANGE = 0x7E;

        [StructLayout(LayoutKind.Sequential)]
        struct RECT
        {
            public int Left, Top, Right, Bottom;
            public Rectangle Bounds { get { return Rectangle.FromLTRB(Left, Top, Right, Bottom); } }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int x, y; public POINT(int x, int y) { this.x = x; this.y = y; } }
        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int cx, cy; public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string className, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        readonly Fetcher fetcher = new Fetcher();
        readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        System.Threading.Timer fetchTimer;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        Rectangle taskbarArea;
        float scale = 1;
        int ringCount;
        DateTime nextPaint;

        readonly NotifyIcon trayIcon;
        readonly bool startInBackground;
        readonly EventWaitHandle showRequest;
        RegisteredWaitHandle showListener;
        bool quitting;

        public WidgetForm(bool startInBackground, EventWaitHandle showRequest)
        {
            this.startInBackground = startInBackground;
            this.showRequest = showRequest;
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Agent Widget";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            menu.Items.Add("立即刷新", null, delegate { ThreadPool.QueueUserWorkItem(delegate { fetcher.Run(true); Redraw(); }); });
            var toggle = new ToolStripMenuItem("显示小组件", null, delegate { ToggleWidget(); });
            menu.Items.Insert(0, toggle);
            menu.Opening += delegate { toggle.Text = Visible ? "隐藏到后台" : "显示小组件"; };
            menu.Items.Add("退出小组件", null, delegate { quitting = true; Close(); });
            trayIcon = new NotifyIcon { Text = Text, Icon = Icon, ContextMenuStrip = menu };
            trayIcon.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ToggleWidget();
            };
        }

        void ToggleWidget()
        {
            if (Visible) HideWidget();
            else ShowWidget();
        }

        void HideWidget()
        {
            Hide();
            uiTimer.Stop();
        }

        void ShowWidget()
        {
            WindowState = FormWindowState.Normal;
            Show();
            uiTimer.Start();
            Redraw();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            trayIcon.Visible = true;
            if (startInBackground) HideWidget();
            // 已经在后台运行时，正常打开快捷方式会唤回窗口。
            showListener = ThreadPool.RegisterWaitForSingleObject(showRequest, delegate
            {
                try { BeginInvoke(new MethodInvoker(ShowWidget)); }
                catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, false);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized) HideWidget();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideWidget();
            }
            base.OnFormClosing(e);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            using (var g = CreateGraphics()) scale = g.DpiX / 96f;
            Bounds = new Rectangle(0, 0, 1, 1);
            uiTimer.Interval = 1000;
            uiTimer.Tick += delegate { UpdateTaskbar(); };
            uiTimer.Start();
            fetchTimer = new System.Threading.Timer(delegate { fetcher.Run(false); Redraw(); }, null, 0, 60000);
        }

        Rectangle FindTaskbarArea()
        {
            IntPtr bar = FindWindow("Shell_TrayWnd", null);
            RECT barRect, appRect, startRect, foregroundRect;
            if (!IsWindowVisible(bar) || !GetWindowRect(bar, out barRect)) return Rectangle.Empty;
            Rectangle screen = Screen.FromHandle(bar).Bounds;
            Rectangle visibleBar = Rectangle.Intersect(screen, barRect.Bounds);
            if (visibleBar.Height < 24 * scale || visibleBar.Width < visibleBar.Height) return Rectangle.Empty;
            IntPtr foreground = GetForegroundWindow();
            uint foregroundPid, explorerPid;
            GetWindowThreadProcessId(foreground, out foregroundPid);
            GetWindowThreadProcessId(bar, out explorerPid);
            if (foregroundPid != explorerPid && GetWindowRect(foreground, out foregroundRect) &&
                foregroundRect.Bounds.Contains(screen)) return Rectangle.Empty;

            IntPtr start = FindWindowEx(bar, IntPtr.Zero, "Start", null);
            IntPtr apps = FindWindowEx(bar, IntPtr.Zero, "ReBarWindow32", null);
            if (!GetWindowRect(apps, out appRect)) return Rectangle.Empty;
            int firstButton = appRect.Left;
            if (GetWindowRect(start, out startRect) && startRect.Right > startRect.Left)
                firstButton = Math.Min(firstButton, startRect.Left);
            int margin = (int)Math.Ceiling(8 * scale);
            int left = visibleBar.Left + margin;
            int right = Math.Min(firstButton, visibleBar.Right) - margin;
            return right > left ? new Rectangle(left, visibleBar.Top, right - left, visibleBar.Height) : Rectangle.Empty;
        }

        void UpdateTaskbar()
        {
            Rectangle current = FindTaskbarArea();
            if (current != taskbarArea || DateTime.UtcNow >= nextPaint) Redraw();
        }

        void Redraw()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new MethodInvoker(Redraw)); } catch (InvalidOperationException) { }
                return;
            }
            if (IsDisposed || !Visible) return;
            taskbarArea = FindTaskbarArea();
            nextPaint = DateTime.UtcNow.AddSeconds(5);
            try
            {
                // 只使用开始按钮左侧的空位，留出按钮和固定应用。
                int slot = (int)Math.Ceiling(Renderer.TaskbarSlotWidth * scale);
                var rings = Model.Build().Take(taskbarArea.Width / slot).ToList();
                if (rings.Count == 0 && ringCount == 0) return;
                ringCount = rings.Count;
                Rectangle renderArea = rings.Count == 0 ? Rectangle.Empty :
                    new Rectangle(taskbarArea.Left, taskbarArea.Top, rings.Count * slot, taskbarArea.Height);
                using (var bitmap = Renderer.RenderTaskbar(rings, renderArea, scale)) SetBitmap(bitmap, renderArea.Location);
            }
            catch (Exception ex)
            {
                Fetcher.Log("redraw: " + ex.Message);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BitmapHeader
        {
            public uint size;
            public int width, height;
            public ushort planes, bitsPerPixel;
            public uint compression, imageSize;
            public int xResolution, yResolution;
            public uint colors, importantColors;
        }

        [DllImport("gdi32.dll", SetLastError = true)]
        static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader header, uint usage,
            out IntPtr pixels, IntPtr section, uint offset);

        static IntPtr MakeLayerBitmap(IntPtr dc, Bitmap bitmap)
        {
            // 分层窗口要求预乘 BGRA。直接写入自上而下的 32 位 DIB，保留空白像素的零透明度。
            var header = new BitmapHeader { size = (uint)Marshal.SizeOf(typeof(BitmapHeader)),
                width = bitmap.Width, height = -bitmap.Height, planes = 1, bitsPerPixel = 32 };
            IntPtr pixels;
            IntPtr dib = CreateDIBSection(dc, ref header, 0, out pixels, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            try
            {
                var bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
                var data = bitmap.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    int rowBytes = bitmap.Width * 4;
                    byte[] row = new byte[rowBytes];
                    for (int y = 0; y < bitmap.Height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, rowBytes);
                        Marshal.Copy(row, 0, IntPtr.Add(pixels, y * rowBytes), rowBytes);
                    }
                }
                finally { bitmap.UnlockBits(data); }
                return dib;
            }
            catch { DeleteObject(dib); throw; }
        }

        void SetBitmap(Bitmap bitmap, Point location)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hBitmap = MakeLayerBitmap(screenDc, bitmap);
                old = SelectObject(memDc, hBitmap);
                var size = new SIZE(bitmap.Width, bitmap.Height);
                var src = new POINT(0, 0);
                var dst = new POINT(location.X, location.Y);
                var blend = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
                UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
                if (hBitmap != IntPtr.Zero) { SelectObject(memDc, old); DeleteObject(hBitmap); }
                DeleteDC(memDc);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DISPLAYCHANGE) BeginInvoke(new MethodInvoker(Redraw));
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            uiTimer.Stop();
            if (fetchTimer != null) fetchTimer.Dispose();
            if (showListener != null) showListener.Unregister(null);
            trayIcon.Dispose();
            menu.Dispose();
            base.OnFormClosed(e);
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        static Dictionary<string, object> Win(double used, double resetsAt)
        {
            var d = new Dictionary<string, object>();
            d["used_percentage"] = used;
            d["resets_at"] = resetsAt;
            return d;
        }

        static Dictionary<string, object> Bucket(double remaining, double resetEpoch)
        {
            var d = new Dictionary<string, object>();
            d["remaining_fraction"] = remaining;
            d["reset_epoch"] = resetEpoch;
            return d;
        }

        // 写入的格式和真实数据一样，只是 source 标成 demo，方便以后识别、删除
        static void WriteDemo()
        {
            double now = Util.Now();
            var c = new Dictionary<string, object>();
            c["updated"] = now; c["source"] = "demo"; c["model"] = "demo";
            c["five_hour"] = Win(22, now + 3 * 3600 + 40 * 60);
            c["seven_day"] = Win(82, now + 3 * 86400 + 10 * 3600);
            Store.Save("claude.json", c);

            var q = new Dictionary<string, object>();
            q["gemini-5h"] = Bucket(1.0, now + 4 * 3600 + 59 * 60);
            q["gemini-weekly"] = Bucket(0.58, now + 2 * 86400 + 4 * 3600);
            var g = new Dictionary<string, object>();
            g["updated"] = now; g["source"] = "demo"; g["model"] = "demo"; g["quota"] = q;
            Store.Save("gemini.json", g);

            var x = new Dictionary<string, object>();
            x["updated"] = now; x["source"] = "demo"; x["plan"] = "demo";
            x["five_hour"] = Win(35, now + 2 * 3600 + 10 * 60);
            x["weekly"] = Win(88, now + 2 * 86400 + 23 * 3600);
            Store.Save("codex.json", x);
        }

        [STAThread]
        static void Main(string[] args)
        {
            // 开发用：把界面画成图片看效果。AgentWidget.exe --render out.png [demo]
            if (args.Length >= 2 && args[0] == "--render")
            {
                var rings = args.Length >= 3 && args[2] == "demo" ? Model.Demo() : Model.Build();
                using (var bmp = Renderer.Render(rings, 2)) bmp.Save(args[1], ImageFormat.Png);
                return;
            }
            if (args.Length == 2 && args[0] == "--render-taskbar")
            {
                var rings = Model.Build().Take(8).ToList();
                using (var bitmap = Renderer.RenderTaskbar(rings, new Rectangle(0, 0, Math.Max(1, rings.Count * Renderer.TaskbarSlotWidth), 48), 1))
                    bitmap.Save(args[1], ImageFormat.Png);
                return;
            }
            // 演示数据：AgentWidget.exe --demo 写入三家的假额度（拍视频、没装 agent 时看效果）；--clear-demo 删除
            if (args.Length >= 1 && args[0] == "--demo")
            {
                WriteDemo();
                return;
            }
            if (args.Length >= 1 && args[0] == "--clear-demo")
            {
                foreach (string f in new[] { "claude.json", "gemini.json", "codex.json" })
                    if (Json.Str(Json.Get(Store.Load(f), "source")) == "demo")
                        try { File.Delete(Path.Combine(Store.Dir, f)); } catch { }
                return;
            }
            // 排查问题：AgentWidget.exe --debug，查一次额度，把过程写进 .agent-widget\debug.log 并打开
            if (args.Length >= 1 && args[0] == "--debug")
            {
                Fetcher.Debug = true;
                try { File.Delete(Fetcher.LogPath); } catch { }
                Fetcher.Log("Agent 额度小组件 · 调试日志（不含登录令牌）");
                new Fetcher().Run(true);
                Fetcher.Log("完成。数据文件在 " + Store.Dir);
                try { Process.Start("notepad.exe", "\"" + Fetcher.LogPath + "\""); } catch { }
                return;
            }

            bool startInBackground = args.Contains("--background");
            bool created;
            using (var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\AgentWidget.Kai.Show"))
            using (var mutex = new Mutex(true, "Local\\AgentWidget.Kai", out created))
            {
                if (!created)
                {
                    if (!startInBackground) showRequest.Set();
                    return;
                }
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.Run(new WidgetForm(startInBackground, showRequest));
            }
        }
    }
}
