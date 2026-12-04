using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DesTelemetria;

public sealed partial class ProcessesView : UserControl, IToolView
{
    public void Activate() => Start();
    public void Deactivate() => Stop();

    public static Summary ComputeSummary()
    {
        var m = Processes.TakeSamples();
        (long, long, long) prev = default;
        Processes.SystemUsage(ref prev);
        Thread.Sleep(300);
        var s = Processes.SystemUsage(ref prev);
        var ram = s.RamUsed * 100.0 / Math.Max(1, s.RamTotal);
        return new(T("{0} processes · CPU {1:0}% · RAM {2:0}%", m.Count, s.Cpu, ram),
                   ram > 90 || s.Cpu > 90 ? SummaryLevel.Warning : SummaryLevel.Neutral);
    }

    public ObservableCollection<ProcessItem> Rows { get; } = new();

    private readonly Dictionary<(int, long), ProcessItem> _items = new();
    private readonly Dictionary<(int, long), long> _prevCpu = new();
    private readonly HashSet<(int, long)> _hidden = new();
    private readonly Dictionary<int, ProcessWindow> _windows = new();
    private readonly ConcurrentQueue<string> _signatureQueue = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private (long, long, long) _prevSystem;
    private long _prevTicks;
    private DispatcherQueueTimer? _timer;
    private bool _refreshing, _signatureWorker;
    private string _sort = "Memory";
    private bool _desc = true;
    private List<Regex> _telemetryPatterns = new();
    private List<string> _telemetryWords = new();

    public ProcessesView()
    {
        InitializeComponent();
        InfoAdmin.IsOpen = !App.IsAdmin;
        try
        {
            var f = Context.Signatures;
            _telemetryPatterns = f.Executables.Select(Engine.Wildcard).ToList();
            _telemetryWords = f.StrongWords;
        }
        catch { /* no signatures: telemetry processes are not marked */ }
        Unloaded += (_, _) => Stop();
    }

    // ------------------------------------------------------------------ lifecycle
    public void Start()
    {
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(2);
            _timer.Tick += async (_, _) => await Refresh();
        }
        _timer.Start();
        _ = Refresh();
    }

    public void Stop() => _timer?.Stop();

    // ------------------------------------------------------------------ live refresh
    private async Task Refresh()
    {
        if (_refreshing || BtnPause.IsChecked == true) return;
        _refreshing = true;
        try
        {
            var known = new HashSet<(int, long)>(_items.Keys);
            var prev = _prevSystem;
            var data = await Task.Run(() =>
            {
                var samples = Processes.TakeSamples();
                var conns = Processes.Connections().GroupBy(c => c.Pid).ToDictionary(g => g.Key, g => g.Count());
                var sys = Processes.SystemUsage(ref prev);
                var fresh = samples.Where(m => !known.Contains(m.Key))
                                   .ToDictionary(m => m.Key, m => Processes.Info(m.Pid, m.Name));
                return (samples, conns, sys, fresh);
            });
            _prevSystem = prev;
            Apply(data.samples, data.conns, data.fresh, data.sys);
        }
        catch (Exception ex) { Subtitle.Text = T("Error while reading processes: {0}", ex.Message); }
        finally { _refreshing = false; }
    }

    private void Apply(List<Sample> samples, Dictionary<int, int> conns, Dictionary<(int, long), ProcessInfo> fresh,
                       (double Cpu, ulong RamUsed, ulong RamTotal) sys)
    {
        var now = _clock.Elapsed.Ticks;          // 100 ns
        var dt = _prevTicks == 0 ? 0 : now - _prevTicks;
        _prevTicks = now;
        var cores = Environment.ProcessorCount;
        var alive = new HashSet<(int, long)>();

        foreach (var m in samples)
        {
            alive.Add(m.Key);
            if (!_items.TryGetValue(m.Key, out var it))
            {
                it = new ProcessItem(m);
                _items[m.Key] = it;
                if (fresh.TryGetValue(m.Key, out var info))
                {
                    it.SetInfo(info);
                    it.Telemetry = IsTelemetry(m.Name);
                    if (info.Path is not null)
                    {
                        if (Processes.CachedSignature(info.Path, out var f)) it.SetSignature(f);
                        else _signatureQueue.Enqueue(info.Path);
                    }
                }
            }
            double cpu = 0;
            if (m.Pid != 0 && dt > 0 && _prevCpu.TryGetValue(m.Key, out var before))
                cpu = Math.Clamp(100.0 * (m.CpuTime - before) / (dt * (double)cores), 0, 100);
            _prevCpu[m.Key] = m.CpuTime;
            it.Update(m, cpu, m.Pid == 0 ? 0 : conns.GetValueOrDefault(m.Pid));
        }

        foreach (var k in _items.Keys.Where(k => !alive.Contains(k) && !_hidden.Contains(k)).ToList())
        {
            _items.Remove(k); _prevCpu.Remove(k);
        }

        NumProcesses.Text = samples.Count.ToString();
        TxtThreads.Text = T("Processes · {0:N0} threads · {1:N0} handles", samples.Sum(m => m.Threads), samples.Sum(m => m.Handles));
        NumCpu.Text = $"{sys.Cpu:0}%";
        NumRam.Text = $"{sys.RamUsed * 100.0 / Math.Max(1, sys.RamTotal):0}%";
        TxtRam.Text = T("Memory · {0} of {1}", Processes.Bytes((long)sys.RamUsed), Processes.Bytes((long)sys.RamTotal));
        NumSuspicious.Text = _items.Values.Count(i => i.Telemetry || i.Unsigned || i.InTemp || i.Hidden).ToString();

        ApplyFilter();
        ProcessSignatures();
    }

    private bool IsTelemetry(string name) =>
        _telemetryPatterns.Any(r => r.IsMatch(name))
        || _telemetryWords.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>Verifies signatures in the background, one path at a time, without blocking the UI.</summary>
    private void ProcessSignatures()
    {
        if (_signatureWorker || _signatureQueue.IsEmpty) return;
        _signatureWorker = true;
        Task.Run(() =>
        {
            while (_signatureQueue.TryDequeue(out var path))
            {
                var f = Processes.Signature(path);
                DispatcherQueue.TryEnqueue(() =>
                {
                    foreach (var it in _items.Values.Where(i => string.Equals(i.Info?.Path, path, StringComparison.OrdinalIgnoreCase)))
                        it.SetSignature(f);
                });
            }
            _signatureWorker = false;
        });
    }

    // ------------------------------------------------------------------ filter and sort
    private void ApplyFilter()
    {
        var q = Search.Text?.Trim() ?? "";
        IEnumerable<ProcessItem> rows = _items.Values;
        if (q.Length > 0) rows = rows.Where(i => i.Matches(q));
        rows = Filter.SelectedIndex switch
        {
            1 => rows.Where(i => i.Telemetry),
            2 => rows.Where(i => i.Unsigned),
            3 => rows.Where(i => i.Connections > 0),
            4 => rows.Where(i => i.InTemp || i.InProfile),
            5 => rows.Where(i => i.ElevatedVis == Visibility.Visible),
            6 => rows.Where(i => i.Info?.Protected == true),
            7 => rows.Where(i => i.Hidden),
            _ => rows
        };
        Func<ProcessItem, IComparable> key = _sort switch
        {
            "Name" => i => i.Name.ToLowerInvariant(),
            "Pid" => i => i.Pid,
            "Cpu" => i => i.Cpu,
            "Net" => i => i.Connections,
            "User" => i => i.User,
            "Signature" => i => i.Signature,
            "Path" => i => i.Path,
            _ => i => i.Memory
        };
        var order = (_desc ? rows.OrderByDescending(key) : rows.OrderBy(key)).ThenBy(i => i.Pid).ToList();
        Sync(order);
        Subtitle.Text = (BtnPause.IsChecked == true
            ? T("{0} of {1} processes · refreshed every 2 s (paused) · double-click to see details", order.Count, _items.Count)
            : T("{0} of {1} processes · refreshed every 2 s · double-click to see details", order.Count, _items.Count));
    }

    /// <summary>Brings the visible collection to the desired order with minimal moves (keeps selection and scroll).</summary>
    private void Sync(List<ProcessItem> desired)
    {
        var set = desired.ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; i--) if (!set.Contains(Rows[i])) Rows.RemoveAt(i);
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < Rows.Count && ReferenceEquals(Rows[i], desired[i])) continue;
            var j = Rows.IndexOf(desired[i]);
            if (j >= 0) Rows.Move(j, i); else Rows.Insert(i, desired[i]);
        }
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        var col = (string)((Button)sender).Tag;
        _desc = col == _sort ? !_desc : col is "Cpu" or "Memory" or "Net";
        _sort = col;
        ApplyFilter();
    }

    private void Search_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => ApplyFilter();
    private void Filter_SelectionChanged(object s, SelectionChangedEventArgs e) { if (ProcessList is not null) ApplyFilter(); }

    // ------------------------------------------------------------------ actions
    private ProcessItem? Selected => ProcessList.SelectedItem as ProcessItem;

    private void ProcessList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ProcessItem p) ProcessList.SelectedItem = p;
    }

    private void ProcessList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ProcessItem p) OpenDetail(p);
    }

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } p) OpenDetail(p);
    }

    public async Task OpenDetailPid(int pid)
    {
        for (var i = 0; i < 20 && !_items.Values.Any(x => x.Pid == pid); i++) { await Refresh(); await Task.Delay(250); }
        if (_items.Values.FirstOrDefault(x => x.Pid == pid) is { } p) { ProcessList.SelectedItem = p; OpenDetail(p); }
    }

    private void OpenDetail(ProcessItem p)
    {
        if (_windows.TryGetValue(p.Pid, out var w)) { w.Activate(); return; }
        var v = new ProcessWindow(p.Pid, p.Created, p.Name, p.Info, p.Signature, p.Telemetry, p.Hidden);
        _windows[p.Pid] = v;
        v.Closed += (_, _) => _windows.Remove(p.Pid);
        WindowOwner.Set(v, this);   // stays above the window that opened it
        v.Activate();
    }

    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (Selected?.Info?.Path is { } r && File.Exists(r)) Process.Start("explorer.exe", $"/select,\"{r}\"");
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (Selected?.Info?.Path is not { } r) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(r);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    private async void Terminate_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } p) return;
        if (await ProcessWindow.ConfirmAndTerminate(XamlRoot, p.Pid, p.Name, p.Info?.Path))
            await Refresh();
    }

    private async void Hidden_Click(object sender, RoutedEventArgs e) => await FindHidden();

    public async Task FindHidden()
    {
        if (!BtnHidden.IsEnabled) return;
        BtnHidden.IsEnabled = false;
        var sw = Stopwatch.StartNew();
        HiddenProgress.Visibility = Visibility.Visible; HiddenProgress.Value = 0;
        try
        {
            var prog = new Progress<int>(v => HiddenProgress.Value = v);
            var res = await Task.Run(() => Processes.FindHidden(prog));
            if (res.Count == 0)
            {
                Info(InfoBarSeverity.Success, T("No hidden processes were found ({0:0.0} s)", sw.Elapsed.TotalSeconds),
                     T("All live processes appear in the kernel list. This test detects user-mode hiding; a kernel rootkit could evade it. For a full check run «Microsoft Defender Offline» (Windows Security > Virus & threat protection > Scan options).")
                     + (App.IsAdmin ? "" : "\n" + T("Without administrator only your user's processes could be tested: open the app as administrator to also cover the system ones.")));
            }
            else
            {
                foreach (var (pid, path) in res)
                {
                    var m = new Sample { Pid = pid, Name = path is null ? $"PID {pid}" : Path.GetFileName(path), Created = -pid };
                    var it = new ProcessItem(m) { Hidden = true };
                    it.SetInfo(new ProcessInfo { Path = path });
                    _items[m.Key] = it; _hidden.Add(m.Key);
                    if (path is not null) _signatureQueue.Enqueue(path);
                }
                Info(InfoBarSeverity.Error, Plural(res.Count, "{0} hidden process detected", "{0} hidden processes detected"),
                     T("There are live processes that do NOT appear in the system list: it is a typical malware technique. Review them («Hidden» filter), do not run them again and scan the computer with Microsoft Defender Offline.") + "\n"
                     + string.Join("\n", res.Select(r => $"PID {r.Pid}: {r.Path ?? T("(path not available)")}")));
                Filter.SelectedIndex = 7;
                ApplyFilter(); ProcessSignatures();
            }
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error in the search"), ex.Message); }
        finally { BtnHidden.IsEnabled = true; HiddenProgress.Visibility = Visibility.Collapsed; }
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoHidden.Severity = s; InfoHidden.Title = t; InfoHidden.Message = m; InfoHidden.IsOpen = true;
    }
}
