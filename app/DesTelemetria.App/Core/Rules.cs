using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

/// <summary>How a piece of software is recognized. ONE of the conditions is enough.</summary>
public sealed class Detection
{
    /// <summary>Regular expression on the name or publisher of the installed programs.</summary>
    public string? Programs { get; set; }
    /// <summary>Regular expression on the name of the Windows services.</summary>
    public string? Services { get; set; }
    /// <summary>Registry keys (HKLM:\…) or folders/files; %VARIABLES% are allowed.</summary>
    public List<string>? Paths { get; set; }
    /// <summary>Executables that must be on the PATH (no extension: "node", "dotnet"…).</summary>
    public List<string>? Commands { get; set; }
}

/// <summary>
/// Dynamic catalog rule: if the software is detected on THIS computer, its controls are added.
/// The repository only holds rules for many vendors and apps; what is shown depends on what is
/// installed on each computer, so the catalog does not describe any particular computer.
/// </summary>
public sealed class Rule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public Detection Detect { get; set; } = new();
    public List<Control> Controls { get; set; } = new();
}

/// <summary>Evaluates the rules against the computer (programs, services, paths, commands) and returns their controls.</summary>
public static class Rules
{
    /// <summary>Computer data used by the rules. Read once per load.</summary>
    public sealed class Machine
    {
        public required List<string> Programs { get; init; }      // "name | publisher"
        public required List<string> Services { get; init; }
        public Func<string, bool> PathExists { get; init; } = RealPathExists;
        public Func<string, bool> CommandExists { get; init; } = RealCommandExists;
    }

    public static List<Control> Expand(IEnumerable<Rule>? rules, Machine? machine = null)
    {
        var list = rules?.ToList() ?? new();
        if (list.Count == 0) return new();
        machine ??= ReadMachine();
        var res = new List<Control>();
        foreach (var r in list)
        {
            if (!Detected(r.Detect, machine)) continue;
            foreach (var c in r.Controls)
            {
                c.Source ??= "Rule: " + r.Name;
                res.Add(c);
            }
        }
        return res;
    }

    public static bool Detected(Detection d, Machine m)
    {
        bool Matches(string? pattern, List<string> data) =>
            !string.IsNullOrWhiteSpace(pattern) && data.Any(x => Regex.IsMatch(x, pattern, RegexOptions.IgnoreCase));
        return Matches(d.Programs, m.Programs)
            || Matches(d.Services, m.Services)
            || (d.Paths?.Any(p => m.PathExists(Environment.ExpandEnvironmentVariables(p))) ?? false)
            || (d.Commands?.Any(m.CommandExists) ?? false);
    }

    // ------------------------------------------------------------------ reading the computer
    public static Machine ReadMachine() => new() { Programs = InstalledPrograms(), Services = ServiceNames() };

    private static List<string> InstalledPrograms()
    {
        var res = new List<string>();
        var sources = new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, view, path) in sources)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var k = root.OpenSubKey(path);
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

    private static List<string> ServiceNames()
    {
        try
        {
            var s = ServiceController.GetServices();
            try { return s.SelectMany(x => new[] { x.ServiceName, x.DisplayName }).ToList(); }
            finally { foreach (var x in s) x.Dispose(); }
        }
        catch { return new(); }
    }

    private static bool RealPathExists(string path)
    {
        if (!path.StartsWith("HK", StringComparison.OrdinalIgnoreCase)) return File.Exists(path) || Directory.Exists(path);
        var i = path.IndexOf(":\\", StringComparison.Ordinal);
        if (i < 0) return false;
        var hive = path[..i].ToUpperInvariant() switch { "HKLM" => RegistryHive.LocalMachine, "HKCU" => RegistryHive.CurrentUser, _ => (RegistryHive?)null };
        if (hive is null) return false;
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive.Value, RegistryView.Registry64);
            using var k = root.OpenSubKey(path[(i + 2)..]);
            return k is not null;
        }
        catch { return false; }
    }

    private static readonly string[] Extensions = { ".exe", ".cmd", ".bat", ".ps1" };

    private static bool RealCommandExists(string command) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Any(dir =>
            {
                try { return Extensions.Any(ext => File.Exists(Path.Combine(Environment.ExpandEnvironmentVariables(dir), command + ext))); }
                catch { return false; }
            });
}
