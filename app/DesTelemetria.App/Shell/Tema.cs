using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DesTelemetria;

/// <summary>
/// Una paleta de la app. Solo se definen los colores base; los estados de los controles,
/// superficies y bordes se derivan en <see cref="Tema"/> para que todos los temas sean coherentes.
/// Todas son oscuras: el texto claro sobre fondo oscuro mantiene el contraste en cualquier vista.
/// </summary>
internal sealed record Paleta(
    string Id, string Nombre, string Inspiracion, string Descripcion,
    Color[] Muestras,                    // los colores de la imagen, tal cual
    Color[] Fondo,                       // 4 paradas del degradado de las ventanas (resplandor → noche)
    Color Texto, Color TextoSec, Color TextoTer, Color TextoOff,
    Color Acento, Color SobreAcento, Color AcentoTexto,
    Color Tarjeta, Color Borde, Color Superficie,
    Color[] Carga, Color[] Logo, Color Halo);

/// <summary>
/// Temas de la app con cambio EN VIVO: los pinceles del tema (App.xaml › ThemeDictionaries) son
/// objetos compartidos por todas las vistas; cambiar su color actualiza todas las ventanas al instante,
/// sin reiniciar. La elección se guarda en escaneo/tema.json.
/// </summary>
internal static class Tema
{
    private static Color H(string hex)
    {
        hex = hex.TrimStart('#');
        return Color.FromArgb(0xFF, Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
    }
    private static Color[] Hs(params string[] h) => h.Select(H).ToArray();
    private static Color A(Color c, byte alfa) => Color.FromArgb(alfa, c.R, c.G, c.B);
    private static Color Mezcla(Color a, Color b, double t) => Color.FromArgb(0xFF,
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    public static IReadOnlyList<Paleta> Todas { get; } = new[]
    {
        new Paleta("luna", "Luna de Ciruela", "paleta «Moon»",
            "Rosa luna y lavanda sobre una noche violeta: el brillo pálido de la luna entre nubes de ciruela.",
            Hs("#F5D5E0", "#6667AB", "#7B337E", "#420D4B", "#210635"),
            Hs("#332558", "#2E0F4A", "#250839", "#210635"),
            H("#F5D5E0"), H("#CDB9D8"), H("#A08FBA"), H("#6E5F86"),
            H("#F5D5E0"), H("#210635"), H("#B9BAEB"),
            H("#420D4B"), H("#6667AB"), H("#2A0A3F"),
            Hs("#6667AB", "#7B337E", "#420D4B", "#210635"), Hs("#6667AB", "#7B337E", "#420D4B"), H("#F5D5E0")),

        new Paleta("fiordo", "Niebla de Fiordo", "paleta «Mindazzle»",
            "Acero, pizarra y agua helada: la niebla gris que se levanta sobre un fiordo al amanecer.",
            Hs("#5B646B", "#ABAFB5", "#677E8A", "#2C4A52", "#122E34", "#0E1D21"),
            Hs("#22414A", "#183439", "#122A30", "#0E1D21"),
            H("#E6E9EC"), H("#B9BEC4"), H("#8796A0"), H("#566269"),
            H("#ABAFB5"), H("#0E1D21"), H("#A9C3CF"),
            H("#2C4A52"), H("#677E8A"), H("#13282D"),
            Hs("#677E8A", "#2C4A52", "#122E34", "#0E1D21"), Hs("#ABAFB5", "#677E8A", "#2C4A52"), H("#ABAFB5")),

        new Paleta("ambar", "Brote de Ámbar", "imagen de la hoja dorada",
            "Una hoja dorada que brota en aguas profundas de jade, con salvia y musgo a su alrededor.",
            Hs("#DAA112", "#809276", "#666E51", "#10383A", "#768886"),
            Hs("#1D5558", "#154245", "#10383A", "#0A2628"),
            H("#F1ECDA"), H("#C6D0BB"), H("#97A694"), H("#5F6F63"),
            H("#DAA112"), H("#10383A"), H("#EBC04A"),
            H("#2C5151"), H("#809276"), H("#0F3436"),
            Hs("#2A6467", "#154245", "#10383A", "#0A2628"), Hs("#EBC04A", "#DAA112", "#666E51"), H("#DAA112")),

        new Paleta("grulla", "Grulla de Papel", "imagen de las grullas de origami",
            "Grullas de papel bajo una luna de arena, en una noche índigo de pliegues y montañas.",
            Hs("#071739", "#4B6382", "#A4B5C4", "#CDD5DB", "#A68868", "#E3C39D"),
            Hs("#2B4469", "#162B52", "#0D1F45", "#071739"),
            H("#DDE3E8"), H("#A4B5C4"), H("#8296AB"), H("#4E6585"),
            H("#E3C39D"), H("#071739"), H("#E3C39D"),
            H("#4B6382"), H("#A4B5C4"), H("#0E2149"),
            Hs("#5B708B", "#4B6382", "#1A2F57", "#071739"), Hs("#E3C39D", "#A68868", "#4B6382"), H("#E3C39D")),
    };

    public static Paleta Actual { get; private set; } = Todas[0];
    public static event Action<Paleta>? Cambiado;

    private static readonly List<WeakReference<Window>> _ventanas = new();
    private static string Archivo => Path.Combine(Contexto.Escaneo, "tema.json");

    /// <summary>Carga el tema guardado y lo aplica. Llamar al arrancar, antes de crear ventanas.</summary>
    public static void Inicializar()
    {
        try
        {
            if (File.Exists(Archivo) && JsonDocument.Parse(File.ReadAllText(Archivo)).RootElement.GetProperty("Id").GetString() is { } id)
                Actual = Todas.FirstOrDefault(p => p.Id == id) ?? Todas[0];
        }
        catch { /* tema por defecto */ }
        AplicarRecursos(Actual);
        AcentoSistema(Actual);
        _inicial = Actual;
    }

    /// <summary>Tonos de acento «del sistema» de una paleta (los que WinUI copia al crear muchos controles).</summary>
    private static Dictionary<string, Color> Acentos(Paleta p) => new()
    {
        ["SystemAccentColor"] = Mezcla(p.Acento, p.Tarjeta, 0.35),
        ["SystemAccentColorLight1"] = Mezcla(p.Acento, p.Tarjeta, 0.15),
        ["SystemAccentColorLight2"] = p.Acento,
        ["SystemAccentColorLight3"] = Mezcla(p.Acento, Microsoft.UI.Colors.White, 0.5),
        ["SystemAccentColorDark1"] = p.Tarjeta,
        ["SystemAccentColorDark2"] = p.Fondo[2],
        ["SystemAccentColorDark3"] = p.Fondo[3],
    };

    private static void AcentoSistema(Paleta p)
    {
        var r = Application.Current.Resources;
        foreach (var (k, c) in Acentos(p)) r[k] = c;
    }

    // Pinceles de los controles de WinUI (botón de acento, casillas, interruptores, barras…) que se crearon
    // COPIANDO el color de acento al cargar: no son los pinceles compartidos del tema, así que se localizan
    // por su color (el del tema de arranque) y se recolorean conservando su transparencia.
    private static Paleta _inicial = Todas[0];
    private static List<(SolidColorBrush Pincel, string Rol)>? _copiasAcento;

    /// <summary>
    /// Claves de los recursos de WinUI que copian el color de acento al cargar (medidas en WinUI 2.7).
    /// Se piden UNA a UNA: enumerar los diccionarios enteros obligaba a WinUI a crear miles de estilos
    /// y plantillas, y el primer cambio de tema tardaba unos 7 s; así tarda milisegundos.
    /// </summary>
    private static readonly string[] ClavesAcento =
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
        // Otros habituales en controles (se ignoran si no existen o no tienen el color de acento)
        "SystemControlHighlightAccentBrush", "SystemControlForegroundAccentBrush", "SystemControlBackgroundAccentBrush",
        "SystemAccentColorBrush", "AccentButtonBackground", "AccentButtonBackgroundPointerOver", "AccentButtonBackgroundPressed",
    };

    private static void CapturarCopiasAcento()
    {
        if (_copiasAcento is not null) return;
        var copias = new List<(SolidColorBrush Pincel, string Rol)>();
        _copiasAcento = copias;
        var roles = Acentos(_inicial).Where(kv => !kv.Key.Contains("Dark"))   // los oscuros podrían coincidir con fondos
                                     .GroupBy(kv => (kv.Value.R, kv.Value.G, kv.Value.B)).ToDictionary(g => g.Key, g => g.First().Key);
        var propios = ((ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Default"]).Values.OfType<SolidColorBrush>().ToHashSet();
        var vistos = new HashSet<SolidColorBrush>();
        void Recorrer(ResourceDictionary d, int nivel)
        {
            if (nivel > 6) return;
            foreach (var k in ClavesAcento)
                if (d.TryGetValue(k, out var o) && o is SolidColorBrush b && !propios.Contains(b) && vistos.Add(b)
                    && roles.TryGetValue((b.Color.R, b.Color.G, b.Color.B), out var rol))
                    copias.Add((b, rol));
            foreach (var t in d.ThemeDictionaries.Values.OfType<ResourceDictionary>()) Recorrer(t, nivel + 1);
            foreach (var m in d.MergedDictionaries) Recorrer(m, nivel + 1);
        }
        foreach (var m in Application.Current.Resources.MergedDictionaries) Recorrer(m, 0);
    }


    /// <summary>Cambia de tema en vivo (todas las ventanas abiertas) y lo guarda.</summary>
    public static void Cambiar(Paleta p)
    {
        var reloj = System.Diagnostics.Stopwatch.StartNew();
        var tiempos = new List<string>();
        void Marca(string fase) { tiempos.Add($"{fase} {reloj.ElapsedMilliseconds} ms"); reloj.Restart(); }

        CapturarCopiasAcento(); Marca($"localizar pinceles copiados ({_copiasAcento!.Count})");
        Actual = p;
        AplicarRecursos(p); Marca("pinceles del tema");
        AcentoSistema(p);
        var nuevos = Acentos(p);
        foreach (var (b, rol) in _copiasAcento!) { var c = nuevos[rol]; b.Color = Color.FromArgb(b.Color.A, c.R, c.G, c.B); }
        Marca("pinceles copiados");
        foreach (var w in Vivas()) BarraTitulo(w);
        Marca("barras de título");
        try
        {
            Directory.CreateDirectory(Contexto.Escaneo);
            File.WriteAllText(Archivo, JsonSerializer.Serialize(new { p.Id }));
        }
        catch { }
        Marca("guardar");
        Cambiado?.Invoke(p); Marca("avisar a las vistas");
        try { File.AppendAllText(Path.Combine(Contexto.Escaneo, "tema-tiempos.log"), $"{DateTime.Now:HH:mm:ss} {p.Id}: {string.Join(" · ", tiempos)}{Environment.NewLine}"); } catch { }
    }

    /// <summary>Fondo del tema y botones de la barra de título a juego. Llamar al crear cada ventana.</summary>
    public static void Aplicar(Window w)
    {
        // Sin Mica: tomaría el color del escritorio y no el del tema.
        w.SystemBackdrop = null;
        if (w.Content is Panel raiz) raiz.Background = (Brush)Application.Current.Resources["FondoTemaBrush"];
        BarraTitulo(w);
        lock (_ventanas) _ventanas.Add(new WeakReference<Window>(w));
        w.Closed += (_, _) => { lock (_ventanas) _ventanas.RemoveAll(x => !x.TryGetTarget(out var v) || v == w); };
    }

    private static List<Window> Vivas()
    {
        lock (_ventanas) return _ventanas.Select(x => x.TryGetTarget(out var v) ? v : null).OfType<Window>().ToList();
    }

    private static void BarraTitulo(Window w)
    {
        var p = Actual;
        var tb = w.AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        tb.ButtonForegroundColor = p.Texto;
        tb.ButtonInactiveForegroundColor = p.TextoTer;
        tb.ButtonHoverBackgroundColor = A(p.Borde, 0x40);
        tb.ButtonHoverForegroundColor = p.Texto;
        tb.ButtonPressedBackgroundColor = A(p.Tarjeta, 0x99);
        tb.ButtonPressedForegroundColor = p.Texto;
    }

    // ------------------------------------------------------------------ pinceles del tema
    private static void AplicarRecursos(Paleta p)
    {
        var d = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Default"];
        void S(string clave, Color c) { if (d.TryGetValue(clave, out var o) && o is SolidColorBrush b) b.Color = c; }
        var noche = p.Fondo[3];

        S("TextFillColorPrimaryBrush", p.Texto);
        S("TextFillColorSecondaryBrush", p.TextoSec);
        S("TextFillColorTertiaryBrush", p.TextoTer);
        S("TextFillColorDisabledBrush", p.TextoOff);
        S("AccentTextFillColorPrimaryBrush", p.AcentoTexto);
        S("AccentTextFillColorSecondaryBrush", Mezcla(p.AcentoTexto, Microsoft.UI.Colors.White, 0.2));
        S("AccentTextFillColorTertiaryBrush", Mezcla(p.AcentoTexto, noche, 0.15));

        S("AccentFillColorDefaultBrush", p.Acento);
        S("AccentFillColorSecondaryBrush", Mezcla(p.Acento, noche, 0.1));
        S("AccentFillColorTertiaryBrush", Mezcla(p.Acento, noche, 0.2));
        S("AccentFillColorDisabledBrush", A(p.Acento, 0x33));
        S("TextOnAccentFillColorPrimaryBrush", p.SobreAcento);
        S("TextOnAccentFillColorSecondaryBrush", Mezcla(p.SobreAcento, p.Acento, 0.25));
        S("TextOnAccentFillColorDisabledBrush", A(p.TextoSec, 0x99));

        S("ControlFillColorDefaultBrush", A(p.Texto, 0x1A));
        S("ControlFillColorSecondaryBrush", A(p.Texto, 0x26));
        S("ControlFillColorTertiaryBrush", A(p.Texto, 0x10));
        S("ControlFillColorDisabledBrush", A(p.Texto, 0x0A));
        S("ControlFillColorInputActiveBrush", A(noche, 0xCC));
        S("SubtleFillColorSecondaryBrush", A(p.Texto, 0x1A));
        S("SubtleFillColorTertiaryBrush", A(p.Texto, 0x12));
        S("ControlStrokeColorDefaultBrush", A(p.Texto, 0x2E));
        S("ControlStrokeColorSecondaryBrush", A(p.Texto, 0x40));
        S("DividerStrokeColorDefaultBrush", A(p.Texto, 0x26));

        S("CardBackgroundFillColorDefaultBrush", A(p.Tarjeta, 0x8C));
        S("CardBackgroundFillColorSecondaryBrush", A(p.Tarjeta, 0x66));
        S("CardStrokeColorDefaultBrush", A(p.Borde, 0x47));
        S("LayerFillColorDefaultBrush", A(p.Tarjeta, 0x66));
        S("LayerFillColorAltBrush", A(p.Tarjeta, 0x80));

        var sup3 = Mezcla(p.Superficie, p.Tarjeta, 0.3);
        S("SolidBackgroundFillColorBaseBrush", p.Superficie);
        S("SolidBackgroundFillColorSecondaryBrush", noche);
        S("SolidBackgroundFillColorTertiaryBrush", sup3);
        S("SolidBackgroundFillColorQuarternaryBrush", Mezcla(p.Superficie, p.Tarjeta, 0.5));
        S("AcrylicInAppFillColorDefaultBrush", A(p.Superficie, 0xF5));
        S("AcrylicBackgroundFillColorDefaultBrush", A(p.Superficie, 0xF5));
        S("ContentDialogBackground", p.Superficie);
        S("ContentDialogTopOverlay", sup3);
        S("ContentDialogBorderBrush", A(p.Borde, 0x59));
        S("SmokeFillColorDefaultBrush", A(Mezcla(noche, Microsoft.UI.Colors.Black, 0.5), 0xB3));

        S("SystemFillColorAttentionBackgroundBrush", A(p.Borde, 0x26));
        S("SystemFillColorNeutralBackgroundBrush", A(p.Texto, 0x14));
        S("SystemFillColorSolidNeutralBackgroundBrush", sup3);
        S("InfoBarInformationalSeverityBackgroundBrush", A(p.Borde, 0x26));
        S("NavigationViewExpandedPaneBackground", A(noche, 0x66));
        S("NavigationViewDefaultPaneBackground", A(noche, 0x66));
        S("NavigationViewTopPaneBackground", A(noche, 0x66));
        S("NavigationViewContentGridBorderBrush", A(p.Borde, 0x30));

        if (Application.Current.Resources["FondoTemaBrush"] is LinearGradientBrush f)
            for (var i = 0; i < f.GradientStops.Count && i < p.Fondo.Length; i++) f.GradientStops[i].Color = p.Fondo[i];
    }

    /// <summary>Pincel sólido con un color de la paleta (para las vistas previas de los temas).</summary>
    public static SolidColorBrush Pincel(Color c, byte? alfa = null) => new(alfa is { } a ? A(c, a) : c);
    public static Color ConAlfa(Color c, byte alfa) => A(c, alfa);
    public static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
