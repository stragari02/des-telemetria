using System.Management;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public enum FindingLevel { Normal, Warning, Critical }

/// <summary>An automatic start point (persistence).</summary>
public sealed class PersistenceEntry
{
    /// <summary>Kind in English (translate with T() to show it): Run, RunOnce, Startup folder, Service, Task, WMI…</summary>
    public string Kind { get; init; } = "";
    public string Location { get; init; } = "";
    public string Name { get; init; } = "";
    public string Command { get; init; } = "";
    public string? Path { get; init; }
    public string? Company { get; set; }
    public string Signature { get; set; } = "";
    public FindingLevel Level { get; set; }
    /// <summary>Marks in English (translate with T() to show them).</summary>
    public List<string> Marks { get; } = new();
    public string Explanation { get; init; } = "";
    /// <summary>Control to disable it (with backup); null = it can only be reviewed by hand.</summary>
    public Control? Action { get; init; }
}

public sealed record PersistenceSummary(DateTime Date, int Total, int Critical, int Warnings, int Unsigned);

/// <summary>Persistence inventory: everything Windows runs automatically and where malware hides.</summary>
public static class Persistence
{
    public const string Category = "Persistence";
    public const string MarkUnsigned = "Unsigned";
    public const string MarkNonStandard = "Non-standard";

    private static readonly string Windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string[] DefaultLsa =
        { "msv1_0", "scecli", "kerberos", "schannel", "wdigest", "tspkg", "pku2u", "cloudap", "negoexts", "livessp", "rassfm", "\"\"", "" };

    public static List<PersistenceEntry> Analyze(IProgress<string>? p = null)
    {
        var r = new List<PersistenceEntry>();
        p?.Report(T("Run and RunOnce keys…")); Try(() => Run(r));
        p?.Report(T("Startup folders…")); Try(() => StartupFolders(r));
        p?.Report(T("Third-party automatic services…")); Try(() => Services(r));
        p?.Report(T("Scheduled tasks…")); Try(() => Tasks(r));
        p?.Report(T("Winlogon, IFEO, AppInit_DLLs and LSA…")); Try(() => SystemKeys(r));
        p?.Report(T("WMI event subscriptions…")); Try(() => Wmi(r));
        p?.Report(T("Browser extensions…")); Try(() => Extensions(r));
        p?.Report(T("User COM registrations…")); Try(() => UserCom(r));

        p?.Report(T("Checking digital signatures…"));
        foreach (var e in r.Where(e => e.Path is not null))
        {
            if (!File.Exists(e.Path)) { e.Marks.Add("File does not exist"); e.Signature = "—"; Raise(e, FindingLevel.Warning); continue; }
            var sig = Processes.Signature(e.Path!);
            e.Signature = sig.Text;
            try { var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(e.Path!); e.Company = string.IsNullOrWhiteSpace(v.CompanyName) ? null : v.CompanyName.Trim(); } catch { }
            var unsigned = sig.IsBad;
            var temp = e.Path!.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase);
            var profile = e.Path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || e.Path.Contains(@"\Users\Public\", StringComparison.OrdinalIgnoreCase);
            if (unsigned) { e.Marks.Add(MarkUnsigned); Raise(e, FindingLevel.Warning); }
            if (temp) { e.Marks.Add("Temp"); Raise(e, unsigned ? FindingLevel.Critical : FindingLevel.Warning); }
            else if (profile) e.Marks.Add("Profile");
            if (unsigned && profile && e.Kind is "Service" or "Task") Raise(e, FindingLevel.Critical);
        }
        return r.OrderByDescending(e => e.Level).ThenBy(e => e.Kind).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void Try(Action a) { try { a(); } catch { /* a failing source does not stop the rest */ } }

    private static void Raise(PersistenceEntry e, FindingLevel n) { if (n > e.Level) e.Level = n; }

    // ------------------------------------------------------------------ Run / RunOnce
    private static void Run(List<PersistenceEntry> r)
    {
        var sources = new (RegistryHive H, string Key, string? Approved, string Pref)[]
        {
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKCU"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKLM"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", "HKLM"),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", null, "HKCU"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", null, "HKLM"),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", null, "HKCU"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", null, "HKLM"),
        };
        foreach (var (h, key, approved, pref) in sources)
        {
            using var root = RegistryKey.OpenBaseKey(h, RegistryView.Registry64);
            using var k = root.OpenSubKey(key);
            if (k is null) continue;
            foreach (var n in k.GetValueNames())
            {
                var cmd = k.GetValue(n) as string ?? "";
                var e = new PersistenceEntry
                {
                    Kind = key.Contains("RunOnce") ? "RunOnce" : key.Contains("Policies") ? "Run (policy)" : "Run",
                    Location = $@"{pref}\{key}", Name = n, Command = cmd, Path = Scanner.ExeFromCommand(cmd),
                    Explanation = key.Contains("RunOnce")
                        ? T("Runs only once at the next sign-in and is then deleted.")
                        : T("Runs at every sign-in."),
                    Action = approved is null ? null : new Control
                    {
                        Id = "PERS-RUN-" + Hash($"{pref}|{key}|{n}"), Type = "Startup", Path = approved, Name = n,
                        Title = T("Remove from startup: {0}", n), Category = Category, Why = cmd
                    }
                };
                if (key.Contains("Policies")) { e.Marks.Add(MarkNonStandard); Raise(e, FindingLevel.Warning); }
                r.Add(e);
            }
        }
    }

    // ------------------------------------------------------------------ Startup folders
    private static void StartupFolders(List<PersistenceEntry> r)
    {
        var folders = new (string Dir, string Approved)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.Startup), @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"),
        };
        dynamic? shell = null;
        try { shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!); } catch { }
        foreach (var (dir, approved) in folders)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.GetFiles(dir).Where(f => !f.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)))
            {
                string target = f;
                if (f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && shell is not null)
                    try { target = (string)shell.CreateShortcut(f).TargetPath; } catch { }
                r.Add(new PersistenceEntry
                {
                    Kind = "Startup folder", Location = Scanner.Compact(dir), Name = System.IO.Path.GetFileName(f),
                    Command = Scanner.Compact(target), Path = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target : null,
                    Explanation = T("Shortcut in the Startup folder: it opens at every sign-in."),
                    Action = new Control
                    {
                        Id = "PERS-STF-" + Hash(f.ToLowerInvariant()), Type = "Startup", Path = approved, Name = System.IO.Path.GetFileName(f),
                        Title = T("Remove from startup: {0}", System.IO.Path.GetFileName(f)), Category = Category, Why = target
                    }
                });
            }
        }
    }

    // ------------------------------------------------------------------ services
    private static void Services(List<PersistenceEntry> r)
    {
        foreach (var s in ServiceController.GetServices())
        {
            using (s)
            {
                if (s.StartType != ServiceStartMode.Automatic) continue;
                string image;
                using (var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{s.ServiceName}"))
                    image = k?.GetValue("ImagePath") as string ?? "";
                var exe = Scanner.ExeFromCommand(image);
                if (IsWindows(exe)) continue;
                r.Add(new PersistenceEntry
                {
                    Kind = "Service", Location = $@"HKLM\SYSTEM\CurrentControlSet\Services\{s.ServiceName}",
                    Name = $"{s.DisplayName} ({s.ServiceName})", Command = image, Path = exe,
                    Explanation = T("Third-party service that starts automatically with Windows, before sign-in and usually as SYSTEM."),
                    Action = new Control
                    {
                        Id = "PERS-SVC-" + Hash(s.ServiceName), Type = "Service", Service = s.ServiceName, StartType = "Disabled",
                        Title = T("Disable service {0}", s.ServiceName), Category = Category, Why = image
                    }
                });
            }
        }
    }

    private static bool IsWindows(string exe)
    {
        if (string.IsNullOrEmpty(exe) || !exe.StartsWith(Windir, StringComparison.OrdinalIgnoreCase)) return false;
        try { var c = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).CompanyName; return c?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ?? true; }
        catch { return true; }
    }

    // ------------------------------------------------------------------ scheduled tasks
    private static void Tasks(List<PersistenceEntry> r)
    {
        dynamic svc = Engine.ConnectTasks();
        void Walk(dynamic folder)
        {
            try
            {
                foreach (dynamic t in folder.GetTasks(1))
                {
                    string path = t.Path;
                    if (path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
                    if ((int)t.State == 1) continue; // disabled
                    string exe = "", args = "";
                    try
                    {
                        foreach (dynamic a in t.Definition.Actions)
                            if ((int)a.Type == 0) { exe = Environment.ExpandEnvironmentVariables(((string)a.Path).Trim('"')); args = (string)(a.Arguments ?? ""); break; }
                    }
                    catch { }
                    if (exe.Length == 0) continue;
                    r.Add(new PersistenceEntry
                    {
                        Kind = "Task", Location = path, Name = Regex.Replace(path.TrimStart('\\'), @"S-1-5-21-[\d-]+", "S-1-5-21-…"),
                        Command = $"{exe} {args}".Trim(), Path = exe,
                        Explanation = T("Third-party scheduled task: it runs according to its triggers (startup, sign-in, schedule…)."),
                        Action = new Control
                        {
                            Id = "PERS-TSK-" + Hash(path), Type = "Task", Task = path.Replace("[", "?").Replace("]", "?"),
                            Title = T("Disable task {0}", path), Category = Category, Why = exe
                        }
                    });
                }
            }
            catch { }
            try { foreach (dynamic sub in folder.GetFolders(0)) Walk(sub); } catch { }
        }
        Walk(svc.GetFolder("\\"));
    }

    // ------------------------------------------------------------------ Winlogon, IFEO, AppInit, LSA
    private static void SystemKeys(List<PersistenceEntry> r)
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
            r.Add(Critical("Winlogon", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell", shell, !shellOk,
                T("Program Windows opens as the desktop. It must be exactly «explorer.exe»; anything added runs at every sign-in.")));
            r.Add(Critical("Winlogon", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Userinit", userinit, !uiOk,
                T("It must be «C:\\Windows\\system32\\userinit.exe,». Anything added after the comma runs at sign-in.")));
        }
        using (var w = cu.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Winlogon"))
            if (w?.GetValue("Shell") is string s && s.Length > 0)
                r.Add(Critical("Winlogon", @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Winlogon", T("Shell (user)"), s, true,
                    T("Desktop replacement only for your user: it should not exist.")));

        // IFEO: Debugger and SilentProcessExit
        using (var ifeo = lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options"))
            if (ifeo is not null)
                foreach (var app in ifeo.GetSubKeyNames())
                {
                    using var k = ifeo.OpenSubKey(app);
                    if (k?.GetValue("Debugger") is string dbg && dbg.Length > 0)
                        r.Add(Critical("IFEO (Debugger)", $@"HKLM\...\Image File Execution Options\{app}", app, dbg, true,
                            T("Every time {0} is opened, Windows runs this program instead. Some tools use it (e.g. Process Explorer) but malware also uses it to hijack programs.", app)));
                }
        using (var spe = lm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SilentProcessExit"))
            if (spe is not null)
                foreach (var app in spe.GetSubKeyNames())
                {
                    using var k = spe.OpenSubKey(app);
                    if (k?.GetValue("MonitorProcess") is string mon && mon.Length > 0)
                        r.Add(Critical("IFEO (SilentProcessExit)", $@"HKLM\...\SilentProcessExit\{app}", app, mon, true,
                            T("Runs this program every time {0} exits. Uncommon persistence technique, almost always malicious.", app)));
                }

        // AppInit_DLLs
        foreach (var key in new[] { @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows", @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Windows" })
        {
            using var k = lm.OpenSubKey(key);
            var dlls = k?.GetValue("AppInit_DLLs") as string ?? "";
            var active = k?.GetValue("LoadAppInit_DLLs") is int i && i == 1;
            if (dlls.Trim().Length > 0)
                r.Add(Critical("AppInit_DLLs", @"HKLM\" + key, "AppInit_DLLs", dlls, active,
                    T("DLLs injected into every process that loads user32.dll.") + " " + (active ? T("IT IS ACTIVE.") : T("It is inactive (LoadAppInit_DLLs=0)."))));
        }

        // LSA
        using (var lsa = lm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Lsa"))
            foreach (var v in new[] { "Authentication Packages", "Notification Packages", "Security Packages" })
            {
                if (lsa?.GetValue(v) is not string[] packages) continue;
                foreach (var pkg in packages.Where(x => !DefaultLsa.Contains(x.Trim(), StringComparer.OrdinalIgnoreCase)))
                    r.Add(Critical("LSA", @"HKLM\SYSTEM\CurrentControlSet\Control\Lsa", $"{v}: {pkg}", pkg, true,
                        T("Package loaded into LSASS (the process that keeps your credentials). An unknown one can steal passwords.")));
            }
    }

    private static PersistenceEntry Critical(string kind, string location, string name, string value, bool suspicious, string expl)
    {
        var e = new PersistenceEntry
        {
            Kind = kind, Location = location, Name = name, Command = value, Explanation = expl,
            Path = value.Contains(".exe", StringComparison.OrdinalIgnoreCase) ? Scanner.ExeFromCommand(value.Split(',').Last(x => x.Trim().Length > 0).Trim()) : null
        };
        if (suspicious) { e.Marks.Add(MarkNonStandard); Raise(e, FindingLevel.Critical); }
        return e;
    }

    // ------------------------------------------------------------------ WMI
    private static void Wmi(List<PersistenceEntry> r)
    {
        using var s = new ManagementObjectSearcher(@"root\subscription", "SELECT * FROM __EventConsumer");
        foreach (ManagementObject o in s.Get())
        {
            var cls = o.ClassPath.ClassName;
            var name = o["Name"]?.ToString() ?? "?";
            var cmd = cls switch
            {
                "CommandLineEventConsumer" => $"{o["ExecutablePath"]} {o["CommandLineTemplate"]}".Trim(),
                "ActiveScriptEventConsumer" => $"[{o["ScriptingEngine"]}] {(o["ScriptText"]?.ToString() ?? o["ScriptFileName"]?.ToString())}",
                _ => cls
            };
            var dangerous = cls is "CommandLineEventConsumer" or "ActiveScriptEventConsumer";
            var e = new PersistenceEntry
            {
                Kind = "WMI", Location = @"root\subscription", Name = $"{name} ({cls})", Command = cmd,
                Explanation = dangerous
                    ? T("WMI event subscription that runs commands or scripts automatically. «Fileless» persistence technique widely used by malware; legitimate apps almost never use it.")
                    : T("WMI event consumer that only writes logs (normal in Windows).")
            };
            if (dangerous) { e.Marks.Add("Runs code"); Raise(e, FindingLevel.Critical); }
            r.Add(e);
        }
    }

    // ------------------------------------------------------------------ browser extensions
    private static void Extensions(List<PersistenceEntry> r)
    {
        var la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var ra = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var browsers = new (string Name, string Data)[]
        {
            ("Chrome", System.IO.Path.Combine(la, @"Google\Chrome\User Data")),
            ("Edge", System.IO.Path.Combine(la, @"Microsoft\Edge\User Data")),
            ("Brave", System.IO.Path.Combine(la, @"BraveSoftware\Brave-Browser\User Data")),
            ("Opera GX", System.IO.Path.Combine(ra, @"Opera Software\Opera GX Stable")),
        };
        var risky = new[] { "<all_urls>", "*://*/*", "http://*/*", "https://*/*", "webRequest", "nativeMessaging", "debugger", "proxy", "cookies", "history" };
        foreach (var (browser, data) in browsers)
        {
            if (!Directory.Exists(data)) continue;
            var profiles = Directory.GetDirectories(data).Where(d => File.Exists(System.IO.Path.Combine(d, "Preferences")) || Directory.Exists(System.IO.Path.Combine(d, "Extensions"))).ToList();
            if (Directory.Exists(System.IO.Path.Combine(data, "Extensions"))) profiles.Add(data);
            foreach (var profile in profiles.Distinct())
            {
                var ext = System.IO.Path.Combine(profile, "Extensions");
                if (!Directory.Exists(ext)) continue;
                foreach (var idDir in Directory.GetDirectories(ext))
                {
                    var ver = Directory.GetDirectories(idDir).OrderByDescending(x => x).FirstOrDefault();
                    var man = ver is null ? null : System.IO.Path.Combine(ver, "manifest.json");
                    if (man is null || !File.Exists(man)) continue;
                    try
                    {
                        var j = JsonNode.Parse(File.ReadAllText(man))!;
                        var name = Localize(j["name"]?.GetValue<string>() ?? System.IO.Path.GetFileName(idDir), ver!, j["default_locale"]?.GetValue<string>());
                        var perms = (j["permissions"] as JsonArray ?? new JsonArray()).Concat(j["host_permissions"] as JsonArray ?? new JsonArray())
                            .Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
                        var dangerous = perms.Where(pm => risky.Contains(pm)).ToList();
                        var e = new PersistenceEntry
                        {
                            Kind = "Extension", Location = $"{browser} · {System.IO.Path.GetFileName(profile)}", Name = name,
                            Command = T("{0} v{1} · permissions: {2}", System.IO.Path.GetFileName(idDir), System.IO.Path.GetFileName(ver)!,
                                perms.Count == 0 ? T("none") : string.Join(", ", perms.Take(12))),
                            Explanation = T("{0} extension: it loads with the browser and can read the pages you visit depending on its permissions. To remove it use the browser extensions page.", browser)
                        };
                        if (dangerous.Count > 0) { e.Marks.Add("Broad access"); Raise(e, FindingLevel.Warning); }
                        r.Add(e);
                    }
                    catch { }
                }
            }
        }
    }

    private static string Localize(string name, string dir, string? locale)
    {
        var m = Regex.Match(name, "^__MSG_(.+)__$");
        if (!m.Success) return name;
        var preferred = Lang.Code == "es" ? new[] { "es", "es_419" } : new[] { Lang.Code };
        foreach (var loc in preferred.Concat(new[] { locale ?? "en", "en", "en_US" }))
        {
            var f = System.IO.Path.Combine(dir, "_locales", loc, "messages.json");
            if (!File.Exists(f)) continue;
            try
            {
                var j = JsonNode.Parse(File.ReadAllText(f))!.AsObject();
                var kv = j.FirstOrDefault(x => x.Key.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
                if (kv.Value?["message"]?.GetValue<string>() is { } s) return s;
            }
            catch { }
        }
        return name;
    }

    // ------------------------------------------------------------------ user COM (possible hijack)
    private static void UserCom(List<PersistenceEntry> r)
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\CLSID");
        if (k is null) return;
        foreach (var clsid in k.GetSubKeyNames())
        {
            using var s = k.OpenSubKey($@"{clsid}\InprocServer32");
            if (s?.GetValue("") is not string dll || dll.Length == 0) continue;
            var path = Environment.ExpandEnvironmentVariables(dll.Trim('"'));
            // Only interesting if it replaces a system CLSID with a DIFFERENT DLL (that is the "hijack").
            // If it points to the same DLL (e.g. Java registers thousands like that) it is harmless.
            using var sys = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{clsid}\InprocServer32");
            var systemDll = sys?.GetValue("") is string ds ? Environment.ExpandEnvironmentVariables(ds.Trim('"')) : null;
            var overrides = systemDll is not null && !string.Equals(System.IO.Path.GetFullPath(systemDll), System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
                       && !string.Equals(System.IO.Path.GetFileName(systemDll), System.IO.Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);
            if (!overrides && !path.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase)) continue;
            var e = new PersistenceEntry
            {
                Kind = "User COM", Location = $@"HKCU\Software\Classes\CLSID\{clsid}", Name = clsid, Command = path, Path = path,
                Explanation = overrides
                    ? T("COM registration in your user that replaces a system one: any program that uses that component will load this DLL. Some apps do it (e.g. OneDrive) and so does malware («COM hijacking»).")
                    : T("COM DLL registered from a temporary folder.")
            };
            if (overrides) { e.Marks.Add("Replaces system COM"); Raise(e, FindingLevel.Warning); }
            r.Add(e);
        }
    }

    // ------------------------------------------------------------------ saved summary (for the card)
    private static string SummaryPath => System.IO.Path.Combine(DesTelemetria.Context.Data, "persistence.json");

    public static PersistenceSummary Summarize(List<PersistenceEntry> l) =>
        new(DateTime.Now, l.Count, l.Count(e => e.Level == FindingLevel.Critical), l.Count(e => e.Level == FindingLevel.Warning),
            l.Count(e => e.Marks.Contains(MarkUnsigned)));

    public static void SaveSummary(PersistenceSummary r)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SummaryPath)!);
        File.WriteAllText(SummaryPath, JsonSerializer.Serialize(r));
    }

    public static PersistenceSummary? ReadSummary()
    {
        try { return File.Exists(SummaryPath) ? JsonSerializer.Deserialize<PersistenceSummary>(File.ReadAllText(SummaryPath)) : null; }
        catch { return null; }
    }

    private static string Hash(string s) =>
        Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..8];
}
