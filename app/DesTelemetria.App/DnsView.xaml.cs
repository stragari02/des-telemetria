using System.Collections.ObjectModel;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DesTelemetria;

public sealed class AppDnsItem
{
    public AppDnsItem(AppDns a) { A = a; }
    public AppDns A { get; }
    public string AppName => A.Name;
    public string SubText => T("{0} domains · {1} queries", A.Domains.Count, A.Queries);
    public string TelemetryText => T("{0} telemetry", A.Telemetry);
    public Visibility TelemetryVis => A.Telemetry > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class DomainItem
{
    public DomainItem(QueriedDomain d) { D = d; }
    public QueriedDomain D { get; }
    public string Domain => D.Name;
    public string IpsText => D.Ips.Count == 0 ? T("no answer / blocked") : string.Join(", ", D.Ips);
    public string CountText => $"{D.Count}×";
    public string LastText => PrivacyUsage.Relative(D.Last);
    public Visibility TelemetryVis => D.Telemetry ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>DNS queries by app tool: which domains each program tries to contact.</summary>
public sealed partial class DnsView : UserControl, IToolView
{
    public ObservableCollection<AppDnsItem> Apps { get; } = new();
    private readonly Dictionary<int, string> _names = new();
    private List<AppDns> _data = new();
    private DispatcherQueueTimer? _timer;
    private bool _busy;

    public DnsView()
    {
        InitializeComponent();
        Fa.Label(BtnDnsLog, T("Turn on DNS log"));
    }

    public static Summary ComputeSummary()
    {
        if (DnsQueries.IsEnabled() != true) return new(T("DNS log turned off: open it and press «Turn on DNS log»"), SummaryLevel.Warning);
        var data = DnsQueries.Read(TimeSpan.FromHours(24), Context.Signatures.TelemetryDomains, new Dictionary<int, string>(), 20000);
        var dom = data.SelectMany(a => a.Domains.Values).ToList();
        var tel = dom.Where(d => d.Telemetry).Select(d => d.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return new(T("24 h: {0} apps · {1} domains · {2} telemetry", data.Count, dom.Select(d => d.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count(), tel),
                   tel > 0 ? SummaryLevel.Warning : SummaryLevel.Good);
    }

    // ------------------------------------------------------------ life cycle
    public void Activate()
    {
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(10);
            _timer.Tick += async (_, _) => await Load();
        }
        _timer.Start();
        _ = Load();
    }

    public void Deactivate() => _timer?.Stop();

    private TimeSpan Period => CmbPeriod.SelectedIndex switch { 0 => TimeSpan.FromHours(1), 2 => TimeSpan.FromDays(7), _ => TimeSpan.FromHours(24) };

    private async Task Load()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var on = DnsQueries.IsEnabled();
            UpdateState(on);
            if (on != true) { Apps.Clear(); return; }
            var period = Period;
            _data = await Task.Run(() => DnsQueries.Read(period, Context.Signatures.TelemetryDomains, _names));
            var dom = _data.SelectMany(a => a.Domains.Values).ToList();
            NumApps.Text = _data.Count.ToString();
            NumDomains.Text = dom.Select(d => d.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count().ToString();
            NumTelemetry.Text = dom.Where(d => d.Telemetry).Select(d => d.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count().ToString();
            NumQueries.Text = dom.Sum(d => d.Count).ToString("N0");
            Filter();
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("The DNS log could not be read"), ex.Message); }
        finally { _busy = false; }
    }

    private void Filter()
    {
        var q = Search.Text?.Trim() ?? "";
        var only = TglTelemetryOnly.IsOn;
        var sel = (AppList.SelectedItem as AppDnsItem)?.A.Name;
        var f = _data.Where(a => (!only || a.Telemetry > 0)
                              && (q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Domains.Keys.Any(k => k.Contains(q, StringComparison.OrdinalIgnoreCase))))
                     .ToList();
        Apps.Clear();
        foreach (var a in f) Apps.Add(new AppDnsItem(a));
        TxtSubtitle.Text = T("{0} apps · refreshed every 10 s", f.Count);
        var again = Apps.FirstOrDefault(x => x.A.Name == sel) ?? Apps.FirstOrDefault();
        AppList.SelectedItem = again;
        ShowDomains();
    }

    private void ShowDomains()
    {
        if (AppList.SelectedItem is not AppDnsItem i)
        {
            DetTitle.Text = T("Select an app"); DomainList.ItemsSource = null;
            BtnBlock.IsEnabled = BtnCopy.IsEnabled = false;
            return;
        }
        var q = Search.Text?.Trim() ?? "";
        var doms = i.A.Domains.Values
            .Where(d => (!TglTelemetryOnly.IsOn || d.Telemetry) && (q.Length == 0 || d.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || i.A.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(d => d.Telemetry).ThenByDescending(d => d.Count).Select(d => new DomainItem(d)).ToList();
        DetTitle.Text = T("{0} · {1} domains", i.A.Name, i.A.Domains.Count);
        DomainList.ItemsSource = doms;
        BtnCopy.IsEnabled = true;
        BtnBlock.IsEnabled = App.IsAdmin && !i.A.Name.StartsWith("PID ") && PathOf(i.A) is not null;
        ToolTipService.SetToolTip(BtnBlock, !App.IsAdmin ? T("Requires administrator") : T("Blocks every outgoing connection of this app with the firewall (with a backup; it is undone from Network)."));
    }

    private static string? PathOf(AppDns a)
    {
        foreach (var pid in a.Pids)
        {
            var m = Processes.TakeSamples().FirstOrDefault(x => x.Pid == pid);
            if (m is not null && Processes.Info(m.Pid, m.Name).Path is { } r) return r;
        }
        return null;
    }

    // ------------------------------------------------------------ DNS log
    private void UpdateState(bool? on)
    {
        BtnDnsLog.IsEnabled = on == false;
        Fa.Label(BtnDnsLog, on == true ? T("DNS log turned on") : T("Turn on DNS log"));
        DnsLogIcon.Glyph = on == true ? Fa.Check : Fa.Toggle;
        InfoState.IsOpen = on != true;
        InfoState.Severity = InfoBarSeverity.Warning;
        InfoState.Title = T("The Windows DNS query log is turned off");
        InfoState.Message = T("Windows does not save DNS queries by default. Press «Turn on DNS log» (requires administrator): from then on it will be logged which domains each app queries. It takes 32 MB at most (circular) and only stays on your computer.");
    }

    private async void DnsLog_Click(object sender, RoutedEventArgs e)
    {
        if (!App.IsAdmin)
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = T("Administrator permissions are needed"),
                Content = T("Turning on a Windows event log requires administrator. Relaunch the app as administrator? You will come back to this tool."),
                PrimaryButtonText = T("Relaunch as administrator"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Primary
            };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary) App.Shell?.RelaunchAsAdmin();
            return;
        }
        try
        {
            await Task.Run(DnsQueries.Enable);
            Info(InfoBarSeverity.Success, T("DNS log turned on"), T("Browse a bit or leave the apps open: in a few seconds the queries will start to appear. To turn it off: Event Viewer > Microsoft > Windows > DNS Client Events > Operational."));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not turn it on"), ex.Message); }
        await Load();
    }

    // ------------------------------------------------------------ actions
    private async void Block_Click(object sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is not AppDnsItem i || PathOf(i.A) is not { } path) return;
        var app = new NetworkApp { Key = path.ToLowerInvariant(), Name = i.A.Name, Path = path };
        if (Network.WhyNotBlock(app) is { } reason) { Info(InfoBarSeverity.Warning, T("It cannot be blocked"), reason); return; }
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("Block Internet for {0}?", i.A.Name),
            Content = path + "\n\n" + T("The app will not be able to connect to any domain. A backup is saved; you can unblock it from the Network tool."),
            PrimaryButtonText = T("Block"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try { await Task.Run(() => Network.Block(app, Context.Backups)); Info(InfoBarSeverity.Success, T("{0} blocked", i.A.Name), T("Outgoing firewall rule created.")); }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not block"), ex.Message); }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is not AppDnsItem i) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(string.Join(Environment.NewLine, i.A.Domains.Keys.OrderBy(x => x)));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    private void AppList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDomains();
    private void Search_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => Filter();
    private void TglTelemetryOnly_Toggled(object s, RoutedEventArgs e) { if (AppList is not null) Filter(); }
    private async void CmbPeriod_SelectionChanged(object s, SelectionChangedEventArgs e) { if (AppList is not null && _timer is not null) await Load(); }
    private async void Reload_Click(object sender, RoutedEventArgs e) => await Load();

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
