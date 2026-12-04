using System.Diagnostics;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

/// <summary>Scanner heuristics (signatures.json). Editable without recompiling.</summary>
public sealed class Signatures
{
    public List<string> StrongWords { get; set; } = new();
    public List<string> WeakWords { get; set; } = new();
    public List<string> Executables { get; set; } = new();
    public List<string> ExcludedFolders { get; set; } = new();
    public List<string> ExcludedStartup { get; set; } = new();
    public List<string> TelemetryDomains { get; set; } = new();
    public List<KnownApp> KnownApps { get; set; } = new();

    public static Signatures Load(string path) =>
        JsonSerializer.Deserialize<Signatures>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true, AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip
        }) ?? new Signatures();
}

public sealed class KnownApp
{
    public string Pattern { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>The note in other languages, by language code.</summary>
    public Dictionary<string, string>? Translations { get; set; }

    public string NoteIn(string code) => Translations?.GetValueOrDefault(code) is { Length: > 0 } n ? n : Note;
}

/// <summary>Snapshot of what is installed, to detect what is new between scans.</summary>
public sealed class Inventory
{
    public DateTime Date { get; set; }
    public List<string> Apps { get; set; } = new();
    public List<string> Services { get; set; } = new();
    public List<string> Tasks { get; set; } = new();
    public List<string> Startup { get; set; } = new();
    public List<string> Executables { get; set; } = new();
}

public sealed record ScanResult(List<Control> Controls, Inventory Inventory, int NewCount, bool FirstScan);

/// <summary>
/// Local heuristic scanner (no Internet): finds services, tasks, startup programs and telemetry or crash-report
/// executables that are NOT already in the catalog, and apps installed since the last scan.
/// Results are saved with their texts in every language.
/// </summary>
public sealed class Scanner
{
    public const string CatServices = "Scan - Services";
    public const string CatTasks = "Scan - Tasks";
    public const string CatStartup = "Scan - Startup";
    public const string CatExecutables = "Scan - Error reporters";
    public const string CatApps = "Scan - New apps";

    private readonly Signatures _s;
    private readonly IReadOnlyList<Control> _catalog;
    private readonly List<Regex> _exes;
    private readonly string _windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public Scanner(Signatures s, IReadOnlyList<Control> catalog)
    {
        _s = s; _catalog = catalog;
        _exes = s.Executables.Select(Engine.Wildcard).ToList();
    }

    /// <summary>
    /// Scans and saves data/detected.json + inventory.json. Keeps earlier findings that were already applied
    /// (they have a backup) even if they are not detected again, so they can still be restored.
    /// </summary>
    public static (ScanResult Res, Inventory? Previous) RunAndSave(
        string dataFolder, Signatures signatures, IReadOnlyList<Control> catalog, Backups backups, IProgress<string>? progress = null)
    {
        var invPath = Path.Combine(dataFolder, "inventory.json");
        var detPath = Path.Combine(dataFolder, "detected.json");
        Inventory? previous = File.Exists(invPath)
            ? JsonSerializer.Deserialize<Inventory>(File.ReadAllText(invPath), CatalogFile.Options)
            : null;
        var res = new Scanner(signatures, catalog).Scan(previous, progress);

        var ids = res.Controls.Select(c => c.Id).ToHashSet();
        var earlier = File.Exists(detPath) ? CatalogFile.Read(detPath).Controls : new List<Control>();
        var kept = earlier.Where(c => !ids.Contains(c.Id) && backups.Has(c.Id)).Select(c => { c.New = false; return c; });
        new CatalogFile { Date = DateTime.Now, Controls = res.Controls.Concat(kept).ToList() }.Save(detPath);
        File.WriteAllText(invPath, JsonSerializer.Serialize(res.Inventory, CatalogFile.Options));
        return (res, previous);
    }

    /// <summary>Reads the saved scan results in the current language.</summary>
    public static List<Control> ReadDetected(string dataFolder)
    {
        var detPath = Path.Combine(dataFolder, "detected.json");
        try { return File.Exists(detPath) ? CatalogFile.Read(detPath).Controls.Select(c => c.Localized()).ToList() : new(); }
        catch { return new(); }
    }

    /// <summary>Control that blocks the Internet access of an executable with the firewall. Same Id and rule the scanner uses.</summary>
    public static Control NetworkBlockControl(string fullPath, string? company = null)
    {
        var h = Hash(fullPath.ToLowerInvariant());
        var compact = Compact(fullPath);
        return new Control
        {
            Id = "SCAN-EXE-" + h, Category = CatExecutables, Type = "FirewallProgram",
            Program = compact, Rule = $"DesTelemetria-Block-{Path.GetFileNameWithoutExtension(fullPath)}-{h}",
            Severity = "Medium", Level = "Recommended",
            Source = "Scan"
        }.WithTexts(t => (
            t("Block Internet for {0}", Path.GetFileName(fullPath)),
            company is null ? t("Network block. Path: {0}", compact) : t("Network block of {0}. Path: {1}", company, compact),
            null));
    }

    public ScanResult Scan(Inventory? previous, IProgress<string>? progress = null)
    {
        var inv = new Inventory { Date = DateTime.Now };
        var res = new List<Control>();
        var newCount = 0;
        bool IsNew(List<string>? before, string key)
        {
            if (previous is null || before is null) return false;
            var n = !before.Contains(key, StringComparer.OrdinalIgnoreCase);
            if (n) newCount++;
            return n;
        }

        progress?.Report(T("Scanning installed apps…"));
        var apps = InstalledApps();
        inv.Apps = apps.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();

        progress?.Report(T("Scanning services…"));
        res.AddRange(ScanServices(inv, x => IsNew(previous?.Services, x)));

        progress?.Report(T("Scanning scheduled tasks…"));
        res.AddRange(ScanTasks(inv, x => IsNew(previous?.Tasks, x)));

        progress?.Report(T("Scanning startup programs…"));
        res.AddRange(ScanStartup(inv, x => IsNew(previous?.Startup, x)));

        progress?.Report(T("Looking for telemetry and crash-report executables…"));
        res.AddRange(ScanExecutables(inv, apps, x => IsNew(previous?.Executables, x), progress));

        if (previous is not null)
        {
            var before = new HashSet<string>(previous.Apps, StringComparer.OrdinalIgnoreCase);
            foreach (var a in apps.Where(a => !before.Contains(a.Name)).GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            {
                newCount++;
                var known = _s.KnownApps.FirstOrDefault(k => Regex.IsMatch(a.Name, k.Pattern, RegexOptions.IgnoreCase));
                res.Add(new Control
                {
                    Id = "SCAN-APP-" + Hash(a.Name), Category = CatApps, Type = "Manual", Level = "Manual", Severity = "Medium",
                    Source = "Scan", New = true
                }.WithTexts((t, code) => (
                    t("New app: {0}", a.Name),
                    (string.IsNullOrEmpty(a.Publisher) ? t("Installed since the last scan.") : t("Installed since the last scan (publisher: {0}).", a.Publisher))
                        + " " + t("New apps often turn on analytics, crash reports and starting with Windows by default."),
                    known is not null ? known.NoteIn(code)
                        : t("Open the app and check the Privacy section in Settings/Preferences: turn off usage data, crash reports and \"open when Windows starts\". The services, tasks and startup entries it created appear in the other sections of the scan."))));
            }
        }

        return new(res, inv, newCount, previous is null);
    }

    // ------------------------------------------------------------------ services
    private IEnumerable<Control> ScanServices(Inventory inv, Func<string, bool> isNew)
    {
        var inCatalog = new HashSet<string>(_catalog.Where(c => c.Service is not null).Select(c => c.Service!), StringComparer.OrdinalIgnoreCase);
        var list = new List<Control>();
        foreach (var s in ServiceController.GetServices())
        {
            using (s)
            {
                inv.Services.Add(s.ServiceName);
                if (inCatalog.Contains(s.ServiceName)) continue;
                string image;
                using (var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{s.ServiceName}"))
                    image = k?.GetValue("ImagePath") as string ?? "";
                var exe = ExeFromCommand(image);
                if (IsWindows(exe)) continue;
                var text = $"{s.ServiceName} {s.DisplayName} {Path.GetFileName(exe)}";
                if (!Matches(text, out var strong)) continue;
                var (company, _) = FileInfoOf(exe);
                list.Add(new Control
                {
                    Id = "SCAN-SVC-" + Hash(s.ServiceName), Category = CatServices, Type = "Service",
                    Service = s.ServiceName, StartType = "Disabled",
                    Severity = strong ? "Medium" : "Low", Level = "Aggressive",
                    Source = "Scan", New = isNew(s.ServiceName)
                }.WithTexts(t => (
                    t("{0} (service)", s.DisplayName),
                    company is null
                        ? t("Third-party service whose name suggests data collection or diagnostics ({0}). Executable: {1}", s.ServiceName, Compact(exe))
                        : t("Service by {0} whose name suggests data collection or diagnostics ({1}). Executable: {2}", company, s.ServiceName, Compact(exe)),
                    t("Detected by heuristics: check that the app does not need it before disabling it. If something stops working, turn the switch off to restore it."))));
            }
        }
        return list;
    }

    // ------------------------------------------------------------------ tasks
    private IEnumerable<Control> ScanTasks(Inventory inv, Func<string, bool> isNew)
    {
        var catalogPatterns = _catalog.Where(c => c.Task is not null).Select(c => Engine.Wildcard(c.Task!)).ToList();
        var list = new List<Control>();
        foreach (var (path, exe) in TasksWithAction())
        {
            inv.Tasks.Add(path);
            if (path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase)) continue;
            if (path.StartsWith(@"\Microsoft\Office\", StringComparison.OrdinalIgnoreCase)) continue;
            if (catalogPatterns.Any(r => r.IsMatch(path))) continue;
            var byExe = !string.IsNullOrEmpty(exe) && _exes.Any(r => r.IsMatch(Path.GetFileName(exe)));
            if (!Matches($"{path} {Path.GetFileName(exe)}", out var strong) && !byExe) continue;
            strong |= byExe;
            var name = HideSid(path.TrimStart('\\'));
            list.Add(new Control
            {
                Id = "SCAN-TSK-" + Hash(path), Category = CatTasks, Type = "Task",
                Task = EscapeWildcard(path),
                Severity = strong ? "Medium" : "Low", Level = strong ? "Recommended" : "Aggressive",
                Source = "Scan", New = isNew(path)
            }.WithTexts(t => (
                t("Task: {0}", name),
                t("Scheduled task whose name or executable suggests telemetry, metrics or reports.") + (string.IsNullOrEmpty(exe) ? "" : " " + t("Runs: {0}", Compact(exe))),
                t("Detected by heuristics. Disabling it uninstalls nothing; the app may create it again when it updates (scan again)."))));
        }
        return list;
    }

    private static List<(string Path, string Exe)> TasksWithAction()
    {
        var res = new List<(string, string)>();
        dynamic svc = Engine.ConnectTasks();
        void Walk(dynamic folder)
        {
            try
            {
                foreach (dynamic t in folder.GetTasks(1))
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
            try { foreach (dynamic sub in folder.GetFolders(0)) Walk(sub); } catch { }
        }
        Walk(svc.GetFolder("\\"));
        return res;
    }

    // ------------------------------------------------------------------ startup
    private static readonly (RegistryHive Hive, string Run, string Approved, string Prefix)[] RunKeys =
    {
        (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKCU"),
        (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKLM"),
        (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", "HKLM32"),
    };

    private IEnumerable<Control> ScanStartup(Inventory inv, Func<string, bool> isNew)
    {
        var list = new List<Control>();
        foreach (var (hive, run, approved, prefix) in RunKeys)
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var k = root.OpenSubKey(run);
            if (k is null) continue;
            foreach (var name in k.GetValueNames())
            {
                var key = $"{prefix}|{name}";
                inv.Startup.Add(key);
                if (_s.ExcludedStartup.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase))) continue;
                var cmd = k.GetValue(name) as string ?? "";
                var exe = ExeFromCommand(cmd);
                if (IsWindows(exe)) continue;
                var (company, product) = FileInfoOf(exe);
                var strong = Matches($"{name} {Path.GetFileName(exe)}", out var f2) && f2;
                var who = $"{product ?? name}{(company is null ? "" : $" ({company})")}";
                list.Add(new Control
                {
                    Id = "SCAN-RUN-" + Hash(key), Category = CatStartup, Type = "Startup",
                    Path = approved, Name = name, Command = Compact(cmd),
                    Severity = strong ? "Medium" : "Low", Level = strong ? "Recommended" : "Aggressive",
                    Source = "Scan", New = isNew(key)
                }.WithTexts(t => (
                    t("Starts with Windows: {0}", HideSid(name)),
                    t("{0} starts with every session and stays in the background, connecting to its servers even if you do not use it. Command: {1}", who, Compact(cmd)),
                    t("It is turned off the same way as in Task Manager > Startup apps (nothing is deleted). The app still works when you open it yourself. Do not do it with audio, fan or security drivers if you need them running."))));
            }
        }
        return list;
    }

    // ------------------------------------------------------------------ executables
    private IEnumerable<Control> ScanExecutables(Inventory inv, List<InstalledApp> apps, Func<string, bool> isNew, IProgress<string>? progress)
    {
        var roots = new List<(string Dir, int Depth)>
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), 6),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), 6),
            (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"), 5),
            (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), 3),
            (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), 3),
        };
        foreach (var a in apps.Where(a => !string.IsNullOrEmpty(a.Location)))
            if (!roots.Any(r => a.Location!.StartsWith(r.Dir, StringComparison.OrdinalIgnoreCase)))
                roots.Add((a.Location!, 5));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<Control>();
        foreach (var (dir, depth) in roots)
        {
            if (!Directory.Exists(dir)) continue;
            progress?.Report(T("Looking for executables in {0}…", Compact(dir)));
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.exe", new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = depth, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                });
            }
            catch { continue; }

            foreach (var f in files)
            {
                if (_s.ExcludedFolders.Any(x => f.Contains(x, StringComparison.OrdinalIgnoreCase))) continue;
                var name = Path.GetFileName(f);
                if (!_exes.Any(r => r.IsMatch(name))) continue;
                if (!seen.Add(f)) continue;
                var compact = Compact(f);
                inv.Executables.Add(compact);
                var (company, product) = FileInfoOf(f);
                var app = AppFromPath(f, product);
                var ctl = NetworkBlockControl(f, company).WithTexts(t => (
                    $"{name}: {app}",
                    (company is null ? t("Executable dedicated to sending crash reports or telemetry.") : t("Executable dedicated to sending crash reports or telemetry to {0}.", company))
                        + " " + t("Reports may include memory dumps, paths and computer data. Path: {0}", compact),
                    t("Only its Internet access is blocked, with a firewall rule: the main app is not affected. If the app updates into another folder, scan again to cover the new path.")));
                ctl.New = isNew(compact);
                list.Add(ctl);
            }
        }
        return list;
    }

    // ------------------------------------------------------------------ installed apps
    private sealed record InstalledApp(string Name, string? Publisher, string? Location);

    private static List<InstalledApp> InstalledApps()
    {
        var res = new List<InstalledApp>();
        var sources = new[]
        {
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, path) in sources)
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var k = root.OpenSubKey(path);
            if (k is null) continue;
            foreach (var sub in k.GetSubKeyNames())
            {
                using var a = k.OpenSubKey(sub);
                var name = (a?.GetValue("DisplayName") as string)?.Trim();
                if (string.IsNullOrEmpty(name)) continue;
                if (a!.GetValue("SystemComponent") is int sc && sc == 1) continue;
                if (a.GetValue("ParentKeyName") is not null) continue;
                if (Regex.IsMatch(name, @"^(Microsoft Visual C\+\+|Microsoft \.NET|Windows SDK|vs_|Microsoft Windows Desktop Runtime)", RegexOptions.IgnoreCase)) continue;
                var loc = (a.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                res.Add(new(name, a.GetValue("Publisher") as string, string.IsNullOrEmpty(loc) ? null : loc.TrimEnd('\\')));
            }
        }
        return res;
    }

    // ------------------------------------------------------------------ helpers
    private bool Matches(string text, out bool strong)
    {
        var t = text.ToLowerInvariant();
        strong = _s.StrongWords.Any(p => t.Contains(p, StringComparison.OrdinalIgnoreCase));
        return strong || _s.WeakWords.Any(p => t.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    private bool IsWindows(string exe)
    {
        if (string.IsNullOrEmpty(exe) || !exe.StartsWith(_windir, StringComparison.OrdinalIgnoreCase)) return false;
        var (company, _) = FileInfoOf(exe);
        return company is null || company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Company, string? Product) FileInfoOf(string exe)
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

    internal static string ExeFromCommand(string cmd)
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

    private static readonly (string Var, string Path)[] Variables = new[]
    {
        "LOCALAPPDATA", "APPDATA", "ProgramFiles(x86)", "ProgramFiles", "USERPROFILE", "ProgramData"
    }.Select(v => (v, Environment.GetEnvironmentVariable(v) ?? "")).Where(x => x.Item2.Length > 3).ToArray();

    /// <summary>Replaces user paths with variables (%LOCALAPPDATA%…) so the user name is not saved.</summary>
    internal static string Compact(string path)
    {
        foreach (var (v, r) in Variables)
        {
            var i = path.IndexOf(r, StringComparison.OrdinalIgnoreCase);
            if (i >= 0) return path[..i] + $"%{v}%" + path[(i + r.Length)..];
        }
        return path;
    }

    private static string AppFromPath(string f, string? product)
    {
        if (!string.IsNullOrEmpty(product) && !product.Contains("crash", StringComparison.OrdinalIgnoreCase)) return product;
        var parts = Compact(f).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        // first meaningful folder after the root (%ProgramFiles%\<App>\…)
        var i = Array.FindIndex(parts, p => p.StartsWith('%'));
        var idx = i >= 0 ? i + 1 : 1;
        if (idx < parts.Length && parts[idx].Equals("Programs", StringComparison.OrdinalIgnoreCase)) idx++;
        if (idx < parts.Length && parts[idx].Equals("steamapps", StringComparison.OrdinalIgnoreCase)) idx += 2;
        return idx < parts.Length - 1 ? parts[idx] : Path.GetFileNameWithoutExtension(f);
    }

    private static string HideSid(string s) => Regex.Replace(s, @"S-1-5-21-[\d-]+", "S-1-5-21-…");

    private static string EscapeWildcard(string s) => s.Replace("[", "?").Replace("]", "?");

    private static string Hash(string s) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..8];
}
