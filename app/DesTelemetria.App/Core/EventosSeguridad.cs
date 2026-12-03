using System.Diagnostics.Eventing.Reader;
using System.Security.Principal;

namespace DesTelemetria.Core;

public enum SevEvento { Info, Medio, Alto, Critico }

public sealed class EventoSeg
{
    public DateTime Fecha { get; init; }
    public SevEvento Sev { get; init; }
    public string Titulo { get; init; } = "";
    public string Detalle { get; init; } = "";
    public string Origen { get; init; } = "";
    public int Id { get; init; }
}

public sealed record ResultadoEventos(List<EventoSeg> Eventos, List<string> Inaccesibles, List<string> Desactivados);

/// <summary>Lee de los registros de Windows los eventos con relevancia de seguridad y los traduce.</summary>
public static class EventosSeguridad
{
    private sealed record Def(string Log, int Id, SevEvento Sev, string Titulo, Func<EventRecord, string?> Detalle);

    private static string P(EventRecord e, int i) => i < e.Properties.Count ? e.Properties[i].Value?.ToString() ?? "" : "";

    private static string Sid(string s)
    {
        try { return new SecurityIdentifier(s).Translate(typeof(NTAccount)).Value; } catch { return s; }
    }

    private static string Desc(EventRecord e)
    {
        string d;
        try { d = e.FormatDescription() ?? ""; } catch { return ""; }
        var lineas = d.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        // Defender: extraer amenaza, gravedad, ruta y acción (mensajes en inglés o español)
        string? Campo(params string[] claves) => lineas
            .Where(l => claves.Any(k => l.StartsWith(k + ":", StringComparison.OrdinalIgnoreCase)))
            .Select(l => l[(l.IndexOf(':') + 1)..].Trim()).FirstOrDefault(v => v.Length > 0);
        var nombre = Campo("Name", "Nombre");
        var sev = Campo("Severity", "Gravedad");
        var ruta = Campo("Path", "Ruta de acceso", "Ruta");
        var accion = Campo("Action", "Acción");
        if (nombre is not null)
            return $"Amenaza: {nombre}{(sev is null ? "" : $" (gravedad {sev})")}{(ruta is null ? "" : $" · {ruta}")}{(accion is null ? "" : $" · acción: {accion}")}";
        return lineas.FirstOrDefault() ?? "";
    }

    private static readonly Def[] Definiciones =
    {
        new("Security", 1102, SevEvento.Critico, "Se borró el registro de seguridad", e => $"Borrado por {P(e, 2)}\\{P(e, 1)}. Borrar los registros es típico para ocultar una intrusión."),
        new("System", 104, SevEvento.Critico, "Se borró un registro de eventos", e => $"Registro «{P(e, 2)}» borrado por {P(e, 1)}\\{P(e, 0)}."),
        new("Security", 4720, SevEvento.Alto, "Cuenta de usuario creada", e => $"Cuenta «{P(e, 0)}» creada por {P(e, 4)}."),
        new("Security", 4732, SevEvento.Alto, "Usuario añadido a un grupo local", e => $"{(P(e, 0) is "-" or "" ? Sid(P(e, 1)) : P(e, 0))} añadido a «{P(e, 2)}» por {P(e, 6)}."),
        new("Security", 4625, SevEvento.Medio, "Inicio de sesión fallido", e =>
            $"Usuario «{P(e, 6)}\\{P(e, 5)}» · tipo {TipoInicio(P(e, 10))} · desde {(P(e, 19) is "-" or "" ? "local" : P(e, 19))} · proceso {Path.GetFileName(P(e, 18))}"),
        new("System", 7045, SevEvento.Medio, "Servicio instalado", e => $"«{P(e, 0)}» · {P(e, 1)} · inicio {P(e, 3)} · cuenta {P(e, 4)}"),
        new("Microsoft-Windows-TaskScheduler/Operational", 106, SevEvento.Medio, "Tarea programada registrada", e => $"«{P(e, 0)}» registrada por {P(e, 1)}"),
        new("Microsoft-Windows-Windows Defender/Operational", 1116, SevEvento.Alto, "Defender detectó una amenaza", Desc),
        new("Microsoft-Windows-Windows Defender/Operational", 1117, SevEvento.Medio, "Defender actuó contra una amenaza", Desc),
        new("Microsoft-Windows-Windows Defender/Operational", 5001, SevEvento.Alto, "Protección en tiempo real desactivada", e => "La protección en tiempo real de Defender se desactivó."),
        new("Microsoft-Windows-Windows Defender/Operational", 5007, SevEvento.Alto, "Exclusión añadida a Defender", e =>
        {
            var d = "";
            try { d = e.FormatDescription() ?? ""; } catch { }
            if (!d.Contains("Exclusions", StringComparison.OrdinalIgnoreCase)) return null; // solo cambios de exclusiones
            var nuevo = d.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("New value", StringComparison.OrdinalIgnoreCase) || l.Contains("Nuevo valor"))?.Trim();
            return (nuevo ?? "Cambio en exclusiones") + ". El malware suele excluirse a sí mismo del análisis.";
        }),
        new("Microsoft-Windows-TerminalServices-LocalSessionManager/Operational", 21, SevEvento.Medio, "Inicio de sesión remoto (Escritorio remoto)", e =>
            P(e, 2) is "LOCAL" or "" ? null : $"Usuario {P(e, 0)} desde {P(e, 2)}"),
    };

    public const string LogTareas = "Microsoft-Windows-TaskScheduler/Operational";

    /// <summary>true/false = registro de tareas activado/desactivado; null = no se pudo consultar.</summary>
    public static bool? RegistroTareasActivo()
    {
        try { using var c = new EventLogConfiguration(LogTareas); return c.IsEnabled; }
        catch { return null; }
    }

    /// <summary>Activa el registro operativo del Programador de tareas (requiere administrador).</summary>
    public static void ActivarRegistroTareas()
    {
        using var c = new EventLogConfiguration(LogTareas);
        if (c.IsEnabled) return;
        c.IsEnabled = true;
        c.SaveChanges();
    }

    private static string TipoInicio(string t) => t switch
    {
        "2" => "interactivo", "3" => "red", "4" => "lote", "5" => "servicio", "7" => "desbloqueo", "8" => "red (texto claro)",
        "10" => "remoto (RDP)", "11" => "credenciales en caché", _ => t
    };

    public static ResultadoEventos Leer(int dias, int maxPorTipo = 300)
    {
        var res = new List<EventoSeg>();
        var inaccesibles = new List<string>();
        var desactivados = new List<string>();
        var ms = (long)TimeSpan.FromDays(dias).TotalMilliseconds;

        foreach (var g in Definiciones.GroupBy(d => d.Log))
        {
            try
            {
                using var cfg = new EventLogConfiguration(g.Key);
                if (!cfg.IsEnabled) { desactivados.Add(g.Key); continue; }
            }
            catch (EventLogNotFoundException) { continue; }
            catch (UnauthorizedAccessException) { inaccesibles.Add(g.Key); continue; }
            catch { }

            foreach (var d in g)
            {
                var q = new EventLogQuery(d.Log, PathType.LogName,
                    $"*[System[(EventID={d.Id}) and TimeCreated[timediff(@SystemTime) <= {ms}]]]") { ReverseDirection = true };
                try
                {
                    using var r = new EventLogReader(q);
                    var n = 0;
                    for (var e = r.ReadEvent(); e is not null && n < maxPorTipo; e = r.ReadEvent())
                        using (e)
                        {
                            string? det;
                            try { det = d.Detalle(e); } catch { det = ""; }
                            if (det is null) continue;
                            res.Add(new EventoSeg { Fecha = e.TimeCreated ?? DateTime.MinValue, Sev = d.Sev, Titulo = d.Titulo, Detalle = det, Origen = d.Log, Id = d.Id });
                            n++;
                        }
                }
                catch (UnauthorizedAccessException) { if (!inaccesibles.Contains(d.Log)) inaccesibles.Add(d.Log); break; }
                catch (EventLogException) { }
            }
        }
        return new(res.OrderByDescending(e => e.Fecha).ToList(), inaccesibles, desactivados);
    }
}
