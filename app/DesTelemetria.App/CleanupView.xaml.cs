using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>PC cleaner tool: analyzes and deletes temporary files, caches and system leftovers, with confirmation.</summary>
public sealed partial class CleanupView : UserControl, IToolView
{
    private readonly List<CleanupCategory> _cats = PcCleanup.Categories();
    private readonly Dictionary<string, (CheckBox Box, TextBlock Size)> _rows = new();
    private bool _analyzed, _busy;

    public CleanupView()
    {
        InitializeComponent();
        InfoAdmin.IsOpen = !App.IsAdmin;
        BuildRows();
        UpdateDisk();
    }

    public void Activate() { if (!_analyzed) { _analyzed = true; _ = Analyze(); } }
    public void Deactivate() { }

    public static Summary ComputeSummary()
    {
        var cats = PcCleanup.Categories().Where(c => c.Default && (!c.Admin || App.IsAdmin)).ToList();
        foreach (var c in cats) PcCleanup.Analyze(c);
        var (free, total) = PcCleanup.Disk();
        var rec = cats.Sum(c => c.Bytes);
        var pct = total == 0 ? 0 : 100.0 * free / total;
        return new(T("{0} recoverable · C: {1} free ({2}%)", Processes.Bytes(rec), Processes.Bytes(free), pct.ToString("0")),
                   pct < 10 ? SummaryLevel.Critical : rec > 1L << 30 ? SummaryLevel.Warning : SummaryLevel.Good);
    }

    // ------------------------------------------------------------ interface
    private void BuildRows()
    {
        foreach (var c in _cats)
        {
            var enabled = !c.Admin || App.IsAdmin;
            var box = new CheckBox { IsChecked = c.Default && enabled, IsEnabled = enabled, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            box.Checked += (_, _) => UpdateTotal();
            box.Unchecked += (_, _) => UpdateTotal();
            var size = new TextBlock { Text = enabled ? "…" : T("requires admin"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 110, TextAlignment = TextAlignment.Right };

            var info = new StackPanel { Spacing = 2 };
            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            title.Children.Add(new TextBlock { Text = c.Name, FontWeight = FontWeights.SemiBold });
            if (c.Admin) title.Children.Add(SmallBadge("Admin", enabled ? "ControlFillColorDefaultBrush" : "SystemFillColorCautionBackgroundBrush", enabled ? "TextFillColorSecondaryBrush" : "SystemFillColorCautionBrush"));
            if (c.Id == PcCleanup.RecycleBin) title.Children.Add(SmallBadge(T("Irreversible"), "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush"));
            info.Children.Add(title);
            info.Children.Add(new TextBlock { Text = c.Description, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush") });
            if (c.Note is not null) info.Children.Add(new TextBlock { Text = c.Note, FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorTertiaryBrush") });

            var g = new Grid { ColumnSpacing = 14, Padding = new Thickness(14, 10, 14, 10) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var ico = new FontIcon { Glyph = c.Glyph, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(ico, 1); Grid.SetColumn(info, 2); Grid.SetColumn(size, 3);
            g.Children.Add(box); g.Children.Add(ico); g.Children.Add(info); g.Children.Add(size);
            if (!enabled) ToolTipService.SetToolTip(g, T("Requires running the app as administrator"));

            CategoriesPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Opacity = enabled ? 1 : 0.6,
                Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("HudStrokeBrush"), Child = g
            });
            _rows[c.Id] = (box, size);
        }
    }

    private static Border SmallBadge(string t, string background, string color) => new()
    {
        Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), Background = R(background), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = t, FontSize = 11, Foreground = R(color) }
    };

    private void UpdateDisk()
    {
        var (free, total) = PcCleanup.Disk();
        if (total == 0) return;
        DiskBar.Value = 100.0 * (total - free) / total;
        TxtDisk.Text = T("{0} free of {1}", Processes.Bytes(free), Processes.Bytes(total));
    }

    private IEnumerable<CleanupCategory> Selected => _cats.Where(c => _rows[c.Id].Box.IsChecked == true && _rows[c.Id].Box.IsEnabled);

    private void UpdateTotal()
    {
        var sel = Selected.ToList();
        var bytes = sel.Sum(c => c.Bytes);
        TxtTotal.Text = _analyzed ? T("Selected: {0} in {1} files", Processes.Bytes(bytes), sel.Sum(c => c.Files).ToString("N0")) : T("Analyzing…");
        TxtBtnClean.Text = bytes > 0 ? T("Clean {0}", Processes.Bytes(bytes)) : T("Clean");
        BtnClean.IsEnabled = !_busy && sel.Count > 0 && bytes > 0;
    }

    // ------------------------------------------------------------ analysis and cleanup
    private async Task Analyze()
    {
        if (_busy) return;
        _busy = true; Bar.Visibility = Visibility.Visible; BtnAnalyze.IsEnabled = false; BtnClean.IsEnabled = false;
        foreach (var c in _cats.Where(c => !c.Admin || App.IsAdmin)) _rows[c.Id].Size.Text = "…";
        try
        {
            foreach (var c in _cats.Where(c => !c.Admin || App.IsAdmin))
            {
                TxtProgress.Text = T("Analyzing: {0}…", c.Name);
                await Task.Run(() => PcCleanup.Analyze(c));
                _rows[c.Id].Size.Text = c.Bytes == 0 ? T("empty") : Processes.Bytes(c.Bytes);
                _rows[c.Id].Size.Foreground = R(c.Bytes > 500L << 20 ? "SystemFillColorCautionBrush" : "TextFillColorPrimaryBrush");
            }
            foreach (var c in _cats.Where(c => c.Admin && !App.IsAdmin)) _rows[c.Id].Size.Text = T("requires admin");
            TxtProgress.Text = T("Analysis completed · {0} in total", Processes.Bytes(_cats.Sum(c => c.Bytes)));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while analyzing"), ex.Message); }
        finally
        {
            _busy = false; Bar.Visibility = Visibility.Collapsed; BtnAnalyze.IsEnabled = true;
            UpdateTotal();
        }
    }

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected.Where(c => c.Bytes > 0).ToList();
        if (sel.Count == 0) return;
        var body = new StackPanel { Spacing = 6 };
        foreach (var c in sel) body.Children.Add(new TextBlock { Text = $"• {c.Name}: {Processes.Bytes(c.Bytes)}", TextWrapping = TextWrapping.Wrap });
        if (sel.Any(c => c.Id == PcCleanup.RecycleBin))
            body.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = T("The Recycle Bin will be emptied"), Message = T("What it contains will be deleted permanently.") });
        body.Children.Add(new TextBlock
        {
            Text = T("The files are deleted permanently (they do not go to the Recycle Bin). They are temporary files and caches that programs create again if they need them. Files in use are skipped."),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush")
        });
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Free {0}?", Processes.Bytes(sel.Sum(c => c.Bytes))), Content = body,
            PrimaryButtonText = T("Clean"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _busy = true; BtnClean.IsEnabled = false; BtnAnalyze.IsEnabled = false; Bar.Visibility = Visibility.Visible;
        var (freeBefore, _) = PcCleanup.Disk();
        long freed = 0; int deleted = 0, skipped = 0;
        try
        {
            var prog = new Progress<string>(s => TxtProgress.Text = s);
            foreach (var c in sel)
            {
                TxtProgress.Text = T("Cleaning: {0}…", c.Name);
                var r = await Task.Run(() => PcCleanup.Clean(c, prog));
                freed += r.Freed; deleted += r.Deleted; skipped += r.Skipped;
                _rows[c.Id].Size.Text = c.Bytes == 0 ? T("empty") : Processes.Bytes(c.Bytes);
            }
            UpdateDisk();
            var (freeAfter, _) = PcCleanup.Disk();
            Info(InfoBarSeverity.Success, T("Freed {0}", Processes.Bytes(Math.Max(freed, freeAfter - freeBefore))),
                 T("{0} files deleted.", deleted.ToString("N0"))
                 + (skipped > 0 ? " " + T("{0} were in use or protected and were skipped (close the open programs and clean again to free them).", skipped.ToString("N0")) : ""));
            TxtProgress.Text = T("Cleanup completed");
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while cleaning"), ex.Message); }
        finally
        {
            _busy = false; BtnAnalyze.IsEnabled = true; Bar.Visibility = Visibility.Collapsed;
            UpdateTotal();
        }
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e) => await Analyze();

    private void Recommended_Click(object sender, RoutedEventArgs e)
    {
        foreach (var c in _cats) if (_rows[c.Id].Box.IsEnabled) _rows[c.Id].Box.IsChecked = c.Default;
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
