using System.Collections.Concurrent;
using System.Diagnostics;
using DesTelemetria.Core;

namespace DesTelemetria;

/// <summary>
/// Loading of resources and objects during the loading screen: catalog, signatures, backups,
/// engines (JIT and WMI warm-up) and the state of each tool. EVERYTHING is started in
/// parallel (they are independent) and the bar moves forward as each part finishes.
/// What does not finish within <see cref="Limit"/> keeps going in the background and the home page waits
/// for that same task (it does not repeat it): the preload never delays the app more than that limit.
/// </summary>
public static class Preload
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Card summaries started during loading (id → task). The home page waits for the running task
    /// instead of repeating the computation, even if it did not finish within the limit.
    /// </summary>
    public static ConcurrentDictionary<string, Task<Summary>> Summaries { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Times per part, for diagnostics (also in data/startup.log).</summary>
    public static ConcurrentQueue<(string Part, long Ms)> Times { get; } = new();

    public static async Task Run(Action<string, double, string> status)
    {
        var total = Stopwatch.StartNew();
        var parts = new List<(string Name, Task Task)>
        {
            (T("control catalog"), Measure("control catalog", () => _ = Context.Catalog)),
            (T("scanner signatures"), Measure("scanner signatures", () => _ = Context.Signatures)),
            (T("backups and sessions"), Measure("backups and sessions", () => { _ = Context.Backups; _ = Sessions.List(); })),
            (T("engines (registry, WMI, firewall)"), Measure("engines (registry, WMI, firewall)", WarmUpEngines)),
        };
        foreach (var h in Tools.All.Where(h => h.Summary is not null))
        {
            var task = Task.Run(() => { var sw = Stopwatch.StartNew(); var r = h.Summary!(); Times.Enqueue(("state: " + h.Key, sw.ElapsedMilliseconds)); return r; });
            Summaries[h.Id] = task;
            parts.Add((T("state of {0}", h.Name), task));
        }

        // Progress: each part that finishes moves the bar forward and is named in the status.
        var pending = parts.ToList();
        var limit = Task.Delay(Limit);
        status(T("Loading resources and objects…"), 0, T("{0} of {1}", 0, parts.Count));
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending.Select(p => p.Task).Append(limit));
            if (done == limit) break;
            var p = pending.First(x => x.Task == done);
            pending.Remove(p);
            var ready = parts.Count - pending.Count;
            status(pending.Count > 0 ? T("Ready: {0}", p.Name) : T("Everything loaded"), 100.0 * ready / parts.Count, T("{0} of {1}", ready, parts.Count));
        }
        Times.Enqueue(("TOTAL preload (in parallel)", total.ElapsedMilliseconds));
        status(pending.Count > 0 ? T("Opening ({0} still in the background)…", pending.Count) : T("Opening…"), 100, "");
        Log();
    }

    private static Task Measure(string name, Action action) => Task.Run(() =>
    {
        var sw = Stopwatch.StartNew();
        try { action(); } catch { /* a part of the preload never prevents starting */ }
        Times.Enqueue((name, sw.ElapsedMilliseconds));
    });

    /// <summary>First call to WMI, firewall COM and registry: they are the slowest when cold.</summary>
    private static void WarmUpEngines()
    {
        try
        {
            using var s = new System.Management.ManagementObjectSearcher("SELECT Caption FROM Win32_OperatingSystem");
            foreach (var _ in s.Get()) { }
        }
        catch { }
        try { new Engine().PrepareSnapshot(); } catch { }
        _ = PcCleanup.Categories();
        _ = Processes.Bytes(0);
    }

    private static void Log()
    {
        try
        {
            Directory.CreateDirectory(Context.Data);
            var ready = Summaries.Values.Count(t => t.IsCompletedSuccessfully);
            File.WriteAllLines(Path.Combine(Context.Data, "startup.log"),
                Times.Select(t => $"{t.Ms,7} ms  {t.Part}")
                     .Prepend($"Startup {DateTime.Now:yyyy-MM-dd HH:mm:ss} · admin={App.IsAdmin} · language={Lang.Code} · summaries ready when opening {ready}/{Summaries.Count}"));
        }
        catch { }
    }
}
