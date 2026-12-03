using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesTelemetria.Core;

/// <summary>Un cambio guardado dentro de una sesión (un registro de respaldo).</summary>
public sealed class CambioGuardado
{
    public required JsonObject Registro { get; init; }
    public string Id => Registro["Id"]?.GetValue<string>() ?? "?";
    public string Tipo => Registro["Tipo"]?.GetValue<string>() ?? "?";
    public string Herramienta => Sesiones.HerramientaDe(Registro);
    public string Descripcion => Sesiones.Describir(Registro);
    public bool Restaurado { get; set; }
    public bool Reversible => Tipo is not ("Manual" or "?" or "Eliminado" or "Defender");
}

/// <summary>Una sesión guardada = un archivo respaldos/respaldo-&lt;fecha&gt;.json (una aplicación de cambios).</summary>
public sealed class SesionGuardada
{
    public required string Archivo { get; init; }
    public required DateTime Fecha { get; init; }
    public required List<CambioGuardado> Cambios { get; init; }
    public DateTime? RestauradaEn { get; set; }
    public string Nombre => Path.GetFileNameWithoutExtension(Archivo);
    public int Pendientes => Cambios.Count(c => c.Reversible && !c.Restaurado);
    public string Herramientas => string.Join(", ", Cambios.Select(c => c.Herramienta).Distinct());
}

/// <summary>
/// Guardado y restauración unificados: cada aplicación de cambios de CUALQUIER herramienta deja
/// una sesión en respaldos/. Aquí se listan y se restauran (completas o por cambio), en orden
/// inverso. Lo restaurado se anota en respaldos/restaurado-&lt;sesión&gt;.json para no repetirlo.
/// Compatible con Revertir.ps1 (mismo formato).
/// </summary>
public static class Sesiones
{
    public static string Directorio => Path.Combine(Contexto.Raiz, "respaldos");
    private static string Marca(string nombreSesion) => Path.Combine(Directorio, $"restaurado-{nombreSesion}.json");

    public static List<SesionGuardada> Listar()
    {
        var res = new List<SesionGuardada>();
        if (!Directory.Exists(Directorio)) return res;
        foreach (var f in Directory.GetFiles(Directorio, "respaldo-*.json").OrderByDescending(x => x, StringComparer.Ordinal))
        {
            JsonNode? n;
            try { n = JsonNode.Parse(File.ReadAllText(f)); } catch { continue; }
            var items = n switch { JsonArray a => a.OfType<JsonObject>().ToList(), JsonObject o => new List<JsonObject> { o }, _ => new List<JsonObject>() };
            var nombre = Path.GetFileNameWithoutExtension(f);
            var fecha = DateTime.TryParseExact(nombre.Replace("respaldo-", ""), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : File.GetLastWriteTime(f);
            var s = new SesionGuardada { Archivo = f, Fecha = fecha, Cambios = items.Select(i => new CambioGuardado { Registro = i }).ToList() };
            var (ids, cuando) = LeerMarca(nombre);
            foreach (var c in s.Cambios) c.Restaurado = ids.Contains(c.Id);
            if (ids.Count > 0) s.RestauradaEn = cuando;
            res.Add(s);
        }
        return res;
    }

    private static (HashSet<string> Ids, DateTime? Fecha) LeerMarca(string nombre)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(Marca(nombre)) && JsonNode.Parse(File.ReadAllText(Marca(nombre))) is JsonObject o)
            {
                foreach (var x in o["Ids"]?.AsArray() ?? new JsonArray()) if (x?.GetValue<string>() is { } s) ids.Add(s);
                return (ids, DateTime.TryParse(o["Fecha"]?.GetValue<string>(), out var f) ? f : null);
            }
        }
        catch { }
        return (ids, null);
    }

    /// <summary>
    /// Restaura los cambios pendientes de una sesión (o solo <paramref name="ids"/>), del último al primero.
    /// Devuelve los restaurados y los errores (id → mensaje).
    /// </summary>
    public static (List<string> Restaurados, Dictionary<string, string> Errores) Restaurar(SesionGuardada s, IEnumerable<string>? ids = null)
    {
        var filtro = ids is null ? null : new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var ok = new List<string>(); var errores = new Dictionary<string, string>();
        var motor = new Motor();
        foreach (var c in Enumerable.Reverse(s.Cambios).Where(c => c.Reversible && !c.Restaurado && (filtro is null || filtro.Contains(c.Id))))
        {
            try { motor.Revertir(c.Registro); c.Restaurado = true; ok.Add(c.Id); }
            catch (Exception ex) { errores[c.Id] = ex.Message; }
        }
        if (ok.Count > 0)
        {
            var (previos, _) = LeerMarca(s.Nombre);
            previos.UnionWith(ok);
            var o = new JsonObject { ["Sesion"] = s.Nombre, ["Fecha"] = DateTime.Now.ToString("o"), ["Ids"] = new JsonArray(previos.Select(x => (JsonNode)x).ToArray()) };
            File.WriteAllText(Marca(s.Nombre), o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(true));
            s.RestauradaEn = DateTime.Now;
            Contexto.Respaldos.Recargar();
        }
        return (ok, errores);
    }

    /// <summary>Cambios de esta sesión que una sesión POSTERIOR (no restaurada) volvió a tocar.</summary>
    public static List<string> Conflictos(SesionGuardada s, IReadOnlyList<SesionGuardada> todas) =>
        s.Cambios.Where(c => !c.Restaurado && todas.Any(o => o.Fecha > s.Fecha && o.Cambios.Any(x => !x.Restaurado && x.Id.Equals(c.Id, StringComparison.OrdinalIgnoreCase))))
                 .Select(c => c.Id).ToList();

    // ------------------------------------------------------------------ descripción legible
    public static string HerramientaDe(JsonObject b)
    {
        var id = b["Id"]?.GetValue<string>() ?? "";
        if (b["Herramienta"]?.GetValue<string>() is { Length: > 0 } h) return h;
        if (id.StartsWith("HARD-", StringComparison.OrdinalIgnoreCase)) return "Endurecimiento";
        if (id.StartsWith("PERS-", StringComparison.OrdinalIgnoreCase)) return "Persistencia";
        if (id.StartsWith("PRIV-", StringComparison.OrdinalIgnoreCase)) return "Privacidad en uso";
        if (b["Regla"]?.GetValue<string>()?.StartsWith("DesTelemetria-Block-", StringComparison.OrdinalIgnoreCase) == true) return "Red";
        return "Telemetría";
    }

    public static string Describir(JsonObject b)
    {
        string S(string k) => b[k] is JsonValue v && v.TryGetValue<string>(out var x) ? x : "";
        return S("Tipo") switch
        {
            "Reg" => $"Registro {S("Path")}\\{S("Name")}",
            "Servicio" => $"Servicio {S("Servicio")} deshabilitado",
            "Tarea" => $"Tareas programadas deshabilitadas ({(b["Tareas"] as JsonArray)?.Count ?? 1})",
            "Env" => $"Variable de entorno {S("Variable")}",
            "Cuarentena" => $"En cuarentena: {S("Original")}",
            "Eliminado" => $"Eliminado definitivamente (no restaurable): {S("Original")}",
            "Defender" => $"Defender: {S("Motivo")} · {S("Original")}",
            "PathEnv" => $"PATH de {AccesosRutas.Nombre(S("Ambito"))}: quitadas {b["Quitadas"]?.AsArray().Count ?? 0} entradas",
            "Firewall" or "FirewallPrograma" => $"Regla de firewall {S("Regla")}",
            "Inicio" => $"Quitado del inicio: {S("Name")}",
            "EventLog" => $"Registro de eventos {S("Log")} desactivado",
            "Texto" => $"Ajuste en {Path.GetFileName(S("Archivo"))}",
            "Archivo" => $"{(b["EsDirectorio"]?.GetValue<bool>() == true ? "Carpeta" : "Archivo")} a la papelera: {S("Original")}",
            "Enlace" => $"Enlace roto eliminado: {S("Original")}",
            _ => S("Id")
        };
    }
}
