using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DesTelemetria;

public sealed class NetworkAppItem : INotifyPropertyChanged
{
    public NetworkAppItem(NetworkApp a, bool telemetry) { A = a; Key = a.Key; Telemetry = telemetry; }
    public string Key { get; }
    public NetworkApp A { get; private set; }
    public bool Telemetry { get; }
    public bool New { get; private set; }
    public string Name => A.Name;
    public string Subtitle => $"{A.Company ?? T("Unknown company")}  ·  {(A.Path is null ? T("(path not available)") : Scanner.Compact(A.Path))}";
    public string RemoteText => A.Remote.ToString();
    public string ListeningText => A.Listening == 0 ? "–" : A.Listening.ToString();
    public Visibility NewVis => New ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BlockedVis => A.Blocked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TelemetryVis => Telemetry ? Visibility.Visible : Visibility.Collapsed;

    public void Update(NetworkApp a, bool isNew)
    {
        var changed = a.Remote != A.Remote || a.Listening != A.Listening || a.Blocked != A.Blocked || isNew != New || a.Company != A.Company;
        A = a; New = isNew;
        if (changed) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Network tool: which apps connect, where, and blocking their Internet access with the firewall.</summary>
public sealed partial class NetworkView : UserControl, IToolView
{
    public ObservableCollection<NetworkAppItem> Items { get; } = new();
    private readonly Dictionary<string, NetworkAppItem> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(int, long), ProcessInfo> _info = new();
    private static readonly ConcurrentDictionary<string, string> DnsCache = new();
    private HashSet<string>? _known;
    private bool _firstTime, _updating;
    private DispatcherQueueTimer? _timer;
    private readonly List<System.Text.RegularExpressions.Regex> _patterns;
    private readonly List<string> _words;

    public NetworkView()
    {
        InitializeComponent();
        InfoAdmin.IsOpen = !App.IsAdmin;
        Fa.Label(BtnResolve, T("Resolve names"), T("Reverse DNS lookup of the remote IPs (asks your DNS server)"));
        _patterns = Context.Signatures.Executables.Select(Engine.Wildcard).ToList();
        _words = Context.Signatures.StrongWords;
        _known = Network.ReadKnown(Context.Data);
        _firstTime = _known is null;
        _known ??= new(StringComparer.OrdinalIgnoreCase);
    }

    public static Summary ComputeSummary()
    {
        var (apps, remote, blocked) = Network.Count();
        return new(T("{0} apps with network · {1} Internet connections · {2} blocked", apps, remote, blocked), SummaryLevel.Neutral);
    }

    // ------------------------------------------------------------ life cycle
    public void Activate()
    {
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(3);
            _timer.Tick += async (_, _) => await Refresh();
        }
        _timer.Start();
        _ = Refresh();
    }

    public void Deactivate() => _timer?.Stop();

    private async Task Refresh(bool force = false)
    {
        if (_updating || (!force && BtnPause.IsChecked == true)) return;
        _updating = true;
        try
        {
            var snap = await Task.Run(() => Network.Take(m => _info.GetOrAdd(m.Key, _ => Processes.Info(m.Pid, m.Name))));
            ApplySnapshot(snap);
        }
        catch (Exception ex) { NetSubtitle.Text = T("Error while reading the network: {0}", ex.Message); }
        finally { _updating = false; }
    }

    private void ApplySnapshot(NetworkSnapshot snap)
    {
        var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newToSave = false;
        foreach (var a in snap.Apps)
        {
            alive.Add(a.Key);
            var compact = Scanner.Compact(a.Key);
            var isNew = !_firstTime && !_known!.Contains(compact) && a.Path is not null;
            if (!_known!.Contains(compact) && a.Path is not null) { _known.Add(compact); newToSave = true; }
            if (_items.TryGetValue(a.Key, out var it)) it.Update(a, it.New || isNew);
            else
            {
                it = new NetworkAppItem(a, IsTelemetry(a.Name));
                it.Update(a, isNew);
                _items[a.Key] = it;
            }
        }
        foreach (var k in _items.Keys.Where(k => !alive.Contains(k)).ToList()) _items.Remove(k);

        if (newToSave)
        {
            try { Network.SaveKnown(Context.Data, _known!); } catch { }
            if (_firstTime)
            {
                _firstTime = false;
                Info(InfoBarSeverity.Informational, T("Reference saved"),
                     T("The apps that use the network now were recorded. From now on, any app that connects for the first time will appear marked as «New»."));
            }
        }

        NumApps.Text = _items.Values.Count(i => i.A.Connections.Count > 0).ToString();
        NumRemote.Text = _items.Values.Sum(i => i.A.Remote).ToString();
        NumNew.Text = _items.Values.Count(i => i.New).ToString();
        NumBlocked.Text = _items.Values.Count(i => i.A.Blocked).ToString();
        ApplyFilter();
        if (List.SelectedItem is NetworkAppItem sel) ShowDetail(sel, connectionsOnly: true);
    }

    private bool IsTelemetry(string name) =>
        _patterns.Any(r => r.IsMatch(name)) || _words.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------ filter
    private void ApplyFilter()
    {
        var q = Search.Text?.Trim() ?? "";
        IEnumerable<NetworkAppItem> f = _items.Values;
        if (q.Length > 0)
            f = f.Where(i => i.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || (i.A.Path?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                          || (i.A.Company?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                          || i.A.Connections.Any(c => c.Remote.Contains(q)));
        f = Filter.SelectedIndex switch
        {
            1 => f.Where(i => i.A.Remote > 0),
            2 => f.Where(i => i.New),
            3 => f.Where(i => i.A.Blocked),
            4 => f.Where(i => i.A.Listening > 0 && i.A.Remote == 0),
            _ => f.Where(i => i.A.Connections.Count > 0 || i.A.Blocked)
        };
        var order = f.OrderByDescending(i => i.New).ThenByDescending(i => i.A.Remote).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var set = order.ToHashSet();
        for (var i = Items.Count - 1; i >= 0; i--) if (!set.Contains(Items[i])) Items.RemoveAt(i);
        for (var i = 0; i < order.Count; i++)
        {
            if (i < Items.Count && ReferenceEquals(Items[i], order[i])) continue;
            var j = Items.IndexOf(order[i]);
            if (j >= 0) Items.Move(j, i); else Items.Insert(i, order[i]);
        }
        NetSubtitle.Text = (BtnPause.IsChecked == true ? T("{0} apps · refreshed every 3 s (paused)", order.Count) : T("{0} apps · refreshed every 3 s", order.Count));
    }

    private void Search_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => ApplyFilter();
    private void Filter_SelectionChanged(object s, SelectionChangedEventArgs e) { if (List is not null) ApplyFilter(); }

    // ------------------------------------------------------------ detail
    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (List.SelectedItem is NetworkAppItem i) ShowDetail(i, false);
        else { DetPanel.Visibility = Visibility.Collapsed; DetEmpty.Visibility = Visibility.Visible; }
    }

    private void ShowDetail(NetworkAppItem i, bool connectionsOnly)
    {
        DetEmpty.Visibility = Visibility.Collapsed; DetPanel.Visibility = Visibility.Visible;
        var a = i.A;
        if (!connectionsOnly)
        {
            DetName.Text = a.Name;
            DetCompany.Text = $"{a.Company ?? T("Unknown company")}  ·  PID {string.Join(", ", a.Pids.OrderBy(p => p))}";
            DetPath.Text = a.Path ?? T("(path not available: open the app as administrator)");
        }
        Fa.Label(BtnBlock, a.Blocked ? T("Unblock Internet") : T("Block Internet"));
        BlockIcon.Glyph = a.Blocked ? Fa.LockOpen : Fa.Block;
        var reason = Network.WhyNotBlock(a);
        BtnBlock.IsEnabled = App.IsAdmin && reason is null;
        DetReason.Text = !App.IsAdmin ? T("Blocking requires running the app as administrator.")
            : reason ?? (a.Blocked
                ? T("Blocked with an outgoing firewall rule. The app cannot connect to the Internet.")
                : T("Blocking creates an outgoing firewall rule only for this executable, with a backup to undo it."));

        var rows = a.Connections
            .OrderByDescending(Network.IsRemote).ThenBy(c => c.Remote)
            .Select(c => new NetRow
            {
                Protocol = c.Protocol, Local = c.Local,
                Remote = c.Remote.Length == 0 ? T("(listening on {0})", c.Local) : c.Remote,
                State = c.State, Ip = c.RemoteIp,
                Host = c.RemoteIp is { } ip && DnsCache.TryGetValue(ip.ToString(), out var h) ? h : ""
            }).ToList();
        ConnectionList.ItemsSource = rows;
    }

    private async void Resolve_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionList.ItemsSource is not List<NetRow> rows) return;
        foreach (var f in rows.Where(f => f.Ip is { } ip && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)))
        {
            var k = f.Ip!.ToString();
            if (DnsCache.TryGetValue(k, out var h)) { f.Host = h; continue; }
            f.Host = T("resolving…");
            try
            {
                var t = Dns.GetHostEntryAsync(f.Ip!);
                f.Host = await Task.WhenAny(t, Task.Delay(3000)) == t ? t.Result.HostName : T("(no answer)");
            }
            catch { f.Host = T("(no name)"); }
            DnsCache[k] = f.Host;
        }
    }

    private void ViewProcess_Click(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not NetworkAppItem i || i.A.Pids.Count == 0) return;
        var pid = i.A.Pids.Min();
        var m = Processes.TakeSamples().FirstOrDefault(x => x.Pid == pid);
        if (m is null) return;
        var w = new ProcessWindow(m.Pid, m.Created, m.Name, _info.GetValueOrDefault(m.Key), "", i.Telemetry, false);
        WindowOwner.Set(w, this);   // stays above the window that opened it
        w.Activate();
    }

    private async void Block_Click(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not NetworkAppItem i || i.A.Path is null) return;
        var a = i.A;
        var block = !a.Blocked;
        var inWindows = a.Path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase);
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = block ? T("Block Internet for {0}?", a.Name) : T("Unblock {0}?", a.Name),
            Content = block
                ? T("{0} will not be able to connect to the Internet or to the local network (all its outgoing connections).", a.Name) + "\n" + a.Path
                  + (inWindows ? "\n\n" + T("Warning: it is a Windows component. Blocking it can affect system features.") : "")
                  + "\n\n" + T("A backup is saved to undo it from here, from Telemetry or with Revert.ps1.")
                : T("The firewall rule will be removed and {0} will have network access again.", a.Name),
            PrimaryButtonText = block ? T("Block") : T("Unblock"),
            CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            if (block) await Task.Run(() => Network.Block(a, Context.Backups));
            else await Task.Run(() => Network.Unblock(a, Context.Backups));
            Info(InfoBarSeverity.Success, block ? T("{0} blocked", a.Name) : T("{0} unblocked", a.Name),
                 block ? T("Connections already open may take a few seconds to close.") : T("The app has network access again."));
            await Refresh(force: true);
            if (_items.TryGetValue(i.Key, out var fresh)) { List.SelectedItem = fresh; ShowDetail(fresh, false); }
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not complete"), ex.Message); }
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
