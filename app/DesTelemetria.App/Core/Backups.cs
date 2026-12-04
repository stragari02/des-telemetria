using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesTelemetria.Core;

/// <summary>
/// Backups in backups/backup-&lt;date&gt;.json (same format as Apply.ps1).
/// To revert a control its OLDEST backup is used: the original state before any change.
/// </summary>
public sealed class Backups
{
    public const string Prefix = "backup-";
    private readonly string _dir;
    private readonly Dictionary<string, JsonObject> _originals = new(StringComparer.OrdinalIgnoreCase);

    public Backups(string dir) { _dir = dir; Reload(); }

    public void Reload()
    {
        _originals.Clear();
        if (!Directory.Exists(_dir)) return;
        foreach (var f in Directory.GetFiles(_dir, Prefix + "*.json").OrderBy(x => x, StringComparer.Ordinal))
        {
            JsonNode? n;
            try { n = JsonNode.Parse(File.ReadAllText(f)); } catch { continue; }
            var items = n switch { JsonArray a => a.OfType<JsonObject>(), JsonObject o => new[] { o }, _ => Enumerable.Empty<JsonObject>() };
            foreach (var o in items)
            {
                var id = o["Id"]?.GetValue<string>();
                if (id is not null && !_originals.ContainsKey(id)) _originals[id] = o;
            }
        }
    }

    public bool Has(string id) => _originals.ContainsKey(id);

    public JsonObject? Original(string id) =>
        _originals.TryGetValue(id, out var o) ? (JsonObject)o.DeepClone() : null;

    public string Save(IEnumerable<JsonObject> records)
    {
        Directory.CreateDirectory(_dir);
        var arr = new JsonArray(records.Select(r => (JsonNode)r.DeepClone()).ToArray());
        var f = System.IO.Path.Combine(_dir, $"{Prefix}{DateTime.Now:yyyyMMdd-HHmmss}.json");
        File.WriteAllText(f, arr.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(true));
        Reload();
        return f;
    }
}
