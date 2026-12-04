using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>Row of a network connections list (process detail and Network tool).</summary>
public sealed class NetRow : INotifyPropertyChanged
{
    public string Protocol { get; init; } = "";
    public string Local { get; init; } = "";
    public string Remote { get; init; } = "";
    public string State { get; init; } = "";
    public IPAddress? Ip { get; init; }
    private string _host = "";
    public string Host { get => _host; set { _host = value; PropertyChanged?.Invoke(this, new(nameof(Host))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Pop-up window with the detail of a process: origin, live usage, modules in memory and network.</summary>
public sealed partial class ProcessWindow : Window
{
    private static readonly string[] Critical = { "csrss.exe", "wininit.exe", "smss.exe", "lsass.exe", "services.exe", "winlogon.exe", "System", "Registry", "Secure System", "Memory Compression", "LsaIso.exe" };

    private readonly int _pid;
    private readonly long _created;
    private readonly string _name;
    private readonly bool _hidden;
    private ProcessInfo? _info;
    private readonly DispatcherQueueTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _prevCpu = -1, _prevTicks, _prevReads, _prevWrites;
    private readonly List<double> _cpuHistory = new(), _memHistory = new();
    private readonly Dictionary<string, TextBlock> _usageValues = new();
    private List<Module> _modules = new();
    private bool _modulesLoaded, _networkLoaded;
    private List<NetRow> _network = new();

    public ProcessWindow(int pid, long created, string name, ProcessInfo? info, string signature, bool telemetry, bool hidden)
    {
        InitializeComponent();
        _pid = pid; _created = created; _name = name; _info = info; _hidden = hidden;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        Theme.Apply(this);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1180, 860));
        Title = $"{name} (PID {pid}) · des-telemetria";
        TitleText.Text = Title;
        TxtName.Text = name;
        ToolTipService.SetToolTip(BtnResolve, T("Resolve names") + "\n" + T("Reverse DNS lookup of the remote IPs (asks your DNS server)"));

        if (telemetry) Mark(T("Signs of telemetry"), "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush");
        if (hidden) Mark(T("HIDDEN from the system"), "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush");

        InfoState.IsOpen = false;
        if (hidden) State(InfoBarSeverity.Error, T("Hidden process"), T("This process is alive but does not appear in the kernel list. Usage data is not available. Scan the computer with Microsoft Defender Offline."));

        CreateUsageRows();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += async (_, _) => await UpdateUsage();
        Closed += (_, _) => _timer.Stop();

        DispatcherQueue.TryEnqueue(async () =>
        {
            await LoadGeneral(signature);
            if (!_hidden) { _timer.Start(); await UpdateUsage(); }
        });
    }

    // ------------------------------------------------------------------ origin
    private async Task LoadGeneral(string signature)
    {
        var (info, samples, sig) = await Task.Run(() =>
        {
            var i = Processes.Info(_pid, _name, withCommandLine: true);
            if (i.Path is null && _info?.Path is not null) i.Path = _info.Path;
            var s = i.Path is not null ? Processes.Signature(i.Path) : null;
            return (i, Processes.TakeSamples(), s);
        });
        _info = info;
        var signatureText = !string.IsNullOrEmpty(signature) ? signature : sig?.Text ?? "";
        var me = samples.FirstOrDefault(m => m.Pid == _pid && m.Created == _created);

        TxtDescription.Text = string.Join("  ·  ", new[] { info.Description, info.Company, info.Version is null ? null : "v" + info.Version }.Where(x => x is not null));
        if (info.Protected) Mark(T("Protected process (PPL)"), "SystemFillColorSolidNeutralBackgroundBrush", "TextFillColorPrimaryBrush");
        if (info.Integrity == T("High (elevated)")) Mark(T("Runs as administrator"), "SystemFillColorSolidNeutralBackgroundBrush", "TextFillColorPrimaryBrush");
        if (sig?.IsBad == true)
            Mark(signatureText, "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush");
        if (info.Path?.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase) == true)
            Mark(T("Runs from Temp"), "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush");

        TxtPath.Text = info.Path ?? (info.Kernel ? T("(Windows kernel process, without its own file)") : T("(not available: access denied)"));
        TxtCommand.Text = info.CommandLine ?? (info.Kernel ? T("(not applicable)") : App.IsAdmin ? T("(not available: protected process)") : T("(not available: open the app as administrator)"));

        // Parent chain (checking the creation time so reused PIDs are not confused)
        Chain.Children.Clear();
        var byPid = samples.GroupBy(m => m.Pid).ToDictionary(g => g.Key, g => g.First());
        var chain = new List<string>();
        var current = me;
        for (var n = 0; current is not null && n < 16; n++)
        {
            if (!byPid.TryGetValue(current.Ppid, out var parent) || current.Ppid == current.Pid || (parent.Created > current.Created && parent.Pid > 4))
            {
                if (current.Ppid != 0) chain.Add(T("PID {0}  (the parent process has already ended)", current.Ppid));
                break;
            }
            var path = Processes.Info(parent.Pid, parent.Name).Path;
            chain.Add($"{parent.Name}  (PID {parent.Pid}){(path is null ? "" : "  ·  " + path)}");
            current = parent;
        }
        if (me is null) chain.Add(_hidden ? T("(unknown: the process is hidden)") : T("(the process has already ended)"));
        chain.Reverse();
        for (var i = 0; i < chain.Count; i++)
            Chain.Children.Add(new TextBlock { Text = new string(' ', i * 3) + (i == 0 ? "" : "└ ") + chain[i], FontSize = 12, IsTextSelectionEnabled = true, FontFamily = new FontFamily("Cascadia Mono, Consolas") });
        Chain.Children.Add(new TextBlock { Text = new string(' ', chain.Count * 3) + "└ " + _name + $"  (PID {_pid})  ← " + T("this process"), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontFamily = new FontFamily("Cascadia Mono, Consolas") });

        var children = samples.Where(m => m.Ppid == _pid && m.Created >= _created).Select(m => $"{m.Name} ({m.Pid})").ToList();
        TxtChildren.Text = children.Count == 0 ? T("None") : string.Join(",  ", children);

        // Data
        var start = Processes.CreationDate(_created);
        var data = new List<(string, string)>
        {
            ("PID", _pid.ToString()),
            (T("Parent process (PID)"), me?.Ppid.ToString() ?? "-"),
            (T("User"), info.User ?? T("(not available)")),
            (T("Integrity level"), info.Integrity ?? "-"),
            (T("Session"), me?.Session.ToString() ?? "-"),
            (T("Architecture"), info.Kernel ? T("Kernel") : info.Is32Bit ? T("32-bit (WOW64)") : T("64-bit")),
            (T("Protected process (PPL)"), info.Protected ? T("Yes") : T("No")),
            (T("Started"), start == DateTime.MinValue || _created <= 0 ? "-" : T("{0}  ({1} ago)", start.ToString("G"), Duration(DateTime.Now - start))),
            (T("Digital signature"), string.IsNullOrEmpty(signatureText) ? "-" : signatureText),
            (T("Company"), info.Company ?? "-"),
            (T("Description"), info.Description ?? "-"),
            (T("Version"), info.Version ?? "-"),
        };
        if (info.Path is not null && File.Exists(info.Path))
        {
            var fi = new FileInfo(info.Path);
            data.Add((T("Executable size"), Processes.Bytes(fi.Length)));
            data.Add((T("Executable date"), T("created {0} · modified {1}", fi.CreationTime.ToString("g"), fi.LastWriteTime.ToString("g"))));
        }
        DataGrid.RowDefinitions.Clear(); DataGrid.Children.Clear();
        for (var i = 0; i < data.Count; i++)
        {
            DataGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = data[i].Item1, Foreground = R("TextFillColorSecondaryBrush") };
            var v = new TextBlock { Text = data[i].Item2, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(k, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            DataGrid.Children.Add(k); DataGrid.Children.Add(v);
        }
    }

    private static string Duration(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min {t.Seconds} s";

    // ------------------------------------------------------------------ live usage
    private enum U { PrivateRam, WorkingSet, PeakWs, Committed, Virtual, Threads, Handles, PageFaults, Priority, Read, Written, IoPerSecond, CpuTime, Connections }

    private static string UsageLabel(U u) => u switch
    {
        U.PrivateRam => T("Private memory in RAM"),
        U.WorkingSet => T("Working set (total)"),
        U.PeakWs => T("Peak working set"),
        U.Committed => T("Committed memory (private)"),
        U.Virtual => T("Reserved virtual memory"),
        U.Threads => T("Threads"),
        U.Handles => T("Open handles"),
        U.PageFaults => T("Page faults"),
        U.Priority => T("Base priority"),
        U.Read => T("Read from disk/network (total)"),
        U.Written => T("Written (total)"),
        U.IoPerSecond => T("Read / Write per second"),
        U.CpuTime => T("Accumulated CPU time"),
        _ => T("Network connections"),
    };

    private void CreateUsageRows()
    {
        var fields = Enum.GetValues<U>();
        for (var i = 0; i < fields.Length; i++)
        {
            var row = i / 2; var col = (i % 2) * 2;
            if (UsageGrid.RowDefinitions.Count <= row) UsageGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = UsageLabel(fields[i]), Foreground = R("TextFillColorSecondaryBrush") };
            var v = new TextBlock { Text = "–", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            Grid.SetRow(k, row); Grid.SetColumn(k, col); Grid.SetRow(v, row); Grid.SetColumn(v, col + 1);
            UsageGrid.Children.Add(k); UsageGrid.Children.Add(v);
            _usageValues[fields[i].ToString()] = v;
        }
    }

    private async Task UpdateUsage()
    {
        var data = await Task.Run(() =>
        {
            var m = Processes.TakeSamples().FirstOrDefault(x => x.Pid == _pid && x.Created == _created);
            var net = m is null ? 0 : Processes.Connections().Count(c => c.Pid == _pid);
            return (m, net);
        });
        var (m, net) = data;
        if (m is null)
        {
            _timer.Stop();
            State(InfoBarSeverity.Error, T("The process ended"), T("It is no longer running. The data shown is the last available."));
            return;
        }
        var now = _clock.Elapsed.Ticks;
        var dt = _prevTicks == 0 ? 0 : now - _prevTicks;
        double cpu = 0;
        if (_prevCpu >= 0 && dt > 0) cpu = Math.Clamp(100.0 * (m.CpuTime - _prevCpu) / (dt * (double)Environment.ProcessorCount), 0, 100);
        var sec = dt / 1e7;
        var readS = sec > 0 && _prevTicks != 0 ? (m.Reads - _prevReads) / sec : 0;
        var writeS = sec > 0 && _prevTicks != 0 ? (m.Writes - _prevWrites) / sec : 0;
        _prevCpu = m.CpuTime; _prevTicks = now; _prevReads = m.Reads; _prevWrites = m.Writes;

        UsageCpu.Text = $"{cpu:0.0} %";
        UsageMem.Text = Processes.Bytes(m.PrivateWs);
        Set(U.PrivateRam, Processes.Bytes(m.PrivateWs));
        Set(U.WorkingSet, Processes.Bytes(m.WorkingSet));
        Set(U.PeakWs, Processes.Bytes(m.PeakWs));
        Set(U.Committed, Processes.Bytes(m.PrivateBytes));
        Set(U.Virtual, Processes.Bytes(m.Virtual));
        Set(U.Threads, m.Threads.ToString("N0"));
        Set(U.Handles, m.Handles.ToString("N0"));
        Set(U.PageFaults, m.PageFaults.ToString("N0"));
        Set(U.Priority, m.Priority.ToString());
        Set(U.Read, Processes.Bytes(m.Reads));
        Set(U.Written, Processes.Bytes(m.Writes));
        Set(U.IoPerSecond, $"{Processes.Bytes((long)readS)}/s  ·  {Processes.Bytes((long)writeS)}/s");
        Set(U.CpuTime, TimeSpan.FromTicks(m.CpuTime).ToString(@"hh\:mm\:ss\.ff"));
        Set(U.Connections, net.ToString());

        Push(_cpuHistory, cpu); Push(_memHistory, m.PrivateWs);
        Draw(CpuChart, _cpuHistory, Math.Max(10, _cpuHistory.Max() * 1.2));
        Draw(MemChart, _memHistory, Math.Max(1, _memHistory.Max() * 1.2));
    }

    private void Set(U k, string v) { if (_usageValues.TryGetValue(k.ToString(), out var t)) t.Text = v; }

    private static void Push(List<double> l, double v) { l.Add(v); if (l.Count > 60) l.RemoveAt(0); }

    private void Draw(Canvas c, List<double> data, double max)
    {
        c.Children.Clear();
        var w = c.ActualWidth; var h = c.ActualHeight;
        if (w <= 0 || data.Count < 2) return;
        var accent = R("AccentFillColorDefaultBrush");
        var pts = new PointCollection();
        var fill = new PointCollection { new(w - (data.Count - 1) * w / 59.0, h) };
        for (var i = 0; i < data.Count; i++)
        {
            var x = w - (data.Count - 1 - i) * w / 59.0;
            var y = h - Math.Min(1, data[i] / max) * (h - 4);
            pts.Add(new(x, y)); fill.Add(new(x, y));
        }
        fill.Add(new(w, h));
        c.Children.Add(new Polygon { Points = fill, Fill = accent, Opacity = 0.18 });
        c.Children.Add(new Polyline { Points = pts, Stroke = accent, StrokeThickness = 2 });
    }

    // ------------------------------------------------------------------ tabs
    private async void Tabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag as string;
        GeneralPanel.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        UsagePanel.Visibility = tag == "Usage" ? Visibility.Visible : Visibility.Collapsed;
        ModulesPanel.Visibility = tag == "Modules" ? Visibility.Visible : Visibility.Collapsed;
        NetworkPanel.Visibility = tag == "Network" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "Modules" && !_modulesLoaded) await LoadModules();
        if (tag == "Network" && !_networkLoaded) await LoadNetwork();
    }

    private async Task LoadModules()
    {
        _modulesLoaded = true;
        TxtModules.Text = T("Reading the modules loaded in the process memory…");
        string? error = null;
        _modules = await Task.Run(() => Processes.Modules(_pid, out error));
        var total = _modules.Sum(m => m.Size);
        var user = _modules.Count(m => m.Path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || m.Path.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase));
        TxtModules.Text = error ?? (T("{0} modules (DLL) loaded · {1} of images in memory", _modules.Count, Processes.Bytes(total))
                                    + (user > 0 ? " · " + T("{0} loaded from user/Temp folders", user) : ""));
        FilterModules();
    }

    private void FilterModules()
    {
        var q = ModuleSearch.Text?.Trim() ?? "";
        ModuleList.ItemsSource = _modules.Where(m => q.Length == 0 || m.Path.Contains(q, StringComparison.OrdinalIgnoreCase) || (m.Company?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                                         .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void ModuleSearch_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => FilterModules();
    private async void LoadModules_Click(object sender, RoutedEventArgs e) => await LoadModules();

    private async Task LoadNetwork()
    {
        _networkLoaded = true;
        var con = await Task.Run(() => Processes.Connections().Where(c => c.Pid == _pid).ToList());
        _network = con.OrderBy(c => c.State == "LISTEN" || c.Remote.Length == 0).ThenBy(c => c.Remote)
                      .Select(c => new NetRow { Protocol = c.Protocol, Local = c.Local, Remote = c.Remote, State = c.State, Ip = c.RemoteIp })
                      .ToList();
        var external = con.Count(c => c.RemoteIp is { } ip && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any));
        TxtNetwork.Text = con.Count == 0 ? T("No open network connections right now.") : T("{0} connections · {1} to remote addresses", con.Count, external);
        NetworkList.ItemsSource = _network;
    }

    private async void LoadNetwork_Click(object sender, RoutedEventArgs e) => await LoadNetwork();

    private async void ResolveNames_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in _network.Where(f => f.Ip is not null && !IPAddress.IsLoopback(f.Ip) && !f.Ip.Equals(IPAddress.Any) && !f.Ip.Equals(IPAddress.IPv6Any)))
        {
            f.Host = T("resolving…");
            try
            {
                var t = Dns.GetHostEntryAsync(f.Ip!);
                f.Host = await Task.WhenAny(t, Task.Delay(3000)) == t ? t.Result.HostName : T("(no answer)");
            }
            catch { f.Host = T("(no name)"); }
        }
    }

    // ------------------------------------------------------------------ actions
    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (_info?.Path is { } r && File.Exists(r)) Process.Start("explorer.exe", $"/select,\"{r}\"");
    }

    private async void Terminate_Click(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAndTerminate(Root.XamlRoot, _pid, _name, _info?.Path))
            State(InfoBarSeverity.Warning, T("Process ended"), T("The order to end the process was sent."));
    }

    /// <summary>Asks for confirmation and ends the process. It refuses with critical Windows processes.</summary>
    public static async Task<bool> ConfirmAndTerminate(XamlRoot root, int pid, string name, string? path)
    {
        if (Critical.Contains(name, StringComparer.OrdinalIgnoreCase) || pid <= 4)
        {
            await new ContentDialog
            {
                XamlRoot = root, Title = T("Critical system process"),
                Content = T("{0} is essential for Windows: ending it causes an immediate system crash (blue screen). It is not allowed from here.", name),
                CloseButtonText = T("Understood")
            }.ShowAsync();
            return false;
        }
        var dlg = new ContentDialog
        {
            XamlRoot = root,
            Title = T("End {0} (PID {1})?", name, pid),
            Content = T("It will close immediately, without saving data.") + $"\n{path}\n\n" + T("If it is a service or a Windows component, it may start again or affect the system."),
            PrimaryButtonText = T("End"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return false;
        try { await Task.Run(() => Processes.Terminate(pid)); return true; }
        catch (Exception ex)
        {
            await new ContentDialog { XamlRoot = root, Title = T("Could not end it"), Content = ex.Message, CloseButtonText = T("Close") }.ShowAsync();
            return false;
        }
    }

    // ------------------------------------------------------------------ utilities
    private void Mark(string text, string background, string color) =>
        Marks.Children.Add(new Border
        {
            Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(4), Background = R(background),
            Child = new TextBlock { Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = R(color) }
        });

    private void State(InfoBarSeverity s, string t, string m)
    {
        InfoState.Severity = s; InfoState.Title = t; InfoState.Message = m; InfoState.IsOpen = true;
    }
}
