using System.Collections.ObjectModel;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

public sealed class EventItem
{
    public EventItem(SecurityEvent e) { E = e; }
    public SecurityEvent E { get; }
    public string DateText => E.Date.ToString("g");
    public string AgoText => PrivacyUsage.Relative(E.Date);
    public string SeverityText => E.Severity switch { EventSeverity.Critical => T("CRITICAL"), EventSeverity.High => T("High"), EventSeverity.Medium => T("Medium"), _ => T("Info") };
    public string Title => E.Title;
    public string Detail => E.Detail;
    public string SourceText => T("{0} · event {1}", E.Source, E.Id);
    public Brush SeverityColor => Ui.R(E.Severity switch { EventSeverity.Critical => "SystemFillColorCriticalBrush", EventSeverity.High => "SystemFillColorCautionBrush", _ => "TextFillColorSecondaryBrush" });
    public Brush SeverityBackground => Ui.R(E.Severity switch { EventSeverity.Critical => "SystemFillColorCriticalBackgroundBrush", EventSeverity.High => "SystemFillColorCautionBackgroundBrush", _ => "ControlFillColorDefaultBrush" });
}

/// <summary>Security events tool: timeline of relevant changes and alerts.</summary>
public sealed partial class EventsView : UserControl, IToolView
{
    public ObservableCollection<EventItem> Events { get; } = new();
    private List<SecurityEvent> _all = new();
    private bool _loaded, _busy;

    public EventsView()
    {
        InitializeComponent();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BtnTasksLog, T("Log scheduled tasks"));
    }

    public void Activate() { if (!_loaded) { _loaded = true; _ = Load(); } }
    public void Deactivate() { }

    public static Summary ComputeSummary()
    {
        var r = SecurityEvents.Read(7, 100);
        var crit = r.Events.Count(e => e.Severity == EventSeverity.Critical);
        var high = r.Events.Count(e => e.Severity == EventSeverity.High);
        var extra = r.Inaccessible.Contains("Security") ? " · " + T("the security log requires admin") : "";
        return new(T("7 days: {0} critical · {1} high · {2} events", crit, high, r.Events.Count) + extra,
                   crit > 0 ? SummaryLevel.Critical : high > 0 ? SummaryLevel.Warning : SummaryLevel.Good);
    }

    private int Days => CmbDays.SelectedIndex switch { 0 => 1, 2 => 30, _ => 7 };

    private async Task Load()
    {
        if (_busy) return;
        _busy = true; Bar.Visibility = Visibility.Visible;
        try
        {
            var days = Days;
            var r = await Task.Run(() => SecurityEvents.Read(days));
            _all = r.Events;
            NumCritical.Text = _all.Count(e => e.Severity == EventSeverity.Critical).ToString();
            NumHigh.Text = _all.Count(e => e.Severity == EventSeverity.High).ToString();
            NumMedium.Text = _all.Count(e => e.Severity == EventSeverity.Medium && e.Id != 4625).ToString();
            NumFailed.Text = r.Inaccessible.Contains("Security") ? "—" : _all.Count(e => e.Id == 4625).ToString();

            InfoAccess.IsOpen = r.Inaccessible.Count > 0;
            InfoAccess.Title = T("Logs without access");
            InfoAccess.Message = T("Could not be read: {0}.", string.Join(", ", r.Inaccessible)) + " "
                                 + (r.Inaccessible.Contains("Security") ? T("The security log (log clearing, created accounts, failed sign-ins) requires opening the app as administrator.") : "");
            UpdateTasksButton();
            InfoDisabled.IsOpen = r.Disabled.Count > 0;
            InfoDisabled.Title = T("Logs turned off in Windows");
            InfoDisabled.Message = T("{0} is turned off, so those events are not saved.", string.Join(", ", r.Disabled)) + " "
                                   + T("Press «Log scheduled tasks» to turn it on (same as Event Viewer > Microsoft > Windows > TaskScheduler > Operational > Enable Log).");
            Filter();
        }
        catch (Exception ex) { TxtSubtitle.Text = T("Error: {0}", ex.Message); }
        finally { _busy = false; Bar.Visibility = Visibility.Collapsed; }
    }

    private void Filter()
    {
        var q = Search.Text?.Trim() ?? "";
        var s = CmbSeverity.SelectedIndex;
        var f = _all.Where(e =>
                (s switch { 1 => e.Severity >= EventSeverity.High, 2 => e.Severity == EventSeverity.Critical, _ => true })
                && (q.Length == 0 || e.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase) || e.Detail.Contains(q, StringComparison.CurrentCultureIgnoreCase)))
            .ToList();
        Events.Clear();
        foreach (var e in f) Events.Add(new EventItem(e));
        TxtSubtitle.Text = f.Count == 0 && _all.Count == 0
            ? T("There are no relevant events in the chosen period.")
            : Days == 1 ? T("{0} of {1} events in the last 24 hours", f.Count, _all.Count)
            : T("{0} of {1} events in the last {2} days", f.Count, _all.Count, Days);
    }

    // ------------------------------------------------------------ scheduled tasks log
    /// <summary>The button is enabled only if the log is turned off.</summary>
    private void UpdateTasksButton()
    {
        var on = SecurityEvents.TasksLogEnabled();
        BtnTasksLog.IsEnabled = on == false;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BtnTasksLog, on == true ? T("Tasks log turned on") : T("Log scheduled tasks"));
        TasksLogIcon.Glyph = on == true ? Fa.Check : Fa.Calendar;
        ToolTipService.SetToolTip(BtnTasksLog, on switch
        {
            true => T("The scheduled tasks log is already turned on: the tasks that are created are saved (event 106)."),
            false => T("Turns on the Task Scheduler log to detect the scheduled tasks created from now on.")
                     + (App.IsAdmin ? "" : " " + T("Requires administrator.")),
            _ => T("The state of the log could not be queried.")
        });
    }

    private async void TasksLog_Click(object sender, RoutedEventArgs e)
    {
        if (!App.IsAdmin)
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = T("Administrator permissions are needed"),
                Content = T("Turning on a Windows event log requires administrator. Relaunch the app as administrator? You will come back to this tool and can press the button."),
                PrimaryButtonText = T("Relaunch as administrator"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Primary
            };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary) App.Shell?.RelaunchAsAdmin();
            return;
        }
        try
        {
            await Task.Run(SecurityEvents.EnableTasksLog);
            InfoDisabled.Severity = InfoBarSeverity.Success;
            InfoDisabled.Title = T("Scheduled tasks log turned on");
            InfoDisabled.Message = T("From now on the scheduled tasks that are created will be logged (event 106). The ones created before do not appear. To turn it off: Event Viewer > Microsoft > Windows > TaskScheduler > Operational > Disable Log.");
            InfoDisabled.IsOpen = true;
        }
        catch (Exception ex)
        {
            InfoDisabled.Severity = InfoBarSeverity.Error;
            InfoDisabled.Title = T("The log could not be turned on");
            InfoDisabled.Message = ex.Message;
            InfoDisabled.IsOpen = true;
        }
        UpdateTasksButton();
    }

    private void Search_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => Filter();
    private void CmbSeverity_SelectionChanged(object s, SelectionChangedEventArgs e) { if (EventList is not null) Filter(); }
    private async void CmbDays_SelectionChanged(object s, SelectionChangedEventArgs e) { if (EventList is not null && _loaded) await Load(); }
    private async void Reload_Click(object sender, RoutedEventArgs e) => await Load();
}
