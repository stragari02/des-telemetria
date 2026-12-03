using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>
/// Iconos Font Awesome Free 7.3.1 (Assets/FontAwesome). Los códigos están verificados en metadata/icons.json
/// de la distribución oficial. Los botones con nombre largo muestran solo el icono: el nombre va en la
/// descripción emergente y en el nombre accesible (lo lee el Narrador).
/// </summary>
internal static class Fa
{
    // ---- sólidos (fa-solid-900)
    public const string Admin = "";            // user-shield
    public const string Bloquear = "";         // ban
    public const string Buscar = "";           // magnifying-glass
    public const string Calendario = "";       // calendar-check
    public const string Caja = "";             // box-archive
    public const string Candado = "";          // lock
    public const string CandadoAbierto = "";   // lock-open
    public const string Check = "";            // circle-check
    public const string Detener = "";          // circle-stop
    public const string Exportar = "";         // file-export
    public const string Imagenes = "";         // images
    public const string ArchivoMas = "";       // file-circle-plus
    public const string InterruptorOff = "";   // toggle-off
    public const string Radar = "";            // satellite-dish
    public const string Carpeta = "";          // folder
    public const string CarpetaAbierta = "";   // folder-open
    public const string CarpetaMas = "";       // folder-plus
    public const string Cerrar = "";           // xmark
    public const string Copiar = "";           // copy
    public const string Descargar = "";        // cloud-arrow-down
    public const string Deshacer = "";         // rotate-left
    public const string Disco = "";            // hard-drive
    public const string Escoba = "";           // broom
    public const string Escudo = "";           // shield-halved
    public const string Externo = "";          // up-right-from-square
    public const string Globo = "";            // globe
    public const string Goma = "";             // eraser
    public const string Guardar = "";          // floppy-disk
    public const string Historial = "";        // clock-rotate-left
    public const string Imagen = "";           // image
    public const string Interruptor = "";      // toggle-on
    public const string Lista = "";            // clipboard-list
    public const string ListaCheck = "";       // list-check
    public const string Llave = "";            // wrench
    public const string Mas = "+";              // plus
    public const string Papelera = "";         // trash-can
    public const string Paleta = "";           // palette
    public const string Privacidad = "";       // eye-slash
    public const string Cuadricula = "";       // table-cells
    public const string Recargar = "";         // arrows-rotate
    public const string Reparar = "";          // screwdriver-wrench
    public const string Varita = "";           // wand-magic-sparkles
    public const string Ventana = "";          // window-restore
    // ---- marcas (fa-brands-400)
    public const string Windows = "";          // windows

    /// <summary>Equivalencias de los iconos de Windows (Segoe Fluent) usados en botones → Font Awesome.</summary>
    public static readonly IReadOnlyDictionary<string, string> Segoe = new Dictionary<string, string>
    {
        [""] = CarpetaAbierta, [""] = Carpeta, [""] = CarpetaMas, [""] = Recargar, [""] = Mas,
        [""] = Copiar, [""] = Buscar, [""] = Escudo, [""] = Papelera, [""] = Deshacer,
        [""] = Goma, [""] = ArchivoMas, [""] = Imagenes, [""] = Ventana, [""] = Radar,
        [""] = Cerrar, [""] = Exportar, [""] = Historial, [""] = Llave, [""] = Calendario,
        [""] = Admin, [""] = Globo, [""] = Candado,
    };

    public static string DesdeSegoe(string glifo) => Segoe.TryGetValue(glifo, out var f) ? f : glifo;

    public static FontFamily Solida => (FontFamily)Application.Current.Resources["FaSolid"];
    public static FontFamily Marcas => (FontFamily)Application.Current.Resources["FaBrands"];

    public static FontIcon Icono(string glifo, double tamano = 14, bool marca = false) =>
        new() { FontFamily = marca ? Marcas : Solida, Glyph = glifo, FontSize = tamano };

    /// <summary>Nombre visible (descripción emergente) y accesible de un botón que solo muestra el icono.</summary>
    public static void Nombrar(Button b, string nombre, string? descripcion = null)
    {
        AutomationProperties.SetName(b, nombre);
        ToolTipService.SetToolTip(b, descripcion is null ? nombre : $"{nombre}\n{descripcion}");
    }

    /// <summary>Botón solo con icono.</summary>
    public static Button Boton(string glifo, string nombre, string? descripcion = null, bool marca = false, bool acento = false)
    {
        var b = new Button { Content = Icono(glifo, 14, marca), Padding = new Thickness(11, 7, 11, 7), VerticalAlignment = VerticalAlignment.Center };
        if (acento) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        Nombrar(b, nombre, descripcion);
        return b;
    }
}
