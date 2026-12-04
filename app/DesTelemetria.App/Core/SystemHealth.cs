using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Management;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public enum HealthSeverity { Ok, Info, Low, Medium, High, Critical }

/// <summary>Health values are canonical English (Healthy, Warning, Unhealthy, Unknown): translate them with T() to show them.</summary>
public sealed record Volume(string Letter, string Label, long Free, long Total, string Health)
{
    public double FreePercent => Total == 0 ? 0 : 100.0 * Free / Total;
    public HealthSeverity Severity => Health != "Healthy" ? HealthSeverity.Critical : FreePercent < 5 ? HealthSeverity.Critical : FreePercent < 10 ? HealthSeverity.High : FreePercent < 20 ? HealthSeverity.Medium : HealthSeverity.Ok;
}

public sealed record PhysicalDisk(string Id, string Name, string Kind, string Bus, string Health, string Status, long Size)
{
    public int? Wear { get; set; }
    public int? Temperature { get; set; }
    public long? ReadErrors { get; set; }
    public long? Hours { get; set; }
    public HealthSeverity Severity => Health != "Healthy" ? HealthSeverity.Critical : Wear >= 90 ? HealthSeverity.Critical : ReadErrors > 0 || Status != "OK" ? HealthSeverity.High
                              : Wear >= 70 ? HealthSeverity.Medium : HealthSeverity.Ok;
}

public sealed record AppUpdate(string Name, string Id, string Current, string Available);
public sealed record WindowsUpdate(string Title, HealthSeverity Severity);
public sealed record GroupedEvent(string Provider, int Id, string Title, HealthSeverity Severity, int Count, DateTime Last, string Message);
public sealed record CrashingApp(string Name, int Count, DateTime Last);

/// <summary>Computer health (ported from the kit): disks and SMART, pending restart, updates and system errors.</summary>
public static class SystemHealth
{
    private static readonly ManagementScope Storage = new(@"\\.\root\Microsoft\Windows\Storage");

    private static string HealthText(object? v) => Convert.ToInt32(v ?? 5) switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "Unknown" };

    // ------------------------------------------------------------------ disks
    public static List<Volume> Volumes()
    {
        var r = new List<Volume>();
        try
        {
            using var s = new ManagementObjectSearcher(Storage, new ObjectQuery("SELECT DriveLetter, FileSystemLabel, Size, SizeRemaining, HealthStatus, DriveType FROM MSFT_Volume"));
            foreach (var o in s.Get())
                using (o)
                {
                    if (o["DriveLetter"] is not { } l || Convert.ToChar(l) == '\0' || Convert.ToInt32(o["DriveType"]) != 3) continue;   // 3 = fixed
                    var total = Convert.ToInt64(o["Size"]);
                    if (total == 0) continue;
                    r.Add(new($"{Convert.ToChar(l)}:", o["FileSystemLabel"] as string ?? "", Convert.ToInt64(o["SizeRemaining"]), total, HealthText(o["HealthStatus"])));
                }
        }
        catch
        {
            foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
                r.Add(new(d.Name.TrimEnd('\\'), d.VolumeLabel, d.AvailableFreeSpace, d.TotalSize, "Unknown"));
        }
        return r.OrderBy(v => v.Letter).ToList();
    }

    public static List<PhysicalDisk> Disks(bool withSmart)
    {
        var r = new List<PhysicalDisk>();
        try
        {
            using var s = new ManagementObjectSearcher(Storage, new ObjectQuery("SELECT DeviceId, FriendlyName, MediaType, BusType, HealthStatus, OperationalStatus, Size FROM MSFT_PhysicalDisk"));
            foreach (var o in s.Get())
                using (o)
                {
                    var kind = Convert.ToInt32(o["MediaType"] ?? 0) switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "?" };
                    var bus = Convert.ToInt32(o["BusType"] ?? 0) switch { 3 => "ATA", 6 => "Fibre Channel", 7 => "USB", 8 => "RAID", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 17 => "NVMe", 15 => "Virtual", _ => "?" };
                    var states = o["OperationalStatus"] is ushort[] os ? os : Array.Empty<ushort>();
                    var status = states.All(e => e == 2) ? "OK" : string.Join(", ", states.Select(e => e switch { 3 => "Degraded", 5 => "Predictive failure", 6 => "Error", 10 => "Stopped", 11 => "In service", 13 => "No contact", _ => e.ToString() }));
                    r.Add(new(Convert.ToString(o["DeviceId"]) ?? "", o["FriendlyName"] as string ?? "Disk", kind, bus, HealthText(o["HealthStatus"]), status, Convert.ToInt64(o["Size"] ?? 0L)));
                }
        }
        catch { }
        if (withSmart && r.Count > 0) ReadSmart(r);
        return r;
    }

    /// <summary>Status text for display: each part of the canonical status is translated.</summary>
    public static string StatusText(string status) => string.Join(", ", status.Split(", ").Select(s => T(s)));

    /// <summary>Reliability counters (wear, temperature, errors). Requires administrator.</summary>
    private static void ReadSmart(List<PhysicalDisk> disks)
    {
        const string ps = "Get-PhysicalDisk | ForEach-Object { $r = $_ | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue; " +
                          "[pscustomobject]@{ Id = [string]$_.DeviceId; Wear = $r.Wear; Temp = $r.Temperature; Err = $r.ReadErrorsUncorrected; Hours = $r.PowerOnHours } } | ConvertTo-Json -Compress";
        var output = Run("powershell.exe", $"-NoProfile -NonInteractive -Command \"{ps.Replace("\"", "\\\"")}\"", 40_000);
        if (output is null) return;
        try
        {
            var node = JsonNode.Parse(output.Trim());
            var list = node is JsonArray a ? a.ToList() : new List<JsonNode?> { node };
            foreach (var n in list.OfType<JsonObject>())
            {
                var d = disks.FirstOrDefault(x => x.Id == n["Id"]?.ToString());
                if (d is null) continue;
                int? I(string k) => n[k] is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;
                long? L(string k) => n[k] is JsonValue v && v.TryGetValue<long>(out var x) ? x : null;
                d.Wear = I("Wear"); d.Temperature = I("Temp") is > 0 and var t ? t : null; d.ReadErrors = L("Err"); d.Hours = L("Hours");
            }
        }
        catch { }
    }

    // ------------------------------------------------------------------ pending restart
    public static List<string> PendingRestart()
    {
        var m = new List<string>();
        bool Exists(string k) { using var x = Registry.LocalMachine.OpenSubKey(k); return x is not null; }
        if (Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")) m.Add(T("installation of Windows components"));
        if (Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")) m.Add("Windows Update");
        using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
            if (k?.GetValue("PendingFileRenameOperations") is string[] { Length: > 0 }) m.Add(T("files that are replaced on restart"));
        return m;
    }

    // ------------------------------------------------------------------ events
    private static readonly Dictionary<string, (HealthSeverity S, string Title)> Special = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft-Windows-Kernel-Power|41"] = (HealthSeverity.Critical, "Unexpected shutdown (power cut, hang or blue screen)"),
        ["Microsoft-Windows-WER-SystemErrorReporting|1001"] = (HealthSeverity.Critical, "Blue screen (BugCheck)"),
        ["BugCheck|1001"] = (HealthSeverity.Critical, "Blue screen (BugCheck)"),
        ["disk|7"] = (HealthSeverity.Critical, "Bad sector on a disk"),
        ["disk|11"] = (HealthSeverity.High, "Disk controller error"),
        ["disk|51"] = (HealthSeverity.High, "Paging error on disk"),
        ["disk|153"] = (HealthSeverity.High, "Disk read/write retries"),
        ["Ntfs|55"] = (HealthSeverity.Critical, "Damaged file system (NTFS)"),
        ["Microsoft-Windows-Ntfs|55"] = (HealthSeverity.Critical, "Damaged file system (NTFS)"),
        ["Microsoft-Windows-WHEA-Logger|18"] = (HealthSeverity.Critical, "Hardware error (WHEA)"),
        ["Microsoft-Windows-WHEA-Logger|19"] = (HealthSeverity.Medium, "Corrected hardware error (WHEA)"),
    };

    public static (List<GroupedEvent> System, List<CrashingApp> Apps) Events(int days = 7)
    {
        var ms = (long)TimeSpan.FromDays(days).TotalMilliseconds;
        var groups = new Dictionary<string, (EventRecord Last, int Count, byte Level)>();
        var q = $"*[System[(Level=1 or Level=2 or EventID=41 or EventID=1001 or EventID=7 or EventID=55 or EventID=18) and TimeCreated[timediff(@SystemTime) <= {ms}]]]";
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, q) { ReverseDirection = true });
            for (var ev = reader.ReadEvent(); ev is not null; ev = reader.ReadEvent())
            {
                var k = $"{ev.ProviderName}|{ev.Id}";
                if (groups.TryGetValue(k, out var g)) { groups[k] = (g.Last, g.Count + 1, g.Level); ev.Dispose(); }
                else groups[k] = (ev, 1, ev.Level ?? 4);   // ReverseDirection: the first is the most recent
            }
        }
        catch { }
        var system = new List<GroupedEvent>();
        foreach (var (k, g) in groups)
        {
            var sp = Special.TryGetValue(k, out var e);
            if (!sp && g.Level > 2) { g.Last.Dispose(); continue; }   // warnings that are not special
            string msg = "";
            try { msg = (g.Last.FormatDescription() ?? "").Split('\n')[0].Trim(); } catch { }
            system.Add(new(g.Last.ProviderName, g.Last.Id, sp ? T(e.Title) : $"{g.Last.ProviderName} (Id {g.Last.Id})",
                           sp ? e.S : g.Level == 1 ? HealthSeverity.High : HealthSeverity.Low, g.Count, g.Last.TimeCreated ?? DateTime.MinValue, msg));
            g.Last.Dispose();
        }

        var apps = new Dictionary<string, (int Count, DateTime Last)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName,
                $"*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[timediff(@SystemTime) <= {ms}]]]"));
            for (var ev = reader.ReadEvent(); ev is not null; ev = reader.ReadEvent())
                using (ev)
                {
                    var app = ev.Properties.Count > 0 ? ev.Properties[0].Value?.ToString() ?? "?" : "?";
                    var t = ev.TimeCreated ?? DateTime.MinValue;
                    apps[app] = apps.TryGetValue(app, out var a) ? (a.Count + 1, t > a.Last ? t : a.Last) : (1, t);
                }
        }
        catch { }
        return (system.OrderByDescending(s => s.Severity).ThenByDescending(s => s.Count).ToList(),
                apps.Select(a => new CrashingApp(a.Key, a.Value.Count, a.Value.Last)).OrderByDescending(a => a.Count).Take(20).ToList());
    }

    // ------------------------------------------------------------------ updates
    public static bool HasWinget() => Executable("winget.exe") is not null;

    private static string? Executable(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(p => p.Length > 0)
            .Select(p => { try { return Path.Combine(Environment.ExpandEnvironmentVariables(p), name); } catch { return ""; } })
            .FirstOrDefault(File.Exists);

    /// <summary>Programs with an update according to winget (null = winget not available or did not answer).</summary>
    public static List<AppUpdate>? WingetUpdates()
    {
        if (!HasWinget()) return null;
        var output = Run("winget.exe", "upgrade --include-unknown --accept-source-agreements --disable-interactivity", 120_000);
        return output is null ? null : ParseWinget(output);
    }

    /// <summary>«winget upgrade» table by column positions (in English or Spanish).</summary>
    public static List<AppUpdate> ParseWinget(string output)
    {
        var r = new List<AppUpdate>();
        // Progress animations use \r: from each line what counts is what follows the last one.
        var lines = output.Replace("\r\n", "\n").Split('\n').Select(l => l[(l.LastIndexOf('\r') + 1)..]).ToList();
        var sep = lines.FindIndex(l => l.TrimStart().StartsWith("----------"));
        if (sep < 1) return r;
        var head = lines[sep - 1];
        int Col(params string[] n) => n.Select(x => head.IndexOf(x, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
        int cId = Col("Id"), cVer = Col("Version", "Versión"), cAvail = Col("Available", "Disponible"), cSource = Col("Source", "Origen");
        if (cId < 0 || cVer < 0 || cAvail < 0) return r;
        string Cut(string l, int from, int to) => from >= l.Length ? "" : l[from..Math.Min(l.Length, to < 0 ? l.Length : to)].Trim();
        foreach (var l in lines.Skip(sep + 1))
        {
            if (l.Trim().Length == 0 || l.Length <= cAvail) continue;
            if (char.IsDigit(l.TrimStart().FirstOrDefault()) && l.Contains(' ') && !l.Contains("  ")) continue;   // «3 upgrades available.»
            var id = Cut(l, cId, cVer);
            if (id.Length == 0 || id.Contains(' ')) continue;
            r.Add(new(Cut(l, 0, cId), id, Cut(l, cVer, cAvail), Cut(l, cAvail, cSource)));
        }
        return r;
    }

    /// <summary>Pending Windows updates (Windows Update Agent). null = it did not answer in time.</summary>
    public static List<WindowsUpdate>? WindowsUpdates(int timeoutMs = 180_000)
    {
        var t = Task.Run(() =>
        {
            dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session")!)!;
            dynamic res = s.CreateUpdateSearcher().Search("IsInstalled=0 and IsHidden=0");
            var l = new List<WindowsUpdate>();
            foreach (dynamic u in res.Updates)
            {
                string title = u.Title;
                var g = System.Text.RegularExpressions.Regex.IsMatch(title, "Security Intelligence|inteligencia de seguridad|Definition|definiciones", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? HealthSeverity.Low
                      : System.Text.RegularExpressions.Regex.IsMatch(title, "Security|Seguridad|Cumulative|acumulativa", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? HealthSeverity.High : HealthSeverity.Medium;
                l.Add(new(title, g));
            }
            return l;
        });
        return t.Wait(timeoutMs) ? t.Result : null;
    }

    // ------------------------------------------------------------------ utilities
    private static string? Run(string exe, string args, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            })!;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return null; }
            return output.Result;
        }
        catch { return null; }
    }
}
