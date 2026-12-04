using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesTelemetria.Core;

/// <summary>An app (executable) with its network activity.</summary>
public sealed class NetworkApp
{
    public string Key = "";            // lower-case path (or name when there is no path)
    public string Name = "";
    public string? Path, Company;
    public readonly HashSet<int> Pids = new();
    public readonly List<Connection> Connections = new();
    public int Remote => Connections.Count(Network.IsRemote);
    public int Listening => Connections.Count(c => c.State == "LISTEN" || (c.Protocol.StartsWith("UDP") && c.Remote.Length == 0));
    public bool Blocked;
}

public sealed record NetworkSnapshot(List<NetworkApp> Apps, HashSet<string> Rules);

public static class Network
{
    private static readonly string[] NotBlockable =
        { "svchost.exe", "lsass.exe", "services.exe", "wininit.exe", "csrss.exe", "smss.exe", "System", "spoolsv.exe", "dwm.exe" };

    public static bool IsRemote(Connection c) =>
        c.RemoteIp is { } ip && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)
        && c.State is "ESTABLISHED" or "SYN_SENT" or "CLOSE_WAIT" or "FIN_WAIT1" or "FIN_WAIT2" or "TIME_WAIT" or "LAST_ACK";

    /// <summary>Why blocking is not allowed (components all of Windows depends on), or null.</summary>
    public static string? WhyNotBlock(NetworkApp a)
    {
        if (a.Path is null) return T("The executable path is unknown (open the app as administrator).");
        if (NotBlockable.Contains(System.IO.Path.GetFileName(a.Path), StringComparer.OrdinalIgnoreCase))
            return T("{0} is a core Windows component: blocking it would cut the network of the whole system (DNS, updates, services).", System.IO.Path.GetFileName(a.Path));
        return null;
    }

    /// <summary>Groups the connections by executable. <paramref name="info"/> resolves the path/company of each process.</summary>
    public static NetworkSnapshot Take(Func<Sample, ProcessInfo> info)
    {
        var samples = Processes.TakeSamples().GroupBy(m => m.Pid).ToDictionary(g => g.Key, g => g.First());
        var connections = Processes.Connections();
        var rules = BlockRules();
        var apps = new Dictionary<string, NetworkApp>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in connections)
        {
            if (c.Pid <= 4 && c.Pid != 4) continue;
            if (!samples.TryGetValue(c.Pid, out var m)) continue;
            var i = info(m);
            var key = (i.Path ?? m.Name).ToLowerInvariant();
            if (!apps.TryGetValue(key, out var a))
                apps[key] = a = new NetworkApp { Key = key, Name = m.Name, Path = i.Path, Company = i.Company };
            a.Pids.Add(c.Pid);
            a.Connections.Add(c);
        }

        // Apps blocked by us (they have no connections, but must be unblockable)
        foreach (var (name, path) in rules)
        {
            if (string.IsNullOrEmpty(path)) continue;
            var key = path.ToLowerInvariant();
            if (!apps.ContainsKey(key))
                apps[key] = new NetworkApp { Key = key, Name = System.IO.Path.GetFileName(path), Path = path };
        }
        var ruleNames = rules.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var a in apps.Values.Where(a => a.Path is not null))
            a.Blocked = ruleNames.Contains(Scanner.NetworkBlockControl(a.Path!).Rule!);
        return new(apps.Values.ToList(), ruleNames);
    }

    /// <summary>Active firewall rules created by des-telemetria (name, program).</summary>
    public static List<(string Name, string? Path)> BlockRules()
    {
        var res = new List<(string, string?)>();
        try
        {
            dynamic pol = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!)!;
            foreach (dynamic r in pol.Rules)
            {
                string n = r.Name;
                if (n.StartsWith("DesTelemetria-Block-", StringComparison.OrdinalIgnoreCase) && (bool)r.Enabled)
                    res.Add((n, (string?)r.ApplicationName));
            }
        }
        catch { }
        return res;
    }

    // ------------------------------------------------------------------ block / unblock (with backup)
    public static string Block(NetworkApp a, Backups backups)
    {
        var c = Scanner.NetworkBlockControl(a.Path!, a.Company);
        var b = new Engine().Apply(c);
        return backups.Save(new[] { b });
    }

    public static void Unblock(NetworkApp a, Backups backups)
    {
        var c = Scanner.NetworkBlockControl(a.Path!);
        var original = backups.Original(c.Id)
                       ?? new JsonObject { ["Id"] = c.Id, ["Type"] = "FirewallProgram", ["Rule"] = c.Rule, ["Created"] = true };
        // If the original backup says the rule already existed, it is removed anyway: the user asked to unblock.
        original["Created"] = true;
        new Engine().Revert(original);
    }

    // ------------------------------------------------------------------ known apps (to flag the new ones)
    private static string KnownPath(string folder) => System.IO.Path.Combine(folder, "network-known.json");

    public static HashSet<string>? ReadKnown(string folder)
    {
        var f = KnownPath(folder);
        if (!File.Exists(f)) return null;
        try { return JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(f)) is { } s ? new HashSet<string>(s, StringComparer.OrdinalIgnoreCase) : null; }
        catch { return null; }
    }

    public static void SaveKnown(string folder, IEnumerable<string> keys)
    {
        Directory.CreateDirectory(folder);
        // Saved compacted (without the user name in the path)
        File.WriteAllText(KnownPath(folder), JsonSerializer.Serialize(keys.Select(Scanner.Compact).Distinct().OrderBy(x => x)));
    }

    public static string Expand(string key) => Environment.ExpandEnvironmentVariables(key);

    // ------------------------------------------------------------------ summary for the card
    public static (int Apps, int Remote, int Blocked) Count()
    {
        var snap = Take(m => Processes.Info(m.Pid, m.Name));
        return (snap.Apps.Count(a => a.Connections.Count > 0), snap.Apps.Sum(a => a.Remote), snap.Apps.Count(a => a.Blocked));
    }
}
