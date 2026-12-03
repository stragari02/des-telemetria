using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

public enum Tono { Neutro, Bien, Aviso, Critico }

/// <summary>Piezas de interfaz construidas en código que comparten las herramientas de sistema.</summary>
internal static class Ui
{
    public static Brush R(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    public static Brush Color(Tono t) => R(t switch
    {
        Tono.Bien => "SystemFillColorSuccessBrush", Tono.Aviso => "SystemFillColorCautionBrush",
        Tono.Critico => "SystemFillColorCriticalBrush", _ => "TextFillColorSecondaryBrush"
    });

    public static Border Insignia(string texto, Tono t = Tono.Neutro) => new()
    {
        Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center,
        Background = R(t switch
        {
            Tono.Bien => "SystemFillColorSuccessBackgroundBrush", Tono.Aviso => "SystemFillColorCautionBackgroundBrush",
            Tono.Critico => "SystemFillColorCriticalBackgroundBrush", _ => "ControlFillColorDefaultBrush"
        }),
        Child = new TextBlock { Text = texto, FontSize = 11, Foreground = Color(t) }
    };

    public static TextBlock Nota(string t) => new()
    {
        Text = t, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush"), Margin = new Thickness(2, 0, 0, 4)
    };

    public static TextBlock Titulo(string t) => new() { Text = t, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 10, 0, 2) };

    public static StackPanel Vacio(string titulo, string texto = "", string glifo = "")
    {
        var sp = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 36, 0, 0) };
        sp.Children.Add(new FontIcon { Glyph = glifo, FontSize = 30, Foreground = R("TextFillColorTertiaryBrush") });
        sp.Children.Add(new TextBlock { Text = titulo, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        if (texto.Length > 0) sp.Children.Add(new TextBlock { Text = texto, TextWrapping = TextWrapping.Wrap, MaxWidth = 540, TextAlignment = TextAlignment.Center, Foreground = R("TextFillColorSecondaryBrush") });
        return sp;
    }

    public static Button BotonIcono(string glifo, string ayuda, Action click)
    {
        var b = new Button { Content = Fa.Icono(Fa.DesdeSegoe(glifo)), Padding = new Thickness(9, 8, 9, 8), VerticalAlignment = VerticalAlignment.Center };
        Fa.Nombrar(b, ayuda);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Tarjeta de una fila: [casilla o icono] título + insignias / detalle · [derecha] · [botones].</summary>
    public static Border Tarjeta(UIElement izquierda, string titulo, string detalle, string? derecha = null, Tono tonoDerecha = Tono.Neutro,
                                 IEnumerable<UIElement>? insignias = null, IEnumerable<UIElement>? botones = null)
    {
        var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 8, 8, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (izquierda is FrameworkElement fe) fe.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(izquierda);

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var cab = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        cab.Children.Add(new TextBlock { Text = titulo, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (insignias is not null) foreach (var i in insignias) cab.Children.Add(i);
        info.Children.Add(cab);
        if (detalle.Length > 0)
            info.Children.Add(new TextBlock { Text = detalle, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush"), IsTextSelectionEnabled = true });
        Grid.SetColumn(info, 1);
        g.Children.Add(info);

        if (derecha is not null)
        {
            var d = new TextBlock { Text = derecha, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Foreground = tonoDerecha == Tono.Neutro ? R("TextFillColorPrimaryBrush") : Color(tonoDerecha) };
            Grid.SetColumn(d, 2);
            g.Children.Add(d);
        }
        if (botones is not null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            foreach (var b in botones) sp.Children.Add(b);
            Grid.SetColumn(sp, 3);
            g.Children.Add(sp);
        }
        return new Border
        {
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = g,
            Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("CardStrokeColorDefaultBrush")
        };
    }

    public static FontIcon Icono(string glifo, Tono t = Tono.Neutro) =>
        new() { Glyph = glifo, FontSize = 16, Width = 20, Foreground = t == Tono.Neutro ? R("TextFillColorTertiaryBrush") : Color(t) };

    public static string Hace(DateTime f)
    {
        var t = DateTime.Now - f;
        return t.TotalMinutes < 2 ? "ahora mismo" : t.TotalHours < 1 ? $"hace {t.TotalMinutes:0} min" : t.TotalDays < 1 ? $"hace {t.TotalHours:0} h"
             : t.TotalDays < 2 ? "ayer" : $"hace {t.TotalDays:0} días";
    }
}
