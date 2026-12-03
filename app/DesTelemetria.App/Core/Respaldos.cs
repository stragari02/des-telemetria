using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesTelemetria.Core;

/// <summary>
/// Respaldos en respaldos/respaldo-&lt;fecha&gt;.json (mismo formato que Aplicar.ps1).
/// Para revertir un control se usa su respaldo MÁS ANTIGUO: el estado original antes de cualquier cambio.
/// </summary>
public sealed class Respaldos
{
    private readonly string _dir;
    private readonly Dictionary<string, JsonObject> _originales = new(StringComparer.OrdinalIgnoreCase);

    public Respaldos(string dir) { _dir = dir; Recargar(); }

    public void Recargar()
    {
        _originales.Clear();
        if (!Directory.Exists(_dir)) return;
        foreach (var f in Directory.GetFiles(_dir, "respaldo-*.json").OrderBy(x => x, StringComparer.Ordinal))
        {
            JsonNode? n;
            try { n = JsonNode.Parse(File.ReadAllText(f)); } catch { continue; }
            var items = n switch { JsonArray a => a.OfType<JsonObject>(), JsonObject o => new[] { o }, _ => Enumerable.Empty<JsonObject>() };
            foreach (var o in items)
            {
                var id = o["Id"]?.GetValue<string>();
                if (id is not null && !_originales.ContainsKey(id)) _originales[id] = o;
            }
        }
    }

    public bool Tiene(string id) => _originales.ContainsKey(id);

    public JsonObject? Original(string id) =>
        _originales.TryGetValue(id, out var o) ? (JsonObject)o.DeepClone() : null;

    public string Guardar(IEnumerable<JsonObject> registros)
    {
        Directory.CreateDirectory(_dir);
        var arr = new JsonArray(registros.Select(r => (JsonNode)r.DeepClone()).ToArray());
        var f = System.IO.Path.Combine(_dir, $"respaldo-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        File.WriteAllText(f, arr.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(true));
        Recargar();
        return f;
    }
}
