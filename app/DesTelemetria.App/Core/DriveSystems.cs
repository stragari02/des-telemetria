using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public enum SystemKind { CurrentWindows, InstalledWindows, PreviousWindows, WslLinux, Docker, NativeLinux, MacOs }

/// <param name="Location">Drive root (Windows), Windows.old folder, WSL distribution name…</param>
/// <param name="Disk">WSL/Docker .vhdx file (to compact it), if any.</param>
public sealed record DetectedSystem(SystemKind Kind, string Name, string Detail, string Location, string? Disk = null)
{
    /// <summary>Linux or macOS on a partition with no letter: Windows cannot read it, it is only reported.</summary>
    public bool Cleanable => Kind is not (SystemKind.NativeLinux or SystemKind.MacOs);
}

public sealed class DiskDrive
{
    public required string Root { get; init; }
    public string Letter => Root.TrimEnd('\\');
    public string Label { get; init; } = "";
    public string Format { get; init; } = "";
    /// <summary>Fixed or Removable (translate with T() to show it).</summary>
    public string Kind { get; init; } = "";
    public string Media { get; init; } = "";
    public long Total { get; init; }
    public long Free { get; init; }
    public List<DetectedSystem> Systems { get; } = new();
}

/// <summary>
/// The computer's drives and the operating systems they contain, with a SPECIFIC cleanup for each system:
///  · Running Windows: the PC cleaner categories.
///  · Another Windows installed on another drive (not running): its temporary files, caches, dumps, Windows Update, pagefile…
///  · Windows.old (previous installation).
///  · Linux on WSL: package manager cache (apt, dnf, pacman, apk, zypper), journal, /tmp and compacting the virtual disk.
///  · Docker (Desktop/WSL): build cache, dangling images, stopped containers and compacting its virtual disk.
///  · Linux or macOS on partitions with no letter: report only (Windows cannot read them).
/// Only temporary files and caches that regenerate are deleted; what is irreversible is marked and unchecked by default.
/// </summary>
public static class DriveSystems
{
    private static string CurrentSystem => Path.GetPathRoot(Environment.SystemDirectory)!;

    // ------------------------------------------------------------------ drives
    public static List<DiskDrive> Drives()
    {
        var r = new List<DiskDrive>();
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady))
        {
            var u = new DiskDrive
            {
                Root = d.RootDirectory.FullName, Label = d.VolumeLabel, Format = d.DriveFormat, Total = d.TotalSize, Free = d.AvailableFreeSpace,
                Kind = d.DriveType == DriveType.Removable ? "Removable" : "Fixed", Media = DiskSpace.MediaType(d.RootDirectory.FullName),
            };
            u.Systems.AddRange(DetectIn(u.Root, u.Root.Equals(CurrentSystem, StringComparison.OrdinalIgnoreCase)));
            r.Add(u);
        }
        foreach (var s in Wsl())
            r.FirstOrDefault(u => s.Disk is not null && s.Disk.StartsWith(u.Root, StringComparison.OrdinalIgnoreCase))?.Systems.Add(s);
        return r;
    }

    /// <summary>Windows (running or installed and not running) and Windows.old on a root.</summary>
    public static List<DetectedSystem> DetectIn(string root, bool isCurrentSystem)
    {
        var r = new List<DetectedSystem>();
        var win = Path.Combine(root, "Windows");
        if (isCurrentSystem)
            r.Add(new(SystemKind.CurrentWindows, T("{0} (running)", WindowsVersion(win)), T("The Windows you are using now"), root));
        else if (File.Exists(Path.Combine(win, "explorer.exe")) && Directory.Exists(Path.Combine(win, "System32")))
            r.Add(new(SystemKind.InstalledWindows, T("{0} (installed, not running)", WindowsVersion(win)),
                      T("Another Windows installation on this drive. Its temporary files and caches are cleaned without starting it."), root));
        var old = Path.Combine(root, "Windows.old");
        if (Directory.Exists(Path.Combine(old, "Windows")))
            r.Add(new(SystemKind.PreviousWindows, T("Previous Windows (Windows.old, {0})", WindowsVersion(Path.Combine(old, "Windows"))),
                      T("Copy of the previous installation that an update leaves · since {0:d}", Directory.GetCreationTime(old)), old));
        return r;
    }

    private static string WindowsVersion(string windowsFolder)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(Path.Combine(windowsFolder, "System32", "ntoskrnl.exe"));
            // The «major» version of the resource can be 6.2 for compatibility: the build number is what is reliable.
            var build = v.FileBuildPart;
            var name = build switch
            {
                >= 22000 => "Windows 11", >= 10240 => "Windows 10", >= 9600 => "Windows 8.1", >= 9200 => "Windows 8",
                >= 7600 => "Windows 7", >= 6000 => "Windows Vista", _ => "Windows"
            };
            return build > 0 ? T("{0} (build {1})", name, build) : name;
        }
        catch { return "Windows"; }
    }

    /// <summary>Registered WSL distributions and the Docker Desktop data disk.</summary>
    public static List<DetectedSystem> Wsl()
    {
        var r = new List<DetectedSystem>();
        try
        {
            using var lxss = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            foreach (var id in lxss?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var k = lxss!.OpenSubKey(id);
                if (k?.GetValue("DistributionName") is not string name) continue;
                var bas = (k.GetValue("BasePath") as string ?? "").Replace(@"\\?\", "");
                var vhdx = Directory.Exists(bas) ? Directory.EnumerateFiles(bas, "*.vhdx").FirstOrDefault() : null;
                if (name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase)) continue;   // handled as Docker
                r.Add(new(SystemKind.WslLinux, T("Linux on WSL: {0}", name),
                          vhdx is null ? T("WSL distribution") : T("Virtual disk {0} · {1}", Path.GetFileName(vhdx), Processes.Bytes(Size(vhdx))), name, vhdx));
            }
        }
        catch { }
        var docker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Docker\wsl\disk\docker_data.vhdx");
        if (!File.Exists(docker)) docker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Docker\wsl\data\ext4.vhdx");
        if (File.Exists(docker))
            r.Add(new(SystemKind.Docker, T("Docker (Linux on WSL)"), T("Docker Desktop images, containers and cache · virtual disk {0}", Processes.Bytes(Size(docker))), "docker", docker));
        return r;
    }

    private static long Size(string f) { try { return new FileInfo(f).Length; } catch { return 0; } }

    /// <summary>Linux or macOS partitions with no drive letter (Windows cannot read them).</summary>
    public static List<DetectedSystem> SystemsWithoutLetter()
    {
        var r = new List<DetectedSystem>();
        var kinds = new Dictionary<string, (SystemKind K, string N)>(StringComparer.OrdinalIgnoreCase)
        {
            ["{0FC63DAF-8483-4772-8E79-3D69D8477DE4}"] = (SystemKind.NativeLinux, T("Linux (data)")),
            ["{4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709}"] = (SystemKind.NativeLinux, T("Linux (x86-64 root)")),
            ["{E6D6D379-F507-44C2-A23C-238F2A3DF928}"] = (SystemKind.NativeLinux, "Linux (LVM)"),
            ["{933AC7E1-2EB4-4F13-B844-0E14E2AEF915}"] = (SystemKind.NativeLinux, "Linux (/home)"),
            ["{7C3457EF-0000-11AA-AA11-00306543ECAC}"] = (SystemKind.MacOs, "macOS (APFS)"),
            ["{48465300-0000-11AA-AA11-00306543ECAC}"] = (SystemKind.MacOs, "macOS (HFS+)"),
        };
        try
        {
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DiskNumber, PartitionNumber, Size, GptType, MbrType FROM MSFT_Partition");
            foreach (var o in s.Get())
                using (o)
                {
                    var gpt = o["GptType"] as string ?? "";
                    var mbr = o["MbrType"] is { } m ? Convert.ToInt32(m) : 0;
                    (SystemKind K, string N)? t = kinds.TryGetValue(gpt, out var x) ? x : mbr switch { 0x83 => (SystemKind.NativeLinux, "Linux"), 0x8E => (SystemKind.NativeLinux, "Linux (LVM)"), 0xAF => (SystemKind.MacOs, "macOS (HFS+)"), _ => null };
                    if (t is null) continue;
                    var loc = T("Disk {0}, partition {1}", o["DiskNumber"], o["PartitionNumber"]);
                    r.Add(new(t.Value.K, t.Value.N, $"{loc} · {Processes.Bytes(Convert.ToInt64(o["Size"]))}", loc));
                }
        }
        catch { }
        return r;
    }

    // ------------------------------------------------------------------ cleanup per system
    public static List<CleanupCategory> Cleanup(DetectedSystem s) => s.Kind switch
    {
        SystemKind.CurrentWindows => PcCleanup.Categories(),
        SystemKind.InstalledWindows => InstalledWindows(s.Location),
        SystemKind.PreviousWindows => PreviousWindows(s.Location),
        SystemKind.WslLinux => WslLinux(s.Location, s.Disk),
        SystemKind.Docker => Docker(s.Disk),
        _ => new()
    };

    /// <summary>Instructions to clean a system that Windows cannot read.</summary>
    public static string Instructions(DetectedSystem s) => s.Kind switch
    {
        SystemKind.NativeLinux => T("Start that Linux and run: sudo apt clean (or dnf clean all / pacman -Sc), sudo journalctl --vacuum-time=7d, and empty ~/.cache if it takes a lot."),
        SystemKind.MacOs => T("Start macOS and use System Settings › General › Storage; empty the Trash and ~/Library/Caches of the apps you no longer use."),
        _ => ""
    };

    /// <summary>Another Windows installed on <paramref name="r"/> (not running): same categories as the PC cleaner, with paths of that drive and all its users.</summary>
    public static List<CleanupCategory> InstalledWindows(string r)
    {
        var win = Path.Combine(r, "Windows");
        IEnumerable<string> Profiles()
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
        var note = T("Other users' profiles and the folders of that Windows usually require administrator.");
        return new()
        {
            new() { Id = "o-temp", Name = T("Users' temporary files"), Glyph = "\uE7C3", Default = true, Admin = true, Note = note,
                    Description = T("AppData\\Local\\Temp of each user of that Windows."), Folders = () => Profiles().Select(p => Path.Combine(LA(p), "Temp")) },
            new() { Id = "o-tempwin", Name = T("Windows temporary files"), Glyph = "\uE7C3", Default = true, Admin = true,
                    Description = $"{Path.Combine(win, "Temp")}.", Folders = () => new[] { Path.Combine(win, "Temp") } },
            new() { Id = "o-browsers", Name = T("Browser cache"), Glyph = "\uE774", Default = true, Admin = true, Note = note,
                    Description = T("Temporary copies of pages from Chrome, Edge, Brave, Opera and Firefox of each user. It does NOT delete cookies, history or passwords."),
                    Folders = () => Profiles().SelectMany(p => PcCleanup.BrowserCaches(LA(p), RA(p))) },
            new() { Id = "o-apps", Name = T("App cache (VS Code, Discord, Slack, Teams)"), Glyph = "\uE8A9", Default = true, Admin = true, Note = note,
                    Description = T("Caches of Electron apps of each user. They regenerate by themselves."),
                    Folders = () => Profiles().SelectMany(p => PcCleanup.AppCaches(LA(p), RA(p))) },
            new() { Id = "o-dumps", Name = T("Memory dumps"), Glyph = "\uE7BA", Default = true, Admin = true,
                    Description = T("MEMORY.DMP, minidumps and dumps of programs that crashed."),
                    Folders = () => new[] { Path.Combine(win, "Minidump"), Path.Combine(win, "LiveKernelReports") }.Concat(Profiles().Select(p => Path.Combine(LA(p), "CrashDumps"))),
                    LooseFiles = () => new[] { Path.Combine(win, "MEMORY.DMP") } },
            new() { Id = "o-wer", Name = T("Error reports"), Glyph = "\uE9D9", Default = true, Admin = true,
                    Description = T("Windows Error Reporting crash reports."),
                    Folders = () => new[] { Path.Combine(r, @"ProgramData\Microsoft\Windows\WER\ReportArchive"), Path.Combine(r, @"ProgramData\Microsoft\Windows\WER\ReportQueue") }
                                     .Concat(Profiles().Select(p => Path.Combine(LA(p), @"Microsoft\Windows\WER"))) },
            new() { Id = "o-update", Name = T("Windows Update downloads"), Glyph = "\uE895", Default = true, Admin = true,
                    Description = T("Downloaded update installers (SoftwareDistribution\\Download). That Windows downloads them again if it needs them."),
                    Folders = () => new[] { Path.Combine(win, @"SoftwareDistribution\Download") } },
            new() { Id = "o-do", Name = T("Delivery Optimization cache"), Glyph = "\uE896", Default = true, Admin = true,
                    Description = T("Update fragments kept to share with other computers."),
                    Folders = () => new[] { Path.Combine(win, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache") } },
            new() { Id = "o-thumbnails", Name = T("Thumbnail cache"), Glyph = "\uE91B", Default = true, Admin = true,
                    Description = T("File Explorer previews of each user."), Pattern = "thumbcache_*.db",
                    Folders = () => Profiles().Select(p => Path.Combine(LA(p), @"Microsoft\Windows\Explorer")) },
            new() { Id = "o-logs", Name = T("Old logs"), Glyph = "\uE7C3", Admin = true,
                    Description = T("Logs in Windows\\Logs (CBS, DISM…) older than 30 days."), MinAge = TimeSpan.FromDays(30),
                    Folders = () => new[] { Path.Combine(win, "Logs") } },
            new() { Id = "o-pagefile", Name = T("Paging file and swapfile"), Glyph = "\uE964", Default = true, Admin = true,
                    Description = T("pagefile.sys and swapfile.sys of that drive. That Windows creates them again when it starts."),
                    Note = T("If the Windows you use now has its paging file on this drive, it is in use and is skipped."),
                    LooseFiles = () => new[] { Path.Combine(r, "pagefile.sys"), Path.Combine(r, "swapfile.sys") } },
            new() { Id = "o-hiber", Name = T("Hibernation file"), Glyph = "\uE708", Admin = true, Irreversible = true,
                    Description = T("hiberfil.sys of that drive. That Windows recreates it when it starts."),
                    Note = T("If that Windows was left HIBERNATED, it will lose the open session (the programs it had open and what was not saved)."),
                    LooseFiles = () => new[] { Path.Combine(r, "hiberfil.sys") } },
            new() { Id = "o-recyclebin", Name = T("Recycle Bin of drive {0}", r.TrimEnd('\\')), Glyph = "\uE74D", Special = PcCleanup.RecycleBin, Drive = r, Irreversible = true,
                    Description = T("Empties the Recycle Bin of this drive (of every Windows that uses it). What it contains is permanently deleted.") },
        };
    }

    /// <summary>Windows.old: deleted whole (with takeown/icacls, because it belongs to TrustedInstaller).</summary>
    public static List<CleanupCategory> PreviousWindows(string folder) => new()
    {
        new()
        {
            Id = "old", Name = T("Previous Windows installation (Windows.old)"), Glyph = "\uE7F8", Admin = true, Irreversible = true,
            Description = T("Full copy of the previous Windows. It is used to go back to the previous version and to recover files that were not migrated."),
            Note = T("After deleting it you can no longer «Go back to the previous version». Check Windows.old\\Users first in case something of yours is left."),
            Measure = () => FolderSize(folder),
            Run = p =>
            {
                var (before, n) = FolderSize(folder);
                p?.Report(T("Taking ownership of Windows.old…"));
                Run("takeown.exe", $"/F \"{folder}\" /R /A /D Y", 1_800_000);
                p?.Report(T("Granting permissions…"));
                Run("icacls.exe", $"\"{folder}\" /grant *S-1-5-32-544:F /T /C /Q", 1_800_000);
                p?.Report(T("Deleting Windows.old…"));
                Run("cmd.exe", $"/c rd /s /q \"{folder}\"", 1_800_000);
                var (after, _) = FolderSize(folder);
                return new(Math.Max(0, before - after), n, Directory.Exists(folder) ? 1 : 0);
            }
        }
    };

    // ------------------------------------------------------------------ Linux on WSL
    private const string PackageCaches = "/var/cache/apt/archives /var/cache/dnf /var/cache/yum /var/cache/pacman/pkg /var/cache/apk /var/cache/zypp/packages";

    public static List<CleanupCategory> WslLinux(string distro, string? vhdx)
    {
        var l = new List<CleanupCategory>
        {
            new()
            {
                Id = "wsl-packages", Name = T("Package manager cache"), Glyph = "\uE7B8", Default = true,
                Description = T("Already installed .deb/.rpm/.pkg packages kept just in case (apt clean, dnf clean all, pacman -Scc, apk cache clean, zypper clean)."),
                Measure = () => (Du(distro, PackageCaches), 0),
                Run = p => Linux(distro, "command -v apt-get >/dev/null && apt-get clean; command -v dnf >/dev/null && dnf clean all -q; command -v yum >/dev/null && yum clean all -q; " +
                                         "command -v pacman >/dev/null && yes | pacman -Scc >/dev/null; command -v apk >/dev/null && apk cache clean; command -v zypper >/dev/null && zypper -q clean -a; true",
                                 () => Du(distro, PackageCaches), p)
            },
            new()
            {
                Id = "wsl-journal", Name = T("System logs (journal)"), Glyph = "\uE7C3", Default = true,
                Description = T("systemd logs older than 7 days (journalctl --vacuum-time=7d)."),
                Measure = () => (Du(distro, "/var/log/journal"), 0),
                Run = p => Linux(distro, "command -v journalctl >/dev/null && journalctl --vacuum-time=7d -q; true", () => Du(distro, "/var/log/journal"), p)
            },
            new()
            {
                Id = "wsl-tmp", Name = T("Old temporary files (/tmp)"), Glyph = "\uE7C3", Default = true,
                Description = T("Files in /tmp older than 7 days."),
                Measure = () => (Sum(distro, "find /tmp -xdev -mindepth 1 -type f -mtime +7 -printf '%s\\n' 2>/dev/null; true"), 0),
                Run = p => Linux(distro, "find /tmp -xdev -mindepth 1 -mtime +7 -delete 2>/dev/null; true",
                                 () => Sum(distro, "find /tmp -xdev -mindepth 1 -type f -mtime +7 -printf '%s\\n' 2>/dev/null; true"), p)
            },
        };
        if (vhdx is not null) l.Add(Compact(vhdx, $"wsl --terminate {distro}", T("The «{0}» distribution will be stopped (close its terminals first).", distro),
                                            () => Math.Max(0, Size(vhdx) - LinuxUsed(distro))));
        return l;
    }

    private static string? Wsl(string distro, string command, int timeoutMs = 120_000) =>
        Run("wsl.exe", $"-d {distro} -u root -- sh -c \"{command.Replace("\"", "\\\"")}\"", timeoutMs);

    private static long Du(string distro, string paths) =>
        Sum(distro, $"du -sb {paths} 2>/dev/null | cut -f1");

    private static long Sum(string distro, string command) =>
        (Wsl(distro, command) ?? "").Split('\n').Sum(l => long.TryParse(l.Trim(), out var n) ? n : 0);

    private static long LinuxUsed(string distro) =>
        long.TryParse((Wsl(distro, "df -B1 --output=used / | tail -1") ?? "").Trim(), out var n) ? n : 0;

    private static CleanupResult Linux(string distro, string command, Func<long> measure, IProgress<string>? p)
    {
        var before = measure();
        p?.Report(T("Running in {0}…", distro));
        if (Wsl(distro, command, 600_000) is null) return new(0, 0, 1);
        return new(Math.Max(0, before - measure()), 0, 0);
    }

    // ------------------------------------------------------------------ Docker
    public static List<CleanupCategory> Docker(string? vhdx)
    {
        var l = new List<CleanupCategory>
        {
            new()
            {
                Id = "docker-build", Name = T("Docker build cache"), Glyph = "\uE7B8", Default = true,
                Description = T("Intermediate layers of «docker build» (docker builder prune). The next build will take longer."),
                Note = T("Requires Docker Desktop to be open."),
                Measure = () => (DockerDf("Build Cache"), 0),
                Run = p => DockerClean("builder prune -f", () => DockerDf("Build Cache"), p)
            },
            new()
            {
                Id = "docker-dangling", Name = T("Dangling images (<none>)"), Glyph = "\uE7B8", Default = true,
                Description = T("Unnamed images left when rebuilding (docker image prune). It does not touch tagged images."),
                Measure = () => (DockerDangling(), 0),
                Run = p => DockerClean("image prune -f", DockerDangling, p)
            },
            new()
            {
                Id = "docker-containers", Name = T("Stopped containers"), Glyph = "\uE7B8", Irreversible = true,
                Description = T("Stopped containers (docker container prune). What was saved INSIDE them outside volumes is lost."),
                Measure = () => (DockerDf("Containers"), 0),
                Run = p => DockerClean("container prune -f", () => DockerDf("Containers"), p)
            },
        };
        if (vhdx is not null) l.Add(Compact(vhdx, "wsl --shutdown", T("Close Docker Desktop first: WSL will be shut down (all distributions)."),
                                            () => Math.Max(0, Size(vhdx) - DockerUsed()), docker: true));
        return l;
    }

    private static string? DockerCli(string args, int timeoutMs = 60_000) => Run("docker", args, timeoutMs);

    /// <summary>Reclaimable space of a type in «docker system df» (Images, Containers, Local Volumes, Build Cache).</summary>
    private static long DockerDf(string type)
    {
        var s = DockerCli("system df --format \"{{.Type}}|{{.Reclaimable}}\"");
        if (s is null) throw new InvalidOperationException(T("Docker is not running: open it to measure"));
        var l = s.Split('\n').FirstOrDefault(x => x.StartsWith(type + "|", StringComparison.OrdinalIgnoreCase));
        return l is null ? 0 : DockerSize(l.Split('|')[1]);
    }

    /// <summary>What images, containers, volumes and cache really take (to estimate how much the .vhdx will shrink).</summary>
    private static long DockerUsed()
    {
        var s = DockerCli("system df --format \"{{.Size}}\"") ?? throw new InvalidOperationException(T("Docker is not running: open it to measure"));
        return s.Split('\n').Sum(DockerSize);
    }

    private static long DockerDangling()
    {
        var s = DockerCli("images -f dangling=true --format \"{{.Size}}\"") ?? throw new InvalidOperationException(T("Docker is not running"));
        return s.Split('\n').Sum(DockerSize);
    }

    private static CleanupResult DockerClean(string args, Func<long> measure, IProgress<string>? p)
    {
        var before = measure();
        p?.Report($"docker {args}…");
        if (DockerCli(args, 600_000) is null) return new(0, 0, 1);
        return new(Math.Max(0, before - measure()), 0, 0);
    }

    /// <summary>«1.23GB (45%)», «512MB», «0B», «12.3kB» → bytes (decimal units, like Docker).</summary>
    public static long DockerSize(string text)
    {
        var m = Regex.Match(text.Trim(), @"^([\d.]+)\s*([kMGT]?B)", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return 0;
        var f = m.Groups[2].Value.ToUpperInvariant() switch { "KB" => 1e3, "MB" => 1e6, "GB" => 1e9, "TB" => 1e12, _ => 1 };
        return (long)(n * f);
    }

    // ------------------------------------------------------------------ compact virtual disk
    /// <summary>
    /// What is deleted inside Linux does NOT shrink the .vhdx: it must be compacted (diskpart «compact vdisk», as administrator)
    /// with the distribution stopped.
    /// </summary>
    private static CleanupCategory Compact(string vhdx, string stop, string warning, Func<long> recoverable, bool docker = false) => new()
    {
        Id = "vhdx", Name = T("Compact the virtual disk ({0})", Path.GetFileName(vhdx)), Glyph = "\uE7C4", Admin = true,
        Description = T("Gives back to Windows the space already freed INSIDE Linux (the .vhdx file does not shrink by itself). Do it after the other cleanups."),
        Note = warning,
        Measure = () => (recoverable(), 0),
        Run = p =>
        {
            if (docker && Process.GetProcessesByName("Docker Desktop").Length > 0)
                throw new InvalidOperationException(T("Close Docker Desktop before compacting its disk."));
            var before = Size(vhdx);
            p?.Report(T("Stopping WSL…"));
            var parts = stop.Split(' ', 2);
            Run(parts[0] + ".exe", parts[1], 60_000);
            Thread.Sleep(3000);
            p?.Report(T("Compacting the virtual disk (it can take several minutes)…"));
            var script = Path.Combine(Path.GetTempPath(), $"dt-compact-{Guid.NewGuid():N}.txt");
            File.WriteAllText(script, $"select vdisk file=\"{vhdx}\"\r\nattach vdisk readonly\r\ncompact vdisk\r\ndetach vdisk\r\nexit\r\n", Encoding.ASCII);
            try { Run("diskpart.exe", $"/s \"{script}\"", 3_600_000); }
            finally { try { File.Delete(script); } catch { } }
            return new(Math.Max(0, before - Size(vhdx)), 0, 0);
        }
    };

    // ------------------------------------------------------------------ utilities
    private static (long, int) FolderSize(string folder)
    {
        long b = 0; var n = 0;
        try
        {
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", new System.IO.EnumerationOptions
                     { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            { try { b += f.Length; n++; } catch { } }
        }
        catch { }
        return (b, n);
    }

    private static string? Run(string exe, string args, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            })!;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return null; }
            return p.ExitCode == 0 ? output.Result : null;
        }
        catch { return null; }
    }
}
