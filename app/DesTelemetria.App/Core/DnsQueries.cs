using System.Diagnostics.Eventing.Reader;
using System.Net;

namespace DesTelemetria.Core;

public sealed class QueriedDomain
{
    public string Name { get; init; } = "";
    public int Count { get; set; }
    public DateTime Last { get; set; }
    public HashSet<string> Ips { get; } = new();
    public bool Telemetry { get; init; }
}

public sealed class AppDns
{
    public string Name { get; init; } = "";
    public HashSet<int> Pids { get; } = new();
    public Dictionary<string, QueriedDomain> Domains { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Queries => Domains.Values.Sum(d => d.Count);
    public int Telemetry => Domains.Values.Count(d => d.Telemetry);
}

/// <summary>
/// Reads the operational log of the Windows DNS client (event 3008, query completed) and groups by process
/// which domains each app tried to resolve. It does not capture traffic and needs no drivers.
/// </summary>
public static class DnsQueries
{
    public const string Log = "Microsoft-Windows-DNS-Client/Operational";

    public static bool? IsEnabled()
    {
        try { using var c = new EventLogConfiguration(Log); return c.IsEnabled; } catch { return null; }
    }

    /// <summary>Enables the log with 32 MB circular (requires administrator).</summary>
    public static void Enable()
    {
        using var c = new EventLogConfiguration(Log);
        c.MaximumSizeInBytes = Math.Max(c.MaximumSizeInBytes, 32L * 1024 * 1024);
        c.LogMode = EventLogMode.Circular;
        c.IsEnabled = true;
        c.SaveChanges();
    }

    public static void Disable()
    {
        using var c = new EventLogConfiguration(Log);
        c.IsEnabled = false;
        c.SaveChanges();
    }

    public static bool IsTelemetry(string domain, IEnumerable<string> patterns) =>
        patterns.Any(p => domain.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <param name="names">PID → process name cache (extended with the live processes).</param>
    public static List<AppDns> Read(TimeSpan period, IReadOnlyList<string> patterns, Dictionary<int, string> names, int max = 50000)
    {
        foreach (var m in Processes.TakeSamples()) names[m.Pid] = m.Name;
        var apps = new Dictionary<string, AppDns>(StringComparer.OrdinalIgnoreCase);
        var ms = (long)period.TotalMilliseconds;
        var q = new EventLogQuery(Log, PathType.LogName, $"*[System[(EventID=3008) and TimeCreated[timediff(@SystemTime) <= {ms}]]]") { ReverseDirection = true };
        using var r = new EventLogReader(q);
        var n = 0;
        for (var e = r.ReadEvent(); e is not null && n < max; e = r.ReadEvent(), n++)
            using (e)
            {
                var name = e.Properties.Count > 0 ? e.Properties[0].Value?.ToString()?.TrimEnd('.') ?? "" : "";
                if (name.Length == 0 || name.EndsWith(".in-addr.arpa", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ip6.arpa", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || !name.Contains('.')) continue;
                var pid = e.ProcessId ?? 0;
                var proc = names.TryGetValue(pid, out var p) ? p : T("PID {0} (already ended)", pid);
                if (!apps.TryGetValue(proc, out var app)) apps[proc] = app = new AppDns { Name = proc };
                app.Pids.Add(pid);
                if (!app.Domains.TryGetValue(name, out var d))
                    app.Domains[name] = d = new QueriedDomain { Name = name, Telemetry = IsTelemetry(name, patterns), Last = e.TimeCreated ?? DateTime.MinValue };
                d.Count++;
                if (e.TimeCreated > d.Last) d.Last = e.TimeCreated.Value;
                var res = e.Properties.Count > 4 ? e.Properties[4].Value?.ToString() ?? "" : "";
                foreach (var part in res.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var ip = part.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase) ? part[7..] : part;
                    if (IPAddress.TryParse(ip, out _) && d.Ips.Count < 8) d.Ips.Add(ip);
                }
            }
        return apps.Values.OrderByDescending(a => a.Telemetry).ThenByDescending(a => a.Queries).ToList();
    }
}
