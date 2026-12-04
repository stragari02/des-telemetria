using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesTelemetria.Core;

public enum Status { OK, EXPOSED, REVIEW, NA, ERROR }

/// <summary>Texts of a control in another language (catalog.json › Translations › "es").</summary>
public sealed class ControlText
{
    public string? Title { get; set; }
    public string? Why { get; set; }
    public string? Note { get; set; }
}

/// <summary>A catalog control (same schema as the catalog.json used by the scripts).</summary>
public sealed class Control
{
    public string Id { get; set; } = "";
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Low · Medium · High</summary>
    public string Severity { get; set; } = "Low";
    /// <summary>Recommended · Aggressive · Manual</summary>
    public string Level { get; set; } = "Recommended";
    /// <summary>Reg · Service · Task · Env · Firewall · FirewallProgram · EventLog · Startup · Text · Manual</summary>
    public string Type { get; set; } = "Manual";
    public string Why { get; set; } = "";
    public string? Note { get; set; }
    public string? RequiresPath { get; set; }
    public bool? Admin { get; set; }

    // Reg
    public string? Path { get; set; }
    public string? Name { get; set; }
    public JsonElement? Value { get; set; }
    public string? ValueKind { get; set; }
    // Service
    public string? Service { get; set; }
    public string? StartType { get; set; }
    // Task
    public string? Task { get; set; }
    // Env
    public string? Variable { get; set; }
    // Firewall
    public string? Rule { get; set; }
    public string? FirewallService { get; set; }
    // EventLog
    public string? Log { get; set; }
    // Text
    public string? File { get; set; }
    public string? Key { get; set; }
    // FirewallProgram
    public string? Program { get; set; }
    // Startup (Path/Name = StartupApproved key and value name)
    public string? Command { get; set; }
    // Scanner metadata
    public string? Source { get; set; }
    public bool? New { get; set; }

    /// <summary>Texts in other languages, by language code.</summary>
    public Dictionary<string, ControlText>? Translations { get; set; }

    [JsonIgnore]
    public string ValueText => Value is { } v
        ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()
        : "";

    [JsonIgnore]
    public bool RequiresAdmin => Admin ?? Type switch
    {
        "Reg" or "Startup" => Path?.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) == true,
        "Service" or "Task" or "Firewall" or "FirewallProgram" or "EventLog" => true,
        _ => false
    };

    [JsonIgnore]
    public bool IsManual => Type == "Manual" || Level == "Manual";

    [JsonIgnore]
    public bool IsSystem => Category.StartsWith("Windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Fills Title/Why/Note in English and in every other language (for controls that are saved,
    /// like the scan results), so they read well after switching language.
    /// </summary>
    public Control WithTexts(Func<Lang.Translator, (string Title, string Why, string? Note)> make) =>
        WithTexts((t, _) => make(t));

    /// <summary>Same, also receiving the language code (for texts that come translated from data files).</summary>
    public Control WithTexts(Func<Lang.Translator, string, (string Title, string Why, string? Note)> make)
    {
        var en = make(Lang.For(Lang.Default), Lang.Default);
        (Title, Why, Note) = (en.Title, en.Why, en.Note);
        foreach (var code in Lang.OtherCodes)
        {
            var t = make(Lang.For(code), code);
            (Translations ??= new())[code] = new ControlText { Title = t.Title, Why = t.Why, Note = t.Note };
        }
        return this;
    }

    /// <summary>Copy of the control with the texts of the current language.</summary>
    public Control Localized()
    {
        if (Translations is null || !Translations.TryGetValue(Lang.Code, out var t)) return this;
        var c = (Control)MemberwiseClone();
        if (!string.IsNullOrEmpty(t.Title)) c.Title = t.Title;
        if (!string.IsNullOrEmpty(t.Why)) c.Why = t.Why;
        if (!string.IsNullOrEmpty(t.Note)) c.Note = t.Note;
        return c;
    }
}

public sealed record StatusResult(Status Status, string Current, string Expected);

public sealed class CatalogFile
{
    public DateTime? Date { get; set; }
    public List<Control> Controls { get; set; } = new();
    /// <summary>Controls added only when their software is detected on the computer (dynamic catalog).</summary>
    public List<Rule>? Rules { get; set; }

    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static CatalogFile Read(string path) =>
        JsonSerializer.Deserialize<CatalogFile>(System.IO.File.ReadAllText(path), Options)
        ?? throw new InvalidDataException(path + " is empty");

    /// <summary>Fixed controls + those of the rules whose software is on this computer, in the current language.</summary>
    public static List<Control> Load(string path)
    {
        var c = Read(path);
        var all = new List<Control>(c.Controls);
        var seen = all.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        all.AddRange(Core.Rules.Expand(c.Rules).Where(x => seen.Add(x.Id)));
        return all.Select(x => x.Localized()).ToList();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, JsonSerializer.Serialize(this, Options), new System.Text.UTF8Encoding(false));
    }
}
