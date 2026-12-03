using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public sealed record AccesoRoto(string Ruta, string Destino, string Ubicacion, bool Reciente);
public sealed record EnlaceRoto(string Ruta, string Destino, bool EsDirectorio);
public sealed record EntradaPath(string Ambito, int Indice, string Entrada, string Problema);
public sealed record Huerfano(string Nombre, string Editor, List<string> Motivos, string Clave);

/// <summary>
/// Accesos directos y enlaces rotos, entradas inútiles del PATH y desinstaladores huérfanos
/// (portado del kit de mantenimiento). Las acciones devuelven su registro de respaldo.
/// </summary>
public static class AccesosRutas
{
    public const string Herramienta = "Accesos y rutas";

    private static bool Existe(string p) => File.Exists(p) || Directory.Exists(p);

    // ------------------------------------------------------------------ accesos directos (.lnk)
    public static List<(string Nombre, string Ruta, bool Reciente)> Ubicaciones()
    {
        string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var l = new List<(string, string, bool)>
        {
            ("Escritorio", F(Environment.SpecialFolder.Desktop), false),
            ("Escritorio público", F(Environment.SpecialFolder.CommonDesktopDirectory), false),
            ("Menú Inicio", F(Environment.SpecialFolder.StartMenu), false),
            ("Menú Inicio (todos)", F(Environment.SpecialFolder.CommonStartMenu), false),
            ("Inicio automático", F(Environment.SpecialFolder.Startup), false),
            ("Inicio automático (todos)", F(Environment.SpecialFolder.CommonStartup), false),
            ("Barra de tareas", Path.Combine(F(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch"), false),
            ("Recientes", F(Environment.SpecialFolder.Recent), true),
        };
        return l.Where(u => u.Item2.Length > 0 && Directory.Exists(u.Item2)).DistinctBy(u => u.Item2.ToLowerInvariant()).ToList();
    }

    public static (List<AccesoRoto> Rotos, int Revisados) AccesosRotos() => AccesosRotos(Ubicaciones());

    public static (List<AccesoRoto> Rotos, int Revisados) AccesosRotos(IEnumerable<(string Nombre, string Ruta, bool Reciente)> ubicaciones)
    {
        var rotos = new List<AccesoRoto>();
        var revisados = 0;
        dynamic? sh = null;
        try { sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!); } catch { }
        if (sh is null) return (rotos, 0);
        try
        {
            foreach (var (nombre, ruta, reciente) in ubicaciones)
            {
                var op = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = !reciente };
                foreach (var lnk in Directory.EnumerateFiles(ruta, "*.lnk", op))
                {
                    revisados++;
                    string destino;
                    try { dynamic a = sh.CreateShortcut(lnk); destino = Environment.ExpandEnvironmentVariables((string)a.TargetPath ?? ""); }
                    catch { continue; }
                    // Sin destino: acceso «anunciado» (MSI/UWP) o a un elemento del shell → no se juzga.
                    if (destino.Length == 0) continue;
                    if (destino.StartsWith(@"\\")) continue;                                    // recurso de red: puede estar desconectado
                    if (destino.Length < 3 || destino[1] != ':' || destino[2] != '\\') continue;  // URL / protocolo
                    if (!Directory.Exists(destino[..3])) continue;                              // unidad no conectada (USB…)
                    if (Existe(destino)) continue;
                    rotos.Add(new(lnk, destino, nombre, reciente));
                }
            }
        }
        finally { Marshal.FinalReleaseComObject(sh); }
        return (rotos, revisados);
    }

    // ------------------------------------------------------------------ enlaces simbólicos y junctions
    public static (List<EnlaceRoto> Rotos, int Revisados) EnlacesRotos(IEnumerable<string> raices, IProgress<string>? progreso = null, CancellationToken cancelar = default)
    {
        var rotos = new List<EnlaceRoto>();
        var revisados = 0; var carpetas = 0;
        var pila = new Stack<DirectoryInfo>(raices.Where(Directory.Exists).Select(r => new DirectoryInfo(r)));
        var op = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        while (pila.Count > 0)
        {
            cancelar.ThrowIfCancellationRequested();
            var d = pila.Pop();
            if (++carpetas % 5000 == 0) progreso?.Report($"Enlaces: {carpetas:N0} carpetas revisadas · {d.FullName}");
            IEnumerable<FileSystemInfo> hijos;
            try { hijos = d.EnumerateFileSystemInfos("*", op).ToList(); } catch { continue; }
            foreach (var h in hijos)
            {
                var esDir = (h.Attributes & FileAttributes.Directory) != 0;
                if ((h.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    if (esDir && h.Name is not ".git" and not "$Recycle.Bin" and not "System Volume Information") pila.Push((DirectoryInfo)h);
                    continue;
                }
                revisados++;
                string? t;
                try { t = h.LinkTarget; } catch { continue; }
                if (string.IsNullOrEmpty(t)) continue;                       // p. ej. OneDrive (reparse sin destino)
                if (t.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) continue;  // punto de montaje de volumen
                var abs = Path.IsPathRooted(t) ? t : Path.Combine(Path.GetDirectoryName(h.FullName)!, t);
                if (abs.StartsWith(@"\\") || (abs.Length >= 3 && !Directory.Exists(abs[..3]))) continue;   // red o unidad no conectada
                if (!Existe(abs)) rotos.Add(new(h.FullName, t, esDir));
            }
        }
        return (rotos, revisados);
    }

    // ------------------------------------------------------------------ PATH
    private const string ClaveUsuario = "Environment";
    private const string ClaveSistema = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    private static RegistryKey? Abrir(string ambito, bool escribir) => ambito == "User"
        ? Registry.CurrentUser.OpenSubKey(ClaveUsuario, escribir)
        : Registry.LocalMachine.OpenSubKey(ClaveSistema, escribir);

    /// <summary>Valor CRUDO del PATH (sin expandir %VARIABLES%) y su tipo de registro.</summary>
    public static (string Valor, RegistryValueKind Tipo) LeerPath(string ambito)
    {
        using var k = Abrir(ambito, false);
        if (k?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string v) return ("", RegistryValueKind.ExpandString);
        return (v, k.GetValueKind("Path"));
    }

    public static (List<EntradaPath> Problemas, Dictionary<string, int> Entradas) ProblemasPath()
    {
        var problemas = new List<EntradaPath>();
        var totales = new Dictionary<string, int>();
        // El PATH efectivo es Machine + User: un duplicado puede estar en ambos.
        var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ambito in new[] { "Machine", "User" })
        {
            var partes = LeerPath(ambito).Valor.Split(';');
            totales[ambito] = partes.Count(p => p.Trim().Length > 0);
            for (var i = 0; i < partes.Length; i++)
            {
                var e = partes[i].Trim();
                if (e.Length == 0) { if (i < partes.Length - 1) problemas.Add(new(ambito, i, partes[i], "Entrada vacía")); continue; }
                var exp = Environment.ExpandEnvironmentVariables(e).TrimEnd('\\');
                if (!vistos.Add(exp)) { problemas.Add(new(ambito, i, partes[i], "Duplicada (ya aparece antes en el PATH)")); continue; }
                if (exp.Contains('%')) continue;                                                        // variable sin definir: no se juzga
                if (exp.Length >= 3 && exp[1] == ':' && !Directory.Exists(exp[..3])) continue;          // unidad no conectada
                if (!Directory.Exists(exp)) problemas.Add(new(ambito, i, partes[i], "La carpeta no existe"));
            }
        }
        return (problemas, totales);
    }

    /// <summary>Quita del PATH las entradas indicadas conservando el tipo (REG_EXPAND_SZ) y devuelve el respaldo.</summary>
    public static JsonObject QuitarDelPath(string ambito, IReadOnlyCollection<EntradaPath> quitar)
    {
        var (valor, tipo) = LeerPath(ambito);
        var partes = valor.Split(';');
        foreach (var q in quitar)
            if (q.Indice >= partes.Length || partes[q.Indice] != q.Entrada)
                throw new InvalidOperationException($"El PATH de {Nombre(ambito)} ha cambiado desde el análisis; vuelve a analizar.");
        var indices = quitar.Select(q => q.Indice).ToHashSet();
        var nuevo = string.Join(";", partes.Where((_, i) => !indices.Contains(i)));
        using (var k = Abrir(ambito, true) ?? throw new UnauthorizedAccessException("No se pudo abrir la clave del PATH" + (ambito == "Machine" ? " (requiere administrador)" : "")))
            k.SetValue("Path", nuevo, tipo == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
        AvisarCambioEntorno();
        return new JsonObject
        {
            ["Id"] = $"PATH-{ambito}-{DateTime.Now:yyyyMMddHHmmssfff}", ["Tipo"] = "PathEnv", ["Ambito"] = ambito,
            ["Valor"] = valor, ["Clase"] = tipo.ToString(), ["Quitadas"] = new JsonArray(quitar.Select(q => (JsonNode)JsonValue.Create(q.Entrada)!).ToArray()),
            ["Fecha"] = DateTime.Now.ToString("o"), ["Herramienta"] = Herramienta, ["Motivo"] = "entradas inexistentes o duplicadas",
        };
    }

    public static void RestaurarPath(JsonObject b)
    {
        var ambito = b["Ambito"]!.GetValue<string>();
        var tipo = Enum.TryParse<RegistryValueKind>(b["Clase"]?.GetValue<string>(), out var t) ? t : RegistryValueKind.ExpandString;
        using (var k = Abrir(ambito, true) ?? throw new UnauthorizedAccessException("No se pudo abrir la clave del PATH"))
            k.SetValue("Path", b["Valor"]!.GetValue<string>(), tipo);
        AvisarCambioEntorno();
    }

    public static string Nombre(string ambito) => ambito == "User" ? "usuario" : "sistema";

    /// <summary>WM_SETTINGCHANGE "Environment": las apps que se abran a partir de ahora ven el PATH nuevo.</summary>
    private static void AvisarCambioEntorno() =>
        SendMessageTimeout((IntPtr)0xFFFF, 0x001A, IntPtr.Zero, "Environment", 0x0002, 3000, out _);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    // ------------------------------------------------------------------ desinstaladores huérfanos
    public static (List<Huerfano> Huerfanos, int Programas) Huerfanos()
    {
        var res = new List<Huerfano>();
        var n = 0;
        var fuentes = new (RegistryHive Hive, RegistryView Vista, string Etiqueta)[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, @"HKLM\WOW6432Node"),
            (RegistryHive.CurrentUser, RegistryView.Registry64, "HKCU"),
        };
        foreach (var (hive, vista, etiqueta) in fuentes)
        {
            try
            {
                using var raiz = RegistryKey.OpenBaseKey(hive, vista);
                using var u = raiz.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (u is null) continue;
                foreach (var nombreClave in u.GetSubKeyNames())
                {
                    using var k = u.OpenSubKey(nombreClave);
                    if (k?.GetValue("DisplayName") is not string nombre || nombre.Length == 0) continue;
                    n++;
                    var motivos = new List<string>();
                    if (k.GetValue("InstallLocation") is string loc && loc.Trim('"', ' ').Length > 0)
                    {
                        var l = Environment.ExpandEnvironmentVariables(loc.Trim('"', ' '));
                        if (Path.IsPathRooted(l) && !l.StartsWith(@"\\") && Directory.Exists(Path.GetPathRoot(l)) && !Existe(l))
                            motivos.Add("La carpeta de instalación no existe: " + l);
                    }
                    if (k.GetValue("UninstallString") is string us && us.Length > 0 && !us.Contains("msiexec", StringComparison.OrdinalIgnoreCase)
                        && Ejecutable(us) is { } exe && Path.IsPathRooted(exe) && Directory.Exists(Path.GetPathRoot(exe)) && !File.Exists(exe))
                        motivos.Add("El desinstalador no existe: " + exe);
                    if (motivos.Count > 0)
                        res.Add(new(nombre, k.GetValue("Publisher") as string ?? "", motivos, $@"{etiqueta}\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{nombreClave}"));
                }
            }
            catch { }
        }
        return (res.OrderBy(h => h.Nombre, StringComparer.CurrentCultureIgnoreCase).ToList(), n);
    }

    /// <summary>Ruta del ejecutable de una línea de comandos («"C:\a b\x.exe" /S» o «C:\x\unins000.exe /SILENT»).</summary>
    internal static string? Ejecutable(string cmd)
    {
        cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (cmd.StartsWith('"')) { var f = cmd.IndexOf('"', 1); return f > 1 ? cmd[1..f] : null; }
        var i = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? cmd[..(i + 4)] : cmd.Split(' ')[0];
    }
}
