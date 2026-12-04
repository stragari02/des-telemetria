using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public sealed record BrokenShortcut(string Path, string Target, string Location, bool Recent);
public sealed record BrokenLink(string Path, string Target, bool IsDirectory);
public sealed record PathEntry(string Scope, int Index, string Entry, string Problem);
public sealed record Orphan(string Name, string Publisher, List<string> Reasons, string Key);

/// <summary>
/// Broken shortcuts and links, useless PATH entries and orphan uninstallers
/// (ported from the maintenance kit). Actions return their backup record.
/// </summary>
public static class ShortcutsAndPaths
{
    public const string Tool = "Shortcuts and paths";

    private static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    // ------------------------------------------------------------------ shortcuts (.lnk)
    public static List<(string Name, string Path, bool Recent)> Locations()
    {
        string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var l = new List<(string, string, bool)>
        {
            (T("Desktop"), F(Environment.SpecialFolder.Desktop), false),
            (T("Public desktop"), F(Environment.SpecialFolder.CommonDesktopDirectory), false),
            (T("Start menu"), F(Environment.SpecialFolder.StartMenu), false),
            (T("Start menu (all users)"), F(Environment.SpecialFolder.CommonStartMenu), false),
            (T("Startup"), F(Environment.SpecialFolder.Startup), false),
            (T("Startup (all users)"), F(Environment.SpecialFolder.CommonStartup), false),
            (T("Taskbar"), Path.Combine(F(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch"), false),
            (T("Recent"), F(Environment.SpecialFolder.Recent), true),
        };
        return l.Where(u => u.Item2.Length > 0 && Directory.Exists(u.Item2)).DistinctBy(u => u.Item2.ToLowerInvariant()).ToList();
    }

    public static (List<BrokenShortcut> Broken, int Checked) BrokenShortcuts() => BrokenShortcuts(Locations());

    public static (List<BrokenShortcut> Broken, int Checked) BrokenShortcuts(IEnumerable<(string Name, string Path, bool Recent)> locations)
    {
        var broken = new List<BrokenShortcut>();
        var checkedCount = 0;
        dynamic? sh = null;
        try { sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!); } catch { }
        if (sh is null) return (broken, 0);
        try
        {
            foreach (var (name, path, recent) in locations)
            {
                var op = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = !recent };
                foreach (var lnk in Directory.EnumerateFiles(path, "*.lnk", op))
                {
                    checkedCount++;
                    string target;
                    try { dynamic a = sh.CreateShortcut(lnk); target = Environment.ExpandEnvironmentVariables((string)a.TargetPath ?? ""); }
                    catch { continue; }
                    // No target: "advertised" shortcut (MSI/UWP) or a shell item → not judged.
                    if (target.Length == 0) continue;
                    if (target.StartsWith(@"\\")) continue;                                   // network share: may be disconnected
                    if (target.Length < 3 || target[1] != ':' || target[2] != '\\') continue;  // URL / protocol
                    if (!Directory.Exists(target[..3])) continue;                             // drive not connected (USB…)
                    if (Exists(target)) continue;
                    broken.Add(new(lnk, target, name, recent));
                }
            }
        }
        finally { Marshal.FinalReleaseComObject(sh); }
        return (broken, checkedCount);
    }

    // ------------------------------------------------------------------ symbolic links and junctions
    public static (List<BrokenLink> Broken, int Checked) BrokenLinks(IEnumerable<string> roots, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        var broken = new List<BrokenLink>();
        var checkedCount = 0; var folders = 0;
        var stack = new Stack<DirectoryInfo>(roots.Where(Directory.Exists).Select(r => new DirectoryInfo(r)));
        var op = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        while (stack.Count > 0)
        {
            cancel.ThrowIfCancellationRequested();
            var d = stack.Pop();
            if (++folders % 5000 == 0) progress?.Report(T("Links: {0:N0} folders checked · {1}", folders, d.FullName));
            IEnumerable<FileSystemInfo> children;
            try { children = d.EnumerateFileSystemInfos("*", op).ToList(); } catch { continue; }
            foreach (var h in children)
            {
                var isDir = (h.Attributes & FileAttributes.Directory) != 0;
                if ((h.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    if (isDir && h.Name is not ".git" and not "$Recycle.Bin" and not "System Volume Information") stack.Push((DirectoryInfo)h);
                    continue;
                }
                checkedCount++;
                string? t;
                try { t = h.LinkTarget; } catch { continue; }
                if (string.IsNullOrEmpty(t)) continue;                       // e.g. OneDrive (reparse point with no target)
                if (t.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) continue;  // volume mount point
                var abs = Path.IsPathRooted(t) ? t : Path.Combine(Path.GetDirectoryName(h.FullName)!, t);
                if (abs.StartsWith(@"\\") || (abs.Length >= 3 && !Directory.Exists(abs[..3]))) continue;   // network or drive not connected
                if (!Exists(abs)) broken.Add(new(h.FullName, t, isDir));
            }
        }
        return (broken, checkedCount);
    }

    // ------------------------------------------------------------------ PATH
    private const string UserKey = "Environment";
    private const string SystemKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    private static RegistryKey? Open(string scope, bool write) => scope == "User"
        ? Registry.CurrentUser.OpenSubKey(UserKey, write)
        : Registry.LocalMachine.OpenSubKey(SystemKey, write);

    /// <summary>RAW PATH value (without expanding %VARIABLES%) and its registry kind.</summary>
    public static (string Value, RegistryValueKind Kind) ReadPath(string scope)
    {
        using var k = Open(scope, false);
        if (k?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string v) return ("", RegistryValueKind.ExpandString);
        return (v, k.GetValueKind("Path"));
    }

    public static (List<PathEntry> Problems, Dictionary<string, int> Entries) PathProblems()
    {
        var problems = new List<PathEntry>();
        var totals = new Dictionary<string, int>();
        // The effective PATH is Machine + User: a duplicate can be in both.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scope in new[] { "Machine", "User" })
        {
            var parts = ReadPath(scope).Value.Split(';');
            totals[scope] = parts.Count(p => p.Trim().Length > 0);
            for (var i = 0; i < parts.Length; i++)
            {
                var e = parts[i].Trim();
                if (e.Length == 0) { if (i < parts.Length - 1) problems.Add(new(scope, i, parts[i], T("Empty entry"))); continue; }
                var exp = Environment.ExpandEnvironmentVariables(e).TrimEnd('\\');
                if (!seen.Add(exp)) { problems.Add(new(scope, i, parts[i], T("Duplicate (already appears earlier in the PATH)"))); continue; }
                if (exp.Contains('%')) continue;                                                        // undefined variable: not judged
                if (exp.Length >= 3 && exp[1] == ':' && !Directory.Exists(exp[..3])) continue;          // drive not connected
                if (!Directory.Exists(exp)) problems.Add(new(scope, i, parts[i], T("The folder does not exist")));
            }
        }
        return (problems, totals);
    }

    /// <summary>Removes the given entries from the PATH keeping its kind (REG_EXPAND_SZ) and returns the backup.</summary>
    public static JsonObject RemoveFromPath(string scope, IReadOnlyCollection<PathEntry> remove)
    {
        var (value, kind) = ReadPath(scope);
        var parts = value.Split(';');
        foreach (var q in remove)
            if (q.Index >= parts.Length || parts[q.Index] != q.Entry)
                throw new InvalidOperationException(T("The {0} PATH has changed since the analysis; analyze again.", ScopeName(scope)));
        var indexes = remove.Select(q => q.Index).ToHashSet();
        var updated = string.Join(";", parts.Where((_, i) => !indexes.Contains(i)));
        using (var k = Open(scope, true) ?? throw new UnauthorizedAccessException(scope == "Machine" ? T("Could not open the PATH key (requires administrator)") : T("Could not open the PATH key")))
            k.SetValue("Path", updated, kind == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
        NotifyEnvironmentChange();
        return new JsonObject
        {
            ["Id"] = $"PATH-{scope}-{DateTime.Now:yyyyMMddHHmmssfff}", ["Type"] = "PathEnv", ["Scope"] = scope,
            ["Value"] = value, ["Kind"] = kind.ToString(), ["Removed"] = new JsonArray(remove.Select(q => (JsonNode)JsonValue.Create(q.Entry)!).ToArray()),
            ["Date"] = DateTime.Now.ToString("o"), ["Tool"] = Tool, ["Reason"] = "missing or duplicate entries",
        };
    }

    public static void RestorePath(JsonObject b)
    {
        var scope = b["Scope"]!.GetValue<string>();
        var kind = Enum.TryParse<RegistryValueKind>(b["Kind"]?.GetValue<string>(), out var t) ? t : RegistryValueKind.ExpandString;
        using (var k = Open(scope, true) ?? throw new UnauthorizedAccessException(T("Could not open the PATH key")))
            k.SetValue("Path", b["Value"]!.GetValue<string>(), kind);
        NotifyEnvironmentChange();
    }

    public static string ScopeName(string scope) => scope == "User" ? T("user") : T("system");

    /// <summary>WM_SETTINGCHANGE "Environment": apps opened from now on see the new PATH.</summary>
    private static void NotifyEnvironmentChange() =>
        SendMessageTimeout((IntPtr)0xFFFF, 0x001A, IntPtr.Zero, "Environment", 0x0002, 3000, out _);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    // ------------------------------------------------------------------ orphan uninstallers
    public static (List<Orphan> Orphans, int Programs) Orphans()
    {
        var res = new List<Orphan>();
        var n = 0;
        var sources = new (RegistryHive Hive, RegistryView View, string Label)[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, @"HKLM\WOW6432Node"),
            (RegistryHive.CurrentUser, RegistryView.Registry64, "HKCU"),
        };
        foreach (var (hive, view, label) in sources)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var u = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (u is null) continue;
                foreach (var keyName in u.GetSubKeyNames())
                {
                    using var k = u.OpenSubKey(keyName);
                    if (k?.GetValue("DisplayName") is not string name || name.Length == 0) continue;
                    n++;
                    var reasons = new List<string>();
                    if (k.GetValue("InstallLocation") is string loc && loc.Trim('"', ' ').Length > 0)
                    {
                        var l = Environment.ExpandEnvironmentVariables(loc.Trim('"', ' '));
                        if (Path.IsPathRooted(l) && !l.StartsWith(@"\\") && Directory.Exists(Path.GetPathRoot(l)) && !Exists(l))
                            reasons.Add(T("The install folder does not exist: {0}", l));
                    }
                    if (k.GetValue("UninstallString") is string us && us.Length > 0 && !us.Contains("msiexec", StringComparison.OrdinalIgnoreCase)
                        && Executable(us) is { } exe && Path.IsPathRooted(exe) && Directory.Exists(Path.GetPathRoot(exe)) && !File.Exists(exe))
                        reasons.Add(T("The uninstaller does not exist: {0}", exe));
                    if (reasons.Count > 0)
                        res.Add(new(name, k.GetValue("Publisher") as string ?? "", reasons, $@"{label}\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{keyName}"));
                }
            }
            catch { }
        }
        return (res.OrderBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), n);
    }

    /// <summary>Executable path of a command line ("C:\a b\x.exe" /S or C:\x\unins000.exe /SILENT).</summary>
    internal static string? Executable(string cmd)
    {
        cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (cmd.StartsWith('"')) { var f = cmd.IndexOf('"', 1); return f > 1 ? cmd[1..f] : null; }
        var i = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? cmd[..(i + 4)] : cmd.Split(' ')[0];
    }
}
