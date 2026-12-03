using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public enum TipoSistema { WindowsActual, WindowsInstalado, WindowsAnterior, LinuxWsl, Docker, LinuxNativo, MacOs }

/// <param name="Ubicacion">Raíz de la unidad (Windows), carpeta Windows.old, nombre de la distribución WSL…</param>
/// <param name="Disco">Archivo .vhdx de WSL/Docker (para compactarlo), si lo hay.</param>
public sealed record SistemaDetectado(TipoSistema Tipo, string Nombre, string Detalle, string Ubicacion, string? Disco = null)
{
    /// <summary>Linux o macOS en una partición sin letra: Windows no puede leerla, solo se informa.</summary>
    public bool Limpiable => Tipo is not (TipoSistema.LinuxNativo or TipoSistema.MacOs);
}

public sealed class UnidadDisco
{
    public required string Raiz { get; init; }
    public string Letra => Raiz.TrimEnd('\\');
    public string Etiqueta { get; init; } = "";
    public string Formato { get; init; } = "";
    public string Tipo { get; init; } = "";
    public string Medio { get; init; } = "";
    public long Total { get; init; }
    public long Libre { get; init; }
    public List<SistemaDetectado> Sistemas { get; } = new();
}

/// <summary>
/// Unidades del equipo y sistemas operativos que contienen, con una limpieza ESPECÍFICA para cada sistema:
///  · Windows en ejecución: las categorías del Limpiador de PC.
///  · Otro Windows instalado en otra unidad (sin ejecutarse): sus temporales, cachés, volcados, Windows Update, pagefile…
///  · Windows.old (instalación anterior).
///  · Linux en WSL: caché del gestor de paquetes (apt, dnf, pacman, apk, zypper), journal, /tmp y compactar el disco virtual.
///  · Docker (Desktop/WSL): caché de compilación, imágenes huérfanas, contenedores detenidos y compactar su disco virtual.
///  · Linux o macOS en particiones sin letra: solo informe (Windows no puede leerlas).
/// Solo se borran temporales y cachés que se regeneran; lo irreversible va marcado y desmarcado por defecto.
/// </summary>
public static class SistemasUnidad
{
    private static string SistemaActual => Path.GetPathRoot(Environment.SystemDirectory)!;

    // ------------------------------------------------------------------ unidades
    public static List<UnidadDisco> Unidades()
    {
        var r = new List<UnidadDisco>();
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady))
        {
            var u = new UnidadDisco
            {
                Raiz = d.RootDirectory.FullName, Etiqueta = d.VolumeLabel, Formato = d.DriveFormat, Total = d.TotalSize, Libre = d.AvailableFreeSpace,
                Tipo = d.DriveType == DriveType.Removable ? "Extraíble" : "Fija", Medio = EspacioDisco.TipoMedio(d.RootDirectory.FullName),
            };
            u.Sistemas.AddRange(DetectarEn(u.Raiz, u.Raiz.Equals(SistemaActual, StringComparison.OrdinalIgnoreCase)));
            r.Add(u);
        }
        foreach (var s in Wsl())
            r.FirstOrDefault(u => s.Disco is not null && s.Disco.StartsWith(u.Raiz, StringComparison.OrdinalIgnoreCase))?.Sistemas.Add(s);
        return r;
    }

    /// <summary>Windows (en ejecución o instalado sin ejecutar) y Windows.old en una raíz.</summary>
    public static List<SistemaDetectado> DetectarEn(string raiz, bool esSistemaActual)
    {
        var r = new List<SistemaDetectado>();
        var win = Path.Combine(raiz, "Windows");
        if (esSistemaActual)
            r.Add(new(TipoSistema.WindowsActual, $"{VersionWindows(win)} (en ejecución)", "El Windows que estás usando ahora", raiz));
        else if (File.Exists(Path.Combine(win, "explorer.exe")) && Directory.Exists(Path.Combine(win, "System32")))
            r.Add(new(TipoSistema.WindowsInstalado, $"{VersionWindows(win)} (instalado, sin ejecutarse)",
                      "Otra instalación de Windows en esta unidad. Se limpian sus temporales y cachés sin arrancarla.", raiz));
        var old = Path.Combine(raiz, "Windows.old");
        if (Directory.Exists(Path.Combine(old, "Windows")))
            r.Add(new(TipoSistema.WindowsAnterior, $"Windows anterior (Windows.old, {VersionWindows(Path.Combine(old, "Windows"))})",
                      $"Copia de la instalación previa que deja una actualización · desde {Directory.GetCreationTime(old):dd/MM/yyyy}", old));
        return r;
    }

    private static string VersionWindows(string carpetaWindows)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(Path.Combine(carpetaWindows, "System32", "ntoskrnl.exe"));
            // La versión «principal» del recurso puede ser 6.2 por compatibilidad: el número de compilación es lo fiable.
            var build = v.FileBuildPart;
            var nombre = build switch
            {
                >= 22000 => "Windows 11", >= 10240 => "Windows 10", >= 9600 => "Windows 8.1", >= 9200 => "Windows 8",
                >= 7600 => "Windows 7", >= 6000 => "Windows Vista", _ => "Windows"
            };
            return build > 0 ? $"{nombre} (compilación {build})" : nombre;
        }
        catch { return "Windows"; }
    }

    /// <summary>Distribuciones de WSL registradas y el disco de datos de Docker Desktop.</summary>
    public static List<SistemaDetectado> Wsl()
    {
        var r = new List<SistemaDetectado>();
        try
        {
            using var lxss = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            foreach (var id in lxss?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var k = lxss!.OpenSubKey(id);
                if (k?.GetValue("DistributionName") is not string nombre) continue;
                var bas = (k.GetValue("BasePath") as string ?? "").Replace(@"\\?\", "");
                var vhdx = Directory.Exists(bas) ? Directory.EnumerateFiles(bas, "*.vhdx").FirstOrDefault() : null;
                if (nombre.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase)) continue;   // se trata como Docker
                r.Add(new(TipoSistema.LinuxWsl, $"Linux en WSL: {nombre}",
                          vhdx is null ? "Distribución de WSL" : $"Disco virtual {Path.GetFileName(vhdx)} · {Procesos.Bytes(Tamano(vhdx))}", nombre, vhdx));
            }
        }
        catch { }
        var docker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Docker\wsl\disk\docker_data.vhdx");
        if (!File.Exists(docker)) docker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Docker\wsl\data\ext4.vhdx");
        if (File.Exists(docker))
            r.Add(new(TipoSistema.Docker, "Docker (Linux en WSL)", $"Imágenes, contenedores y caché de Docker Desktop · disco virtual {Procesos.Bytes(Tamano(docker))}", "docker", docker));
        return r;
    }

    private static long Tamano(string f) { try { return new FileInfo(f).Length; } catch { return 0; } }

    /// <summary>Particiones Linux o macOS sin letra de unidad (Windows no puede leerlas).</summary>
    public static List<SistemaDetectado> SistemasSinLetra()
    {
        var r = new List<SistemaDetectado>();
        var tipos = new Dictionary<string, (TipoSistema T, string N)>(StringComparer.OrdinalIgnoreCase)
        {
            ["{0FC63DAF-8483-4772-8E79-3D69D8477DE4}"] = (TipoSistema.LinuxNativo, "Linux (datos)"),
            ["{4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709}"] = (TipoSistema.LinuxNativo, "Linux (raíz x86-64)"),
            ["{E6D6D379-F507-44C2-A23C-238F2A3DF928}"] = (TipoSistema.LinuxNativo, "Linux (LVM)"),
            ["{933AC7E1-2EB4-4F13-B844-0E14E2AEF915}"] = (TipoSistema.LinuxNativo, "Linux (/home)"),
            ["{7C3457EF-0000-11AA-AA11-00306543ECAC}"] = (TipoSistema.MacOs, "macOS (APFS)"),
            ["{48465300-0000-11AA-AA11-00306543ECAC}"] = (TipoSistema.MacOs, "macOS (HFS+)"),
        };
        try
        {
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DiskNumber, PartitionNumber, Size, GptType, MbrType FROM MSFT_Partition");
            foreach (var o in s.Get())
                using (o)
                {
                    var gpt = o["GptType"] as string ?? "";
                    var mbr = o["MbrType"] is { } m ? Convert.ToInt32(m) : 0;
                    (TipoSistema T, string N)? t = tipos.TryGetValue(gpt, out var x) ? x : mbr switch { 0x83 => (TipoSistema.LinuxNativo, "Linux"), 0x8E => (TipoSistema.LinuxNativo, "Linux (LVM)"), 0xAF => (TipoSistema.MacOs, "macOS (HFS+)"), _ => null };
                    if (t is null) continue;
                    var ubic = $"Disco {o["DiskNumber"]}, partición {o["PartitionNumber"]}";
                    r.Add(new(t.Value.T, t.Value.N, $"{ubic} · {Procesos.Bytes(Convert.ToInt64(o["Size"]))}", ubic));
                }
        }
        catch { }
        return r;
    }

    // ------------------------------------------------------------------ limpieza por sistema
    public static List<CategoriaLimpieza> Limpieza(SistemaDetectado s) => s.Tipo switch
    {
        TipoSistema.WindowsActual => LimpiezaPc.Categorias(),
        TipoSistema.WindowsInstalado => WindowsInstalado(s.Ubicacion),
        TipoSistema.WindowsAnterior => WindowsAnterior(s.Ubicacion),
        TipoSistema.LinuxWsl => LinuxWsl(s.Ubicacion, s.Disco),
        TipoSistema.Docker => Docker(s.Disco),
        _ => new()
    };

    /// <summary>Instrucciones para limpiar un sistema que Windows no puede leer.</summary>
    public static string Instrucciones(SistemaDetectado s) => s.Tipo switch
    {
        TipoSistema.LinuxNativo => "Arranca ese Linux y ejecuta: sudo apt clean (o dnf clean all / pacman -Sc), sudo journalctl --vacuum-time=7d, y vacía ~/.cache si ocupa mucho.",
        TipoSistema.MacOs => "Arranca macOS y usa Ajustes del Sistema › General › Almacenamiento; vacía la Papelera y ~/Library/Caches de las apps que ya no uses.",
        _ => ""
    };

    /// <summary>Otro Windows instalado en <paramref name="r"/> (no en ejecución): mismas categorías que el Limpiador de PC, con rutas de esa unidad y de todos sus usuarios.</summary>
    public static List<CategoriaLimpieza> WindowsInstalado(string r)
    {
        var win = Path.Combine(r, "Windows");
        IEnumerable<string> Perfiles()
        {
            var users = Path.Combine(r, "Users");
            if (!Directory.Exists(users)) yield break;
            string[] ds;
            try { ds = Directory.GetDirectories(users); } catch { yield break; }
            foreach (var d in ds)
            {
                var n = Path.GetFileName(d);
                if (n is "Public" or "Default" or "Default User" or "All Users") continue;
                try { if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; } catch { continue; }
                if (Directory.Exists(Path.Combine(d, "AppData"))) yield return d;
            }
        }
        string LA(string p) => Path.Combine(p, @"AppData\Local");
        string RA(string p) => Path.Combine(p, @"AppData\Roaming");
        const string nota = "Los perfiles de otros usuarios y las carpetas de ese Windows suelen requerir administrador.";
        return new()
        {
            new() { Id = "o-temp", Nombre = "Temporales de los usuarios", Glifo = "\uE7C3", PorDefecto = true, Admin = true, Nota = nota,
                    Descripcion = "AppData\\Local\\Temp de cada usuario de ese Windows.", Carpetas = () => Perfiles().Select(p => Path.Combine(LA(p), "Temp")) },
            new() { Id = "o-tempwin", Nombre = "Temporales de Windows", Glifo = "\uE7C3", PorDefecto = true, Admin = true,
                    Descripcion = $"{Path.Combine(win, "Temp")}.", Carpetas = () => new[] { Path.Combine(win, "Temp") } },
            new() { Id = "o-nav", Nombre = "Caché de navegadores", Glifo = "\uE774", PorDefecto = true, Admin = true, Nota = nota,
                    Descripcion = "Copias temporales de páginas de Chrome, Edge, Brave, Opera y Firefox de cada usuario. NO borra cookies, historial ni contraseñas.",
                    Carpetas = () => Perfiles().SelectMany(p => LimpiezaPc.CachesNavegadores(LA(p), RA(p))) },
            new() { Id = "o-apps", Nombre = "Caché de apps (VS Code, Discord, Slack, Teams)", Glifo = "\uE8A9", PorDefecto = true, Admin = true, Nota = nota,
                    Descripcion = "Cachés de apps Electron de cada usuario. Se regeneran solas.",
                    Carpetas = () => Perfiles().SelectMany(p => LimpiezaPc.CachesApps(LA(p), RA(p))) },
            new() { Id = "o-volcados", Nombre = "Volcados de memoria", Glifo = "\uE7BA", PorDefecto = true, Admin = true,
                    Descripcion = "MEMORY.DMP, minidumps y volcados de programas que se colgaron.",
                    Carpetas = () => new[] { Path.Combine(win, "Minidump"), Path.Combine(win, "LiveKernelReports") }.Concat(Perfiles().Select(p => Path.Combine(LA(p), "CrashDumps"))),
                    Sueltos = () => new[] { Path.Combine(win, "MEMORY.DMP") } },
            new() { Id = "o-wer", Nombre = "Informes de errores", Glifo = "\uE9D9", PorDefecto = true, Admin = true,
                    Descripcion = "Informes de fallos de Windows Error Reporting.",
                    Carpetas = () => new[] { Path.Combine(r, @"ProgramData\Microsoft\Windows\WER\ReportArchive"), Path.Combine(r, @"ProgramData\Microsoft\Windows\WER\ReportQueue") }
                                     .Concat(Perfiles().Select(p => Path.Combine(LA(p), @"Microsoft\Windows\WER"))) },
            new() { Id = "o-update", Nombre = "Descargas de Windows Update", Glifo = "\uE895", PorDefecto = true, Admin = true,
                    Descripcion = "Instaladores de actualizaciones descargados (SoftwareDistribution\\Download). Ese Windows los vuelve a bajar si le hacen falta.",
                    Carpetas = () => new[] { Path.Combine(win, @"SoftwareDistribution\Download") } },
            new() { Id = "o-do", Nombre = "Caché de Optimización de distribución", Glifo = "\uE896", PorDefecto = true, Admin = true,
                    Descripcion = "Fragmentos de actualizaciones guardados para compartir con otros equipos.",
                    Carpetas = () => new[] { Path.Combine(win, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache") } },
            new() { Id = "o-miniaturas", Nombre = "Caché de miniaturas", Glifo = "\uE91B", PorDefecto = true, Admin = true,
                    Descripcion = "Vistas previas del Explorador de cada usuario.", Patron = "thumbcache_*.db",
                    Carpetas = () => Perfiles().Select(p => Path.Combine(LA(p), @"Microsoft\Windows\Explorer")) },
            new() { Id = "o-logs", Nombre = "Registros antiguos", Glifo = "\uE7C3", Admin = true,
                    Descripcion = "Registros de Windows\\Logs (CBS, DISM…) con más de 30 días.", Antiguedad = TimeSpan.FromDays(30),
                    Carpetas = () => new[] { Path.Combine(win, "Logs") } },
            new() { Id = "o-pagefile", Nombre = "Archivo de paginación y swapfile", Glifo = "\uE964", PorDefecto = true, Admin = true,
                    Descripcion = "pagefile.sys y swapfile.sys de esa unidad. Ese Windows los vuelve a crear al arrancar.",
                    Nota = "Si el Windows que usas ahora tiene su archivo de paginación en esta unidad, está en uso y se omite.",
                    Sueltos = () => new[] { Path.Combine(r, "pagefile.sys"), Path.Combine(r, "swapfile.sys") } },
            new() { Id = "o-hiber", Nombre = "Archivo de hibernación", Glifo = "\uE708", Admin = true, Irreversible = true,
                    Descripcion = "hiberfil.sys de esa unidad. Ese Windows lo recrea al arrancar.",
                    Nota = "Si ese Windows quedó HIBERNADO, perderá la sesión abierta (los programas que tenía abiertos y lo no guardado).",
                    Sueltos = () => new[] { Path.Combine(r, "hiberfil.sys") } },
            new() { Id = "o-papelera", Nombre = $"Papelera de la unidad {r.TrimEnd('\\')}", Glifo = "\uE74D", Especial = "papelera", Unidad = r, Irreversible = true,
                    Descripcion = "Vacía la papelera de esta unidad (de todos los Windows que la usan). Lo que contiene se elimina definitivamente." },
        };
    }

    /// <summary>Windows.old: se borra entero (con takeown/icacls, porque pertenece a TrustedInstaller).</summary>
    public static List<CategoriaLimpieza> WindowsAnterior(string carpeta) => new()
    {
        new()
        {
            Id = "old", Nombre = "Instalación anterior de Windows (Windows.old)", Glifo = "\uE7F8", Admin = true, Irreversible = true,
            Descripcion = "Copia completa del Windows anterior. Sirve para volver a la versión previa y recuperar archivos que no se migraron.",
            Nota = "Tras borrarla ya no se puede «Volver a la versión anterior». Revisa antes Windows.old\\Users por si queda algo tuyo.",
            Medir = () => TamanoCarpeta(carpeta),
            Ejecutar = p =>
            {
                var (antes, n) = TamanoCarpeta(carpeta);
                p?.Report("Tomando posesión de Windows.old…");
                Ejecutar("takeown.exe", $"/F \"{carpeta}\" /R /A /D Y", 1_800_000);
                p?.Report("Concediendo permisos…");
                Ejecutar("icacls.exe", $"\"{carpeta}\" /grant *S-1-5-32-544:F /T /C /Q", 1_800_000);
                p?.Report("Borrando Windows.old…");
                Ejecutar("cmd.exe", $"/c rd /s /q \"{carpeta}\"", 1_800_000);
                var (despues, _) = TamanoCarpeta(carpeta);
                return new(Math.Max(0, antes - despues), n, Directory.Exists(carpeta) ? 1 : 0);
            }
        }
    };

    // ------------------------------------------------------------------ Linux en WSL
    private const string CachesPaquetes = "/var/cache/apt/archives /var/cache/dnf /var/cache/yum /var/cache/pacman/pkg /var/cache/apk /var/cache/zypp/packages";

    public static List<CategoriaLimpieza> LinuxWsl(string distro, string? vhdx)
    {
        var l = new List<CategoriaLimpieza>
        {
            new()
            {
                Id = "wsl-paquetes", Nombre = "Caché del gestor de paquetes", Glifo = "\uE7B8", PorDefecto = true,
                Descripcion = "Paquetes .deb/.rpm/.pkg ya instalados que se guardan por si acaso (apt clean, dnf clean all, pacman -Scc, apk cache clean, zypper clean).",
                Medir = () => (Du(distro, CachesPaquetes), 0),
                Ejecutar = p => Linux(distro, "command -v apt-get >/dev/null && apt-get clean; command -v dnf >/dev/null && dnf clean all -q; command -v yum >/dev/null && yum clean all -q; " +
                                              "command -v pacman >/dev/null && yes | pacman -Scc >/dev/null; command -v apk >/dev/null && apk cache clean; command -v zypper >/dev/null && zypper -q clean -a; true",
                                      () => Du(distro, CachesPaquetes), p)
            },
            new()
            {
                Id = "wsl-journal", Nombre = "Registros del sistema (journal)", Glifo = "\uE7C3", PorDefecto = true,
                Descripcion = "Registros de systemd con más de 7 días (journalctl --vacuum-time=7d).",
                Medir = () => (Du(distro, "/var/log/journal"), 0),
                Ejecutar = p => Linux(distro, "command -v journalctl >/dev/null && journalctl --vacuum-time=7d -q; true", () => Du(distro, "/var/log/journal"), p)
            },
            new()
            {
                Id = "wsl-tmp", Nombre = "Temporales antiguos (/tmp)", Glifo = "\uE7C3", PorDefecto = true,
                Descripcion = "Archivos de /tmp con más de 7 días.",
                Medir = () => (Suma(distro, "find /tmp -xdev -mindepth 1 -type f -mtime +7 -printf '%s\\n' 2>/dev/null; true"), 0),
                Ejecutar = p => Linux(distro, "find /tmp -xdev -mindepth 1 -mtime +7 -delete 2>/dev/null; true",
                                      () => Suma(distro, "find /tmp -xdev -mindepth 1 -type f -mtime +7 -printf '%s\\n' 2>/dev/null; true"), p)
            },
        };
        if (vhdx is not null) l.Add(Compactar(vhdx, $"wsl --terminate {distro}", $"Se detendrá la distribución «{distro}» (cierra sus terminales antes).",
                                              () => Math.Max(0, Tamano(vhdx) - UsadoLinux(distro))));
        return l;
    }

    private static string? Wsl(string distro, string comando, int timeoutMs = 120_000) =>
        Ejecutar("wsl.exe", $"-d {distro} -u root -- sh -c \"{comando.Replace("\"", "\\\"")}\"", timeoutMs);

    private static long Du(string distro, string rutas) =>
        Suma(distro, $"du -sb {rutas} 2>/dev/null | cut -f1");

    private static long Suma(string distro, string comando) =>
        (Wsl(distro, comando) ?? "").Split('\n').Sum(l => long.TryParse(l.Trim(), out var n) ? n : 0);

    private static long UsadoLinux(string distro) =>
        long.TryParse((Wsl(distro, "df -B1 --output=used / | tail -1") ?? "").Trim(), out var n) ? n : 0;

    private static ResultadoLimpieza Linux(string distro, string comando, Func<long> medir, IProgress<string>? p)
    {
        var antes = medir();
        p?.Report($"Ejecutando en {distro}…");
        if (Wsl(distro, comando, 600_000) is null) return new(0, 0, 1);
        return new(Math.Max(0, antes - medir()), 0, 0);
    }

    // ------------------------------------------------------------------ Docker
    public static List<CategoriaLimpieza> Docker(string? vhdx)
    {
        var l = new List<CategoriaLimpieza>
        {
            new()
            {
                Id = "docker-build", Nombre = "Caché de compilación de Docker", Glifo = "\uE7B8", PorDefecto = true,
                Descripcion = "Capas intermedias de «docker build» (docker builder prune). La próxima compilación tardará más.",
                Nota = "Requiere que Docker Desktop esté abierto.",
                Medir = () => (DockerDf("Build Cache"), 0),
                Ejecutar = p => DockerLimpiar("builder prune -f", () => DockerDf("Build Cache"), p)
            },
            new()
            {
                Id = "docker-dangling", Nombre = "Imágenes huérfanas (<none>)", Glifo = "\uE7B8", PorDefecto = true,
                Descripcion = "Imágenes sin nombre que quedan al reconstruir (docker image prune). No toca las imágenes con etiqueta.",
                Medir = () => (DockerHuerfanas(), 0),
                Ejecutar = p => DockerLimpiar("image prune -f", DockerHuerfanas, p)
            },
            new()
            {
                Id = "docker-containers", Nombre = "Contenedores detenidos", Glifo = "\uE7B8", Irreversible = true,
                Descripcion = "Contenedores parados (docker container prune). Se pierde lo que se guardó DENTRO de ellos fuera de volúmenes.",
                Medir = () => (DockerDf("Containers"), 0),
                Ejecutar = p => DockerLimpiar("container prune -f", () => DockerDf("Containers"), p)
            },
        };
        if (vhdx is not null) l.Add(Compactar(vhdx, "wsl --shutdown", "Cierra Docker Desktop antes: se apagará WSL (todas las distribuciones).",
                                              () => Math.Max(0, Tamano(vhdx) - DockerUsado()), docker: true));
        return l;
    }

    private static string? DockerCli(string args, int timeoutMs = 60_000) => Ejecutar("docker", args, timeoutMs);

    /// <summary>Espacio recuperable de un tipo en «docker system df» (Images, Containers, Local Volumes, Build Cache).</summary>
    private static long DockerDf(string tipo)
    {
        var s = DockerCli("system df --format \"{{.Type}}|{{.Reclaimable}}\"");
        if (s is null) throw new InvalidOperationException("Docker no está en marcha: ábrelo para medir");
        var l = s.Split('\n').FirstOrDefault(x => x.StartsWith(tipo + "|", StringComparison.OrdinalIgnoreCase));
        return l is null ? 0 : TamanoDocker(l.Split('|')[1]);
    }

    /// <summary>Lo que ocupan de verdad imágenes, contenedores, volúmenes y caché (para estimar cuánto encogerá el .vhdx).</summary>
    private static long DockerUsado()
    {
        var s = DockerCli("system df --format \"{{.Size}}\"") ?? throw new InvalidOperationException("Docker no está en marcha: ábrelo para medir");
        return s.Split('\n').Sum(TamanoDocker);
    }

    private static long DockerHuerfanas()
    {
        var s = DockerCli("images -f dangling=true --format \"{{.Size}}\"") ?? throw new InvalidOperationException("Docker no está en marcha");
        return s.Split('\n').Sum(TamanoDocker);
    }

    private static ResultadoLimpieza DockerLimpiar(string args, Func<long> medir, IProgress<string>? p)
    {
        var antes = medir();
        p?.Report($"docker {args}…");
        if (DockerCli(args, 600_000) is null) return new(0, 0, 1);
        return new(Math.Max(0, antes - medir()), 0, 0);
    }

    /// <summary>«1.23GB (45%)», «512MB», «0B», «12.3kB» → bytes (unidades decimales, como Docker).</summary>
    public static long TamanoDocker(string texto)
    {
        var m = Regex.Match(texto.Trim(), @"^([\d.]+)\s*([kMGT]?B)", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return 0;
        var f = m.Groups[2].Value.ToUpperInvariant() switch { "KB" => 1e3, "MB" => 1e6, "GB" => 1e9, "TB" => 1e12, _ => 1 };
        return (long)(n * f);
    }

    // ------------------------------------------------------------------ compactar disco virtual
    /// <summary>
    /// Lo que se borra dentro de Linux NO reduce el .vhdx: hay que compactarlo (diskpart «compact vdisk», como administrador)
    /// con la distribución detenida.
    /// </summary>
    private static CategoriaLimpieza Compactar(string vhdx, string detener, string aviso, Func<long> recuperable, bool docker = false) => new()
    {
        Id = "vhdx", Nombre = $"Compactar el disco virtual ({Path.GetFileName(vhdx)})", Glifo = "\uE7C4", Admin = true,
        Descripcion = "Devuelve a Windows el espacio que ya se liberó DENTRO de Linux (el archivo .vhdx no encoge solo). Hazlo después de las demás limpiezas.",
        Nota = aviso,
        Medir = () => (recuperable(), 0),
        Ejecutar = p =>
        {
            if (docker && Process.GetProcessesByName("Docker Desktop").Length > 0)
                throw new InvalidOperationException("Cierra Docker Desktop antes de compactar su disco.");
            var antes = Tamano(vhdx);
            p?.Report("Deteniendo WSL…");
            var partes = detener.Split(' ', 2);
            Ejecutar(partes[0] + ".exe", partes[1], 60_000);
            Thread.Sleep(3000);
            p?.Report("Compactando el disco virtual (puede tardar varios minutos)…");
            var guion = Path.Combine(Path.GetTempPath(), $"dt-compactar-{Guid.NewGuid():N}.txt");
            File.WriteAllText(guion, $"select vdisk file=\"{vhdx}\"\r\nattach vdisk readonly\r\ncompact vdisk\r\ndetach vdisk\r\nexit\r\n", Encoding.ASCII);
            try { Ejecutar("diskpart.exe", $"/s \"{guion}\"", 3_600_000); }
            finally { try { File.Delete(guion); } catch { } }
            return new(Math.Max(0, antes - Tamano(vhdx)), 0, 0);
        }
    };

    // ------------------------------------------------------------------ utilidades
    private static (long, int) TamanoCarpeta(string carpeta)
    {
        long b = 0; var n = 0;
        try
        {
            foreach (var f in new DirectoryInfo(carpeta).EnumerateFiles("*", new System.IO.EnumerationOptions
                     { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            { try { b += f.Length; n++; } catch { } }
        }
        catch { }
        return (b, n);
    }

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
            return p.ExitCode == 0 ? salida.Result : null;
        }
        catch { return null; }
    }
}
