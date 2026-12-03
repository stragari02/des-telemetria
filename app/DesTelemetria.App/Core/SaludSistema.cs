using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Management;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public enum Gravedad { Ok, Info, Bajo, Medio, Alto, Critico }

public sealed record Volumen(string Letra, string Etiqueta, long Libre, long Total, string Salud)
{
    public double PorcentajeLibre => Total == 0 ? 0 : 100.0 * Libre / Total;
    public Gravedad Gravedad => Salud != "Sano" ? Gravedad.Critico : PorcentajeLibre < 5 ? Gravedad.Critico : PorcentajeLibre < 10 ? Gravedad.Alto : PorcentajeLibre < 20 ? Gravedad.Medio : Gravedad.Ok;
}

public sealed record DiscoFisico(string Id, string Nombre, string Tipo, string Bus, string Salud, string Estado, long Tamano)
{
    public int? Desgaste { get; set; }
    public int? Temperatura { get; set; }
    public long? ErroresLectura { get; set; }
    public long? Horas { get; set; }
    public Gravedad Gravedad => Salud != "Sano" ? Gravedad.Critico : Desgaste >= 90 ? Gravedad.Critico : ErroresLectura > 0 || Estado != "Correcto" ? Gravedad.Alto
                              : Desgaste >= 70 ? Gravedad.Medio : Gravedad.Ok;
}

public sealed record ActualizacionApp(string Nombre, string Id, string Actual, string Disponible);
public sealed record ActualizacionWindows(string Titulo, Gravedad Gravedad);
public sealed record EventoAgrupado(string Proveedor, int Id, string Titulo, Gravedad Gravedad, int Veces, DateTime Ultimo, string Mensaje);
public sealed record AppQueFalla(string Nombre, int Veces, DateTime Ultimo);

/// <summary>Salud del equipo (portado del kit): discos y SMART, reinicio pendiente, actualizaciones y errores del sistema.</summary>
public static class SaludSistema
{
    private static readonly ManagementScope Storage = new(@"\\.\root\Microsoft\Windows\Storage");

    private static string SaludTexto(object? v) => Convert.ToInt32(v ?? 5) switch { 0 => "Sano", 1 => "Advertencia", 2 => "En mal estado", _ => "Desconocido" };

    // ------------------------------------------------------------------ discos
    public static List<Volumen> Volumenes()
    {
        var r = new List<Volumen>();
        try
        {
            using var s = new ManagementObjectSearcher(Storage, new ObjectQuery("SELECT DriveLetter, FileSystemLabel, Size, SizeRemaining, HealthStatus, DriveType FROM MSFT_Volume"));
            foreach (var o in s.Get())
                using (o)
                {
                    if (o["DriveLetter"] is not { } l || Convert.ToChar(l) == '\0' || Convert.ToInt32(o["DriveType"]) != 3) continue;   // 3 = fijo
                    var total = Convert.ToInt64(o["Size"]);
                    if (total == 0) continue;
                    r.Add(new($"{Convert.ToChar(l)}:", o["FileSystemLabel"] as string ?? "", Convert.ToInt64(o["SizeRemaining"]), total, SaludTexto(o["HealthStatus"])));
                }
        }
        catch
        {
            foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
                r.Add(new(d.Name.TrimEnd('\\'), d.VolumeLabel, d.AvailableFreeSpace, d.TotalSize, "Desconocido"));
        }
        return r.OrderBy(v => v.Letra).ToList();
    }

    public static List<DiscoFisico> Discos(bool conSmart)
    {
        var r = new List<DiscoFisico>();
        try
        {
            using var s = new ManagementObjectSearcher(Storage, new ObjectQuery("SELECT DeviceId, FriendlyName, MediaType, BusType, HealthStatus, OperationalStatus, Size FROM MSFT_PhysicalDisk"));
            foreach (var o in s.Get())
                using (o)
                {
                    var tipo = Convert.ToInt32(o["MediaType"] ?? 0) switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "?" };
                    var bus = Convert.ToInt32(o["BusType"] ?? 0) switch { 3 => "ATA", 6 => "Fibre Channel", 7 => "USB", 8 => "RAID", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 17 => "NVMe", 15 => "Virtual", _ => "?" };
                    var estados = o["OperationalStatus"] is ushort[] os ? os : Array.Empty<ushort>();
                    var estado = estados.All(e => e == 2) ? "Correcto" : string.Join(", ", estados.Select(e => e switch { 3 => "Degradado", 5 => "Error predictivo", 6 => "Error", 10 => "Detenido", 11 => "En servicio", 13 => "Sin conexión", _ => e.ToString() }));
                    r.Add(new(Convert.ToString(o["DeviceId"]) ?? "", o["FriendlyName"] as string ?? "Disco", tipo, bus, SaludTexto(o["HealthStatus"]), estado, Convert.ToInt64(o["Size"] ?? 0L)));
                }
        }
        catch { }
        if (conSmart && r.Count > 0) LeerSmart(r);
        return r;
    }

    /// <summary>Contadores de fiabilidad (desgaste, temperatura, errores). Requiere administrador.</summary>
    private static void LeerSmart(List<DiscoFisico> discos)
    {
        const string ps = "Get-PhysicalDisk | ForEach-Object { $r = $_ | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue; " +
                          "[pscustomobject]@{ Id = [string]$_.DeviceId; Wear = $r.Wear; Temp = $r.Temperature; Err = $r.ReadErrorsUncorrected; Hours = $r.PowerOnHours } } | ConvertTo-Json -Compress";
        var salida = Ejecutar("powershell.exe", $"-NoProfile -NonInteractive -Command \"{ps.Replace("\"", "\\\"")}\"", 40_000);
        if (salida is null) return;
        try
        {
            var nodo = JsonNode.Parse(salida.Trim());
            var lista = nodo is JsonArray a ? a.ToList() : new List<JsonNode?> { nodo };
            foreach (var n in lista.OfType<JsonObject>())
            {
                var d = discos.FirstOrDefault(x => x.Id == n["Id"]?.ToString());
                if (d is null) continue;
                int? I(string k) => n[k] is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;
                long? L(string k) => n[k] is JsonValue v && v.TryGetValue<long>(out var x) ? x : null;
                d.Desgaste = I("Wear"); d.Temperatura = I("Temp") is > 0 and var t ? t : null; d.ErroresLectura = L("Err"); d.Horas = L("Hours");
            }
        }
        catch { }
    }

    // ------------------------------------------------------------------ reinicio pendiente
    public static List<string> ReinicioPendiente()
    {
        var m = new List<string>();
        bool Existe(string k) { using var x = Registry.LocalMachine.OpenSubKey(k); return x is not null; }
        if (Existe(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")) m.Add("instalación de componentes de Windows");
        if (Existe(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")) m.Add("Windows Update");
        using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
            if (k?.GetValue("PendingFileRenameOperations") is string[] { Length: > 0 }) m.Add("archivos que se reemplazan al reiniciar");
        return m;
    }

    // ------------------------------------------------------------------ eventos
    private static readonly Dictionary<string, (Gravedad G, string Titulo)> Especiales = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft-Windows-Kernel-Power|41"] = (Gravedad.Critico, "Apagado inesperado (corte de luz, cuelgue o pantallazo)"),
        ["Microsoft-Windows-WER-SystemErrorReporting|1001"] = (Gravedad.Critico, "Pantallazo azul (BugCheck)"),
        ["BugCheck|1001"] = (Gravedad.Critico, "Pantallazo azul (BugCheck)"),
        ["disk|7"] = (Gravedad.Critico, "Sector defectuoso en un disco"),
        ["disk|11"] = (Gravedad.Alto, "Error del controlador de disco"),
        ["disk|51"] = (Gravedad.Alto, "Error de paginación en disco"),
        ["disk|153"] = (Gravedad.Alto, "Reintentos de lectura/escritura en disco"),
        ["Ntfs|55"] = (Gravedad.Critico, "Sistema de archivos dañado (NTFS)"),
        ["Microsoft-Windows-Ntfs|55"] = (Gravedad.Critico, "Sistema de archivos dañado (NTFS)"),
        ["Microsoft-Windows-WHEA-Logger|18"] = (Gravedad.Critico, "Error de hardware (WHEA)"),
        ["Microsoft-Windows-WHEA-Logger|19"] = (Gravedad.Medio, "Error de hardware corregido (WHEA)"),
    };

    public static (List<EventoAgrupado> Sistema, List<AppQueFalla> Apps) Eventos(int dias = 7)
    {
        var ms = (long)TimeSpan.FromDays(dias).TotalMilliseconds;
        var grupos = new Dictionary<string, (EventRecord Ultimo, int Veces, byte Nivel)>();
        var q = $"*[System[(Level=1 or Level=2 or EventID=41 or EventID=1001 or EventID=7 or EventID=55 or EventID=18) and TimeCreated[timediff(@SystemTime) <= {ms}]]]";
        try
        {
            using var lector = new EventLogReader(new EventLogQuery("System", PathType.LogName, q) { ReverseDirection = true });
            for (var ev = lector.ReadEvent(); ev is not null; ev = lector.ReadEvent())
            {
                var k = $"{ev.ProviderName}|{ev.Id}";
                if (grupos.TryGetValue(k, out var g)) { grupos[k] = (g.Ultimo, g.Veces + 1, g.Nivel); ev.Dispose(); }
                else grupos[k] = (ev, 1, ev.Level ?? 4);   // ReverseDirection: el primero es el más reciente
            }
        }
        catch { }
        var sistema = new List<EventoAgrupado>();
        foreach (var (k, g) in grupos)
        {
            var esp = Especiales.TryGetValue(k, out var e);
            if (!esp && g.Nivel > 2) { g.Ultimo.Dispose(); continue; }   // advertencias que no son especiales
            string msg = "";
            try { msg = (g.Ultimo.FormatDescription() ?? "").Split('\n')[0].Trim(); } catch { }
            sistema.Add(new(g.Ultimo.ProviderName, g.Ultimo.Id, esp ? e.Titulo : $"{g.Ultimo.ProviderName} (Id {g.Ultimo.Id})",
                            esp ? e.G : g.Nivel == 1 ? Gravedad.Alto : Gravedad.Bajo, g.Veces, g.Ultimo.TimeCreated ?? DateTime.MinValue, msg));
            g.Ultimo.Dispose();
        }

        var apps = new Dictionary<string, (int Veces, DateTime Ultimo)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var lector = new EventLogReader(new EventLogQuery("Application", PathType.LogName,
                $"*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[timediff(@SystemTime) <= {ms}]]]"));
            for (var ev = lector.ReadEvent(); ev is not null; ev = lector.ReadEvent())
                using (ev)
                {
                    var app = ev.Properties.Count > 0 ? ev.Properties[0].Value?.ToString() ?? "?" : "?";
                    var t = ev.TimeCreated ?? DateTime.MinValue;
                    apps[app] = apps.TryGetValue(app, out var a) ? (a.Veces + 1, t > a.Ultimo ? t : a.Ultimo) : (1, t);
                }
        }
        catch { }
        return (sistema.OrderByDescending(s => s.Gravedad).ThenByDescending(s => s.Veces).ToList(),
                apps.Select(a => new AppQueFalla(a.Key, a.Value.Veces, a.Value.Ultimo)).OrderByDescending(a => a.Veces).Take(20).ToList());
    }

    // ------------------------------------------------------------------ actualizaciones
    public static bool HayWinget() => Ejecutable("winget.exe") is not null;

    private static string? Ejecutable(string nombre) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(p => p.Length > 0)
            .Select(p => { try { return Path.Combine(Environment.ExpandEnvironmentVariables(p), nombre); } catch { return ""; } })
            .FirstOrDefault(File.Exists);

    /// <summary>Programas con actualización según winget (null = winget no disponible o no respondió).</summary>
    public static List<ActualizacionApp>? ActualizacionesWinget()
    {
        if (!HayWinget()) return null;
        var salida = Ejecutar("winget.exe", "upgrade --include-unknown --accept-source-agreements --disable-interactivity", 120_000);
        return salida is null ? null : ParsearWinget(salida);
    }

    /// <summary>Tabla de «winget upgrade» por posiciones de columna (en inglés o español).</summary>
    public static List<ActualizacionApp> ParsearWinget(string salida)
    {
        var r = new List<ActualizacionApp>();
        // Las animaciones de progreso usan \r: de cada línea vale lo que hay tras el último.
        var lineas = salida.Replace("\r\n", "\n").Split('\n').Select(l => l[(l.LastIndexOf('\r') + 1)..]).ToList();
        var sep = lineas.FindIndex(l => l.TrimStart().StartsWith("----------"));
        if (sep < 1) return r;
        var cab = lineas[sep - 1];
        int Col(params string[] n) => n.Select(x => cab.IndexOf(x, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
        int cId = Col("Id"), cVer = Col("Version", "Versión"), cDisp = Col("Available", "Disponible"), cOrigen = Col("Source", "Origen");
        if (cId < 0 || cVer < 0 || cDisp < 0) return r;
        string Corte(string l, int desde, int hasta) => desde >= l.Length ? "" : l[desde..Math.Min(l.Length, hasta < 0 ? l.Length : hasta)].Trim();
        foreach (var l in lineas.Skip(sep + 1))
        {
            if (l.Trim().Length == 0 || l.Length <= cDisp) continue;
            if (char.IsDigit(l.TrimStart().FirstOrDefault()) && l.Contains(' ') && !l.Contains("  ")) continue;   // «3 upgrades available.»
            var id = Corte(l, cId, cVer);
            if (id.Length == 0 || id.Contains(' ')) continue;
            r.Add(new(Corte(l, 0, cId), id, Corte(l, cVer, cDisp), Corte(l, cDisp, cOrigen)));
        }
        return r;
    }

    /// <summary>Actualizaciones de Windows pendientes (Windows Update Agent). null = no respondió a tiempo.</summary>
    public static List<ActualizacionWindows>? ActualizacionesWindows(int timeoutMs = 180_000)
    {
        var t = Task.Run(() =>
        {
            dynamic s = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session")!)!;
            dynamic res = s.CreateUpdateSearcher().Search("IsInstalled=0 and IsHidden=0");
            var l = new List<ActualizacionWindows>();
            foreach (dynamic u in res.Updates)
            {
                string titulo = u.Title;
                var g = System.Text.RegularExpressions.Regex.IsMatch(titulo, "Security Intelligence|inteligencia de seguridad|Definition|definiciones", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? Gravedad.Bajo
                      : System.Text.RegularExpressions.Regex.IsMatch(titulo, "Security|Seguridad|Cumulative|acumulativa", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? Gravedad.Alto : Gravedad.Medio;
                l.Add(new(titulo, g));
            }
            return l;
        });
        return t.Wait(timeoutMs) ? t.Result : null;
    }

    // ------------------------------------------------------------------ utilidades
    private static string? Ejecutar(string exe, string args, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            })!;
            var salida = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return null; }
            return salida.Result;
        }
        catch { return null; }
    }
}
