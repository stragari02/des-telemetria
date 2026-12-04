using DesTelemetria.Core;
using Microsoft.UI.Xaml;

namespace DesTelemetria;

public enum SummaryLevel { Neutral, Good, Warning, Critical }

/// <summary>Short status shown by a tool card on the home page.</summary>
public sealed record Summary(string Text, SummaryLevel Level = SummaryLevel.Neutral);

/// <summary>Optional contract of a tool view: the shell activates it when it is shown and deactivates it when hidden.</summary>
public interface IToolView
{
    void Activate();
    void Deactivate();
    /// <summary>Unapplied changes that would be lost when relaunching or closing.</summary>
    int PendingChanges => 0;
    /// <summary>Reloads data (e.g. after running the quick action from the home page).</summary>
    void Reload() { }
}

/// <summary>
/// Definition of a tool. Adding a new tool = registering it in <see cref="Tools.All"/>.
/// Texts are written in English and translated each time they are read, so they follow the current language.
/// </summary>
public sealed class Tool
{
    private string _name = "", _description = "", _adminNote = "";
    private string? _quickAction;

    public required string Id { get; init; }
    /// <summary>English name (also the key used in backups and saved sessions).</summary>
    public string Key => _name;
    public required string Name { get => T(_name); init => _name = value; }
    /// <summary>One of <see cref="Categories"/> (English; translate it with <see cref="Categories.Title"/>).</summary>
    public required string Category { get; init; }
    public required string Glyph { get; init; }
    public required string Description { get => T(_description); init => _description = value; }
    /// <summary>What is lost without administrator (empty = it works the same without elevation).</summary>
    public string AdminNote { get => _adminNote.Length == 0 ? "" : T(_adminNote); init => _adminNote = value; }
    public required Func<FrameworkElement> Create { get; init; }
    /// <summary>Computes the card summary. Runs in the background.</summary>
    public Func<Summary>? Summary { get; init; }
    /// <summary>Text and action of the card quick button (e.g. «Scan»). Runs in the background.</summary>
    public string? QuickAction { get => _quickAction is null ? null : T(_quickAction); init => _quickAction = value; }
    public Func<Summary>? RunAction { get; init; }
    /// <summary>
    /// It changes sensitive settings of the computer (registry, services, firewall, files, processes…): its view
    /// shows the warning about the consequences and the developer's lack of responsibility (<see cref="Ui.SensitiveWarning"/>).
    /// </summary>
    public bool Sensitive { get; init; }
}

/// <summary>State shared by all tools.</summary>
public static class Context
{
    public static string Root { get; } = FindRoot();
    public static string Data => Path.Combine(Root, "data");
    public static string Reports => Path.Combine(Root, "reports");
    public static Backups Backups { get; } = new(Path.Combine(Root, "backups"));

    // Lazy<T> (thread-safe): the loading screen asks for them in parallel with the summaries.
    // The catalog is reset when the language changes, because its texts are read in the current language.
    private static Lazy<List<Control>> _catalog = NewCatalog();
    private static Lazy<List<Control>> NewCatalog() => new(() => CatalogFile.Load(Path.Combine(Root, "catalog.json")));
    public static List<Control> Catalog => _catalog.Value;
    public static void ResetCatalog() => _catalog = NewCatalog();

    private static readonly Lazy<Signatures> _signatures = new(() =>
        File.Exists(Path.Combine(Root, "signatures.json")) ? Signatures.Load(Path.Combine(Root, "signatures.json")) : new Signatures());
    public static Signatures Signatures => _signatures.Value;

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "catalog.json")) && File.Exists(Path.Combine(d.FullName, "Audit.ps1")))
                return d.FullName;
        return AppContext.BaseDirectory;
    }
}

public static class Categories
{
    public const string Privacy = "Privacy";
    public const string Security = "Security";
    public const string System = "System";
    public const string Settings = "Settings";
    public static readonly string[] Order = { Privacy, Security, System, Settings };

    public static string Title(string c) => T(c);

    public static string Description(string c) => c switch
    {
        Privacy => T("What data leaves your computer and who accesses your camera, microphone and location"),
        Security => T("Where unwanted software hides and which Windows protections are missing"),
        System => T("What runs, how much space it takes and the state of your disks and updates; every change can be undone"),
        Settings => T("The colors and the language of the app"),
        _ => ""
    };
}

/// <summary>Tool registry. The home page is built from this list.</summary>
public static class Tools
{
    public static IReadOnlyList<Tool> All { get; } = new List<Tool>
    {
        new()
        {
            Id = "telemetry", Name = "Telemetry", Category = Categories.Privacy, Glyph = "", Sensitive = true,
            Description = "Audits and turns off the telemetry of Windows and your apps, with a backup to revert.",
            AdminNote = "Without administrator only user controls can be changed.",
            Create = () => new TelemetryView(),
            Summary = TelemetryView.ComputeSummary,
            QuickAction = "Scan apps", RunAction = TelemetryView.ScanFromHome,
        },
        new()
        {
            Id = "network", Name = "Network", Category = Categories.Privacy, Glyph = "", Sensitive = true,
            Description = "Which apps connect to the Internet and where. It marks those that connect for the first time and blocks the ones you want.",
            AdminNote = "Without administrator you cannot block or see the path of system apps.",
            Create = () => new NetworkView(),
            Summary = NetworkView.ComputeSummary,
        },
        new()
        {
            Id = "dns", Name = "DNS queries by app", Category = Categories.Privacy, Glyph = "", Sensitive = true,
            Description = "Which domains each program tries to connect to (Wireshark style, no drivers). It marks telemetry and ad domains.",
            AdminNote = "Turning on the Windows DNS log and blocking apps requires administrator.",
            Create = () => new DnsView(),
            Summary = DnsView.ComputeSummary,
        },
        new()
        {
            Id = "metadata", Name = "Metadata cleaner", Category = Categories.Privacy, Glyph = "",
            Description = "What your photos and documents reveal (GPS, camera, author, company) and creates clean copies without touching the original (ExifTool style).",
            Create = () => new MetadataView(),
            Summary = MetadataView.ComputeSummary,
        },
        new()
        {
            Id = "privacy", Name = "Privacy in use", Category = Categories.Privacy, Glyph = "", Sensitive = true,
            Description = "Which apps used the camera, microphone, location or screen capture, when, and which are doing it now.",
            Create = () => new PrivacyView(),
            Summary = PrivacyView.ComputeSummary,
        },
        new()
        {
            Id = "persistence", Name = "Persistence", Category = Categories.Security, Glyph = "", Sensitive = true,
            Description = "Everything that starts by itself: Run, Startup, services, tasks, Winlogon, IFEO, LSA, WMI, extensions and COM. It marks what is suspicious.",
            AdminNote = "Without administrator some sources are not read and services cannot be disabled.",
            Create = () => new PersistenceView(),
            Summary = PersistenceView.ComputeSummary,
            QuickAction = "Analyze", RunAction = PersistenceView.AnalyzeFromHome,
        },
        new()
        {
            Id = "hardening", Name = "Hardening", Category = Categories.Security, Glyph = "", Sensitive = true,
            Description = "Score of the Windows protections: antivirus, firewall, UAC, LSA, HVCI, Secure Boot, BitLocker, updates and certificates.",
            AdminNote = "Without administrator everything can be reviewed, but not fixed.",
            Create = () => new HardeningView(),
            Summary = HardeningView.ComputeSummary,
        },
        new()
        {
            Id = "events", Name = "Security events", Category = Categories.Security, Glyph = "",
            Description = "Timeline of what is suspicious: cleared logs, created accounts, new services and tasks, Defender alerts and remote access.",
            AdminNote = "Without administrator the security log is not read (accounts, failed sign-ins, log clearing).",
            Create = () => new EventsView(),
            Summary = EventsView.ComputeSummary,
        },
        new()
        {
            Id = "localnet", Name = "Local network scanner", Category = Categories.Security, Glyph = "",
            Description = "Discovers the devices on your network and their open ports (Nmap style). It marks dangerous services and new devices.",
            Create = () => new LocalNetworkView(),
            Summary = LocalNetworkView.ComputeSummary,
            QuickAction = "Scan", RunAction = LocalNetworkView.ScanFromHome,
        },
        new()
        {
            Id = "files", Name = "File analyzer", Category = Categories.Security, Glyph = "", Sensitive = true,
            Description = "Executables and scripts in Downloads, Temp and Startup: hash, signature, download origin, malware tricks and Defender scan.",
            Create = () => new FilesView(),
            Summary = FilesView.ComputeSummary,
            QuickAction = "Analyze", RunAction = FilesView.AnalyzeFromHome,
        },
        new()
        {
            Id = "cleanup", Name = "PC cleaner", Category = Categories.System, Glyph = "", Sensitive = true,
            Description = "Frees space: temporary files, browser and app caches, dumps, error reports, Windows Update and the Recycle Bin.",
            AdminNote = "Without administrator the system temporary files and Windows Update are not cleaned.",
            Create = () => new CleanupView(),
            Summary = CleanupView.ComputeSummary,
        },
        new()
        {
            Id = "diskspace", Name = "Disk space", Category = Categories.System, Glyph = "", Sensitive = true,
            Description = "Duplicates, node_modules and .venv of abandoned projects, empty folders, large files and what takes the most. Everything to the Recycle Bin, with undo.",
            Create = () => new DiskSpaceView(),
            Summary = DiskSpaceView.ComputeSummary,
            QuickAction = "Analyze", RunAction = DiskSpaceView.AnalyzeFromHome,
        },
        new()
        {
            Id = "shortcuts", Name = ShortcutsAndPaths.Tool, Category = Categories.System, Glyph = "", Sensitive = true,
            Description = "Broken shortcuts and links, missing or repeated folders in the PATH and uninstalled programs still in the Windows list.",
            AdminNote = "Without administrator the system PATH and the Start menu shortcuts of all users are not fixed.",
            Create = () => new ShortcutsView(),
            Summary = ShortcutsView.ComputeSummary,
        },
        new()
        {
            Id = "health", Name = "System health", Category = Categories.System, Glyph = "", Sensitive = true,
            Description = "State and wear of the disks, free space, pending restart, updates of Windows and your programs, and serious system errors.",
            AdminNote = "Without administrator the wear and temperature of the disks are not read, nor are Windows files repaired.",
            Create = () => new HealthView(),
            Summary = HealthView.ComputeSummary,
        },
        new()
        {
            Id = "sessions", Name = "Saved sessions", Category = Categories.System, Glyph = "", Sensitive = true,
            Description = "Everything the tools have changed, grouped by session. Restore a whole session or change by change, and create restore points.",
            AdminNote = "Without administrator services, tasks, firewall and HKLM keys are not restored, nor are restore points created.",
            Create = () => new SessionsView(),
            Summary = SessionsView.ComputeSummary,
        },
        new()
        {
            Id = "processes", Name = "Processes", Category = Categories.System, Glyph = "", Sensitive = true,
            Description = "All live processes: origin, signature, memory, loaded modules, network and search for hidden processes.",
            AdminNote = "Without administrator the path, user and modules of system processes are not visible.",
            Create = () => new ProcessesView(),
            Summary = ProcessesView.ComputeSummary,
        },
        new()
        {
            Id = "themes", Name = "Themes", Category = Categories.Settings, Glyph = "",
            Description = "Choose the colors of the app (Neon HUD, Plum Moon, Fjord Mist, Amber Sprout or Paper Crane) and the glass effect. Instant change.",
            Create = () => new ThemesView(),
            Summary = ThemesView.ComputeSummary,
        },
        new()
        {
            Id = "language", Name = "Language", Category = Categories.Settings, Glyph = "",
            Description = "Language of the app and of the PowerShell scripts: English or Spanish. Instant change.",
            Create = () => new LanguageView(),
            Summary = LanguageView.ComputeSummary,
        },
    };

    /// <summary>Ids of the Spanish version, so old shortcuts and command lines keep working.</summary>
    private static readonly Dictionary<string, string> OldIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["telemetria"] = "telemetry", ["red"] = "network", ["metadatos"] = "metadata", ["privacidad"] = "privacy",
        ["persistencia"] = "persistence", ["endurecimiento"] = "hardening", ["eventos"] = "events", ["redlocal"] = "localnet",
        ["archivos"] = "files", ["limpieza"] = "cleanup", ["espacio"] = "diskspace", ["accesos"] = "shortcuts",
        ["salud"] = "health", ["sesiones"] = "sessions", ["procesos"] = "processes", ["temas"] = "themes", ["idioma"] = "language",
    };

    public static Tool? Find(string id)
    {
        if (OldIds.TryGetValue(id, out var n)) id = n;
        return All.FirstOrDefault(h => h.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    }
}
