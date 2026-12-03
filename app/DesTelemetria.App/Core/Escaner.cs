using System.Diagnostics;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public sealed class Firmas
{
    public List<string> PalabrasFuertes { get; set; } = new();
    public List<string> PalabrasDebiles { get; set; } = new();
    public List<string> Ejecutables { get; set; } = new();
    public List<string> CarpetasExcluidas { get; set; } = new();
    public List<string> InicioExcluido { get; set; } = new();
    public List<string> DominiosTelemetria { get; set; } = new();
    public List<AppConocida> AppsConocidas { get; set; } = new();

    public static Firmas Cargar(string ruta) =>
        JsonSerializer.Deserialize<Firmas>(File.ReadAllText(ruta), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true, AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip
        }) ?? new Firmas();
}

public sealed class AppConocida
{
    public string Patron { get; set; } = "";
    public string Nota { get; set; } = "";
}

/// <summary>Instantánea de lo instalado, para detectar novedades entre escaneos.</summary>
public sealed class Inventario
{
    public DateTime Fecha { get; set; }
    public List<string> Apps { get; set; } = new();
    public List<string> Servicios { get; set; } = new();
    public List<string> Tareas { get; set; } = new();
    public List<string> Inicio { get; set; } = new();
    public List<string> Ejecutables { get; set; } = new();
}

public sealed record ResultadoEscaneo(List<Control> Controles, Inventario Inventario, int Nuevos, bool PrimerEscaneo);

/// <summary>
/// Escáner heurístico local (sin Internet): busca servicios, tareas, programas de inicio y ejecutables
/// de telemetría o informes de fallos que NO estén ya en el catálogo, y apps instaladas desde el último escaneo.
/// </summary>
public sealed class Escaner
{
    public const string CatServicios = "Escaneo - Servicios";
    public const string CatTareas = "Escaneo - Tareas";
    public const string CatInicio = "Escaneo - Inicio automático";
    public const string CatEjecutables = "Escaneo - Reportadores de errores";
    public const string CatApps = "Escaneo - Apps nuevas";

    private readonly Firmas _f;
    private readonly IReadOnlyList<Control> _catalogo;
    private readonly List<Regex> _exes;
    private readonly string _windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public Escaner(Firmas f, IReadOnlyList<Control> catalogo)
    {
        _f = f; _catalogo = catalogo;
        _exes = f.Ejecutables.Select(Motor.Comodin).ToList();
    }

    /// <summary>
    /// Escanea y guarda escaneo/detectados.json + inventario.json. Conserva hallazgos anteriores que ya se aplicaron
    /// (tienen respaldo) aunque no se vuelvan a detectar, para poder seguir restaurándolos.
    /// </summary>
    public static (ResultadoEscaneo Res, Inventario? Anterior) EjecutarYGuardar(
        string carpetaEscaneo, Firmas firmas, IReadOnlyList<Control> catalogo, Respaldos respaldos, IProgress<string>? progreso = null)
    {
        var rutaInv = Path.Combine(carpetaEscaneo, "inventario.json");
        var rutaDet = Path.Combine(carpetaEscaneo, "detectados.json");
        Inventario? anterior = File.Exists(rutaInv)
            ? JsonSerializer.Deserialize<Inventario>(File.ReadAllText(rutaInv), CatalogoArchivo.Opciones)
            : null;
        var res = new Escaner(firmas, catalogo).Escanear(anterior, progreso);

        var ids = res.Controles.Select(c => c.Id).ToHashSet();
        var previos = File.Exists(rutaDet) ? CatalogoArchivo.Leer(rutaDet).Controles : new List<Control>();
        var conservados = previos.Where(c => !ids.Contains(c.Id) && respaldos.Tiene(c.Id)).Select(c => { c.Nuevo = false; return c; });
        new CatalogoArchivo { Fecha = DateTime.Now, Controles = res.Controles.Concat(conservados).ToList() }.Guardar(rutaDet);
        File.WriteAllText(rutaInv, JsonSerializer.Serialize(res.Inventario, CatalogoArchivo.Opciones));
        return (res, anterior);
    }

    /// <summary>Control que bloquea con el firewall la salida a Internet de un ejecutable. Mismo Id y regla que usa el escáner.</summary>
    public static Control ControlBloqueoRed(string rutaCompleta, string? empresa = null)
    {
        var h = Hash(rutaCompleta.ToLowerInvariant());
        var compacto = Compactar(rutaCompleta);
        return new Control
        {
            Id = "SCAN-EXE-" + h, Categoria = CatEjecutables, Tipo = "FirewallPrograma",
            Programa = compacto, Regla = $"DesTelemetria-Block-{Path.GetFileNameWithoutExtension(rutaCompleta)}-{h}",
            Severidad = "Media", Nivel = "Recomendado",
            Titulo = $"Bloquear Internet a {Path.GetFileName(rutaCompleta)}",
            Porque = $"Bloqueo de red{(empresa is null ? "" : $" de {empresa}")}. Ruta: {compacto}",
            Origen = "Escaneo"
        };
    }

    public ResultadoEscaneo Escanear(Inventario? anterior, IProgress<string>? progreso = null)
    {
        var inv = new Inventario { Fecha = DateTime.Now };
        var res = new List<Control>();
        var nuevos = 0;
        bool EsNuevo(List<string>? previa, string clave)
        {
            if (anterior is null || previa is null) return false;
            var n = !previa.Contains(clave, StringComparer.OrdinalIgnoreCase);
            if (n) nuevos++;
            return n;
        }

        progreso?.Report("Escaneando aplicaciones instaladas…");
        var apps = AppsInstaladas();
        inv.Apps = apps.Select(a => a.Nombre).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();

        progreso?.Report("Escaneando servicios…");
        res.AddRange(EscanearServicios(inv, x => EsNuevo(anterior?.Servicios, x)));

        progreso?.Report("Escaneando tareas programadas…");
        res.AddRange(EscanearTareas(inv, x => EsNuevo(anterior?.Tareas, x)));

        progreso?.Report("Escaneando programas de inicio…");
        res.AddRange(EscanearInicio(inv, x => EsNuevo(anterior?.Inicio, x)));

        progreso?.Report("Buscando ejecutables de telemetría e informes de fallos…");
        res.AddRange(EscanearEjecutables(inv, apps, x => EsNuevo(anterior?.Ejecutables, x), progreso));

        if (anterior is not null)
        {
            var previas = new HashSet<string>(anterior.Apps, StringComparer.OrdinalIgnoreCase);
            foreach (var a in apps.Where(a => !previas.Contains(a.Nombre)).GroupBy(a => a.Nombre, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            {
                nuevos++;
                var conocida = _f.AppsConocidas.FirstOrDefault(k => Regex.IsMatch(a.Nombre, k.Patron, RegexOptions.IgnoreCase));
                res.Add(new Control
                {
                    Id = "SCAN-APP-" + Hash(a.Nombre), Categoria = CatApps, Tipo = "Manual", Nivel = "Manual", Severidad = "Media",
                    Titulo = $"Nueva app: {a.Nombre}",
                    Porque = $"Instalada desde el último escaneo{(string.IsNullOrEmpty(a.Editor) ? "" : $" (editor: {a.Editor})")}. Las apps nuevas suelen activar por defecto analíticas, informes de fallos y arranque con Windows.",
                    Nota = conocida?.Nota ?? "Abre la app y revisa en Ajustes/Preferencias la sección de Privacidad: desactiva datos de uso, informes de fallos y 'abrir al iniciar Windows'. Los servicios, tareas e inicio que haya creado aparecen en las otras secciones del escaneo.",
                    Origen = "Escaneo", Nuevo = true
                });
            }
        }

        return new(res, inv, nuevos, anterior is null);
    }

    // ------------------------------------------------------------------ servicios
    private IEnumerable<Control> EscanearServicios(Inventario inv, Func<string, bool> esNuevo)
    {
        var enCatalogo = new HashSet<string>(_catalogo.Where(c => c.Servicio is not null).Select(c => c.Servicio!), StringComparer.OrdinalIgnoreCase);
        var lista = new List<Control>();
        foreach (var s in ServiceController.GetServices())
        {
            using (s)
            {
                inv.Servicios.Add(s.ServiceName);
                if (enCatalogo.Contains(s.ServiceName)) continue;
                string imagen;
                using (var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{s.ServiceName}"))
                    imagen = k?.GetValue("ImagePath") as string ?? "";
                var exe = ExeDeComando(imagen);
                if (EsDeWindows(exe)) continue;
                var texto = $"{s.ServiceName} {s.DisplayName} {Path.GetFileName(exe)}";
                if (!Coincide(texto, out var fuerte)) continue;
                var (empresa, _) = InfoArchivo(exe);
                lista.Add(new Control
                {
                    Id = "SCAN-SVC-" + Hash(s.ServiceName), Categoria = CatServicios, Tipo = "Servicio",
                    Servicio = s.ServiceName, Inicio = "Disabled",
                    Severidad = fuerte ? "Media" : "Baja", Nivel = "Agresivo",
                    Titulo = $"{s.DisplayName} (servicio)",
                    Porque = $"Servicio de {(empresa ?? "terceros")} cuyo nombre indica recolección de datos o diagnóstico ({s.ServiceName}). Ejecutable: {Compactar(exe)}",
                    Nota = "Detectado por heurística: revisa que no sea necesario para el funcionamiento de la app antes de deshabilitarlo. Si algo deja de funcionar, apaga el interruptor para restaurarlo.",
                    Origen = "Escaneo", Nuevo = esNuevo(s.ServiceName)
                });
            }
        }
        return lista;
    }

    // ------------------------------------------------------------------ tareas
    private IEnumerable<Control> EscanearTareas(Inventario inv, Func<string, bool> esNuevo)
    {
        var patronesCat = _catalogo.Where(c => c.Tarea is not null).Select(c => Motor.Comodin(c.Tarea!)).ToList();
        var lista = new List<Control>();
        foreach (var (ruta, exe) in TareasConAccion())
        {
            inv.Tareas.Add(ruta);
            if (ruta.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase)) continue;
            if (ruta.StartsWith(@"\Microsoft\Office\", StringComparison.OrdinalIgnoreCase)) continue;
            if (patronesCat.Any(r => r.IsMatch(ruta))) continue;
            var porExe = !string.IsNullOrEmpty(exe) && _exes.Any(r => r.IsMatch(Path.GetFileName(exe)));
            if (!Coincide($"{ruta} {Path.GetFileName(exe)}", out var fuerte) && !porExe) continue;
            fuerte |= porExe;
            var nombre = OcultarSid(ruta.TrimStart('\\'));
            lista.Add(new Control
            {
                Id = "SCAN-TSK-" + Hash(ruta), Categoria = CatTareas, Tipo = "Tarea",
                Tarea = EscaparComodin(ruta),
                Severidad = fuerte ? "Media" : "Baja", Nivel = fuerte ? "Recomendado" : "Agresivo",
                Titulo = $"Tarea: {nombre}",
                Porque = $"Tarea programada cuyo nombre o ejecutable indica telemetría, métricas o informes.{(string.IsNullOrEmpty(exe) ? "" : $" Ejecuta: {Compactar(exe)}")}",
                Nota = "Detectada por heurística. Deshabilitarla no desinstala nada; la app puede volver a crearla al actualizarse (vuelve a escanear).",
                Origen = "Escaneo", Nuevo = esNuevo(ruta)
            });
        }
        return lista;
    }

    private static List<(string Ruta, string Exe)> TareasConAccion()
    {
        var res = new List<(string, string)>();
        dynamic svc = Motor.ConectarTareas();
        void Recorrer(dynamic carpeta)
        {
            try
            {
                foreach (dynamic t in carpeta.GetTasks(1))
                {
                    string exe = "";
                    try
                    {
                        foreach (dynamic a in t.Definition.Actions)
                            if ((int)a.Type == 0) { exe = Environment.ExpandEnvironmentVariables(((string)a.Path).Trim('"')); break; }
                    }
                    catch { }
                    res.Add(((string)t.Path, exe));
                }
            }
            catch { }
            try { foreach (dynamic sub in carpeta.GetFolders(0)) Recorrer(sub); } catch { }
        }
        Recorrer(svc.GetFolder("\\"));
        return res;
    }

    // ------------------------------------------------------------------ inicio
    private static readonly (RegistryHive Hive, string Run, string Aprobado, string Prefijo)[] ClavesRun =
    {
        (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKCU"),
        (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKLM"),
        (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", "HKLM32"),
    };

    private IEnumerable<Control> EscanearInicio(Inventario inv, Func<string, bool> esNuevo)
    {
        var lista = new List<Control>();
        foreach (var (hive, run, aprobado, pref) in ClavesRun)
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var k = root.OpenSubKey(run);
            if (k is null) continue;
            foreach (var nombre in k.GetValueNames())
            {
                var clave = $"{pref}|{nombre}";
                inv.Inicio.Add(clave);
                if (_f.InicioExcluido.Any(x => nombre.Contains(x, StringComparison.OrdinalIgnoreCase))) continue;
                var cmd = k.GetValue(nombre) as string ?? "";
                var exe = ExeDeComando(cmd);
                if (EsDeWindows(exe)) continue;
                var (empresa, producto) = InfoArchivo(exe);
                var fuerte = Coincide($"{nombre} {Path.GetFileName(exe)}", out var f2) && f2;
                lista.Add(new Control
                {
                    Id = "SCAN-RUN-" + Hash(clave), Categoria = CatInicio, Tipo = "Inicio",
                    Path = aprobado, Name = nombre, Comando = Compactar(cmd),
                    Severidad = fuerte ? "Media" : "Baja", Nivel = fuerte ? "Recomendado" : "Agresivo",
                    Titulo = $"Arranca con Windows: {OcultarSid(nombre)}",
                    Porque = $"{producto ?? nombre}{(empresa is null ? "" : $" ({empresa})")} se inicia con cada sesión y queda en segundo plano, conectándose a sus servidores aunque no la uses. Comando: {Compactar(cmd)}",
                    Nota = "Se desactiva igual que en Administrador de tareas > Aplicaciones de arranque (no se borra nada). La app sigue funcionando al abrirla a mano. No lo hagas con controladores de audio, ventiladores o seguridad si los necesitas activos.",
                    Origen = "Escaneo", Nuevo = esNuevo(clave)
                });
            }
        }
        return lista;
    }

    // ------------------------------------------------------------------ ejecutables
    private IEnumerable<Control> EscanearEjecutables(Inventario inv, List<AppInstalada> apps, Func<string, bool> esNuevo, IProgress<string>? progreso)
    {
        var raices = new List<(string Dir, int Prof)>
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), 6),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), 6),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"), 5),
            (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), 3),
            (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), 3),
        };
        foreach (var a in apps.Where(a => !string.IsNullOrEmpty(a.Ubicacion)))
            if (!raices.Any(r => a.Ubicacion!.StartsWith(r.Dir, StringComparison.OrdinalIgnoreCase)))
                raices.Add((a.Ubicacion!, 5));

        var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lista = new List<Control>();
        foreach (var (dir, prof) in raices)
        {
            if (!Directory.Exists(dir)) continue;
            progreso?.Report($"Buscando ejecutables en {Compactar(dir)}…");
            IEnumerable<string> archivos;
            try
            {
                archivos = Directory.EnumerateFiles(dir, "*.exe", new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = prof, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                });
            }
            catch { continue; }

            foreach (var f in archivos)
            {
                if (_f.CarpetasExcluidas.Any(x => f.Contains(x, StringComparison.OrdinalIgnoreCase))) continue;
                var nombre = Path.GetFileName(f);
                if (!_exes.Any(r => r.IsMatch(nombre))) continue;
                if (!vistos.Add(f)) continue;
                var compacto = Compactar(f);
                inv.Ejecutables.Add(compacto);
                var (empresa, producto) = InfoArchivo(f);
                var ctl = ControlBloqueoRed(f, empresa);
                ctl.Titulo = $"{nombre}: {AppDeRuta(f, producto)}";
                ctl.Porque = $"Ejecutable dedicado a enviar informes de fallos o telemetría{(empresa is null ? "" : $" a {empresa}")}. Los informes pueden incluir volcados de memoria, rutas y datos del equipo. Ruta: {compacto}";
                ctl.Nota = "Se bloquea solo su acceso a Internet con una regla de firewall: la app principal no se ve afectada. Si la app se actualiza a otra carpeta, vuelve a escanear para cubrir la nueva ruta.";
                ctl.Nuevo = esNuevo(compacto);
                lista.Add(ctl);
            }
        }
        return lista;
    }

    // ------------------------------------------------------------------ apps instaladas
    private sealed record AppInstalada(string Nombre, string? Editor, string? Ubicacion);

    private static List<AppInstalada> AppsInstaladas()
    {
        var res = new List<AppInstalada>();
        var fuentes = new[]
        {
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, ruta) in fuentes)
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var k = root.OpenSubKey(ruta);
            if (k is null) continue;
            foreach (var sub in k.GetSubKeyNames())
            {
                using var a = k.OpenSubKey(sub);
                var nombre = (a?.GetValue("DisplayName") as string)?.Trim();
                if (string.IsNullOrEmpty(nombre)) continue;
                if (a!.GetValue("SystemComponent") is int sc && sc == 1) continue;
                if (a.GetValue("ParentKeyName") is not null) continue;
                if (Regex.IsMatch(nombre, @"^(Microsoft Visual C\+\+|Microsoft \.NET|Windows SDK|vs_|Microsoft Windows Desktop Runtime)", RegexOptions.IgnoreCase)) continue;
                var ubic = (a.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                res.Add(new(nombre, a.GetValue("Publisher") as string, string.IsNullOrEmpty(ubic) ? null : ubic.TrimEnd('\\')));
            }
        }
        return res;
    }

    // ------------------------------------------------------------------ utilidades
    private bool Coincide(string texto, out bool fuerte)
    {
        var t = texto.ToLowerInvariant();
        fuerte = _f.PalabrasFuertes.Any(p => t.Contains(p, StringComparison.OrdinalIgnoreCase));
        return fuerte || _f.PalabrasDebiles.Any(p => t.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    private bool EsDeWindows(string exe)
    {
        if (string.IsNullOrEmpty(exe) || !exe.StartsWith(_windir, StringComparison.OrdinalIgnoreCase)) return false;
        var (empresa, _) = InfoArchivo(exe);
        return empresa is null || empresa.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Empresa, string? Producto) InfoArchivo(string exe)
    {
        try
        {
            if (!File.Exists(exe)) return (null, null);
            var v = FileVersionInfo.GetVersionInfo(exe);
            return (string.IsNullOrWhiteSpace(v.CompanyName) ? null : v.CompanyName.Trim(),
                    string.IsNullOrWhiteSpace(v.ProductName) ? null : v.ProductName.Trim());
        }
        catch { return (null, null); }
    }

    internal static string ExeDeComando(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return "";
        cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
        string exe;
        if (cmd.StartsWith('"')) { var i = cmd.IndexOf('"', 1); exe = i > 0 ? cmd[1..i] : cmd.Trim('"'); }
        else
        {
            var i = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            exe = i > 0 ? cmd[..(i + 4)] : cmd.Split(' ')[0];
        }
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (exe.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) exe = Path.Combine(windir, exe[12..]);
        else if (exe.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase)) exe = Path.Combine(windir, exe);
        else if (exe.StartsWith(@"\??\")) exe = exe[4..];
        return exe;
    }

    private static readonly (string Var, string Ruta)[] Variables = new[]
    {
        "LOCALAPPDATA", "APPDATA", "ProgramFiles(x86)", "ProgramFiles", "USERPROFILE", "ProgramData"
    }.Select(v => (v, Environment.GetEnvironmentVariable(v) ?? "")).Where(x => x.Item2.Length > 3).ToArray();

    /// <summary>Sustituye rutas de usuario por variables (%LOCALAPPDATA%…) para no guardar el nombre de usuario.</summary>
    internal static string Compactar(string ruta)
    {
        foreach (var (v, r) in Variables)
        {
            var i = ruta.IndexOf(r, StringComparison.OrdinalIgnoreCase);
            if (i >= 0) return ruta[..i] + $"%{v}%" + ruta[(i + r.Length)..];
        }
        return ruta;
    }

    private static string AppDeRuta(string f, string? producto)
    {
        if (!string.IsNullOrEmpty(producto) && !producto.Contains("crash", StringComparison.OrdinalIgnoreCase)) return producto;
        var partes = Compactar(f).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        // primera carpeta significativa tras la raíz (%ProgramFiles%\<App>\…)
        var i = Array.FindIndex(partes, p => p.StartsWith('%'));
        var idx = i >= 0 ? i + 1 : 1;
        if (idx < partes.Length && partes[idx].Equals("Programs", StringComparison.OrdinalIgnoreCase)) idx++;
        if (idx < partes.Length && partes[idx].Equals("steamapps", StringComparison.OrdinalIgnoreCase)) idx += 2;
        return idx < partes.Length - 1 ? partes[idx] : Path.GetFileNameWithoutExtension(f);
    }

    private static string OcultarSid(string s) => Regex.Replace(s, @"S-1-5-21-[\d-]+", "S-1-5-21-…");

    private static string EscaparComodin(string s) => s.Replace("[", "?").Replace("]", "?");

    private static string Hash(string s) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..8];
}
