using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Reflection;

[assembly: AssemblyTitle("GitHub 直连加速器")]
[assembly: AssemblyDescription("GitHub 直连加速：智能选速 + hosts 写入 + DNS 诊断修复")]
[assembly: AssemblyProduct("GitHubAccel")]
[assembly: AssemblyCopyright("Educational / personal use")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace GitHubAccel
{
    // =====================================================================
    //  入口
    // =====================================================================
    static class Program
    {
        public const string AppName = "GitHub 直连加速器";
        public const string AppVersion = "1.0.0";
        public const string RegPath = @"Software\GitHubAccel";
        public const string TaskName = "GitHubAccel-Auto";

        [STAThread]
        static int Main(string[] args)
        {
            ThreadPool.SetMinThreads(200, 200);
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11; } catch { }

            string selftestPath = null;
            bool auto = false;
            foreach (string a in args)
            {
                if (string.Equals(a, "--auto", StringComparison.OrdinalIgnoreCase)) auto = true;
                if (a.StartsWith("--selftest", StringComparison.OrdinalIgnoreCase))
                {
                    selftestPath = (a.Length > 10 && a[10] == '=') ? a.Substring(11) : Path.Combine(Path.GetTempPath(), "ghaccel_selftest.txt");
                }
            }

            if (selftestPath != null)
            {
                try { RunSelfTest(selftestPath); return 0; }
                catch (Exception ex)
                {
                    try { File.WriteAllText(selftestPath, "SELFTEST ERROR: " + ex.ToString(), Encoding.UTF8); } catch { }
                    return 2;
                }
            }
            if (auto) { Core.RunAuto(); return 0; }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        // 无界面自检：不修改系统任何配置，只做诊断、测速、hosts 合并/还原逻辑校验
        static void RunSelfTest(string reportPath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("GitHubAccel selftest @ " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("Admin: " + Core.IsAdmin());
            var diag = Core.CheckSystemDns();
            sb.AppendLine("DNS diag: ok=" + diag.Ok + " summary=" + diag.Summary);
            foreach (var a in diag.AllAdapters)
                sb.AppendLine("  nic=" + a.Alias + " servers=" + string.Join(",", a.Servers.ToArray()) + " ok=" + a.Ok);

            var picks = Core.ProbeAll(delegate(string s) { sb.AppendLine("  " + s); }, null);
            foreach (var p in picks)
                sb.AppendLine("PICK " + p.Domain.PadRight(36) + " -> " + (p.Ip ?? "-") + "  " + p.Ms + "ms  " + (p.Error ?? ""));

            string sampleOrig = "# sample hosts\r\n127.0.0.1 localhost\r\n140.82.112.3 github.com\r\n# >>> GitHubAccel Start >>>\r\n1.2.3.4 github.com\r\n# <<< GitHubAccel End <<<\r\n192.168.1.5 foo.local\r\n";
            int removed;
            string merged = Core.MergeHosts(sampleOrig, picks, out removed);
            sb.AppendLine("MERGE removed=" + removed);
            sb.AppendLine("--- merged ---");
            sb.AppendLine(merged);
            sb.AppendLine("--- end ---");
            string stripped = Core.StripHostsBlock(merged);
            sb.AppendLine("--- stripped ---");
            sb.AppendLine(stripped);
            sb.AppendLine("--- end ---");
            sb.AppendLine("TaskInstalled: " + Core.IsAutoTaskInstalled());
            sb.AppendLine("DONE");
            File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
        }
    }

    // =====================================================================
    //  核心逻辑
    // =====================================================================
    class DomainInfo
    {
        public string Domain;
        public string[] Seeds;
    }

    class ProbeResult
    {
        public string Domain;
        public string Ip;
        public bool Ok;
        public int Ms;
        public string Error;
    }

    class DomainPick
    {
        public string Domain;
        public string Ip;
        public int Ms;
        public string Error;
    }

    class NetDiagItem
    {
        public string Alias;
        public List<string> Servers = new List<string>();
        public bool Ok;
    }

    class DnsDiagnosis
    {
        public bool Ok;
        public string Summary = "";
        public List<NetDiagItem> BadAdapters = new List<NetDiagItem>();
        public List<NetDiagItem> AllAdapters = new List<NetDiagItem>();
    }

    static class Config
    {
        static RegistryKey Open()
        {
            return Registry.CurrentUser.CreateSubKey(Program.RegPath);
        }
        public static string Get(string name, string def)
        {
            try
            {
                using (var k = Open())
                {
                    object v = k.GetValue(name);
                    return v == null ? def : v.ToString();
                }
            }
            catch { return def; }
        }
        public static void Set(string name, string val)
        {
            try { using (var k = Open()) k.SetValue(name, val, RegistryValueKind.String); } catch { }
        }
        public static List<string> GetList(string name)
        {
            string s = Get(name, "");
            var l = new List<string>();
            foreach (string p in s.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries)) l.Add(p);
            return l;
        }
        public static void SetList(string name, List<string> list)
        {
            Set(name, string.Join(";", list.ToArray()));
        }
    }

    static class Core
    {
        public const string BlockStart = "# >>> GitHubAccel Start >>>";
        public const string BlockEnd = "# <<< GitHubAccel End <<<";

        static readonly string[] Resolvers = { "223.5.5.5", "223.6.6.6", "119.29.29.29", "114.114.114.114" };

        static readonly string[][] PolicyTargets = new string[][]
        {
            new string[] { "SOFTWARE\\Policies\\Google\\Chrome", "DnsOverHttpsMode", "off" },
            new string[] { "SOFTWARE\\Policies\\Microsoft\\Edge", "DnsOverHttpsMode", "off" },
            new string[] { "SOFTWARE\\Policies\\Mozilla\\Firefox", "DNSOverHTTPS", "{\"Enabled\":false,\"Locked\":true}" }
        };

        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
        static extern uint DnsFlushResolverCacheNative();

        public static void DnsFlushResolverCache()
        {
            try { DnsFlushResolverCacheNative(); } catch { }
        }

        public static bool IsAdmin()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    var p = new WindowsPrincipal(id);
                    return p.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        public static string GetDataDir()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GitHubAccel");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }

        public static string HostsPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts"); }
        }

        public static List<DomainInfo> GetDomains()
        {
            string[] gh = { "20.27.177.113", "20.205.243.166", "20.247.166.64", "140.82.112.3", "140.82.113.3", "140.82.114.3", "140.82.116.3" };
            string[] api = { "20.205.243.168", "140.82.112.5", "140.82.113.5", "140.82.114.5", "140.82.116.5" };
            string[] codeload = { "20.205.243.165", "140.82.112.9", "140.82.113.9", "140.82.114.9", "140.82.116.9" };
            string[] assets = { "185.199.108.215", "185.199.109.215", "185.199.110.215", "185.199.111.215", "185.199.108.154", "185.199.109.154", "185.199.110.154", "185.199.111.154" };
            string[] uc = { "185.199.108.133", "185.199.109.133", "185.199.110.133", "185.199.111.133" };

            var list = new List<DomainInfo>();
            list.Add(new DomainInfo { Domain = "github.com", Seeds = gh });
            list.Add(new DomainInfo { Domain = "api.github.com", Seeds = api });
            list.Add(new DomainInfo { Domain = "gist.github.com", Seeds = gh });
            list.Add(new DomainInfo { Domain = "codeload.github.com", Seeds = codeload });
            list.Add(new DomainInfo { Domain = "github.githubassets.com", Seeds = assets });
            string[] ucs = { "raw.githubusercontent.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com",
                             "media.githubusercontent.com", "camo.githubusercontent.com", "gist.githubusercontent.com",
                             "avatars.githubusercontent.com", "user-images.githubusercontent.com" };
            foreach (string d in ucs) list.Add(new DomainInfo { Domain = d, Seeds = uc });
            return list;
        }

        // ---------------- 轻量 DNS (UDP) ----------------
        static byte[] BuildDnsQuery(string domain)
        {
            var ms = new MemoryStream();
            int id = new Random(Guid.NewGuid().GetHashCode()).Next(0, 65536);
            ms.WriteByte((byte)(id >> 8)); ms.WriteByte((byte)(id & 0xFF));
            ms.WriteByte(0x01); ms.WriteByte(0x00);      // flags: RD
            ms.WriteByte(0x00); ms.WriteByte(0x01);      // QDCOUNT = 1
            for (int i = 0; i < 6; i++) ms.WriteByte(0); // AN / NS / AR counts
            foreach (string label in domain.Split('.'))
            {
                byte[] b = Encoding.ASCII.GetBytes(label);
                ms.WriteByte((byte)b.Length);
                ms.Write(b, 0, b.Length);
            }
            ms.WriteByte(0);
            ms.WriteByte(0x00); ms.WriteByte(0x01);      // QTYPE A
            ms.WriteByte(0x00); ms.WriteByte(0x01);      // QCLASS IN
            return ms.ToArray();
        }

        static int SkipDnsName(byte[] buf, int pos)
        {
            int guard = 0;
            while (pos < buf.Length && guard++ < 128)
            {
                byte len = buf[pos];
                if (len == 0) return pos + 1;
                if ((len & 0xC0) == 0xC0) return pos + 2;
                pos += len + 1;
            }
            return pos;
        }

        static List<string> ParseDnsAnswers(byte[] resp)
        {
            var ips = new List<string>();
            int qd = (resp[4] << 8) | resp[5];
            int an = (resp[6] << 8) | resp[7];
            int pos = 12;
            for (int i = 0; i < qd && pos < resp.Length; i++)
            {
                pos = SkipDnsName(resp, pos);
                pos += 4;
            }
            for (int i = 0; i < an && pos + 10 <= resp.Length; i++)
            {
                pos = SkipDnsName(resp, pos);
                if (pos + 10 > resp.Length) break;
                int type = (resp[pos] << 8) | resp[pos + 1];
                int rdlen = (resp[pos + 8] << 8) | resp[pos + 9];
                pos += 10;
                if (pos + rdlen > resp.Length) break;
                if (type == 1 && rdlen == 4)
                {
                    ips.Add(resp[pos] + "." + resp[pos + 1] + "." + resp[pos + 2] + "." + resp[pos + 3]);
                }
                pos += rdlen;
            }
            return ips;
        }

        public static List<string> DnsQueryA(string server, string domain, int timeoutMs)
        {
            var result = new List<string>();
            try
            {
                byte[] packet = BuildDnsQuery(domain);
                using (var udp = new UdpClient())
                {
                    udp.Client.ReceiveTimeout = timeoutMs;
                    udp.Client.SendTimeout = timeoutMs;
                    var ep = new IPEndPoint(IPAddress.Parse(server), 53);
                    udp.Send(packet, packet.Length, ep);
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < timeoutMs + 150)
                    {
                        IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                        byte[] resp;
                        try { resp = udp.Receive(ref remote); }
                        catch (SocketException) { break; }
                        if (resp == null || resp.Length < 12) continue;
                        if (resp[0] != packet[0] || resp[1] != packet[1]) continue;
                        if ((resp[2] & 0x80) == 0) continue;
                        result = ParseDnsAnswers(resp);
                        break;
                    }
                }
            }
            catch { }
            return result;
        }

        // ---------------- 候选线路探测 ----------------
        static void Observe(Task t)
        {
            if (t == null) return;
            t.ContinueWith(delegate(Task x) { var e = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }

        public static ProbeResult Probe(string domain, string ip)
        {
            var r = new ProbeResult { Domain = domain, Ip = ip };
            var sw = Stopwatch.StartNew();
            TcpClient tcp = new TcpClient();
            try
            {
                IAsyncResult ar = tcp.BeginConnect(ip, 443, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2200)) { r.Error = "连接超时"; return r; }
                try { tcp.EndConnect(ar); }
                catch { r.Error = "连接失败"; return r; }
                tcp.NoDelay = true;
                tcp.ReceiveTimeout = 3500;
                tcp.SendTimeout = 3500;

                bool certGood = false;
                using (var ssl = new SslStream(tcp.GetStream(), false,
                    delegate(object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors errs)
                    {
                        certGood = (errs == SslPolicyErrors.None);
                        return true;
                    }))
                {
                    Task auth = Task.Factory.StartNew(delegate { ssl.AuthenticateAsClient(domain, null, SslProtocols.Tls12, false); });
                    try { if (!auth.Wait(3500)) { Observe(auth); r.Error = "TLS 握手超时"; return r; } }
                    catch { Observe(auth); r.Error = "TLS 握手失败"; return r; }
                    if (auth.IsFaulted) { r.Error = "TLS 握手失败"; return r; }
                    if (!certGood) { r.Error = "证书校验失败"; return r; }

                    byte[] req = Encoding.ASCII.GetBytes(
                        "HEAD / HTTP/1.1\r\nHost: " + domain + "\r\nUser-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64)\r\nAccept: */*\r\nConnection: close\r\n\r\n");
                    ssl.Write(req, 0, req.Length);
                    ssl.Flush();
                    byte[] buf = new byte[1];
                    Task<int> rd = ssl.ReadAsync(buf, 0, 1);
                    try
                    {
                        if (!((Task)rd).Wait(3500)) { Observe(rd); r.Error = "响应超时"; return r; }
                    }
                    catch { Observe(rd); r.Error = "读取响应失败"; return r; }
                    if (rd.IsFaulted || rd.Result <= 0) { r.Error = "无响应数据"; return r; }

                    r.Ok = true;
                    r.Ms = (int)sw.ElapsedMilliseconds;
                    return r;
                }
            }
            catch
            {
                r.Error = "探测异常";
                return r;
            }
            finally
            {
                try { tcp.Close(); } catch { }
            }
        }

        public static List<DomainPick> ProbeAll(Action<string> log, Action<DomainPick> onDone)
        {
            var domains = GetDomains();
            var gate = new object();
            var candMap = new Dictionary<string, List<string>>();
            foreach (var d in domains) candMap[d.Domain] = new List<string>(d.Seeds);

            // 1) 多公共 DNS 并发解析（不走系统 DNS，系统 DNS 损坏时也能工作）
            var dnsTasks = new List<Task>();
            foreach (var d in domains)
            {
                foreach (string server in Resolvers)
                {
                    string dom = d.Domain;
                    string sv = server;
                    dnsTasks.Add(Task.Run(delegate
                    {
                        var ips = DnsQueryA(sv, dom, 1300);
                        if (ips.Count > 0)
                        {
                            lock (gate)
                            {
                                foreach (string ip in ips)
                                    if (!candMap[dom].Contains(ip)) candMap[dom].Add(ip);
                            }
                        }
                    }));
                }
            }
            Task.WaitAll(dnsTasks.ToArray());

            // 2) 全部候选并发探测（TCP + TLS 证书校验 + HTTP 响应测速）
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var d in domains)
                foreach (string ip in candMap[d.Domain])
                    pairs.Add(new KeyValuePair<string, string>(d.Domain, ip));

            if (log != null) log("共收集到 " + pairs.Count + " 条候选线路，开始 TLS 校验与测速…");

            var allResults = new List<ProbeResult>();
            allResults.AddRange(ProbeRound(pairs));

            // 对首轮未通过的域名做一次二次复测（部分线路存在偶发抖动）
            var failedDomains = new HashSet<string>();
            foreach (var d in domains)
            {
                bool any = false;
                foreach (var pr in allResults)
                    if (pr.Domain == d.Domain && pr.Ok) { any = true; break; }
                if (!any) failedDomains.Add(d.Domain);
            }
            if (failedDomains.Count > 0)
            {
                var retryPairs = new List<KeyValuePair<string, string>>();
                foreach (var kv in pairs)
                    if (failedDomains.Contains(kv.Key)) retryPairs.Add(kv);
                if (log != null) log("对 " + failedDomains.Count + " 个未通过的域名进行二次复测…");
                allResults.AddRange(ProbeRound(retryPairs));
            }

            // 3) 每个域名选延迟最低的可用 IP
            var picks = new List<DomainPick>();
            foreach (var d in domains)
            {
                var list = new List<ProbeResult>();
                foreach (var pr in allResults)
                    if (pr.Domain == d.Domain) list.Add(pr);
                ProbeResult best = null;
                foreach (var pr in list)
                {
                    if (pr.Ok && (best == null || pr.Ms < best.Ms)) best = pr;
                }
                DomainPick pick;
                if (best != null)
                {
                    pick = new DomainPick { Domain = d.Domain, Ip = best.Ip, Ms = best.Ms };
                }
                else
                {
                    string err = "无可用线路";
                    if (list.Count > 0)
                    {
                        var g = list.GroupBy(x => x.Error ?? "未知").OrderByDescending(x => x.Count()).First();
                        err = g.Key;
                    }
                    pick = new DomainPick { Domain = d.Domain, Error = err };
                }
                picks.Add(pick);
                if (onDone != null) onDone(pick);
            }
            return picks;
        }

        static List<ProbeResult> ProbeRound(List<KeyValuePair<string, string>> pairs)
        {
            var sem = new SemaphoreSlim(96);
            var probeTasks = new List<Task<ProbeResult>>();
            foreach (var kv in pairs)
            {
                string dom = kv.Key;
                string ip = kv.Value;
                probeTasks.Add(Task.Run(delegate
                {
                    sem.Wait();
                    try { return Probe(dom, ip); }
                    finally { sem.Release(); }
                }));
            }
            Task.WaitAll(probeTasks.ToArray());
            var res = new List<ProbeResult>();
            foreach (var t in probeTasks) res.Add(t.Result);
            return res;
        }

        // ---------------- hosts 处理 ----------------
        public static string MergeHosts(string original, List<DomainPick> picks, out int removed)
        {
            removed = 0;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in picks)
                if (!string.IsNullOrEmpty(p.Ip)) map[p.Domain] = p.Ip;

            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(original))
            {
                using (var sr = new StringReader(original))
                {
                    string line;
                    bool inBlock = false;
                    while ((line = sr.ReadLine()) != null)
                    {
                        string t = line.Trim();
                        if (t.StartsWith(BlockStart, StringComparison.OrdinalIgnoreCase)) { inBlock = true; continue; }
                        if (t.StartsWith(BlockEnd, StringComparison.OrdinalIgnoreCase)) { inBlock = false; continue; }
                        if (inBlock) continue;
                        if (t.Length == 0 || t.StartsWith("#")) { sb.AppendLine(line); continue; }
                        string code = line;
                        int hash = code.IndexOf('#');
                        if (hash >= 0) code = code.Substring(0, hash).Trim();
                        string[] parts = code.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && map.ContainsKey(parts[1]))
                        {
                            removed++;
                            continue;
                        }
                        sb.AppendLine(line);
                    }
                }
            }
            if (map.Count > 0)
            {
                sb.AppendLine(BlockStart);
                sb.AppendLine("# generated by GitHubAccel at " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                foreach (var p in picks)
                    if (!string.IsNullOrEmpty(p.Ip)) sb.AppendLine(p.Ip + " " + p.Domain);
                sb.AppendLine(BlockEnd);
            }
            return sb.ToString();
        }

        public static string StripHostsBlock(string original)
        {
            var sb = new StringBuilder();
            if (string.IsNullOrEmpty(original)) return "";
            using (var sr = new StringReader(original))
            {
                string line;
                bool inBlock = false;
                while ((line = sr.ReadLine()) != null)
                {
                    string t = line.Trim();
                    if (t.StartsWith(BlockStart, StringComparison.OrdinalIgnoreCase)) { inBlock = true; continue; }
                    if (t.StartsWith(BlockEnd, StringComparison.OrdinalIgnoreCase)) { inBlock = false; continue; }
                    if (inBlock) continue;
                    sb.AppendLine(line);
                }
            }
            return sb.ToString();
        }

        static void WriteHostsText(string path, string content)
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        static void BackupHosts(string hp)
        {
            try
            {
                string bak = hp + ".ghaccel.bak";
                if (!File.Exists(bak) && File.Exists(hp)) File.Copy(hp, bak, true);
            }
            catch { }
        }

        public static bool ApplyHosts(List<DomainPick> picks, Action<string> log, out string error)
        {
            error = null;
            try
            {
                string hp = HostsPath;
                string orig = File.Exists(hp) ? File.ReadAllText(hp) : "";
                int removed;
                string content = MergeHosts(orig, picks, out removed);
                if (removed > 0 && log != null) log("已清理 hosts 中 " + removed + " 条旧的 GitHub 冲突记录");
                BackupHosts(hp);
                WriteHostsText(hp, content);
                DnsFlushResolverCache();
                if (log != null)
                {
                    string ghIp = null;
                    foreach (var p in picks)
                        if (p.Domain == "github.com" && !string.IsNullOrEmpty(p.Ip)) { ghIp = p.Ip; break; }
                    if (ghIp != null)
                    {
                        try
                        {
                            bool hit = false;
                            foreach (IPAddress a in Dns.GetHostAddresses("github.com"))
                                if (a.ToString() == ghIp) { hit = true; break; }
                            if (hit) log("系统解析验证通过：github.com → " + ghIp);
                            else log("提示：系统解析暂未返回新地址，请稍等片刻或重启浏览器");
                        }
                        catch { }
                    }
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public static bool RestoreHosts(Action<string> log, out string error)
        {
            error = null;
            try
            {
                string hp = HostsPath;
                if (!File.Exists(hp)) return true;
                string orig = File.ReadAllText(hp);
                bool had = orig.IndexOf(BlockStart, StringComparison.OrdinalIgnoreCase) >= 0
                        || orig.IndexOf(BlockEnd, StringComparison.OrdinalIgnoreCase) >= 0;
                string stripped = StripHostsBlock(orig);
                if (had)
                {
                    WriteHostsText(hp, stripped);
                    DnsFlushResolverCache();
                    if (log != null) log("已移除 hosts 中的加速记录");
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public static string GetHostsStatus()
        {
            try
            {
                string hp = HostsPath;
                if (!File.Exists(hp)) return "未启用";
                string[] lines = File.ReadAllLines(hp);
                bool inBlock = false;
                int count = 0;
                string gh = null;
                foreach (string line in lines)
                {
                    string t = line.Trim();
                    if (t.StartsWith(BlockStart, StringComparison.OrdinalIgnoreCase)) { inBlock = true; continue; }
                    if (t.StartsWith(BlockEnd, StringComparison.OrdinalIgnoreCase)) { inBlock = false; continue; }
                    if (!inBlock || t.Length == 0 || t.StartsWith("#")) continue;
                    string[] parts = t.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    count++;
                    if (string.Equals(parts[1], "github.com", StringComparison.OrdinalIgnoreCase)) gh = parts[0];
                }
                if (count == 0) return "未启用";
                return "已启用 · " + count + " 个域名" + (gh != null ? " · github.com → " + gh : "");
            }
            catch { return "未知"; }
        }

        // ---------------- 系统 DNS 诊断 / 修复 ----------------
        public static DnsDiagnosis CheckSystemDns()
        {
            var diag = new DnsDiagnosis();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties props = nic.GetIPProperties();
                    bool hasGw = false;
                    foreach (var gw in props.GatewayAddresses)
                    {
                        if (gw.Address.AddressFamily == AddressFamily.InterNetwork && !gw.Address.Equals(IPAddress.Any)) { hasGw = true; break; }
                    }
                    if (!hasGw) continue;

                    var item = new NetDiagItem { Alias = nic.Name };
                    foreach (var a in props.DnsAddresses)
                        if (a.AddressFamily == AddressFamily.InterNetwork) item.Servers.Add(a.ToString());

                    bool ok = false;
                    foreach (string s in item.Servers)
                    {
                        if (DnsQueryA(s, "www.baidu.com", 1200).Count > 0) { ok = true; break; }
                    }
                    item.Ok = ok;
                    diag.AllAdapters.Add(item);
                    if (!ok) diag.BadAdapters.Add(item);
                }
            }
            catch { }

            if (diag.AllAdapters.Count == 0)
            {
                diag.Ok = true;
                diag.Summary = "未检测到活动网卡";
            }
            else if (diag.BadAdapters.Count == 0)
            {
                diag.Ok = true;
                diag.Summary = "正常（" + string.Join(", ", diag.AllAdapters[0].Servers.ToArray()) + "）";
            }
            else
            {
                diag.Ok = false;
                NetDiagItem first = diag.BadAdapters[0];
                string sv = first.Servers.Count > 0 ? string.Join(", ", first.Servers.ToArray()) : "未设置";
                diag.Summary = "异常：网卡「" + first.Alias + "」DNS " + sv + " 无响应";
            }
            return diag;
        }

        public static int RunProc(string file, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (var p = Process.Start(psi))
                {
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        return -1;
                    }
                    return p.ExitCode;
                }
            }
            catch { return -2; }
        }

        public static string FixSystemDns(List<NetDiagItem> bad)
        {
            if (bad == null || bad.Count == 0) return null;
            var fixedAliases = new List<string>();
            foreach (var item in bad)
            {
                int c1 = RunProc("netsh.exe", "interface ipv4 set dnsservers name=\"" + item.Alias + "\" source=static address=223.5.5.5 register=primary validate=no", 8000);
                if (c1 != 0) return "netsh 设置 DNS 失败（错误码 " + c1 + "）";
                RunProc("netsh.exe", "interface ipv4 add dnsservers name=\"" + item.Alias + "\" address=223.6.6.6 index=2 validate=no", 8000);
                RunProc("netsh.exe", "interface ipv4 add dnsservers name=\"" + item.Alias + "\" address=119.29.29.29 index=3 validate=no", 8000);
                fixedAliases.Add(item.Alias);
            }
            DnsFlushResolverCache();
            var all = Config.GetList("DnsFixed");
            foreach (string a in fixedAliases)
                if (!all.Contains(a)) all.Add(a);
            Config.SetList("DnsFixed", all);
            return null;
        }

        public static void RestoreSystemDns(Action<string> log)
        {
            var list = Config.GetList("DnsFixed");
            foreach (string alias in list)
                RunProc("netsh.exe", "interface ipv4 set dnsservers name=\"" + alias + "\" source=dhcp", 8000);
            if (list.Count > 0)
            {
                DnsFlushResolverCache();
                Config.SetList("DnsFixed", new List<string>());
                if (log != null) log("已把网卡「" + string.Join("、", list.ToArray()) + "」的 DNS 恢复为自动获取");
            }
        }

        // ---------------- 浏览器策略 ----------------
        public static void ApplyBrowserPolicies(Action<string> log)
        {
            var applied = new List<string>();
            foreach (var t in PolicyTargets)
            {
                try
                {
                    using (var k = Registry.LocalMachine.CreateSubKey(t[0]))
                    {
                        k.SetValue(t[1], t[2], RegistryValueKind.String);
                    }
                    applied.Add(t[0] + "|" + t[1]);
                }
                catch (Exception ex)
                {
                    if (log != null) log("设置浏览器策略失败（" + t[0] + "）：" + ex.Message);
                }
            }
            if (applied.Count > 0)
            {
                Config.SetList("PolicySet", applied);
                if (log != null) log("已关闭 Chrome / Edge / Firefox 的“安全 DNS”，确保 hosts 生效");
            }
        }

        public static void RestoreBrowserPolicies(Action<string> log)
        {
            var list = Config.GetList("PolicySet");
            int n = 0;
            foreach (string item in list)
            {
                string[] parts = item.Split('|');
                if (parts.Length != 2) continue;
                try
                {
                    using (var k = Registry.LocalMachine.OpenSubKey(parts[0], true))
                    {
                        if (k != null)
                        {
                            k.DeleteValue(parts[1], false);
                            n++;
                        }
                    }
                }
                catch { }
            }
            Config.SetList("PolicySet", new List<string>());
            if (log != null && n > 0) log("已还原浏览器策略（" + n + " 项）");
        }

        // ---------------- 计划任务 ----------------
        public static bool IsAutoTaskInstalled()
        {
            return RunProc("schtasks.exe", "/Query /TN \"" + Program.TaskName + "\"", 8000) == 0;
        }

        public static bool CreateAutoTask(string exePath, out string error)
        {
            error = null;
            try
            {
                string sid = WindowsIdentity.GetCurrent().User.Value;
                string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                    "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                    "  <RegistrationInfo><Description>GitHub直连加速器 - 登录后自动刷新最优线路</Description></RegistrationInfo>\r\n" +
                    "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + sid + "</UserId><Delay>PT15S</Delay></LogonTrigger></Triggers>\r\n" +
                    "  <Principals><Principal id=\"Author\"><UserId>" + sid + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
                    "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>true</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable><RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable><IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings><AllowStartOnDemand>true</AllowStartOnDemand><Enabled>true</Enabled><Hidden>false</Hidden><RunOnlyIfIdle>false</RunOnlyIfIdle><WakeToRun>false</WakeToRun><ExecutionTimeLimit>PT10M</ExecutionTimeLimit><Priority>7</Priority></Settings>\r\n" +
                    "  <Actions Context=\"Author\"><Exec><Command>&quot;" + SecurityElement.Escape(exePath) + "&quot;</Command><Arguments>--auto</Arguments></Exec></Actions>\r\n" +
                    "</Task>";
                string xmlPath = Path.Combine(Path.GetTempPath(), "ghaccel_task.xml");
                File.WriteAllText(xmlPath, xml, Encoding.Unicode);
                int code = RunProc("schtasks.exe", "/Create /F /TN \"" + Program.TaskName + "\" /XML \"" + xmlPath + "\"", 15000);
                try { File.Delete(xmlPath); } catch { }
                if (code != 0) { error = "schtasks 返回错误码 " + code; return false; }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public static bool DeleteAutoTask(out string error)
        {
            error = null;
            try
            {
                int code = RunProc("schtasks.exe", "/Delete /TN \"" + Program.TaskName + "\" /F", 15000);
                if (code != 0) { error = "schtasks 返回错误码 " + code; return false; }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // ---------------- 后台自动模式 ----------------
        public static void RunAuto()
        {
            string logPath = Path.Combine(GetDataDir(), "auto.log");
            var sb = new StringBuilder();
            sb.AppendLine("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] 自动刷新开始");
            Action<string> log = delegate(string s) { sb.AppendLine("  " + s); };
            try
            {
                if (!IsAdmin())
                {
                    log("非管理员权限，跳过 hosts 写入");
                }
                else
                {
                    var picks = ProbeAll(log, null);
                    string err;
                    bool ok = ApplyHosts(picks, log, out err);
                    if (ok)
                    {
                        int n = 0;
                        foreach (var p in picks) if (p.Ip != null) n++;
                        log("已应用 " + n + " 条 hosts 记录");
                        Config.Set("LastAccel", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    }
                    else log("写入失败：" + err);
                }
            }
            catch (Exception ex) { log("异常：" + ex.Message); }
            try { File.AppendAllText(logPath, sb.ToString(), Encoding.UTF8); } catch { }
        }
    }

    // =====================================================================
    //  界面
    // =====================================================================
    class MainForm : Form
    {
        static readonly Color C_Header = Color.FromArgb(13, 17, 23);
        static readonly Color C_Panel = Color.FromArgb(246, 248, 250);
        static readonly Color C_Border = Color.FromArgb(208, 215, 222);
        static readonly Color C_Text = Color.FromArgb(36, 41, 47);
        static readonly Color C_Muted = Color.FromArgb(87, 96, 106);
        static readonly Color C_Green = Color.FromArgb(35, 134, 54);
        static readonly Color C_GreenHover = Color.FromArgb(46, 160, 67);
        static readonly Color C_Red = Color.FromArgb(207, 34, 46);

        Panel header;
        Panel statusPanel;
        Label lblDnsCaption, lblDnsStatus, lblHostsCaption, lblHostsStatus;
        Button btnDnsFix, btnAccel, btnRestore;
        CheckBox chkDnsFix, chkPolicy, chkAuto;
        ListView lv;
        TextBox txtLog;
        Label lblFooter;
        ToolTip tips;

        bool busy = false;
        bool initializing = true;
        DnsDiagnosis lastDiag;

        public MainForm()
        {
            BuildUi();
        }

        void BuildUi()
        {
            Text = Program.AppName;
            ClientSize = new Size(780, 618);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            // ---- 顶部深色标题栏 ----
            header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = 68;
            header.BackColor = C_Header;
            Controls.Add(header);

            var lblTitle = new Label();
            lblTitle.AutoSize = true;
            lblTitle.Text = "GitHub 直连加速器";
            lblTitle.ForeColor = Color.White;
            lblTitle.Font = new Font("Microsoft YaHei UI", 15.5f, FontStyle.Bold);
            lblTitle.Location = new Point(22, 10);
            header.Controls.Add(lblTitle);

            var lblSub = new Label();
            lblSub.AutoSize = true;
            lblSub.Text = "智能选速 · hosts 直连 · DNS 诊断修复";
            lblSub.ForeColor = Color.FromArgb(139, 148, 158);
            lblSub.Font = new Font("Microsoft YaHei UI", 9f);
            lblSub.Location = new Point(24, 42);
            header.Controls.Add(lblSub);

            var lblVer = new Label();
            lblVer.AutoSize = false;
            lblVer.TextAlign = ContentAlignment.MiddleRight;
            lblVer.Text = "v" + Program.AppVersion;
            lblVer.ForeColor = Color.FromArgb(139, 148, 158);
            lblVer.Font = new Font("Microsoft YaHei UI", 9f);
            lblVer.Bounds = new Rectangle(620, 22, 138, 22);
            header.Controls.Add(lblVer);

            // ---- 状态面板 ----
            statusPanel = new Panel();
            statusPanel.Location = new Point(20, 86);
            statusPanel.Size = new Size(740, 86);
            statusPanel.BackColor = C_Panel;
            statusPanel.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(statusPanel);

            lblDnsCaption = new Label();
            lblDnsCaption.AutoSize = true;
            lblDnsCaption.Text = "系统 DNS";
            lblDnsCaption.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            lblDnsCaption.ForeColor = C_Text;
            lblDnsCaption.Location = new Point(16, 15);
            statusPanel.Controls.Add(lblDnsCaption);

            lblDnsStatus = new Label();
            lblDnsStatus.AutoSize = false;
            lblDnsStatus.Text = "检测中…";
            lblDnsStatus.ForeColor = C_Muted;
            lblDnsStatus.AutoEllipsis = true;
            lblDnsStatus.Bounds = new Rectangle(108, 15, 466, 22);
            statusPanel.Controls.Add(lblDnsStatus);

            btnDnsFix = new Button();
            btnDnsFix.Text = "修复 DNS";
            btnDnsFix.Font = new Font("Microsoft YaHei UI", 9f);
            btnDnsFix.ForeColor = C_Text;
            btnDnsFix.BackColor = Color.White;
            btnDnsFix.FlatStyle = FlatStyle.Flat;
            btnDnsFix.FlatAppearance.BorderColor = C_Border;
            btnDnsFix.FlatAppearance.BorderSize = 1;
            btnDnsFix.Bounds = new Rectangle(598, 11, 114, 28);
            btnDnsFix.Cursor = Cursors.Hand;
            btnDnsFix.Visible = false;
            btnDnsFix.Click += new EventHandler(OnDnsFixClick);
            statusPanel.Controls.Add(btnDnsFix);

            lblHostsCaption = new Label();
            lblHostsCaption.AutoSize = true;
            lblHostsCaption.Text = "GitHub 直连";
            lblHostsCaption.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            lblHostsCaption.ForeColor = C_Text;
            lblHostsCaption.Location = new Point(16, 51);
            statusPanel.Controls.Add(lblHostsCaption);

            lblHostsStatus = new Label();
            lblHostsStatus.AutoSize = false;
            lblHostsStatus.Text = "检测中…";
            lblHostsStatus.ForeColor = C_Muted;
            lblHostsStatus.AutoEllipsis = true;
            lblHostsStatus.Bounds = new Rectangle(108, 51, 610, 22);
            statusPanel.Controls.Add(lblHostsStatus);

            // ---- 主按钮 ----
            btnAccel = new Button();
            btnAccel.Text = "一 键 加 速";
            btnAccel.Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold);
            btnAccel.ForeColor = Color.White;
            btnAccel.BackColor = C_Green;
            btnAccel.FlatStyle = FlatStyle.Flat;
            btnAccel.FlatAppearance.BorderSize = 0;
            btnAccel.FlatAppearance.MouseOverBackColor = C_GreenHover;
            btnAccel.Bounds = new Rectangle(20, 188, 180, 50);
            btnAccel.Cursor = Cursors.Hand;
            btnAccel.Click += new EventHandler(OnAccelClick);
            Controls.Add(btnAccel);

            btnRestore = new Button();
            btnRestore.Text = "恢复默认设置";
            btnRestore.Font = new Font("Microsoft YaHei UI", 10.5f);
            btnRestore.ForeColor = C_Text;
            btnRestore.BackColor = Color.White;
            btnRestore.FlatStyle = FlatStyle.Flat;
            btnRestore.FlatAppearance.BorderColor = C_Border;
            btnRestore.FlatAppearance.BorderSize = 1;
            btnRestore.Bounds = new Rectangle(212, 188, 150, 50);
            btnRestore.Cursor = Cursors.Hand;
            btnRestore.Click += new EventHandler(OnRestoreClick);
            Controls.Add(btnRestore);

            // ---- 选项 ----
            chkDnsFix = new CheckBox();
            chkDnsFix.AutoSize = true;
            chkDnsFix.Text = "DNS 异常时自动修复（推荐）";
            chkDnsFix.ForeColor = C_Text;
            chkDnsFix.Location = new Point(382, 190);
            chkDnsFix.CheckedChanged += new EventHandler(OnOptionChanged);
            Controls.Add(chkDnsFix);

            chkPolicy = new CheckBox();
            chkPolicy.AutoSize = true;
            chkPolicy.Text = "关闭浏览器“安全 DNS”干扰（Chrome / Edge / Firefox）";
            chkPolicy.ForeColor = C_Text;
            chkPolicy.Location = new Point(382, 213);
            chkPolicy.CheckedChanged += new EventHandler(OnOptionChanged);
            Controls.Add(chkPolicy);

            chkAuto = new CheckBox();
            chkAuto.AutoSize = true;
            chkAuto.Text = "登录 Windows 后自动刷新最优线路（计划任务）";
            chkAuto.ForeColor = C_Text;
            chkAuto.Location = new Point(382, 236);
            chkAuto.CheckedChanged += new EventHandler(OnAutoChanged);
            Controls.Add(chkAuto);

            tips = new ToolTip();
            tips.SetToolTip(chkDnsFix, "检测到系统 DNS 服务器无响应时，自动改为阿里 DNS 223.5.5.5 / 223.6.6.6 / 腾讯 119.29.29.29（可一键还原为自动获取）");
            tips.SetToolTip(chkPolicy, "浏览器启用“安全 DNS(DoH)”时会绕过 hosts 文件，关闭后 hosts 加速才能生效；可一键还原");
            tips.SetToolTip(chkAuto, "创建登录触发的计划任务（最高权限，静默运行），每次开机自动重测并刷新最优 IP");

            // ---- 结果列表 ----
            lv = new ListView();
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lv.MultiSelect = false;
            lv.HideSelection = false;
            lv.Font = new Font("Microsoft YaHei UI", 9f);
            lv.Bounds = new Rectangle(20, 286, 740, 184);
            lv.Columns.Add("域名", 196);
            lv.Columns.Add("最佳 IP", 128);
            lv.Columns.Add("延迟", 66);
            lv.Columns.Add("结果", 322);
            Controls.Add(lv);

            // ---- 日志 ----
            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.BackColor = C_Header;
            txtLog.ForeColor = Color.FromArgb(201, 209, 217);
            txtLog.BorderStyle = BorderStyle.FixedSingle;
            txtLog.Font = new Font("Consolas", 8.5f);
            txtLog.Bounds = new Rectangle(20, 482, 740, 96);
            Controls.Add(txtLog);

            lblFooter = new Label();
            lblFooter.AutoSize = true;
            lblFooter.Text = "写入 hosts 需要管理员权限 · 所有更改可在工具内一键还原 · 适用 Windows 10 / 11";
            lblFooter.ForeColor = C_Muted;
            lblFooter.Font = new Font("Microsoft YaHei UI", 8.5f);
            lblFooter.Location = new Point(20, 588);
            Controls.Add(lblFooter);

            Shown += new EventHandler(OnShown);
        }

        void OnShown(object sender, EventArgs e)
        {
            chkDnsFix.Checked = Config.Get("OptDnsFix", "1") == "1";
            chkPolicy.Checked = Config.Get("OptPolicy", "1") == "1";
            initializing = false;
            RefreshHostsStatus();
            AppendLog("工具已启动（" + (Core.IsAdmin() ? "管理员权限" : "标准权限") + "）");

            Task.Factory.StartNew(delegate
            {
                DnsDiagnosis diag = Core.CheckSystemDns();
                bool taskInstalled = Core.IsAutoTaskInstalled();
                Post(delegate
                {
                    UpdateDnsUi(diag);
                    initializing = true;
                    chkAuto.Checked = taskInstalled;
                    initializing = false;
                });
            });
        }

        void Post(Action a)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(a);
            }
            catch { }
        }

        void AppendLog(string s)
        {
            if (s == null) return;
            Post(delegate
            {
                try
                {
                    txtLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + s + "\r\n");
                }
                catch { }
            });
        }

        void RefreshHostsStatus()
        {
            string st = Core.GetHostsStatus();
            lblHostsStatus.Text = st;
            lblHostsStatus.ForeColor = st.StartsWith("已启用") ? C_Green : C_Muted;
        }

        void UpdateDnsUi(DnsDiagnosis diag)
        {
            lastDiag = diag;
            if (diag == null) return;
            if (diag.Ok)
            {
                lblDnsStatus.Text = diag.Summary;
                lblDnsStatus.ForeColor = C_Green;
                btnDnsFix.Visible = false;
            }
            else
            {
                lblDnsStatus.Text = diag.Summary;
                lblDnsStatus.ForeColor = C_Red;
                btnDnsFix.Visible = !busy;
            }
        }

        void SetBusyUi(bool b)
        {
            btnAccel.Enabled = !b;
            btnRestore.Enabled = !b;
            chkDnsFix.Enabled = !b;
            chkPolicy.Enabled = !b;
            chkAuto.Enabled = !b;
            btnDnsFix.Enabled = !b;
            btnAccel.Text = b ? "加速中…" : "一 键 加 速";
        }

        void OnOptionChanged(object sender, EventArgs e)
        {
            if (initializing) return;
            Config.Set("OptDnsFix", chkDnsFix.Checked ? "1" : "0");
            Config.Set("OptPolicy", chkPolicy.Checked ? "1" : "0");
        }

        void OnAutoChanged(object sender, EventArgs e)
        {
            if (initializing) return;
            if (chkAuto.Checked)
            {
                string err;
                if (Core.CreateAutoTask(Application.ExecutablePath, out err))
                {
                    AppendLog("已开启：登录 Windows 后自动刷新最优线路");
                }
                else
                {
                    AppendLog("创建计划任务失败：" + err);
                    initializing = true;
                    chkAuto.Checked = false;
                    initializing = false;
                }
            }
            else
            {
                string err;
                if (Core.DeleteAutoTask(out err)) AppendLog("已关闭登录自动刷新");
                else AppendLog("删除计划任务失败：" + err);
            }
        }

        void OnDnsFixClick(object sender, EventArgs e)
        {
            if (busy || lastDiag == null || lastDiag.Ok) return;
            busy = true;
            SetBusyUi(true);
            var bad = lastDiag.BadAdapters;
            AppendLog("正在修复系统 DNS…");
            Task.Factory.StartNew(delegate
            {
                string err = Core.FixSystemDns(bad);
                DnsDiagnosis diag = Core.CheckSystemDns();
                Post(delegate
                {
                    UpdateDnsUi(diag);
                    busy = false;
                    SetBusyUi(false);
                    if (lastDiag != null && !lastDiag.Ok) btnDnsFix.Visible = true;
                });
                if (err != null) AppendLog("DNS 修复失败：" + err);
                else AppendLog("系统 DNS 已修复为 223.5.5.5 / 223.6.6.6 / 119.29.29.29（可一键还原）");
            });
        }

        void OnAccelClick(object sender, EventArgs e)
        {
            if (busy) return;
            if (!Core.IsAdmin())
            {
                try
                {
                    Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--auto") { Verb = "runas" });
                }
                catch { }
                MessageBox.Show("该操作需要管理员权限，请重新以管理员身份运行本工具。", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            busy = true;
            SetBusyUi(true);
            btnDnsFix.Visible = false;
            lv.Items.Clear();
            AppendLog("开始：检测网络环境…");

            bool autoFixDns = chkDnsFix.Checked;
            bool fixPolicy = chkPolicy.Checked;

            Task.Factory.StartNew(delegate
            {
                try
                {
                    DnsDiagnosis diag = Core.CheckSystemDns();
                    Post(delegate { UpdateDnsUi(diag); });
                    if (!diag.Ok)
                    {
                        if (autoFixDns)
                        {
                            AppendLog("系统 DNS 异常（" + diag.Summary + "），正在自动修复…");
                            string err = Core.FixSystemDns(diag.BadAdapters);
                            if (err != null) AppendLog("DNS 修复失败：" + err);
                            else AppendLog("系统 DNS 已改为 223.5.5.5 / 223.6.6.6 / 119.29.29.29（可一键还原）");
                            diag = Core.CheckSystemDns();
                            Post(delegate { UpdateDnsUi(diag); });
                        }
                        else
                        {
                            AppendLog("提示：系统 DNS 异常，可能影响其他网站访问；可勾选“DNS 异常时自动修复”。");
                        }
                    }

                    List<DomainPick> picks = Core.ProbeAll(
                        delegate(string s) { AppendLog(s); },
                        delegate(DomainPick p) { Post(delegate { UpdatePickRow(p); }); });

                    string werr;
                    bool ok = Core.ApplyHosts(picks, delegate(string s) { AppendLog(s); }, out werr);
                    if (ok)
                    {
                        int n = 0;
                        foreach (var p in picks) if (p.Ip != null) n++;
                        AppendLog("已写入 hosts：" + n + " 个域名可用，并刷新 DNS 缓存");
                        Config.Set("LastAccel", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                        if (fixPolicy) Core.ApplyBrowserPolicies(delegate(string s) { AppendLog(s); });
                        AppendLog("完成。如浏览器仍访问缓慢，请重启浏览器后再试。");
                    }
                    else
                    {
                        AppendLog("写入 hosts 失败：" + werr + "（请检查杀毒软件是否锁定了 hosts 文件）");
                    }
                    Post(delegate { RefreshHostsStatus(); });
                }
                catch (Exception ex)
                {
                    AppendLog("运行出错：" + ex.Message);
                }
                finally
                {
                    Post(delegate
                    {
                        busy = false;
                        SetBusyUi(false);
                        if (lastDiag != null && !lastDiag.Ok) btnDnsFix.Visible = true;
                    });
                }
            });
        }

        void UpdatePickRow(DomainPick p)
        {
            ListViewItem item = null;
            foreach (ListViewItem it in lv.Items)
            {
                if (it.Tag != null && (string)it.Tag == p.Domain) { item = it; break; }
            }
            if (item == null)
            {
                item = new ListViewItem(p.Domain);
                item.Tag = p.Domain;
                item.SubItems.Add("");
                item.SubItems.Add("");
                item.SubItems.Add("");
                lv.Items.Add(item);
            }
            if (p.Ip != null)
            {
                item.SubItems[1].Text = p.Ip;
                item.SubItems[2].Text = p.Ms + " ms";
                item.SubItems[3].Text = "✓ 直连可用";
                item.SubItems[3].ForeColor = C_Green;
            }
            else
            {
                item.SubItems[1].Text = "—";
                item.SubItems[2].Text = "—";
                item.SubItems[3].Text = "✗ 不可用（" + p.Error + "）";
                item.SubItems[3].ForeColor = C_Red;
            }
        }

        void OnRestoreClick(object sender, EventArgs e)
        {
            if (busy) return;
            if (!Core.IsAdmin())
            {
                MessageBox.Show("该操作需要管理员权限，请重新以管理员身份运行本工具。", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            DialogResult dr = MessageBox.Show(
                "将移除本工具写入的 hosts 加速记录、浏览器策略以及 DNS 修复设置，恢复为系统默认。\n\n是否继续？",
                Program.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (dr != DialogResult.OK) return;

            busy = true;
            SetBusyUi(true);
            AppendLog("正在还原设置…");
            Task.Factory.StartNew(delegate
            {
                string err;
                Core.RestoreHosts(delegate(string s) { AppendLog(s); }, out err);
                Core.RestoreBrowserPolicies(delegate(string s) { AppendLog(s); });
                Core.RestoreSystemDns(delegate(string s) { AppendLog(s); });
                DnsDiagnosis diag = Core.CheckSystemDns();
                Post(delegate
                {
                    RefreshHostsStatus();
                    UpdateDnsUi(diag);
                    lv.Items.Clear();
                    AppendLog("已还原为系统默认设置");
                    busy = false;
                    SetBusyUi(false);
                });
            });
        }
    }
}
