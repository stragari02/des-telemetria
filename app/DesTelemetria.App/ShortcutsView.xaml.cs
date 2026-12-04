using System.Diagnostics;
using System.Text.Json.Nodes;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>Shortcuts and paths tool: broken shortcuts and links, PATH and orphan uninstallers.</summary>
public sealed partial class ShortcutsView : UserControl, IToolView
{
    private sealed record Data(List<BrokenShortcut> Shortcuts, int ShortcutsChecked, List<BrokenLink> Links, int LinksChecked,
                               List<PathEntry> Path, Dictionary<string, int> PathTotals, List<Orphan> Orphans, int Programs, List<string> Roots);

    private Data? _d;
    private readonly HashSet<string> _marked = new(StringComparer.OrdinalIgnoreCase);
    private bool _analyzed, _busy;
    private string _section = "lnk";

    public ShortcutsView()
    {
        InitializeComponent();
        Paint();
    }

    public void Activate() { if (!_analyzed) { _analyzed = true; _ = Analyze(); } }
    public void Deactivate() { }
    public void Reload() { if (!_busy) _ = Analyze(); }

    // ------------------------------------------------------------ home (fast: without walking the disk)
    public static Summary ComputeSummary()
    {
        var (lnk, _) = ShortcutsAndPaths.BrokenShortcuts();
        var (path, _) = ShortcutsAndPaths.PathProblems();
        var (orphans, _) = ShortcutsAndPaths.Orphans();
        var useful = lnk.Count(a => !a.Recent);
        var total = useful + path.Count + orphans.Count;
        if (total == 0) return new(T("No broken shortcuts or useless entries in the PATH"), SummaryLevel.Good);
        var parts = new List<string>();
        if (useful > 0) parts.Add(Plural(useful, "{0} broken shortcut", "{0} broken shortcuts"));
        if (path.Count > 0) parts.Add(Plural(path.Count, "{0} useless entry in the PATH", "{0} useless entries in the PATH"));
        if (orphans.Count > 0) parts.Add(Plural(orphans.Count, "{0} orphan uninstaller", "{0} orphan uninstallers"));
        return new(string.Join(" · ", parts), useful + path.Count > 0 ? SummaryLevel.Warning : SummaryLevel.Neutral);
    }

    // ------------------------------------------------------------ analysis
    private static string Key(BrokenShortcut a) => "lnk|" + a.Path;
    private static string Key(BrokenLink e) => "link|" + e.Path;
    private static string Key(PathEntry p) => $"path|{p.Scope}|{p.Index}";
    private static bool CanFixPath(PathEntry p) => p.Scope == "User" || App.IsAdmin;

    private void Analyze_Click(object sender, RoutedEventArgs e) => _ = Analyze();

    private async Task Analyze()
    {
        if (_busy) return;
        Busy(true, T("Analyzing shortcuts, PATH and installed programs…"));
        try
        {
            var roots = DiskSpace.Load()?.Roots is { Count: > 0 } r ? r : DiskSpace.DefaultRoots();
            var prog = new Progress<string>(s => TxtProgress.Text = s);
            var tLnk = Task.Run(ShortcutsAndPaths.BrokenShortcuts);
            var tPath = Task.Run(ShortcutsAndPaths.PathProblems);
            var tOrphans = Task.Run(ShortcutsAndPaths.Orphans);
            var tLinks = Task.Run(() => ShortcutsAndPaths.BrokenLinks(roots, prog));
            await Task.WhenAll(tLnk, tPath, tOrphans, tLinks);
            _d = new(tLnk.Result.Broken, tLnk.Result.Checked, tLinks.Result.Broken, tLinks.Result.Checked,
                     tPath.Result.Problems, tPath.Result.Entries, tOrphans.Result.Orphans, tOrphans.Result.Programs, roots);
            _marked.Clear();
            foreach (var a in _d.Shortcuts.Where(a => !a.Recent)) _marked.Add(Key(a));
            foreach (var l in _d.Links) _marked.Add(Key(l));
            foreach (var p in _d.Path.Where(CanFixPath)) _marked.Add(Key(p));
            TxtProgress.Text = T("{0} shortcuts, {1} links, {2} PATH entries and {3} programs checked.",
                _d.ShortcutsChecked.ToString("N0"), _d.LinksChecked.ToString("N0"), _d.PathTotals.Values.Sum(), _d.Programs.ToString("N0"));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while analyzing"), ex.Message); }
        finally { Busy(false); Paint(); }
    }

    private void Busy(bool on, string? text = null)
    {
        _busy = on;
        Bar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        BtnAnalyze.IsEnabled = !on;
        if (text is not null) TxtProgress.Text = text;
        UpdateTotal();
    }

    private void Sections_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _section = sender.SelectedItem?.Tag as string ?? "lnk";
        Paint();
    }

    private void UpdateTotal()
    {
        TxtTotal.Text = _d is null ? T("Analyzing…") : T("Marked: {0}", _marked.Count);
        TxtBtnFix.Text = _marked.Count > 0 ? Plural(_marked.Count, "Fix {0} marked item", "Fix {0} marked items") : T("Fix marked");
        BtnFix.IsEnabled = !_busy && _marked.Count > 0;
    }

    private CheckBox Box(string key, bool enabled = true)
    {
        var c = new CheckBox { IsChecked = _marked.Contains(key), MinWidth = 0, IsEnabled = enabled && !_busy };
        c.Checked += (_, _) => { _marked.Add(key); UpdateTotal(); };
        c.Unchecked += (_, _) => { _marked.Remove(key); UpdateTotal(); };
        return c;
    }

    private static void Reveal(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    // ------------------------------------------------------------ lists
    private void Paint()
    {
        ListPanel.Children.Clear();
        var d = _d;
        SecLnk.Text = d is null ? T("Broken shortcuts") : T("Broken shortcuts ({0})", d.Shortcuts.Count);
        SecLinks.Text = d is null ? T("Broken links") : T("Broken links ({0})", d.Links.Count);
        SecPath.Text = d is null ? "PATH" : $"PATH ({d.Path.Count})";
        SecOrphans.Text = d is null ? T("Orphan uninstallers") : T("Orphan uninstallers ({0})", d.Orphans.Count);
        UpdateTotal();
        if (d is null) return;

        switch (_section)
        {
            case "lnk":
                ListPanel.Children.Add(Note(T("Shortcuts (.lnk) on the desktop, Start menu, taskbar, startup and Recent whose target no longer exists. Those that point to the network, to disconnected drives or to Store apps are not judged. They go to the Recycle Bin.")));
                if (d.Shortcuts.Count == 0) { ListPanel.Children.Add(Empty(T("No broken shortcuts"), T("{0} checked.", d.ShortcutsChecked.ToString("N0")))); break; }
                foreach (var group in d.Shortcuts.GroupBy(a => a.Location))
                {
                    ListPanel.Children.Add(Heading($"{group.Key} ({group.Count()})" + (group.First().Recent ? " · " + T("history of opened files, not marked by default") : "")));
                    foreach (var a in group)
                        ListPanel.Children.Add(Card(Box(Key(a)), Path.GetFileNameWithoutExtension(a.Path), T("Points to: {0}", a.Target) + "\n" + a.Path,
                            buttons: new[] { IconButton("", T("Show in File Explorer"), () => Reveal(a.Path)) }));
                }
                break;

            case "links":
                ListPanel.Children.Add(Note(T("Symbolic links and junctions whose target no longer exists, in: {0}.", string.Join(", ", d.Roots)) + " "
                    + T("ONLY the link is removed (never a target) and it can be recreated from «Saved sessions».")));
                if (d.Links.Count == 0) { ListPanel.Children.Add(Empty(T("No broken links"), T("{0} links checked.", d.LinksChecked.ToString("N0")))); break; }
                foreach (var l in d.Links)
                    ListPanel.Children.Add(Card(Box(Key(l)), Path.GetFileName(l.Path), T("Points to: {0}", l.Target) + "\n" + l.Path,
                        badges: new[] { Badge(l.IsDirectory ? T("Folder") : T("File")) },
                        buttons: new[] { IconButton("", T("Show in File Explorer"), () => Reveal(l.Path)) }));
                break;

            case "path":
                ListPanel.Children.Add(Note(T("PATH folders that do not exist or are repeated: Windows walks them every time a program is searched.") + " "
                    + T("The system PATH has {0} entries and the user one {1}.", d.PathTotals.GetValueOrDefault("Machine"), d.PathTotals.GetValueOrDefault("User")) + " "
                    + T("The whole previous value is saved to restore it; %VARIABLES% are kept.")));
                if (!App.IsAdmin && d.Path.Any(p => p.Scope == "Machine"))
                    ListPanel.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational, Title = T("System PATH"), Message = T("Fixing the system PATH requires running the app as administrator.") });
                if (d.Path.Count == 0) { ListPanel.Children.Add(Empty(T("The PATH is clean"))); break; }
                foreach (var p in d.Path)
                    ListPanel.Children.Add(Card(Box(Key(p), CanFixPath(p)), p.Entry.Trim().Length == 0 ? T("(empty)") : p.Entry.Trim(), p.Problem,
                        badges: new[] { Badge(p.Scope == "User" ? T("User") : T("System"), p.Scope == "User" ? Tone.Neutral : Tone.Warning) }));
                break;

            case "orphans":
                ListPanel.Children.Add(Note(T("Programs that are still in «Installed apps» although their folder or their uninstaller no longer exist. Informational only: first try to uninstall it from Settings or with «winget uninstall»; if that fails, the registry key can be deleted by hand after reviewing it.")));
                if (d.Orphans.Count == 0) { ListPanel.Children.Add(Empty(T("No orphan uninstallers"), T("{0} registered programs.", d.Programs.ToString("N0")))); break; }
                foreach (var h in d.Orphans)
                    ListPanel.Children.Add(Card(Icon("", Tone.Warning), h.Name, string.Join("\n", h.Reasons) + "\n" + T("Key: {0}", h.Key),
                        badges: h.Publisher.Length > 0 ? new[] { Badge(h.Publisher) } : null,
                        buttons: new[] { IconButton("", T("Copy the registry key"), () =>
                        {
                            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                            dp.SetText(h.Key);
                            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                        }) }));
                break;
        }
    }

    // ------------------------------------------------------------ fix
    private async void Fix_Click(object sender, RoutedEventArgs e)
    {
        if (_d is null || _marked.Count == 0) return;
        var lnk = _d.Shortcuts.Where(a => _marked.Contains(Key(a))).ToList();
        var links = _d.Links.Where(x => _marked.Contains(Key(x))).ToList();
        var path = _d.Path.Where(p => _marked.Contains(Key(p)) && CanFixPath(p)).ToList();

        var body = new StackPanel { Spacing = 6 };
        if (lnk.Count > 0) body.Children.Add(new TextBlock { Text = "• " + T("{0} broken shortcuts → to the Recycle Bin", lnk.Count) });
        if (links.Count > 0) body.Children.Add(new TextBlock { Text = "• " + T("{0} broken links → only the link is removed", links.Count) });
        if (path.Count > 0) body.Children.Add(new TextBlock { Text = "• " + T("{0} PATH entries → removed (open apps keep the previous PATH until they are restarted)", path.Count) });
        body.Children.Add(Note(T("Everything is recorded in «Saved sessions» and can be undone from there or with the «Undo» button.")));
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Fix what is marked?"), Content = body,
            PrimaryButtonText = T("Fix"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        Busy(true, T("Fixing…"));
        var records = new List<JsonObject>();
        var errors = new List<string>();
        try
        {
            var session = await Task.Run(() =>
            {
                foreach (var a in lnk)
                    try { records.Add(SafeFiles.SendToRecycleBin(a.Path, ShortcutsAndPaths.Tool, T("broken shortcut (it pointed to {0})", a.Target), shortcut: true)); }
                    catch (Exception ex) { errors.Add($"{Path.GetFileName(a.Path)}: {ex.Message}"); }
                foreach (var x in links)
                    try { records.Add(SafeFiles.DeleteLink(x.Path, x.Target, ShortcutsAndPaths.Tool)); }
                    catch (Exception ex) { errors.Add($"{Path.GetFileName(x.Path)}: {ex.Message}"); }
                foreach (var g in path.GroupBy(p => p.Scope))
                    try { records.Add(ShortcutsAndPaths.RemoveFromPath(g.Key, g.ToList())); }
                    catch (Exception ex) { errors.Add(T("PATH of {0}", ShortcutsAndPaths.ScopeName(g.Key)) + $": {ex.Message}"); }
                return records.Count > 0 ? Context.Backups.Save(records) : null;
            });
            Button? undo = null;
            if (session is not null)
            {
                undo = new Button { Content = T("Undo") };
                undo.Click += async (_, _) => await Undo(session);
            }
            Info(errors.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, Plural(records.Count, "{0} fix applied", "{0} fixes applied"),
                 errors.Count == 0 ? T("You can undo them here or from «Saved sessions».") : T("{0} failed: {1}", errors.Count, string.Join("; ", errors.Take(4))), undo);
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while fixing"), ex.Message); }
        finally { Busy(false); }
        await Analyze();
    }

    private async Task Undo(string file)
    {
        InfoResult.IsOpen = false;
        Busy(true, T("Undoing…"));
        try
        {
            var (ok, err) = await Task.Run(() => Sessions.Restore(
                Sessions.List().FirstOrDefault(x => x.File.Equals(file, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(T("The saved session was not found."))));
            Info(err.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, Plural(ok.Count, "{0} change undone", "{0} changes undone"),
                 err.Count == 0 ? "" : string.Join("; ", err.Values.Take(3)));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not undo"), ex.Message); }
        finally { Busy(false); }
        await Analyze();
    }

    private void Info(InfoBarSeverity s, string t, string m, ButtonBase? action = null)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.ActionButton = action; InfoResult.IsOpen = true;
    }
}
