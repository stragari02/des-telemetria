using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace DesTelemetria.Core;

/// <summary>
/// Persistent cache of a value computed per file (e.g. "has GPS", folder size).
/// An entry is valid while the file keeps its modification date and size, so
/// repeated analyses only process what changed. Saved in data/ (excluded from git).
/// Thread-safe.
/// </summary>
public sealed class FileCache<T>
{
    private sealed record Entry(long Stamp, long Size, T Value);
    private readonly string _path;
    private readonly ConcurrentDictionary<string, Entry> _data;
    private bool _changed;

    private FileCache(string path, ConcurrentDictionary<string, Entry> data) { _path = path; _data = data; }

    public static FileCache<T> Load(string fileName)
    {
        var path = Path.Combine(Context.Data, fileName);
        var data = new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path)) is { } d)
                foreach (var (k, v) in d) data[k] = v;
        }
        catch { /* damaged cache: rebuilt */ }
        return new FileCache<T>(path, data);
    }

    private static (long Stamp, long Size) Fingerprint(string path)
    {
        var fi = new FileInfo(path);
        if (fi.Exists) return (fi.LastWriteTimeUtc.Ticks, fi.Length);
        var di = new DirectoryInfo(path);
        return di.Exists ? (di.LastWriteTimeUtc.Ticks, -1) : (0, 0);
    }

    public bool TryGet(string path, out T value)
    {
        value = default!;
        if (!_data.TryGetValue(path, out var e)) return false;
        var (m, t) = Fingerprint(path);
        if (e.Stamp != m || e.Size != t) return false;
        value = e.Value;
        return true;
    }

    public void Set(string path, T value)
    {
        var (m, t) = Fingerprint(path);
        _data[path] = new Entry(m, t, value);
        _changed = true;
    }

    /// <summary>Saves only the entries in <paramref name="current"/> (when given), so the cache does not grow without limit.</summary>
    public void Save(IEnumerable<string>? current = null)
    {
        if (!_changed && current is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var keep = current is null ? _data.ToDictionary(kv => kv.Key, kv => kv.Value)
                : current.Where(_data.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(k => k, k => _data[k]);
            File.WriteAllText(_path, JsonSerializer.Serialize(keep), new UTF8Encoding(false));
            _changed = false;
        }
        catch { /* the cache is optional */ }
    }
}
