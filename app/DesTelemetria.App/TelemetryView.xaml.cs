using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using CControl = DesTelemetria.Core.Control;

namespace DesTelemetria;

/// <summary>Telemetry tool: catalog + scan, with switches, pending changes, backup and revert.</summary>
public sealed partial class TelemetryView : UserControl, IToolView
{
    private readonly Engine _engine = new();
    private readonly List<ControlItem> _all = new();
    private readonly Dictionary<string, NavigationViewItem> _nav = new();
    private readonly Backups _backups = Context.Backups;
    private string _category = "*";
    private bool _busy, _analyzed;
    private DateTime? _scanDate;

    public ObservableCollection<ControlItem> Items { get; } = new();

    /// <summary>Icon of each catalog category (English names, as in catalog.json).</summary>
    private static readonly Dictionary<string, string> Icons = new()
    {
        ["Windows - Telemetry"] = "",
        ["Windows - Tasks"] = "",
        ["Windows - Ads"] = "",
        ["Windows - AI and search"] = "",
        ["Windows - Activity and permissions"] = "",
        ["Microsoft Office"] = "",
        ["Browsers"] = "",
        ["Development"] = "",
        ["Manufacturer and third parties"] = "",
        [Scanner.CatServices] = "",
        [Scanner.CatTasks] = "",
        [Scanner.CatStartup] = "",
        [Scanner.CatExecutables] = "",
        [Scanner.CatApps] = "",
    };

    private const string ScanSource = "Scan";
    private static string DetectedPath => Path.Combine(Context.Data, "detected.json");

    public TelemetryView()
    {
        InitializeComponent();
        foreach (var s in new[] { T("All"), T("Exposed only"), T("Protected only"), T("Review only"), T("N/A only") }) StatusFilter.Items.Add(s);
        foreach (var s in new[] { T("Any level"), T("Recommended"), T("Aggressive"), T("Manual") }) LevelFilter.Items.Add(s);
        StatusFilter.SelectedIndex = 0; LevelFilter.SelectedIndex = 0;
        ToolTipService.SetToolTip(BtnMarkRecommended, T("Mark recommended") + "\n" + T("Marks for blocking everything exposed of Recommended level in the current view"));
        PendingText.Text = T("No pending changes");

        InfoAdmin.IsOpen = !App.IsAdmin;
        LoadControls();
        InfoScan.IsOpen = _scanDate is null || (DateTime.Now - _scanDate.Value).TotalDays > 7;
        if (_scanDate is not null && InfoScan.IsOpen)
        {
            InfoScan.Title = T("Last scan {0} days ago", (int)(DateTime.Now - _scanDate.Value).TotalDays);
            InfoScan.Message = T("Scan again to detect telemetry of apps installed or updated since then.");
        }
    }

    // ------------------------------------------------------------ IToolView
    public void Activate()
    {
        if (!_analyzed) { _analyzed = true; DispatcherQueue.TryEnqueue(async () => await Analyze()); }
    }

    public void Deactivate() { }

    public int PendingChanges => _all.Count(i => i.Pending);

    public void Reload()
    {
        if (_all.Any(i => i.Pending)) return; // do not overwrite the user's changes
        LoadControls();
        DispatcherQueue.TryEnqueue(async () => await Analyze());
    }

    // ------------------------------------------------------------ summary and quick action (for the card)
    private static List<CControl> CurrentControls(out DateTime? date)
    {
        var controls = new List<CControl>(Context.Catalog);
        date = null;
        if (File.Exists(DetectedPath))
        {
            var det = CatalogFile.Read(DetectedPath);
            date = det.Date;
            controls.AddRange(det.Controls.Select(c => c.Localized()));
        }
        return controls;
    }

    public static Summary ComputeSummary()
    {
        var controls = CurrentControls(out _);
        var e = new Engine();
        e.PrepareSnapshot();
        var r = controls.Select(c => (c, s: e.Evaluate(c))).ToList();
        var exposed = r.Count(x => x.s.Status == Status.EXPOSED);
        var high = r.Count(x => x.s.Status == Status.EXPOSED && x.c.Severity == "High");
        var ok = r.Count(x => x.s.Status == Status.OK);
        return new(T("{0} exposed · {1} protected", exposed, ok),
            high > 0 ? SummaryLevel.Critical : exposed > 0 ? SummaryLevel.Warning : SummaryLevel.Good);
    }

    public static Summary ScanFromHome()
    {
        var (res, previous) = Scanner.RunAndSave(Context.Data, Context.Signatures, Context.Catalog, Context.Backups);
        var r = ComputeSummary();
        var extra = previous is null ? T("first scan") : res.NewCount == 0 ? T("nothing new") : Plural(res.NewCount, "{0} new item", "{0} new items");
        return r with { Text = T("{0} · scan: {1} findings, {2}", r.Text, res.Controls.Count, extra) };
    }

    // ------------------------------------------------------------ loading / analysis
    /// <summary>Fixed catalog + what the last scan detected (data/detected.json).</summary>
    private void LoadControls()
    {
        foreach (var it in _all) it.PropertyChanged -= Item_PropertyChanged;
        _all.Clear();
        List<CControl> controls;
        try { controls = CurrentControls(out _scanDate); }
        catch (Exception ex)
        {
            controls = new List<CControl>(Context.Catalog);
            Show(InfoBarSeverity.Warning, T("The last scan could not be read"), ex.Message);
        }
        foreach (var c in controls)
        {
            var it = new ControlItem(c);
            it.PropertyChanged += Item_PropertyChanged;
            _all.Add(it);
        }
        BuildNav();
    }

    private static bool IsScanCategory(string c) => c.StartsWith("Scan - ", StringComparison.Ordinal);

    private void BuildNav()
    {
        var previous = _category;
        Nav.MenuItems.Clear(); _nav.Clear();
        var all = new NavigationViewItem { Content = T("All"), Tag = "*", Icon = new FontIcon { Glyph = "" } };
        Nav.MenuItems.Add(all); _nav["*"] = all;

        void Group(string title, IEnumerable<string> cats)
        {
            Nav.MenuItems.Add(new NavigationViewItemHeader { Content = title });
            foreach (var cat in cats)
            {
                var text = T(cat);
                var n = new NavigationViewItem
                {
                    Content = cat.StartsWith("Windows - ") ? ControlItem.CategoryText(cat).Replace("Windows · ", "") : text,
                    Tag = cat,
                    Icon = new FontIcon { Glyph = Icons.TryGetValue(cat, out var g) ? g : "" }
                };
                ToolTipService.SetToolTip(n, text);
                Nav.MenuItems.Add(n); _nav[cat] = n;
            }
        }
        var cats = _all.Select(i => i.C.Category).Distinct().ToList();
        Group(T("Operating system"), cats.Where(c => c.StartsWith("Windows")));
        Group(T("Applications"), cats.Where(c => !c.StartsWith("Windows") && !IsScanCategory(c)));

        var scan = cats.Where(IsScanCategory).ToList();
        Nav.MenuItems.Add(new NavigationViewItemHeader
        {
            Content = _scanDate is null ? T("Detected by scan") : T("Detected by scan ({0})", _scanDate.Value.ToString("g"))
        });
        var allScan = new NavigationViewItem { Content = T("Everything detected"), Tag = "scan", Icon = new FontIcon { Glyph = "" } };
        Nav.MenuItems.Add(allScan); _nav["scan"] = allScan;
        foreach (var cat in scan)
        {
            var n = new NavigationViewItem
            {
                Content = ControlItem.CategoryText(cat), Tag = cat,
                Icon = new FontIcon { Glyph = Icons.TryGetValue(cat, out var g) ? g : "" }
            };
            Nav.MenuItems.Add(n); _nav[cat] = n;
        }
        if (scan.Count == 0) allScan.Content = T("Not scanned yet");

        _category = _nav.ContainsKey(previous) ? previous : "*";
        Nav.SelectedItem = _nav[_category];
    }

    private bool InCategory(ControlItem i) => _category switch
    {
        "*" => true,
        "scan" => i.C.Source == ScanSource,
        _ => i.C.Category == _category
    };

    private async Task Analyze()
    {
        if (_busy) return;
        SetBusy(true, T("Analyzing the system…"));
        try
        {
            var controls = _all.Select(i => i.C).ToList();
            var res = await Task.Run(() =>
            {
                _engine.PrepareSnapshot();
                return controls.Select(_engine.Evaluate).ToList();
            });
            _backups.Reload();
            for (var i = 0; i < _all.Count; i++) _all[i].Update(res[i], _backups.Has(_all[i].Id));
            UpdateBadges();
            ApplyFilter();
        }
        catch (Exception ex) { Show(InfoBarSeverity.Error, T("Error while analyzing"), ex.Message); }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool on, string? text = null)
    {
        _busy = on;
        Progress.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (text is not null) ViewSubtitle.Text = text;
        UpdatePending();
    }

    private void UpdateBadges()
    {
        foreach (var (cat, item) in _nav)
        {
            var n = _all.Count(i => (cat == "*" || (cat == "scan" ? i.C.Source == ScanSource : i.C.Category == cat)) && i.Status == Status.EXPOSED);
            item.InfoBadge = n > 0 ? new InfoBadge { Value = n } : null;
        }
    }

    // ------------------------------------------------------------ filters
    private static int Order(Status s) => s switch
    { Status.EXPOSED => 0, Status.ERROR => 1, Status.REVIEW => 2, Status.OK => 3, _ => 4 };

    private static int SeverityOrder(string s) => s switch { "High" => 0, "Medium" => 1, _ => 2 };

    private static readonly string?[] Levels = { null, "Recommended", "Aggressive", "Manual" };

    private void ApplyFilter()
    {
        var inCategory = _all.Where(InCategory).ToList();
        NumExposed.Text = inCategory.Count(i => i.Status is Status.EXPOSED or Status.ERROR).ToString();
        NumOk.Text = inCategory.Count(i => i.Status == Status.OK).ToString();
        NumReview.Text = inCategory.Count(i => i.Status == Status.REVIEW).ToString();
        NumNa.Text = inCategory.Count(i => i.Status == Status.NA).ToString();

        var q = Search.Text?.Trim() ?? "";
        var st = StatusFilter.SelectedIndex;
        var level = LevelFilter.SelectedIndex is > 0 and < 4 ? Levels[LevelFilter.SelectedIndex] : null;

        var rows = inCategory.Where(i =>
                (q.Length == 0 || i.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                               || i.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || i.C.Why.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                && (st switch
                {
                    1 => i.Status is Status.EXPOSED or Status.ERROR,
                    2 => i.Status == Status.OK,
                    3 => i.Status == Status.REVIEW,
                    4 => i.Status == Status.NA,
                    _ => true
                })
                && (level is null || i.Level == level))
            .OrderBy(i => Order(i.Status)).ThenBy(i => SeverityOrder(i.Severity)).ThenBy(i => i.Id)
            .ToList();

        var sel = List.SelectedItem as ControlItem;
        Items.Clear();
        foreach (var f in rows) Items.Add(f);
        if (sel is not null && Items.Contains(sel)) List.SelectedItem = sel;

        ViewTitle.Text = _category switch { "*" => T("All telemetry"), "scan" => T("Detected by scan"), _ => T(_category) };
        ViewSubtitle.Text = T("{0} of {1} controls", rows.Count, inCategory.Count);
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag }) { _category = tag; ApplyFilter(); }
    }

    private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => ApplyFilter();

    private void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (List is not null && StatusFilter?.SelectedIndex >= 0 && LevelFilter?.SelectedIndex >= 0) ApplyFilter();
    }

    // ------------------------------------------------------------ detail
    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetail(List.SelectedItem as ControlItem);

    private void ShowDetail(ControlItem? i)
    {
        DetEmpty.Visibility = i is null ? Visibility.Visible : Visibility.Collapsed;
        DetPanel.Visibility = i is null ? Visibility.Collapsed : Visibility.Visible;
        if (i is null) return;
        DetTitle.Text = i.Title;
        DetMeta.Text = T("{0}  ·  Severity {1}  ·  Level {2}  ·  {3}", i.Id, i.SeverityText, i.LevelText, i.StatusText)
                       + (i.C.RequiresAdmin ? "  ·  " + T("Requires administrator") : "");
        DetWhy.Text = i.C.Why;
        DetCurrent.Text = string.IsNullOrEmpty(i.Current) ? "-" : i.Current;
        DetExpected.Text = string.IsNullOrEmpty(i.Expected) ? "-" : i.Expected;
        DetAction.Text = i.C.Type == "Manual" ? T("Done by hand: see the note.") : Engine.ActionText(i.C);
        var note = i.C.Note ?? "";
        DetNote.IsOpen = note.Length > 0;
        DetNote.Message = note;
        DetNote.Title = i.Level == "Aggressive" ? T("Side effect") : i.C.IsManual ? T("How to do it") : T("Note");
        DetNote.Severity = i.Level == "Aggressive" ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        DetReason.Text = i.BlockReason;
    }

    // ------------------------------------------------------------ pending changes
    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ControlItem.Desired) or null) UpdatePending();
    }

    private void UpdatePending()
    {
        var p = _all.Where(i => i.Pending).ToList();
        var block = p.Count(i => i.Desired);
        var restore = p.Count - block;
        PendingText.Text = p.Count == 0
            ? T("No pending changes")
            : T("{0} pending changes: {1} to block, {2} to restore", p.Count, block, restore);
        BtnApply.IsEnabled = p.Count > 0 && !_busy;
        BtnDiscard.IsEnabled = p.Count > 0 && !_busy;
    }

    private void MarkRecommended_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in Items.Where(i => i.Status == Status.EXPOSED && i.Level == "Recommended" && i.CanToggle))
            i.Desired = true;
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in _all.Where(i => i.Pending)) i.Desired = i.Protected;
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        var changes = _all.Where(i => i.Pending).ToList();
        if (changes.Count == 0) return;
        var toBlock = changes.Where(i => i.Desired).ToList();
        var toRestore = changes.Where(i => !i.Desired).ToList();
        var aggressive = toBlock.Count(i => i.Level == "Aggressive");

        var body = new StackPanel { Spacing = 8 };
        if (toBlock.Count > 0) body.Children.Add(new TextBlock { Text = T("Block {0}: {1}", toBlock.Count, ShortList(toBlock)), TextWrapping = TextWrapping.Wrap });
        if (toRestore.Count > 0) body.Children.Add(new TextBlock { Text = T("Restore to the original value {0}: {1}", toRestore.Count, ShortList(toRestore)), TextWrapping = TextWrapping.Wrap });
        if (aggressive > 0)
            body.Children.Add(new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning,
                Title = Plural(aggressive, "{0} change of Aggressive level", "{0} changes of Aggressive level"),
                Message = T("They can remove features. Check the note of each one in the detail panel.")
            });
        body.Children.Add(new TextBlock
        {
            Text = (App.IsAdmin && toBlock.Count > 0 ? T("A system restore point will be attempted.") + " " : "")
                   + T("A backup will be saved in the backups folder so it can be undone from here or with Revert.ps1."),
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = T("Apply the changes?"),
            Content = body,
            PrimaryButtonText = T("Apply"),
            CloseButtonText = T("Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var originals = toRestore.ToDictionary(i => i.Id, i => _backups.Original(i.Id));
        var block = toBlock.Select(i => i.C).ToList();
        var restore = toRestore.Select(i => i.Id).ToList();

        SetBusy(true, T("Applying changes…"));
        var (records, errors) = await Task.Run(() =>
        {
            var bk = new List<JsonObject>();
            var err = new List<string>();
            if (App.IsAdmin && block.Count > 0) { try { Engine.CreateRestorePoint(); } catch { } }
            foreach (var c in block)
            {
                try { bk.Add(_engine.Apply(c)); }
                catch (Exception ex) { err.Add($"{c.Id}: {ex.Message}"); }
            }
            foreach (var id in restore)
            {
                try
                {
                    var o = originals[id] ?? throw new InvalidOperationException(T("there is no backup"));
                    _engine.Revert(o);
                }
                catch (Exception ex) { err.Add($"{id}: {ex.Message}"); }
            }
            return (bk, err);
        });

        string? file = null;
        if (records.Count > 0) file = _backups.Save(records);
        SetBusy(false);
        await Analyze();

        var ok = changes.Count - errors.Count;
        var msg = T("{0} of {1} changes applied. Restart the computer for everything to take effect.", ok, changes.Count)
                  + (file is null ? "" : "\n" + T("Backup: {0}", file))
                  + (errors.Count > 0 ? "\n" + T("Failed:") + "\n" + string.Join("\n", errors) : "");
        Show(errors.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, T("Changes applied"), msg);
    }

    private static string ShortList(List<ControlItem> l) =>
        string.Join(", ", l.Take(12).Select(i => i.Id)) + (l.Count > 12 ? " " + T("and {0} more", l.Count - 12) : "");

    // ------------------------------------------------------------ scan
    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_all.Any(i => i.Pending))
        {
            Show(InfoBarSeverity.Warning, T("There are pending changes"), T("Apply or discard the pending changes before scanning."));
            return;
        }
        InfoScan.IsOpen = false;
        SetBusy(true, T("Scanning…"));
        BtnScan.IsEnabled = false;
        try
        {
            var progress = new Progress<string>(s => ViewSubtitle.Text = s);
            var (res, previous) = await Task.Run(() =>
                Scanner.RunAndSave(Context.Data, Context.Signatures, Context.Catalog, _backups, progress));

            LoadControls();
            _category = "scan";
            BuildNav();
            SetBusy(false);
            await Analyze();

            var exposed = _all.Count(i => i.C.Source == ScanSource && i.Status == Status.EXPOSED);
            var msg = T("{0} findings, {1} exposed.", res.Controls.Count, exposed) + " "
                      + (res.FirstScan
                          ? T("First scan: the reference inventory was saved. In the next scans the apps, services, tasks, startup programs and executables that appear will be marked as «New».")
                          : res.NewCount == 0
                              ? T("Nothing new since the previous scan ({0}).", previous!.Date.ToString("g"))
                              : T("{0} new items since the previous scan ({1}), marked as «New».", res.NewCount, previous!.Date.ToString("g")));
            Show(InfoBarSeverity.Success, T("Scan completed"), msg);
        }
        catch (Exception ex) { Show(InfoBarSeverity.Error, T("Error while scanning"), ex.Message); }
        finally { SetBusy(false); BtnScan.IsEnabled = true; }
    }

    // ------------------------------------------------------------ other actions
    private async void Analyze_Click(object sender, RoutedEventArgs e) => await Analyze();

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var f = Report.Export(_all.Select(i => (i.C, new StatusResult(i.Status, i.Current, i.Expected))).ToList(),
                                  Context.Reports, App.IsAdmin);
            var open = Fa.Button(Fa.FolderOpen, T("Show in folder"));
            open.Click += (_, _) => Process.Start("explorer.exe", $"/select,\"{f}\"");
            Show(InfoBarSeverity.Success, T("Report exported"), f, open);
        }
        catch (Exception ex) { Show(InfoBarSeverity.Error, T("Could not export"), ex.Message); }
    }

    private void Elevate_Click(object sender, RoutedEventArgs e) => App.Shell?.RelaunchAsAdmin();

    private void Show(InfoBarSeverity sev, string title, string message, ButtonBase? action = null)
    {
        InfoResult.Severity = sev;
        InfoResult.Title = title;
        InfoResult.Message = message;
        InfoResult.ActionButton = action;
        InfoResult.IsOpen = true;
    }
}
