using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.ServiceProcess;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

/// <summary>
/// Native engine: reads the state of each control, applies it and reverts it.
/// Backups use the same JSON format as Apply.ps1, so Revert.ps1 can undo changes made from the app and vice versa.
/// </summary>
public sealed class Engine
{
    // ---------------------------------------------------------------- snapshot per analysis
    private List<(string Path, string State)> _tasks = new();
    private HashSet<string> _activeRules = new(StringComparer.OrdinalIgnoreCase);

    public void PrepareSnapshot()
    {
        _tasks = ListTasks();
        _activeRules = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            dynamic pol = CreateCom("HNetCfg.FwPolicy2");
            foreach (dynamic r in pol.Rules)
                if ((bool)r.Enabled) _activeRules.Add((string)r.Name);
        }
        catch { /* no firewall access: reported as an error on the control */ }
    }

    public static bool IsAdmin()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    // ---------------------------------------------------------------- state
    public StatusResult Evaluate(Control c)
    {
        try
        {
            if (!string.IsNullOrEmpty(c.RequiresPath) && !PathExists(c.RequiresPath))
                return new(Status.NA, T("App not installed"), "");

            StatusResult r = c.Type switch
            {
                "Reg" => EvaluateReg(c),
                "Service" => EvaluateService(c),
                "Task" => EvaluateTask(c),
                "Env" => EvaluateEnv(c),
                "Firewall" or "FirewallProgram" => _activeRules.Contains(c.Rule!)
                    ? new(Status.OK, T("Exists"), T("Block rule active"))
                    : new(Status.EXPOSED, T("Does not exist"), T("Block rule active")),
                "EventLog" => EvaluateLog(c),
                "Startup" => EvaluateStartup(c),
                "Text" => EvaluateText(c),
                _ => new(Status.REVIEW, "-", "-")
            };
            if (c.Level == "Manual" && r.Status == Status.EXPOSED) r = r with { Status = Status.REVIEW };
            return r;
        }
        catch (Exception ex)
        {
            return new(Status.ERROR, T("Error: {0}", ex.Message), "");
        }
    }

    private static StatusResult EvaluateReg(Control c)
    {
        var (exists, value, _) = ReadReg(c.Path!, c.Name!);
        var current = exists ? Convert.ToString(value) ?? "" : T("<not set>");
        var ok = exists && current == c.ValueText;
        return new(ok ? Status.OK : Status.EXPOSED, current, c.ValueText);
    }

    private static StatusResult EvaluateService(Control c)
    {
        using var s = FindService(c.Service!);
        if (s is null) return new(Status.NA, T("Service does not exist"), c.StartType ?? "Disabled");
        var start = s.StartType.ToString();
        return new(start == c.StartType ? Status.OK : Status.EXPOSED, $"{start} / {s.Status}", c.StartType ?? "Disabled");
    }

    private StatusResult EvaluateTask(Control c)
    {
        var rx = Wildcard(c.Task!);
        var t = _tasks.Where(x => rx.IsMatch(x.Path)).ToList();
        if (t.Count == 0) return new(Status.NA, T("Task does not exist"), "Disabled");
        var active = t.Count(x => x.State != "Disabled");
        return new(active == 0 ? Status.OK : Status.EXPOSED, T("{0} of {1} active", active, t.Count), "Disabled");
    }

    private static StatusResult EvaluateEnv(Control c)
    {
        var v = Environment.GetEnvironmentVariable(c.Variable!, EnvironmentVariableTarget.User)
                ?? Environment.GetEnvironmentVariable(c.Variable!, EnvironmentVariableTarget.Machine);
        return new(v == c.ValueText ? Status.OK : Status.EXPOSED, v ?? T("<not set>"), c.ValueText);
    }

    private static StatusResult EvaluateLog(Control c)
    {
        EventLogConfiguration cfg;
        try { cfg = new EventLogConfiguration(c.Log!); }
        catch (EventLogNotFoundException) { return new(Status.NA, T("Log does not exist"), T("Disabled")); }
        using (cfg)
        {
            if (!cfg.IsEnabled) return new(Status.OK, T("Disabled"), T("Disabled"));
            long? n = null;
            try { n = EventLogSession.GlobalSession.GetLogInformation(c.Log!, PathType.LogName).RecordCount; } catch { }
            return new(Status.EXPOSED, n is null ? T("Enabled") : T("Enabled ({0} events)", n), T("Disabled"));
        }
    }

    // StartupApproved: odd first byte (0x03) = disabled at startup, as Task Manager does it.
    private static StatusResult EvaluateStartup(Control c)
    {
        var (exists, value, _) = ReadReg(c.Path!, c.Name!);
        var disabled = exists && value is byte[] { Length: > 0 } b && (b[0] & 1) == 1;
        return new(disabled ? Status.OK : Status.EXPOSED, disabled ? T("Disabled at startup") : T("Starts with Windows"), T("Disabled at startup"));
    }

    private static StatusResult EvaluateText(Control c)
    {
        var f = Environment.ExpandEnvironmentVariables(c.File!);
        if (!File.Exists(f)) return new(Status.NA, T("File does not exist"), c.ValueText);
        var m = Regex.Match(File.ReadAllText(f), KeyPattern(c.Key!));
        var current = m.Success ? m.Groups[2].Value.Trim() : T("<not set>");
        return new(m.Success && current == c.ValueText ? Status.OK : Status.EXPOSED, current, c.ValueText);
    }

    public static string ActionText(Control c) => c.Type switch
    {
        "Reg" => T("Registry: {0} = {1} ({2})", $"{c.Path}\\{c.Name}", c.ValueText, c.ValueKind),
        "Service" => T("Service '{0}': start = {1} and stop it", c.Service, c.StartType),
        "Task" => T("Disable task(s): {0}", c.Task),
        "Env" => T("User environment variable {0}={1}", c.Variable, c.ValueText),
        "Firewall" => T("Firewall: block outbound traffic of service {0} (rule {1})", c.FirewallService, c.Rule),
        "EventLog" => $"wevtutil sl \"{c.Log}\" /e:false",
        "FirewallProgram" => T("Firewall: block every outbound connection of {0}", c.Program),
        "Startup" => T("Remove from Windows startup (same as Task Manager): {0}", c.Name),
        "Text" => T("In {0}: \"{1}\": {2}", c.File, c.Key, c.ValueText),
        _ => T("Manual action (see note)")
    };

    // ---------------------------------------------------------------- apply
    /// <summary>Applies the control and returns the backup record of the previous state.</summary>
    public JsonObject Apply(Control c)
    {
        var b = new JsonObject { ["Id"] = c.Id, ["Type"] = c.Type };
        switch (c.Type)
        {
            case "Reg":
            {
                var (exists, value, kind0) = ReadReg(c.Path!, c.Name!);
                b["Path"] = c.Path; b["Name"] = c.Name; b["Existed"] = exists;
                b["Value"] = value switch
                {
                    null => null,
                    int i => JsonValue.Create(i),
                    long l => JsonValue.Create(l),
                    string s => JsonValue.Create(s),
                    string[] a => new JsonArray(a.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                    _ => JsonValue.Create(value.ToString())
                };
                b["ValueKind"] = exists ? kind0.ToString() : null;
                var kind = Enum.Parse<RegistryValueKind>(c.ValueKind ?? "DWord", true);
                WriteReg(c.Path!, c.Name!, kind == RegistryValueKind.DWord ? int.Parse(c.ValueText) : c.ValueText, kind);
                break;
            }
            case "Service":
            {
                var key = $@"HKLM:\SYSTEM\CurrentControlSet\Services\{c.Service}";
                var (_, start, _) = ReadReg(key, "Start");
                b["Service"] = c.Service; b["Start"] = start is int si ? si : null;
                using (var s = FindService(c.Service!))
                {
                    b["WasRunning"] = s?.Status == ServiceControllerStatus.Running;
                    if (s is { Status: ServiceControllerStatus.Running })
                    {
                        try { s.Stop(); s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15)); } catch { /* disabled anyway */ }
                    }
                }
                WriteReg(key, "Start", 4, RegistryValueKind.DWord);
                break;
            }
            case "Task":
            {
                var rx = Wildcard(c.Task!);
                var list = new JsonArray();
                dynamic svc = ConnectTasks();
                foreach (var t in ListTasks().Where(x => rx.IsMatch(x.Path)))
                {
                    var (folder, name) = SplitPath(t.Path);
                    list.Add(new JsonObject { ["TaskPath"] = folder, ["TaskName"] = name, ["State"] = t.State });
                    if (t.State != "Disabled") GetTask(svc, folder, name).Enabled = false;
                }
                b["Tasks"] = list;
                break;
            }
            case "Env":
                b["Variable"] = c.Variable;
                b["Value"] = Environment.GetEnvironmentVariable(c.Variable!, EnvironmentVariableTarget.User);
                Environment.SetEnvironmentVariable(c.Variable!, c.ValueText, EnvironmentVariableTarget.User);
                break;
            case "Firewall":
            case "FirewallProgram":
            {
                b["Rule"] = c.Rule;
                dynamic pol = CreateCom("HNetCfg.FwPolicy2");
                dynamic? existing = null;
                foreach (dynamic r in pol.Rules) if ((string)r.Name == c.Rule) { existing = r; break; }
                if (existing is null)
                {
                    dynamic rule = CreateCom("HNetCfg.FWRule");
                    rule.Name = c.Rule;
                    if (c.Type == "FirewallProgram")
                    {
                        rule.Description = $"des-telemetria: block outbound traffic of {c.Program}";
                        rule.ApplicationName = Environment.ExpandEnvironmentVariables(c.Program!);
                    }
                    else
                    {
                        rule.Description = $"des-telemetria: block outbound traffic of {c.FirewallService}";
                        rule.ApplicationName = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\svchost.exe");
                        rule.ServiceName = c.FirewallService;
                    }
                    rule.Direction = 2;          // outbound
                    rule.Action = 0;             // block
                    rule.Profiles = 0x7FFFFFFF;  // all
                    rule.Enabled = true;
                    pol.Rules.Add(rule);
                    b["Created"] = true;
                }
                else { existing.Enabled = true; b["Created"] = false; }
                break;
            }
            case "EventLog":
            {
                using var cfg = new EventLogConfiguration(c.Log!);
                b["Log"] = c.Log; b["Enabled"] = cfg.IsEnabled;
                cfg.IsEnabled = false; cfg.SaveChanges();
                break;
            }
            case "Startup":
            {
                var (exists, value, _) = ReadReg(c.Path!, c.Name!);
                b["Path"] = c.Path; b["Name"] = c.Name; b["Existed"] = exists;
                b["Value"] = value is byte[] prev ? Convert.ToBase64String(prev) : null;
                var data = new byte[12];
                data[0] = 0x03;
                BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4);
                WriteReg(c.Path!, c.Name!, data, RegistryValueKind.Binary);
                break;
            }
            case "Text":
            {
                var f = Environment.ExpandEnvironmentVariables(c.File!);
                var txt = File.ReadAllText(f);
                b["File"] = f; b["Content"] = txt;
                var pattern = KeyPattern(c.Key!);
                string updated;
                if (Regex.IsMatch(txt, pattern))
                    updated = Regex.Replace(txt, pattern, m => m.Groups[1].Value + c.ValueText);
                else
                {
                    var i = txt.IndexOf('{');
                    if (i < 0) throw new InvalidDataException(T("Not a valid JSON file: {0}", f));
                    var rest = txt[(i + 1)..];
                    var comma = rest.TrimStart().StartsWith('}') ? "" : ",";
                    updated = txt[..(i + 1)] + $"\r\n    \"{c.Key}\": {c.ValueText}{comma}" + rest;
                }
                File.WriteAllText(f, updated, new UTF8Encoding(false));
                break;
            }
            default:
                throw new InvalidOperationException(T("This control is manual."));
        }
        return b;
    }

    // ---------------------------------------------------------------- revert
    public void Revert(JsonObject b)
    {
        string S(string k) => b[k]?.GetValue<string>() ?? "";
        bool B(string k) => b[k] is JsonValue v && v.TryGetValue<bool>(out var x) && x;

        switch (S("Type"))
        {
            case "Reg":
                if (B("Existed"))
                {
                    var kind = Enum.Parse<RegistryValueKind>(b["ValueKind"]?.GetValue<string>() ?? "DWord", true);
                    object val = kind switch
                    {
                        RegistryValueKind.DWord => b["Value"]!.GetValue<int>(),
                        RegistryValueKind.QWord => b["Value"]!.GetValue<long>(),
                        RegistryValueKind.MultiString => b["Value"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray(),
                        _ => b["Value"]!.ToString()
                    };
                    WriteReg(S("Path"), S("Name"), val, kind);
                }
                else DeleteReg(S("Path"), S("Name"));
                break;
            case "Service":
                if (b["Start"] is JsonValue sv && sv.TryGetValue<int>(out var start))
                    WriteReg($@"HKLM:\SYSTEM\CurrentControlSet\Services\{S("Service")}", "Start", start, RegistryValueKind.DWord);
                if (B("WasRunning"))
                    try { using var s = FindService(S("Service")); s?.Start(); } catch { }
                break;
            case "Task":
            {
                dynamic svc = ConnectTasks();
                var tasks = b["Tasks"] switch { JsonArray a => a, JsonObject o => new JsonArray(o.DeepClone()), _ => new JsonArray() };
                foreach (var t in tasks)
                    if (t!["State"]?.GetValue<string>() != "Disabled")
                        GetTask(svc, t["TaskPath"]!.GetValue<string>(), t["TaskName"]!.GetValue<string>()).Enabled = true;
                break;
            }
            case "Env":
                Environment.SetEnvironmentVariable(S("Variable"), b["Value"]?.GetValue<string>(), EnvironmentVariableTarget.User);
                break;
            case "PathEnv":
                ShortcutsAndPaths.RestorePath(b);
                break;
            case "Quarantine":
                Remediation.RestoreQuarantine(b);
                break;
            case "Deleted":
                throw new InvalidOperationException(T("It was permanently deleted: it cannot be restored."));
            case "Defender":
                throw new InvalidOperationException(T("Defender removed it: recover it in Windows Security › Protection history."));
            case "Startup":
                if (B("Existed") && b["Value"] is JsonValue iv && iv.TryGetValue<string>(out var b64))
                    WriteReg(S("Path"), S("Name"), Convert.FromBase64String(b64), RegistryValueKind.Binary);
                else DeleteReg(S("Path"), S("Name"));
                break;
            case "Firewall":
            case "FirewallProgram":
                if (B("Created")) { dynamic pol = CreateCom("HNetCfg.FwPolicy2"); pol.Rules.Remove(S("Rule")); }
                break;
            case "EventLog":
                if (B("Enabled")) { using var cfg = new EventLogConfiguration(S("Log")); cfg.IsEnabled = true; cfg.SaveChanges(); }
                break;
            case "Text":
                File.WriteAllText(S("File"), S("Content"), new UTF8Encoding(false));
                break;
            // Space and link tools (recoverable file operations).
            case "File":
                SafeFiles.RestoreFromRecycleBin(S("Original"), DateTime.TryParse(S("Date"), System.Globalization.CultureInfo.CurrentCulture, System.Globalization.DateTimeStyles.None, out var f) ? f : DateTime.MinValue);
                break;
            case "Link":
                SafeFiles.RecreateLink(b);
                break;
        }
    }

    public static void CreateRestorePoint()
    {
        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -Command \"Checkpoint-Computer -Description 'des-telemetria (app)' -RestorePointType MODIFY_SETTINGS\"")
        { CreateNoWindow = true, UseShellExecute = false };
        using var p = Process.Start(psi);
        p?.WaitForExit(120_000);
    }

    // ---------------------------------------------------------------- helpers
    private static string KeyPattern(string key) => "(\"" + Regex.Escape(key) + "\"\\s*:\\s*)([^,\\r\\n}]+)";

    internal static Regex Wildcard(string pattern) =>
        new("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);

    private static (RegistryKey root, string sub) Root(string path)
    {
        var i = path.IndexOf(":\\", StringComparison.Ordinal);
        var hive = path[..i].ToUpperInvariant();
        var sub = path[(i + 2)..];
        var root = hive switch
        {
            "HKLM" => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
            "HKCU" => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
            _ => throw new ArgumentException(T("Unsupported hive: {0}", hive))
        };
        return (root, sub);
    }

    private static bool PathExists(string path)
    {
        if (!path.StartsWith("HK", StringComparison.OrdinalIgnoreCase)) return File.Exists(path) || Directory.Exists(path);
        var (root, sub) = Root(path);
        using (root) using (var k = root.OpenSubKey(sub)) return k is not null;
    }

    private static (bool exists, object? value, RegistryValueKind kind) ReadReg(string path, string name)
    {
        var (root, sub) = Root(path);
        using (root)
        using (var k = root.OpenSubKey(sub))
        {
            if (k is null || !k.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return (false, null, RegistryValueKind.Unknown);
            return (true, k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), k.GetValueKind(name));
        }
    }

    private static void WriteReg(string path, string name, object value, RegistryValueKind kind)
    {
        var (root, sub) = Root(path);
        using (root) using (var k = root.CreateSubKey(sub, true)) k.SetValue(name, value, kind);
    }

    private static void DeleteReg(string path, string name)
    {
        var (root, sub) = Root(path);
        using (root) using (var k = root.OpenSubKey(sub, true)) k?.DeleteValue(name, false);
    }

    private static ServiceController? FindService(string name)
    {
        try { var s = new ServiceController(name); _ = s.Status; return s; }
        catch (InvalidOperationException) { return null; }
    }

    private static dynamic CreateCom(string progId) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(progId, true)!)!;

    internal static dynamic ConnectTasks()
    {
        dynamic svc = CreateCom("Schedule.Service");
        svc.Connect();
        return svc;
    }

    private static readonly string[] TaskStates = { "Unknown", "Disabled", "Queued", "Ready", "Running" };

    internal static List<(string Path, string State)> ListTasks()
    {
        var res = new List<(string, string)>();
        dynamic svc = ConnectTasks();
        void Walk(dynamic folder)
        {
            try
            {
                foreach (dynamic t in folder.GetTasks(1)) // 1 = include hidden
                {
                    int st = (int)t.State;
                    res.Add(((string)t.Path, st >= 0 && st < TaskStates.Length ? TaskStates[st] : "Unknown"));
                }
            }
            catch { /* folder without read permission */ }
            try { foreach (dynamic sub in folder.GetFolders(0)) Walk(sub); } catch { }
        }
        Walk(svc.GetFolder("\\"));
        return res;
    }

    private static (string folder, string name) SplitPath(string path)
    {
        var i = path.LastIndexOf('\\');
        return (path[..(i + 1)], path[(i + 1)..]);
    }

    private static dynamic GetTask(dynamic svc, string folder, string name)
    {
        var c = folder.Length > 1 ? folder.TrimEnd('\\') : "\\";
        return svc.GetFolder(c).GetTask(name);
    }
}
