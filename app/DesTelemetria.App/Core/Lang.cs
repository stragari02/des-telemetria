using System.Globalization;
using System.Text.Json;

namespace DesTelemetria.Core;

/// <summary>
/// Interface language. The English text is the key: <c>T("Scan")</c> returns the translation for the current
/// language, or the English text itself when there is none. Translations live in lang/&lt;code&gt;/*.json
/// (flat objects { "English text": "translation" }) and are shared with the PowerShell scripts.
/// Texts with values use numbered placeholders: <c>T("{0} files", n)</c>.
/// </summary>
public static class Lang
{
    public sealed record Language(string Code, string Name, string NativeName);

    /// <summary>English is the default and the language of the code.</summary>
    public static IReadOnlyList<Language> Available { get; } = new[]
    {
        new Language("en", "English", "English"),
        new Language("es", "Spanish", "Español"),
    };

    public const string Default = "en";

    public static string Code { get; private set; } = Default;
    public static event Action? Changed;

    private static string? _dir;
    private static Dictionary<string, string> _map = new(StringComparer.Ordinal);

    /// <summary>Loads the language at startup (no <see cref="Changed"/> event). <paramref name="root"/> is the repository folder.</summary>
    public static void Init(string root, string? code)
    {
        _dir = Path.Combine(root, "lang");
        Load(code);
    }

    /// <summary>Switches language and notifies the interface.</summary>
    public static void Set(string code)
    {
        if (string.Equals(code, Code, StringComparison.OrdinalIgnoreCase)) return;
        Load(code);
        Changed?.Invoke();
    }

    private static void Load(string? code)
    {
        Code = Available.FirstOrDefault(l => l.Code.Equals(code, StringComparison.OrdinalIgnoreCase))?.Code ?? Default;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var dir = _dir is null ? null : Path.Combine(_dir, Code);
        if (Code != Default && dir is not null && Directory.Exists(dir))
            foreach (var f in Directory.GetFiles(dir, "*.json").OrderBy(x => x, StringComparer.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    foreach (var p in doc.RootElement.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } s && !p.Name.StartsWith('_'))
                            map[p.Name] = s;
                }
                catch { /* a broken file only loses its own texts */ }
            }
        _map = map;
    }

    /// <summary>Translation of an English text (or the text itself).</summary>
    public static string T(string english) => _map.TryGetValue(english, out var s) ? s : english;

    /// <summary>Translation with values: <c>T("{0} of {1}", a, b)</c>.</summary>
    public static string T(string english, params object?[] args)
    {
        try { return string.Format(CultureInfo.CurrentCulture, T(english), args); }
        catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, english, args); }
    }

    /// <summary>Singular or plural form: <c>Plural(n, "{0} file", "{0} files")</c>.</summary>
    public static string Plural(long n, string one, string many) => T(n == 1 ? one : many, n);

    /// <summary>Whether a translation exists (the tests use it to find texts with no translation).</summary>
    public static bool Has(string english) => Code == Default || _map.ContainsKey(english);

    // ------------------------------------------------------------------ texts in a given language
    /// <summary>Translates into a fixed language, whatever the current one is.</summary>
    public delegate string Translator(string english, params object?[] args);

    private static readonly Dictionary<string, Dictionary<string, string>> _others = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Translator for one language. Used for texts that are SAVED (e.g. scan results), so they are
    /// stored in every language and still read well after switching language.
    /// </summary>
    public static Translator For(string code)
    {
        Dictionary<string, string> map;
        if (code.Equals(Default, StringComparison.OrdinalIgnoreCase)) map = new();
        else if (code.Equals(Code, StringComparison.OrdinalIgnoreCase)) map = _map;
        else lock (_others)
            {
                if (!_others.TryGetValue(code, out map!))
                {
                    var saved = (Code, _map);
                    Load(code);
                    _others[code] = map = _map;
                    (Code, _map) = saved;
                }
            }
        return (english, args) =>
        {
            var s = map.TryGetValue(english, out var x) ? x : english;
            if (args.Length == 0) return s;
            try { return string.Format(CultureInfo.CurrentCulture, s, args); }
            catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, english, args); }
        };
    }

    /// <summary>Codes of the languages other than English.</summary>
    public static IEnumerable<string> OtherCodes => Available.Where(l => l.Code != Default).Select(l => l.Code);
}
