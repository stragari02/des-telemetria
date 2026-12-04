using System.Diagnostics;
using System.Text.Json.Nodes;
using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>
/// Disk space tool: duplicates, generated folders of inactive projects, empty folders, large files
/// and the folders that take up the most. Everything deleted goes to the Recycle Bin with a backup
/// (it shows up in Saved sessions and is undone from there or with «Undo»).
/// </summary>
public sealed partial class DiskSpaceView : UserControl, IToolView
{
    private const string ToolName = "Disk space";
    private const int MaxRows = 300;
    private DiskSpaceResult? _r;
    private readonly List<string> _roots = DiskSpace.DefaultRoots();
    private readonly Dictionary<string, (string Reason, long Bytes)> _checked = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private bool _loaded, _busy;
    private string _section = "drives";
    private List<DiskDrive>? _drives;
    private List<DetectedSystem> _noLetter = new();
    private bool _searchingDrives;

    public DiskSpaceView()
    {
        InitializeComponent();
        ShowRoots();
        UpdateDisk();
    }

    public void Activate()
    {
        if (_loaded) return;
        _loaded = true;
        _r = DiskSpace.Load();
        if (_r is not null)
        {
            _roots.Clear(); _roots.AddRange(_r.Roots);
            ShowRoots();
            CheckRecommended();
            TxtProgress.Text = T("Last analysis {0} · {1:N0} files in {2:0.#} s ({3}). Press «Analyze» to update it.", Ago(_r.Date), _r.Files, _r.Seconds, T(_r.Media));
        }
        else TxtProgress.Text = T("Press «Analyze» to start. It only reads: nothing is deleted without your confirmation.");
        Paint();
    }

    public void Deactivate() { }
    public void Reload() { if (!_busy) { _loaded = false; Activate(); } }

    // ------------------------------------------------------------ home
    public static Summary ComputeSummary()
    {
        var r = DiskSpace.Load();
        if (r is null)
        {
            var d = new DriveInfo(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!);
            return new(T("Not analyzed · {0} {1} free", d.Name.TrimEnd('\\'), Processes.Bytes(d.AvailableFreeSpace)));
        }
        var rec = r.Recoverable;
        return new(T("{0} recoverable · {1} duplicates · {2} development folders · {3}", Processes.Bytes(rec), r.Duplicates.Count, r.Generated.Count, Ago(r.Date)),
                   rec > 5L << 30 ? SummaryLevel.Warning : SummaryLevel.Good);
    }

    public static Summary AnalyzeFromHome()
    {
        var roots = DiskSpace.Load()?.Roots is { Count: > 0 } g ? g : DiskSpace.DefaultRoots();
        DiskSpace.Save(DiskSpace.Analyze(roots));
        return ComputeSummary();
    }

    // ------------------------------------------------------------ folders to analyze
    private void ShowRoots()
    {
        RootsPanel.Children.Clear();
        foreach (var r in _roots)
        {
            var b = new Button { Padding = new Thickness(10, 4, 8, 4) };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            sp.Children.Add(Fa.Icon(Fa.Folder, 13));
            sp.Children.Add(new TextBlock { Text = r });
            if (_roots.Count > 1) { var x = Fa.Icon(Fa.Close, 10); x.Foreground = R("TextFillColorTertiaryBrush"); sp.Children.Add(x); }
            b.Content = sp;
            ToolTipService.SetToolTip(b, _roots.Count > 1 ? T("Remove from the analysis") : T("Analyzed folder"));
            var path = r;
            b.Click += (_, _) => { if (_roots.Count > 1 && !_busy) { _roots.Remove(path); ShowRoots(); } };
            RootsPanel.Children.Add(b);
        }
        UpdateDisk();
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        // Classic dialog: the WinUI picker fails (and closed the app) when it runs as administrator.
        string? picked;
        try { picked = NativeDialogs.PickFolder(this); }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not open the folder dialog"), ex.Message); return; }
        if (picked is null) return;
        var path = picked.TrimEnd('\\');
        if (_roots.Any(r => path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase) || path.Equals(r, StringComparison.OrdinalIgnoreCase)))
        { Info(InfoBarSeverity.Informational, T("Already included"), T("That folder is already inside one of the analyzed ones.")); return; }
        _roots.RemoveAll(r => r.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase));   // the new one contains another
        _roots.Add(path.Length == 2 ? path + "\\" : path);
        ShowRoots();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _roots.Clear(); _roots.AddRange(DiskSpace.DefaultRoots());
        ShowRoots();
    }

    private void UpdateDisk()
    {
        try
        {
            var d = new DriveInfo(Path.GetPathRoot(_roots[0])!);
            TxtDrive.Text = T("Disk {0}", d.Name.TrimEnd('\\')) + (DiskSpace.MediaType(_roots[0]) is var m && m != "Unknown" ? $" ({m})" : "");
            DiskBar.Value = 100.0 * (d.TotalSize - d.AvailableFreeSpace) / d.TotalSize;
            TxtDisk.Text = T("{0} free of {1}", Processes.Bytes(d.AvailableFreeSpace), Processes.Bytes(d.TotalSize));
        }
        catch { TxtDisk.Text = ""; }
    }

    // ------------------------------------------------------------ analysis
    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) { if (_cts is not null) await _cts.CancelAsync(); return; }
        await AnalyzeAsync();
    }

    private async Task AnalyzeAsync()
    {
        if (_busy) return;
        _busy = true; _cts = new CancellationTokenSource();
        TxtAnalyze.Text = T("Cancel"); IcoAnalyze.Glyph = Fa.Close; Bar.Visibility = Visibility.Visible; BtnRecycle.IsEnabled = false;
        var roots = _roots.ToList();
        var prog = new Progress<string>(s => TxtProgress.Text = s);
        try
        {
            var r = await Task.Run(() => DiskSpace.Analyze(roots, prog, _cts.Token));
            DiskSpace.Save(r);
            _r = r;
            CheckRecommended();
            TxtProgress.Text = T("{0:N0} files ({1}) in {2:0.#} s · {3}", r.Files, Processes.Bytes(r.Bytes), r.Seconds, T(r.Media)) + ", "
                             + Plural(r.Threads, "{0} thread", "{0} threads")
                             + (r.CachedHashes > 0 ? " · " + T("{0:N0} hashes reused from the cache", r.CachedHashes) : "");
        }
        catch (OperationCanceledException) { TxtProgress.Text = T("Analysis canceled."); }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while analyzing"), ex.Message); }
        finally
        {
            _cts.Dispose(); _cts = null;
            _busy = false; TxtAnalyze.Text = T("Analyze"); IcoAnalyze.Glyph = Fa.Search; Bar.Visibility = Visibility.Collapsed;
            UpdateDisk();
            Paint();
        }
    }

    // ------------------------------------------------------------ selection
    private static string DuplicateOf(string original) => T("duplicate of {0}", original);
    private static string GeneratedReason(GeneratedFolder d) => T("generated folder of a project unchanged since {0}", d.LastActivity.ToString("yyyy-MM-dd"));

    private void CheckRecommended()
    {
        _checked.Clear();
        if (_r is null) return;
        foreach (var g in _r.Duplicates)
            foreach (var c in g.Paths.Skip(1)) _checked[c] = (DuplicateOf(g.Paths[0]), g.Bytes);
        foreach (var d in _r.Generated.Where(d => d.Kind == GeneratedKind.Regenerable))
            _checked[d.Path] = (GeneratedReason(d), d.Bytes);
    }

    private void Recommended_Click(object sender, RoutedEventArgs e) { CheckRecommended(); Paint(); }
    private void UncheckAll_Click(object sender, RoutedEventArgs e) { _checked.Clear(); Paint(); }

    private void Sections_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _section = sender.SelectedItem?.Tag as string ?? "dup";
        Paint();
    }

    private void UpdateTotal()
    {
        var bytes = _checked.Values.Sum(v => v.Bytes);
        TxtTotal.Text = _r is null ? T("Not analyzed")
            : Plural(_checked.Count, "Checked: {0:N0} item", "Checked: {0:N0} items") + " · " + Processes.Bytes(bytes) + "   ·   " + T("Recoverable without doubt: {0}", Processes.Bytes(_r.Recoverable));
        TxtRecycle.Text = _checked.Count > 0 ? T("Send to the Recycle Bin ({0})", Processes.Bytes(bytes)) : T("Send to the Recycle Bin");
        BtnRecycle.IsEnabled = !_busy && _checked.Count > 0;
    }

    // ------------------------------------------------------------ lists
    private void Paint()
    {
        ListPanel.Children.Clear();
        var r = _r;
        SecDup.Text = r is null ? T("Duplicates") : T("Duplicates ({0})", r.Duplicates.Count);
        SecDev.Text = r is null ? T("Development junk") : T("Development junk ({0})", r.Generated.Count);
        SecEmpty.Text = r is null ? T("Empty folders") : T("Empty folders ({0})", r.Empty.Count);
        SecLarge.Text = r is null ? T("Large files") : T("Large files ({0})", r.Large.Count);
        UpdateTotal();
        if (_section == "drives") { PaintDrives(); return; }
        if (r is null) { EmptyState(T("There is no analysis yet"), T("Choose which folders to analyze and press «Analyze». The first time it can take a few minutes on large or mechanical disks.")); return; }

        switch (_section)
        {
            case "dup":
                AddNote(T("Files of 1 MB or more with identical content (SHA-256). The oldest one is always kept; the copies are checked. Recoverable: {0}.", Processes.Bytes(r.Duplicates.Sum(d => d.Recoverable))));
                if (r.Duplicates.Count == 0) { EmptyState(T("No duplicates"), T("There are no repeated files of 1 MB or more (outside AppData, .git and node_modules).")); break; }
                foreach (var g in r.Duplicates.Take(MaxRows))
                {
                    var group = new StackPanel { Spacing = 2 };
                    group.Children.Add(new TextBlock
                    {
                        Text = $"{Path.GetFileName(g.Paths[0])}  ·  {Processes.Bytes(g.Bytes)} × {g.Paths.Count}  ·  " + T("recoverable {0}", Processes.Bytes(g.Recoverable)),
                        FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 8, 0, 2)
                    });
                    for (var i = 0; i < g.Paths.Count; i++)
                        group.Children.Add(i == 0
                            ? Row(Path.GetDirectoryName(g.Paths[i])!, "", g.Bytes, g.Paths[i], null, false, Pill(T("Kept"), "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush"))
                            : Row(Path.GetDirectoryName(g.Paths[i])!, "", g.Bytes, g.Paths[i], DuplicateOf(g.Paths[0]), false, Pill(T("Duplicate copy"), "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush")));
                    ListPanel.Children.Add(group);
                }
                Trimmed(r.Duplicates.Count);
                break;

            case "dev":
                AddNote(T("Folders generated by development tools (node_modules, .venv, __pycache__, Rust target, .next…) in projects with no changes in 90 days. «Regenerable» is recreated with the project tool (npm install, pip…); «Review» may be a deliberate output.") + " "
                     + (r.GeneratedSmall > 0
                        ? T("{0} folders of active projects and {1} small dist/build folders ({2}) are not touched.", r.GeneratedActive, r.GeneratedSmall, Processes.Bytes(r.SmallBytes))
                        : T("{0} folders of active projects are not touched.", r.GeneratedActive)));
                if (r.Generated.Count == 0) { EmptyState(T("Nothing to clean"), T("There are no generated folders in inactive projects.")); break; }
                foreach (var d in r.Generated.Take(MaxRows))
                    ListPanel.Children.Add(Row($"{Path.GetFileName(d.Path)}  ·  {Path.GetFileName(d.Project)}",
                        d.Path + "\n" + T("Project unchanged since {0} ({1:0} days)", d.LastActivity.ToString("yyyy-MM-dd"), (DateTime.Now - d.LastActivity).TotalDays),
                        d.Bytes, d.Path, GeneratedReason(d), true,
                        d.Kind == GeneratedKind.Regenerable ? Pill(T("Regenerable"), "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush")
                                                            : Pill(T("Review"), "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush")));
                Trimmed(r.Generated.Count);
                break;

            case "empty":
                AddNote(T("Folders without any file (only the top one of each branch is shown). Your user folders (Music, Videos…), link targets and AppData or .git folders are never proposed. Some apps expect to find their folders: review before checking."));
                if (r.Empty.Count == 0) { EmptyState(T("No empty folders"), ""); break; }
                foreach (var v in r.Empty.Take(MaxRows))
                    ListPanel.Children.Add(Row(Path.GetFileName(v.Path), v.Path + (v.Nested > 0 ? "\n" + Plural(v.Nested, "Includes {0} empty subfolder", "Includes {0} empty subfolders") : ""),
                        -1, v.Path, T("empty folder"), true));
                Trimmed(r.Empty.Count);
                break;

            case "large":
                AddNote(T("The {0} largest files (≥ {1}). None is checked automatically: review whether you need them.", r.Large.Count, Processes.Bytes(DiskSpace.MinLarge)));
                if (r.Large.Count == 0) { EmptyState(T("No large files"), ""); break; }
                foreach (var g in r.Large)
                    ListPanel.Children.Add(Row(Path.GetFileName(g.Path), Path.GetDirectoryName(g.Path) + "\n" + T("Modified {0} · last access {1}", g.Modified.ToString("yyyy-MM-dd"), g.LastAccess.ToString("yyyy-MM-dd")),
                        g.Bytes, g.Path, T("large file"), false));
                break;

            case "folders":
                AddNote(T("What each folder takes up (two levels below what was analyzed). Informational only: open the folder to review it."));
                foreach (var c in r.Folders)
                    ListPanel.Children.Add(Row(c.Level == 0 ? c.Path : Path.GetFileName(c.Path), c.Level == 0 ? T("Total analyzed") : c.Path,
                        c.Bytes, c.Path, null, true, c.Level == 0 ? Pill(T("Root"), "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush") : null,
                        c.Level == 0 ? null : c.Percent));
                break;
        }
    }

    // ------------------------------------------------------------ drives and systems
    private async Task SearchDrives()
    {
        if (_searchingDrives) return;
        _searchingDrives = true;
        try
        {
            var t1 = Task.Run(DriveSystems.Drives);
            var t2 = Task.Run(DriveSystems.SystemsWithoutLetter);
            _drives = await t1; _noLetter = await t2;
        }
        catch (Exception ex) { _drives = new(); Info(InfoBarSeverity.Error, T("The drives could not be read"), ex.Message); }
        finally { _searchingDrives = false; if (_section == "drives") Paint(); }
    }

    private void PaintDrives()
    {
        if (_drives is null)
        {
            AddNote(T("Searching for drives and operating systems…"));
            _ = SearchDrives();
            return;
        }
        var head = new Grid();
        head.Children.Add(Note(T("Analyze any drive (duplicates, development junk, empty folders…) or clean the operating system it contains with that system's own cleanup.")));
        var refresh = IconButton("\uE72C", T("Search for drives again"), () => { _drives = null; Paint(); });
        refresh.HorizontalAlignment = HorizontalAlignment.Right;
        head.Children.Add(refresh);
        ListPanel.Children.Add(head);

        foreach (var u in _drives)
        {
            var used = u.Total == 0 ? 0 : 100.0 * (u.Total - u.Free) / u.Total;
            var tone = used > 90 ? Tone.Critical : used > 80 ? Tone.Warning : Tone.Neutral;
            var analyze = Fa.Button(Fa.Search, T("Analyze this drive"), T("Duplicates, development junk, empty folders and large files"), accent: true);
            analyze.IsEnabled = !_busy;
            analyze.Click += async (_, _) =>
            {
                _roots.Clear(); _roots.Add(u.Root); ShowRoots();
                Sections.SelectedItem = SecDup;
                await AnalyzeAsync();
            };
            var add = IconButton("\uE710", T("Add this drive to the analysis"), () =>
            {
                if (_busy || _roots.Any(x => x.Equals(u.Root, StringComparison.OrdinalIgnoreCase))) return;
                _roots.RemoveAll(x => x.StartsWith(u.Root, StringComparison.OrdinalIgnoreCase));
                _roots.Add(u.Root); ShowRoots();
                Info(InfoBarSeverity.Informational, T("{0} added", u.Letter), T("Press «Analyze» to include it."));
            });
            var badges = new List<UIElement> { Badge(u.Media is "SSD" or "HDD" ? u.Media : T(u.Kind)) };
            if (u.Systems.Count == 0) badges.Add(Badge(T("No operating system")));
            var card = Card(Icon("\uEDA2", tone), $"{u.Letter} {u.Label}".Trim(),
                $"{u.Format} · " + T("{0} free of {1}", Processes.Bytes(u.Free), Processes.Bytes(u.Total)),
                T("{0:0} % used", used), tone, badges, new UIElement[] { analyze, add });
            ((StackPanel)((Grid)card.Child).Children[1]).Children.Add(new ProgressBar
            {
                Value = used, Maximum = 100, Height = 4, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0)
            });
            ListPanel.Children.Add(card);

            foreach (var s in u.Systems)
            {
                var clean = Fa.Button(Fa.Broom, T("Clean this system…"), T("Cleanup specific to this operating system"));
                clean.IsEnabled = !_busy;
                clean.Click += async (_, _) => await CleanSystem(s);
                var row = Card(Icon(SystemGlyph(s.Kind), Tone.Neutral), s.Name, s.Detail, buttons: new UIElement[] { clean });
                row.Margin = new Thickness(36, 0, 0, 0);
                ListPanel.Children.Add(row);
            }
        }

        if (_noLetter.Count > 0)
        {
            ListPanel.Children.Add(Heading(T("Other systems on your disks (Windows cannot read them)")));
            foreach (var s in _noLetter)
                ListPanel.Children.Add(Card(Icon(SystemGlyph(s.Kind)), s.Name, $"{s.Detail}\n{DriveSystems.Instructions(s)}",
                    badges: new[] { Badge(T("Report only")) }));
        }
    }

    private static string SystemGlyph(SystemKind t) => t switch
    {
        SystemKind.CurrentWindows or SystemKind.InstalledWindows => "\uE7F8",
        SystemKind.PreviousWindows => "\uE81C",
        SystemKind.Docker => "\uE7B8",
        _ => "\uE756"
    };

    /// <summary>Dialog with the system-specific cleanup: measures each category while it is shown and cleans the checked ones.</summary>
    private async Task CleanSystem(DetectedSystem s)
    {
        var cats = DriveSystems.Cleanup(s);
        var rows = new List<(CleanupCategory C, CheckBox Box, TextBlock Size)>();
        var list = new StackPanel { Spacing = 6, MinWidth = 560 };
        list.Children.Add(Note(s.Kind switch
        {
            SystemKind.CurrentWindows => T("The same categories as the PC cleaner: temporary files and caches that regenerate."),
            SystemKind.InstalledWindows => T("That Windows is not running, so its temporary files and caches can be deleted without anything holding them open. Documents, cookies, history and passwords are never touched."),
            SystemKind.PreviousWindows => T("Windows.old is a full copy of your previous Windows."),
            SystemKind.WslLinux => T("The commands run inside that distribution as root (wsl -d … -u root). Afterwards, compacting the virtual disk gives the space back to Windows."),
            SystemKind.Docker => T("It uses the Docker command line (docker builder/image/container prune). It never touches tagged images or volumes."),
            _ => ""
        }));
        foreach (var c in cats)
        {
            var enabled = !c.Admin || App.IsAdmin;
            var box = new CheckBox { IsChecked = c.Default && enabled, IsEnabled = enabled, MinWidth = 0 };
            var size = new TextBlock { Text = T("measuring…"), MinWidth = 110, TextAlignment = TextAlignment.Right };
            var badges = new List<UIElement>();
            if (c.Admin) badges.Add(Badge(enabled ? T("Admin") : T("Requires admin"), enabled ? Tone.Neutral : Tone.Warning));
            if (c.Irreversible) badges.Add(Badge(T("Irreversible"), Tone.Critical));
            var t = Card(box, c.Name, c.Description + (c.Note is null ? "" : "\n" + c.Note), badges: badges);
            Grid.SetColumn(size, 2); size.VerticalAlignment = VerticalAlignment.Center; ((Grid)t.Child).Children.Add(size);
            list.Children.Add(t);
            rows.Add((c, box, size));
        }
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Clean {0}", s.Name), Content = new ScrollViewer { Content = list, MaxHeight = 520 },
            PrimaryButtonText = T("Clean the checked items"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close,
        };
        dlg.Resources["ContentDialogMaxWidth"] = 760.0;

        // Measure in the background while the dialog is open.
        _ = Task.Run(() =>
        {
            foreach (var f in rows)
            {
                if (f.C.Admin && !App.IsAdmin) { DispatcherQueue.TryEnqueue(() => f.Size.Text = "—"); continue; }
                PcCleanup.Analyze(f.C);
                DispatcherQueue.TryEnqueue(() =>
                {
                    f.Size.Text = f.C.Error is { } err ? err : f.C.Bytes == 0 ? T("empty") : Processes.Bytes(f.C.Bytes);
                    f.Size.TextWrapping = TextWrapping.Wrap; f.Size.MaxWidth = 170;
                    f.Size.Foreground = R(f.C.Error is not null ? "SystemFillColorCautionBrush" : f.C.Bytes > 500L << 20 ? "SystemFillColorCautionBrush" : "TextFillColorPrimaryBrush");
                });
            }
        });

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var sel = rows.Where(f => f.Box.IsChecked == true && f.Box.IsEnabled).Select(f => f.C).ToList();
        if (sel.Count == 0) return;
        if (sel.Any(c => c.Irreversible))
        {
            var conf = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = T("There are irreversible items"),
                Content = string.Join("\n", sel.Where(c => c.Irreversible).Select(c => $"• {c.Name}: {c.Note ?? c.Description}")) + "\n\n" + T("Continue?"),
                PrimaryButtonText = T("Yes, clean"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
            };
            if (await conf.ShowAsync() != ContentDialogResult.Primary) return;
        }

        _busy = true; Bar.Visibility = Visibility.Visible; BtnAnalyze.IsEnabled = false; BtnRecycle.IsEnabled = false;
        long freed = 0; int deleted = 0, skipped = 0;
        var errors = new List<string>();
        try
        {
            var prog = new Progress<string>(x => TxtProgress.Text = x);
            foreach (var c in sel)
            {
                TxtProgress.Text = T("Cleaning: {0}…", c.Name);
                try
                {
                    var r = await Task.Run(() => PcCleanup.Clean(c, prog));
                    freed += r.Freed; deleted += r.Deleted; skipped += r.Skipped;
                }
                catch (Exception ex) { errors.Add($"{c.Name}: {ex.Message}"); }
            }
            Info(errors.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, T("{0}: {1} freed", s.Name, Processes.Bytes(freed)),
                 (deleted > 0 ? T("{0:N0} files deleted.", deleted) + " " : "") + (skipped > 0 ? T("{0:N0} in use or without permission were skipped.", skipped) + " " : "")
                 + (errors.Count > 0 ? string.Join("; ", errors) : ""));
            TxtProgress.Text = T("Cleanup completed.");
        }
        finally
        {
            _busy = false; Bar.Visibility = Visibility.Collapsed; BtnAnalyze.IsEnabled = true;
            UpdateDisk();
            _drives = null;
            Paint();
        }
    }

    private void Trimmed(int total)
    {
        if (total > MaxRows) AddNote(T("Showing the first {0} of {1:N0}.", MaxRows, total));
    }

    private void AddNote(string t) => ListPanel.Children.Add(new TextBlock
    {
        Text = t, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush"), Margin = new Thickness(2, 0, 0, 4)
    });

    private void EmptyState(string title, string text)
    {
        var sp = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 40, 0, 0) };
        sp.Children.Add(new FontIcon { Glyph = "\uEDA2", FontSize = 32, Foreground = R("TextFillColorTertiaryBrush") });
        sp.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        if (text.Length > 0) sp.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, TextAlignment = TextAlignment.Center, Foreground = R("TextFillColorSecondaryBrush") });
        ListPanel.Children.Add(sp);
    }

    /// <param name="reason">null = no checkbox (informational only or an item that is kept).</param>
    private Border Row(string title, string detail, long bytes, string path, string? reason, bool isDir, Border? pill = null, double? percent = null)
    {
        var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 8, 8, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (reason is not null)
        {
            var box = new CheckBox { IsChecked = _checked.ContainsKey(path), MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, IsEnabled = !_busy };
            box.Checked += (_, _) => { _checked[path] = (reason, Math.Max(0, bytes)); UpdateTotal(); };
            box.Unchecked += (_, _) => { _checked.Remove(path); UpdateTotal(); };
            g.Children.Add(box);
        }
        else g.Children.Add(new FontIcon { Glyph = isDir ? "\uE8B7" : "\uE8A5", FontSize = 16, Width = 20, VerticalAlignment = VerticalAlignment.Center, Foreground = R("TextFillColorTertiaryBrush") });

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (pill is not null) head.Children.Add(pill);
        info.Children.Add(head);
        if (detail.Length > 0) info.Children.Add(new TextBlock { Text = detail, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush"), IsTextSelectionEnabled = true });
        if (percent is { } p) info.Children.Add(new ProgressBar { Value = p, Maximum = 100, Height = 4, Margin = new Thickness(0, 4, 0, 0), MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left });
        Grid.SetColumn(info, 1);
        g.Children.Add(info);

        var size = new TextBlock
        {
            Text = bytes < 0 ? "" : Processes.Bytes(bytes) + (percent is { } q ? $"\n{q:0.#} %" : ""), FontWeight = FontWeights.SemiBold, MinWidth = 90,
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Foreground = R(bytes >= 1L << 30 ? "SystemFillColorCautionBrush" : "TextFillColorPrimaryBrush")
        };
        Grid.SetColumn(size, 2);
        g.Children.Add(size);

        var open = new Button { Content = Fa.Icon(Fa.FolderOpen), Padding = new Thickness(9, 8, 9, 8), VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(open, T("Show in File Explorer"));
        open.Click += (_, _) => Open(path);
        Grid.SetColumn(open, 3);
        g.Children.Add(open);

        return new Border
        {
            CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Child = g,
            Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("HudStrokeBrush")
        };
    }

    private void Open(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
        else Info(InfoBarSeverity.Warning, T("It no longer exists"), path);
    }

    // ------------------------------------------------------------ send to the Recycle Bin
    private async void Recycle_Click(object sender, RoutedEventArgs e)
    {
        if (_r is null || _checked.Count == 0) return;
        var sel = _checked.ToList();
        var bytes = sel.Sum(s => s.Value.Bytes);
        var body = new StackPanel { Spacing = 8 };
        void Line(string t, int n) { if (n > 0) body.Children.Add(new TextBlock { Text = $"• {t}: {n:N0}" }); }
        var byPath = sel.Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Line(T("Duplicate copies"), _r.Duplicates.Sum(g => g.Paths.Skip(1).Count(byPath.Contains)));
        Line(T("Development folders"), _r.Generated.Count(g => byPath.Contains(g.Path)));
        Line(T("Empty folders"), _r.Empty.Count(v => byPath.Contains(v.Path)));
        Line(T("Large files"), _r.Large.Count(g => byPath.Contains(g.Path)));
        body.Children.Add(new TextBlock
        {
            Text = T("They go to the Recycle Bin and are recorded in «Saved sessions»: you can undo it from there or with the «Undo» button. If something does not fit in the Recycle Bin, Windows will ask you before deleting it permanently."),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush")
        });
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Content = body,
            Title = sel.Count == 1 ? T("Send {0:N0} item ({1}) to the Recycle Bin?", sel.Count, Processes.Bytes(bytes))
                                   : T("Send {0:N0} items ({1}) to the Recycle Bin?", sel.Count, Processes.Bytes(bytes)),
            PrimaryButtonText = T("Send to the Recycle Bin"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _busy = true; BtnRecycle.IsEnabled = false; BtnAnalyze.IsEnabled = false; Bar.Visibility = Visibility.Visible;
        var records = new List<JsonObject>();
        var errors = new List<string>();
        try
        {
            var prog = new Progress<string>(s => TxtProgress.Text = s);
            var session = await Task.Run(() =>
            {
                var n = 0;
                foreach (var (path, (reason, _)) in sel)
                {
                    ((IProgress<string>)prog).Report(T("Sending to the Recycle Bin ({0} of {1}): {2}", ++n, sel.Count, path));
                    try { records.Add(SafeFiles.SendToRecycleBin(path, ToolName, reason)); }
                    catch (Exception ex) { errors.Add($"{Path.GetFileName(path)}: {ex.Message}"); }
                }
                return records.Count > 0 ? Context.Backups.Save(records) : null;
            });

            var done = records.Select(x => x["Original"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var g in _r.Duplicates) g.Paths.RemoveAll(x => done.Contains(x));
            _r.Duplicates.RemoveAll(g => g.Paths.Count < 2);
            _r.Generated.RemoveAll(x => done.Contains(x.Path));
            _r.Empty.RemoveAll(x => done.Contains(x.Path));
            _r.Large.RemoveAll(x => done.Contains(x.Path));
            foreach (var h in done) _checked.Remove(h);
            DiskSpace.Save(_r);

            var freed = sel.Where(s => done.Contains(s.Key)).Sum(s => s.Value.Bytes);
            TxtProgress.Text = T("{0:N0} items sent to the Recycle Bin ({1}).", done.Count, Processes.Bytes(freed));
            Button? undo = null;
            if (session is not null)
            {
                undo = new Button { Content = T("Undo") };
                var file = session;
                undo.Click += async (_, _) => await Undo(file);
            }
            Info(errors.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                 T("{0:N0} items in the Recycle Bin · {1}", done.Count, Processes.Bytes(freed)),
                 (errors.Count == 0 ? "" : T("{0} could not be sent: {1}.", errors.Count, string.Join("; ", errors.Take(5)) + (errors.Count > 5 ? "…" : "")) + " ")
                 + T("The space is fully freed when you empty the Recycle Bin."), undo);
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while sending to the Recycle Bin"), ex.Message); }
        finally
        {
            _busy = false; BtnAnalyze.IsEnabled = true; Bar.Visibility = Visibility.Collapsed;
            UpdateDisk();
            Paint();
        }
    }

    private async Task Undo(string file)
    {
        _busy = true; Bar.Visibility = Visibility.Visible; InfoResult.IsOpen = false;
        try
        {
            var (ok, err) = await Task.Run(() =>
            {
                var s = Sessions.List().FirstOrDefault(x => x.File.Equals(file, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException(T("The saved session was not found."));
                return Sessions.Restore(s);
            });
            Info(err.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, T("{0:N0} items restored", ok.Count),
                 (err.Count == 0 ? "" : T("{0} could not be restored: {1}.", err.Count, string.Join("; ", err.Values.Take(3))) + " ")
                 + T("Analyze again to see them in the list."));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not undo"), ex.Message); }
        finally { _busy = false; Bar.Visibility = Visibility.Collapsed; UpdateDisk(); UpdateTotal(); }
    }

    // ------------------------------------------------------------ utilities
    private void Info(InfoBarSeverity s, string t, string m, ButtonBase? action = null)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.ActionButton = action; InfoResult.IsOpen = true;
    }

    private static Border Pill(string t, string background, string color) => new()
    {
        Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), Background = R(background), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = t, FontSize = 11, Foreground = R(color) }
    };
}
