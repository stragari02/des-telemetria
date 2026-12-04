using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesTelemetria.Core;

/// <summary>
/// Converts, once, the data saved by the Spanish version (respaldos/, escaneo/, cuarentena/, reportes/)
/// to the English names and fields (backups/, data/, quarantine/, reports/). The map of names lives in
/// lib/legacy.json (the PowerShell module uses the same one).
///  · Backups and quarantine records are converted field by field, so they can still be undone.
///  · Analysis summaries and the inventory are converted; caches and results that are regenerated are not.
///  · The originals are never deleted: each old folder is moved, untouched, to legacy/.
/// It is idempotent: what already exists in the new folders is not overwritten, and if an old folder
/// cannot be moved (a file in use) it is retried on the next start.
/// </summary>
public static class Migration
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly UTF8Encoding Utf8 = new(false);

    public static string LegacyFolder(string root) => Path.Combine(root, "legacy");

    /// <summary>Runs the migration if there is something to migrate. Returns what was done (also written to data/migration.log).</summary>
    public static List<string> Run(string root)
    {
        var log = new List<string>();
        try
        {
            var mapPath = Path.Combine(root, "lib", "legacy.json");
            if (!File.Exists(mapPath)) return log;
            var map = JsonNode.Parse(File.ReadAllText(mapPath))!.AsObject();
            var folders = Dict(map["Folders"]);
            if (!folders.Keys.Any(k => Directory.Exists(Path.Combine(root, k)))) return log;

            var m = new Map(map);
            foreach (var (oldName, newName) in folders)
            {
                var oldDir = Path.Combine(root, oldName);
                if (!Directory.Exists(oldDir)) continue;
                var newDir = Path.Combine(root, newName);
                try
                {
                    Directory.CreateDirectory(newDir);
                    switch (oldName)
                    {
                        case "respaldos": Backups(oldDir, newDir, m, log); break;
                        case "cuarentena": Quarantine(oldDir, newDir, m, log); break;
                        case "escaneo": Data(root, oldDir, newDir, m, log); break;
                        case "reportes": Reports(oldDir, newDir, m, log); break;
                    }
                    MoveToLegacy(root, oldDir, log);
                }
                catch (Exception ex) { log.Add($"{oldName}: {ex.Message}"); }
            }
            if (log.Count > 0)
            {
                var data = Path.Combine(root, "data");
                Directory.CreateDirectory(data);
                File.AppendAllLines(Path.Combine(data, "migration.log"), log.Prepend($"--- {DateTime.Now:o}"), Utf8);
            }
        }
        catch (Exception ex) { log.Add(ex.Message); }
        return log;
    }

    // ------------------------------------------------------------------ steps
    private static void Backups(string oldDir, string newDir, Map m, List<string> log)
    {
        foreach (var f in Directory.GetFiles(oldDir, "*.json"))
        {
            var target = Path.Combine(newDir, m.FileName(Path.GetFileName(f)));
            if (File.Exists(target)) continue;
            WriteJson(target, m.Convert(JsonNode.Parse(File.ReadAllText(f))));
            log.Add($"{Path.GetFileName(f)} → backups/{Path.GetFileName(target)}");
        }
    }

    private static void Quarantine(string oldDir, string newDir, Map m, List<string> log)
    {
        foreach (var f in Directory.GetFiles(oldDir))
        {
            var name = Path.GetFileName(f);
            if (name.EndsWith(".cuarentena", StringComparison.OrdinalIgnoreCase))
            {
                var target = Path.Combine(newDir, Path.GetFileNameWithoutExtension(f) + ".quarantine");
                if (!File.Exists(target)) { File.Copy(f, target); log.Add($"{name} → quarantine/{Path.GetFileName(target)}"); }
            }
            else if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var target = Path.Combine(newDir, name);
                if (!File.Exists(target)) { WriteJson(target, m.Convert(JsonNode.Parse(File.ReadAllText(f)))); log.Add($"{name} → quarantine/{name}"); }
            }
        }
    }

    private static void Data(string root, string oldDir, string newDir, Map m, List<string> log)
    {
        foreach (var (oldName, newName) in m.DataFiles)
        {
            var f = Path.Combine(oldDir, oldName);
            var target = Path.Combine(newDir, newName);
            if (!File.Exists(f) || File.Exists(target)) continue;
            try { WriteJson(target, m.Convert(JsonNode.Parse(File.ReadAllText(f)))); log.Add($"{oldName} → data/{newName}"); }
            catch (Exception ex) { log.Add($"{oldName}: {ex.Message}"); }
        }
        // Theme chosen in the Spanish version (tema.json) → data/settings.json, unless one is already saved.
        var theme = Path.Combine(oldDir, "tema.json");
        if (File.Exists(theme))
            try
            {
                var id = JsonNode.Parse(File.ReadAllText(theme))?["Id"]?.GetValue<string>();
                var settingsPath = Path.Combine(newDir, "settings.json");
                var settings = File.Exists(settingsPath) ? JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject ?? new() : new JsonObject();
                if (id is not null && settings["Theme"] is null)
                {
                    settings["Theme"] = m.Themes.GetValueOrDefault(id, id);
                    WriteJson(settingsPath, settings);
                    log.Add($"tema.json → data/settings.json (Theme = {settings["Theme"]})");
                }
            }
            catch (Exception ex) { log.Add($"tema.json: {ex.Message}"); }
        // The rest (caches, last scan, disk space analysis, logs) is regenerated with the new format.
    }

    private static void Reports(string oldDir, string newDir, Map m, List<string> log)
    {
        foreach (var f in Directory.GetFiles(oldDir))
        {
            var target = Path.Combine(newDir, m.FileName(Path.GetFileName(f)));
            if (File.Exists(target)) continue;
            File.Copy(f, target);
            log.Add($"{Path.GetFileName(f)} → reports/{Path.GetFileName(target)}");
        }
    }

    private static void MoveToLegacy(string root, string oldDir, List<string> log)
    {
        var legacy = LegacyFolder(root);
        Directory.CreateDirectory(legacy);
        var target = Path.Combine(legacy, Path.GetFileName(oldDir));
        if (Directory.Exists(target)) target += "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        try { Directory.Move(oldDir, target); log.Add($"{Path.GetFileName(oldDir)}/ → legacy/{Path.GetFileName(target)}/ (originals, untouched)"); }
        catch (Exception ex) { log.Add($"{Path.GetFileName(oldDir)}/ stays in place for now: {ex.Message}"); }
    }

    private static void WriteJson(string path, JsonNode? n) =>
        File.WriteAllText(path, n?.ToJsonString(Indented) ?? "null", Utf8);

    private static Dictionary<string, string> Dict(JsonNode? n) =>
        n is JsonObject o ? o.Where(p => p.Value is JsonValue).ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.Ordinal) : new();

    // ------------------------------------------------------------------ name map
    private sealed class Map
    {
        public readonly Dictionary<string, string> Keys, DataFiles, Themes, Prefixes;
        public readonly Dictionary<string, Dictionary<string, string>> Values;

        public Map(JsonObject map)
        {
            Keys = Dict(map["Keys"]);
            DataFiles = Dict(map["DataFiles"]);
            Themes = Dict(map["Themes"]);
            Prefixes = Dict(map["FilePrefixes"]);
            Values = (map["Values"] as JsonObject ?? new()).ToDictionary(p => p.Key, p => Dict(p.Value), StringComparer.Ordinal);
        }

        /// <summary>respaldo-X.json → backup-X.json, restaurado-respaldo-X.json → restored-backup-X.json, auditoria-X → audit-X.</summary>
        public string FileName(string name)
        {
            foreach (var (o, n) in Prefixes.OrderByDescending(p => p.Key.Length))
                if (name.StartsWith(o, StringComparison.OrdinalIgnoreCase)) return n + name[o.Length..];
            return name;
        }

        public JsonNode? Convert(JsonNode? n, string? key = null)
        {
            switch (n)
            {
                case JsonObject o:
                    var r = new JsonObject();
                    foreach (var (k, v) in o)
                    {
                        var nk = Keys.GetValueOrDefault(k, k);
                        r[nk] = Convert(v, nk);
                    }
                    return r;
                case JsonArray a:
                    return new JsonArray(a.Select(x => Convert(x, key)).ToArray());
                case JsonValue v when key is not null && v.TryGetValue<string>(out var s):
                    if (Values.TryGetValue(key, out var vm) && vm.TryGetValue(s, out var mapped)) return mapped;
                    if (key == "Session") return FileName(s);
                    if (key == "File") return QuarantinePath(s);
                    return v.DeepClone();
                default:
                    return n?.DeepClone();
            }
        }

        /// <summary>The quarantined files now live in quarantine\ with the .quarantine extension.</summary>
        private static string QuarantinePath(string s)
        {
            var i = s.IndexOf(@"\cuarentena\", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return s;
            var r = s[..i] + @"\quarantine\" + s[(i + @"\cuarentena\".Length)..];
            return r.EndsWith(".cuarentena", StringComparison.OrdinalIgnoreCase) ? r[..^".cuarentena".Length] + ".quarantine" : r;
        }
    }
}
