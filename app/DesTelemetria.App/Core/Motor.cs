using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.ServiceProcess;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

/// <summary>
/// Motor nativo: lee el estado, aplica y revierte cada control.
/// Los respaldos tienen el mismo formato JSON que Aplicar.ps1, así Revertir.ps1 puede deshacer cambios hechos desde la app y viceversa.
/// </summary>
public sealed class Motor
{
    // ---------------------------------------------------------------- instantánea por análisis
    private List<(string Path, string Estado)> _tareas = new();
    private HashSet<string> _reglasActivas = new(StringComparer.OrdinalIgnoreCase);

    public void PrepararInstantanea()
    {
        _tareas = EnumerarTareas();
        _reglasActivas = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            dynamic pol = CrearCom("HNetCfg.FwPolicy2");
            foreach (dynamic r in pol.Rules)
                if ((bool)r.Enabled) _reglasActivas.Add((string)r.Name);
        }
        catch { /* sin acceso al firewall: se reportará como error en el control */ }
    }

    public static bool EsAdmin()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    // ---------------------------------------------------------------- estado
    public ResultadoEstado Evaluar(Control c)
    {
        try
        {
            if (!string.IsNullOrEmpty(c.RequiereRuta) && !ExisteRuta(c.RequiereRuta))
                return new(Estado.NA, "App no instalada", "");

            ResultadoEstado r = c.Tipo switch
            {
                "Reg" => EvaluarReg(c),
                "Servicio" => EvaluarServicio(c),
                "Tarea" => EvaluarTarea(c),
                "Env" => EvaluarEnv(c),
                "Firewall" or "FirewallPrograma" => _reglasActivas.Contains(c.Regla!)
                    ? new(Estado.OK, "Existe", "Regla de bloqueo activa")
                    : new(Estado.EXPUESTO, "No existe", "Regla de bloqueo activa"),
                "EventLog" => EvaluarLog(c),
                "Inicio" => EvaluarInicio(c),
                "Texto" => EvaluarTexto(c),
                _ => new(Estado.REVISAR, "-", "-")
            };
            if (c.Nivel == "Manual" && r.Estado == Estado.EXPUESTO) r = r with { Estado = Estado.REVISAR };
            return r;
        }
        catch (Exception ex)
        {
            return new(Estado.ERROR, "Error: " + ex.Message, "");
        }
    }

    private static ResultadoEstado EvaluarReg(Control c)
    {
        var (existe, valor, _) = LeerReg(c.Path!, c.Name!);
        var actual = existe ? Convert.ToString(valor) ?? "" : "<no definido>";
        var ok = existe && actual == c.ValorTexto;
        return new(ok ? Estado.OK : Estado.EXPUESTO, actual, c.ValorTexto);
    }

    private static ResultadoEstado EvaluarServicio(Control c)
    {
        using var s = BuscarServicio(c.Servicio!);
        if (s is null) return new(Estado.NA, "Servicio no existe", c.Inicio ?? "Disabled");
        var inicio = s.StartType.ToString();
        return new(inicio == c.Inicio ? Estado.OK : Estado.EXPUESTO, $"{inicio} / {s.Status}", c.Inicio ?? "Disabled");
    }

    private ResultadoEstado EvaluarTarea(Control c)
    {
        var rx = Comodin(c.Tarea!);
        var t = _tareas.Where(x => rx.IsMatch(x.Path)).ToList();
        if (t.Count == 0) return new(Estado.NA, "Tarea no existe", "Disabled");
        var activas = t.Count(x => x.Estado != "Disabled");
        return new(activas == 0 ? Estado.OK : Estado.EXPUESTO, $"{activas} de {t.Count} activas", "Disabled");
    }

    private static ResultadoEstado EvaluarEnv(Control c)
    {
        var v = Environment.GetEnvironmentVariable(c.Variable!, EnvironmentVariableTarget.User)
                ?? Environment.GetEnvironmentVariable(c.Variable!, EnvironmentVariableTarget.Machine);
        return new(v == c.ValorTexto ? Estado.OK : Estado.EXPUESTO, v ?? "<no definido>", c.ValorTexto);
    }

    private static ResultadoEstado EvaluarLog(Control c)
    {
        EventLogConfiguration cfg;
        try { cfg = new EventLogConfiguration(c.Log!); }
        catch (EventLogNotFoundException) { return new(Estado.NA, "Registro no existe", "Deshabilitado"); }
        using (cfg)
        {
            if (!cfg.IsEnabled) return new(Estado.OK, "Deshabilitado", "Deshabilitado");
            long? n = null;
            try { n = EventLogSession.GlobalSession.GetLogInformation(c.Log!, PathType.LogName).RecordCount; } catch { }
            return new(Estado.EXPUESTO, n is null ? "Habilitado" : $"Habilitado ({n} eventos)", "Deshabilitado");
        }
    }

    // StartupApproved: primer byte impar (0x03) = deshabilitado en el inicio, como lo hace el Administrador de tareas.
    private static ResultadoEstado EvaluarInicio(Control c)
    {
        var (existe, valor, _) = LeerReg(c.Path!, c.Name!);
        var deshab = existe && valor is byte[] { Length: > 0 } b && (b[0] & 1) == 1;
        return new(deshab ? Estado.OK : Estado.EXPUESTO, deshab ? "Deshabilitado en el inicio" : "Arranca con Windows", "Deshabilitado en el inicio");
    }

    private static ResultadoEstado EvaluarTexto(Control c)
    {
        var f = Environment.ExpandEnvironmentVariables(c.Archivo!);
        if (!File.Exists(f)) return new(Estado.NA, "Archivo no existe", c.ValorTexto);
        var m = Regex.Match(File.ReadAllText(f), PatronClave(c.Clave!));
        var actual = m.Success ? m.Groups[2].Value.Trim() : "<no definido>";
        return new(m.Success && actual == c.ValorTexto ? Estado.OK : Estado.EXPUESTO, actual, c.ValorTexto);
    }

    public static string AccionTexto(Control c) => c.Tipo switch
    {
        "Reg" => $"Registro: {c.Path}\\{c.Name} = {c.ValorTexto} ({c.TipoValor})",
        "Servicio" => $"Servicio '{c.Servicio}': inicio = {c.Inicio} y detenerlo",
        "Tarea" => $"Deshabilitar tarea(s): {c.Tarea}",
        "Env" => $"Variable de entorno de usuario {c.Variable}={c.ValorTexto}",
        "Firewall" => $"Firewall: bloquear salida del servicio {c.ServicioFw} (regla {c.Regla})",
        "EventLog" => $"wevtutil sl \"{c.Log}\" /e:false",
        "FirewallPrograma" => $"Firewall: bloquear toda conexión saliente de {c.Programa}",
        "Inicio" => $"Quitar del inicio de Windows (igual que el Administrador de tareas): {c.Name}",
        "Texto" => $"En {c.Archivo}: \"{c.Clave}\": {c.ValorTexto}",
        _ => "Acción manual (ver nota)"
    };

    // ---------------------------------------------------------------- aplicar
    /// <summary>Aplica el control y devuelve el registro de respaldo del estado previo.</summary>
    public JsonObject Aplicar(Control c)
    {
        var b = new JsonObject { ["Id"] = c.Id, ["Tipo"] = c.Tipo };
        switch (c.Tipo)
        {
            case "Reg":
            {
                var (existe, valor, tipo) = LeerReg(c.Path!, c.Name!);
                b["Path"] = c.Path; b["Name"] = c.Name; b["Existia"] = existe;
                b["Valor"] = valor switch
                {
                    null => null,
                    int i => JsonValue.Create(i),
                    long l => JsonValue.Create(l),
                    string s => JsonValue.Create(s),
                    string[] a => new JsonArray(a.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                    _ => JsonValue.Create(valor.ToString())
                };
                b["TipoValor"] = existe ? tipo.ToString() : null;
                var kind = Enum.Parse<RegistryValueKind>(c.TipoValor ?? "DWord", true);
                EscribirReg(c.Path!, c.Name!, kind == RegistryValueKind.DWord ? int.Parse(c.ValorTexto) : c.ValorTexto, kind);
                break;
            }
            case "Servicio":
            {
                var key = $@"HKLM:\SYSTEM\CurrentControlSet\Services\{c.Servicio}";
                var (_, start, _) = LeerReg(key, "Start");
                b["Servicio"] = c.Servicio; b["Start"] = start is int si ? si : null;
                using (var s = BuscarServicio(c.Servicio!))
                {
                    b["EstabaCorriendo"] = s?.Status == ServiceControllerStatus.Running;
                    if (s is { Status: ServiceControllerStatus.Running })
                    {
                        try { s.Stop(); s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15)); } catch { /* se deshabilita igual */ }
                    }
                }
                EscribirReg(key, "Start", 4, RegistryValueKind.DWord);
                break;
            }
            case "Tarea":
            {
                var rx = Comodin(c.Tarea!);
                var lista = new JsonArray();
                dynamic svc = ConectarTareas();
                foreach (var t in EnumerarTareas().Where(x => rx.IsMatch(x.Path)))
                {
                    var (carpeta, nombre) = PartirRuta(t.Path);
                    lista.Add(new JsonObject { ["TaskPath"] = carpeta, ["TaskName"] = nombre, ["Estado"] = t.Estado });
                    if (t.Estado != "Disabled") ObtenerTarea(svc, carpeta, nombre).Enabled = false;
                }
                b["Tareas"] = lista;
                break;
            }
            case "Env":
                b["Variable"] = c.Variable;
                b["Valor"] = Environment.GetEnvironmentVariable(c.Variable!, EnvironmentVariableTarget.User);
                Environment.SetEnvironmentVariable(c.Variable!, c.ValorTexto, EnvironmentVariableTarget.User);
                break;
            case "Firewall":
            case "FirewallPrograma":
            {
                b["Regla"] = c.Regla;
                dynamic pol = CrearCom("HNetCfg.FwPolicy2");
                dynamic? existente = null;
                foreach (dynamic r in pol.Rules) if ((string)r.Name == c.Regla) { existente = r; break; }
                if (existente is null)
                {
                    dynamic rule = CrearCom("HNetCfg.FWRule");
                    rule.Name = c.Regla;
                    if (c.Tipo == "FirewallPrograma")
                    {
                        rule.Description = $"des-telemetria: bloquear salida de {c.Programa}";
                        rule.ApplicationName = Environment.ExpandEnvironmentVariables(c.Programa!);
                    }
                    else
                    {
                        rule.Description = $"des-telemetria: bloquear salida de {c.ServicioFw}";
                        rule.ApplicationName = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\svchost.exe");
                        rule.ServiceName = c.ServicioFw;
                    }
                    rule.Direction = 2;          // salida
                    rule.Action = 0;             // bloquear
                    rule.Profiles = 0x7FFFFFFF;  // todos
                    rule.Enabled = true;
                    pol.Rules.Add(rule);
                    b["Creada"] = true;
                }
                else { existente.Enabled = true; b["Creada"] = false; }
                break;
            }
            case "EventLog":
            {
                using var cfg = new EventLogConfiguration(c.Log!);
                b["Log"] = c.Log; b["Habilitado"] = cfg.IsEnabled;
                cfg.IsEnabled = false; cfg.SaveChanges();
                break;
            }
            case "Inicio":
            {
                var (existe, valor, _) = LeerReg(c.Path!, c.Name!);
                b["Path"] = c.Path; b["Name"] = c.Name; b["Existia"] = existe;
                b["Valor"] = valor is byte[] prev ? Convert.ToBase64String(prev) : null;
                var nuevo = new byte[12];
                nuevo[0] = 0x03;
                BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(nuevo, 4);
                EscribirReg(c.Path!, c.Name!, nuevo, RegistryValueKind.Binary);
                break;
            }
            case "Texto":
            {
                var f = Environment.ExpandEnvironmentVariables(c.Archivo!);
                var txt = File.ReadAllText(f);
                b["Archivo"] = f; b["Contenido"] = txt;
                var patron = PatronClave(c.Clave!);
                string nuevo;
                if (Regex.IsMatch(txt, patron))
                    nuevo = Regex.Replace(txt, patron, m => m.Groups[1].Value + c.ValorTexto);
                else
                {
                    var i = txt.IndexOf('{');
                    if (i < 0) throw new InvalidDataException("No es un JSON válido: " + f);
                    var resto = txt[(i + 1)..];
                    var coma = resto.TrimStart().StartsWith('}') ? "" : ",";
                    nuevo = txt[..(i + 1)] + $"\r\n    \"{c.Clave}\": {c.ValorTexto}{coma}" + resto;
                }
                File.WriteAllText(f, nuevo, new UTF8Encoding(false));
                break;
            }
            default:
                throw new InvalidOperationException("Este control es manual.");
        }
        return b;
    }

    // ---------------------------------------------------------------- revertir
    public void Revertir(JsonObject b)
    {
        string S(string k) => b[k]?.GetValue<string>() ?? "";
        bool B(string k) => b[k] is JsonValue v && v.TryGetValue<bool>(out var x) && x;

        switch (S("Tipo"))
        {
            case "Reg":
                if (B("Existia"))
                {
                    var kind = Enum.Parse<RegistryValueKind>(b["TipoValor"]?.GetValue<string>() ?? "DWord", true);
                    object val = kind switch
                    {
                        RegistryValueKind.DWord => b["Valor"]!.GetValue<int>(),
                        RegistryValueKind.QWord => b["Valor"]!.GetValue<long>(),
                        RegistryValueKind.MultiString => b["Valor"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray(),
                        _ => b["Valor"]!.ToString()
                    };
                    EscribirReg(S("Path"), S("Name"), val, kind);
                }
                else BorrarReg(S("Path"), S("Name"));
                break;
            case "Servicio":
                if (b["Start"] is JsonValue sv && sv.TryGetValue<int>(out var start))
                    EscribirReg($@"HKLM:\SYSTEM\CurrentControlSet\Services\{S("Servicio")}", "Start", start, RegistryValueKind.DWord);
                if (B("EstabaCorriendo"))
                    try { using var s = BuscarServicio(S("Servicio")); s?.Start(); } catch { }
                break;
            case "Tarea":
            {
                dynamic svc = ConectarTareas();
                var tareas = b["Tareas"] switch { JsonArray a => a, JsonObject o => new JsonArray(o.DeepClone()), _ => new JsonArray() };
                foreach (var t in tareas)
                    if (t!["Estado"]?.GetValue<string>() != "Disabled")
                        ObtenerTarea(svc, t["TaskPath"]!.GetValue<string>(), t["TaskName"]!.GetValue<string>()).Enabled = true;
                break;
            }
            case "Env":
                Environment.SetEnvironmentVariable(S("Variable"), b["Valor"]?.GetValue<string>(), EnvironmentVariableTarget.User);
                break;
            case "PathEnv":
                AccesosRutas.RestaurarPath(b);
                break;
            case "Cuarentena":
                Remediacion.RestaurarCuarentena(b);
                break;
            case "Eliminado":
                throw new InvalidOperationException("Se eliminó definitivamente: no se puede restaurar.");
            case "Defender":
                throw new InvalidOperationException("Lo retiró Defender: se recupera en Seguridad de Windows › Historial de protección.");
            case "Inicio":
                if (B("Existia") && b["Valor"] is JsonValue iv && iv.TryGetValue<string>(out var b64))
                    EscribirReg(S("Path"), S("Name"), Convert.FromBase64String(b64), RegistryValueKind.Binary);
                else BorrarReg(S("Path"), S("Name"));
                break;
            case "Firewall":
            case "FirewallPrograma":
                if (B("Creada")) { dynamic pol = CrearCom("HNetCfg.FwPolicy2"); pol.Rules.Remove(S("Regla")); }
                break;
            case "EventLog":
                if (B("Habilitado")) { using var cfg = new EventLogConfiguration(S("Log")); cfg.IsEnabled = true; cfg.SaveChanges(); }
                break;
            case "Texto":
                File.WriteAllText(S("Archivo"), S("Contenido"), new UTF8Encoding(false));
                break;
            // Herramientas de espacio y enlaces (operaciones de archivo recuperables).
            case "Archivo":
                ArchivosSeguro.RestaurarDePapelera(S("Original"), DateTime.TryParse(S("Fecha"), out var f) ? f : DateTime.MinValue);
                break;
            case "Enlace":
                ArchivosSeguro.RecrearEnlace(b);
                break;
        }
    }

    public static void CrearPuntoRestauracion()
    {
        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -Command \"Checkpoint-Computer -Description 'des-telemetria (app)' -RestorePointType MODIFY_SETTINGS\"")
        { CreateNoWindow = true, UseShellExecute = false };
        using var p = Process.Start(psi);
        p?.WaitForExit(120_000);
    }

    // ---------------------------------------------------------------- utilidades
    private static string PatronClave(string clave) => "(\"" + Regex.Escape(clave) + "\"\\s*:\\s*)([^,\\r\\n}]+)";

    internal static Regex Comodin(string patron) =>
        new("^" + Regex.Escape(patron).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);

    private static (RegistryKey root, string sub) Raiz(string ruta)
    {
        var i = ruta.IndexOf(":\\", StringComparison.Ordinal);
        var hive = ruta[..i].ToUpperInvariant();
        var sub = ruta[(i + 2)..];
        var root = hive switch
        {
            "HKLM" => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
            "HKCU" => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
            _ => throw new ArgumentException("Colmena no soportada: " + hive)
        };
        return (root, sub);
    }

    private static bool ExisteRuta(string ruta)
    {
        if (!ruta.StartsWith("HK", StringComparison.OrdinalIgnoreCase)) return File.Exists(ruta) || Directory.Exists(ruta);
        var (root, sub) = Raiz(ruta);
        using (root) using (var k = root.OpenSubKey(sub)) return k is not null;
    }

    private static (bool existe, object? valor, RegistryValueKind tipo) LeerReg(string ruta, string nombre)
    {
        var (root, sub) = Raiz(ruta);
        using (root)
        using (var k = root.OpenSubKey(sub))
        {
            if (k is null || !k.GetValueNames().Contains(nombre, StringComparer.OrdinalIgnoreCase)) return (false, null, RegistryValueKind.Unknown);
            return (true, k.GetValue(nombre, null, RegistryValueOptions.DoNotExpandEnvironmentNames), k.GetValueKind(nombre));
        }
    }

    private static void EscribirReg(string ruta, string nombre, object valor, RegistryValueKind tipo)
    {
        var (root, sub) = Raiz(ruta);
        using (root) using (var k = root.CreateSubKey(sub, true)) k.SetValue(nombre, valor, tipo);
    }

    private static void BorrarReg(string ruta, string nombre)
    {
        var (root, sub) = Raiz(ruta);
        using (root) using (var k = root.OpenSubKey(sub, true)) k?.DeleteValue(nombre, false);
    }

    private static ServiceController? BuscarServicio(string nombre)
    {
        try { var s = new ServiceController(nombre); _ = s.Status; return s; }
        catch (InvalidOperationException) { return null; }
    }

    private static dynamic CrearCom(string progId) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(progId, true)!)!;

    internal static dynamic ConectarTareas()
    {
        dynamic svc = CrearCom("Schedule.Service");
        svc.Connect();
        return svc;
    }

    private static readonly string[] EstadosTarea = { "Unknown", "Disabled", "Queued", "Ready", "Running" };

    internal static List<(string Path, string Estado)> EnumerarTareas()
    {
        var res = new List<(string, string)>();
        dynamic svc = ConectarTareas();
        void Recorrer(dynamic carpeta)
        {
            try
            {
                foreach (dynamic t in carpeta.GetTasks(1)) // 1 = incluir ocultas
                {
                    int st = (int)t.State;
                    res.Add(((string)t.Path, st >= 0 && st < EstadosTarea.Length ? EstadosTarea[st] : "Unknown"));
                }
            }
            catch { /* carpeta sin permiso de lectura */ }
            try { foreach (dynamic sub in carpeta.GetFolders(0)) Recorrer(sub); } catch { }
        }
        Recorrer(svc.GetFolder("\\"));
        return res;
    }

    private static (string carpeta, string nombre) PartirRuta(string ruta)
    {
        var i = ruta.LastIndexOf('\\');
        return (ruta[..(i + 1)], ruta[(i + 1)..]);
    }

    private static dynamic ObtenerTarea(dynamic svc, string carpeta, string nombre)
    {
        var c = carpeta.Length > 1 ? carpeta.TrimEnd('\\') : "\\";
        return svc.GetFolder(c).GetTask(nombre);
    }
}
