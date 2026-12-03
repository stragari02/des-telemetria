using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

/// <summary>Cómo se reconoce un software. Basta con que se cumpla UNA de las condiciones.</summary>
public sealed class Deteccion
{
    /// <summary>Expresión regular sobre el nombre o el editor de los programas instalados.</summary>
    public string? Programas { get; set; }
    /// <summary>Expresión regular sobre el nombre de los servicios de Windows.</summary>
    public string? Servicios { get; set; }
    /// <summary>Claves del registro (HKLM:\…) o carpetas/archivos; admiten %VARIABLES%.</summary>
    public List<string>? Rutas { get; set; }
    /// <summary>Ejecutables que deben estar en el PATH (sin extensión: «node», «dotnet»…).</summary>
    public List<string>? Comandos { get; set; }
}

/// <summary>
/// Regla del catálogo dinámico: si el software se detecta en ESTE equipo, se añaden sus controles.
/// El repositorio solo contiene reglas para muchos fabricantes y apps; lo que se muestra depende de
/// lo que hay instalado en cada equipo, así que el catálogo no describe ningún equipo concreto.
/// </summary>
public sealed class Regla
{
    public string Id { get; set; } = "";
    public string Nombre { get; set; } = "";
    public Deteccion Detectar { get; set; } = new();
    public List<Control> Controles { get; set; } = new();
}

/// <summary>Evalúa las reglas contra el equipo (programas, servicios, rutas, comandos) y devuelve sus controles.</summary>
public static class Reglas
{
    /// <summary>Datos del equipo que usan las reglas. Se leen una sola vez por carga.</summary>
    public sealed class Equipo
    {
        public required List<string> Programas { get; init; }      // «nombre | editor»
        public required List<string> Servicios { get; init; }
        public Func<string, bool> ExisteRuta { get; init; } = ExisteRutaReal;
        public Func<string, bool> ExisteComando { get; init; } = ExisteComandoReal;
    }

    public static List<Control> Expandir(IEnumerable<Regla>? reglas, Equipo? equipo = null)
    {
        var lista = reglas?.ToList() ?? new();
        if (lista.Count == 0) return new();
        equipo ??= LeerEquipo();
        var res = new List<Control>();
        foreach (var r in lista)
        {
            if (!Detectada(r.Detectar, equipo)) continue;
            foreach (var c in r.Controles)
            {
                c.Origen ??= "Regla: " + r.Nombre;
                res.Add(c);
            }
        }
        return res;
    }

    public static bool Detectada(Deteccion d, Equipo e)
    {
        bool Coincide(string? patron, List<string> datos) =>
            !string.IsNullOrWhiteSpace(patron) && datos.Any(x => Regex.IsMatch(x, patron, RegexOptions.IgnoreCase));
        return Coincide(d.Programas, e.Programas)
            || Coincide(d.Servicios, e.Servicios)
            || (d.Rutas?.Any(r => e.ExisteRuta(Environment.ExpandEnvironmentVariables(r))) ?? false)
            || (d.Comandos?.Any(e.ExisteComando) ?? false);
    }

    // ------------------------------------------------------------------ lectura del equipo
    public static Equipo LeerEquipo() => new() { Programas = ProgramasInstalados(), Servicios = NombresServicios() };

    private static List<string> ProgramasInstalados()
    {
        var res = new List<string>();
        var fuentes = new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, vista, ruta) in fuentes)
        {
            try
            {
                using var raiz = RegistryKey.OpenBaseKey(hive, vista);
                using var k = raiz.OpenSubKey(ruta);
                if (k is null) continue;
                foreach (var sub in k.GetSubKeyNames())
                {
                    using var a = k.OpenSubKey(sub);
                    if (a?.GetValue("DisplayName") is string n && n.Trim().Length > 0)
                        res.Add($"{n.Trim()} | {a.GetValue("Publisher") as string}");
                }
            }
            catch { }
        }
        return res;
    }

    private static List<string> NombresServicios()
    {
        try
        {
            var s = ServiceController.GetServices();
            try { return s.SelectMany(x => new[] { x.ServiceName, x.DisplayName }).ToList(); }
            finally { foreach (var x in s) x.Dispose(); }
        }
        catch { return new(); }
    }

    private static bool ExisteRutaReal(string ruta)
    {
        if (!ruta.StartsWith("HK", StringComparison.OrdinalIgnoreCase)) return File.Exists(ruta) || Directory.Exists(ruta);
        var i = ruta.IndexOf(":\\", StringComparison.Ordinal);
        if (i < 0) return false;
        var hive = ruta[..i].ToUpperInvariant() switch { "HKLM" => RegistryHive.LocalMachine, "HKCU" => RegistryHive.CurrentUser, _ => (RegistryHive?)null };
        if (hive is null) return false;
        try
        {
            using var raiz = RegistryKey.OpenBaseKey(hive.Value, RegistryView.Registry64);
            using var k = raiz.OpenSubKey(ruta[(i + 2)..]);
            return k is not null;
        }
        catch { return false; }
    }

    private static readonly string[] Extensiones = { ".exe", ".cmd", ".bat", ".ps1" };

    private static bool ExisteComandoReal(string comando) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Any(dir =>
            {
                try { return Extensiones.Any(ext => File.Exists(Path.Combine(Environment.ExpandEnvironmentVariables(dir), comando + ext))); }
                catch { return false; }
            });
}
