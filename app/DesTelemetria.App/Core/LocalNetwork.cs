using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DesTelemetria.Core;

public sealed record PortInfo(int Port, string Service, FindingLevel Risk, string Explanation);

public sealed class Device
{
    public string Ip { get; set; } = "";
    public string? Mac { get; set; }
    public string? Name { get; set; }
    public bool IsThisComputer { get; set; }
    public bool IsGateway { get; set; }
    public bool New { get; set; }
    public List<PortInfo> Ports { get; } = new();
    public string Kind { get; set; } = "";
    public FindingLevel Risk => Ports.Count == 0 ? FindingLevel.Normal : Ports.Max(p => p.Risk);
}

public sealed record Subnet(IPAddress Ip, IPAddress Mask, IPAddress? Gateway, string Interface, int Prefix)
{
    public override string ToString() => $"{Network()}/{Prefix} ({Interface})";
    public IPAddress Network()
    {
        var a = Ip.GetAddressBytes(); var m = Mask.GetAddressBytes();
        return new IPAddress(a.Zip(m, (x, y) => (byte)(x & y)).ToArray());
    }
}

public sealed record LocalNetworkResult(DateTime Date, Subnet Subnet, List<Device> Devices, bool First);

/// <summary>
/// Local network scanner (Nmap style, defensive). It only acts on the private subnet this computer is connected to.
/// </summary>
public static class LocalNetwork
{
    public static PortInfo[] CommonPorts => new PortInfo[]
    {
        new(21, "FTP", FindingLevel.Warning, T("Unencrypted file transfer: users and passwords travel in clear text.")),
        new(22, "SSH", FindingLevel.Normal, T("Encrypted remote access (NAS, Linux, routers). Normal if you use it; use strong passwords or keys.")),
        new(23, "Telnet", FindingLevel.Critical, T("UNENCRYPTED remote access. Very common in cheap cameras and routers; exploited by botnets like Mirai. Turn it off.")),
        new(53, "DNS", FindingLevel.Normal, T("DNS server (normal on the router).")),
        new(80, "HTTP", FindingLevel.Normal, T("Unencrypted web panel (router, printer, camera). Change the default password.")),
        new(135, "RPC", FindingLevel.Normal, T("Windows service (normal on PCs).")),
        new(139, "NetBIOS", FindingLevel.Normal, T("Old Windows sharing.")),
        new(443, "HTTPS", FindingLevel.Normal, T("Encrypted web panel.")),
        new(445, "SMB", FindingLevel.Warning, T("Windows shared folders. Check what you share and that guest access is not allowed.")),
        new(554, "RTSP", FindingLevel.Warning, T("Live video (IP cameras). Check that it requires a password.")),
        new(1883, "MQTT", FindingLevel.Warning, T("IoT messaging; often without authentication.")),
        new(3306, "MySQL", FindingLevel.Warning, T("Database exposed on the network.")),
        new(3389, "RDP", FindingLevel.Warning, T("Windows Remote Desktop. Heavily attacked; turn it off if you do not use it.")),
        new(5000, "UPnP/HTTP", FindingLevel.Normal, T("UPnP or web panel (NAS, routers).")),
        new(5357, "WSD", FindingLevel.Normal, T("Windows device discovery.")),
        new(5555, "ADB", FindingLevel.Critical, T("Android debugging open: anyone on the network can control the device (TV, TV box, phone). Turn off network debugging.")),
        new(5900, "VNC", FindingLevel.Warning, T("Remote desktop control; often with a weak password.")),
        new(7547, "TR-069", FindingLevel.Warning, T("Remote management of the router by the Internet provider.")),
        new(8000, T("HTTP alt."), FindingLevel.Normal, T("Alternative web panel (cameras, DVR).")),
        new(8008, "Cast", FindingLevel.Normal, "Chromecast / Google TV."),
        new(8009, "Cast", FindingLevel.Normal, "Chromecast / Google TV."),
        new(8080, T("HTTP alt."), FindingLevel.Normal, T("Alternative web panel.")),
        new(8443, T("HTTPS alt."), FindingLevel.Normal, T("Alternative encrypted web panel.")),
        new(9100, T("Printing"), FindingLevel.Normal, T("Network printer (RAW).")),
        new(49152, "UPnP", FindingLevel.Normal, T("UPnP: the device can open ports on the router automatically.")),
    };

    // ------------------------------------------------------------------ subnet
    private static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    public static Subnet? CurrentSubnet()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()
                     .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                                 && !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                                 && !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                                 && !n.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)))
        {
            var props = ni.GetIPProperties();
            var gw = props.GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            foreach (var u in props.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivate(u.Address)))
            {
                // For safety and time it is limited to /22 (1,022 hosts) at most
                var prefix = Math.Max(u.PrefixLength, 22);
                var mask = new IPAddress(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(prefix == 0 ? 0 : unchecked((int)(0xFFFFFFFFu << (32 - prefix))))));
                return new Subnet(u.Address, mask, gw, ni.Name, prefix);
            }
        }
        return null;
    }

    private static IEnumerable<IPAddress> Hosts(Subnet s)
    {
        var net = BitConverter.ToUInt32(s.Network().GetAddressBytes().Reverse().ToArray(), 0);
        var n = (1u << (32 - s.Prefix)) - 2;
        for (uint i = 1; i <= n; i++) yield return new IPAddress(BitConverter.GetBytes(net + i).Reverse().ToArray());
    }

    // ------------------------------------------------------------------ scan
    public static LocalNetworkResult Scan(IProgress<(int Pct, string Text)>? p = null, CancellationToken ct = default)
    {
        var s = CurrentSubnet() ?? throw new InvalidOperationException(T("There is no active private local network (10.x, 172.16-31.x or 192.168.x)."));
        var hosts = Hosts(s).ToList();
        var alive = new ConcurrentDictionary<string, bool>();
        var ports = CommonPorts;

        // 1) Ping sweep (also fills the ARP table)
        p?.Report((2, T("Looking for devices in {0} ({1} addresses)…", s, hosts.Count)));
        var done = 0;
        Parallel.ForEach(hosts, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = ct }, ip =>
        {
            try { using var ping = new Ping(); if (ping.Send(ip, 600).Status == IPStatus.Success) alive[ip.ToString()] = true; } catch { }
            var h = Interlocked.Increment(ref done);
            if (h % 32 == 0) p?.Report((2 + h * 38 / hosts.Count, T("Looking for devices… {0}/{1}", h, hosts.Count)));
        });

        // 2) ARP table: devices that do not answer ping but are on the network
        var arp = ArpTable();
        foreach (var (ip, _) in arp)
            if (hosts.Any(h => h.ToString() == ip)) alive[ip] = true;
        alive[s.Ip.ToString()] = true;

        var devices = alive.Keys.Select(ip => new Device
        {
            Ip = ip, Mac = arp.TryGetValue(ip, out var m) ? m : null,
            IsThisComputer = ip == s.Ip.ToString(), IsGateway = s.Gateway?.ToString() == ip
        }).OrderBy(d => IPAddress.Parse(d.Ip).GetAddressBytes(), Comparer<byte[]>.Create((a, b) =>
        {
            for (var i = 0; i < 4; i++) { var c = a[i].CompareTo(b[i]); if (c != 0) return c; }
            return 0;
        })).ToList();
        if (devices.FirstOrDefault(d => d.IsThisComputer) is { } me) me.Mac ??= OwnMac(s.Interface);

        // 3) Ports and names
        var total = devices.Count; done = 0;
        Parallel.ForEach(devices, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, d =>
        {
            Parallel.ForEach(ports, new ParallelOptions { MaxDegreeOfParallelism = ports.Length }, pi =>
            {
                if (PortOpen(d.Ip, pi.Port, 700)) lock (d.Ports) d.Ports.Add(pi);
            });
            try
            {
                var t = Dns.GetHostEntryAsync(d.Ip);
                if (t.Wait(1500) && t.Result.HostName != d.Ip) d.Name = t.Result.HostName;
            }
            catch { }
            d.Kind = Guess(d);
            var h = Interlocked.Increment(ref done);
            p?.Report((40 + h * 58 / Math.Max(1, total), T("Checking ports… {0}/{1} devices", h, total)));
        });
        foreach (var d in devices) d.Ports.Sort((a, b) => a.Port.CompareTo(b.Port));

        // 4) What is new compared with the previous inventory
        var known = ReadKnown();
        var first = known is null;
        foreach (var d in devices) d.New = !first && !known!.Contains(Key(d));
        SaveKnown((known ?? new HashSet<string>()).Union(devices.Select(Key)));
        var r = new LocalNetworkResult(DateTime.Now, s, devices, first);
        SaveSummary(r);
        p?.Report((100, T("Done")));
        return r;
    }

    private static string Key(Device d) => d.Mac ?? d.Ip;

    private static bool PortOpen(string ip, int port, int ms)
    {
        try
        {
            using var c = new TcpClient();
            var t = c.ConnectAsync(ip, port);
            return t.Wait(ms) && c.Connected;
        }
        catch { return false; }
    }

    private static string Guess(Device d)
    {
        var p = d.Ports.Select(x => x.Port).ToHashSet();
        if (d.IsThisComputer) return T("This computer");
        if (d.IsGateway) return T("Router / gateway");
        if (p.Contains(5555)) return T("Android / TV (ADB)");
        if (p.Contains(554)) return T("IP camera / recorder");
        if (p.Contains(9100)) return T("Printer");
        if (p.Contains(8008) || p.Contains(8009)) return T("Chromecast / Smart TV");
        if (p.Contains(445) && p.Contains(135)) return T("Windows PC");
        if (p.Contains(445) || p.Contains(5000)) return T("NAS / storage");
        if (p.Contains(1883)) return T("IoT device");
        if (p.Contains(22)) return T("Linux / NAS");
        if (p.Contains(80) || p.Contains(443)) return T("Device with a web panel");
        return p.Count == 0 ? T("No open ports (phone, IoT…)") : T("Unknown");
    }

    // ------------------------------------------------------------------ ARP
    [DllImport("iphlpapi.dll")]
    private static extern int GetIpNetTable(IntPtr table, ref int size, bool order);

    private static Dictionary<string, string> ArpTable()
    {
        var res = new Dictionary<string, string>();
        var size = 0;
        GetIpNetTable(IntPtr.Zero, ref size, false);
        if (size <= 0) return res;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpNetTable(buf, ref size, false) != 0) return res;
            var n = Marshal.ReadInt32(buf);
            for (var i = 0; i < n; i++)
            {
                var row = buf + 4 + i * 24;                      // MIB_IPNETROW
                var len = Marshal.ReadInt32(row, 4);
                var type = Marshal.ReadInt32(row, 20);           // 3 = dynamic, 4 = static, 2 = invalid
                if (len != 6 || type == 2) continue;
                var mac = new byte[6]; Marshal.Copy(row + 8, mac, 0, 6);
                if (mac.All(b => b == 0) || mac.All(b => b == 0xFF) || (mac[0] & 1) == 1) continue; // null, broadcast or multicast
                var ip = new IPAddress((uint)Marshal.ReadInt32(row, 16)).ToString();
                res[ip] = string.Join(":", mac.Select(b => b.ToString("X2")));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return res;
    }

    private static string? OwnMac(string iface)
    {
        var ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == iface);
        var b = ni?.GetPhysicalAddress().GetAddressBytes();
        return b is { Length: 6 } ? string.Join(":", b.Select(x => x.ToString("X2"))) : null;
    }

    /// <summary>MACs with the "locally administered" bit are usually random (phones with Wi-Fi privacy).</summary>
    public static bool RandomMac(string? mac) =>
        mac is { Length: >= 2 } && (Convert.ToByte(mac[..2], 16) & 0x02) != 0;

    // ------------------------------------------------------------------ saved state
    private static string PathOf(string f) => Path.Combine(DesTelemetria.Context.Data, f);

    private static HashSet<string>? ReadKnown()
    {
        try { return File.Exists(PathOf("local-network-known.json")) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(PathOf("local-network-known.json"))) : null; }
        catch { return null; }
    }

    private static void SaveKnown(IEnumerable<string> c)
    {
        Directory.CreateDirectory(DesTelemetria.Context.Data);
        File.WriteAllText(PathOf("local-network-known.json"), JsonSerializer.Serialize(c.Distinct().OrderBy(x => x)));
    }

    public sealed record LocalNetworkSummary(DateTime Date, string Subnet, int Devices, int New, int Critical, int Warnings);

    private static void SaveSummary(LocalNetworkResult r) =>
        File.WriteAllText(PathOf("local-network.json"), JsonSerializer.Serialize(new LocalNetworkSummary(r.Date, r.Subnet.ToString(), r.Devices.Count,
            r.Devices.Count(d => d.New), r.Devices.Count(d => d.Risk == FindingLevel.Critical), r.Devices.Count(d => d.Risk == FindingLevel.Warning))));

    public static LocalNetworkSummary? ReadSummary()
    {
        try { return File.Exists(PathOf("local-network.json")) ? JsonSerializer.Deserialize<LocalNetworkSummary>(File.ReadAllText(PathOf("local-network.json"))) : null; }
        catch { return null; }
    }
}
