using System.Diagnostics.Eventing.Reader;
using System.Security.Principal;

namespace DesTelemetria.Core;

public enum EventSeverity { Info, Medium, High, Critical }

public sealed class SecurityEvent
{
    public DateTime Date { get; init; }
    public EventSeverity Severity { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Source { get; init; } = "";
    public int Id { get; init; }
}

public sealed record EventsResult(List<SecurityEvent> Events, List<string> Inaccessible, List<string> Disabled);

/// <summary>Reads the security-relevant events from the Windows logs and explains them.</summary>
public static class SecurityEvents
{
    private sealed record Def(string Log, int Id, EventSeverity Severity, string Title, Func<EventRecord, string?> Detail);

    private static string P(EventRecord e, int i) => i < e.Properties.Count ? e.Properties[i].Value?.ToString() ?? "" : "";

    private static string Sid(string s)
    {
        try { return new SecurityIdentifier(s).Translate(typeof(NTAccount)).Value; } catch { return s; }
    }

    private static string Desc(EventRecord e)
    {
        string d;
        try { d = e.FormatDescription() ?? ""; } catch { return ""; }
        var lines = d.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        // Defender: extract threat, severity, path and action (messages in English or Spanish)
        string? Field(params string[] keys) => lines
            .Where(l => keys.Any(k => l.StartsWith(k + ":", StringComparison.OrdinalIgnoreCase)))
            .Select(l => l[(l.IndexOf(':') + 1)..].Trim()).FirstOrDefault(v => v.Length > 0);
        var name = Field("Name", "Nombre");
        var sev = Field("Severity", "Gravedad");
        var path = Field("Path", "Ruta de acceso", "Ruta");
        var action = Field("Action", "Acción");
        if (name is not null)
            return T("Threat: {0}", name) + (sev is null ? "" : T(" (severity {0})", sev)) + (path is null ? "" : $" · {path}") + (action is null ? "" : T(" · action: {0}", action));
        return lines.FirstOrDefault() ?? "";
    }

    // Titles are in English and translated when shown (the events are read again on every language change).
    private static readonly Def[] Definitions =
    {
        new("Security", 1102, EventSeverity.Critical, "The security log was cleared", e => T("Cleared by {0}. Clearing the logs is typical to hide an intrusion.", $"{P(e, 2)}\\{P(e, 1)}")),
        new("System", 104, EventSeverity.Critical, "An event log was cleared", e => T("Log \"{0}\" cleared by {1}.", P(e, 2), $"{P(e, 1)}\\{P(e, 0)}")),
        new("Security", 4720, EventSeverity.High, "User account created", e => T("Account \"{0}\" created by {1}.", P(e, 0), P(e, 4))),
        new("Security", 4732, EventSeverity.High, "User added to a local group", e => T("{0} added to \"{1}\" by {2}.", P(e, 0) is "-" or "" ? Sid(P(e, 1)) : P(e, 0), P(e, 2), P(e, 6))),
        new("Security", 4625, EventSeverity.Medium, "Failed sign-in", e =>
            T("User \"{0}\" · type {1} · from {2} · process {3}", $"{P(e, 6)}\\{P(e, 5)}", LogonType(P(e, 10)), P(e, 19) is "-" or "" ? T("local") : P(e, 19), Path.GetFileName(P(e, 18)))),
        new("System", 7045, EventSeverity.Medium, "Service installed", e => T("\"{0}\" · {1} · start {2} · account {3}", P(e, 0), P(e, 1), P(e, 3), P(e, 4))),
        new("Microsoft-Windows-TaskScheduler/Operational", 106, EventSeverity.Medium, "Scheduled task registered", e => T("\"{0}\" registered by {1}", P(e, 0), P(e, 1))),
        new("Microsoft-Windows-Windows Defender/Operational", 1116, EventSeverity.High, "Defender detected a threat", Desc),
        new("Microsoft-Windows-Windows Defender/Operational", 1117, EventSeverity.Medium, "Defender acted against a threat", Desc),
        new("Microsoft-Windows-Windows Defender/Operational", 5001, EventSeverity.High, "Real-time protection turned off", e => T("Defender real-time protection was turned off.")),
        new("Microsoft-Windows-Windows Defender/Operational", 5007, EventSeverity.High, "Exclusion added to Defender", e =>
        {
            var d = "";
            try { d = e.FormatDescription() ?? ""; } catch { }
            if (!d.Contains("Exclusions", StringComparison.OrdinalIgnoreCase)) return null; // only exclusion changes
            var value = d.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("New value", StringComparison.OrdinalIgnoreCase) || l.Contains("Nuevo valor"))?.Trim();
            return (value ?? T("Exclusions changed")) + T(". Malware often excludes itself from scanning.");
        }),
        new("Microsoft-Windows-TerminalServices-LocalSessionManager/Operational", 21, EventSeverity.Medium, "Remote sign-in (Remote Desktop)", e =>
            P(e, 2) is "LOCAL" or "" ? null : T("User {0} from {1}", P(e, 0), P(e, 2))),
    };

    public const string TasksLog = "Microsoft-Windows-TaskScheduler/Operational";

    /// <summary>true/false = task log on/off; null = could not be queried.</summary>
    public static bool? TasksLogEnabled()
    {
        try { using var c = new EventLogConfiguration(TasksLog); return c.IsEnabled; }
        catch { return null; }
    }

    /// <summary>Turns on the operational log of the Task Scheduler (requires administrator).</summary>
    public static void EnableTasksLog()
    {
        using var c = new EventLogConfiguration(TasksLog);
        if (c.IsEnabled) return;
        c.IsEnabled = true;
        c.SaveChanges();
    }

    private static string LogonType(string t) => t switch
    {
        "2" => T("interactive"), "3" => T("network"), "4" => T("batch"), "5" => T("service"), "7" => T("unlock"), "8" => T("network (clear text)"),
        "10" => T("remote (RDP)"), "11" => T("cached credentials"), _ => t
    };

    public static EventsResult Read(int days, int maxPerType = 300)
    {
        var res = new List<SecurityEvent>();
        var inaccessible = new List<string>();
        var disabled = new List<string>();
        var ms = (long)TimeSpan.FromDays(days).TotalMilliseconds;

        foreach (var g in Definitions.GroupBy(d => d.Log))
        {
            try
            {
                using var cfg = new EventLogConfiguration(g.Key);
                if (!cfg.IsEnabled) { disabled.Add(g.Key); continue; }
            }
            catch (EventLogNotFoundException) { continue; }
            catch (UnauthorizedAccessException) { inaccessible.Add(g.Key); continue; }
            catch { }

            foreach (var d in g)
            {
                var q = new EventLogQuery(d.Log, PathType.LogName,
                    $"*[System[(EventID={d.Id}) and TimeCreated[timediff(@SystemTime) <= {ms}]]]") { ReverseDirection = true };
                try
                {
                    using var r = new EventLogReader(q);
                    var n = 0;
                    for (var e = r.ReadEvent(); e is not null && n < maxPerType; e = r.ReadEvent())
                        using (e)
                        {
                            string? det;
                            try { det = d.Detail(e); } catch { det = ""; }
                            if (det is null) continue;
                            res.Add(new SecurityEvent { Date = e.TimeCreated ?? DateTime.MinValue, Severity = d.Severity, Title = T(d.Title), Detail = det, Source = d.Log, Id = d.Id });
                            n++;
                        }
                }
                catch (UnauthorizedAccessException) { if (!inaccessible.Contains(d.Log)) inaccessible.Add(d.Log); break; }
                catch (EventLogException) { }
            }
        }
        return new(res.OrderByDescending(e => e.Date).ToList(), inaccessible, disabled);
    }
}
