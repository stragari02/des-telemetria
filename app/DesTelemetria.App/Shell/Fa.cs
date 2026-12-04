using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>
/// Font Awesome Free 7.3.1 icons (Assets/FontAwesome). The codes are verified in metadata/icons.json of the
/// official distribution. Buttons with a long name show only the icon: the name goes in the tooltip and in
/// the accessible name (read by Narrator).
/// </summary>
internal static class Fa
{
    // ---- solid (fa-solid-900)
    public const string Admin = "";            // user-shield
    public const string Block = "";            // ban
    public const string Search = "";           // magnifying-glass
    public const string Calendar = "";         // calendar-check
    public const string Box = "";              // box-archive
    public const string Lock = "";             // lock
    public const string LockOpen = "";         // lock-open
    public const string Check = "";            // circle-check
    public const string Stop = "";             // circle-stop
    public const string Export = "";           // file-export
    public const string Images = "";           // images
    public const string FilePlus = "";         // file-circle-plus
    public const string ToggleOff = "";        // toggle-off
    public const string Radar = "";            // satellite-dish
    public const string Folder = "";           // folder
    public const string FolderOpen = "";       // folder-open
    public const string FolderPlus = "";       // folder-plus
    public const string Close = "";            // xmark
    public const string Copy = "";             // copy
    public const string Download = "";         // cloud-arrow-down
    public const string Undo = "";             // rotate-left
    public const string Disk = "";             // hard-drive
    public const string Broom = "";            // broom
    public const string Shield = "";           // shield-halved
    public const string External = "";         // up-right-from-square
    public const string Globe = "";            // globe
    public const string Eraser = "";           // eraser
    public const string Save = "";             // floppy-disk
    public const string History = "";          // clock-rotate-left
    public const string Image = "";            // image
    public const string Toggle = "";           // toggle-on
    public const string List = "";             // clipboard-list
    public const string ListCheck = "";        // list-check
    public const string Wrench = "";           // wrench
    public const string Plus = "+";                  // plus
    public const string Trash = "";            // trash-can
    public const string Palette = "";          // palette
    public const string Privacy = "";          // eye-slash
    public const string Grid = "";             // table-cells
    public const string Reload = "";           // arrows-rotate
    public const string Repair = "";           // screwdriver-wrench
    public const string Wand = "";             // wand-magic-sparkles
    public const string Window = "";           // window-restore
    public const string Language = "";         // language
    // ---- brands (fa-brands-400)
    public const string Windows = "";          // windows

    /// <summary>Equivalences of the Windows icons (Segoe Fluent) used in buttons → Font Awesome.</summary>
    public static readonly IReadOnlyDictionary<string, string> Segoe = new Dictionary<string, string>
    {
        [""] = FolderOpen, [""] = Folder, [""] = FolderPlus, [""] = Reload, [""] = Plus,
        [""] = Copy, [""] = Search, [""] = Shield, [""] = Trash, [""] = Undo,
        [""] = Eraser, [""] = FilePlus, [""] = Images, [""] = Window, [""] = Radar,
        [""] = Close, [""] = Export, [""] = History, [""] = Wrench, [""] = Calendar,
        [""] = Admin, [""] = Globe, [""] = Lock,
    };

    public static string FromSegoe(string glyph) => Segoe.TryGetValue(glyph, out var f) ? f : glyph;

    public static FontFamily Solid => (FontFamily)Application.Current.Resources["FaSolid"];
    public static FontFamily Brands => (FontFamily)Application.Current.Resources["FaBrands"];

    public static FontIcon Icon(string glyph, double size = 14, bool brand = false) =>
        new() { FontFamily = brand ? Brands : Solid, Glyph = glyph, FontSize = size };

    /// <summary>Visible (tooltip) and accessible name of a button that only shows the icon.</summary>
    public static void Label(Button b, string name, string? description = null)
    {
        AutomationProperties.SetName(b, name);
        ToolTipService.SetToolTip(b, description is null ? name : $"{name}\n{description}");
    }

    /// <summary>Icon-only button.</summary>
    public static Button Button(string glyph, string name, string? description = null, bool brand = false, bool accent = false)
    {
        var b = new Button { Content = Icon(glyph, 14, brand), Padding = new Thickness(11, 7, 11, 7), VerticalAlignment = VerticalAlignment.Center };
        if (accent) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        Label(b, name, description);
        return b;
    }
}
