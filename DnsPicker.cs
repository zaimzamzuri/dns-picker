// DNS Picker - tests which DNS service answers fastest from this PC, switches to it,
// and can switch back to the settings you had before.
// Build: run build.bat (uses the C# compiler that ships with Windows, no install needed).
// Note: written in C# 5 syntax so the built-in .NET Framework compiler can build it.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("DNS Picker")]
[assembly: AssemblyDescription("Finds the fastest DNS service for this PC and switches to it")]
[assembly: AssemblyProduct("DNS Picker")]
[assembly: AssemblyVersion("1.0.2.0")]
[assembly: AssemblyFileVersion("1.0.2.0")]

namespace DnsPicker
{
    static class Program
    {
        // DnsPicker.exe                        -> open the window
        // DnsPicker.exe --set <log> <spec>...  -> change DNS settings (the window runs this as administrator)
        // DnsPicker.exe --make-icon <file>     -> write app.ico (used when building)
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--set") return Changer.Run(args);
            if (args.Length == 2 && args[0] == "--make-icon") { Icons.SaveIco(args[1]); return 0; }

            Native.UseSystemDpi();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }
    }

    // ------------------------------------------------------------------ regions

    class DnsRegion
    {
        public string Key, Name;
        public HashSet<string> Countries;

        DnsRegion(string key, string name, string countries)
        {
            Key = key;
            Name = name;
            Countries = new HashSet<string>(countries.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
        }

        public const string World = "world", Everywhere = "all";

        public static readonly DnsRegion[] All =
        {
            new DnsRegion(World, "Worldwide services only", ""),
            new DnsRegion("asia", "Asia", "AF BD BN BT HK ID IN JP KH KP KR LA LK MM MN MO MV MY NP PH PK SG TH TL TW VN"),
            new DnsRegion("china", "China", "CN"),
            new DnsRegion("europe", "Europe",
                "AD AL AM AT AX AZ BA BE BG CH CY CZ DE DK EE ES FI FO FR GB GE GG GI GR HR HU IE IM IS IT JE " +
                "LI LT LU LV MC MD ME MK MT NL NO PL PT RO RS SE SI SJ SK SM TR UA VA XK"),
            new DnsRegion("russia", "Russia and nearby", "RU BY KZ KG TJ TM UZ"),
            new DnsRegion("namerica", "North America", "US CA BM GL PM"),
            new DnsRegion("latam", "Latin America",
                "MX GT BZ SV HN NI CR PA CU DO HT JM TT BS BB AG DM GD KN LC VC AR BO BR CL CO EC GY PY PE SR UY VE " +
                "PR AW CW KY TC VG VI GP MQ GF"),
            new DnsRegion("mea", "Middle East and Africa",
                "AE SA QA KW BH OM YE IR IQ SY JO LB IL PS EG DZ MA TN LY SD SS NG GH KE ZA ET TZ UG RW BI CD CG CM " +
                "CI SN ML NE BF TD MR GM GN GW SL LR TG BJ GA GQ CF AO ZM ZW MW MZ MG MU SC KM DJ SO ER NA BW LS SZ CV ST RE YT"),
            new DnsRegion("oceania", "Oceania", "AU NZ FJ PG SB VU WS TO KI FM MH NR PW TV NC PF GU MP AS CK NU"),
            new DnsRegion(Everywhere, "Every region (slower)", ""),
        };

        public static DnsRegion Find(string key)
        {
            return All.FirstOrDefault(r => r.Key == key) ?? All[0];
        }

        // From the "Country or region" setting in Windows.
        public static string CountryCode()
        {
            try
            {
                var sb = new StringBuilder(16);
                if (Native.GetUserDefaultGeoName(sb, sb.Capacity) > 0 && sb.Length == 2) return sb.ToString().ToUpperInvariant();
            }
            catch (Exception) { } // older Windows
            try { return RegionInfo.CurrentRegion.TwoLetterISORegionName.ToUpperInvariant(); }
            catch (Exception) { return ""; }
        }

        public static string Detect()
        {
            string cc = CountryCode();
            var r = All.FirstOrDefault(x => x.Countries.Contains(cc));
            return r != null ? r.Key : World;
        }
    }

    // ------------------------------------------------------------------ DNS services

    enum Filter { None, Security, Ads, Family }

    class Service
    {
        public string Name;
        public Filter Filter;
        public string Blocks = "-";
        public string[] V4 = new string[0];
        public string[] V6 = new string[0];
        public string[] Regions = new string[0];  // empty = worldwide
        public bool Automatic;   // "whatever the router hands out" (DHCP)
        public bool Current;     // what answers this PC's lookups right now

        // what the speed test sends its lookups to
        public string Probe;
        public bool ProbeV6;

        // speed test results
        public bool Tested;
        public double Popular = -1, Fresh = -1;   // median milliseconds
        public int Asked, Answered, FreshWithAnswer;
        public bool RedirectsTypos;
        public bool? V6Works;
        public double Score = double.MaxValue;    // lower is better

        public Service(string name, Filter filter, string blocks, string[] v4, string[] v6)
        {
            Name = name;
            Filter = filter;
            Blocks = blocks;
            V4 = v4;
            V6 = v6;
        }

        public int AnsweredPercent { get { return Asked == 0 ? 0 : (int)Math.Round(Answered * 100.0 / Asked); } }
        public bool Usable { get { return Tested && Answered > 0 && AnsweredPercent >= 80; } }
        public bool Recommendable { get { return Usable && (Filter == Filter.None || Filter == Filter.Security); } }
        public bool Worldwide { get { return Regions.Length == 0; } }

        public void ClearResults()
        {
            Tested = false;
            Popular = Fresh = -1;
            Asked = Answered = FreshWithAnswer = 0;
            RedirectsTypos = false;
            V6Works = null;
            Score = double.MaxValue;
        }

        static Service Make(string name, Filter filter, string blocks, string v4, string v6, string regions)
        {
            var s = new Service(name, filter, blocks, Adapter.SplitList(v4), Adapter.SplitList(v6));
            s.Regions = Adapter.SplitList(regions);
            return s;
        }

        // Every service DNS Picker knows. Worldwide ones run large networks with servers on every continent.
        public static List<Service> Catalog()
        {
            return new List<Service>
            {
                // ---- worldwide
                Make("Cloudflare", Filter.None, "-", "1.1.1.1 1.0.0.1", "2606:4700:4700::1111 2606:4700:4700::1001", ""),
                Make("Cloudflare Security", Filter.Security, "malware", "1.1.1.2 1.0.0.2", "2606:4700:4700::1112 2606:4700:4700::1002", ""),
                Make("Cloudflare Family", Filter.Family, "malware, adult", "1.1.1.3 1.0.0.3", "2606:4700:4700::1113 2606:4700:4700::1003", ""),
                Make("Google", Filter.None, "-", "8.8.8.8 8.8.4.4", "2001:4860:4860::8888 2001:4860:4860::8844", ""),
                Make("Quad9", Filter.Security, "malware", "9.9.9.9 149.112.112.112", "2620:fe::fe 2620:fe::9", ""),
                Make("Quad9 Unfiltered", Filter.None, "-", "9.9.9.10 149.112.112.10", "2620:fe::10 2620:fe::fe:10", ""),
                Make("OpenDNS", Filter.Security, "phishing", "208.67.222.222 208.67.220.220", "2620:119:35::35 2620:119:53::53", ""),
                Make("OpenDNS FamilyShield", Filter.Family, "adult", "208.67.222.123 208.67.220.123", "2620:119:35::123 2620:119:53::123", ""),
                Make("CleanBrowsing Security", Filter.Security, "malware", "185.228.168.9 185.228.169.9", "2a0d:2a00:1::2 2a0d:2a00:2::2", ""),
                Make("CleanBrowsing Family", Filter.Family, "malware, adult", "185.228.168.168 185.228.169.168", "2a0d:2a00:1:: 2a0d:2a00:2::", ""),
                Make("AdGuard", Filter.Ads, "ads, trackers", "94.140.14.14 94.140.15.15", "2a10:50c0::ad1:ff 2a10:50c0::ad2:ff", ""),
                Make("AdGuard Unfiltered", Filter.None, "-", "94.140.14.140 94.140.14.141", "2a10:50c0::1:ff 2a10:50c0::2:ff", ""),
                Make("AdGuard Family", Filter.Family, "ads, adult", "94.140.14.15 94.140.15.16", "2a10:50c0::bad1:ff 2a10:50c0::bad2:ff", ""),
                Make("Control D", Filter.None, "-", "76.76.2.0 76.76.10.0", "2606:1a40:: 2606:1a40:1::", ""),
                Make("Control D Malware", Filter.Security, "malware", "76.76.2.1 76.76.10.1", "2606:1a40::1 2606:1a40:1::1", ""),
                Make("Control D Ads", Filter.Ads, "ads, trackers", "76.76.2.2 76.76.10.2", "2606:1a40::2 2606:1a40:1::2", ""),
                Make("Control D Family", Filter.Family, "ads, adult", "76.76.2.4 76.76.10.4", "2606:1a40::4 2606:1a40:1::4", ""),

                // ---- regional
                Make("Quad101 (Taiwan)", Filter.None, "-", "101.101.101.101 101.102.103.104", "2001:de4::101 2001:de4::102", "asia"),
                Make("DNS.SB", Filter.None, "-", "185.222.222.222 45.11.45.11", "2a09:: 2a11::", "asia europe"),
                Make("Gcore", Filter.None, "-", "95.85.95.85 2.56.220.2", "2a03:90c0:999d::1 2a03:90c0:9992::1", "asia europe"),
                Make("AliDNS", Filter.None, "-", "223.5.5.5 223.6.6.6", "2400:3200::1 2400:3200:baba::1", "china"),
                Make("DNSPod (Tencent)", Filter.None, "-", "119.29.29.29 119.28.28.28", "2402:4e00::", "china"),
                Make("DNS4EU", Filter.None, "-", "86.54.11.100 86.54.11.200", "2a13:1001::86:54:11:100 2a13:1001::86:54:11:200", "europe"),
                Make("DNS4EU Protective", Filter.Security, "malware", "86.54.11.1 86.54.11.201", "2a13:1001::86:54:11:1 2a13:1001::86:54:11:201", "europe"),
                Make("DNS.WATCH", Filter.None, "-", "84.200.69.80 84.200.70.40", "2001:1608:10:25::1c04:b12f 2001:1608:10:25::9249:d69b", "europe"),
                Make("CZ.NIC ODVR", Filter.None, "-", "193.17.47.1 185.43.135.1", "2001:148f:ffff::1 2001:148f:fffe::1", "europe"),
                Make("Yandex", Filter.None, "-", "77.88.8.8 77.88.8.1", "2a02:6b8::feed:0ff 2a02:6b8:0:1::feed:0ff", "russia"),
                Make("Yandex Family", Filter.Family, "malware, adult", "77.88.8.7 77.88.8.3", "2a02:6b8::feed:a11 2a02:6b8:0:1::feed:a11", "russia"),
                Make("CIRA Canadian Shield", Filter.None, "-", "149.112.121.10 149.112.122.10", "2620:10a:80bb::10 2620:10a:80bc::10", "namerica"),
                Make("CIRA Shield Protected", Filter.Security, "malware", "149.112.121.20 149.112.122.20", "2620:10a:80bb::20 2620:10a:80bc::20", "namerica"),
                Make("CIRA Shield Family", Filter.Family, "malware, adult", "149.112.121.30 149.112.122.30", "2620:10a:80bb::30 2620:10a:80bc::30", "namerica"),
                Make("UltraDNS", Filter.None, "-", "64.6.64.6 64.6.65.6", "2620:74:1b::1:1 2620:74:1c::2:2", "namerica latam"),
                Make("UltraDNS Threat Protection", Filter.Security, "malware", "156.154.70.2 156.154.71.2", "2610:a1:1018::2 2610:a1:1019::2", "namerica latam"),
                Make("UltraDNS Family", Filter.Family, "malware, adult", "156.154.70.3 156.154.71.3", "2610:a1:1018::3 2610:a1:1019::3", "namerica latam"),
                Make("Hurricane Electric", Filter.None, "-", "74.82.42.42", "2001:470:20::2", "namerica europe"),
            };
        }

        // The services worth testing for a region: the worldwide ones plus that region's own.
        public static List<Service> ForRegion(string region, bool withFiltering)
        {
            return Catalog().Where(s =>
                    (s.Worldwide || region == DnsRegion.Everywhere || s.Regions.Contains(region)) &&
                    (withFiltering || s.Filter == Filter.None || s.Filter == Filter.Security))
                .ToList();
        }

        // Do two address lists share an address? (compares parsed addresses, ignoring "%scope")
        public static bool Overlaps(IEnumerable<string> a, IEnumerable<string> b)
        {
            var set = new HashSet<string>(a.Select(Normalize).Where(x => x != null));
            return b.Select(Normalize).Any(x => x != null && set.Contains(x));
        }

        static string Normalize(string address)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(Adapter.StripScope(address ?? ""), out ip)) return null;
            return ip.ToString().ToLowerInvariant();
        }
    }

    // ------------------------------------------------------------------ network adapters

    // A connected network adapter and how its DNS is set up.
    class Adapter
    {
        public string Id;          // {GUID}
        public string Name;        // "Ethernet"
        public int Index;          // interface index (same for IPv4 and IPv6)
        public bool HasIPv6;       // has a public IPv6 address
        public string V4Setting = "dhcp", V6Setting = "dhcp";   // "dhcp" (automatic) or "a,b" (set by hand)
        public string[] RouterDns = new string[0];              // IPv4 DNS the router hands out
        public List<string> InUse = new List<string>();         // DNS servers Windows uses right now (may carry "%scope")

        const string V4Key = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";
        const string V6Key = @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\";

        // Adapters that are up and reach the internet (have a default gateway).
        public static List<Adapter> Connected()
        {
            var result = new List<Adapter>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var type = ni.NetworkInterfaceType;
                if (type == NetworkInterfaceType.Loopback || type == NetworkInterfaceType.Tunnel || type == NetworkInterfaceType.Ppp) continue;
                IPInterfaceProperties ip;
                try { ip = ni.GetIPProperties(); } catch (NetworkInformationException) { continue; }
                bool hasGateway = ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                              && !g.Address.Equals(IPAddress.Any));
                if (!hasGateway) continue;

                var a = new Adapter();
                a.Id = ni.Id;
                a.Name = ni.Name;
                try { a.Index = ip.GetIPv4Properties().Index; } catch (NetworkInformationException) { continue; }
                a.HasIPv6 = ip.UnicastAddresses.Any(u => IsPublicIPv6(u.Address));
                foreach (var d in ip.DnsAddresses) a.InUse.Add(d.ToString());
                a.V4Setting = ReadSetting(V4Key + ni.Id);
                a.V6Setting = ReadSetting(V6Key + ni.Id);
                a.RouterDns = SplitList(ReadValue(V4Key + ni.Id, "DhcpNameServer"));
                result.Add(a);
            }
            return result;
        }

        // The current interface index of an adapter, or -1 if it isn't there.
        public static int IndexOf(string id)
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!string.Equals(ni.Id, id, StringComparison.OrdinalIgnoreCase)) continue;
                try { return ni.GetIPProperties().GetIPv4Properties().Index; }
                catch (Exception) { return -1; }
            }
            return -1;
        }

        public string[] InUse6Raw { get { return InUse.Where(s => s.Contains(':')).Distinct().ToArray(); } }
        public string[] InUse6 { get { return InUse6Raw.Select(StripScope).Distinct().ToArray(); } }

        // Windows asks an adapter's IPv6 DNS servers before its IPv4 ones.
        public bool AsksIPv6First { get { return InUse6Raw.Length > 0; } }

        static bool IsPublicIPv6(IPAddress a)
        {
            if (a.AddressFamily != AddressFamily.InterNetworkV6) return false;
            byte first = a.GetAddressBytes()[0];
            return (first & 0xE0) == 0x20; // 2000::/3, global unicast
        }

        static string ReadSetting(string key)
        {
            var list = SplitList(ReadValue(key, "NameServer"));
            return list.Length == 0 ? "dhcp" : string.Join(",", list);
        }

        static string ReadValue(string key, string name)
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(key))
                    return k == null ? "" : (k.GetValue(name) as string ?? "");
            }
            catch (Exception) { return ""; }
        }

        public static string[] SplitList(string s)
        {
            return (s ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        }

        public static string StripScope(string address)
        {
            int p = address.IndexOf('%');
            return p < 0 ? address : address.Substring(0, p);
        }

        public static bool IsPrivate(string address)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(StripScope(address), out ip)) return false;
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
        }
    }

    // ------------------------------------------------------------------ saved files

    static class AppFiles
    {
        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DnsPicker"); }
        }
    }

    // Remembers the region and filter choice.
    static class Prefs
    {
        public static string Region = "";        // "" = detect from Windows
        public static bool WithFiltering;

        static string FilePath { get { return Path.Combine(AppFiles.Dir, "settings.ini"); } }

        public static void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    if (k == "region") Region = v;
                    else if (k == "filtering") WithFiltering = v == "1";
                }
            }
            catch (Exception) { }
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(AppFiles.Dir);
                File.WriteAllLines(FilePath, new[] { "region=" + Region, "filtering=" + (WithFiltering ? "1" : "0") });
            }
            catch (Exception) { }
        }
    }

    // The settings you had before DNS Picker first changed anything, so they can be restored.
    static class Backup
    {
        public class Entry { public string Id, Name, V4, V6; }

        static string FilePath { get { return Path.Combine(AppFiles.Dir, "original-dns.ini"); } }

        public static bool Exists { get { return Load().Count > 0; } }

        public static List<Entry> Load()
        {
            var list = new List<Entry>();
            try
            {
                if (!File.Exists(FilePath)) return list;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    if (!line.StartsWith("adapter=")) continue;
                    var p = line.Substring(8).Split('|');
                    if (p.Length != 4) continue;
                    var e = new Entry();
                    e.Id = p[0]; e.Name = p[1]; e.V4 = p[2]; e.V6 = p[3];
                    list.Add(e);
                }
            }
            catch (Exception) { }
            return list;
        }

        // Saves the current settings of adapters that aren't saved yet. Never overwrites a saved original.
        public static void SaveIfMissing(List<Adapter> adapters)
        {
            var list = Load();
            bool changed = false;
            foreach (var a in adapters)
            {
                if (list.Any(x => string.Equals(x.Id, a.Id, StringComparison.OrdinalIgnoreCase))) continue;
                var e = new Entry();
                e.Id = a.Id; e.Name = a.Name.Replace('|', '/'); e.V4 = a.V4Setting; e.V6 = a.V6Setting;
                list.Add(e);
                changed = true;
            }
            if (!changed) return;
            Directory.CreateDirectory(AppFiles.Dir);
            var lines = new List<string>();
            lines.Add("# Your DNS settings from before DNS Picker changed them. \"dhcp\" means automatic.");
            foreach (var e in list) lines.Add("adapter=" + e.Id + "|" + e.Name + "|" + e.V4 + "|" + e.V6);
            File.WriteAllLines(FilePath, lines);
        }

        public static void Delete()
        {
            try { File.Delete(FilePath); } catch (Exception) { }
        }
    }

    // ------------------------------------------------------------------ speed test

    struct Reply
    {
        public bool Ok;
        public double Ms;
        public int Rcode, Answers;
        public static readonly Reply None = new Reply();
    }

    // Sends plain DNS queries over UDP to one server and times the answers.
    class Querier : IDisposable
    {
        readonly Socket socket;
        readonly EndPoint server;
        readonly Random random = new Random(Guid.NewGuid().GetHashCode());
        readonly byte[] buffer = new byte[2048];

        Querier(IPAddress address)
        {
            socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            server = new IPEndPoint(address, 53);
        }

        // Accepts "1.1.1.1", "2606:4700::1111" and link-local "fe80::1%18".
        public static Querier Open(string address)
        {
            IPAddress ip;
            if (address == null || !IPAddress.TryParse(address, out ip)) return null;
            try { return new Querier(ip); } catch (SocketException) { return null; }
        }

        public Reply Ask(string name)
        {
            ushort id = (ushort)random.Next(65536);
            byte[] query = Build(id, name);
            var sw = Stopwatch.StartNew();
            try { socket.SendTo(query, server); } catch (SocketException) { return Reply.None; }
            while (true)
            {
                int left = Bench.TimeoutMs - (int)sw.ElapsedMilliseconds;
                if (left <= 0) return Reply.None;
                socket.ReceiveTimeout = left;
                EndPoint from = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                int n;
                try { n = socket.ReceiveFrom(buffer, ref from); }
                catch (SocketException) { return Reply.None; }
                // ignore anything that isn't the answer to this query (e.g. a late answer to an earlier one)
                if (n < 12 || buffer[0] != (byte)(id >> 8) || buffer[1] != (byte)id || (buffer[2] & 0x80) == 0) continue;
                var r = new Reply();
                r.Ms = sw.Elapsed.TotalMilliseconds;
                r.Rcode = buffer[3] & 0x0F;
                r.Answers = (buffer[6] << 8) | buffer[7];
                r.Ok = r.Rcode == 0 || r.Rcode == 3; // found, or "no such name"
                return r;
            }
        }

        static byte[] Build(ushort id, string name)
        {
            var ms = new MemoryStream();
            ms.WriteByte((byte)(id >> 8)); ms.WriteByte((byte)id);
            ms.WriteByte(0x01); ms.WriteByte(0x00);               // standard query, recursion desired
            ms.WriteByte(0); ms.WriteByte(1);                     // 1 question
            for (int i = 0; i < 6; i++) ms.WriteByte(0);          // no answers / authority / additional
            foreach (var label in name.Split('.'))
            {
                var bytes = Encoding.ASCII.GetBytes(label);
                ms.WriteByte((byte)bytes.Length);
                ms.Write(bytes, 0, bytes.Length);
            }
            ms.WriteByte(0);
            ms.WriteByte(0); ms.WriteByte(1);                     // type A
            ms.WriteByte(0); ms.WriteByte(1);                     // class IN
            return ms.ToArray();
        }

        public void Dispose() { socket.Close(); }
    }

    static class Bench
    {
        public const int TimeoutMs = 1000;

        // Each service gets its lookups over a few parallel "lanes", so slow services don't make the test drag.
        const int Lanes = 4;

        // Sites lots of people visit: a big DNS service usually has these ready in memory.
        static readonly string[] PopularNames =
        {
            "google.com", "youtube.com", "facebook.com", "instagram.com", "whatsapp.com", "wikipedia.org",
            "amazon.com", "netflix.com", "tiktok.com", "x.com", "reddit.com", "microsoft.com",
            "apple.com", "linkedin.com", "github.com", "openai.com", "bing.com", "yahoo.com",
            "twitch.tv", "spotify.com", "zoom.us", "discord.com", "steampowered.com", "office.com",
            "live.com", "adobe.com", "paypal.com", "pinterest.com", "roblox.com", "canva.com",
        };

        // Made-up names under these get looked up from scratch, which shows how fast a service is
        // at names it has never seen.
        static readonly string[] FreshZones = { "google.com", "microsoft.com", "apple.com", "amazon.com", "youtube.com" };
        const int FreshPerZone = 2;

        class Counter { public int Done; }

        class Tally
        {
            public readonly List<double> Popular = new List<double>(), Fresh = new List<double>();
            public int Asked, Answered, FreshWithAnswer;
            public bool Good { get { return Answered > 0 && Answered * 100 >= Asked * 80; } }
        }

        // Tests every service at the same time (each one gets the same names), then scores them.
        // Each service's Probe says where to send the lookups.
        public static void Run(List<Service> services, Action<int, int> progress)
        {
            var rnd = new Random();
            var names = new List<string>(PopularNames);
            foreach (var z in FreshZones)
                for (int i = 0; i < FreshPerZone; i++) names.Add(RandomLabel(rnd) + "." + z);

            var targets = services.Where(s => s.Probe != null).ToList();
            foreach (var s in services) s.ClearResults();
            int total = Math.Max(1, names.Count * targets.Count);
            var counter = new Counter();
            Action step = delegate { progress(Interlocked.Increment(ref counter.Done), total); };

            var threads = new List<Thread>();
            foreach (var s in targets)
            {
                var service = s;
                var t = new Thread(() => TestOne(service, names, step));
                t.IsBackground = true;
                threads.Add(t);
                t.Start();
            }
            foreach (var t in threads) t.Join();

            // A service that "finds" made-up names sends typos to its own pages (usually ads).
            int freshCount = names.Count - PopularNames.Length;
            int normal = targets.Count(s => s.FreshWithAnswer * 2 < freshCount);
            foreach (var s in targets)
            {
                s.RedirectsTypos = normal * 2 > targets.Count && s.FreshWithAnswer * 2 >= freshCount;
                if (s.Answered == 0) { s.Score = double.MaxValue; continue; }
                // Overall: mostly popular sites, partly new ones; every unanswered lookup costs extra.
                s.Score = 0.6 * s.Popular + 0.4 * s.Fresh + (100 - s.AnsweredPercent) * 10;
            }
        }

        static void TestOne(Service s, List<string> names, Action step)
        {
            var tally = Measure(s.Probe, names, step);
            bool? v6 = null;
            if (s.ProbeV6)
            {
                v6 = tally.Good;
                // IPv6 doesn't work for this one from here: time it over IPv4 instead.
                if (!tally.Good && s.V4.Length > 0)
                {
                    tally = Measure(s.V4[0], names, delegate { });
                    s.ProbeV6 = false;
                }
            }

            s.Asked = tally.Asked;
            s.Answered = tally.Answered;
            s.FreshWithAnswer = tally.FreshWithAnswer;
            s.Popular = Median(tally.Popular);
            s.Fresh = Median(tally.Fresh);
            s.V6Works = s.Automatic ? null : v6;
            s.Tested = true;
        }

        static Tally Measure(string address, List<string> names, Action step)
        {
            var tally = new Tally();
            var gate = new object();
            var lanes = new List<Thread>();
            for (int lane = 0; lane < Lanes; lane++)
            {
                int first = lane;
                var t = new Thread(() =>
                {
                    int laneAsked = 0, laneAnswered = 0;
                    using (var q = Querier.Open(address))
                    {
                        if (q != null) q.Ask("example.com"); // warm-up, not counted
                        for (int i = first; i < names.Count; i += Lanes)
                        {
                            // a server that hasn't answered anything isn't going to: skip the rest quickly
                            if (laneAsked >= 4 && laneAnswered == 0) { step(); continue; }
                            var r = q == null ? Reply.None : q.Ask(names[i]);
                            laneAsked++;
                            lock (gate)
                            {
                                tally.Asked++;
                                if (r.Ok)
                                {
                                    tally.Answered++;
                                    laneAnswered++;
                                    if (i < PopularNames.Length) tally.Popular.Add(r.Ms);
                                    else
                                    {
                                        tally.Fresh.Add(r.Ms);
                                        if (r.Rcode == 0 && r.Answers > 0) tally.FreshWithAnswer++;
                                    }
                                }
                            }
                            step();
                        }
                    }
                });
                t.IsBackground = true;
                lanes.Add(t);
                t.Start();
            }
            foreach (var t in lanes) t.Join();
            return tally;
        }

        static double Median(List<double> values)
        {
            if (values.Count == 0) return TimeoutMs;
            values.Sort();
            int m = values.Count / 2;
            return values.Count % 2 == 1 ? values[m] : (values[m - 1] + values[m]) / 2;
        }

        static string RandomLabel(Random rnd)
        {
            const string chars = "abcdefghijklmnopqrstuvwxyz0123456789";
            var sb = new StringBuilder("dnspicker-");
            for (int i = 0; i < 12; i++) sb.Append(chars[rnd.Next(chars.Length)]);
            return sb.ToString();
        }
    }

    // ------------------------------------------------------------------ changing DNS (as administrator)

    static class Changer
    {
        // Spec per adapter: "<ifIndex>;<ipv4>;<ipv6>", where each part is "dhcp", "keep", or "a,b".
        public static Process StartElevated(List<string> specs, string logPath)
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath,
                "--set \"" + logPath + "\" " + string.Join(" ", specs));
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            return Process.Start(psi);
        }

        public static int Run(string[] args)
        {
            string logPath = args[1];
            var log = new StringBuilder();
            bool ok = true;
            for (int i = 2; i < args.Length; i++)
            {
                var p = args[i].Split(';');
                int index;
                if (p.Length != 3 || !int.TryParse(p[0], out index) || index <= 0)
                {
                    log.AppendLine("Bad request: " + args[i]);
                    ok = false;
                    continue;
                }
                ok &= Set(log, "ipv4", index, p[1]);
                ok &= Set(log, "ipv6", index, p[2]);
            }
            if (!Native.FlushDnsCache()) log.AppendLine("Couldn't clear the DNS cache (not a problem, it refreshes by itself).");
            try { File.WriteAllText(logPath, log.ToString()); } catch (Exception) { }
            return ok ? 0 : 1;
        }

        static bool Set(StringBuilder log, string family, int index, string setting)
        {
            if (setting == "keep") return true;
            string target = "interface " + family + " ";
            if (setting == "dhcp")
                return Netsh(log, target + "set dnsservers name=" + index + " source=dhcp");

            var addresses = setting.Split(',');
            foreach (var a in addresses)
            {
                IPAddress ip;
                bool want6 = family == "ipv6";
                if (a.Any(c => !(char.IsDigit(c) || c == '.' || c == ':' || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    || !IPAddress.TryParse(a, out ip)
                    || (ip.AddressFamily == AddressFamily.InterNetworkV6) != want6)
                {
                    log.AppendLine("Not a valid " + family + " address: " + a);
                    return false;
                }
            }
            bool ok = Netsh(log, target + "set dnsservers name=" + index + " source=static address=" + addresses[0] +
                                 " register=primary validate=no");
            for (int i = 1; i < addresses.Length && ok; i++)
                ok = Netsh(log, target + "add dnsservers name=" + index + " address=" + addresses[i] +
                                " index=" + (i + 1) + " validate=no");
            return ok;
        }

        static bool Netsh(StringBuilder log, string arguments)
        {
            log.AppendLine("> netsh " + arguments);
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (var p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    if (output.Trim().Length > 0) log.AppendLine(output.Trim());
                    return p.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                log.AppendLine(ex.Message);
                return false;
            }
        }
    }

    // ------------------------------------------------------------------ window

    class MainForm : Form
    {
        static readonly Color HintColor = Color.FromArgb(96, 96, 96);
        static readonly Color GoodColor = Color.FromArgb(16, 124, 16);
        static readonly Color WarnColor = Color.FromArgb(196, 43, 28);

        class RegionItem
        {
            public DnsRegion Region;
            public bool Detected;
            public override string ToString() { return Region.Name + (Detected ? " (your region)" : ""); }
        }

        readonly float scale;
        readonly int contentWidth;
        readonly Font titleFont, sectionFont, smallFont, boldFont;
        readonly Label connectionLabel, inUseLabel, statusLabel, resultLabel, backupLabel;
        readonly ComboBox regionBox;
        readonly CheckBox filteringBox;
        readonly ProgressBar progress;
        readonly ListView list;
        readonly Button testButton, useButton, restoreButton, closeButton;
        readonly string detectedRegion;

        List<Adapter> adapters = new List<Adapter>();
        List<Service> services = new List<Service>();
        bool busy, tested;

        int S(int px) { return (int)Math.Round(px * scale); }

        public MainForm()
        {
            scale = Native.SystemDpi() / 96f;
            contentWidth = S(726);
            Prefs.Load();
            detectedRegion = DnsRegion.Detect();

            Font = SystemFonts.MessageBoxFont;
            titleFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.6f, FontStyle.Bold);
            sectionFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.05f, FontStyle.Bold);
            smallFont = new Font(Font.FontFamily, Font.SizeInPoints * 0.92f);
            boldFont = new Font(Font, FontStyle.Bold);

            Text = "DNS Picker";
            Icon = Icons.MakeMultiSize();
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = SystemColors.Window;

            var root = new TableLayoutPanel();
            root.ColumnCount = 1;
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.Padding = new Padding(S(22), S(14), S(22), S(14));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            AddLabel(root, "DNS Picker", titleFont, SystemColors.ControlText, 0);
            AddLabel(root, "Finds the fastest DNS service for this PC and switches to it. You can switch back anytime.",
                     null, HintColor, S(2));

            // ---- connection
            AddLabel(root, "Your connection", sectionFont, SystemColors.ControlText, S(16));
            connectionLabel = AddLabel(root, "", null, SystemColors.ControlText, S(4));
            inUseLabel = AddLabel(root, "", boldFont, SystemColors.ControlText, S(6));

            // ---- speed test
            AddLabel(root, "Speed test", sectionFont, SystemColors.ControlText, S(16));
            AddLabel(root, "Every DNS service gets the same lookups at the same time, the way Windows would use it " +
                           "(over IPv6 if your connection has it). Lower times are better.", null, HintColor, S(2));

            var regionLabel = new Label();
            regionLabel.Text = "Services for:";
            regionLabel.AutoSize = true;
            regionLabel.Anchor = AnchorStyles.Left;
            regionLabel.Margin = new Padding(0, 0, S(8), 0);
            regionBox = new ComboBox();
            regionBox.DropDownStyle = ComboBoxStyle.DropDownList;
            regionBox.Width = S(230);
            regionBox.Anchor = AnchorStyles.Left;
            regionBox.Margin = new Padding(0);
            string chosen = Prefs.Region.Length > 0 ? Prefs.Region : detectedRegion;
            foreach (var r in DnsRegion.All)
            {
                var item = new RegionItem();
                item.Region = r;
                item.Detected = r.Key == detectedRegion && r.Key != DnsRegion.World;
                regionBox.Items.Add(item);
                if (r.Key == chosen) regionBox.SelectedItem = item;
            }
            if (regionBox.SelectedIndex < 0) regionBox.SelectedIndex = 0;
            regionBox.SelectedIndexChanged += delegate { OnChoiceChanged(); };
            filteringBox = new CheckBox();
            filteringBox.Text = "Also test family-safe and ad-blocking services";
            filteringBox.AutoSize = true;
            filteringBox.Checked = Prefs.WithFiltering;
            filteringBox.Anchor = AnchorStyles.Left;
            filteringBox.Margin = new Padding(S(16), 0, 0, 0);
            filteringBox.CheckedChanged += delegate { OnChoiceChanged(); };
            root.Controls.Add(MakeRow(S(10), regionLabel, regionBox, filteringBox));

            testButton = MakeButton("Test again", false);
            testButton.Click += delegate { StartTest(); };
            progress = new ProgressBar();
            progress.Size = new Size(S(200), S(14));
            progress.Anchor = AnchorStyles.Left;
            progress.Margin = new Padding(S(12), 0, S(10), 0);
            statusLabel = new Label();
            statusLabel.AutoSize = true;
            statusLabel.Anchor = AnchorStyles.Left;
            statusLabel.ForeColor = HintColor;
            root.Controls.Add(MakeRow(S(10), testButton, progress, statusLabel));

            list = new ListView();
            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            list.Size = new Size(contentWidth, S(300));
            list.Margin = new Padding(0, S(10), 0, 0);
            AddColumn("DNS service", 198, HorizontalAlignment.Left);
            AddColumn("Address", 112, HorizontalAlignment.Left);
            AddColumn("Blocks", 100, HorizontalAlignment.Left);
            AddColumn("Via", 42, HorizontalAlignment.Left);
            AddColumn("Popular sites", 86, HorizontalAlignment.Right);
            AddColumn("New sites", 70, HorizontalAlignment.Right);
            AddColumn("Answered", 62, HorizontalAlignment.Right);
            AddColumn("Overall", 52, HorizontalAlignment.Right);
            list.SelectedIndexChanged += delegate { UpdateButtons(); };
            root.Controls.Add(list);

            AddLabel(root, "Popular sites: names lots of people look up, which a DNS service usually has ready. " +
                           "New sites: names it has to look up from scratch. Overall mixes the two and counts " +
                           "unanswered lookups against it. Via: whether it was timed over IPv4 or IPv6.",
                     smallFont, HintColor, S(6));

            resultLabel = AddLabel(root, "", boldFont, SystemColors.ControlText, S(12));

            // ---- buttons
            useButton = MakeButton("Use selected DNS", true);
            useButton.Margin = new Padding(0, 0, S(8), 0);
            useButton.Click += delegate { UseSelected(); };
            restoreButton = MakeButton("Restore my original DNS", true);
            restoreButton.Margin = new Padding(0);
            restoreButton.Click += delegate { Restore(); };
            closeButton = MakeButton("Close", false);
            closeButton.Margin = new Padding(0);
            closeButton.Click += delegate { Close(); };
            var buttons = new TableLayoutPanel();
            buttons.ColumnCount = 4;
            buttons.RowCount = 1;
            buttons.AutoSize = true;
            buttons.MinimumSize = new Size(contentWidth, 0);
            buttons.Margin = new Padding(0, S(14), 0, 0);
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons.Controls.Add(useButton, 0, 0);
            buttons.Controls.Add(restoreButton, 1, 0);
            buttons.Controls.Add(closeButton, 3, 0);
            root.Controls.Add(buttons);

            backupLabel = AddLabel(root, "", smallFont, HintColor, S(12));
            AddLabel(root, "Changing DNS needs administrator permission, so Windows asks first.", smallFont, HintColor, S(2));

            Controls.Add(root);
            CancelButton = closeButton;

            Load += delegate
            {
                Native.ShowShield(useButton);
                Native.ShowShield(restoreButton);
            };
            Shown += delegate { StartTest(); };

            RebuildServices();
            RefreshConnection();
            FillList();
        }

        // ---------------------------------------------------------- layout helpers

        Label AddLabel(Control parent, string text, Font font, Color color, int top)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.MaximumSize = new Size(contentWidth, 0);
            l.ForeColor = color;
            l.Margin = new Padding(0, top, 0, 0);
            if (font != null) l.Font = font;
            parent.Controls.Add(l);
            return l;
        }

        void AddColumn(string text, int width, HorizontalAlignment align)
        {
            var c = list.Columns.Add(text, S(width));
            c.TextAlign = align;
        }

        Button MakeButton(string text, bool shield)
        {
            var b = new Button();
            b.Text = text;
            b.UseVisualStyleBackColor = true;
            int textWidth = TextRenderer.MeasureText(text, Font).Width;
            b.Size = new Size(Math.Max(S(92), textWidth + (shield ? S(54) : S(30))), S(32));
            return b;
        }

        TableLayoutPanel MakeRow(int top, params Control[] items)
        {
            var row = new TableLayoutPanel();
            row.ColumnCount = items.Length;
            row.RowCount = 1;
            row.AutoSize = true;
            row.Margin = new Padding(0, top, 0, 0);
            for (int i = 0; i < items.Length; i++) row.Controls.Add(items[i], i, 0);
            return row;
        }

        // ---------------------------------------------------------- state

        string ChosenRegion { get { return ((RegionItem)regionBox.SelectedItem).Region.Key; } }

        void OnChoiceChanged()
        {
            string key = ChosenRegion;
            Prefs.Region = key == detectedRegion ? "" : key; // follow Windows unless you picked something else
            Prefs.WithFiltering = filteringBox.Checked;
            Prefs.Save();
            RebuildServices();
            MarkCurrent();
            resultLabel.Text = "";
            tested = false;
            list.SelectedItems.Clear();
            FillList();
            StartTest();
        }

        void RebuildServices()
        {
            services = Service.ForRegion(ChosenRegion, filteringBox.Checked);
        }

        void RefreshConnection()
        {
            adapters = Adapter.Connected();
            MarkCurrent();

            if (adapters.Count == 0)
            {
                connectionLabel.Text = "No internet connection found.";
                connectionLabel.ForeColor = WarnColor;
                inUseLabel.Text = "";
            }
            else
            {
                var sb = new StringBuilder();
                foreach (var a in adapters)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.AppendLine(a.Name);
                    sb.Append("     IPv4 DNS: " + Describe(a.V4Setting, a.RouterDns));
                    if (a.HasIPv6 || a.AsksIPv6First)
                    {
                        sb.AppendLine();
                        sb.Append("     IPv6 DNS: " + Describe(a.V6Setting, a.InUse6));
                    }
                }
                connectionLabel.Text = sb.ToString();
                connectionLabel.ForeColor = SystemColors.ControlText;

                var current = services.FirstOrDefault(s => s.Current);
                var first = adapters[0];
                string text = "Answering your lookups now: " + (current != null ? current.Name : "unknown");
                bool ipv4Ignored = first.AsksIPv6First && first.V4Setting != "dhcp" && first.V6Setting == "dhcp" &&
                                   current != null && !Service.Overlaps(current.V4, Adapter.SplitList(first.V4Setting));
                if (ipv4Ignored)
                    text += "\nWindows asks your IPv6 DNS first, so the IPv4 DNS you set by hand is hardly used. " +
                            "Picking a service here sets both.";
                inUseLabel.Text = text;
                inUseLabel.ForeColor = ipv4Ignored ? WarnColor : SystemColors.ControlText;
            }

            var saved = Backup.Load();
            if (saved.Count == 0)
            {
                backupLabel.Text = "Before the first change, DNS Picker saves your current settings, so you can restore them anytime.";
            }
            else
            {
                var parts = saved.Select(e => e.Name + ": IPv4 " + Short(e.V4) + ", IPv6 " + Short(e.V6));
                backupLabel.Text = "Your original settings are saved (" + string.Join("; ", parts) + "). " +
                                   "\"Restore my original DNS\" puts them back.";
            }
            UpdateButtons();
        }

        string Describe(string setting, string[] automaticServers)
        {
            if (setting == "dhcp")
            {
                var shown = automaticServers.Select(Adapter.StripScope).Distinct().ToArray();
                return "automatic" + (shown.Length > 0 ? ", from your router (" + string.Join(", ", shown) + ")" : "");
            }
            var addresses = setting.Split(',');
            var match = Service.Catalog().FirstOrDefault(s => Service.Overlaps(s.V4.Concat(s.V6), addresses));
            return (match != null ? match.Name + " (" : "") + string.Join(", ", addresses) + (match != null ? ")" : "") + ", set by hand";
        }

        static string Short(string setting) { return setting == "dhcp" ? "automatic" : setting.Replace(",", ", "); }

        // Works out which service answers this PC's lookups now. Windows asks an adapter's
        // IPv6 DNS servers first when it has any, so those decide.
        void MarkCurrent()
        {
            foreach (var s in services) s.Current = false;
            if (adapters.Count == 0) return;
            var a = adapters[0];

            // "Automatic": whatever the router hands out
            var router6 = a.V6Setting == "dhcp" ? a.InUse6Raw : new string[0];
            var auto = services.FirstOrDefault(s => s.Automatic);
            if (auto == null && (a.RouterDns.Length > 0 || router6.Length > 0))
            {
                string first = a.RouterDns.Length > 0 ? a.RouterDns[0] : router6[0];
                auto = new Service(Adapter.IsPrivate(first) ? "Automatic (your router)" : "Automatic (your internet provider)",
                                   Filter.None, "-", a.RouterDns, router6);
                auto.Automatic = true;
                services.Add(auto);
            }
            if (auto != null)
            {
                if (a.RouterDns.Length > 0) auto.V4 = a.RouterDns;
                if (router6.Length > 0) auto.V6 = router6;
            }

            bool v6First = a.AsksIPv6First;
            string setting = v6First ? a.V6Setting : a.V4Setting;
            if (setting == "dhcp")
            {
                if (auto != null) auto.Current = true;
                return;
            }
            var mine = Adapter.SplitList(setting);
            Func<Service, bool> uses = s => !s.Automatic && Service.Overlaps(v6First ? s.V6 : s.V4, mine);
            var match = services.FirstOrDefault(uses);
            if (match == null)
            {
                // a known service from another region, or one DNS Picker doesn't know
                match = Service.Catalog().FirstOrDefault(uses);
                if (match == null)
                {
                    match = new Service("Your current DNS", Filter.None, "?",
                        a.V4Setting == "dhcp" ? a.RouterDns : Adapter.SplitList(a.V4Setting),
                        a.V6Setting == "dhcp" ? new string[0] : Adapter.SplitList(a.V6Setting));
                }
                services.Add(match);
            }
            match.Current = true;
        }

        Service SelectedService()
        {
            return list.SelectedItems.Count == 0 ? null : list.SelectedItems[0].Tag as Service;
        }

        // The fastest one to recommend: blocks nothing, or only malware / phishing.
        Service BestService()
        {
            return services.Where(s => s.Recommendable).OrderBy(s => s.Score).FirstOrDefault();
        }

        void UpdateButtons()
        {
            var s = SelectedService();
            testButton.Enabled = !busy && adapters.Count > 0;
            regionBox.Enabled = !busy;
            filteringBox.Enabled = !busy;
            useButton.Enabled = !busy && adapters.Count > 0 && s != null && !s.Current && (s.V4.Length > 0 || s.Automatic);
            restoreButton.Enabled = !busy && Backup.Exists;
        }

        void FillList()
        {
            var keep = SelectedService();
            var best = BestService();
            list.BeginUpdate();
            list.Items.Clear();
            foreach (var s in services)
            {
                var item = new ListViewItem(s.Name + (s.Current ? "  (now)" : ""));
                string address = s.V4.Length > 0 ? s.V4[0] : s.V6.Length > 0 ? Adapter.StripScope(s.V6[0]) : "-";
                item.SubItems.Add(address);
                item.SubItems.Add(s.RedirectsTypos ? "redirects typos" : s.Blocks);
                item.SubItems.Add(s.Tested ? (s.ProbeV6 ? "IPv6" : "IPv4") : "");
                item.SubItems.Add(Ms(s, s.Popular));
                item.SubItems.Add(Ms(s, s.Fresh));
                item.SubItems.Add(s.Tested ? s.AnsweredPercent + "%" : Pending());
                item.SubItems.Add(!s.Tested ? Pending() : s.Usable ? Math.Round(s.Score) + " ms" : "failed");
                item.Tag = s;
                if (s == best) item.Font = boldFont;
                if (s.Tested && !s.Usable) item.ForeColor = HintColor;
                list.Items.Add(item);
            }
            var select = keep != null && services.Contains(keep) ? keep : best;
            foreach (ListViewItem item in list.Items)
                if (item.Tag == select) { item.Selected = true; item.Focused = true; }
            list.EndUpdate();
            FitListHeight();
            UpdateButtons();
        }

        // Makes the list just tall enough for its rows, but never taller than the screen allows.
        void FitListHeight()
        {
            if (list.Items.Count == 0) return;
            Rectangle first = list.GetItemRect(0);
            int chrome = list.Height - list.ClientSize.Height;
            int rows = list.Items.Count;
            int rest = Math.Max(0, Height - list.Height);
            int room = Screen.FromControl(this).WorkingArea.Height - rest - S(16);
            int maxRows = Math.Max(6, (room - first.Top - chrome - S(4)) / Math.Max(1, first.Height));
            bool scrolls = rows > maxRows;
            if (scrolls) rows = maxRows;
            int height = first.Top + first.Height * rows + chrome + S(4);
            if (Math.Abs(list.Height - height) > 1) list.Height = height;
            int nameWidth = S(198) - (scrolls ? SystemInformation.VerticalScrollBarWidth : 0);
            if (list.Columns[0].Width != nameWidth) list.Columns[0].Width = nameWidth;
        }

        string Pending() { return busy && !tested ? "..." : ""; }

        string Ms(Service s, double value)
        {
            if (!s.Tested) return Pending();
            if (s.Answered == 0) return "-";
            return Math.Round(value) + " ms";
        }

        void SetStatus(string text, Color color)
        {
            statusLabel.Text = text;
            statusLabel.ForeColor = color;
        }

        // ---------------------------------------------------------- speed test

        void StartTest()
        {
            if (busy || adapters.Count == 0) return;
            busy = true;
            tested = false;
            foreach (var s in services) s.ClearResults();
            resultLabel.Text = "";
            progress.Value = 0;
            SetStatus("Testing " + services.Count + " DNS services...", HintColor);

            // Time each service the way Windows would use it here: over IPv6 when this PC has it.
            var a = adapters[0];
            foreach (var s in services)
            {
                bool v6 = s.Automatic ? a.AsksIPv6First && s.V6.Length > 0 : a.HasIPv6 && s.V6.Length > 0;
                s.ProbeV6 = v6;
                s.Probe = v6 ? s.V6[0] : s.V4.FirstOrDefault();
            }
            FillList();

            var snapshot = services.ToList();
            var t = new Thread(() =>
            {
                Bench.Run(snapshot, (done, total) =>
                {
                    if (done % 5 == 0 || done == total)
                        BeginInvoke(new Action(() => progress.Value = Math.Min(100, done * 100 / total)));
                });
                BeginInvoke(new Action(TestDone));
            });
            t.IsBackground = true;
            t.Start();
        }

        void TestDone()
        {
            busy = false;
            tested = true;
            progress.Value = 100;
            services = services.OrderBy(s => s.Score).ToList();
            list.SelectedItems.Clear();
            FillList();
            SetStatus("Done.", HintColor);
            ShowRecommendation();
        }

        void ShowRecommendation()
        {
            var best = BestService();
            var current = services.FirstOrDefault(s => s.Current);
            if (best == null)
            {
                resultLabel.Text = "No DNS service answered. Check that you're connected to the internet, then test again.";
                resultLabel.ForeColor = WarnColor;
                return;
            }
            string blocks = best.Blocks != "-" && best.Blocks != "?" ? " It also blocks " + best.Blocks.Replace(", ", " and ") + "." : "";
            resultLabel.ForeColor = SystemColors.ControlText;
            if (best.Current)
            {
                resultLabel.Text = "Your current DNS, " + best.Name + ", is already the fastest. Nothing to change.";
                resultLabel.ForeColor = GoodColor;
                return;
            }
            if (current == null || !current.Tested || current.Answered == 0)
            {
                resultLabel.Text = "Fastest for you: " + best.Name + "." + blocks;
                return;
            }

            // speed and reliability are told apart, so a fast but unreliable DNS isn't called "slow"
            double gain = (Time(current) - Time(best)) / Time(current) * 100;
            int missed = 100 - current.AnsweredPercent;
            if (gain < 5 && missed < 5)
            {
                resultLabel.Text = "Your current DNS, " + current.Name + ", is as fast as the fastest (" + best.Name +
                                   "). No need to change.";
                resultLabel.ForeColor = GoodColor;
                return;
            }
            string text = "Fastest for you: " + best.Name + ".";
            if (gain >= 15) text += " Lookups are about " + Math.Round(gain) + "% faster than with your current DNS, " + current.Name + ".";
            else if (gain >= 5) text += " It's a little faster than your current DNS, " + current.Name + ".";
            else text += " It's about as fast as your current DNS, " + current.Name + ".";
            if (missed >= 5) text += " But your current DNS didn't answer " + missed + "% of the lookups.";
            else if (gain < 15) text += " Switching is optional.";
            text += blocks;

            // Differences of a millisecond or two are noise: say so, so a changing winner isn't confusing.
            double margin = Math.Max(2, best.Score * 0.05);
            int close = services.Count(s => s != best && s.Recommendable && s.Score - best.Score <= margin);
            if (close > 0)
                text += " " + (close == 1 ? "One other service is" : close + " other services are") + " within " +
                        Math.Round(margin) + " ms of it, so " + (close == 1 ? "it's" : "they're") + " just as good.";
            resultLabel.Text = text;
        }

        static double Time(Service s) { return Math.Max(0.1, 0.6 * s.Popular + 0.4 * s.Fresh); }

        // ---------------------------------------------------------- apply / restore

        void UseSelected()
        {
            var s = SelectedService();
            if (s == null || busy || adapters.Count == 0) return;

            try { Backup.SaveIfMissing(adapters); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't save your current settings, so nothing was changed.\n\n" + ex.Message,
                                "DNS Picker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var specs = new List<string>();
            foreach (var a in adapters)
            {
                string v4 = s.Automatic ? "dhcp" : string.Join(",", s.V4);
                string v6;
                if (s.Automatic) v6 = "dhcp";
                else if (a.HasIPv6 && s.V6.Length > 0 && s.V6Works != false) v6 = string.Join(",", s.V6.Select(Adapter.StripScope));
                else v6 = "keep";
                specs.Add(a.Index + ";" + v4 + ";" + v6);
            }
            RunChanger(specs, "Switching to " + s.Name + "...", delegate
            {
                SetStatus("Done. You're now using " + s.Name + ".", GoodColor);
            });
        }

        void Restore()
        {
            if (busy) return;
            var saved = Backup.Load();
            var specs = new List<string>();
            var missing = new List<string>();
            foreach (var e in saved)
            {
                int index = Adapter.IndexOf(e.Id);
                if (index > 0) specs.Add(index + ";" + e.V4 + ";" + e.V6);
                else missing.Add(e.Name);
            }
            if (specs.Count == 0)
            {
                MessageBox.Show(this, "The network adapter(s) these settings belong to aren't connected right now: " +
                                string.Join(", ", missing), "DNS Picker", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            RunChanger(specs, "Restoring your original DNS...", delegate
            {
                if (missing.Count == 0) Backup.Delete();
                SetStatus("Done. Your original DNS settings are back.", GoodColor);
            });
        }

        void RunChanger(List<string> specs, string doing, Action onSuccess)
        {
            string logPath = Path.Combine(Path.GetTempPath(), "DnsPicker-" + Guid.NewGuid().ToString("N") + ".log");
            Process p;
            try { p = Changer.StartElevated(specs, logPath); }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223) SetStatus("Cancelled. Nothing was changed.", HintColor);
                else SetStatus("Couldn't start: " + ex.Message, WarnColor);
                return;
            }
            if (p == null) return;

            busy = true;
            UpdateButtons();
            SetStatus(doing, HintColor);
            var t = new Thread(() =>
            {
                p.WaitForExit();
                int code = p.ExitCode;
                p.Dispose();
                BeginInvoke(new Action(() =>
                {
                    busy = false;
                    string log = "";
                    try { log = File.ReadAllText(logPath); File.Delete(logPath); } catch (Exception) { }
                    if (code == 0) onSuccess(); // first, as it may remove the saved original
                    RefreshConnection();
                    FillList();
                    if (tested) ShowRecommendation();
                    if (code != 0)
                    {
                        SetStatus("Something went wrong. See the details.", WarnColor);
                        MessageBox.Show(this, "Windows didn't accept all the changes.\n\n" + log, "DNS Picker",
                                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }));
            });
            t.IsBackground = true;
            t.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                titleFont.Dispose();
                sectionFont.Dispose();
                smallFont.Dispose();
                boldFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------ icon

    static class Icons
    {
        static readonly int[] IcoSizes = { 16, 20, 24, 32, 40, 48, 64 };

        // DNS Picker's mark, "Stopwatch": every service is timed, and on the
        // fastest only a short bright sweep has gone (60 degrees, ten seconds:
        // about what the whole test takes). Drawn on a 64-unit grid, like
        // docs/dns-picker.svg.
        static Bitmap Render(int size)
        {
            float k = size / 64f;
            bool tiny = size < 32;
            const float cx = 32, cy = 35.5f, sweep = 60;
            var blue = Color.FromArgb(21, 82, 201);
            using (var art = new Bitmap(size, size, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(art))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.ScaleTransform(k, k);
                    using (var tile = new LinearGradientBrush(new PointF(0, 3), new PointF(0, 61), Color.FromArgb(74, 157, 255), blue))
                    {
                        tile.WrapMode = WrapMode.TileFlipXY;
                        g.FillRectangle(tile, 0, 0, 64, 64);
                    }
                    // a soft shadow under the watch
                    using (var b = new SolidBrush(Color.FromArgb(89, 10, 42, 112))) g.FillEllipse(b, 15, 54.5f, 34, 6);
                    // the stem, the side button and the crown
                    using (var b = new SolidBrush(Color.FromArgb(185, 211, 247)))
                    {
                        g.FillRectangle(b, 29.6f, 12, 4.8f, 5);
                        var turned = g.Save();
                        g.TranslateTransform(cx, cy);
                        g.RotateTransform(45);
                        g.TranslateTransform(-cx, -cy);
                        using (var button = Rounded(new RectangleF(29.7f, 11.6f, 4.6f, 5), 1.2f)) g.FillPath(b, button);
                        g.Restore(turned);
                    }
                    using (var crown = Rounded(new RectangleF(25.5f, 7.5f, 13, 5.6f), 2.6f))
                    using (var b = new LinearGradientBrush(new PointF(0, 7), new PointF(0, 15.5f), Color.White, Color.FromArgb(207, 226, 255)))
                        g.FillPath(b, crown);
                    // the case, lit from the top left
                    using (var b = new LinearGradientBrush(new PointF(20, 15), new PointF(44, 56), Color.White, Color.White))
                    {
                        b.InterpolationColors = new ColorBlend
                        {
                            Colors = new[] { Color.White, Color.FromArgb(219, 233, 255), Color.FromArgb(156, 195, 245) },
                            Positions = new[] { 0f, 0.5f, 1f }
                        };
                        b.WrapMode = WrapMode.TileFlipXY;
                        g.FillEllipse(b, cx - 20, cy - 20, 40, 40);
                    }
                    // the face, deep blue
                    using (var lit = new GraphicsPath())
                    {
                        lit.AddEllipse(29 - 23, 30 - 23, 46, 46);
                        using (var b = new PathGradientBrush(lit))
                        {
                            b.CenterPoint = new PointF(29, 30);
                            b.InterpolationColors = new ColorBlend
                            {
                                Colors = new[] { Color.FromArgb(7, 22, 52), Color.FromArgb(7, 22, 52), Color.FromArgb(23, 63, 128) },
                                Positions = new[] { 0f, 0.13f, 1f }
                            };
                            g.FillEllipse(b, cx - 15.8f, cy - 15.8f, 31.6f, 31.6f);
                        }
                    }
                    // four ticks
                    using (var pen = new Pen(Color.FromArgb(143, 182, 234), tiny ? 2.4f : 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        for (int i = 0; i < 4; i++)
                        {
                            double a = (-90 + i * 90) * Math.PI / 180;
                            float c = (float)Math.Cos(a), s = (float)Math.Sin(a);
                            g.DrawLine(pen, cx + 11.6f * c, cy + 11.6f * s, cx + 14.2f * c, cy + 14.2f * s);
                        }
                    // the trail behind the hand, brighter towards it
                    const int n = 16;
                    const float rr = 14.9f;
                    for (int i = 0; i < n; i++)
                    {
                        double t = (i + 1) / (double)n;
                        using (var b = new SolidBrush(Color.FromArgb((int)(255 * (0.05 + 0.8 * Math.Pow(t, 1.8))), 124, 196, 255)))
                            g.FillPie(b, cx - rr, cy - rr, rr * 2, rr * 2, -90 + sweep * i / n, sweep / n + 0.4f);
                    }
                    // the hand, with a glow at its tip, and the hub
                    double h = (-90 + sweep) * Math.PI / 180;
                    float hc = (float)Math.Cos(h), hs = (float)Math.Sin(h);
                    float hx = cx + 14.4f * hc, hy = cy + 14.4f * hs;
                    Glow(g, hx, hy, 7,
                         new[] { Color.FromArgb(0, 111, 182, 255), Color.FromArgb(153, 191, 224, 255), Color.White },
                         new[] { 0f, 0.65f, 1f });
                    using (var pen = new Pen(Color.White, tiny ? 3.4f : 2.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawLine(pen, cx - 3.8f * hc, cy - 3.8f * hs, hx, hy);
                    g.FillEllipse(Brushes.White, cx - 3.1f, cy - 3.1f, 6.2f, 6.2f);
                    using (var b = new SolidBrush(blue)) g.FillEllipse(b, cx - 1.3f, cy - 1.3f, 2.6f, 2.6f);
                }
                return OnTile(art, size, Color.FromArgb(19, 75, 184));
            }
        }

        // A radial glow; the colours run from the edge (0) to the centre (1).
        static void Glow(Graphics g, float x, float y, float r, Color[] colors, float[] positions)
        {
            using (var path = new GraphicsPath())
            {
                path.AddEllipse(x - r, y - r, r * 2, r * 2);
                using (var brush = new PathGradientBrush(path))
                {
                    brush.CenterPoint = new PointF(x, y);
                    brush.InterpolationColors = new ColorBlend { Colors = colors, Positions = positions };
                    g.FillPath(brush, path);
                }
            }
        }

        // The art cut to the rounded tile, with smooth edges at every size, and the tile's rim.
        static Bitmap OnTile(Bitmap art, int size, Color rim)
        {
            float k = size / 64f;
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            using (var tile = Rounded(new RectangleF(3 * k, 3 * k, 58 * k, 58 * k), 14 * k))
            using (var tex = new TextureBrush(art) { WrapMode = WrapMode.TileFlipXY }) // mirrored: the edge pixels never pick up the far side
            using (var pen = new Pen(rim, k))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.FillPath(tex, tile);
                g.DrawPath(pen, tile);
            }
            return bmp;
        }

        public static Icon MakeMultiSize()
        {
            return new Icon(new MemoryStream(BuildIco(false)));
        }

        public static void SaveIco(string path)
        {
            File.WriteAllBytes(path, BuildIco(true));
        }

        static byte[] BuildIco(bool withLargePng)
        {
            var images = new List<byte[]>();
            var sizes = new List<int>();
            foreach (int s in IcoSizes)
            {
                // app.ico keeps every size as PNG, which holds the glow in a fraction of the
                // bytes; the window's own icon stays plain bitmaps, which WinForms always reads
                using (var bmp = Render(s)) images.Add(withLargePng ? Png(bmp) : ToDib(bmp));
                sizes.Add(s);
            }
            if (withLargePng)
            {
                using (var bmp = Render(256))
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    images.Add(ms.ToArray());
                    sizes.Add(256);
                }
            }

            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((short)0);
                w.Write((short)1);
                w.Write((short)images.Count);
                int offset = 6 + 16 * images.Count;
                for (int i = 0; i < images.Count; i++)
                {
                    int s = sizes[i];
                    w.Write((byte)(s >= 256 ? 0 : s));
                    w.Write((byte)(s >= 256 ? 0 : s));
                    w.Write((byte)0);
                    w.Write((byte)0);
                    w.Write((short)1);
                    w.Write((short)32);
                    w.Write(images[i].Length);
                    w.Write(offset);
                    offset += images[i].Length;
                }
                foreach (var img in images) w.Write(img);
                w.Flush();
                return ms.ToArray();
            }
        }

        static byte[] Png(Bitmap bmp)
        {
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }

        static byte[] ToDib(Bitmap bmp)
        {
            int s = bmp.Width;
            int maskStride = ((s + 31) / 32) * 4;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(40); w.Write(s); w.Write(s * 2);
                w.Write((short)1); w.Write((short)32);
                w.Write(0); w.Write(s * s * 4 + maskStride * s);
                w.Write(0); w.Write(0); w.Write(0); w.Write(0);
                var data = bmp.LockBits(new Rectangle(0, 0, s, s), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var row = new byte[s * 4];
                for (int y = s - 1; y >= 0; y--)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    w.Write(row);
                }
                bmp.UnlockBits(data);
                w.Write(new byte[maskStride * s]); // alpha channel decides transparency
                w.Flush();
                return ms.ToArray();
            }
        }

        static GraphicsPath Rounded(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ------------------------------------------------------------------ Win32

    static class Native
    {
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern uint GetDpiForSystem();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("dnsapi.dll")] static extern bool DnsFlushResolverCache();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetUserDefaultGeoName(StringBuilder name, int size);

        public static void UseSystemDpi()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-2))) return; } // system aware
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }

        public static float SystemDpi()
        {
            try { uint d = GetDpiForSystem(); if (d > 0) return d; }
            catch (EntryPointNotFoundException) { }
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX;
        }

        // The UAC shield on a button that needs administrator permission.
        public static void ShowShield(Button b)
        {
            b.FlatStyle = FlatStyle.System;
            SendMessage(b.Handle, 0x160C /* BCM_SETSHIELD */, IntPtr.Zero, new IntPtr(1));
        }

        public static bool FlushDnsCache()
        {
            try { return DnsFlushResolverCache(); }
            catch (Exception) { return false; }
        }
    }
}
