using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>System health tool: disks and SMART, pending restart, updates and serious errors.</summary>
public sealed partial class HealthView : UserControl, IToolView
{
    private List<Volume> _volumes = new();
    private List<PhysicalDisk> _disks = new();
    private List<GroupedEvent> _events = new();
    private List<CrashingApp> _apps = new();
    private List<AppUpdate>? _winget;
    private List<WindowsUpdate>? _wu;
    private bool _searchingUpdates, _loaded, _busy;
    private string _section = "disks";

    public HealthView()
    {
        InitializeComponent();
        Paint();
    }

    public void Activate() { if (!_loaded) { _loaded = true; _ = Check(); } }
    public void Deactivate() { }
    public void Reload() { if (!_busy) _ = Check(); }

    public static Summary ComputeSummary()
    {
        var vol = SystemHealth.Volumes();
        var disks = SystemHealth.Disks(withSmart: false);
        var restart = SystemHealth.PendingRestart();
        var (ev, _) = SystemHealth.Events();
        var serious = ev.Where(e => e.Severity == HealthSeverity.Critical).Sum(e => e.Count);
        var parts = new List<string>();
        var bad = disks.Count(d => d.Severity >= HealthSeverity.High);
        parts.Add(bad > 0 ? Plural(bad, "{0} disk with problems", "{0} disks with problems") : Plural(disks.Count, "{0} healthy disk", "{0} healthy disks"));
        if (vol.FirstOrDefault(v => v.FreePercent < 10) is { } full) parts.Add(T("{0} at {1}%", full.Letter, (100 - full.FreePercent).ToString("0")));
        if (serious > 0) parts.Add(Plural(serious, "{0} serious error in 7 days", "{0} serious errors in 7 days"));
        if (restart.Count > 0) parts.Add(T("a restart is pending"));
        var level = bad > 0 || vol.Any(v => v.Severity == HealthSeverity.Critical) || serious > 0 ? SummaryLevel.Critical
                  : vol.Any(v => v.Severity >= HealthSeverity.Medium) || restart.Count > 0 ? SummaryLevel.Warning : SummaryLevel.Good;
        return new(string.Join(" · ", parts), level);
    }

    private static Tone ToneOf(HealthSeverity g) => g switch
    {
        HealthSeverity.Critical => Tone.Critical, HealthSeverity.High or HealthSeverity.Medium => Tone.Warning, HealthSeverity.Ok => Tone.Good, _ => Tone.Neutral
    };

    // ------------------------------------------------------------ check
    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = Check();

    private async Task Check()
    {
        if (_busy) return;
        _busy = true; BtnRefresh.IsEnabled = false; Bar.Visibility = Visibility.Visible;
        TxtProgress.Text = T("Checking disks and system errors…");
        try
        {
            var admin = App.IsAdmin;
            var tVol = Task.Run(SystemHealth.Volumes);
            var tDisks = Task.Run(() => SystemHealth.Disks(admin));
            var tRestart = Task.Run(SystemHealth.PendingRestart);
            var tEv = Task.Run(() => SystemHealth.Events());
            await Task.WhenAll(tVol, tDisks, tRestart, tEv);
            _volumes = tVol.Result; _disks = tDisks.Result; (_events, _apps) = tEv.Result;
            InfoRestart.Message = tRestart.Result.Count == 0 ? "" : T("Windows needs to restart to finish: {0}.", string.Join(", ", tRestart.Result));
            InfoRestart.IsOpen = tRestart.Result.Count > 0;
            TxtProgress.Text = T("Checked at {0}.", DateTime.Now.ToString("t"));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while checking"), ex.Message); }
        finally { _busy = false; BtnRefresh.IsEnabled = true; Bar.Visibility = Visibility.Collapsed; Paint(); }
        _ = SearchUpdates();
    }

    /// <summary>winget and Windows Update can take minutes: they are searched apart, without blocking the rest.</summary>
    private async Task SearchUpdates()
    {
        if (_searchingUpdates) return;
        _searchingUpdates = true; _winget = null; _wu = null;
        if (_section == "updates") Paint();
        try
        {
            var tW = Task.Run(SystemHealth.WingetUpdates);
            var tU = Task.Run(() => SystemHealth.WindowsUpdates());
            _winget = await tW;
            if (_section == "updates") Paint();
            _wu = await tU;
        }
        catch { }
        finally { _searchingUpdates = false; Paint(); }
    }

    private void Sections_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _section = sender.SelectedItem?.Tag as string ?? "disks";
        Paint();
    }

    // ------------------------------------------------------------ lists
    private void Paint()
    {
        ListPanel.Children.Clear();
        SecDisks.Text = _disks.Any(d => d.Severity >= HealthSeverity.High) || _volumes.Any(v => v.Severity >= HealthSeverity.High) ? T("Disks") + " ⚠" : T("Disks");
        SecUpdates.Text = _searchingUpdates && _winget is null ? T("Updates (searching…)") : T("Updates ({0})", (_winget?.Count ?? 0) + (_wu?.Count ?? 0));
        SecEvents.Text = T("System errors ({0})", _events.Count + _apps.Count);
        switch (_section)
        {
            case "disks": PaintDisks(); break;
            case "updates": PaintUpdates(); break;
            case "events": PaintEvents(); break;
        }
    }

    private void PaintDisks()
    {
        ListPanel.Children.Add(Heading(T("Drives")));
        foreach (var v in _volumes)
        {
            var card = Card(Icon("", ToneOf(v.Severity)), $"{v.Letter} {v.Label}".Trim(),
                T("{0} free of {1} · volume {2}", Processes.Bytes(v.Free), Processes.Bytes(v.Total), SystemHealth.StatusText(v.Health).ToLower()),
                T("{0} % free", v.FreePercent.ToString("0")), ToneOf(v.Severity),
                v.Severity >= HealthSeverity.Medium ? new[] { Badge(v.FreePercent < 10 ? T("Almost full") : T("Low space"), ToneOf(v.Severity)) } : null,
                new[] { IconButton("", T("Open the drive"), () => Process.Start("explorer.exe", v.Letter + "\\")) });
            ((StackPanel)((Grid)card.Child).Children[1]).Children.Add(new ProgressBar
            {
                Value = 100 - v.FreePercent, Maximum = 100, Height = 4, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0)
            });
            ListPanel.Children.Add(card);
        }

        ListPanel.Children.Add(Heading(T("Physical disks")));
        if (!App.IsAdmin) ListPanel.Children.Add(Note(T("Wear, temperature and read errors (SMART) are only read when running the app as administrator.")));
        foreach (var d in _disks)
        {
            var det = T("{0} · {1} · {2} · health: {3} · status: {4}", T(d.Kind), d.Bus, Processes.Bytes(d.Size),
                SystemHealth.StatusText(d.Health).ToLower(), SystemHealth.StatusText(d.Status).ToLower());
            if (d.Wear is { } w) det += "\n" + T("Wear {0} %", w);
            if (d.Temperature is { } t) det += $" · {t} °C";
            if (d.ReadErrors is { } er) det += " · " + T("{0} uncorrected read errors", er);
            if (d.Hours is { } h) det += " · " + T("{0} h powered on", h.ToString("N0"));
            ListPanel.Children.Add(Card(Icon(d.Kind == "HDD" ? "" : "", ToneOf(d.Severity)), d.Name, det,
                d.Severity == HealthSeverity.Ok ? T("Healthy") : d.Severity == HealthSeverity.Critical ? T("Check NOW") : T("Attention"), ToneOf(d.Severity)));
        }

        ListPanel.Children.Add(Heading(T("Windows integrity")));
        var repair = Fa.Button(Fa.Repair, T("Repair Windows files (DISM + SFC)"), App.IsAdmin ? null : T("Requires running the app as administrator"));
        repair.IsEnabled = App.IsAdmin; repair.HorizontalAlignment = HorizontalAlignment.Left;
        repair.Click += async (_, _) =>
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = T("Repair the Windows files?"),
                Content = T("A window will open that runs «DISM /Online /Cleanup-Image /RestoreHealth» and then «sfc /scannow». It takes 10 to 30 minutes; do not close it until it finishes. DISM downloads the damaged files from Windows Update."),
                PrimaryButtonText = T("Repair"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
            };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary)
                Process.Start(new ProcessStartInfo("cmd.exe", "/k \"DISM /Online /Cleanup-Image /RestoreHealth && sfc /scannow\"") { UseShellExecute = true });
        };
        ListPanel.Children.Add(repair);
        ListPanel.Children.Add(Note(App.IsAdmin ? T("Useful if there are blue screens, strange Windows errors or «Corrupted file system» in the system errors.")
                                                : T("Requires running the app as administrator.")));
    }

    private void PaintUpdates()
    {
        ListPanel.Children.Add(Heading(T("Programs (winget)")));
        if (_winget is null)
        {
            ListPanel.Children.Add(_searchingUpdates ? Note(T("Searching with winget… (it can take up to a minute)"))
                : Note(SystemHealth.HasWinget() ? T("winget did not answer in time.") : T("winget is not installed (it is installed with «App Installer» from the Microsoft Store).")));
        }
        else if (_winget.Count == 0) ListPanel.Children.Add(Empty(T("All your programs are up to date")));
        else
        {
            var all = Fa.Button(Fa.Download, Plural(_winget.Count, "Update the {0} program", "Update the {0} programs"), "winget upgrade --all", accent: true);
            all.HorizontalAlignment = HorizontalAlignment.Left;
            all.Click += async (_, _) => await Winget("upgrade --all", Plural(_winget.Count, "the {0} program", "the {0} programs"));
            ListPanel.Children.Add(all);
            foreach (var u in _winget)
            {
                var b = new Button { Content = T("Update"), VerticalAlignment = VerticalAlignment.Center };
                b.Click += async (_, _) => await Winget($"upgrade --id \"{u.Id}\" --exact", u.Name);
                ListPanel.Children.Add(Card(Icon(""), u.Name, u.Id, $"{(u.Current == "Unknown" ? "?" : u.Current)} → {u.Available}", buttons: new UIElement[] { b }));
            }
        }

        ListPanel.Children.Add(Heading("Windows Update"));
        var open = Fa.Button(Fa.Windows, T("Open Windows Update"), brand: true);
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Click += (_, _) => Process.Start(new ProcessStartInfo("ms-settings:windowsupdate") { UseShellExecute = true });
        if (_wu is null) ListPanel.Children.Add(Note(_searchingUpdates ? T("Searching Windows Update… (it can take a few minutes)") : T("Windows Update did not answer in time.")));
        else if (_wu.Count == 0) ListPanel.Children.Add(Empty(T("Windows is up to date")));
        else
            foreach (var u in _wu)
                ListPanel.Children.Add(Card(Icon("", ToneOf(u.Severity)), u.Title, "",
                    badges: new[] { Badge(u.Severity switch { HealthSeverity.High => T("Security"), HealthSeverity.Low => T("Defender signatures (installed by themselves)"), _ => T("Optional / driver") }, ToneOf(u.Severity)) }));
        ListPanel.Children.Add(open);
    }

    private async Task Winget(string args, string what)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Update {0}?", what),
            Content = T("A window will open with winget, which downloads and installs the new versions from their official sources. Some installers may ask for administrator permission or close the program if it is open."),
            PrimaryButtonText = T("Update"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        Process.Start(new ProcessStartInfo("cmd.exe", $"/k winget {args} --accept-source-agreements --accept-package-agreements") { UseShellExecute = true });
        Info(InfoBarSeverity.Informational, T("Update in progress"), T("When the winget window finishes, press «Check again»."));
    }

    private void PaintEvents()
    {
        var viewer = Fa.Button(Fa.List, T("Open the Event Viewer"));
        viewer.HorizontalAlignment = HorizontalAlignment.Left;
        viewer.Click += (_, _) => Process.Start(new ProcessStartInfo("eventvwr.msc") { UseShellExecute = true });
        ListPanel.Children.Add(Note(T("Serious errors of the system log in the last 7 days, grouped. The most important: unexpected shutdowns, blue screens, bad sectors and hardware errors.")));
        ListPanel.Children.Add(Heading(T("System")));
        if (_events.Count == 0) ListPanel.Children.Add(Empty(T("No system errors in 7 days")));
        foreach (var e in _events)
            ListPanel.Children.Add(Card(Icon(e.Severity == HealthSeverity.Critical ? "" : "", ToneOf(e.Severity)), e.Title,
                T("{0} · last {1}", Plural(e.Count, "{0} time", "{0} times"), e.Last.ToString("g")) + (e.Message.Length > 0 ? "\n" + e.Message : ""),
                badges: new[] { Badge(e.Severity switch { HealthSeverity.Critical => T("Serious"), HealthSeverity.High => T("Important"), HealthSeverity.Medium => T("Moderate"), _ => T("Minor") }, ToneOf(e.Severity)) }));
        ListPanel.Children.Add(Heading(T("Applications that close by themselves")));
        if (_apps.Count == 0) ListPanel.Children.Add(Empty(T("No application has closed unexpectedly")));
        foreach (var a in _apps)
            ListPanel.Children.Add(Card(Icon("", a.Count >= 5 ? Tone.Warning : Tone.Neutral), a.Name, T("Last close {0}", a.Last.ToString("g")),
                Plural(a.Count, "{0} time", "{0} times"), a.Count >= 5 ? Tone.Warning : Tone.Neutral));
        ListPanel.Children.Add(viewer);
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
