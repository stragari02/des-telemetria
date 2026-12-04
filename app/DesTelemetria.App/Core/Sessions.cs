using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesTelemetria.Core;

/// <summary>A change saved inside a session (one backup record).</summary>
public sealed class SavedChange
{
    public required JsonObject Record { get; init; }
    public string Id => Record["Id"]?.GetValue<string>() ?? "?";
    public string Type => Record["Type"]?.GetValue<string>() ?? "?";
    public string Tool => Sessions.ToolOf(Record);
    public string Description => Sessions.Describe(Record);
    public bool Restored { get; set; }
    public bool Reversible => Type is not ("Manual" or "?" or "Deleted" or "Defender");
}

/// <summary>A saved session = one backups/backup-&lt;date&gt;.json file (one application of changes).</summary>
public sealed class SavedSession
{
    public required string File { get; init; }
    public required DateTime Date { get; init; }
    public required List<SavedChange> Changes { get; init; }
    public DateTime? RestoredAt { get; set; }
    public string Name => Path.GetFileNameWithoutExtension(File);
    public int Pending => Changes.Count(c => c.Reversible && !c.Restored);
    public string Tools => string.Join(", ", Changes.Select(c => c.Tool).Distinct());
}

/// <summary>
/// Unified save and restore: every application of changes by ANY tool leaves a session in
/// backups/. Here they are listed and restored (whole or change by change), in reverse order.
/// What was restored is noted in backups/restored-&lt;session&gt;.json so it is not repeated.
/// Compatible with Revert.ps1 (same format).
/// </summary>
public static class Sessions
{
    public static string Folder => Path.Combine(Context.Root, "backups");
    private static string Mark(string sessionName) => Path.Combine(Folder, $"restored-{sessionName}.json");

    public static List<SavedSession> List()
    {
        var res = new List<SavedSession>();
        if (!Directory.Exists(Folder)) return res;
        foreach (var f in Directory.GetFiles(Folder, Backups.Prefix + "*.json").OrderByDescending(x => x, StringComparer.Ordinal))
        {
            JsonNode? n;
            try { n = JsonNode.Parse(System.IO.File.ReadAllText(f)); } catch { continue; }
            var items = n switch { JsonArray a => a.OfType<JsonObject>().ToList(), JsonObject o => new List<JsonObject> { o }, _ => new List<JsonObject>() };
            var name = Path.GetFileNameWithoutExtension(f);
            var date = DateTime.TryParseExact(name.Replace(Backups.Prefix, ""), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : System.IO.File.GetLastWriteTime(f);
            var s = new SavedSession { File = f, Date = date, Changes = items.Select(i => new SavedChange { Record = i }).ToList() };
            var (ids, when) = ReadMark(name);
            foreach (var c in s.Changes) c.Restored = ids.Contains(c.Id);
            if (ids.Count > 0) s.RestoredAt = when;
            res.Add(s);
        }
        return res;
    }

    private static (HashSet<string> Ids, DateTime? Date) ReadMark(string name)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (System.IO.File.Exists(Mark(name)) && JsonNode.Parse(System.IO.File.ReadAllText(Mark(name))) is JsonObject o)
            {
                foreach (var x in o["Ids"]?.AsArray() ?? new JsonArray()) if (x?.GetValue<string>() is { } s) ids.Add(s);
                return (ids, DateTime.TryParse(o["Date"]?.GetValue<string>(), System.Globalization.CultureInfo.CurrentCulture, System.Globalization.DateTimeStyles.None, out var f) ? f : null);
            }
        }
        catch { }
        return (ids, null);
    }

    /// <summary>
    /// Restores the pending changes of a session (or only <paramref name="ids"/>), from last to first.
    /// Returns the restored ones and the errors (id → message).
    /// </summary>
    public static (List<string> Restored, Dictionary<string, string> Errors) Restore(SavedSession s, IEnumerable<string>? ids = null)
    {
        var filter = ids is null ? null : new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var ok = new List<string>(); var errors = new Dictionary<string, string>();
        var engine = new Engine();
        foreach (var c in Enumerable.Reverse(s.Changes).Where(c => c.Reversible && !c.Restored && (filter is null || filter.Contains(c.Id))))
        {
            try { engine.Revert(c.Record); c.Restored = true; ok.Add(c.Id); }
            catch (Exception ex) { errors[c.Id] = ex.Message; }
        }
        if (ok.Count > 0)
        {
            var (previous, _) = ReadMark(s.Name);
            previous.UnionWith(ok);
            var o = new JsonObject { ["Session"] = s.Name, ["Date"] = DateTime.Now.ToString("o"), ["Ids"] = new JsonArray(previous.Select(x => (JsonNode)x).ToArray()) };
            System.IO.File.WriteAllText(Mark(s.Name), o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(true));
            s.RestoredAt = DateTime.Now;
            Context.Backups.Reload();
        }
        return (ok, errors);
    }

    /// <summary>Changes of this session that a LATER session (not restored) touched again.</summary>
    public static List<string> Conflicts(SavedSession s, IReadOnlyList<SavedSession> all) =>
        s.Changes.Where(c => !c.Restored && all.Any(o => o.Date > s.Date && o.Changes.Any(x => !x.Restored && x.Id.Equals(c.Id, StringComparison.OrdinalIgnoreCase))))
                 .Select(c => c.Id).ToList();

    // ------------------------------------------------------------------ readable description
    /// <summary>Name of the tool that made the change, in the current language.</summary>
    public static string ToolOf(JsonObject b)
    {
        var id = b["Id"]?.GetValue<string>() ?? "";
        if (b["Tool"]?.GetValue<string>() is { Length: > 0 } h) return T(h);
        if (id.StartsWith("HARD-", StringComparison.OrdinalIgnoreCase)) return T("Hardening");
        if (id.StartsWith("PERS-", StringComparison.OrdinalIgnoreCase)) return T("Persistence");
        if (id.StartsWith("PRIV-", StringComparison.OrdinalIgnoreCase)) return T("Privacy in use");
        if (b["Rule"]?.GetValue<string>()?.StartsWith("DesTelemetria-Block-", StringComparison.OrdinalIgnoreCase) == true) return T("Network");
        return T("Telemetry");
    }

    public static string Describe(JsonObject b)
    {
        string S(string k) => b[k] is JsonValue v && v.TryGetValue<string>(out var x) ? x : "";
        return S("Type") switch
        {
            "Reg" => T("Registry {0}", $"{S("Path")}\\{S("Name")}"),
            "Service" => T("Service {0} disabled", S("Service")),
            "Task" => T("Scheduled tasks disabled ({0})", (b["Tasks"] as JsonArray)?.Count ?? 1),
            "Env" => T("Environment variable {0}", S("Variable")),
            "Quarantine" => T("In quarantine: {0}", S("Original")),
            "Deleted" => T("Permanently deleted (cannot be restored): {0}", S("Original")),
            "Defender" => T("Defender: {0} · {1}", S("Reason"), S("Original")),
            "PathEnv" => T("{0} PATH: {1} entries removed", ShortcutsAndPaths.ScopeName(S("Scope")), b["Removed"]?.AsArray().Count ?? 0),
            "Firewall" or "FirewallProgram" => T("Firewall rule {0}", S("Rule")),
            "Startup" => T("Removed from startup: {0}", S("Name")),
            "EventLog" => T("Event log {0} disabled", S("Log")),
            "Text" => T("Setting in {0}", Path.GetFileName(S("File"))),
            "File" => b["IsDirectory"]?.GetValue<bool>() == true ? T("Folder moved to the Recycle Bin: {0}", S("Original")) : T("File moved to the Recycle Bin: {0}", S("Original")),
            "Link" => T("Broken link deleted: {0}", S("Original")),
            _ => S("Id")
        };
    }
}
