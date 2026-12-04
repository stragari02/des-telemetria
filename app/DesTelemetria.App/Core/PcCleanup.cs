using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesTelemetria.Core;

/// <summary>A category of files that can be deleted without losing anything important.</summary>
public sealed class CleanupCategory
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Glyph { get; init; } = "\uE74D";
    public bool Admin { get; init; }
    public bool Default { get; init; }
    public string? Note { get; init; }
    /// <summary>Root folders whose CONTENT is cleaned (the root is never deleted).</summary>
    public Func<IEnumerable<string>> Folders { get; init; } = () => Array.Empty<string>();
    /// <summary>Only files older than this (protects what is in use or being installed).</summary>
    public TimeSpan MinAge { get; init; } = TimeSpan.Zero;
    /// <summary>Name filter (e.g. "*.dmp"); "*" = all.</summary>
    public string Pattern { get; init; } = "*";
    /// <summary>Category with its own handling (recycle bin, delivery optimization).</summary>
    public string? Special { get; init; }
    /// <summary>Single files deleted as they are (e.g. pagefile.sys of another Windows).</summary>
    public Func<IEnumerable<string>>? LooseFiles { get; init; }
    /// <summary>Own measuring and cleaning (WSL, Docker commands…). They take priority over Folders.</summary>
    public Func<(long Bytes, int Files)>? Measure { get; init; }
    public Func<IProgress<string>?, CleanupResult>? Run { get; init; }
    /// <summary>Recycle Bin drive (Special = "recyclebin"); null = all.</summary>
    public string? Drive { get; init; }
    /// <summary>What is deleted is neither regenerated nor recoverable (recycle bin, Windows.old, containers…).</summary>
    public bool Irreversible { get; init; }

    // Analysis result
    /// <summary>Why it could not be measured (e.g. «Docker is not running»); null = measured.</summary>
    public string? Error { get; set; }
    public long Bytes { get; set; }
    public int Files { get; set; }
}

public sealed record CleanupResult(long Freed, int Deleted, int Skipped);

/// <summary>
/// PC cleaner: temporary files, caches and system leftovers. It never touches documents, downloads or browser profiles
/// (cookies, history, passwords); it skips files in use and does not follow links/junctions (reparse points).
/// </summary>
public static class PcCleanup
{
    public const string RecycleBin = "recyclebin";

    private static string LA => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string RA => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static string WIN => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static string PD => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    public static List<CleanupCategory> Categories() => new()
    {
        new()
        {
            Id = "temp", Name = T("User temporary files"), Glyph = "\uE7C3", Default = true,
            Description = T("Leftovers that installers and programs leave in %TEMP%. Only those older than 24 hours are deleted."),
            Folders = () => new[] { Path.GetTempPath() }, MinAge = TimeSpan.FromHours(24)
        },
        new()
        {
            Id = "tempwin", Name = T("Windows temporary files"), Glyph = "\uE7C3", Default = true, Admin = true,
            Description = T("C:\\Windows\\Temp. Only those older than 24 hours."),
            Folders = () => new[] { Path.Combine(WIN, "Temp") }, MinAge = TimeSpan.FromHours(24)
        },
        new()
        {
            Id = "browsers", Name = T("Browser cache"), Glyph = "\uE774", Default = true,
            Description = T("Temporary copies of pages and images from Chrome, Edge, Brave, Opera and Firefox. It does NOT delete cookies, history or passwords."),
            Note = T("Close the browsers to free more: files in use are skipped."),
            Folders = () => BrowserCaches(LA, RA)
        },
        new()
        {
            Id = "apps", Name = T("App cache (VS Code, Discord, Slack, Teams)"), Glyph = "\uE8A9", Default = true,
            Description = T("Caches of Chromium/Electron based apps. They regenerate by themselves; no messages or settings are lost."),
            Note = T("Close those apps to free more."),
            Folders = () => AppCaches(LA, RA)
        },
        new()
        {
            Id = "dumps", Name = T("Crash memory dumps"), Glyph = "\uE7BA", Default = true,
            Description = T(".dmp files created when a program or Windows crashes. They take a lot of space and are almost never used."),
            Folders = () => new[] { Path.Combine(LA, "CrashDumps"), Path.Combine(WIN, "Minidump"), Path.Combine(WIN, "LiveKernelReports") }
        },
        new()
        {
            Id = "wer", Name = T("Windows error reports"), Glyph = "\uE9D9", Default = true,
            Description = T("Crash reports saved by Windows Error Reporting (pending to send or already sent)."),
            Folders = () => new[] { Path.Combine(LA, @"Microsoft\Windows\WER"), Path.Combine(PD, @"Microsoft\Windows\WER\ReportArchive"), Path.Combine(PD, @"Microsoft\Windows\WER\ReportQueue") }
        },
        new()
        {
            Id = "update", Name = T("Old Windows Update downloads"), Glyph = "\uE895", Default = true, Admin = true,
            Description = T("Installers of updates already applied (SoftwareDistribution\\Download). Only those older than 10 days."),
            Folders = () => new[] { Path.Combine(WIN, @"SoftwareDistribution\Download") }, MinAge = TimeSpan.FromDays(10)
        },
        new()
        {
            Id = "do", Name = T("Delivery Optimization cache"), Glyph = "\uE896", Default = true, Admin = true,
            Description = T("Update fragments that Windows keeps to share. It is deleted with the official Windows tool."),
            Folders = () => new[] { Path.Combine(WIN, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"),
                                    Path.Combine(WIN, @"SoftwareDistribution\DeliveryOptimization") },
            Special = "do"
        },
        new()
        {
            Id = "thumbnails", Name = T("Thumbnail cache"), Glyph = "\uE91B",
            Description = T("Image previews of File Explorer. They regenerate when the folders are opened (they will be slower at first)."),
            Note = T("File Explorer keeps some in use: those are skipped."),
            Folders = () => new[] { Path.Combine(LA, @"Microsoft\Windows\Explorer") }, Pattern = "thumbcache_*.db"
        },
        new()
        {
            Id = "logs", Name = T("Old Windows logs"), Glyph = "\uE7C3", Admin = true,
            Description = T("Log files (.log, .etl, .cab) in C:\\Windows\\Logs older than 30 days."),
            Folders = () => new[] { Path.Combine(WIN, "Logs") }, MinAge = TimeSpan.FromDays(30)
        },
        new()
        {
            Id = "dev", Name = T("Development caches (npm, NuGet, pip, yarn)"), Glyph = "\uE943",
            Description = T("Downloaded packages kept so they are not downloaded again. It does not affect your projects."),
            Note = T("The next build or install will download again what it needs (slower the first time)."),
            Folders = () => new[] { Path.Combine(LA, "npm-cache"), Path.Combine(LA, @"NuGet\v3-cache"), Path.Combine(LA, @"NuGet\plugins-cache"),
                                    Path.Combine(LA, @"pip\cache"), Path.Combine(LA, @"Yarn\Cache") }
        },
        new()
        {
            Id = RecycleBin, Name = T("Recycle Bin"), Glyph = "\uE74D", Special = RecycleBin, Irreversible = true,
            Description = T("Empties the Recycle Bin of all drives. What is inside is permanently deleted."),
            Note = T("Irreversible: review the Recycle Bin first if you are not sure.")
        },
    };

    /// <summary>Browser caches of a profile (LA = AppData\Local, RA = AppData\Roaming); also from another Windows.</summary>
    internal static IEnumerable<string> BrowserCaches(string LA, string RA)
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
            var profiles = new List<string> { b };
            try { profiles.AddRange(Directory.GetDirectories(b).Where(d => Path.GetFileName(d) is "Default" || Path.GetFileName(d).StartsWith("Profile "))); } catch { }
            foreach (var p in profiles)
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

    internal static IEnumerable<string> AppCaches(string LA, string RA)
    {
        var apps = new[] { Path.Combine(RA, "Code"), Path.Combine(RA, "discord"), Path.Combine(RA, "Slack"), Path.Combine(RA, @"Microsoft\Teams") };
        var sub = new[] { "Cache", "Code Cache", "GPUCache", "CachedData", "DawnGraphiteCache", "DawnWebGPUCache", @"Service Worker\CacheStorage" };
        foreach (var a in apps.Where(Directory.Exists))
            foreach (var s in sub)
            {
                var d = Path.Combine(a, s);
                if (Directory.Exists(d)) yield return d;
            }
        // New Teams (Store package)
        var pk = Path.Combine(LA, "Packages");
        if (Directory.Exists(pk))
            foreach (var t in Directory.GetDirectories(pk, "MSTeams_*"))
            {
                var d = Path.Combine(t, @"LocalCache\Microsoft\MSTeams\EBWebView\Default\Cache");
                if (Directory.Exists(d)) yield return d;
            }
    }

    // ------------------------------------------------------------------ analysis
    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, ReturnSpecialDirectories = false
    };

    private static IEnumerable<FileInfo> Files(CleanupCategory c)
    {
        var limit = DateTime.Now - c.MinAge;
        foreach (var root in c.Folders().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root) || IsReparse(root) || Forbidden(root)) continue;
            IEnumerable<string> fs;
            try { fs = Directory.EnumerateFiles(root, c.Pattern, Options); } catch { continue; }
            foreach (var f in fs)
            {
                FileInfo fi;
                try { fi = new FileInfo(f); if (!fi.Exists) continue; } catch { continue; }
                if (c.MinAge > TimeSpan.Zero && fi.LastWriteTime > limit) continue;
                yield return fi;
            }
        }
    }

    /// <summary>Safeguard: never clean drive roots or whole personal or system folders.</summary>
    private static bool Forbidden(string path)
    {
        string N(string s) => Path.GetFullPath(s).TrimEnd('\\').ToLowerInvariant();
        var r = N(path);
        if (Path.GetPathRoot(r)!.TrimEnd('\\').ToLowerInvariant() == r) return true;
        var forbidden = new[]
        {
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Windows, Environment.SpecialFolder.System,
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.Desktop, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.MyPictures
        }.Select(Environment.GetFolderPath).Where(s => s.Length > 0).Select(N);
        return forbidden.Contains(r) || r == N(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
    }

    private static bool IsReparse(string path)
    {
        try { return new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint); } catch { return true; }
    }

    private static IEnumerable<FileInfo> Loose(CleanupCategory c)
    {
        if (c.LooseFiles is null) yield break;
        foreach (var s in c.LooseFiles().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            FileInfo fi;
            try { fi = new FileInfo(s); if (!fi.Exists || fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; } catch { continue; }
            yield return fi;
        }
    }

    public static void Analyze(CleanupCategory c)
    {
        if (c.Measure is not null)
        {
            try { (c.Bytes, c.Files) = c.Measure(); c.Error = null; } catch (Exception ex) { c.Bytes = 0; c.Files = 0; c.Error = ex.Message; }
            return;
        }
        if (c.Special == RecycleBin)
        {
            var i = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            if (SHQueryRecycleBin(c.Drive, ref i) == 0) { c.Bytes = i.i64Size; c.Files = (int)i.i64NumItems; }
            return;
        }
        long b = 0; var n = 0;
        foreach (var f in Files(c).Concat(Loose(c))) { try { b += f.Length; n++; } catch { } }
        c.Bytes = b; c.Files = n;
    }

    // ------------------------------------------------------------------ cleaning
    public static CleanupResult Clean(CleanupCategory c, IProgress<string>? p = null)
    {
        if (c.Run is not null)
        {
            var r = c.Run(p);
            Analyze(c);
            return r;
        }
        if (c.Special == RecycleBin)
        {
            Analyze(c);
            var before = c.Bytes;
            var r = SHEmptyRecycleBin(IntPtr.Zero, c.Drive, 0x1 | 0x2 | 0x4); // no confirmation, no progress, no sound
            return r == 0 || before == 0 ? new(before, c.Files, 0) : new(0, 0, c.Files);
        }
        if (c.Special == "do")
        {
            Analyze(c);
            var before = c.Bytes;
            try
            {
                using var pr = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"Delete-DeliveryOptimizationCache -Force\"")
                { CreateNoWindow = true, UseShellExecute = false })!;
                pr.WaitForExit(120_000);
            }
            catch { }
            Analyze(c);
            return new(Math.Max(0, before - c.Bytes), 0, 0);
        }

        long freed = 0; int deleted = 0, skipped = 0;
        foreach (var f in Files(c).Concat(Loose(c)).ToList())
        {
            try
            {
                var len = f.Length;
                if (f.IsReadOnly) f.IsReadOnly = false;
                f.Delete();
                freed += len; deleted++;
                if (deleted % 200 == 0) p?.Report(T("{0}: {1} files deleted…", c.Name, deleted));
            }
            catch { skipped++; } // in use or no permission
        }
        // Remove empty subfolders (never the root)
        foreach (var root in c.Folders().Where(Directory.Exists))
        {
            if (IsReparse(root) || Forbidden(root)) continue;
            List<string> dirs;
            try { dirs = Directory.EnumerateDirectories(root, "*", Options).OrderByDescending(d => d.Length).ToList(); } catch { continue; }
            foreach (var d in dirs)
                try { if (!IsReparse(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d, false); } catch { }
        }
        Analyze(c);
        return new(freed, deleted, skipped);
    }

    // ------------------------------------------------------------------ disk
    public static (long Free, long Total) Disk(string drive = "C:\\")
    {
        try { var d = new DriveInfo(drive); return (d.AvailableFreeSpace, d.TotalSize); } catch { return (0, 0); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQUERYRBINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);
}
