using System.Management;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public enum NivelHallazgo { Normal, Aviso, Critico }

/// <summary>Un punto de arranque automático (persistencia).</summary>
public sealed class EntradaPersistencia
{
    public string Tipo { get; init; } = "";
    public string Ubicacion { get; init; } = "";
    public string Nombre { get; init; } = "";
    public string Comando { get; init; } = "";
    public string? Ruta { get; init; }
    public string? Empresa { get; set; }
    public string Firma { get; set; } = "";
    public NivelHallazgo Nivel { get; set; }
    public List<string> Marcas { get; } = new();
    public string Explicacion { get; init; } = "";
    /// <summary>Control para deshabilitar (con respaldo); null = solo se puede revisar a mano.</summary>
    public Control? Accion { get; init; }
}

public sealed record ResumenPersistencia(DateTime Fecha, int Total, int Criticos, int Avisos, int SinFirma);

/// <summary>Inventario de persistencia: todo lo que Windows ejecuta automáticamente y dónde se esconde el malware.</summary>
public static class Persistencia
{
    private static readonly string Windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string[] LsaPorDefecto =
        { "msv1_0", "scecli", "kerberos", "schannel", "wdigest", "tspkg", "pku2u", "cloudap", "negoexts", "livessp", "rassfm", "\"\"", "" };

    public static List<EntradaPersistencia> Analizar(IProgress<string>? p = null)
    {
        var r = new List<EntradaPersistencia>();
        p?.Report("Claves Run y RunOnce…"); Probar(() => Run(r));
        p?.Report("Carpetas de Inicio…"); Probar(() => CarpetasInicio(r));
        p?.Report("Servicios automáticos de terceros…"); Probar(() => Servicios(r));
        p?.Report("Tareas programadas…"); Probar(() => Tareas(r));
        p?.Report("Winlogon, IFEO, AppInit_DLLs y LSA…"); Probar(() => Sistema(r));
        p?.Report("Suscripciones de eventos WMI…"); Probar(() => Wmi(r));
        p?.Report("Extensiones de navegador…"); Probar(() => Extensiones(r));
        p?.Report("Registros COM del usuario…"); Probar(() => ComUsuario(r));

        p?.Report("Verificando firmas digitales…");
        foreach (var e in r.Where(e => e.Ruta is not null))
        {
            if (!File.Exists(e.Ruta)) { e.Marcas.Add("Archivo no existe"); e.Firma = "—"; Subir(e, NivelHallazgo.Aviso); continue; }
            e.Firma = Procesos.Firma(e.Ruta!);
            try { var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(e.Ruta!); e.Empresa = string.IsNullOrWhiteSpace(v.CompanyName) ? null : v.CompanyName.Trim(); } catch { }
            var sinFirma = e.Firma.StartsWith("Sin firma") || e.Firma.Contains("NO VÁLIDA") || e.Firma.StartsWith("Firma no válida");
            var temp = e.Ruta!.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase);
            var perfil = e.Ruta.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || e.Ruta.Contains(@"\Users\Public\", StringComparison.OrdinalIgnoreCase);
            if (sinFirma) { e.Marcas.Add("Sin firma"); Subir(e, NivelHallazgo.Aviso); }
            if (temp) { e.Marcas.Add("Temp"); Subir(e, sinFirma ? NivelHallazgo.Critico : NivelHallazgo.Aviso); }
            else if (perfil) e.Marcas.Add("Perfil");
            if (sinFirma && perfil && e.Tipo is "Servicio" or "Tarea") Subir(e, NivelHallazgo.Critico);
        }
        return r.OrderByDescending(e => e.Nivel).ThenBy(e => e.Tipo).ThenBy(e => e.Nombre, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void Probar(Action a) { try { a(); } catch { /* una fuente que falla no detiene el resto */ } }

    private static void Subir(EntradaPersistencia e, NivelHallazgo n) { if (n > e.Nivel) e.Nivel = n; }

    // ------------------------------------------------------------------ Run / RunOnce
    private static void Run(List<EntradaPersistencia> r)
    {
        var fuentes = new (RegistryHive H, string Clave, string? Aprobado, string Pref)[]
        {
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKCU"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKLM"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", "HKLM"),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", null, "HKCU"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", null, "HKLM"),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", null, "HKCU"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", null, "HKLM"),
        };
        foreach (var (h, clave, aprobado, pref) in fuentes)
        {
            using var root = RegistryKey.OpenBaseKey(h, RegistryView.Registry64);
            using var k = root.OpenSubKey(clave);
            if (k is null) continue;
            foreach (var n in k.GetValueNames())
            {
                var cmd = k.GetValue(n) as string ?? "";
                var e = new EntradaPersistencia
                {
                    Tipo = clave.Contains("RunOnce") ? "RunOnce" : clave.Contains("Policies") ? "Run (directiva)" : "Run",
                    Ubicacion = $@"{pref}\{clave}", Nombre = n, Comando = cmd, Ruta = Escaner.ExeDeComando(cmd),
                    Explicacion = clave.Contains("RunOnce")
                        ? "Se ejecuta una sola vez en el próximo inicio de sesión y luego se borra."
                        : "Se ejecuta en cada inicio de sesión.",
                    Accion = aprobado is null ? null : new Control
                    {
                        Id = "PERS-RUN-" + Hash($"{pref}|{clave}|{n}"), Tipo = "Inicio", Path = aprobado, Name = n,
                        Titulo = $"Quitar del inicio: {n}", Categoria = "Persistencia", Porque = cmd
                    }
                };
                if (clave.Contains("Policies")) { e.Marcas.Add("No estándar"); Subir(e, NivelHallazgo.Aviso); }
                r.Add(e);
            }
        }
    }

    // ------------------------------------------------------------------ carpetas de Inicio
    private static void CarpetasInicio(List<EntradaPersistencia> r)
    {
        var carpetas = new (string Dir, string Aprobado)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.Startup), @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"),
        };
        dynamic? shell = null;
        try { shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!); } catch { }
        foreach (var (dir, aprobado) in carpetas)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.GetFiles(dir).Where(f => !f.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)))
            {
                string destino = f;
                if (f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && shell is not null)
                    try { destino = (string)shell.CreateShortcut(f).TargetPath; } catch { }
                r.Add(new EntradaPersistencia
                {
                    Tipo = "Carpeta Inicio", Ubicacion = Escaner.Compactar(dir), Nombre = Path.GetFileName(f),
                    Comando = Escaner.Compactar(destino), Ruta = destino.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? destino : null,
                    Explicacion = "Acceso directo en la carpeta Inicio: se abre en cada inicio de sesión.",
                    Accion = new Control
                    {
                        Id = "PERS-STF-" + Hash(f.ToLowerInvariant()), Tipo = "Inicio", Path = aprobado, Name = Path.GetFileName(f),
                        Titulo = $"Quitar del inicio: {Path.GetFileName(f)}", Categoria = "Persistencia", Porque = destino
                    }
                });
            }
        }
    }

    // ------------------------------------------------------------------ servicios
    private static void Servicios(List<EntradaPersistencia> r)
    {
        foreach (var s in ServiceController.GetServices())
        {
            using (s)
            {
                if (s.StartType != ServiceStartMode.Automatic) continue;
                string imagen;
                using (var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{s.ServiceName}"))
                    imagen = k?.GetValue("ImagePath") as string ?? "";
                var exe = Escaner.ExeDeComando(imagen);
                if (EsDeWindows(exe)) continue;
                r.Add(new EntradaPersistencia
                {
                    Tipo = "Servicio", Ubicacion = $@"HKLM\SYSTEM\CurrentControlSet\Services\{s.ServiceName}",
                    Nombre = $"{s.DisplayName} ({s.ServiceName})", Comando = imagen, Ruta = exe,
                    Explicacion = "Servicio de terceros que arranca automáticamente con Windows, antes de iniciar sesión y normalmente como SYSTEM.",
                    Accion = new Control
                    {
                        Id = "PERS-SVC-" + Hash(s.ServiceName), Tipo = "Servicio", Servicio = s.ServiceName, Inicio = "Disabled",
                        Titulo = $"Deshabilitar servicio {s.ServiceName}", Categoria = "Persistencia", Porque = imagen
                    }
                });
            }
        }
    }

    private static bool EsDeWindows(string exe)
    {
        if (string.IsNullOrEmpty(exe) || !exe.StartsWith(Windir, StringComparison.OrdinalIgnoreCase)) return false;
        try { var c = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).CompanyName; return c?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ?? true; }
        catch { return true; }
    }

    // ------------------------------------------------------------------ tareas programadas
    private static void Tareas(List<EntradaPersistencia> r)
    {
        dynamic svc = Motor.ConectarTareas();
        void Recorrer(dynamic carpeta)
        {
            try
            {
                foreach (dynamic t in carpeta.GetTasks(1))
                {
                    string ruta = t.Path;
                    if (ruta.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
                    if ((int)t.State == 1) continue; // deshabilitada
                    string exe = "", args = "";
                    try
                    {
                        foreach (dynamic a in t.Definition.Actions)
                            if ((int)a.Type == 0) { exe = Environment.ExpandEnvironmentVariables(((string)a.Path).Trim('"')); args = (string)(a.Arguments ?? ""); break; }
                    }
                    catch { }
                    if (exe.Length == 0) continue;
                    r.Add(new EntradaPersistencia
                    {
                        Tipo = "Tarea", Ubicacion = ruta, Nombre = Regex.Replace(ruta.TrimStart('\\'), @"S-1-5-21-[\d-]+", "S-1-5-21-…"),
                        Comando = $"{exe} {args}".Trim(), Ruta = exe,
                        Explicacion = "Tarea programada de terceros: se ejecuta según sus desencadenadores (inicio, inicio de sesión, horario…).",
                        Accion = new Control
                        {
                            Id = "PERS-TSK-" + Hash(ruta), Tipo = "Tarea", Tarea = ruta.Replace("[", "?").Replace("]", "?"),
                            Titulo = $"Deshabilitar tarea {ruta}", Categoria = "Persistencia", Porque = exe
                        }
                    });
                }
            }
            catch { }
            try { foreach (dynamic sub in carpeta.GetFolders(0)) Recorrer(sub); } catch { }
        }
        Recorrer(svc.GetFolder("\\"));
    }

    // ------------------------------------------------------------------ Winlogon, IFEO, AppInit, LSA
    private static void Sistema(List<EntradaPersistencia> r)
    {
        using var lm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var cu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);

        // Winlogon
        using (var w = lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"))
        {
            var shell = w?.GetValue("Shell") as string ?? "explorer.exe";
            var userinit = w?.GetValue("Userinit") as string ?? "";
            var shellOk = shell.Trim().Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);
            var uiOk = Regex.IsMatch(userinit.Trim(), @"^[A-Z]:\\Windows\\system32\\userinit\.exe,?$", RegexOptions.IgnoreCase);
            r.Add(Critica("Winlogon", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell", shell, !shellOk,
                "Programa que Windows abre como escritorio. Debe ser exactamente «explorer.exe»; cualquier añadido se ejecuta en cada inicio de sesión."));
            r.Add(Critica("Winlogon", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Userinit", userinit, !uiOk,
                "Debe ser «C:\\Windows\\system32\\userinit.exe,». Lo que se añada tras la coma se ejecuta al iniciar sesión."));
        }
        using (var w = cu.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Winlogon"))
            if (w?.GetValue("Shell") is string s && s.Length > 0)
                r.Add(Critica("Winlogon", @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell (usuario)", s, true,
                    "Reemplazo del escritorio solo para tu usuario: no debería existir."));

        // IFEO: Debugger y SilentProcessExit
        using (var ifeo = lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options"))
            if (ifeo is not null)
                foreach (var app in ifeo.GetSubKeyNames())
                {
                    using var k = ifeo.OpenSubKey(app);
                    if (k?.GetValue("Debugger") is string dbg && dbg.Length > 0)
                        r.Add(Critica("IFEO (Debugger)", $@"HKLM\...\Image File Execution Options\{app}", app, dbg, true,
                            $"Cada vez que se abre {app}, Windows ejecuta en su lugar este programa. Lo usan algunas herramientas (p. ej. Process Explorer) pero también malware para secuestrar programas."));
                }
        using (var spe = lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SilentProcessExit"))
            if (spe is not null)
                foreach (var app in spe.GetSubKeyNames())
                {
                    using var k = spe.OpenSubKey(app);
                    if (k?.GetValue("MonitorProcess") is string mon && mon.Length > 0)
                        r.Add(Critica("IFEO (SilentProcessExit)", $@"HKLM\...\SilentProcessExit\{app}", app, mon, true,
                            $"Ejecuta este programa cada vez que {app} termina. Técnica de persistencia poco común y casi siempre maliciosa."));
                }

        // AppInit_DLLs
        foreach (var clave in new[] { @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows", @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Windows" })
        {
            using var k = lm.OpenSubKey(clave);
            var dlls = k?.GetValue("AppInit_DLLs") as string ?? "";
            var activo = k?.GetValue("LoadAppInit_DLLs") is int i && i == 1;
            if (dlls.Trim().Length > 0)
                r.Add(Critica("AppInit_DLLs", @"HKLM\" + clave, "AppInit_DLLs", dlls, activo,
                    "DLL que se inyectan en todo proceso que cargue user32.dll. " + (activo ? "ESTÁ ACTIVO." : "Está inactivo (LoadAppInit_DLLs=0).")));
        }

        // LSA
        using (var lsa = lm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Lsa"))
            foreach (var v in new[] { "Authentication Packages", "Notification Packages", "Security Packages" })
            {
                if (lsa?.GetValue(v) is not string[] paquetes) continue;
                foreach (var pkg in paquetes.Where(x => !LsaPorDefecto.Contains(x.Trim(), StringComparer.OrdinalIgnoreCase)))
                    r.Add(Critica("LSA", @"HKLM\SYSTEM\CurrentControlSet\Control\Lsa", $"{v}: {pkg}", pkg, true,
                        "Paquete cargado en LSASS (el proceso que guarda tus credenciales). Uno desconocido puede robar contraseñas."));
            }
    }

    private static EntradaPersistencia Critica(string tipo, string ubic, string nombre, string valor, bool sospechoso, string expl)
    {
        var e = new EntradaPersistencia
        {
            Tipo = tipo, Ubicacion = ubic, Nombre = nombre, Comando = valor, Explicacion = expl,
            Ruta = valor.Contains(".exe", StringComparison.OrdinalIgnoreCase) ? Escaner.ExeDeComando(valor.Split(',').Last(x => x.Trim().Length > 0).Trim()) : null
        };
        if (sospechoso) { e.Marcas.Add("No estándar"); Subir(e, NivelHallazgo.Critico); }
        return e;
    }

    // ------------------------------------------------------------------ WMI
    private static void Wmi(List<EntradaPersistencia> r)
    {
        using var s = new ManagementObjectSearcher(@"root\subscription", "SELECT * FROM __EventConsumer");
        foreach (ManagementObject o in s.Get())
        {
            var clase = o.ClassPath.ClassName;
            var nombre = o["Name"]?.ToString() ?? "?";
            var cmd = clase switch
            {
                "CommandLineEventConsumer" => $"{o["ExecutablePath"]} {o["CommandLineTemplate"]}".Trim(),
                "ActiveScriptEventConsumer" => $"[{o["ScriptingEngine"]}] {(o["ScriptText"]?.ToString() ?? o["ScriptFileName"]?.ToString())}",
                _ => clase
            };
            var peligroso = clase is "CommandLineEventConsumer" or "ActiveScriptEventConsumer";
            var e = new EntradaPersistencia
            {
                Tipo = "WMI", Ubicacion = @"root\subscription", Nombre = $"{nombre} ({clase})", Comando = cmd,
                Explicacion = peligroso
                    ? "Suscripción de eventos WMI que ejecuta comandos o scripts automáticamente. Técnica de persistencia «sin archivos» muy usada por malware; las apps legítimas casi nunca la usan."
                    : "Consumidor de eventos WMI que solo escribe registros (normal en Windows)."
            };
            if (peligroso) { e.Marcas.Add("Ejecuta código"); Subir(e, NivelHallazgo.Critico); }
            r.Add(e);
        }
    }

    // ------------------------------------------------------------------ extensiones de navegador
    private static void Extensiones(List<EntradaPersistencia> r)
    {
        var la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var ra = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var navegadores = new (string Nombre, string Datos)[]
        {
            ("Chrome", Path.Combine(la, @"Google\Chrome\User Data")),
            ("Edge", Path.Combine(la, @"Microsoft\Edge\User Data")),
            ("Brave", Path.Combine(la, @"BraveSoftware\Brave-Browser\User Data")),
            ("Opera GX", Path.Combine(ra, @"Opera Software\Opera GX Stable")),
        };
        var riesgo = new[] { "<all_urls>", "*://*/*", "http://*/*", "https://*/*", "webRequest", "nativeMessaging", "debugger", "proxy", "cookies", "history" };
        foreach (var (nav, datos) in navegadores)
        {
            if (!Directory.Exists(datos)) continue;
            var perfiles = Directory.GetDirectories(datos).Where(d => File.Exists(Path.Combine(d, "Preferences")) || Directory.Exists(Path.Combine(d, "Extensions"))).ToList();
            if (Directory.Exists(Path.Combine(datos, "Extensions"))) perfiles.Add(datos);
            foreach (var perfil in perfiles.Distinct())
            {
                var ext = Path.Combine(perfil, "Extensions");
                if (!Directory.Exists(ext)) continue;
                foreach (var idDir in Directory.GetDirectories(ext))
                {
                    var ver = Directory.GetDirectories(idDir).OrderByDescending(x => x).FirstOrDefault();
                    var man = ver is null ? null : Path.Combine(ver, "manifest.json");
                    if (man is null || !File.Exists(man)) continue;
                    try
                    {
                        var j = JsonNode.Parse(File.ReadAllText(man))!;
                        var nombre = Localizar(j["name"]?.GetValue<string>() ?? Path.GetFileName(idDir), ver!, j["default_locale"]?.GetValue<string>());
                        var permisos = (j["permissions"] as JsonArray ?? new JsonArray()).Concat(j["host_permissions"] as JsonArray ?? new JsonArray())
                            .Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
                        var peligrosos = permisos.Where(pm => riesgo.Contains(pm)).ToList();
                        var e = new EntradaPersistencia
                        {
                            Tipo = "Extensión", Ubicacion = $"{nav} · {Path.GetFileName(perfil)}", Nombre = nombre,
                            Comando = $"{Path.GetFileName(idDir)} v{Path.GetFileName(ver)} · permisos: {(permisos.Count == 0 ? "ninguno" : string.Join(", ", permisos.Take(12)))}",
                            Explicacion = $"Extensión de {nav}: se carga con el navegador y puede leer las páginas que visitas según sus permisos. Para quitarla usa la página de extensiones del navegador."
                        };
                        if (peligrosos.Count > 0) { e.Marcas.Add("Acceso amplio"); Subir(e, NivelHallazgo.Aviso); }
                        r.Add(e);
                    }
                    catch { }
                }
            }
        }
    }

    private static string Localizar(string nombre, string dir, string? locale)
    {
        var m = Regex.Match(nombre, "^__MSG_(.+)__$");
        if (!m.Success) return nombre;
        foreach (var loc in new[] { "es", "es_419", locale ?? "en", "en", "en_US" })
        {
            var f = Path.Combine(dir, "_locales", loc, "messages.json");
            if (!File.Exists(f)) continue;
            try
            {
                var j = JsonNode.Parse(File.ReadAllText(f))!.AsObject();
                var kv = j.FirstOrDefault(x => x.Key.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
                if (kv.Value?["message"]?.GetValue<string>() is { } s) return s;
            }
            catch { }
        }
        return nombre;
    }

    // ------------------------------------------------------------------ COM de usuario (posible secuestro)
    private static void ComUsuario(List<EntradaPersistencia> r)
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\CLSID");
        if (k is null) return;
        foreach (var clsid in k.GetSubKeyNames())
        {
            using var s = k.OpenSubKey($@"{clsid}\InprocServer32");
            if (s?.GetValue("") is not string dll || dll.Length == 0) continue;
            var ruta = Environment.ExpandEnvironmentVariables(dll.Trim('"'));
            // Solo interesa si sustituye un CLSID del sistema por una DLL DISTINTA (eso es el "secuestro").
            // Si apunta a la misma DLL (p. ej. Java registra miles así) es inofensivo.
            using var sis = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{clsid}\InprocServer32");
            var dllSistema = sis?.GetValue("") is string ds ? Environment.ExpandEnvironmentVariables(ds.Trim('"')) : null;
            var pisa = dllSistema is not null && !string.Equals(Path.GetFullPath(dllSistema), Path.GetFullPath(ruta), StringComparison.OrdinalIgnoreCase)
                       && !string.Equals(Path.GetFileName(dllSistema), Path.GetFileName(ruta), StringComparison.OrdinalIgnoreCase);
            if (!pisa && !ruta.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase)) continue;
            var e = new EntradaPersistencia
            {
                Tipo = "COM de usuario", Ubicacion = $@"HKCU\Software\Classes\CLSID\{clsid}", Nombre = clsid, Comando = ruta, Ruta = ruta,
                Explicacion = pisa
                    ? "Registro COM en tu usuario que sustituye a uno del sistema: cualquier programa que use ese componente cargará esta DLL. Lo hacen algunas apps (p. ej. OneDrive) y también malware («COM hijacking»)."
                    : "DLL COM registrada desde una carpeta temporal."
            };
            if (pisa) { e.Marcas.Add("Sustituye COM del sistema"); Subir(e, NivelHallazgo.Aviso); }
            r.Add(e);
        }
    }

    // ------------------------------------------------------------------ resumen persistido (para la tarjeta)
    private static string RutaResumen => Path.Combine(DesTelemetria.Contexto.Escaneo, "persistencia.json");

    public static ResumenPersistencia Resumir(List<EntradaPersistencia> l) =>
        new(DateTime.Now, l.Count, l.Count(e => e.Nivel == NivelHallazgo.Critico), l.Count(e => e.Nivel == NivelHallazgo.Aviso),
            l.Count(e => e.Marcas.Contains("Sin firma")));

    public static void GuardarResumen(ResumenPersistencia r)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RutaResumen)!);
        File.WriteAllText(RutaResumen, JsonSerializer.Serialize(r));
    }

    public static ResumenPersistencia? LeerResumen()
    {
        try { return File.Exists(RutaResumen) ? JsonSerializer.Deserialize<ResumenPersistencia>(File.ReadAllText(RutaResumen)) : null; }
        catch { return null; }
    }

    private static string Hash(string s) =>
        Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..8];
}
