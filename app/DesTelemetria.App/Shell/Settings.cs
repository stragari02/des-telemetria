using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesTelemetria;

/// <summary>
/// App settings saved in data/settings.json (local, excluded from git): theme and language.
/// The PowerShell scripts read the language from the same file.
/// </summary>
internal static class Settings
{
    public static string FilePath => Path.Combine(Context.Data, "settings.json");

    private static JsonObject Read()
    {
        try { return File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? new() : new(); }
        catch { return new(); }
    }

    public static string? Get(string key) => Read()[key]?.GetValue<string>();

    public static void Set(string key, string value)
    {
        try
        {
            var o = Read();
            o[key] = value;
            Directory.CreateDirectory(Context.Data);
            File.WriteAllText(FilePath, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* settings are optional */ }
    }
}
