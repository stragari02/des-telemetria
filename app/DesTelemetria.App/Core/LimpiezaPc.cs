using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesTelemetria.Core;

/// <summary>Una categoría de archivos que se pueden borrar sin perder nada importante.</summary>
public sealed class CategoriaLimpieza
{
    public string Id { get; init; } = "";
    public string Nombre { get; init; } = "";
    public string Descripcion { get; init; } = "";
    public string Glifo { get; init; } = "\uE74D";
    public bool Admin { get; init; }
    public bool PorDefecto { get; init; }
    public string? Nota { get; init; }
    /// <summary>Carpetas raíz cuyo CONTENIDO se limpia (la raíz nunca se borra).</summary>
    public Func<IEnumerable<string>> Carpetas { get; init; } = () => Array.Empty<string>();
    /// <summary>Solo archivos más antiguos que esto (protege lo que está en uso o instalándose).</summary>
    public TimeSpan Antiguedad { get; init; } = TimeSpan.Zero;
    /// <summary>Filtro de nombre (p. ej. "*.dmp"); null = todos.</summary>
    public string Patron { get; init; } = "*";
    /// <summary>Categoría con tratamiento propio (papelera, optimización de distribución).</summary>
    public string? Especial { get; init; }
    /// <summary>Archivos sueltos que se borran tal cual (p. ej. pagefile.sys de otro Windows).</summary>
    public Func<IEnumerable<string>>? Sueltos { get; init; }
    /// <summary>Medición y limpieza propias (comandos de WSL, Docker…). Tienen prioridad sobre Carpetas.</summary>
    public Func<(long Bytes, int Archivos)>? Medir { get; init; }
    public Func<IProgress<string>?, ResultadoLimpieza>? Ejecutar { get; init; }
    /// <summary>Unidad de la papelera (Especial = "papelera"); null = todas.</summary>
    public string? Unidad { get; init; }
    /// <summary>Lo borrado no se regenera ni se recupera (papelera, Windows.old, contenedores…).</summary>
    public bool Irreversible { get; init; }

    // Resultado del análisis
    /// <summary>Por qué no se pudo medir (p. ej. «Docker no está en marcha»); null = medido.</summary>
    public string? Error { get; set; }
    public long Bytes { get; set; }
    public int Archivos { get; set; }
}

public sealed record ResultadoLimpieza(long Liberados, int Borrados, int Omitidos);

/// <summary>
/// Limpiador de PC: temporales, cachés y restos del sistema. Nunca toca documentos, descargas ni perfiles de navegador
/// (cookies, historial, contraseñas); omite archivos en uso y no sigue enlaces/uniones (reparse points).
/// </summary>
public static class LimpiezaPc
{
    private static string LA => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string RA => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static string WIN => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static string PD => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    public static List<CategoriaLimpieza> Categorias() => new()
    {
        new()
        {
            Id = "temp", Nombre = "Archivos temporales del usuario", Glifo = "\uE7C3", PorDefecto = true,
            Descripcion = "Restos que dejan instaladores y programas en %TEMP%. Solo se borran los de más de 24 horas.",
            Carpetas = () => new[] { Path.GetTempPath() }, Antiguedad = TimeSpan.FromHours(24)
        },
        new()
        {
            Id = "tempwin", Nombre = "Archivos temporales de Windows", Glifo = "\uE7C3", PorDefecto = true, Admin = true,
            Descripcion = "C:\\Windows\\Temp. Solo los de más de 24 horas.",
            Carpetas = () => new[] { Path.Combine(WIN, "Temp") }, Antiguedad = TimeSpan.FromHours(24)
        },
        new()
        {
            Id = "navegadores", Nombre = "Caché de navegadores", Glifo = "\uE774", PorDefecto = true,
            Descripcion = "Copias temporales de páginas e imágenes de Chrome, Edge, Brave, Opera y Firefox. NO borra cookies, historial ni contraseñas.",
            Nota = "Cierra los navegadores para liberar más: los archivos en uso se omiten.",
            Carpetas = () => CachesNavegadores(LA, RA)
        },
        new()
        {
            Id = "apps", Nombre = "Caché de apps (VS Code, Discord, Slack, Teams)", Glifo = "\uE8A9", PorDefecto = true,
            Descripcion = "Cachés de apps basadas en Chromium/Electron. Se regeneran solas; no se pierden mensajes ni ajustes.",
            Nota = "Cierra esas apps para liberar más.",
            Carpetas = () => CachesApps(LA, RA)
        },
        new()
        {
            Id = "volcados", Nombre = "Volcados de memoria por fallos", Glifo = "\uE7BA", PorDefecto = true,
            Descripcion = "Archivos .dmp que se generan cuando un programa o Windows se cuelgan. Ocupan mucho y casi nunca se usan.",
            Carpetas = () => new[] { Path.Combine(LA, "CrashDumps"), Path.Combine(WIN, "Minidump"), Path.Combine(WIN, "LiveKernelReports") }
        },
        new()
        {
            Id = "wer", Nombre = "Informes de errores de Windows", Glifo = "\uE9D9", PorDefecto = true,
            Descripcion = "Informes de fallos guardados por Windows Error Reporting (pendientes de enviar o ya enviados).",
            Carpetas = () => new[] { Path.Combine(LA, @"Microsoft\Windows\WER"), Path.Combine(PD, @"Microsoft\Windows\WER\ReportArchive"), Path.Combine(PD, @"Microsoft\Windows\WER\ReportQueue") }
        },
        new()
        {
            Id = "update", Nombre = "Descargas antiguas de Windows Update", Glifo = "\uE895", PorDefecto = true, Admin = true,
            Descripcion = "Instaladores de actualizaciones ya aplicadas (SoftwareDistribution\\Download). Solo los de más de 10 días.",
            Carpetas = () => new[] { Path.Combine(WIN, @"SoftwareDistribution\Download") }, Antiguedad = TimeSpan.FromDays(10)
        },
        new()
        {
            Id = "do", Nombre = "Caché de Optimización de distribución", Glifo = "\uE896", PorDefecto = true, Admin = true,
            Descripcion = "Fragmentos de actualizaciones que Windows guarda para compartir. Se borra con la herramienta oficial de Windows.",
            Carpetas = () => new[] { Path.Combine(WIN, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"),
                                     Path.Combine(WIN, @"SoftwareDistribution\DeliveryOptimization") },
            Especial = "do"
        },
        new()
        {
            Id = "miniaturas", Nombre = "Caché de miniaturas", Glifo = "\uE91B",
            Descripcion = "Vistas previas de imágenes del Explorador. Se regeneran al abrir las carpetas (al principio irán más lentas).",
            Nota = "El Explorador mantiene algunas en uso: esas se omiten.",
            Carpetas = () => new[] { Path.Combine(LA, @"Microsoft\Windows\Explorer") }, Patron = "thumbcache_*.db"
        },
        new()
        {
            Id = "logs", Nombre = "Registros antiguos de Windows", Glifo = "\uE7C3", Admin = true,
            Descripcion = "Archivos de registro (.log, .etl, .cab) de C:\\Windows\\Logs con más de 30 días.",
            Carpetas = () => new[] { Path.Combine(WIN, "Logs") }, Antiguedad = TimeSpan.FromDays(30)
        },
        new()
        {
            Id = "dev", Nombre = "Cachés de desarrollo (npm, NuGet, pip, yarn)", Glifo = "\uE943",
            Descripcion = "Paquetes descargados que se guardan para no volver a bajarlos. No afecta a tus proyectos.",
            Nota = "La próxima compilación o instalación volverá a descargar lo que necesite (más lenta la primera vez).",
            Carpetas = () => new[] { Path.Combine(LA, "npm-cache"), Path.Combine(LA, @"NuGet\v3-cache"), Path.Combine(LA, @"NuGet\plugins-cache"),
                                     Path.Combine(LA, @"pip\cache"), Path.Combine(LA, @"Yarn\Cache") }
        },
        new()
        {
            Id = "papelera", Nombre = "Papelera de reciclaje", Glifo = "\uE74D", Especial = "papelera", Irreversible = true,
            Descripcion = "Vacía la papelera de todas las unidades. Lo que haya dentro se elimina definitivamente.",
            Nota = "Irreversible: revisa la papelera antes si no estás seguro."
        },
    };

    /// <summary>Cachés de navegadores de un perfil (LA = AppData\Local, RA = AppData\Roaming); también de otro Windows.</summary>
    internal static IEnumerable<string> CachesNavegadores(string LA, string RA)
    {
        var bases = new[]
        {
            Path.Combine(LA, @"Google\Chrome\User Data"), Path.Combine(LA, @"Microsoft\Edge\User Data"),
            Path.Combine(LA, @"BraveSoftware\Brave-Browser\User Data"), Path.Combine(LA, @"Opera Software\Opera GX Stable"),
            Path.Combine(RA, @"Opera Software\Opera GX Stable"), Path.Combine(LA, @"Vivaldi\User Data")
        };
        var sub = new[] { "Cache", "Code Cache", "GPUCache", "DawnGraphiteCache", "DawnWebGPUCache", @"Service Worker\CacheStorage", @"Service Worker\ScriptCache" };
        foreach (var b in bases.Where(Directory.Exists))
        {
            var perfiles = new List<string> { b };
            try { perfiles.AddRange(Directory.GetDirectories(b).Where(d => Path.GetFileName(d) is "Default" || Path.GetFileName(d).StartsWith("Profile "))); } catch { }
            foreach (var p in perfiles)
                foreach (var s in sub)
                {
                    var d = Path.Combine(p, s);
                    if (Directory.Exists(d)) yield return d;
                }
            if (Directory.Exists(Path.Combine(b, "ShaderCache"))) yield return Path.Combine(b, "ShaderCache");
            if (Directory.Exists(Path.Combine(b, "GrShaderCache"))) yield return Path.Combine(b, "GrShaderCache");
        }
        var ff = Path.Combine(LA, @"Mozilla\Firefox\Profiles");
        if (Directory.Exists(ff))
            foreach (var p in Directory.GetDirectories(ff))
                if (Directory.Exists(Path.Combine(p, "cache2"))) yield return Path.Combine(p, "cache2");
    }

    internal static IEnumerable<string> CachesApps(string LA, string RA)
    {
        var apps = new[] { Path.Combine(RA, "Code"), Path.Combine(RA, "discord"), Path.Combine(RA, "Slack"), Path.Combine(RA, @"Microsoft\Teams") };
        var sub = new[] { "Cache", "Code Cache", "GPUCache", "CachedData", "DawnGraphiteCache", "DawnWebGPUCache", @"Service Worker\CacheStorage" };
        foreach (var a in apps.Where(Directory.Exists))
            foreach (var s in sub)
            {
                var d = Path.Combine(a, s);
                if (Directory.Exists(d)) yield return d;
            }
        // Teams nuevo (paquete de la Store)
        var pk = Path.Combine(LA, "Packages");
        if (Directory.Exists(pk))
            foreach (var t in Directory.GetDirectories(pk, "MSTeams_*"))
            {
                var d = Path.Combine(t, @"LocalCache\Microsoft\MSTeams\EBWebView\Default\Cache");
                if (Directory.Exists(d)) yield return d;
            }
    }

    // ------------------------------------------------------------------ análisis
    private static readonly EnumerationOptions Opciones = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, ReturnSpecialDirectories = false
    };

    private static IEnumerable<FileInfo> Archivos(CategoriaLimpieza c)
    {
        var limite = DateTime.Now - c.Antiguedad;
        foreach (var raiz in c.Carpetas().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(raiz) || EsReparse(raiz) || Prohibida(raiz)) continue;
            IEnumerable<string> fs;
            try { fs = Directory.EnumerateFiles(raiz, c.Patron, Opciones); } catch { continue; }
            foreach (var f in fs)
            {
                FileInfo fi;
                try { fi = new FileInfo(f); if (!fi.Exists) continue; } catch { continue; }
                if (c.Antiguedad > TimeSpan.Zero && fi.LastWriteTime > limite) continue;
                yield return fi;
            }
        }
    }

    /// <summary>Salvaguarda: nunca limpiar raíces de unidad ni carpetas personales o del sistema completas.</summary>
    private static bool Prohibida(string ruta)
    {
        string N(string s) => Path.GetFullPath(s).TrimEnd('\\').ToLowerInvariant();
        var r = N(ruta);
        if (Path.GetPathRoot(r)!.TrimEnd('\\').ToLowerInvariant() == r) return true;
        var prohibidas = new[]
        {
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Windows, Environment.SpecialFolder.System,
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.Desktop, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.MyPictures
        }.Select(Environment.GetFolderPath).Where(s => s.Length > 0).Select(N);
        return prohibidas.Contains(r) || r == N(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
    }

    private static bool EsReparse(string ruta)
    {
        try { return new DirectoryInfo(ruta).Attributes.HasFlag(FileAttributes.ReparsePoint); } catch { return true; }
    }

    private static IEnumerable<FileInfo> ArchivosSueltos(CategoriaLimpieza c)
    {
        if (c.Sueltos is null) yield break;
        foreach (var s in c.Sueltos().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            FileInfo fi;
            try { fi = new FileInfo(s); if (!fi.Exists || fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; } catch { continue; }
            yield return fi;
        }
    }

    public static void Analizar(CategoriaLimpieza c)
    {
        if (c.Medir is not null)
        {
            try { (c.Bytes, c.Archivos) = c.Medir(); c.Error = null; } catch (Exception ex) { c.Bytes = 0; c.Archivos = 0; c.Error = ex.Message; }
            return;
        }
        if (c.Especial == "papelera")
        {
            var i = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            if (SHQueryRecycleBin(c.Unidad, ref i) == 0) { c.Bytes = i.i64Size; c.Archivos = (int)i.i64NumItems; }
            return;
        }
        long b = 0; var n = 0;
        foreach (var f in Archivos(c).Concat(ArchivosSueltos(c))) { try { b += f.Length; n++; } catch { } }
        c.Bytes = b; c.Archivos = n;
    }

    // ------------------------------------------------------------------ limpieza
    public static ResultadoLimpieza Limpiar(CategoriaLimpieza c, IProgress<string>? p = null)
    {
        if (c.Ejecutar is not null)
        {
            var r = c.Ejecutar(p);
            Analizar(c);
            return r;
        }
        if (c.Especial == "papelera")
        {
            Analizar(c);
            var antes = c.Bytes;
            var r = SHEmptyRecycleBin(IntPtr.Zero, c.Unidad, 0x1 | 0x2 | 0x4); // sin confirmación, sin progreso, sin sonido
            return r == 0 || antes == 0 ? new(antes, c.Archivos, 0) : new(0, 0, c.Archivos);
        }
        if (c.Especial == "do")
        {
            Analizar(c);
            var antes = c.Bytes;
            try
            {
                using var pr = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"Delete-DeliveryOptimizationCache -Force\"")
                { CreateNoWindow = true, UseShellExecute = false })!;
                pr.WaitForExit(120_000);
            }
            catch { }
            Analizar(c);
            return new(Math.Max(0, antes - c.Bytes), 0, 0);
        }

        long liberados = 0; int borrados = 0, omitidos = 0;
        foreach (var f in Archivos(c).Concat(ArchivosSueltos(c)).ToList())
        {
            try
            {
                var len = f.Length;
                if (f.IsReadOnly) f.IsReadOnly = false;
                f.Delete();
                liberados += len; borrados++;
                if (borrados % 200 == 0) p?.Report($"{c.Nombre}: {borrados} archivos borrados…");
            }
            catch { omitidos++; } // en uso o sin permiso
        }
        // Quitar subcarpetas vacías (nunca la raíz)
        foreach (var raiz in c.Carpetas().Where(Directory.Exists))
        {
            if (EsReparse(raiz) || Prohibida(raiz)) continue;
            List<string> dirs;
            try { dirs = Directory.EnumerateDirectories(raiz, "*", Opciones).OrderByDescending(d => d.Length).ToList(); } catch { continue; }
            foreach (var d in dirs)
                try { if (!EsReparse(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d, false); } catch { }
        }
        Analizar(c);
        return new(liberados, borrados, omitidos);
    }

    // ------------------------------------------------------------------ disco
    public static (long Libre, long Total) Disco(string unidad = "C:\\")
    {
        try { var d = new DriveInfo(unidad); return (d.AvailableFreeSpace, d.TotalSize); } catch { return (0, 0); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQUERYRBINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);
}
