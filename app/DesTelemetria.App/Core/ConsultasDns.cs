using System.Diagnostics.Eventing.Reader;
using System.Net;

namespace DesTelemetria.Core;

public sealed class DominioConsultado
{
    public string Nombre { get; init; } = "";
    public int Veces { get; set; }
    public DateTime Ultima { get; set; }
    public HashSet<string> Ips { get; } = new();
    public bool Telemetria { get; init; }
}

public sealed class AppDns
{
    public string Nombre { get; init; } = "";
    public HashSet<int> Pids { get; } = new();
    public Dictionary<string, DominioConsultado> Dominios { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Consultas => Dominios.Values.Sum(d => d.Veces);
    public int Telemetria => Dominios.Values.Count(d => d.Telemetria);
}

/// <summary>
/// Lee el registro operativo del cliente DNS de Windows (evento 3008, consulta completada) y agrupa por proceso
/// qué dominios intentó resolver cada app. No captura tráfico ni necesita drivers.
/// </summary>
public static class ConsultasDns
{
    public const string Log = "Microsoft-Windows-DNS-Client/Operational";

    public static bool? Activo()
    {
        try { using var c = new EventLogConfiguration(Log); return c.IsEnabled; } catch { return null; }
    }

    /// <summary>Activa el registro con 32 MB circulares (requiere administrador).</summary>
    public static void Activar()
    {
        using var c = new EventLogConfiguration(Log);
        c.MaximumSizeInBytes = Math.Max(c.MaximumSizeInBytes, 32L * 1024 * 1024);
        c.LogMode = EventLogMode.Circular;
        c.IsEnabled = true;
        c.SaveChanges();
    }

    public static void Desactivar()
    {
        using var c = new EventLogConfiguration(Log);
        c.IsEnabled = false;
        c.SaveChanges();
    }

    public static bool EsTelemetria(string dominio, IEnumerable<string> patrones) =>
        patrones.Any(p => dominio.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <param name="nombres">Caché PID → nombre de proceso (se amplía con los procesos vivos).</param>
    public static List<AppDns> Leer(TimeSpan periodo, IReadOnlyList<string> patrones, Dictionary<int, string> nombres, int max = 50000)
    {
        foreach (var m in Procesos.Muestrear()) nombres[m.Pid] = m.Nombre;
        var apps = new Dictionary<string, AppDns>(StringComparer.OrdinalIgnoreCase);
        var ms = (long)periodo.TotalMilliseconds;
        var q = new EventLogQuery(Log, PathType.LogName, $"*[System[(EventID=3008) and TimeCreated[timediff(@SystemTime) <= {ms}]]]") { ReverseDirection = true };
        using var r = new EventLogReader(q);
        var n = 0;
        for (var e = r.ReadEvent(); e is not null && n < max; e = r.ReadEvent(), n++)
            using (e)
            {
                var nombre = e.Properties.Count > 0 ? e.Properties[0].Value?.ToString()?.TrimEnd('.') ?? "" : "";
                if (nombre.Length == 0 || nombre.EndsWith(".in-addr.arpa", StringComparison.OrdinalIgnoreCase) || nombre.EndsWith(".ip6.arpa", StringComparison.OrdinalIgnoreCase)
                    || nombre.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || !nombre.Contains('.')) continue;
                var pid = e.ProcessId ?? 0;
                var proc = nombres.TryGetValue(pid, out var p) ? p : $"PID {pid} (ya terminó)";
                if (!apps.TryGetValue(proc, out var app)) apps[proc] = app = new AppDns { Nombre = proc };
                app.Pids.Add(pid);
                if (!app.Dominios.TryGetValue(nombre, out var d))
                    app.Dominios[nombre] = d = new DominioConsultado { Nombre = nombre, Telemetria = EsTelemetria(nombre, patrones), Ultima = e.TimeCreated ?? DateTime.MinValue };
                d.Veces++;
                if (e.TimeCreated > d.Ultima) d.Ultima = e.TimeCreated.Value;
                var res = e.Properties.Count > 4 ? e.Properties[4].Value?.ToString() ?? "" : "";
                foreach (var parte in res.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var ip = parte.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase) ? parte[7..] : parte;
                    if (IPAddress.TryParse(ip, out _) && d.Ips.Count < 8) d.Ips.Add(ip);
                }
            }
        return apps.Values.OrderByDescending(a => a.Telemetria).ThenByDescending(a => a.Consultas).ToList();
    }
}
