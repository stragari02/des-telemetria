using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DesTelemetria;

/// <summary>
/// A palette of the app. Only the base colors are defined; control states, surfaces and borders
/// are derived in <see cref="Theme"/> so that all themes are consistent.
/// All are dark: light text on a dark background keeps the contrast in any view.
/// Name, inspiration and description are English and translated when read.
/// </summary>
internal sealed record Palette(
    string Id, string NameKey, string InspirationKey, string DescriptionKey,
    Color[] Samples,                     // the colors of the image, as they are
    Color[] Background,                  // 4 stops of the window gradient (glow → night)
    Color Text, Color TextSec, Color TextTer, Color TextOff,
    Color Accent, Color OnAccent, Color AccentText,
    Color Card, Color Border, Color Surface,
    Color[] Loading, Color[] Logo, Color Halo)
{
    public string Name => T(NameKey);
    public string Inspiration => T(InspirationKey);
    public string Description => T(DescriptionKey);
}

/// <summary>
/// App themes with LIVE switching: the theme brushes (App.xaml › ThemeDictionaries) are objects shared
/// by all views; changing their color updates every window instantly, without restarting.
/// The choice is saved in data/settings.json.
/// </summary>
internal static class Theme
{
    private static Color H(string hex)
    {
        hex = hex.TrimStart('#');
        return Color.FromArgb(0xFF, Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
    }
    private static Color[] Hs(params string[] h) => h.Select(H).ToArray();
    private static Color A(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
    private static Color Mix(Color a, Color b, double t) => Color.FromArgb(0xFF,
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    public static IReadOnlyList<Palette> All { get; } = new[]
    {
        // Default theme: a cyan heads-up display over deep space.
        new Palette("hud", "Neon HUD", "«heads-up display» palette",
            "Cyan light over deep space navy: the glowing lines of a cockpit display seen through glass.",
            Hs("#00E5FF", "#5CF2FF", "#1B6E8C", "#0B2A40", "#02060D"),
            Hs("#0B2338", "#071A2C", "#04101F", "#02070F"),
            H("#E6F7FF"), H("#A6CEDD"), H("#6E98AC"), H("#3F5A6B"),
            H("#00E5FF"), H("#021018"), H("#5CF2FF"),
            H("#0B2A40"), H("#00E5FF"), H("#061726"),
            Hs("#0E6F8A", "#0B2A40", "#04101F", "#02070F"), Hs("#5CF2FF", "#00E5FF", "#1B6E8C"), H("#00E5FF")),

        new Palette("moon", "Plum Moon", "«Moon» palette",
            "Moon pink and lavender over a violet night: the pale glow of the moon among plum clouds.",
            Hs("#F5D5E0", "#6667AB", "#7B337E", "#420D4B", "#210635"),
            Hs("#332558", "#2E0F4A", "#250839", "#210635"),
            H("#F5D5E0"), H("#CDB9D8"), H("#A08FBA"), H("#6E5F86"),
            H("#F5D5E0"), H("#210635"), H("#B9BAEB"),
            H("#420D4B"), H("#6667AB"), H("#2A0A3F"),
            Hs("#6667AB", "#7B337E", "#420D4B", "#210635"), Hs("#6667AB", "#7B337E", "#420D4B"), H("#F5D5E0")),

        new Palette("fjord", "Fjord Mist", "«Mindazzle» palette",
            "Steel, slate and icy water: the grey mist rising over a fjord at dawn.",
            Hs("#5B646B", "#ABAFB5", "#677E8A", "#2C4A52", "#122E34", "#0E1D21"),
            Hs("#22414A", "#183439", "#122A30", "#0E1D21"),
            H("#E6E9EC"), H("#B9BEC4"), H("#8796A0"), H("#566269"),
            H("#ABAFB5"), H("#0E1D21"), H("#A9C3CF"),
            H("#2C4A52"), H("#677E8A"), H("#13282D"),
            Hs("#677E8A", "#2C4A52", "#122E34", "#0E1D21"), Hs("#ABAFB5", "#677E8A", "#2C4A52"), H("#ABAFB5")),

        new Palette("amber", "Amber Sprout", "golden leaf image",
            "A golden leaf sprouting in deep jade waters, with sage and moss around it.",
            Hs("#DAA112", "#809276", "#666E51", "#10383A", "#768886"),
            Hs("#1D5558", "#154245", "#10383A", "#0A2628"),
            H("#F1ECDA"), H("#C6D0BB"), H("#97A694"), H("#5F6F63"),
            H("#DAA112"), H("#10383A"), H("#EBC04A"),
            H("#2C5151"), H("#809276"), H("#0F3436"),
            Hs("#2A6467", "#154245", "#10383A", "#0A2628"), Hs("#EBC04A", "#DAA112", "#666E51"), H("#DAA112")),

        new Palette("crane", "Paper Crane", "origami cranes image",
            "Paper cranes under a sand moon, on an indigo night of folds and mountains.",
            Hs("#071739", "#4B6382", "#A4B5C4", "#CDD5DB", "#A68868", "#E3C39D"),
            Hs("#2B4469", "#162B52", "#0D1F45", "#071739"),
            H("#DDE3E8"), H("#A4B5C4"), H("#8296AB"), H("#4E6585"),
            H("#E3C39D"), H("#071739"), H("#E3C39D"),
            H("#4B6382"), H("#A4B5C4"), H("#0E2149"),
            Hs("#5B708B", "#4B6382", "#1A2F57", "#071739"), Hs("#E3C39D", "#A68868", "#4B6382"), H("#E3C39D")),
    };

    /// <summary>Theme ids of the Spanish version (settings saved before the change).</summary>
    public static string MapOldId(string id) => id switch { "luna" => "moon", "fiordo" => "fjord", "ambar" => "amber", "grulla" => "crane", _ => id };

    public static Palette Current { get; private set; } = All[0];
    public static event Action<Palette>? Changed;

    // ------------------------------------------------------------------ glass
    /// <summary>Whether Windows can draw acrylic behind the window (Windows 10 1809+ with transparency effects).</summary>
    public static bool GlassSupported
    {
        get { try { return Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported(); } catch { return false; } }
    }

    /// <summary>
    /// Glass: the desktop shows through, blurred (acrylic), tinted with a translucent version of the theme
    /// background. On by default; saved in data/settings.json ("Glass": "on" | "off").
    /// </summary>
    public static bool Glass { get; private set; } = true;
    public static event Action<bool>? GlassChanged;

    public static void SetGlass(bool on)
    {
        if (on == Glass) return;
        Glass = on;
        foreach (var w in Alive()) Backdrop(w);
        Settings.Set("Glass", on ? "on" : "off");
        GlassChanged?.Invoke(on);
    }

    private static void Backdrop(Window w)
    {
        var glass = Glass && GlassSupported;
        try { w.SystemBackdrop = glass ? new DesktopAcrylicBackdrop() : null; }
        catch { glass = false; w.SystemBackdrop = null; }
        if (w.Content is Panel root) root.Background = (Brush)Application.Current.Resources[glass ? "ThemeGlassBrush" : "ThemeBackgroundBrush"];
    }

    private static readonly List<WeakReference<Window>> _windows = new();

    /// <summary>Loads the saved theme and applies it. Call at startup, before creating windows.</summary>
    public static void Initialize()
    {
        if (Settings.Get("Theme") is { } id)
            Current = All.FirstOrDefault(p => p.Id == MapOldId(id)) ?? All[0];
        Glass = Settings.Get("Glass") != "off";
        ApplyResources(Current);
        SystemAccent(Current);
        _initial = Current;
    }

    /// <summary>«System» accent shades of a palette (those WinUI copies when creating many controls).</summary>
    private static Dictionary<string, Color> Accents(Palette p) => new()
    {
        ["SystemAccentColor"] = Mix(p.Accent, p.Card, 0.35),
        ["SystemAccentColorLight1"] = Mix(p.Accent, p.Card, 0.15),
        ["SystemAccentColorLight2"] = p.Accent,
        ["SystemAccentColorLight3"] = Mix(p.Accent, Microsoft.UI.Colors.White, 0.5),
        ["SystemAccentColorDark1"] = p.Card,
        ["SystemAccentColorDark2"] = p.Background[2],
        ["SystemAccentColorDark3"] = p.Background[3],
    };

    private static void SystemAccent(Palette p)
    {
        var r = Application.Current.Resources;
        foreach (var (k, c) in Accents(p)) r[k] = c;
    }

    // Brushes of the WinUI controls (accent button, checkboxes, toggles, bars…) that were created by
    // COPYING the accent color at load: they are not the shared theme brushes, so they are found by
    // their color (that of the startup theme) and recolored keeping their transparency.
    private static Palette _initial = All[0];
    private static List<(SolidColorBrush Brush, string Role)>? _accentCopies;

    /// <summary>
    /// Keys of the WinUI resources that copy the accent color at load (measured in WinUI 2.7).
    /// They are requested ONE by ONE: enumerating whole dictionaries forced WinUI to create thousands of styles
    /// and templates, and the first theme change took about 7 s; this way it takes milliseconds.
    /// </summary>
    private static readonly string[] AccentKeys =
    {
        "AccentAAFillColorDefaultBrush", "AccentAAFillColorSecondaryBrush", "AccentAAFillColorTertiaryBrush",
        "AccentFillColorDefaultBrush", "AccentFillColorSecondaryBrush", "AccentFillColorTertiaryBrush", "AccentFillColorSelectedTextBackgroundBrush",
        "AccentTextFillColorPrimaryBrush", "AccentTextFillColorSecondaryBrush", "AccentTextFillColorTertiaryBrush",
        "ContentDialogBorderThemeBrush", "HyperlinkForeground", "PivotHeaderItemFocusPipeFill", "SliderThumbBorderBrush",
        "ListBoxItemBackgroundSelected", "ListBoxItemBackgroundSelectedPointerOver", "ListBoxItemBackgroundSelectedPressed",
        "SwipeItemPostThresholdExecuteBackground", "SystemFillColorAttentionBrush", "TopNavigationViewItemRevealBackgroundFocused",
        "SystemControlBackgroundAccentRevealBorderBrush", "SystemControlHighlightAccent2RevealBackgroundBrush",
        "SystemControlHighlightAccent3RevealAccent2BackgroundBrush", "SystemControlHighlightAccent3RevealBackgroundBrush",
        "SystemControlHighlightAccentRevealBackgroundBrush", "SystemControlHighlightAccentRevealBorderBrush",
        "SystemControlHighlightListAccentMediumLowBrush", "SystemControlHighlightListAccentVeryHighBrush",
        // Other common ones in controls (ignored if they do not exist or do not have the accent color)
        "SystemControlHighlightAccentBrush", "SystemControlForegroundAccentBrush", "SystemControlBackgroundAccentBrush",
        "SystemAccentColorBrush", "AccentButtonBackground", "AccentButtonBackgroundPointerOver", "AccentButtonBackgroundPressed",
    };

    private static void CaptureAccentCopies()
    {
        if (_accentCopies is not null) return;
        var copies = new List<(SolidColorBrush Brush, string Role)>();
        _accentCopies = copies;
        var roles = Accents(_initial).Where(kv => !kv.Key.Contains("Dark"))   // the dark ones could match backgrounds
                                     .GroupBy(kv => (kv.Value.R, kv.Value.G, kv.Value.B)).ToDictionary(g => g.Key, g => g.First().Key);
        var own = ((ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Default"]).Values.OfType<SolidColorBrush>().ToHashSet();
        var seen = new HashSet<SolidColorBrush>();
        void Walk(ResourceDictionary d, int level)
        {
            if (level > 6) return;
            foreach (var k in AccentKeys)
                if (d.TryGetValue(k, out var o) && o is SolidColorBrush b && !own.Contains(b) && seen.Add(b)
                    && roles.TryGetValue((b.Color.R, b.Color.G, b.Color.B), out var role))
                    copies.Add((b, role));
            foreach (var t in d.ThemeDictionaries.Values.OfType<ResourceDictionary>()) Walk(t, level + 1);
            foreach (var m in d.MergedDictionaries) Walk(m, level + 1);
        }
        foreach (var m in Application.Current.Resources.MergedDictionaries) Walk(m, 0);
    }

    /// <summary>Switches theme live (all open windows) and saves it.</summary>
    public static void Change(Palette p)
    {
        CaptureAccentCopies();
        Current = p;
        ApplyResources(p);
        SystemAccent(p);
        var accents = Accents(p);
        foreach (var (b, role) in _accentCopies!) { var c = accents[role]; b.Color = Color.FromArgb(b.Color.A, c.R, c.G, c.B); }
        foreach (var w in Alive()) TitleBar(w);
        Settings.Set("Theme", p.Id);
        Changed?.Invoke(p);
    }

    /// <summary>Theme background and matching title bar buttons. Call when creating each window.</summary>
    public static void Apply(Window w)
    {
        // No Mica: it would take the desktop color and not the theme's. Acrylic (glass) is tinted with the theme.
        Backdrop(w);
        TitleBar(w);
        lock (_windows) _windows.Add(new WeakReference<Window>(w));
        w.Closed += (_, _) => { lock (_windows) _windows.RemoveAll(x => !x.TryGetTarget(out var v) || v == w); };
    }

    private static List<Window> Alive()
    {
        lock (_windows) return _windows.Select(x => x.TryGetTarget(out var v) ? v : null).OfType<Window>().ToList();
    }

    private static void TitleBar(Window w)
    {
        var p = Current;
        var tb = w.AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        tb.ButtonForegroundColor = p.Text;
        tb.ButtonInactiveForegroundColor = p.TextTer;
        tb.ButtonHoverBackgroundColor = A(p.Border, 0x40);
        tb.ButtonHoverForegroundColor = p.Text;
        tb.ButtonPressedBackgroundColor = A(p.Card, 0x99);
        tb.ButtonPressedForegroundColor = p.Text;
    }

    // ------------------------------------------------------------------ theme brushes
    private static void ApplyResources(Palette p)
    {
        var d = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Default"];
        void S(string key, Color c) { if (d.TryGetValue(key, out var o) && o is SolidColorBrush b) b.Color = c; }
        var night = p.Background[3];

        S("TextFillColorPrimaryBrush", p.Text);
        S("TextFillColorSecondaryBrush", p.TextSec);
        S("TextFillColorTertiaryBrush", p.TextTer);
        S("TextFillColorDisabledBrush", p.TextOff);
        S("AccentTextFillColorPrimaryBrush", p.AccentText);
        S("AccentTextFillColorSecondaryBrush", Mix(p.AccentText, Microsoft.UI.Colors.White, 0.2));
        S("AccentTextFillColorTertiaryBrush", Mix(p.AccentText, night, 0.15));

        S("AccentFillColorDefaultBrush", p.Accent);
        S("AccentFillColorSecondaryBrush", Mix(p.Accent, night, 0.1));
        S("AccentFillColorTertiaryBrush", Mix(p.Accent, night, 0.2));
        S("AccentFillColorDisabledBrush", A(p.Accent, 0x33));
        S("TextOnAccentFillColorPrimaryBrush", p.OnAccent);
        S("TextOnAccentFillColorSecondaryBrush", Mix(p.OnAccent, p.Accent, 0.25));
        S("TextOnAccentFillColorDisabledBrush", A(p.TextSec, 0x99));

        S("ControlFillColorDefaultBrush", A(p.Text, 0x1A));
        S("ControlFillColorSecondaryBrush", A(p.Text, 0x26));
        S("ControlFillColorTertiaryBrush", A(p.Text, 0x10));
        S("ControlFillColorDisabledBrush", A(p.Text, 0x0A));
        S("ControlFillColorInputActiveBrush", A(night, 0xCC));
        S("SubtleFillColorSecondaryBrush", A(p.Text, 0x1A));
        S("SubtleFillColorTertiaryBrush", A(p.Text, 0x12));
        S("ControlStrokeColorDefaultBrush", A(p.Text, 0x2E));
        S("ControlStrokeColorSecondaryBrush", A(p.Text, 0x40));
        S("DividerStrokeColorDefaultBrush", A(p.Text, 0x26));

        S("CardBackgroundFillColorDefaultBrush", A(p.Card, 0x8C));
        S("CardBackgroundFillColorSecondaryBrush", A(p.Card, 0x66));
        S("CardStrokeColorDefaultBrush", A(p.Border, 0x47));
        S("LayerFillColorDefaultBrush", A(p.Card, 0x66));
        S("LayerFillColorAltBrush", A(p.Card, 0x80));

        var sup3 = Mix(p.Surface, p.Card, 0.3);
        S("SolidBackgroundFillColorBaseBrush", p.Surface);
        S("SolidBackgroundFillColorSecondaryBrush", night);
        S("SolidBackgroundFillColorTertiaryBrush", sup3);
        S("SolidBackgroundFillColorQuarternaryBrush", Mix(p.Surface, p.Card, 0.5));
        S("AcrylicInAppFillColorDefaultBrush", A(p.Surface, 0xF5));
        S("AcrylicBackgroundFillColorDefaultBrush", A(p.Surface, 0xF5));
        S("ContentDialogBackground", p.Surface);
        S("ContentDialogTopOverlay", sup3);
        S("ContentDialogBorderBrush", A(p.Border, 0x59));
        S("SmokeFillColorDefaultBrush", A(Mix(night, Microsoft.UI.Colors.Black, 0.5), 0xB3));

        S("SystemFillColorAttentionBackgroundBrush", A(p.Border, 0x26));
        S("SystemFillColorNeutralBackgroundBrush", A(p.Text, 0x14));
        S("SystemFillColorSolidNeutralBackgroundBrush", sup3);
        S("InfoBarInformationalSeverityBackgroundBrush", A(p.Border, 0x26));
        S("NavigationViewExpandedPaneBackground", A(night, 0x66));
        S("NavigationViewDefaultPaneBackground", A(night, 0x66));
        S("NavigationViewTopPaneBackground", A(night, 0x66));
        S("NavigationViewContentGridBorderBrush", A(p.Border, 0x30));

        // Gradients (shared objects: recoloring them updates every window)
        void G(string key, params Color[] stops)
        {
            if (Application.Current.Resources[key] is LinearGradientBrush g)
                for (var i = 0; i < g.GradientStops.Count && i < stops.Length; i++) g.GradientStops[i].Color = stops[i];
        }
        G("ThemeBackgroundBrush", p.Background);
        // Glass: the same gradient, translucent, over the acrylic (more transparent where the glow is).
        G("ThemeGlassBrush", A(p.Background[0], 0x66), A(p.Background[1], 0x80), A(p.Background[2], 0x99), A(p.Background[3], 0xB3));
        // HUD: luminous edge of cards (bright corner fading along the border) and the line under the title bar.
        G("HudStrokeBrush", A(p.Accent, 0xCC), A(p.Border, 0x40), A(p.Border, 0x26), A(p.Accent, 0x8C));
        G("HudLineBrush", A(p.Accent, 0x00), A(p.Accent, 0xB3), A(p.Accent, 0x00));
        G("HudTileBrush", A(p.Accent, 0x40), A(p.Accent, 0x14));
        S("HudBracketBrush", p.Accent);
    }

    /// <summary>Solid brush with a palette color (for the theme previews).</summary>
    public static SolidColorBrush Brush(Color c, byte? alpha = null) => new(alpha is { } a ? A(c, a) : c);
    public static Color WithAlpha(Color c, byte alpha) => A(c, alpha);
    public static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
