using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesTelemetria.Core;

/// <summary>Una app (ejecutable) con su actividad de red.</summary>
public sealed class AppRed
{
    public string Clave = "";          // ruta en minúsculas (o nombre si no hay ruta)
    public string Nombre = "";
    public string? Ruta, Empresa;
    public readonly HashSet<int> Pids = new();
    public readonly List<Conexion> Conexiones = new();
    public int Remotas => Conexiones.Count(Red.EsRemota);
    public int Escuchando => Conexiones.Count(c => c.Estado == "LISTEN" || (c.Protocolo.StartsWith("UDP") && c.Remoto.Length == 0));
    public bool Bloqueada;
}

public sealed record InstantaneaRed(List<AppRed> Apps, HashSet<string> Reglas);

public static class Red
{
    private static readonly string[] NoBloqueables =
        { "svchost.exe", "lsass.exe", "services.exe", "wininit.exe", "csrss.exe", "smss.exe", "System", "spoolsv.exe", "dwm.exe" };

    public static bool EsRemota(Conexion c) =>
        c.IpRemota is { } ip && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)
        && c.Estado is "ESTABLISHED" or "SYN_SENT" or "CLOSE_WAIT" or "FIN_WAIT1" or "FIN_WAIT2" or "TIME_WAIT" or "LAST_ACK";

    /// <summary>Motivo por el que no se permite bloquear (componentes de los que depende todo Windows), o null.</summary>
    public static string? MotivoNoBloquear(AppRed a)
    {
        if (a.Ruta is null) return "No se conoce la ruta del ejecutable (abre la app como administrador).";
        if (NoBloqueables.Contains(Path.GetFileName(a.Ruta), StringComparer.OrdinalIgnoreCase))
            return $"{Path.GetFileName(a.Ruta)} es un componente central de Windows: bloquearlo cortaría la red de todo el sistema (DNS, actualizaciones, servicios).";
        return null;
    }

    /// <summary>Agrupa las conexiones por ejecutable. <paramref name="info"/> resuelve ruta/empresa de cada proceso.</summary>
    public static InstantaneaRed Tomar(Func<Muestra, InfoProceso> info)
    {
        var muestras = Procesos.Muestrear().GroupBy(m => m.Pid).ToDictionary(g => g.Key, g => g.First());
        var conexiones = Procesos.Conexiones();
        var reglas = ReglasBloqueo();
        var apps = new Dictionary<string, AppRed>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in conexiones)
        {
            if (c.Pid <= 4 && c.Pid != 4) continue;
            if (!muestras.TryGetValue(c.Pid, out var m)) continue;
            var i = info(m);
            var clave = (i.Ruta ?? m.Nombre).ToLowerInvariant();
            if (!apps.TryGetValue(clave, out var a))
                apps[clave] = a = new AppRed { Clave = clave, Nombre = m.Nombre, Ruta = i.Ruta, Empresa = i.Empresa };
            a.Pids.Add(c.Pid);
            a.Conexiones.Add(c);
        }

        // Apps bloqueadas por nosotros (no tienen conexiones, pero deben poder desbloquearse)
        foreach (var (nombre, ruta) in reglas)
        {
            if (string.IsNullOrEmpty(ruta)) continue;
            var clave = ruta.ToLowerInvariant();
            if (!apps.ContainsKey(clave))
                apps[clave] = new AppRed { Clave = clave, Nombre = Path.GetFileName(ruta), Ruta = ruta };
        }
        var nombresReglas = reglas.Select(r => r.Nombre).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var a in apps.Values.Where(a => a.Ruta is not null))
            a.Bloqueada = nombresReglas.Contains(Escaner.ControlBloqueoRed(a.Ruta!).Regla!);
        return new(apps.Values.ToList(), nombresReglas);
    }

    /// <summary>Reglas de firewall activas creadas por des-telemetria (nombre, programa).</summary>
    public static List<(string Nombre, string? Ruta)> ReglasBloqueo()
    {
        var res = new List<(string, string?)>();
        try
        {
            dynamic pol = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!)!;
            foreach (dynamic r in pol.Rules)
            {
                string n = r.Name;
                if (n.StartsWith("DesTelemetria-Block-", StringComparison.OrdinalIgnoreCase) && (bool)r.Enabled)
                    res.Add((n, (string?)r.ApplicationName));
            }
        }
        catch { }
        return res;
    }

    // ------------------------------------------------------------------ bloqueo / desbloqueo (con respaldo)
    public static string Bloquear(AppRed a, Respaldos respaldos)
    {
        var c = Escaner.ControlBloqueoRed(a.Ruta!, a.Empresa);
        var b = new Motor().Aplicar(c);
        return respaldos.Guardar(new[] { b });
    }

    public static void Desbloquear(AppRed a, Respaldos respaldos)
    {
        var c = Escaner.ControlBloqueoRed(a.Ruta!);
        var original = respaldos.Original(c.Id)
                       ?? new JsonObject { ["Id"] = c.Id, ["Tipo"] = "FirewallPrograma", ["Regla"] = c.Regla, ["Creada"] = true };
        // Si el respaldo original dice que la regla ya existía, se elimina igualmente: el usuario pidió desbloquear.
        original["Creada"] = true;
        new Motor().Revertir(original);
    }

    // ------------------------------------------------------------------ apps conocidas (para marcar las nuevas)
    private static string RutaConocidas(string carpeta) => Path.Combine(carpeta, "red-conocidas.json");

    public static HashSet<string>? LeerConocidas(string carpeta)
    {
        var f = RutaConocidas(carpeta);
        if (!File.Exists(f)) return null;
        try { return JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(f)) is { } s ? new HashSet<string>(s, StringComparer.OrdinalIgnoreCase) : null; }
        catch { return null; }
    }

    public static void GuardarConocidas(string carpeta, IEnumerable<string> claves)
    {
        Directory.CreateDirectory(carpeta);
        // Se guardan compactadas (sin el nombre de usuario en la ruta)
        File.WriteAllText(RutaConocidas(carpeta), JsonSerializer.Serialize(claves.Select(Escaner.Compactar).Distinct().OrderBy(x => x)));
    }

    public static string Expandir(string clave) => Environment.ExpandEnvironmentVariables(clave);

    // ------------------------------------------------------------------ resumen para la tarjeta
    public static (int Apps, int Remotas, int Bloqueadas) Contar()
    {
        var snap = Tomar(m => Procesos.Info(m.Pid, m.Nombre));
        return (snap.Apps.Count(a => a.Conexiones.Count > 0), snap.Apps.Sum(a => a.Remotas), snap.Apps.Count(a => a.Bloqueada));
    }
}
