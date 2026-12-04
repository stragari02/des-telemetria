using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static DesTelemetria.Ui;

namespace DesTelemetria;

public sealed class PersistenceItem : INotifyPropertyChanged
{
    public PersistenceItem(PersistenceEntry e) { E = e; }
    public PersistenceEntry E { get; }
    public string KindText => T(E.Kind);
    public string Name => E.Name;
    public string Command => E.Command;
    public string MarksText => string.Join(" · ", E.Marks.Select(m => T(m)));
    public Visibility MarksVis => E.Marks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Glyph => E.Kind switch
    {
        "Service" => "\uE912", "Task" => "\uE823", "Startup folder" => "\uE8B7", "WMI" => "\uE9F5",
        "Extension" => "\uEA86", "User COM" => "\uE943", "LSA" => "\uE72E", _ when E.Kind.StartsWith("Run") => "\uE7E8", _ => "\uE7BA"
    };
    public Brush LevelColor => R(E.Level switch { FindingLevel.Critical => "SystemFillColorCriticalBrush", FindingLevel.Warning => "SystemFillColorCautionBrush", _ => "ControlStrongStrokeColorDefaultBrush" });
    public Brush LevelBackground => R(E.Level switch { FindingLevel.Critical => "SystemFillColorCriticalBackgroundBrush", FindingLevel.Warning => "SystemFillColorCautionBackgroundBrush", _ => "ControlFillColorDefaultBrush" });

    private string _state = "";
    public string StateText { get => _state; set { _state = value; PropertyChanged?.Invoke(this, new(nameof(StateText))); } }
    public bool Disabled { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Persistence tool: everything that starts by itself, with risk marks and the option to disable it with a backup.</summary>
public sealed partial class PersistenceView : UserControl, IToolView
{
    public ObservableCollection<PersistenceItem> Rows { get; } = new();
    private List<PersistenceItem> _all = new();
    private List<string> _kinds = new();   // canonical kinds, in KindFilter order (index 0 = all)
    private bool _analyzed, _busy;

    public PersistenceView()
    {
        InitializeComponent();
        InfoAdmin.IsOpen = !App.IsAdmin;
        KindFilter.Items.Add(T("All types"));
        KindFilter.SelectedIndex = 0;
    }

    public void Activate() { if (!_analyzed) { _analyzed = true; _ = Analyze(); } }
    public void Deactivate() { }

    public static Summary ComputeSummary()
    {
        var r = Persistence.ReadSummary();
        if (r is null) return new(T("Not analyzed yet"), SummaryLevel.Neutral);
        return new(T("{0} entries · {1} critical · {2} warnings · {3} unsigned ({4})", r.Total, r.Critical, r.Warnings, r.Unsigned, r.Date.ToString("g")),
                   r.Critical > 0 ? SummaryLevel.Critical : r.Warnings > 0 ? SummaryLevel.Warning : SummaryLevel.Good);
    }

    public static Summary AnalyzeFromHome()
    {
        var l = Persistence.Analyze();
        Persistence.SaveSummary(Persistence.Summarize(l));
        return ComputeSummary();
    }

    // ------------------------------------------------------------ analysis
    private async Task Analyze()
    {
        if (_busy) return;
        _busy = true; BtnAnalyze.IsEnabled = false; Bar.Visibility = Visibility.Visible;
        try
        {
            var prog = new Progress<string>(s => TxtSubtitle.Text = s);
            var (list, disabled) = await Task.Run(() =>
            {
                var l = Persistence.Analyze(prog);
                var m = new Engine();
                m.PrepareSnapshot();
                var st = l.Select(e => e.Action is null ? (bool?)null : m.Evaluate(e.Action).Status == Status.OK).ToList();
                return (l, st);
            });
            Persistence.SaveSummary(Persistence.Summarize(list));
            _all = list.Select((e, i) => new PersistenceItem(e)
            {
                StateText = disabled[i] switch { true => T("Disabled"), false => T("Active"), null => T("Review by hand") },
                Disabled = disabled[i] == true
            }).ToList();

            var prev = KindFilter.SelectedIndex > 0 ? _kinds[KindFilter.SelectedIndex - 1] : null;
            _kinds = _all.Select(t => t.E.Kind).Distinct().OrderBy(x => T(x)).ToList();
            KindFilter.Items.Clear(); KindFilter.Items.Add(T("All types"));
            foreach (var k in _kinds) KindFilter.Items.Add(T(k));
            KindFilter.SelectedIndex = prev is not null && _kinds.IndexOf(prev) is var ix and >= 0 ? ix + 1 : 0;

            var r = Persistence.Summarize(list);
            NumTotal.Text = r.Total.ToString();
            NumCritical.Text = r.Critical.ToString();
            NumWarning.Text = r.Warnings.ToString();
            NumUnsigned.Text = r.Unsigned.ToString();
            Filter();
            if (r.Critical > 0)
                Info(InfoBarSeverity.Error, Plural(r.Critical, "{0} critical entry", "{0} critical entries"),
                     T("There are entries in places that legitimate software almost never uses (Winlogon, IFEO, LSA, WMI, AppInit). Review them one by one before touching anything; if you do not recognize one, scan the computer with Microsoft Defender Offline."));
            else
                Info(InfoBarSeverity.Success, T("No critical entries"),
                     T("There are no entries in the typical malware locations. Review the warnings (unsigned, from user folders) and remove from startup what you do not need."));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error in the analysis"), ex.Message); }
        finally { _busy = false; BtnAnalyze.IsEnabled = true; Bar.Visibility = Visibility.Collapsed; }
    }

    private void Filter()
    {
        var q = Search.Text?.Trim() ?? "";
        var kind = KindFilter.SelectedIndex > 0 && KindFilter.SelectedIndex - 1 < _kinds.Count ? _kinds[KindFilter.SelectedIndex - 1] : null;
        var level = LevelFilter.SelectedIndex;
        var f = _all.Where(i =>
                (kind is null || i.E.Kind == kind)
                && (level switch { 1 => i.E.Level == FindingLevel.Critical, 2 => i.E.Level >= FindingLevel.Warning, _ => true })
                && (q.Length == 0 || i.E.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || i.E.Command.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (i.E.Company?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)))
            .ToList();
        Rows.Clear();
        foreach (var i in f) Rows.Add(i);
        TxtSubtitle.Text = T("{0} of {1} entries", f.Count, _all.Count);
    }

    private void Search_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => Filter();
    private void Filter_SelectionChanged(object s, SelectionChangedEventArgs e) { if (EntryList is not null && _all.Count > 0) Filter(); }
    private async void Analyze_Click(object sender, RoutedEventArgs e) => await Analyze();

    // ------------------------------------------------------------ detail and actions
    private PersistenceItem? Sel => EntryList.SelectedItem as PersistenceItem;

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetail();

    private void ShowDetail()
    {
        if (Sel is not { } i) { DetPanel.Visibility = Visibility.Collapsed; DetEmpty.Visibility = Visibility.Visible; return; }
        DetPanel.Visibility = Visibility.Visible; DetEmpty.Visibility = Visibility.Collapsed;
        var e = i.E;
        DetName.Text = e.Name;
        DetMeta.Text = $"{T(e.Kind)}  ·  {i.StateText}{(e.Marks.Count > 0 ? "  ·  " + string.Join(", ", e.Marks.Select(m => T(m))) : "")}";
        DetExplanation.Message = e.Explanation;
        DetExplanation.Title = e.Level switch { FindingLevel.Critical => T("Critical file"), FindingLevel.Warning => T("Review"), _ => T("Normal") };
        DetExplanation.Severity = e.Level switch { FindingLevel.Critical => InfoBarSeverity.Error, FindingLevel.Warning => InfoBarSeverity.Warning, _ => InfoBarSeverity.Informational };
        DetCommand.Text = e.Command;
        DetLocation.Text = e.Location;
        DetFile.Text = e.Path is null ? T("(no associated executable)") : $"{Scanner.Compact(e.Path)}\n{e.Company ?? T("Unknown company")}\n{e.Signature}";

        if (e.Action is null)
        {
            BtnAction.Visibility = Visibility.Collapsed;
            DetReason.Text = e.Kind == "Extension"
                ? T("To remove it, open the browser extensions page (chrome://extensions, edge://extensions, brave://extensions).")
                : T("This kind of entry is fixed by hand (for example with Registry Editor) only if you are sure you do not need it. The app does not modify it so as not to break the system.");
            return;
        }
        BtnAction.Visibility = Visibility.Visible;
        BtnAction.Content = i.Disabled ? T("Restore") : e.Kind is "Run" or "Startup folder" ? T("Remove from startup") : T("Disable");
        var admin = e.Action.RequiresAdmin && !App.IsAdmin;
        var noBackup = i.Disabled && !Context.Backups.Has(e.Action.Id);
        BtnAction.IsEnabled = !admin && !noBackup;
        DetReason.Text = admin ? T("Requires running the app as administrator.")
            : noBackup ? T("It was already disabled before using this app: there is no backup to restore it from here.")
            : i.Disabled ? T("Restores the original state saved in the backup.")
            : T("A backup is saved so it can be restored from here or with Revert.ps1. No file is deleted.");
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is not { E.Action: { } action } i) return;
        var restore = i.Disabled;
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = restore ? T("Restore «{0}»?", i.E.Name) : T("Disable «{0}»?", i.E.Name),
            Content = restore ? T("It will run automatically again as before.")
                : i.E.Command + "\n\n" + T("It will stop running automatically. If it is a driver or an app you need in the background (audio, fans, antivirus), do not do it."),
            PrimaryButtonText = restore ? T("Restore") : T("Disable"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await Task.Run(() =>
            {
                var m = new Engine();
                if (restore) m.Revert(Context.Backups.Original(action.Id) ?? throw new InvalidOperationException(T("There is no backup.")));
                else Context.Backups.Save(new[] { m.Apply(action) });
            });
            var st = await Task.Run(() => { var m = new Engine(); m.PrepareSnapshot(); return m.Evaluate(action).Status; });
            i.Disabled = st == Status.OK;
            i.StateText = i.Disabled ? T("Disabled") : T("Active");
            ShowDetail();
            Info(InfoBarSeverity.Success, restore ? T("Restored") : T("Disabled"), T("{0}: {1}. Startup changes take effect at the next sign-in.", i.E.Name, i.StateText));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not be completed"), ex.Message); }
    }

    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (Sel?.E.Path is { } r && File.Exists(r)) Process.Start("explorer.exe", $"/select,\"{r}\"");
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is not { } i) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(i.E.Command);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
