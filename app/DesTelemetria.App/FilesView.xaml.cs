using System.Collections.ObjectModel;
using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static DesTelemetria.Ui;

namespace DesTelemetria;

public sealed class FileItem
{
    public FileItem(AnalyzedFile a) { A = a; }
    public AnalyzedFile A { get; }
    public string Name => Path.GetFileName(A.Path);
    public string ReasonsText => A.Reasons.Count == 0 ? (A.SignatureResult?.IsSigned == true ? A.Signature : T("No signs")) : string.Join(" · ", A.Reasons);
    public string Folder => Scanner.Compact(Path.GetDirectoryName(A.Path) ?? "");
    public string SizeText => Processes.Bytes(A.Size);
    public string DateText => A.Modified.ToString("d");
    public Brush LevelColor => R(A.Level switch { FindingLevel.Critical => "SystemFillColorCriticalBrush", FindingLevel.Warning => "SystemFillColorCautionBrush", _ => "TextFillColorSecondaryBrush" });
}

/// <summary>File analyzer tool.</summary>
public sealed partial class FilesView : UserControl, IToolView
{
    private enum Remedy { Disinfect, Quarantine, Delete }

    public ObservableCollection<FileItem> Files { get; } = new();
    private readonly Dictionary<string, (string Path, CheckBox Box)> _folders = new();
    private List<AnalyzedFile> _all = new();
    private bool _busy;

    /// <summary>Folders checked by default (and analyzed from Home).</summary>
    private static string[] DefaultChecked => new[] { T("Downloads"), T("Desktop"), T("User Temp"), T("Startup (user)"), T("Startup (all)") };

    public FilesView()
    {
        InitializeComponent();
        ToolTipService.SetToolTip(BtnVirusTotal, T("View on VirusTotal") + "\n" + T("Opens virustotal.com with the SHA-256 hash in your browser. Only the hash is sent, never the file."));
        var check = DefaultChecked;
        foreach (var (name, path) in FileAnalyzer.DefaultFolders())
            AddFolder(name, path, check: check.Contains(name));
        UpdateQuarantineButton();
    }

    public void Activate() { }
    public void Deactivate() { }

    public static Summary ComputeSummary()
    {
        var r = FileAnalyzer.ReadSummary();
        if (r is null) return new(T("Not analyzed yet"), SummaryLevel.Neutral);
        return new(T("{0} files · {1} critical · {2} suspicious ({3})", r.Total, r.Critical, r.Suspicious, r.Date.ToString("g")),
                   r.Critical > 0 ? SummaryLevel.Critical : r.Suspicious > 0 ? SummaryLevel.Warning : SummaryLevel.Good);
    }

    public static Summary AnalyzeFromHome()
    {
        var c = FileAnalyzer.DefaultFolders();
        FileAnalyzer.Analyze(DefaultChecked.Where(c.ContainsKey).Select(k => c[k]));
        return ComputeSummary();
    }

    private void AddFolder(string name, string path, bool check)
    {
        if (_folders.ContainsKey(name)) return;
        var cb = new CheckBox { Content = name, IsChecked = check, MinWidth = 0, Margin = new Thickness(0, 0, 8, 0) };
        ToolTipService.SetToolTip(cb, Scanner.Compact(path));
        _folders[name] = (path, cb);
        FoldersPanel.Children.Add(cb);
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        // Classic dialog: the WinUI picker fails (and closed the app) when it runs as administrator.
        string? path;
        try { path = NativeDialogs.PickFolder(this); }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not open the folder dialog"), ex.Message); return; }
        if (path is not null) AddFolder(System.IO.Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path, path, check: true);
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var paths = _folders.Values.Where(c => c.Box.IsChecked == true).Select(c => c.Path).ToList();
        if (paths.Count == 0) { Info(InfoBarSeverity.Warning, T("Choose at least one folder"), ""); return; }
        _busy = true; BtnAnalyze.IsEnabled = false; Bar.Visibility = Visibility.Visible; Bar.Value = 0;
        try
        {
            var prog = new Progress<(int, string)>(x => { Bar.Value = x.Item1; TxtSubtitle.Text = x.Item2; });
            _all = await Task.Run(() => FileAnalyzer.Analyze(paths, prog));
            NumTotal.Text = _all.Count.ToString();
            NumCritical.Text = _all.Count(a => a.Level == FindingLevel.Critical).ToString();
            NumWarning.Text = _all.Count(a => a.Level == FindingLevel.Warning).ToString();
            NumDownloaded.Text = _all.Count(a => a.Zone == 3).ToString();
            TxtSubtitle.Text = T("{0} files in {1} folders", _all.Count, paths.Count);
            Filter();
            var crit = _all.Count(a => a.Level == FindingLevel.Critical);
            Info(crit > 0 ? InfoBarSeverity.Error : InfoBarSeverity.Success,
                 crit > 0 ? Plural(crit, "{0} critical file", "{0} critical files") : T("No critical files"),
                 crit > 0 ? T("Do not open them. Select each one, press «Scan with Defender» and, if it confirms the threat, choose Disinfect, Quarantine or Delete.")
                          : T("Review the warnings: they are not necessarily malware, but it is worth knowing where they come from."));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while analyzing"), ex.Message); }
        finally { _busy = false; BtnAnalyze.IsEnabled = true; Bar.Visibility = Visibility.Collapsed; }
    }

    private void Filter()
    {
        var n = LevelFilter.SelectedIndex;
        Files.Clear();
        foreach (var a in _all.Where(a => n switch { 1 => a.Level >= FindingLevel.Warning, 2 => a.Level == FindingLevel.Critical, _ => true }))
            Files.Add(new FileItem(a));
    }

    private void LevelFilter_SelectionChanged(object s, SelectionChangedEventArgs e) { if (FileList is not null) Filter(); }

    // ------------------------------------------------------------ detail
    private AnalyzedFile? Sel => (FileList.SelectedItem as FileItem)?.A;

    private static bool IsThreatConfirmed(AnalyzedFile a) => a.Defender.StartsWith(T("Defender: THREAT DETECTED"), StringComparison.Ordinal);

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs? e)
    {
        if (Sel is not { } a) { DetPanel.Visibility = Visibility.Collapsed; DetEmpty.Visibility = Visibility.Visible; return; }
        DetPanel.Visibility = Visibility.Visible; DetEmpty.Visibility = Visibility.Collapsed;
        DetName.Text = Path.GetFileName(a.Path);
        DetReasons.Severity = a.Level switch { FindingLevel.Critical => InfoBarSeverity.Error, FindingLevel.Warning => InfoBarSeverity.Warning, _ => InfoBarSeverity.Success };
        DetReasons.Title = a.Level switch { FindingLevel.Critical => T("Critical file"), FindingLevel.Warning => T("Suspicious file"), _ => T("No signs") };
        DetReasons.Message = a.Reasons.Count == 0 ? T("No typical malware tricks were found.") : string.Join("\n", a.Reasons);
        var sha = T("SHA-256");
        var data = new List<(string, string)>
        {
            (T("Path"), Scanner.Compact(a.Path)),
            (T("Size"), Processes.Bytes(a.Size)),
            (T("Modified"), a.Modified.ToString("g")),
            (T("Signature"), a.Signature),
            (T("Downloaded from"), a.Source ?? (a.Zone == 3 ? T("Internet (URL not recorded)") : T("— (no download mark)"))),
            (sha, a.Sha256.Length == 0 ? "—" : a.Sha256),
        };
        if (a.Target is not null) data.Insert(4, (T("Runs"), a.Target));
        DetData.Children.Clear(); DetData.RowDefinitions.Clear();
        for (var i = 0; i < data.Count; i++)
        {
            DetData.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = data[i].Item1, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush") };
            var v = new TextBlock { Text = data[i].Item2, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                                    FontFamily = data[i].Item1 == sha ? new FontFamily("Cascadia Mono, Consolas") : FontFamily };
            Grid.SetRow(k, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            DetData.Children.Add(k); DetData.Children.Add(v);
        }
        DetDefender.Text = a.Defender;
        _ = UpdateThreat(a);
    }

    private async void Defender_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is not { } a) return;
        BtnDefender.IsEnabled = false;
        DetDefender.Text = T("Scanning with Defender…");
        try { a.Defender = await Task.Run(() => FileAnalyzer.ScanWithDefender(a.Path)); }
        catch (Exception ex) { a.Defender = T("Error: {0}", ex.Message); }
        DetDefender.Text = a.Defender;
        DetDefender.Foreground = R(IsThreatConfirmed(a) ? "SystemFillColorCriticalBrush"
                                 : a.Defender.StartsWith(T("Defender: clean"), StringComparison.Ordinal) ? "SystemFillColorSuccessBrush" : "TextFillColorPrimaryBrush");
        BtnDefender.IsEnabled = true;
        if (Sel == a) _ = UpdateThreat(a);
    }

    // ------------------------------------------------------------ threat: disinfect / quarantine / delete
    private static bool IsThreat(AnalyzedFile a) => IsThreatConfirmed(a) || a.Level >= FindingLevel.Warning;

    private async Task UpdateThreat(AnalyzedFile a)
    {
        ThreatPanel.Visibility = IsThreat(a) ? Visibility.Visible : Visibility.Collapsed;
        if (!IsThreat(a)) return;
        TxtThreatTitle.Text = IsThreatConfirmed(a) ? T("Confirmed by Defender: {0}", a.Defender)
            : a.Level == FindingLevel.Critical ? T("Critical by heuristics (not confirmed). It is worth running «Scan with Defender» before deciding.")
            : T("Suspicious (not confirmed). Scan it with Defender before deciding.");
        BtnDisinfect.IsEnabled = Remediation.DefenderPath() is not null;
        TxtRunning.Text = T("Checking whether it is running…");
        var procs = await Task.Run(() => Remediation.ProcessesRunningIt(a.Path));
        if (Sel != a) return;
        TxtRunning.Text = procs.Count == 0 ? T("It is not running now.")
            : "⚠ " + T("IT IS RUNNING: {0}. It will be stopped before acting.", string.Join(", ", procs.Select(p => $"{p.Name} (PID {p.Pid}, {p.Relation})")));
        TxtRunning.Foreground = R(procs.Count > 0 ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
    }

    private void Disinfect_Click(object sender, RoutedEventArgs e) => _ = Remediate(Remedy.Disinfect);
    private void PutInQuarantine_Click(object sender, RoutedEventArgs e) => _ = Remediate(Remedy.Quarantine);
    private void Delete_Click(object sender, RoutedEventArgs e) => _ = Remediate(Remedy.Delete);

    private async Task Remediate(Remedy action)
    {
        if (Sel is not { } a || _busy) return;
        if (!File.Exists(a.Path)) { Info(InfoBarSeverity.Warning, T("The file no longer exists"), a.Path); return; }
        var procs = await Task.Run(() => Remediation.ProcessesRunningIt(a.Path));
        var name = Path.GetFileName(a.Path);

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = action switch
            {
                Remedy.Disinfect => T("Microsoft Defender will scan the file and apply its remedy: if it can, it cleans it and leaves it in place; if the whole file is malware, it moves it to the Defender quarantine (recoverable in Windows Security › Protection history)."),
                Remedy.Quarantine => T("The file is moved to the app «quarantine» folder, neutralized (its content is encrypted: it cannot be run or opened by mistake). It can be restored from the «Quarantine» button or from «Saved sessions»."),
                _ => T("The file is deleted PERMANENTLY: it does not go to the Recycle Bin and cannot be recovered. If you are not sure, use Quarantine.")
            }
        });
        if (procs.Count > 0)
            body.Children.Add(new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Error, Title = T("It is running"),
                Message = string.Join("\n", procs.Select(p => $"{p.Name} (PID {p.Pid}) {p.Relation}"))
            });
        var stop = new CheckBox
        {
            IsChecked = true,
            Content = procs.Count > 0 ? Plural(procs.Count, "Stop its execution ({0} process) and remove it from automatic startup", "Stop its execution ({0} processes) and remove it from automatic startup")
                                      : T("Remove it from automatic startup if it is set to start by itself (and stop it if it starts in the meantime)")
        };
        body.Children.Add(stop);
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Content = body, CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close,
            Title = action switch { Remedy.Disinfect => T("Disinfect «{0}»?", name), Remedy.Quarantine => T("Put «{0}» in quarantine?", name), _ => T("Delete «{0}» permanently?", name) },
            PrimaryButtonText = action switch { Remedy.Disinfect => T("Disinfect"), Remedy.Quarantine => T("Put in quarantine"), _ => T("Delete permanently") },
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _busy = true; ThreatPanel.IsHitTestVisible = false; BtnAnalyze.IsEnabled = false; Bar.Visibility = Visibility.Visible; Bar.IsIndeterminate = true;
        var withStartup = stop.IsChecked == true;
        var reason = IsThreatConfirmed(a) ? a.Defender : string.Join("; ", a.Reasons);
        try
        {
            TxtSubtitle.Text = withStartup ? T("Stopping its execution and checking automatic startup…") : T("Acting…");
            var res = await Task.Run(() =>
            {
                var r = new RemedyResult();
                if (withStartup)
                {
                    Remediation.StopExecution(a.Path, r);
                    Remediation.RemoveStartups(Remediation.StartupsUsingIt(a.Path), r);
                    Remediation.StopExecution(a.Path, r);   // in case a startup entry relaunched it meanwhile
                }
                try
                {
                    switch (action)
                    {
                        case Remedy.Disinfect: Remediation.Disinfect(a.Path, r); break;
                        case Remedy.Quarantine: Remediation.Quarantine(a.Path, reason, r); break;
                        default: Remediation.Delete(a.Path, reason, r); break;
                    }
                }
                catch (Exception ex) { r.Errors.Add(ex.Message); }
                if (r.Records.Count > 0) Context.Backups.Save(r.Records);
                return r;
            });

            if (!File.Exists(a.Path))
            {
                _all.Remove(a);
                if (Files.FirstOrDefault(x => x.A == a) is { } item) Files.Remove(item);
            }
            else if (action == Remedy.Disinfect)
            {
                a.Defender = res.Ok ? T("Defender: clean (disinfected)") : a.Defender;
                FileList_SelectionChanged(FileList, null);
            }
            var steps = res.Steps.Count == 0 ? "" : "• " + string.Join("\n• ", res.Steps);
            Info(res.Ok ? InfoBarSeverity.Success : res.Steps.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                 res.Ok ? action switch { Remedy.Disinfect => T("Disinfection completed"), Remedy.Quarantine => T("In quarantine"), _ => T("Deleted") } : T("Completed with problems"),
                 steps + (res.Errors.Count == 0 ? "" : (steps.Length > 0 ? "\n" : "") + "✖ " + string.Join("\n✖ ", res.Errors))
                 + (res.Records.Count > 0 ? "\n" + T("It is recorded in «Saved sessions».") : ""));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not be completed"), ex.Message); }
        finally
        {
            _busy = false; ThreatPanel.IsHitTestVisible = true; BtnAnalyze.IsEnabled = true;
            Bar.IsIndeterminate = false; Bar.Visibility = Visibility.Collapsed;
            TxtSubtitle.Text = T("{0} files analyzed", _all.Count);
            UpdateQuarantineButton();
        }
    }

    // ------------------------------------------------------------ quarantine management
    private void UpdateQuarantineButton()
    {
        var n = Remediation.ListQuarantine().Count;
        TxtQuarantine.Text = n == 0 ? T("Quarantine") : T("Quarantine ({0})", n);
    }

    private async void Quarantine_Click(object sender, RoutedEventArgs e)
    {
        var list = new StackPanel { Spacing = 6, MinWidth = 520 };
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Quarantine"), CloseButtonText = T("Close"),
            Content = new ScrollViewer { Content = list, MaxHeight = 460 }
        };
        void Paint()
        {
            list.Children.Clear();
            var items = Remediation.ListQuarantine();
            if (items.Count == 0) { list.Children.Add(new TextBlock { Text = T("There are no files in quarantine."), Foreground = R("TextFillColorSecondaryBrush") }); return; }
            list.Children.Add(new TextBlock
            {
                Text = T("The files are neutralized (encrypted): they cannot be run or opened. Restoring puts them back as they were, with their download mark."),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush")
            });
            foreach (var q in items)
            {
                var restore = new Button { Content = T("Restore") };
                var delete = new Button { Content = T("Delete") };
                bool restoreArmed = false, deleteArmed = false;
                var warning = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("SystemFillColorCriticalBrush") };
                restore.Click += async (_, _) =>
                {
                    if (!restoreArmed) { restoreArmed = true; restore.Content = T("Sure? Restore"); warning.Text = T("It will be an executable file again in its original location."); return; }
                    try
                    {
                        await Task.Run(() =>
                        {
                            var s = Sessions.List().FirstOrDefault(x => x.Changes.Any(c => c.Id == q.Id && !c.Restored));
                            if (s is not null)
                            {
                                var (_, err) = Sessions.Restore(s, new[] { q.Id });
                                if (err.Count > 0) throw new InvalidOperationException(err.Values.First());
                            }
                            else new Engine().Revert(Remediation.QuarantineRecord(q.Id) ?? throw new FileNotFoundException(T("The quarantine record is missing")));
                        });
                        Paint(); UpdateQuarantineButton();
                    }
                    catch (Exception ex) { warning.Text = ex.Message; }
                };
                delete.Click += (_, _) =>
                {
                    if (!deleteArmed) { deleteArmed = true; delete.Content = T("Sure? Delete"); warning.Text = T("It will be deleted permanently; it cannot be restored."); return; }
                    try { Remediation.EmptyItem(q.Id); Paint(); UpdateQuarantineButton(); }
                    catch (Exception ex) { warning.Text = ex.Message; }
                };
                var info = new StackPanel { Spacing = 2 };
                info.Children.Add(new TextBlock { Text = Path.GetFileName(q.Original), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                info.Children.Add(new TextBlock
                {
                    Text = $"{q.Original}\n{q.Date:g} · {Processes.Bytes(q.Size)}" + (q.Reason.Length > 0 ? $" · {q.Reason}" : ""),
                    FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = R("TextFillColorSecondaryBrush")
                });
                info.Children.Add(warning);
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                buttons.Children.Add(restore); buttons.Children.Add(delete);
                var g = new Grid { ColumnSpacing = 10, Padding = new Thickness(10) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(buttons, 1);
                g.Children.Add(info); g.Children.Add(buttons);
                list.Children.Add(new Border
                {
                    Child = g, CornerRadius = new CornerRadius(2), BorderThickness = new Thickness(1),
                    BorderBrush = R("HudStrokeBrush"), Background = R("CardBackgroundFillColorDefaultBrush")
                });
            }
        }
        Paint();
        await dlg.ShowAsync();
    }

    private void VirusTotal_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is { Sha256.Length: 64 } a)
            Process.Start(new ProcessStartInfo($"https://www.virustotal.com/gui/file/{a.Sha256.ToLowerInvariant()}") { UseShellExecute = true });
    }

    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is { } a && File.Exists(a.Path)) Process.Start("explorer.exe", $"/select,\"{a.Path}\"");
    }

    private void CopyHash_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is not { } a) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(a.Sha256);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
