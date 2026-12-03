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
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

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

            Native.UseMonitorDpi();
            Theme.Load();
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

    // ------------------------------------------------------------------ look

    // The window wears the icon's colours: the stopwatch's deep blue face, its bright trail,
    // and amber for what answers your lookups now (as on the website). High contrast mode
    // gets the system's colours instead.
    static class Theme
    {
        public static bool High;
        public static Color Bg, Raised, Line, Ink, Ink2, Muted, Accent, Trail, Amber, Ok, Warn, Track, Bar,
                            SelBg, SelInk, HoverBg, BtnTop, BtnBottom, BtnInk, BtnBorder, OffBg, OffInk, Tick, TickDim;

        public static void Load()
        {
            High = SystemInformation.HighContrast;
            if (High)
            {
                Bg = Raised = Track = HoverBg = OffBg = SystemColors.Window;
                Line = Ink = Ink2 = Muted = Amber = Ok = Warn = Bar = Tick = TickDim = BtnBorder = SystemColors.WindowText;
                Accent = Trail = SelBg = BtnTop = BtnBottom = SystemColors.Highlight;
                SelInk = BtnInk = SystemColors.HighlightText;
                OffInk = SystemColors.GrayText;
                return;
            }
            Bg = Rgb(0x06101f); Raised = Rgb(0x0c1b30); Line = Rgb(0x16294a); Track = Rgb(0x10223f);
            Ink = Rgb(0xeef3fb); Ink2 = Rgb(0xc1cde0); Muted = Rgb(0x8fa1bd);
            Accent = Rgb(0x469bff); Trail = Rgb(0x7cc4ff); Amber = Rgb(0xfbbf24); Ok = Rgb(0x4ade80); Warn = Rgb(0xff8f7a);
            Bar = Rgb(0x3f74c2); SelBg = Rgb(0x112a50); SelInk = Ink; HoverBg = Rgb(0x0b1a2f);
            BtnTop = Rgb(0x2066d8); BtnBottom = Rgb(0x1658d2); BtnInk = Color.White; BtnBorder = Rgb(0x4d74b3);
            OffBg = Rgb(0x111f36); OffInk = Rgb(0x7689a4);
            Tick = Rgb(0x8fb6ea); TickDim = Rgb(0x2b4b7e);
        }

        static Color Rgb(int v) { return Color.FromArgb((v >> 16) & 255, (v >> 8) & 255, v & 255); }
    }

    // Fonts in pixels, so they follow the scale of whichever screen the window is on.
    // Numbers use Bahnschrift, like a race clock.
    class Fonts : IDisposable
    {
        public readonly Font Body, Semi, Small, Head, Num, NumSmall, Dial, DialUnit, Numerals;

        public Fonts(float k)
        {
            Body = Make(14 * k, FontStyle.Regular, "Segoe UI Variable Text", "Segoe UI");
            Semi = Make(14 * k, FontStyle.Regular, "Segoe UI Variable Text Semibold", "Segoe UI Semibold");
            Small = Make(12.5f * k, FontStyle.Regular, "Segoe UI Variable Small", "Segoe UI");
            Head = Make(21 * k, FontStyle.Regular, "Segoe UI Variable Display Semib", "Segoe UI Semibold");
            Num = Make(22 * k, FontStyle.Regular, "Bahnschrift SemiBold", "Segoe UI Semibold");
            NumSmall = Make(13 * k, FontStyle.Regular, "Bahnschrift", "Segoe UI");
            Dial = Make(52 * k, FontStyle.Regular, "Bahnschrift SemiBold", "Segoe UI Semibold");
            DialUnit = Make(17 * k, FontStyle.Regular, "Bahnschrift", "Segoe UI");
            Numerals = Make(11.5f * k, FontStyle.Regular, "Bahnschrift", "Segoe UI");
        }

        static Font Make(float px, FontStyle style, params string[] families)
        {
            foreach (var name in families)
            {
                var f = new Font(name, px, style, GraphicsUnit.Pixel);
                if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) return f;
                f.Dispose(); // not installed: Windows handed back a stand-in
            }
            return new Font(SystemFonts.MessageBoxFont.FontFamily, px, style, GraphicsUnit.Pixel);
        }

        public void Dispose()
        {
            foreach (var f in new[] { Body, Semi, Small, Head, Num, NumSmall, Dial, DialUnit, Numerals }) f.Dispose();
        }
    }

    static class Draw
    {
        public const TextFormatFlags Plain = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        public const TextFormatFlags Wrap = Plain | TextFormatFlags.WordBreak;

        static readonly Dictionary<Font, int> digitWidths = new Dictionary<Font, int>(), extras = new Dictionary<Font, int>();

        // Measuring text is slow next to drawing it, and the same strings come back every frame.
        static readonly Dictionary<Font, Dictionary<string, Size>> sizes = new Dictionary<Font, Dictionary<string, Size>>();

        public static Size Measure(string s, Font f)
        {
            Dictionary<string, Size> known;
            if (!sizes.TryGetValue(f, out known)) { known = new Dictionary<string, Size>(); sizes[f] = known; }
            Size size;
            if (!known.TryGetValue(s, out size))
            {
                size = TextRenderer.MeasureText(s, f, new Size(int.MaxValue, int.MaxValue), Plain);
                if (known.Count < 2000) known[s] = size;
            }
            return size;
        }

        // How far text really advances. MeasureText adds a constant to every width (about 0.6 em with
        // these fonts) while drawn text starts right at x, so that constant comes off.
        public static int Width(string s, Font f)
        {
            return s.Length == 0 ? 0 : Math.Max(0, Measure(s, f).Width - Extra(f));
        }

        static int Extra(Font f)
        {
            int extra;
            if (!extras.TryGetValue(f, out extra))
            {
                extra = Math.Max(0, 2 * Measure("H", f).Width - Measure("HH", f).Width);
                extras[f] = extra;
            }
            return extra;
        }

        // Measuring wraps as if every line were that constant wider than when drawn, so it gets the
        // constant back (checked against drawn text: the same lines at every width used here).
        public static int Height(string s, Font f, int width)
        {
            return s.Length == 0 ? 0 : TextRenderer.MeasureText(s, f, new Size(width + Extra(f), int.MaxValue), Wrap).Height;
        }

        public static void Text(Graphics g, string s, Font f, Color c, int x, int y)
        {
            TextRenderer.DrawText(g, s, f, new Point(x, y), c, Plain);
        }

        public static void Text(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags more)
        {
            TextRenderer.DrawText(g, s, f, r, c, Plain | more);
        }

        // A number with every digit in a cell of the same width, so a changing time never
        // jitters. Returns the width; draws only when asked.
        public static int Tabular(Graphics g, string s, Font f, Color c, int x, int y, bool draw)
        {
            int cell;
            if (!digitWidths.TryGetValue(f, out cell))
            {
                for (char d = '0'; d <= '9'; d++) cell = Math.Max(cell, Width(d.ToString(), f));
                digitWidths[f] = cell;
            }
            int w = 0;
            foreach (char ch in s)
            {
                string one = ch.ToString();
                int own = Width(one, f), room = char.IsDigit(ch) ? cell : own;
                if (draw) Text(g, one, f, c, x + w + (room - own) / 2, y);
                w += room;
            }
            return w;
        }

        public static void Forget() { digitWidths.Clear(); extras.Clear(); sizes.Clear(); }

        // Where the baseline sits below the top of the text, in pixels.
        public static float Baseline(Font f)
        {
            return f.Size * f.FontFamily.GetCellAscent(f.Style) / f.FontFamily.GetEmHeight(f.Style);
        }

        public static float Ease(float t) { t = Math.Max(0, Math.Min(1, t)); return 1 - (1 - t) * (1 - t) * (1 - t); }
    }

    // ------------------------------------------------------------------ the stopwatch

    // While the test runs, the hand moves in real seconds and the ticks light up with the progress.
    // The test takes about ten seconds, so the hand stops near 60 degrees: the icon. Then the face
    // shows the fastest service's time.
    class Dial : Control
    {
        Bitmap face;          // the parts that never move, drawn once per size
        float faceK;
        public float K = 1;
        public Fonts F;
        public double Seconds;            // where the hand is
        public float Progress = -1;       // share of the ticks lit while testing; -1 when not testing
        public string Big = "", Unit = "";

        public Dial()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            if (F == null) { g.Clear(Theme.Bg); return; }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float k = K, cx = Width / 2f, cy = Height - 124 * k, rc = 116 * k, rf = 103 * k;
            bool hc = Theme.High;

            if (face == null || face.Width != Width || face.Height != Height || faceK != k)
            {
                if (face != null) face.Dispose();
                face = new Bitmap(Math.Max(1, Width), Math.Max(1, Height), PixelFormat.Format32bppPArgb);
                faceK = k;
                using (var fg = Graphics.FromImage(face))
                {
                    fg.Clear(Theme.Bg);
                    fg.SmoothingMode = SmoothingMode.AntiAlias;
                    fg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    PaintFace(fg, k, cx, cy, rc, rf, hc);
                    using (var major = new Pen(Theme.Tick, 2.4f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    using (var minor = new Pen(Theme.TickDim, 1.4f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        for (int i = 0; i < 60; i++) Tick(fg, k, cx, cy, i, i % 5 == 0 ? major : minor);
                    for (int n = 5; n <= 60; n += 5)
                    {
                        double a = (-90 + n * 6) * Math.PI / 180;
                        string t = n.ToString(CultureInfo.InvariantCulture);
                        var size = Draw.Measure(t, F.Numerals);
                        size.Width = Draw.Width(t, F.Numerals);
                        Draw.Text(fg, t, F.Numerals, Theme.Tick,
                                  (int)Math.Round(cx + 75 * k * Math.Cos(a) - size.Width / 2.0),
                                  (int)Math.Round(cy + 75 * k * Math.Sin(a) - size.Height / 2.0));
                    }
                }
            }
            g.DrawImageUnscaled(face, 0, 0);

            // the trail behind the hand: faint where it started, bright near the hand
            float hand = (float)(-90 + Seconds * 6);
            float swept = (float)Math.Min(360, Seconds * 6);
            if (swept > 0.5f)
            {
                float tr = 98 * k, step = 2f;
                int n = (int)Math.Ceiling(swept / step);
                for (int i = 0; i < n; i++)
                {
                    float behind = i * step, len = Math.Min(step, swept - behind);
                    double t = Math.Max(0, 1 - (behind + len / 2) / 60.0);
                    int alpha = (int)(255 * (0.05 + 0.8 * Math.Pow(t, 1.8)));
                    using (var b = new SolidBrush(Color.FromArgb(hc ? 255 : alpha, Theme.Trail)))
                        g.FillPie(b, cx - tr, cy - tr, tr * 2, tr * 2, hand - behind - len, len + (i == n - 1 ? 0 : .25f));
                    if (hc) break; // one solid wedge is enough there
                }
            }

            // the ticks light up with the progress (the unlit ones are in the face)
            int lit60 = Progress < 0 ? 0 : (int)Math.Round(Progress * 60);
            if (lit60 > 0)
                using (var on = new Pen(Theme.Trail, 2.4f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                using (var onMinor = new Pen(Theme.Trail, 1.6f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    for (int i = 0; i < lit60; i++) Tick(g, k, cx, cy, i, i % 5 == 0 ? on : onMinor);

            // the time, below the hub
            if (Big.Length > 0)
            {
                int bw = Draw.Tabular(g, Big, F.Dial, Theme.Ink, 0, 0, false);
                int uw = Unit.Length > 0 ? Draw.Width(Unit, F.DialUnit) + (int)(5 * k) : 0;
                int bh = Draw.Measure("0", F.Dial).Height;
                int x = (int)Math.Round(cx - (bw + uw) / 2f), y = (int)Math.Round(cy + 39 * k - bh / 2f);
                Draw.Tabular(g, Big, F.Dial, Theme.Ink, x, y, true);
                if (uw > 0)
                    Draw.Text(g, Unit, F.DialUnit, Theme.Ink2, x + bw + (int)(5 * k),
                              (int)Math.Round(y + Draw.Baseline(F.Dial) - Draw.Baseline(F.DialUnit)));
            }

            // the hand, with a glow at its tip, and the hub
            double ha = hand * Math.PI / 180;
            float hcos = (float)Math.Cos(ha), hsin = (float)Math.Sin(ha), hx = cx + 92 * k * hcos, hy = cy + 92 * k * hsin;
            if (!hc)
                using (var tip = new GraphicsPath())
                {
                    float r = 15 * k;
                    tip.AddEllipse(hx - r, hy - r, r * 2, r * 2);
                    using (var b = new PathGradientBrush(tip))
                    {
                        b.CenterPoint = new PointF(hx, hy);
                        b.InterpolationColors = new ColorBlend
                        {
                            Colors = new[] { Color.FromArgb(0, 111, 182, 255), Color.FromArgb(150, 191, 224, 255), Color.White },
                            Positions = new[] { 0f, .65f, 1f }
                        };
                        g.FillPath(b, tip);
                    }
                }
            using (var pen = new Pen(hc ? Theme.Ink : Color.White, 3.4f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(pen, cx - 18 * k * hcos, cy - 18 * k * hsin, hx, hy);
            using (var b = new SolidBrush(hc ? Theme.Ink : Color.White)) g.FillEllipse(b, cx - 7 * k, cy - 7 * k, 14 * k, 14 * k);
            using (var b = new SolidBrush(hc ? Theme.Bg : Color.FromArgb(21, 82, 201))) g.FillEllipse(b, cx - 3 * k, cy - 3 * k, 6 * k, 6 * k);
        }

        static void Tick(Graphics g, float k, float cx, float cy, int i, Pen pen)
        {
            double a = (-90 + i * 6) * Math.PI / 180;
            float c = (float)Math.Cos(a), s = (float)Math.Sin(a), r1 = 97 * k, r2 = (i % 5 == 0 ? 87 : 92) * k;
            g.DrawLine(pen, cx + r1 * c, cy + r1 * s, cx + r2 * c, cy + r2 * s);
        }

        // Only the face moves while timing.
        public void InvalidateFace()
        {
            float k = K, cx = Width / 2f, cy = Height - 124 * k, r = 108 * k;
            Invalidate(Rectangle.Round(new RectangleF(cx - r, cy - r, 2 * r, 2 * r)));
        }

        // The glow, the crown, the case and the face.
        static void PaintFace(Graphics g, float k, float cx, float cy, float rc, float rf, bool hc)
        {
            if (!hc)
                using (var glow = new GraphicsPath())
                {
                    float r = 146 * k;
                    glow.AddEllipse(cx - r, cy - r, r * 2, r * 2);
                    using (var b = new PathGradientBrush(glow))
                    {
                        b.CenterPoint = new PointF(cx, cy);
                        b.CenterColor = Color.FromArgb(70, Theme.Accent);
                        b.SurroundColors = new[] { Color.FromArgb(0, Theme.Accent) };
                        g.FillPath(b, glow);
                    }
                }

            // the stem, the side button and the crown
            using (var b = new SolidBrush(hc ? Theme.Ink : Color.FromArgb(185, 211, 247)))
            {
                g.FillRectangle(b, cx - 7 * k, cy - rc - 12 * k, 14 * k, 16 * k);
                var turned = g.Save();
                g.TranslateTransform(cx, cy);
                g.RotateTransform(45);
                g.TranslateTransform(-cx, -cy);
                using (var p = Icons.Rounded(new RectangleF(cx - 7 * k, cy - rc - 11 * k, 14 * k, 14 * k), 3 * k)) g.FillPath(b, p);
                g.Restore(turned);
            }
            using (var p = Icons.Rounded(new RectangleF(cx - 22 * k, cy - rc - 27 * k, 44 * k, 17 * k), 7 * k))
            using (Brush b = hc ? (Brush)new SolidBrush(Theme.Ink)
                                : new LinearGradientBrush(new PointF(0, cy - rc - 27 * k), new PointF(0, cy - rc - 9 * k),
                                                          Color.White, Color.FromArgb(207, 226, 255)))
                g.FillPath(b, p);

            // the case, lit from the top left, and the deep blue face
            if (hc)
            {
                using (var b = new SolidBrush(Theme.Bg)) g.FillEllipse(b, cx - rc, cy - rc, rc * 2, rc * 2);
                using (var pen = new Pen(Theme.Ink, 3 * k)) g.DrawEllipse(pen, cx - rc + 1.5f * k, cy - rc + 1.5f * k, rc * 2 - 3 * k, rc * 2 - 3 * k);
            }
            else
            {
                using (var b = new LinearGradientBrush(new PointF(cx - rc * .6f, cy - rc), new PointF(cx + rc * .6f, cy + rc), Color.White, Color.White))
                {
                    b.InterpolationColors = new ColorBlend
                    {
                        Colors = new[] { Color.White, Color.FromArgb(219, 233, 255), Color.FromArgb(156, 195, 245) },
                        Positions = new[] { 0f, .5f, 1f }
                    };
                    g.FillEllipse(b, cx - rc, cy - rc, rc * 2, rc * 2);
                }
                using (var lit = new GraphicsPath())
                {
                    float lr = rf * 1.456f, lx = cx - rf * .19f, ly = cy - rf * .35f;
                    lit.AddEllipse(lx - lr, ly - lr, lr * 2, lr * 2);
                    using (var b = new PathGradientBrush(lit))
                    {
                        b.CenterPoint = new PointF(lx, ly);
                        b.InterpolationColors = new ColorBlend
                        {
                            Colors = new[] { Color.FromArgb(7, 22, 52), Color.FromArgb(7, 22, 52), Color.FromArgb(23, 63, 128) },
                            Positions = new[] { 0f, .13f, 1f }
                        };
                        g.FillEllipse(b, cx - rf, cy - rf, rf * 2, rf * 2);
                    }
                }
            }

        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && face != null) face.Dispose();
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------ the race board

    // One lane per DNS service: its time as a bar (shorter is faster) and in big digits.
    // Click a lane or use the arrow keys to pick one.
    class Board : Control
    {
        class Lane
        {
            public Service S;
            public float From, To;        // shown position, sliding from one to the other when the order changes
            public float Grow;            // the bar growing in when the result arrives, 0 to 1
            public bool Arrived;
        }

        public float K = 1;
        public Fonts F;
        public Service Best;
        public bool Pending;              // a test is running
        public event EventHandler SelectedChanged, HoverChanged;

        readonly List<Lane> lanes = new List<Lane>();
        Service selected;
        int hover = -1;
        float scroll, slide = 1, shimmer, cap = -1, capFrom, capTo, capT = 1;
        readonly Dictionary<Lane, Bitmap> snaps = new Dictionary<Lane, Bitmap>(); // lanes as pictures while they slide
        bool dragging;
        int dragFrom;
        float dragScroll;

        public const int LaneH = 46, CaptionH = 30;

        public Board()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            AccessibleName = "DNS services, fastest first after a test";
        }

        int S(float v) { return (int)Math.Round(v * K); }
        int Inner { get { return Width - S(14); } }                     // lanes stop short of the scrollbar
        int NameX { get { return S(38); } }
        int BarX { get { return NameX + S(232) + S(18); } }
        int BarR { get { return Inner - S(104) - S(14); } }
        int LaneTop(Lane l) { return Head + (int)Math.Round(Shown(l) * Row - scroll); }
        Rectangle BarTrack(Lane l) { return new Rectangle(BarX - S(2), LaneTop(l) + S(4), BarR - BarX + S(4), S(18)); }
        int Head { get { return S(CaptionH); } }
        int Row { get { return S(LaneH); } }
        int View { get { return Math.Max(0, Height - Head); } }
        float MaxScroll { get { return Math.Max(0, lanes.Count * Row - View); } }

        public int Count { get { return lanes.Count; } }
        public Service Selected { get { return selected; } }
        public Service Hovered { get { return hover >= 0 && hover < lanes.Count ? lanes[hover].S : null; } }

        // The time a lane shows: the same mix as the overall score, so it can show while the test runs.
        public static double Time(Service s)
        {
            if (!s.Tested || s.Answered == 0) return -1;
            return 0.6 * s.Popular + 0.4 * s.Fresh + (100 - s.AnsweredPercent) * 10;
        }

        public void SetItems(List<Service> services, Service select, bool slideToNewOrder)
        {
            var old = new Dictionary<Service, Lane>();
            foreach (var l in lanes) old[l.S] = l;
            lanes.Clear();
            for (int i = 0; i < services.Count; i++)
            {
                Lane l;
                if (old.TryGetValue(services[i], out l)) l.From = slideToNewOrder ? Shown(l) : i;
                else { l = new Lane(); l.S = services[i]; l.From = i; }
                l.To = i;
                if (!l.S.Tested) { l.Arrived = false; l.Grow = 0; }
                lanes.Add(l);
            }
            slide = slideToNewOrder ? 0 : 1;
            ForgetSnaps();
            if (hover >= lanes.Count) hover = -1;
            selected = select;
            scroll = Math.Max(0, Math.Min(scroll, MaxScroll));
            Reveal();
            Invalidate();
        }

        public void ClearSelection() { selected = null; Invalidate(); }

        float Shown(Lane l) { return l.From + (l.To - l.From) * Draw.Ease(slide); }

        // Advances the animations; true while something is still moving.
        public bool Tick(float ms)
        {
            bool moving = false, all = false, bars = false;
            if (slide < 1)
            {
                slide = Math.Min(1, slide + ms / 520f);
                moving = all = true;
                if (slide >= 1) ForgetSnaps();
            }
            float want = TargetCap();
            if (cap < 0) { cap = capTo = want; capT = 1; bars = true; }
            else if (want != capTo) { capFrom = cap; capTo = want; capT = 0; }
            if (capT < 1)
            {
                capT = Math.Min(1, capT + ms / 300f);
                cap = capFrom + (capTo - capFrom) * Draw.Ease(capT);
                moving = bars = true;
            }
            if (bars && !all) Invalidate(new Rectangle(BarX - S(4), Head, BarR - BarX + S(8), Height - Head));
            if (Pending) { shimmer = (shimmer + ms / 1500f) % 1f; moving = true; }
            foreach (var l in lanes)
            {
                bool arrived = false, growing = false;
                if (!l.Arrived && l.S.Tested) { l.Arrived = arrived = true; l.Grow = 0; }
                if (l.Arrived && l.Grow < 1) { l.Grow = Math.Min(1, l.Grow + ms / 500f); growing = moving = true; }
                if (all) continue;
                if (arrived) Invalidate(new Rectangle(0, LaneTop(l), Width, Row));
                else if (growing) Invalidate(new Rectangle(BarX - S(4), LaneTop(l), Width - BarX + S(4), Row)); // the bar and the number
                else if (!l.S.Tested && Pending) Invalidate(BarTrack(l)); // only the light running along the track
            }
            if (all) Invalidate();
            return moving;
        }

        // The time a full bar stands for: up to five times the fastest, so a few very slow
        // services don't squash the rest (theirs run off the end, with a break in the bar).
        float TargetCap()
        {
            double best = double.MaxValue, worst = 0;
            foreach (var l in lanes)
            {
                if (!l.S.Usable) continue;
                double t = Time(l.S);
                best = Math.Min(best, t);
                worst = Math.Max(worst, t);
            }
            if (worst <= 0) return 100;
            return Nice(Math.Max(1, Math.Min(worst, Math.Max(5 * best, 40))));
        }

        // Rounds up to 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6 or 8 times a power of ten, so the scale
        // settles on a few round values instead of shifting with every result.
        static float Nice(double v)
        {
            double p = Math.Pow(10, Math.Floor(Math.Log10(v)));
            foreach (double m in new[] { 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 })
                if (m * p >= v - 1e-9) return (float)(m * p);
            return (float)(10 * p);
        }

        // ---- painting

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Bg);
            if (F == null) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Inner, nameX = NameX, barX = BarX, barR = BarR;

            int ch = Draw.Measure("Ag", F.Small).Height, cy = (Head - ch) / 2 - S(2);
            Draw.Text(g, "DNS service", F.Small, Theme.Muted, nameX, cy);
            Draw.Text(g, "time to answer, shorter is faster", F.Small, Theme.Muted, barX, cy);
            string ov = "overall";
            Draw.Text(g, ov, F.Small, Theme.Muted, w - S(10) - Draw.Width(ov, F.Small), cy);
            using (var b = new SolidBrush(Theme.Line)) g.FillRectangle(b, 0, Head - S(1), Width, Math.Max(1, S(1)));

            var unclipped = g.Save();
            g.SetClip(new Rectangle(0, Head, Width, View), CombineMode.Intersect);
            for (int i = 0; i < lanes.Count; i++)
            {
                int y = Head + (int)Math.Round(Shown(lanes[i]) * Row - scroll);
                if (y + Row < Head || y > Height || !e.ClipRectangle.IntersectsWith(new Rectangle(0, y, Width, Row))) continue;
                var lane = lanes[i];
                if (slide < 1 && lane.Grow >= 1 && i != hover && lane.S != selected)
                {
                    // sliding: each lane is drawn once and moved as a picture
                    Bitmap snap;
                    if (!snaps.TryGetValue(lane, out snap))
                    {
                        snap = new Bitmap(Math.Max(1, Width), Math.Max(1, Row), PixelFormat.Format32bppPArgb);
                        using (var sg = Graphics.FromImage(snap))
                        {
                            sg.Clear(Theme.Bg);
                            sg.SmoothingMode = SmoothingMode.AntiAlias;
                            PaintLane(sg, lane, i, 0, w, nameX, barX, barR, new Rectangle(0, 0, Width, Row));
                        }
                        snaps[lane] = snap;
                    }
                    g.DrawImageUnscaled(snap, 0, y);
                }
                else PaintLane(g, lane, i, y, w, nameX, barX, barR, e.ClipRectangle);
            }
            g.Restore(unclipped);

            if (MaxScroll > 0)
            {
                int th = Math.Max(S(32), View * View / (lanes.Count * Row));
                int ty = Head + (int)Math.Round((View - th) * scroll / MaxScroll);
                using (var b = new SolidBrush(Color.FromArgb(dragging ? 220 : 150, Theme.Muted)))
                using (var p = Icons.Rounded(new RectangleF(Width - S(6), ty + S(2), S(4), th - S(4)), S(2)))
                    g.FillPath(b, p);
            }
        }

        void ForgetSnaps()
        {
            foreach (var b in snaps.Values) b.Dispose();
            snaps.Clear();
        }

        protected override void OnSizeChanged(EventArgs e) { ForgetSnaps(); base.OnSizeChanged(e); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ForgetSnaps();
            base.Dispose(disposing);
        }

        void PaintLane(Graphics g, Lane lane, int index, int y, int w, int nameX, int barX, int barR, Rectangle clip)
        {
            var s = lane.S;
            // while only the tracks are repainting (the light running along them), skip the columns either side
            bool left = clip.Left < barX - S(8), right = clip.Right > barR + S(8);
            bool sel = s == selected, best = s == Best && !Pending && s.Usable;
            var r = new Rectangle(0, y, w, Row);
            if (sel)
            {
                using (var b = new SolidBrush(Theme.SelBg)) g.FillRectangle(b, r);
                using (var b = new SolidBrush(Theme.Trail)) g.FillRectangle(b, 0, y, S(3), Row);
            }
            else if (index == hover)
                using (var b = new SolidBrush(Theme.HoverBg)) g.FillRectangle(b, r);
            using (var b = new SolidBrush(Theme.Line)) g.FillRectangle(b, nameX, y + Row - Math.Max(1, S(1)), w - nameX, Math.Max(1, S(1)));

            hcSelected = Theme.High && sel;
            Color ink = sel ? Theme.SelInk : Theme.Ink;
            int l1 = y + S(6), l2 = y + S(26);

            // rank, once the test is done
            if (left && !Pending && s.Usable)
            {
                string rank = (index + 1).ToString("00", CultureInfo.InvariantCulture);
                Draw.Tabular(g, rank, F.NumSmall, On(best ? Theme.Trail : Theme.Muted), S(12),
                             l1 + (int)Math.Round(Draw.Baseline(F.Semi) - Draw.Baseline(F.NumSmall)), true);
            }

            // name; below it: now, the address, IPv4 or IPv6, what it blocks
            if (left) PaintName(g, s, ink, nameX, barX, l1, l2);

            // the bar
            int bw = barR - barX, bh = S(6), by = l1 + (Draw.Measure("Ag", F.Semi).Height - bh) / 2;
            using (var b = new SolidBrush(Theme.Track))
            using (var p = Icons.Rounded(new RectangleF(barX, by, bw, bh), bh / 2f))
                g.FillPath(b, p);
            double t = Time(s);
            if (s.Usable && t > 0)
            {
                bool over = t > cap * 1.001;
                float len = (float)(bw * Math.Min(1, t / Math.Max(1, cap)) * Draw.Ease(lane.Grow));
                if (len >= bh)
                {
                    var rect = new RectangleF(barX, by, len, bh);
                    Brush fill;
                    if (Theme.High) fill = new SolidBrush(Theme.Bar);
                    else if (s.Current) fill = new LinearGradientBrush(new PointF(barX - 1, 0), new PointF(barX + len + 1, 0), Theme.Amber, Color.FromArgb(253, 230, 138));
                    else if (best) fill = new LinearGradientBrush(new PointF(barX - 1, 0), new PointF(barX + len + 1, 0), Theme.Accent, Theme.Trail);
                    else fill = new SolidBrush(Theme.Bar);
                    using (fill)
                    using (var p = Icons.Rounded(rect, bh / 2f))
                        g.FillPath(fill, p);
                    if (over && lane.Grow >= 1)
                        using (var pen = new Pen(sel ? Theme.SelBg : Theme.Bg, S(2.5f)))
                        {
                            float bx = barX + bw - S(22);
                            g.DrawLine(pen, bx, by + bh + S(2), bx + S(4), by - S(2));
                            g.DrawLine(pen, bx + S(6), by + bh + S(2), bx + S(10), by - S(2));
                        }
                }
            }
            else if (!s.Tested && Pending && !Theme.High)
            {
                // still timing: a soft light runs along the track
                float span = S(70), pos = (shimmer + index * .137f) % 1f;
                float sx = barX - span + (bw + span) * pos;
                var outside = g.Save();
                g.SetClip(new Rectangle(barX, by, bw, bh), CombineMode.Intersect);
                using (var b = new LinearGradientBrush(new PointF(sx - 1, 0), new PointF(sx + span + 1, 0), Color.Transparent, Color.Transparent))
                {
                    b.InterpolationColors = new ColorBlend
                    {
                        Colors = new[] { Color.FromArgb(0, Theme.Accent), Color.FromArgb(150, Theme.Accent), Color.FromArgb(0, Theme.Accent) },
                        Positions = new[] { 0f, .5f, 1f }
                    };
                    g.FillRectangle(b, sx, by, span, bh);
                }
                g.Restore(outside);
            }

            // below the bar: the two times, and how many lookups went unanswered
            if (s.Tested && s.Answered > 0)
            {
                string times = "popular " + Math.Round(s.Popular) + " · new " + Math.Round(s.Fresh) + " ms";
                int x2 = barX;
                Draw.Text(g, times, F.Small, On(Theme.Muted), x2, l2);
                x2 += Draw.Width(times, F.Small);
                if (s.AnsweredPercent < 100)
                    Draw.Text(g, "   " + s.AnsweredPercent + "% answered", F.Small, On(Theme.Warn), x2, l2);
            }
            else if (s.Tested)
                Draw.Text(g, "no answer", F.Small, On(Theme.Warn), barX, l2);

            // the time, big
            int mid = y + Row / 2;
            if (!right) { }
            else if (s.Usable && t > 0)
            {
                string num = Math.Round(t * Draw.Ease(lane.Grow)).ToString(CultureInfo.InvariantCulture);
                int nw = Draw.Tabular(g, num, F.Num, Theme.Ink, 0, 0, false);
                int uw = Draw.Width("ms", F.Small);
                int nh = Draw.Measure("0", F.Num).Height, ny = mid - nh / 2 - S(1);
                int nx = w - S(10) - uw - S(4) - nw;
                Draw.Tabular(g, num, F.Num, best ? On(Theme.Trail) : sel ? Theme.SelInk : Theme.Ink2, nx, ny, true);
                Draw.Text(g, "ms", F.Small, On(Theme.Muted), w - S(10) - uw,
                          (int)Math.Round(ny + Draw.Baseline(F.Num) - Draw.Baseline(F.Small)));
            }
            else if (s.Tested)
            {
                string failed = "failed";
                var fs = Draw.Measure(failed, F.Semi);
                fs.Width = Draw.Width(failed, F.Semi);
                Draw.Text(g, failed, F.Semi, On(Theme.Muted), w - S(10) - fs.Width, mid - fs.Height / 2);
            }

            if (sel && Focused && ShowFocusCues && !Theme.High)
                using (var pen = new Pen(Theme.Accent, Math.Max(1, S(1.5f))))
                    g.DrawRectangle(pen, S(1), y + S(1), w - S(2), Row - S(2));
            else if (sel && Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(g, new Rectangle(S(1), y + S(1), w - S(2), Row - S(2)));
        }

        void PaintName(Graphics g, Service s, Color ink, int nameX, int barX, int l1, int l2)
        {
            Draw.Text(g, s.Name, F.Semi, ink, new Rectangle(nameX, l1, barX - nameX - S(18), Row), TextFormatFlags.EndEllipsis);
            int x = nameX, right = barX - S(18);
            if (s.Current) x = Segment(g, "now", On(Theme.Amber), x, l2, right, true);
            x = Segment(g, s.V4.Length > 0 ? s.V4[0] : s.V6.Length > 0 ? Adapter.StripScope(s.V6[0]) : "-", On(Theme.Muted), x, l2, right, s.Current);
            if (s.Tested) x = Segment(g, s.ProbeV6 ? "IPv6" : "IPv4", On(Theme.Muted), x, l2, right, true);
            if (s.RedirectsTypos) Segment(g, "redirects typos", On(Theme.Warn), x, l2, right, true);
            else if (s.Blocks != "-" && s.Blocks != "?") Segment(g, "blocks " + s.Blocks, On(Theme.Trail), x, l2, right, true);
        }

        // Draws one small piece of the second line, after a dot when it isn't the first; returns where the next starts.
        int Segment(Graphics g, string text, Color color, int x, int y, int right, bool dotBefore)
        {
            if (x >= right) return x;
            if (dotBefore && x > S(38) + 1)
            {
                Draw.Text(g, " · ", F.Small, On(Theme.Muted), x, y);
                x += Draw.Width(" · ", F.Small);
            }
            int tw = Draw.Width(text, F.Small);
            Draw.Text(g, text, F.Small, color, new Rectangle(x, y, Math.Max(0, right - x), S(20)), TextFormatFlags.EndEllipsis);
            return x + tw;
        }

        // In high contrast the selected lane is the system highlight: everything on it in its text colour.
        bool hcSelected;
        Color On(Color c) { return hcSelected ? Theme.SelInk : c; }

        // ---- picking and scrolling

        int LaneAt(int y)
        {
            if (y < Head) return -1;
            int i = (int)((y - Head + scroll) / Row);
            return i >= 0 && i < lanes.Count ? i : -1;
        }

        void Pick(int index)
        {
            if (lanes.Count == 0) return;
            index = Math.Max(0, Math.Min(lanes.Count - 1, index));
            if (lanes[index].S == selected) return;
            selected = lanes[index].S;
            Reveal();
            Invalidate();
            if (SelectedChanged != null) SelectedChanged(this, EventArgs.Empty);
        }

        int SelectedIndex { get { return lanes.FindIndex(l => l.S == selected); } }

        void Reveal()
        {
            int i = SelectedIndex;
            if (i < 0) return;
            if (i * Row < scroll) scroll = i * Row;
            else if ((i + 1) * Row > scroll + View) scroll = (i + 1) * Row - View;
            scroll = Math.Max(0, Math.Min(scroll, MaxScroll));
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Up: case Keys.Down: case Keys.Home: case Keys.End: case Keys.PageUp: case Keys.PageDown: return true;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int i = SelectedIndex, page = Math.Max(1, View / Math.Max(1, Row) - 1);
            switch (e.KeyCode)
            {
                case Keys.Up: Pick(i < 0 ? 0 : i - 1); break;
                case Keys.Down: Pick(i + 1); break;
                case Keys.Home: Pick(0); break;
                case Keys.End: Pick(lanes.Count - 1); break;
                case Keys.PageUp: Pick(i - page); break;
                case Keys.PageDown: Pick(i < 0 ? page : i + page); break;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            if (e.Button != MouseButtons.Left) return;
            if (MaxScroll > 0 && e.X >= Width - S(14) && e.Y >= Head)
            {
                dragging = true;
                dragFrom = e.Y;
                dragScroll = scroll;
                Invalidate();
                return;
            }
            int i = LaneAt(e.Y);
            if (i >= 0) Pick(i);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging)
            {
                float ratio = lanes.Count * Row / (float)Math.Max(1, View);
                scroll = Math.Max(0, Math.Min(MaxScroll, dragScroll + (e.Y - dragFrom) * ratio));
                Invalidate();
                return;
            }
            int h = e.X < Width - S(14) ? LaneAt(e.Y) : -1;
            if (h == hover) return;
            hover = h;
            Invalidate();
            if (HoverChanged != null) HoverChanged(this, EventArgs.Empty);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging) { dragging = false; Invalidate(); }
            base.OnMouseUp(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (hover >= 0)
            {
                hover = -1;
                Invalidate();
                if (HoverChanged != null) HoverChanged(this, EventArgs.Empty);
            }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            scroll = Math.Max(0, Math.Min(MaxScroll, scroll - e.Delta / 120f * Row * 2));
            Invalidate();
        }

        protected override void OnResize(EventArgs e) { scroll = Math.Max(0, Math.Min(scroll, MaxScroll)); base.OnResize(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    }

    // ------------------------------------------------------------------ small controls

    class TextBlock : Control
    {
        public TextFormatFlags Flags = Draw.Wrap;

        public TextBlock()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }

        public int Measure(int width) { return Draw.Height(Text, Font, width); }

        public void Place(int x, int y, int width) { SetBounds(x, y, width, Measure(width)); }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
        protected override void OnForeColorChanged(EventArgs e) { Invalidate(); base.OnForeColorChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Bg);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, Flags);
        }
    }

    // The connection, in one or two quiet lines across the top.
    class Strip : Control
    {
        public class Seg
        {
            public string Text;
            public bool Bold, Dot;
            public Color Color;
            public int Space;     // gap before it, in unscaled pixels
            public Seg(string text, bool bold, Color color, int space) { Text = text; Bold = bold; Color = color; Space = space; }
        }

        public readonly List<List<Seg>> Rows = new List<List<Seg>>();
        public readonly List<Seg> Tail = new List<Seg>();
        public string Warning = "";
        public Font Bold;
        public float K = 1;

        public Strip()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }

        int LineH { get { return Draw.Measure("Ag", Font).Height + (int)Math.Round(5 * K); } }

        int RowWidth(List<Seg> row)
        {
            int w = 0;
            foreach (var s in row) w += (int)Math.Round(((s.Dot ? 15 : 0) + s.Space) * K) + Draw.Width(s.Text, s.Bold ? Bold : Font);
            return w;
        }

        bool RightFits(int width)
        {
            return Rows.Count > 0 && RowWidth(Rows[0]) + RowWidth(Tail) + (int)(28 * K) <= width;
        }

        public int Measure(int width)
        {
            if (Font == null || Bold == null) return 0;
            int h = Rows.Count * LineH;
            if (Tail.Count > 0 && !RightFits(width)) h += LineH;
            if (Warning.Length > 0) h += Draw.Height(Warning, Font, width) + (int)(4 * K);
            return h;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Bg);
            if (Bold == null) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int y = 0;
            foreach (var row in Rows) { PaintRow(g, row, 0, y); y += LineH; }
            if (Tail.Count > 0)
            {
                if (RightFits(Width)) PaintRow(g, Tail, Width - RowWidth(Tail), 0);
                else { PaintRow(g, Tail, 0, y); y += LineH; }
            }
            if (Warning.Length > 0)
                TextRenderer.DrawText(g, Warning, Font, new Rectangle(0, y + (int)(2 * K), Width, Height), Theme.Warn, Draw.Wrap);
        }

        void PaintRow(Graphics g, List<Seg> row, int x, int y)
        {
            foreach (var s in row)
            {
                var f = s.Bold ? Bold : Font;
                x += (int)Math.Round(s.Space * K);
                if (s.Dot)
                {
                    float d = 8 * K;
                    using (var b = new SolidBrush(Theme.Amber)) g.FillEllipse(b, x + K, y + (Draw.Measure("Ag", f).Height - d) / 2f, d, d);
                    x += (int)Math.Round(15 * K);
                }
                Draw.Text(g, s.Text, f, s.Color, new Rectangle(x, y, Math.Max(0, Width - x), LineH), TextFormatFlags.EndEllipsis);
                x += Draw.Width(s.Text, f);
            }
        }
    }

    class FlatButton : Control
    {
        public bool Primary, Shield, Chevron;
        public float K = 1;
        bool hover, down;
        static readonly Dictionary<int, Bitmap> shields = new Dictionary<int, Bitmap>();

        public FlatButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.Hand;
        }

        public int NaturalWidth
        {
            get { return Draw.Width(Text, Font) + (int)Math.Round(((Shield ? 26 : 0) + (Chevron ? 24 : 0) + 40) * K); }
        }

        protected override bool IsInputKey(Keys keyData) { return (keyData & Keys.KeyCode) == Keys.Enter || base.IsInputKey(keyData); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if ((e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) && Enabled) { e.Handled = true; OnClick(EventArgs.Empty); return; }
            base.OnKeyDown(e);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        static Color Lighter(Color c, float by)
        {
            return Color.FromArgb((int)(c.R + (255 - c.R) * by), (int)(c.G + (255 - c.G) * by), (int)(c.B + (255 - c.B) * by));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float k = K, inset = 3 * k;
            var body = new RectangleF(inset, inset, Width - 2 * inset, Height - 2 * inset);
            Color ink;
            using (var path = Icons.Rounded(body, 9 * k))
            {
                if (!Enabled)
                {
                    using (var b = new SolidBrush(Theme.OffBg)) g.FillPath(b, path);
                    ink = Theme.OffInk;
                }
                else if (Primary)
                {
                    float lift = Theme.High ? 0 : down ? -0.04f : hover ? 0.08f : 0;
                    Color top = lift >= 0 ? Lighter(Theme.BtnTop, lift) : Theme.BtnBottom, bottom = lift >= 0 ? Lighter(Theme.BtnBottom, lift) : Theme.BtnBottom;
                    using (var b = new LinearGradientBrush(new PointF(0, body.Top - 1), new PointF(0, body.Bottom + 1), top, bottom)) g.FillPath(b, path);
                    ink = Theme.BtnInk;
                }
                else
                {
                    using (var b = new SolidBrush(down ? Theme.SelBg : hover ? Theme.Line : Theme.Raised)) g.FillPath(b, path);
                    using (var p = new Pen(Theme.BtnBorder, Math.Max(1, k))) g.DrawPath(p, path);
                    ink = Theme.Ink;
                }
            }
            if (Focused && ShowFocusCues)
                using (var p = new Pen(Theme.Ink, 1.6f * k))
                using (var ring = Icons.Rounded(new RectangleF(k, k, Width - 2 * k, Height - 2 * k), 11 * k))
                    g.DrawPath(p, ring);

            var ts = Draw.Measure(Text, Font);
            ts.Width = Draw.Width(Text, Font) + (int)Math.Round(2 * k);
            int icon = Shield ? (int)Math.Round(18 * k) : 0, gap = Shield ? (int)Math.Round(8 * k) : 0;
            int chevron = Chevron ? (int)Math.Round(26 * k) : 0;
            int room = Width - (int)Math.Round(30 * k) - icon - gap - chevron;
            int tw = Math.Min(ts.Width, Math.Max(0, room));
            int x = Chevron ? (int)Math.Round(16 * k) : (Width - icon - gap - tw) / 2;
            if (Shield)
            {
                var bmp = ShieldImage(icon);
                var dest = new Rectangle(x, (Height - icon) / 2, icon, icon);
                if (Enabled) g.DrawImage(bmp, dest);
                else
                    using (var faded = new ImageAttributes())
                    {
                        faded.SetColorMatrix(new ColorMatrix { Matrix33 = 0.35f });
                        g.DrawImage(bmp, dest, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, faded);
                    }
                x += icon + gap;
            }
            Draw.Text(g, Text, Font, ink, new Rectangle(x, (Height - ts.Height) / 2, tw, ts.Height), TextFormatFlags.EndEllipsis);
            if (Chevron)
                using (var p = new Pen(ink, 1.7f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    float cx = Width - 20 * k, cy = Height / 2f;
                    g.DrawLines(p, new[] { new PointF(cx - 4.5f * k, cy - 2 * k), new PointF(cx, cy + 2.5f * k), new PointF(cx + 4.5f * k, cy - 2 * k) });
                }
        }

        // Windows' own administrator shield, at the size the button needs.
        static Bitmap ShieldImage(int size)
        {
            Bitmap bmp;
            if (!shields.TryGetValue(size, out bmp))
            {
                using (var icon = new Icon(SystemIcons.Shield, size, size)) bmp = icon.ToBitmap();
                shields[size] = bmp;
            }
            return bmp;
        }
    }

    class Toggle : Control
    {
        public float K = 1;
        bool on, hover;
        public event EventHandler CheckedChanged;

        public Toggle()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.CheckButton;
        }

        public bool Checked
        {
            get { return on; }
            set
            {
                if (on == value) return;
                on = value;
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }

        public int NaturalWidth { get { return (int)Math.Round(54 * K) + Draw.Width(Text, Font); } }

        protected override void OnClick(EventArgs e) { if (Enabled) Checked = !Checked; base.OnClick(e); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space && Enabled) { e.Handled = true; Checked = !Checked; return; }
            base.OnKeyDown(e);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float k = K, tw = 40 * k, th = 22 * k, tx = 3 * k, ty = (Height - th) / 2f;
            var track = new RectangleF(tx, ty, tw, th);
            using (var p = Icons.Rounded(track, th / 2))
            {
                if (!Enabled) using (var b = new SolidBrush(Theme.OffBg)) g.FillPath(b, p);
                else if (on) using (var b = new SolidBrush(Theme.Accent)) g.FillPath(b, p);
                else
                {
                    using (var b = new SolidBrush(hover ? Theme.Line : Theme.Raised)) g.FillPath(b, p);
                    using (var pen = new Pen(Theme.BtnBorder, Math.Max(1, k))) g.DrawPath(pen, p);
                }
            }
            float kd = 16 * k, kx = on ? tx + tw - kd - 3 * k : tx + 3 * k;
            using (var b = new SolidBrush(!Enabled ? Theme.OffInk : on ? (Theme.High ? Theme.SelInk : Theme.Bg) : Theme.Ink2))
                g.FillEllipse(b, kx, ty + (th - kd) / 2, kd, kd);
            if (Focused && ShowFocusCues)
                using (var pen = new Pen(Theme.Ink, 1.6f * k))
                using (var ring = Icons.Rounded(new RectangleF(tx - 2.5f * k, ty - 2.5f * k, tw + 5 * k, th + 5 * k), th / 2 + 2.5f * k))
                    g.DrawPath(pen, ring);
            var ts = Draw.Measure(Text, Font);
            Draw.Text(g, Text, Font, Enabled ? Theme.Ink : Theme.OffInk, (int)Math.Round(tx + tw + 11 * k), (Height - ts.Height) / 2);
        }
    }

    // The dark look for the region list.
    class MenuLook : ToolStripProfessionalRenderer
    {
        readonly float k;
        public MenuLook(float scale) { k = scale; RoundedEdges = false; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(Theme.Raised)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var p = new Pen(Theme.BtnBorder)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Theme.SelBg))
            using (var p = Icons.Rounded(new RectangleF(3 * k, 1, e.Item.Width - 6 * k, e.Item.Height - 2), 6 * k))
                e.Graphics.FillPath(b, p);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = new Pen(Theme.Trail, 2 * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                e.Graphics.DrawLines(p, new[]
                {
                    new PointF(r.Left + r.Width * .18f, r.Top + r.Height * .52f),
                    new PointF(r.Left + r.Width * .42f, r.Top + r.Height * .75f),
                    new PointF(r.Left + r.Width * .84f, r.Top + r.Height * .28f),
                });
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? Theme.SelInk : Theme.Ink;
            base.OnRenderItemText(e);
        }
    }

    // ------------------------------------------------------------------ window

    class MainForm : Form
    {
        // layout, in pixels at 100% scale
        const int Pad = 24, Wide = 1040, LeftW = 300, Gap = 34, DialH = 284;

        class RegionItem
        {
            public DnsRegion Region;
            public bool Detected;
            public override string ToString() { return Region.Name + (Detected ? " (your region)" : ""); }
        }

        float scale = 1;
        Fonts fonts;
        readonly Strip strip;
        readonly Dial dial;
        readonly TextBlock headline, body, statusText, notes, footnote, regionCaption;
        readonly FlatButton testButton, useButton, restoreButton, regionButton;
        readonly Toggle filterToggle;
        readonly Board board;
        readonly ContextMenuStrip regionMenu;
        readonly ToolTip tip;
        readonly System.Windows.Forms.Timer timer;
        readonly Stopwatch frameClock = new Stopwatch(), testClock = new Stopwatch();
        readonly List<RegionItem> regions = new List<RegionItem>();
        readonly string detectedRegion;
        RegionItem region;
        int sepY;

        List<Adapter> adapters = new List<Adapter>();
        List<Service> services = new List<Service>();
        bool busy, tested, testing, calm;
        int done, total = 1;
        double countTo;
        float countUp = 1;

        int S(float px) { return (int)Math.Round(px * scale); }

        public MainForm()
        {
            Prefs.Load();
            detectedRegion = DnsRegion.Detect();

            Text = "DNS Picker";
            Icon = Icons.MakeMultiSize();
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Bg;
            ForeColor = Theme.Ink;
            KeyPreview = true;
            DoubleBuffered = true;

            strip = new Strip();
            dial = new Dial();
            headline = new TextBlock();
            headline.Flags |= TextFormatFlags.HorizontalCenter;
            body = new TextBlock();
            body.Flags |= TextFormatFlags.HorizontalCenter;
            body.ForeColor = Theme.Ink2;
            statusText = new TextBlock();
            statusText.Flags |= TextFormatFlags.HorizontalCenter;
            notes = new TextBlock();
            notes.ForeColor = Theme.Muted;
            footnote = new TextBlock();
            footnote.ForeColor = Theme.Muted;
            footnote.Text = "Overall mixes popular sites (names a DNS service usually has ready) with new sites " +
                            "(looked up from scratch), and counts unanswered lookups against it. " +
                            "Point at a service for its exact figures.";
            regionCaption = new TextBlock();
            regionCaption.Flags = Draw.Plain | TextFormatFlags.VerticalCenter;
            regionCaption.ForeColor = Theme.Muted;
            regionCaption.Text = "Services for";

            testButton = new FlatButton();
            testButton.Text = "Test again";
            testButton.Click += delegate { StartTest(); };
            useButton = new FlatButton();
            useButton.Primary = true;
            useButton.Shield = true;
            useButton.Click += delegate { UseSelected(); };
            restoreButton = new FlatButton();
            restoreButton.Shield = true;
            restoreButton.Text = "Restore my original DNS";
            restoreButton.Click += delegate { Restore(); };
            regionButton = new FlatButton();
            regionButton.Chevron = true;
            regionButton.AccessibleName = "Services for";
            regionButton.Click += delegate { ShowRegions(); };
            filterToggle = new Toggle();
            filterToggle.Text = "Family-safe and ad-blocking too";
            filterToggle.AccessibleName = "Also test family-safe and ad-blocking services";
            filterToggle.Checked = Prefs.WithFiltering;
            filterToggle.CheckedChanged += delegate { OnChoiceChanged(); };

            board = new Board();
            board.SelectedChanged += delegate { UpdateButtons(); };
            tip = new ToolTip();
            tip.OwnerDraw = true;
            tip.InitialDelay = 450;
            tip.ReshowDelay = 120;
            tip.AutoPopDelay = 30000;
            tip.Popup += OnTipPopup;
            tip.Draw += OnTipDraw;
            board.HoverChanged += delegate { tip.SetToolTip(board, Details(board.Hovered)); };

            regionMenu = new ContextMenuStrip();
            regionMenu.ShowImageMargin = false;
            regionMenu.ShowCheckMargin = true;
            string chosen = Prefs.Region.Length > 0 ? Prefs.Region : detectedRegion;
            foreach (var r in DnsRegion.All)
            {
                var item = new RegionItem();
                item.Region = r;
                item.Detected = r.Key == detectedRegion && r.Key != DnsRegion.World;
                regions.Add(item);
                if (r.Key == chosen) region = item;
                var menuItem = new ToolStripMenuItem(item.ToString());
                menuItem.Tag = item;
                menuItem.Click += delegate(object sender, EventArgs e)
                {
                    var picked = (RegionItem)((ToolStripMenuItem)sender).Tag;
                    if (picked == region) return;
                    region = picked;
                    regionButton.Text = region.ToString();
                    OnChoiceChanged();
                };
                regionMenu.Items.Add(menuItem);
            }
            if (region == null) region = regions[0];
            regionButton.Text = region.ToString();

            Control[] order = { regionButton, filterToggle, board, testButton, useButton, restoreButton };
            for (int i = 0; i < order.Length; i++) order[i].TabIndex = i;
            Controls.AddRange(new Control[] { strip, dial, headline, body, statusText, notes, footnote, regionCaption,
                                              testButton, useButton, restoreButton, regionButton, filterToggle, board });

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 40;
            timer.Tick += delegate { OnFrame(); };

            Shown += delegate { StartTest(); };

            // open on the screen the mouse is on, at that screen's scale
            var screen = Screen.FromPoint(Cursor.Position);
            ApplyScale(Native.DpiAt(new Point(screen.Bounds.Left + screen.Bounds.Width / 2, screen.Bounds.Top + screen.Bounds.Height / 2)) / 96f);
            RebuildServices();
            RefreshConnection();
            FillList(false);
            DoLayout();
            var area = screen.WorkingArea;
            Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
        }

        // ---------------------------------------------------------- scale and layout

        void ApplyScale(float k)
        {
            scale = k;
            var old = fonts;
            fonts = new Fonts(k);
            Draw.Forget();
            strip.Font = fonts.Body;
            strip.Bold = fonts.Semi;
            strip.K = k;
            dial.F = fonts;
            dial.K = k;
            board.F = fonts;
            board.K = k;
            headline.Font = fonts.Head;
            body.Font = fonts.Body;
            statusText.Font = fonts.Semi;
            notes.Font = fonts.Small;
            footnote.Font = fonts.Small;
            regionCaption.Font = fonts.Small;
            foreach (var b in new[] { testButton, useButton, restoreButton, regionButton }) { b.Font = fonts.Semi; b.K = k; }
            regionButton.Font = fonts.Body;
            filterToggle.Font = fonts.Body;
            filterToggle.K = k;
            regionMenu.Font = fonts.Body;
            regionMenu.ImageScalingSize = new Size(S(16), S(16));
            if (!Theme.High) regionMenu.Renderer = new MenuLook(k);
            foreach (ToolStripItem item in regionMenu.Items) item.Padding = new Padding(S(4), S(5), S(14), S(5));
            if (old != null) old.Dispose();
            if (IsHandleCreated) DoLayout();
        }

        void DoLayout()
        {
            if (fonts == null) return;
            int W = S(Wide), pad = S(Pad), lw = S(LeftW), rx = pad + lw + S(Gap), rw = W - rx - pad;

            strip.SetBounds(pad, S(15), W - 2 * pad, strip.Measure(W - 2 * pad));
            sepY = strip.Bottom + S(13);
            int top = sepY + S(16);

            // left: the stopwatch, the verdict, and the buttons that change things
            dial.SetBounds(pad, top, lw, S(DialH));
            int tbw = Math.Max(S(136), testButton.NaturalWidth);
            testButton.SetBounds(pad + (lw - tbw) / 2, dial.Bottom + S(2), tbw, S(38));
            headline.Place(pad, testButton.Bottom + S(16), lw);
            body.Place(pad, headline.Bottom + S(6), lw);
            int lineHead = Draw.Measure("Ag", fonts.Head).Height, lineBody = Draw.Measure("Ag", fonts.Body).Height;
            int leftTop = Math.Max(body.Bottom, headline.Top + 2 * lineHead + S(6) + 5 * lineBody);
            int statusH = statusText.Text.Length > 0 ? statusText.Measure(lw) : 0;
            int notesH = notes.Measure(lw);
            int leftBottom = S(20) + (statusH > 0 ? statusH + S(10) : 0) + S(48) + S(8) + S(40) + S(16) + notesH;

            // right: the race board
            int boardTop = top + S(54);
            int footH = footnote.Measure(rw);
            int boardFull = S(Board.CaptionH) + board.Count * S(Board.LaneH) + S(2);
            int bottomPad = S(22);
            int client = Math.Max(leftTop + leftBottom, boardTop + boardFull + S(10) + footH) + bottomPad;

            var area = Screen.FromPoint(IsHandleCreated ? Location + new Size(Width / 2, Height / 2) : Cursor.Position).WorkingArea;
            int frame = IsHandleCreated ? Height - ClientSize.Height : SystemInformation.CaptionHeight + 2 * SystemInformation.FixedFrameBorderSize.Height;
            int most = area.Height - frame - S(12);
            int boardH = boardFull;
            if (client > most)
            {
                boardH = Math.Max(S(Board.CaptionH) + 6 * S(Board.LaneH), boardFull - (client - most));
                client = Math.Max(leftTop + leftBottom, boardTop + boardH + S(10) + footH) + bottomPad;
            }

            int y = top + S(2), rowH = S(38);
            regionCaption.SetBounds(rx, y, Draw.Width(regionCaption.Text, regionCaption.Font) + S(4), rowH);
            int rbw = Math.Max(S(150), regionButton.NaturalWidth);
            regionButton.SetBounds(regionCaption.Right + S(6), y, rbw, rowH);
            int ftw = filterToggle.NaturalWidth;
            filterToggle.SetBounds(rx + rw - ftw, y, ftw, rowH);
            board.SetBounds(rx, boardTop, rw, boardH);
            footnote.Place(rx, board.Bottom + S(10), rw);

            int ly = leftTop + S(20);
            statusText.SetBounds(pad, ly, lw, statusH);
            if (statusH > 0) ly += statusH + S(10);
            useButton.SetBounds(pad, ly, lw, S(48));
            restoreButton.SetBounds(pad, useButton.Bottom + S(8), lw, S(40));
            notes.SetBounds(pad, restoreButton.Bottom + S(16), lw, notesH);
            statusText.Visible = statusH > 0;

            SetClient(W, client);
            if (IsHandleCreated)
            {
                // keep it on the screen when it grows
                var b = Bounds;
                int nx = Math.Max(area.Left, Math.Min(b.Left, area.Right - b.Width));
                int ny = Math.Max(area.Top, Math.Min(b.Top, area.Bottom - b.Height));
                if (nx != b.Left || ny != b.Top) Location = new Point(nx, ny);
            }
            Invalidate();
        }

        void SetClient(int w, int h)
        {
            if (!IsHandleCreated) { ClientSize = new Size(w, h); return; }
            var c = ClientSize;
            if (c.Width != w || c.Height != h) Size = new Size(Width + w - c.Width, Height + h - c.Height);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!Theme.High) Native.DarkTitleBar(Handle, Theme.Bg, Theme.Ink, Theme.Line);
            float k = Native.DpiOf(Handle) / 96f;
            if (Math.Abs(k - scale) > 0.01f) ApplyScale(k);
            else DoLayout();
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_DPICHANGED = 0x02E0;
            if (m.Msg == WM_DPICHANGED)
            {
                var r = (Native.RECT)Marshal.PtrToStructure(m.LParam, typeof(Native.RECT));
                Location = new Point(r.Left, r.Top);
                ApplyScale(((int)(long)m.WParam & 0xFFFF) / 96f);
                // the title bar changes size with the scale only once the window has moved, so size it again then
                BeginInvoke(new Action(DoLayout));
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var b = new SolidBrush(Theme.Line)) e.Graphics.FillRectangle(b, 0, sepY, ClientSize.Width, Math.Max(1, S(1)));
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { Close(); return; }
            base.OnKeyDown(e);
        }

        // ---------------------------------------------------------- animation

        void Animate()
        {
            if (timer.Enabled) return;
            frameClock.Restart();
            timer.Start();
        }

        void OnFrame()
        {
            float ms = (float)Math.Min(100, frameClock.Elapsed.TotalMilliseconds);
            frameClock.Restart();
            bool moving = false;
            if (testing)
            {
                double seconds = testClock.Elapsed.TotalSeconds;
                dial.Seconds = seconds;
                dial.Progress = Math.Min(1, done / (float)Math.Max(1, total));
                dial.Big = seconds.ToString("0.0");
                dial.Unit = "s";
                dial.InvalidateFace();
                moving = true;
            }
            else if (countUp < 1)
            {
                countUp = Math.Min(1, countUp + ms / 700f);
                dial.Big = Math.Round(countTo * Draw.Ease(countUp)).ToString(CultureInfo.InvariantCulture);
                dial.Invalidate();
                moving = true;
            }
            if (board.Tick(ms)) moving = true;
            if (!moving) timer.Stop();
        }

        // ---------------------------------------------------------- region list and details

        void ShowRegions()
        {
            foreach (ToolStripMenuItem item in regionMenu.Items) item.Checked = item.Tag == region;
            regionMenu.Show(regionButton, new Point(0, regionButton.Height));
        }

        static string Details(Service s)
        {
            if (s == null) return "";
            var sb = new StringBuilder(s.Name);
            if (!s.Tested) sb.Append("\nNot timed yet.");
            else if (s.Answered == 0) sb.Append("\nDidn't answer any lookups.");
            else
            {
                sb.Append("\nPopular sites: " + s.Popular.ToString("0.0") + " ms    New sites: " + s.Fresh.ToString("0.0") + " ms");
                sb.Append("\nAnswered " + s.Answered + " of " + s.Asked + " lookups (" + s.AnsweredPercent + "%)");
                sb.Append("\nTimed over " + (s.ProbeV6 ? "IPv6" : "IPv4"));
            }
            if (s.V4.Length > 0) sb.Append("\nIPv4: " + string.Join(", ", s.V4));
            if (s.V6.Length > 0) sb.Append("\nIPv6: " + string.Join(", ", s.V6.Select(Adapter.StripScope)));
            sb.Append("\nBlocks: " + (s.RedirectsTypos ? "nothing, but it sends typos to its own pages"
                                       : s.Blocks == "-" ? "nothing" : s.Blocks == "?" ? "unknown" : s.Blocks));
            return sb.ToString();
        }

        void OnTipPopup(object sender, PopupEventArgs e)
        {
            string text = tip.GetToolTip(e.AssociatedControl);
            var size = TextRenderer.MeasureText(text, fonts.Small, new Size(int.MaxValue, int.MaxValue), Draw.Plain);
            e.ToolTipSize = new Size(size.Width + S(24), size.Height + S(18));
        }

        void OnTipDraw(object sender, DrawToolTipEventArgs e)
        {
            using (var b = new SolidBrush(Theme.Raised)) e.Graphics.FillRectangle(b, e.Bounds);
            using (var p = new Pen(Theme.BtnBorder)) e.Graphics.DrawRectangle(p, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
            TextRenderer.DrawText(e.Graphics, e.ToolTipText, fonts.Small, new Point(S(12), S(9)), Theme.Ink, Draw.Plain);
        }

        // ---------------------------------------------------------- state

        string ChosenRegion { get { return region.Region.Key; } }

        void OnChoiceChanged()
        {
            string key = ChosenRegion;
            Prefs.Region = key == detectedRegion ? "" : key; // follow Windows unless you picked something else
            Prefs.WithFiltering = filterToggle.Checked;
            Prefs.Save();
            RebuildServices();
            MarkCurrent();
            SetVerdict("", "", Theme.Ink);
            tested = false;
            board.ClearSelection();
            FillList(false);
            StartTest();
        }

        void RebuildServices()
        {
            services = Service.ForRegion(ChosenRegion, filterToggle.Checked);
        }

        void RefreshConnection()
        {
            adapters = Adapter.Connected();
            MarkCurrent();

            strip.Rows.Clear();
            strip.Tail.Clear();
            strip.Warning = "";
            if (adapters.Count == 0)
            {
                strip.Rows.Add(new List<Strip.Seg> { new Strip.Seg("No internet connection found.", true, Theme.Warn, 0) });
            }
            else
            {
                foreach (var a in adapters)
                {
                    var row = new List<Strip.Seg>();
                    row.Add(new Strip.Seg(a.Name, true, Theme.Ink, 0));
                    row.Add(new Strip.Seg("IPv4", false, Theme.Muted, 16));
                    row.Add(new Strip.Seg(Describe(a.V4Setting, a.RouterDns), false, Theme.Ink2, 6));
                    if (a.HasIPv6 || a.AsksIPv6First)
                    {
                        row.Add(new Strip.Seg("IPv6", false, Theme.Muted, 16));
                        row.Add(new Strip.Seg(Describe(a.V6Setting, a.InUse6), false, Theme.Ink2, 6));
                    }
                    strip.Rows.Add(row);
                }

                var current = services.FirstOrDefault(s => s.Current);
                var first = adapters[0];
                var now = new Strip.Seg("Answering your lookups now:", false, Theme.Muted, 0);
                now.Dot = true;
                strip.Tail.Add(now);
                strip.Tail.Add(new Strip.Seg(current != null ? current.Name : "unknown", true, Theme.Ink, 6));
                bool ipv4Ignored = first.AsksIPv6First && first.V4Setting != "dhcp" && first.V6Setting == "dhcp" &&
                                   current != null && !Service.Overlaps(current.V4, Adapter.SplitList(first.V4Setting));
                if (ipv4Ignored)
                    strip.Warning = "Windows asks your IPv6 DNS first, so the IPv4 DNS you set by hand is hardly used. " +
                                    "Picking a service here sets both.";
            }
            strip.Invalidate();

            var saved = Backup.Load();
            string kept;
            if (saved.Count == 0)
            {
                kept = "Before the first change, DNS Picker saves your current settings, so you can restore them anytime.";
            }
            else
            {
                var parts = saved.Select(e => e.Name + ": IPv4 " + Short(e.V4) + ", IPv6 " + Short(e.V6));
                kept = "Your original settings are saved (" + string.Join("; ", parts) + "). " +
                       "\"Restore my original DNS\" puts them back.";
            }
            notes.Text = kept + "\nChanging DNS needs administrator permission, so Windows asks first.";
            UpdateButtons();
            if (IsHandleCreated) DoLayout();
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

        Service SelectedService() { return board.Selected; }

        // The fastest one to recommend: blocks nothing, or only malware / phishing.
        Service BestService()
        {
            return services.Where(s => s.Recommendable).OrderBy(s => s.Score).FirstOrDefault();
        }

        void UpdateButtons()
        {
            var s = SelectedService();
            testButton.Enabled = !busy && adapters.Count > 0;
            regionButton.Enabled = !busy;
            filterToggle.Enabled = !busy;
            useButton.Enabled = !busy && adapters.Count > 0 && s != null && !s.Current && (s.V4.Length > 0 || s.Automatic);
            useButton.Text = s == null ? "Switch DNS" : s.Current ? "You're using " + s.Name : "Switch to " + s.Name;
            // when the verdict is "no need to change", switching to the service it named isn't the main thing to do
            bool primary = !(calm && s != null && s == BestService());
            if (useButton.Primary != primary) { useButton.Primary = primary; useButton.Invalidate(); }
            restoreButton.Enabled = !busy && Backup.Exists;
        }

        void FillList(bool slide)
        {
            var keep = SelectedService();
            var best = BestService();
            var select = keep != null && services.Contains(keep) ? keep : best;
            int before = board.Count;
            board.Best = best;
            board.Pending = testing;
            board.SetItems(services, select, slide);
            if (board.Count != before && IsHandleCreated) DoLayout();
            UpdateButtons();
            Animate();
        }

        void SetStatus(string text, Color color)
        {
            statusText.Text = text;
            statusText.ForeColor = color;
            if (IsHandleCreated) DoLayout();
        }

        void SetVerdict(string head, string more, Color color)
        {
            headline.Text = head;
            headline.ForeColor = color;
            body.Text = more;
            calm = color == Theme.Ok;
            UpdateButtons();
            if (IsHandleCreated) DoLayout();
        }

        // ---------------------------------------------------------- speed test

        void StartTest()
        {
            if (busy || adapters.Count == 0)
            {
                if (adapters.Count == 0) SetVerdict("No internet connection", "Connect to the internet, then open DNS Picker again.", Theme.Warn);
                return;
            }
            busy = true;
            testing = true;
            tested = false;
            foreach (var s in services) s.ClearResults();
            SetStatus("", Theme.Muted);
            SetVerdict("Timing " + services.Count + " DNS services",
                       "Every DNS service gets the same lookups at the same time, the way Windows would use it " +
                       "(over IPv6 if your connection has it).", Theme.Ink);
            done = 0;
            total = 1;
            countUp = 1;
            dial.Seconds = 0;
            dial.Progress = 0;
            testClock.Restart();

            // Time each service the way Windows would use it here: over IPv6 when this PC has it.
            var a = adapters[0];
            foreach (var s in services)
            {
                bool v6 = s.Automatic ? a.AsksIPv6First && s.V6.Length > 0 : a.HasIPv6 && s.V6.Length > 0;
                s.ProbeV6 = v6;
                s.Probe = v6 ? s.V6[0] : s.V4.FirstOrDefault();
            }
            FillList(false);

            var snapshot = services.ToList();
            var t = new Thread(() =>
            {
                Bench.Run(snapshot, (d, n) =>
                {
                    if (d % 5 == 0 || d == n)
                        BeginInvoke(new Action(() => { done = d; total = n; }));
                });
                BeginInvoke(new Action(TestDone));
            });
            t.IsBackground = true;
            t.Start();
        }

        void TestDone()
        {
            busy = false;
            testing = false;
            tested = true;
            testClock.Stop();
            dial.Seconds = testClock.Elapsed.TotalSeconds;
            dial.Progress = -1;
            services = services.OrderBy(s => s.Score).ToList();
            board.ClearSelection();
            FillList(true);
            ShowRecommendation();

            var best = BestService();
            if (best == null) { dial.Big = "--"; dial.Unit = ""; countUp = 1; }
            else { countTo = Math.Round(best.Score); countUp = 0; dial.Unit = "ms"; }
            dial.Invalidate();
            Animate();
        }

        void ShowRecommendation()
        {
            var best = BestService();
            var current = services.FirstOrDefault(s => s.Current);
            if (best == null)
            {
                SetVerdict("No DNS service answered.", "Check that you're connected to the internet, then test again.", Theme.Warn);
                return;
            }
            string blocks = best.Blocks != "-" && best.Blocks != "?" ? "It also blocks " + best.Blocks.Replace(", ", " and ") + "." : "";
            if (best.Current)
            {
                SetVerdict("Your current DNS, " + best.Name + ", is already the fastest.", "Nothing to change.", Theme.Ok);
                return;
            }
            if (current == null || !current.Tested || current.Answered == 0)
            {
                SetVerdict("Fastest for you: " + best.Name + ".", blocks, Theme.Ink);
                return;
            }

            // speed and reliability are told apart, so a fast but unreliable DNS isn't called "slow"
            double gain = (Time(current) - Time(best)) / Time(current) * 100;
            int missed = 100 - current.AnsweredPercent;
            if (gain < 5 && missed < 5)
            {
                SetVerdict("Your current DNS, " + current.Name + ", is as fast as the fastest (" + best.Name + ").",
                           "No need to change.", Theme.Ok);
                return;
            }
            var more = new List<string>();
            if (gain >= 15) more.Add("Lookups are about " + Math.Round(gain) + "% faster than with your current DNS, " + current.Name + ".");
            else if (gain >= 5) more.Add("It's a little faster than your current DNS, " + current.Name + ".");
            else more.Add("It's about as fast as your current DNS, " + current.Name + ".");
            if (missed >= 5) more.Add("But your current DNS didn't answer " + missed + "% of the lookups.");
            else if (gain < 15) more.Add("Switching is optional.");
            if (blocks.Length > 0) more.Add(blocks);

            // Differences of a millisecond or two are noise: say so, so a changing winner isn't confusing.
            double margin = Math.Max(2, best.Score * 0.05);
            int close = services.Count(s => s != best && s.Recommendable && s.Score - best.Score <= margin);
            if (close > 0)
                more.Add((close == 1 ? "One other service is" : close + " other services are") + " within " +
                         Math.Round(margin) + " ms of it, so " + (close == 1 ? "it's" : "they're") + " just as good.");
            SetVerdict("Fastest for you: " + best.Name + ".", string.Join(" ", more), Theme.Ink);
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
                SetStatus("Done. You're now using " + s.Name + ".", Theme.Ok);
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
                SetStatus("Done. Your original DNS settings are back.", Theme.Ok);
            });
        }

        void RunChanger(List<string> specs, string doing, Action onSuccess)
        {
            string logPath = Path.Combine(Path.GetTempPath(), "DnsPicker-" + Guid.NewGuid().ToString("N") + ".log");
            Process p;
            try { p = Changer.StartElevated(specs, logPath); }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223) SetStatus("Cancelled. Nothing was changed.", Theme.Muted);
                else SetStatus("Couldn't start: " + ex.Message, Theme.Warn);
                return;
            }
            if (p == null) return;

            busy = true;
            UpdateButtons();
            SetStatus(doing, Theme.Muted);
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
                    FillList(false);
                    if (tested) ShowRecommendation();
                    if (code != 0)
                    {
                        SetStatus("Something went wrong. See the details.", Theme.Warn);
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
                timer.Dispose();
                tip.Dispose();
                regionMenu.Dispose();
                if (fonts != null) fonts.Dispose();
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

        public static GraphicsPath Rounded(RectangleF r, float radius)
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
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("dnsapi.dll")] static extern bool DnsFlushResolverCache();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetUserDefaultGeoName(StringBuilder name, int size);

        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

        // Per monitor: the window redraws itself sharp at each screen's own scale.
        // (Older Windows: one scale for all screens.)
        public static void UseMonitorDpi()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } // per monitor v2
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }

        public static float SystemDpi()
        {
            try { uint d = GetDpiForSystem(); if (d > 0) return d; }
            catch (EntryPointNotFoundException) { }
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX;
        }

        public static float DpiAt(Point p)
        {
            try
            {
                var pt = new POINT();
                pt.X = p.X;
                pt.Y = p.Y;
                uint x, y;
                if (GetDpiForMonitor(MonitorFromPoint(pt, 2 /* nearest */), 0, out x, out y) == 0 && x > 0) return x;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return SystemDpi();
        }

        public static float DpiOf(IntPtr hwnd)
        {
            try { uint d = GetDpiForWindow(hwnd); if (d > 0) return d; }
            catch (EntryPointNotFoundException) { }
            return SystemDpi();
        }

        // A title bar in the window's own navy (Windows 11; Windows 10 gets plain dark).
        public static void DarkTitleBar(IntPtr hwnd, Color caption, Color text, Color border)
        {
            try
            {
                int on = 1, c = ColorRef(caption), t = ColorRef(text), b = ColorRef(border);
                DwmSetWindowAttribute(hwnd, 20 /* immersive dark mode */, ref on, 4);
                DwmSetWindowAttribute(hwnd, 35 /* caption colour */, ref c, 4);
                DwmSetWindowAttribute(hwnd, 36 /* caption text colour */, ref t, 4);
                DwmSetWindowAttribute(hwnd, 34 /* border colour */, ref b, 4);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        static int ColorRef(Color c) { return c.R | (c.G << 8) | (c.B << 16); }

        public static bool FlushDnsCache()
        {
            try { return DnsFlushResolverCache(); }
            catch (Exception) { return false; }
        }
    }
}
