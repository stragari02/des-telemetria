using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>
/// Saved sessions tool: unified saving and restoring for ALL tools.
/// Lists each backup as a session, shows its changes and restores them (whole or change by change).
/// </summary>
public sealed partial class SessionsView : UserControl, IToolView
{
    private List<SavedSession> _sessions = new();
    private SavedSession? _current;
    private readonly Dictionary<string, CheckBox> _marks = new();
    private bool _busy;

    public SessionsView()
    {
        InitializeComponent();
        BtnPoint.IsEnabled = App.IsAdmin;
        ToolTipService.SetToolTip(BtnPoint, App.IsAdmin
            ? T("Creates a Windows system restore point (Windows only allows one every 24 h).")
            : T("Requires running the app as administrator."));
        InfoConflict.IsOpen = false;
    }

    public void Activate() => _ = Load();
    public void Deactivate() { }
    public void Reload() => _ = Load();

    public static Summary ComputeSummary()
    {
        var s = Sessions.List();
        if (s.Count == 0) return new(T("No changes saved yet"), SummaryLevel.Neutral);
        var pending = s.Sum(x => x.Pending);
        return new(T("{0} sessions · {1} restorable changes", s.Count, pending), SummaryLevel.Neutral);
    }

    // ------------------------------------------------------------ list
    private async Task Load(string? select = null)
    {
        var previous = select ?? _current?.Name;
        _sessions = await Task.Run(Sessions.List);
        SessionList.Items.Clear();
        foreach (var s in _sessions) SessionList.Items.Add(new ListViewItem { Content = SessionRow(s), Tag = s, Padding = new Thickness(12, 8, 12, 8) });
        var i = _sessions.FindIndex(s => s.Name == previous);
        SessionList.SelectedIndex = _sessions.Count == 0 ? -1 : Math.Max(0, i);
        if (_sessions.Count == 0) ShowEmpty();
    }

    private static FrameworkElement SessionRow(SavedSession s)
    {
        var p = new StackPanel { Spacing = 2 };
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = s.Date.ToString("G"), FontWeight = FontWeights.SemiBold });
        var state = s.Pending == 0 ? (T("Restored"), "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush")
                  : s.RestoredAt is not null ? (T("Partial"), "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush")
                  : (T("Applied"), "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush");
        var badge = SmallBadge(state.Item1, state.Item2, state.Item3);
        badge.HorizontalAlignment = HorizontalAlignment.Right;
        head.Children.Add(badge);
        p.Children.Add(head);
        p.Children.Add(new TextBlock { Text = s.Tools, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
        p.Children.Add(new TextBlock { Text = T("{0} changes · {1} pending restore", s.Changes.Count, s.Pending), FontSize = 11, Foreground = R("TextFillColorTertiaryBrush") });
        return p;
    }

    private void Session_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if ((SessionList.SelectedItem as ListViewItem)?.Tag is SavedSession s) Show(s);
    }

    // ------------------------------------------------------------ detail
    private void ShowEmpty()
    {
        _current = null; ChangesPanel.Children.Clear(); _marks.Clear();
        TxtSessionTitle.Text = T("There are no saved sessions");
        TxtSessionDetail.Text = T("They are created when applying changes from any tool (Telemetry, Persistence, Hardening, Network, Disk space…).");
        InfoConflict.IsOpen = false;
        UpdateButtons();
    }

    private void Show(SavedSession s)
    {
        _current = s;
        TxtSessionTitle.Text = T("Session of {0}", s.Date.ToString("f"));
        TxtSessionDetail.Text = T("{0} changes of {1} · file {2}", s.Changes.Count, s.Tools, Path.GetFileName(s.File))
                                + (s.RestoredAt is { } r ? " · " + T("restored on {0}", r.ToString("g")) : "");
        var conflicts = Sessions.Conflicts(s, _sessions);
        InfoConflict.IsOpen = conflicts.Count > 0;
        InfoConflict.Message = conflicts.Count > 0
            ? T("{0} of these changes were modified again in a later session. Restore the most recent sessions first to go back exactly to the previous state.", conflicts.Count)
            : "";

        ChangesPanel.Children.Clear(); _marks.Clear();
        foreach (var c in s.Changes)
        {
            var box = new CheckBox { IsChecked = !c.Restored && c.Reversible, IsEnabled = !c.Restored && c.Reversible, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            box.Checked += (_, _) => UpdateButtons(); box.Unchecked += (_, _) => UpdateButtons();
            _marks[c.Id] = box;
            var info = new StackPanel { Spacing = 2 };
            var t = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            t.Children.Add(new TextBlock { Text = c.Description, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 640 });
            t.Children.Add(c.Restored ? SmallBadge(T("Restored"), "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush")
                                      : SmallBadge(T("Applied"), "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush"));
            if (conflicts.Contains(c.Id)) t.Children.Add(SmallBadge(T("Changed later"), "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush"));
            info.Children.Add(t);
            info.Children.Add(new TextBlock { Text = $"{c.Tool} · {c.Type} · {c.Id}", FontSize = 11, Foreground = R("TextFillColorTertiaryBrush") });
            var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 8, 14, 8) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(info, 1);
            g.Children.Add(box); g.Children.Add(info);
            ChangesPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Opacity = c.Restored ? 0.65 : 1,
                Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("HudStrokeBrush"), Child = g
            });
        }
        UpdateButtons();
    }

    private IEnumerable<SavedChange> Marked => _current?.Changes.Where(c => _marks.TryGetValue(c.Id, out var m) && m.IsChecked == true && m.IsEnabled) ?? Enumerable.Empty<SavedChange>();

    private void UpdateButtons()
    {
        var marked = Marked.Count();
        var pending = _current?.Pending ?? 0;
        TxtSelection.Text = _current is null ? "" : pending == 0 ? T("Everything restored") : T("{0} of {1} pending changes marked", marked, pending);
        BtnRestoreSelected.IsEnabled = !_busy && marked > 0 && marked < pending;
        BtnRestoreAll.IsEnabled = !_busy && pending > 0;
    }

    // ------------------------------------------------------------ restore
    private async void RestoreAll_Click(object sender, RoutedEventArgs e) => await Restore(null);
    private async void RestoreSelected_Click(object sender, RoutedEventArgs e) => await Restore(Marked.Select(c => c.Id).ToList());

    private async Task Restore(List<string>? ids)
    {
        if (_current is not { } s) return;
        var list = ids is null ? s.Changes.Where(c => c.Reversible && !c.Restored).ToList() : s.Changes.Where(c => ids.Contains(c.Id)).ToList();
        if (list.Count == 0) return;
        var needsAdmin = list.Any(c => c.Type is "Service" or "Task" or "Firewall" or "FirewallProgram" or "EventLog"
                                       || (c.Record["Path"]?.GetValue<string>()?.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) ?? false));
        var body = new StackPanel { Spacing = 6 };
        foreach (var c in list.Take(12)) body.Children.Add(new TextBlock { Text = "• " + c.Description, TextWrapping = TextWrapping.Wrap });
        if (list.Count > 12) body.Children.Add(new TextBlock { Text = "… " + T("and {0} more", list.Count - 12) });
        body.Children.Add(new TextBlock
        {
            Text = T("Each change goes back to its previous state, from the last to the first. What was sent to the Recycle Bin goes back to its place. Something that already exists is never overwritten."),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush")
        });
        if (needsAdmin && !App.IsAdmin)
            body.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = T("Some changes require administrator"), Message = T("Those of services, tasks, firewall or HKLM will fail without elevating. Use «Relaunch as administrator».") });
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = Plural(list.Count, "Restore {0} change?", "Restore {0} changes?"), Content = body,
            PrimaryButtonText = T("Restore"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _busy = true; UpdateButtons();
        try
        {
            var (ok, errors) = await Task.Run(() => Sessions.Restore(s, ids));
            if (errors.Count == 0) Info(InfoBarSeverity.Success, Plural(ok.Count, "{0} change restored", "{0} changes restored"), T("Some system changes may require a restart to complete."));
            else Info(InfoBarSeverity.Warning, T("{0} restored, {1} with errors", ok.Count, errors.Count),
                      string.Join("\n", errors.Take(5).Select(x => $"{x.Key}: {x.Value}")) + (errors.Count > 5 ? "\n… " + T("and {0} more", errors.Count - 5) : ""));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while restoring"), ex.Message); }
        finally { _busy = false; await Load(s.Name); }
    }

    // ------------------------------------------------------------ others
    private async void Point_Click(object sender, RoutedEventArgs e)
    {
        BtnPoint.IsEnabled = false;
        try
        {
            Info(InfoBarSeverity.Informational, T("Creating restore point…"), T("It can take a minute."));
            await Task.Run(Engine.CreateRestorePoint);
            Info(InfoBarSeverity.Success, T("Restore point requested"), T("If one was already created in the last 24 h, Windows reuses the most recent one."));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not be created"), ex.Message); }
        finally { BtnPoint.IsEnabled = App.IsAdmin; }
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Sessions.Folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Sessions.Folder}\"") { UseShellExecute = true });
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await Load();

    private void Info(InfoBarSeverity s, string t, string m) { InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true; }

    private static Border SmallBadge(string t, string background, string color) => new()
    {
        Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), Background = R(background), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = t, FontSize = 11, Foreground = R(color) }
    };
}
