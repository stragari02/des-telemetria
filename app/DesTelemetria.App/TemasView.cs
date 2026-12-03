using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>Apartado Temas: el tema actual y los demás, con vista previa en miniatura y cambio en vivo.</summary>
public sealed class TemasView : UserControl, IVistaHerramienta
{
    private readonly Grid _rejilla = new() { ColumnSpacing = 16, RowSpacing = 16 };

    public TemasView()
    {
        var raiz = new Grid { Padding = new Thickness(24, 8, 16, 12), RowSpacing = 14 };
        raiz.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        raiz.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var cab = new StackPanel();
        cab.Children.Add(new TextBlock { Text = "Temas", Style = (Style)Application.Current.Resources["TitleTextBlockStyle"] });
        cab.Children.Add(new TextBlock
        {
            Text = "Elige los colores de la app. El cambio se aplica al instante en todas las ventanas abiertas y se recuerda para la próxima vez (también en la pantalla de carga).",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = R("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap
        });
        raiz.Children.Add(cab);

        _rejilla.ColumnDefinitions.Add(new ColumnDefinition());
        _rejilla.ColumnDefinitions.Add(new ColumnDefinition());
        var sv = new ScrollViewer { Content = new Border { Padding = new Thickness(0, 0, 12, 12), Child = _rejilla } };
        Grid.SetRow(sv, 1);
        raiz.Children.Add(sv);
        Content = raiz;

        Tema.Cambiado += _ => DispatcherQueue.TryEnqueue(Pintar);
        Pintar();
    }

    public void Activar() { }
    public void Desactivar() { }

    public static Resumen CalcularResumen() => new($"Tema actual: {Tema.Actual.Nombre} · {Tema.Todas.Count} temas disponibles");

    private void Pintar()
    {
        _rejilla.Children.Clear(); _rejilla.RowDefinitions.Clear();
        // El actual primero; el resto en su orden.
        var orden = Tema.Todas.OrderBy(p => p == Tema.Actual ? 0 : 1).ToList();
        for (var i = 0; i < orden.Count; i++)
        {
            if (i % 2 == 0) _rejilla.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = TarjetaTema(orden[i]);
            Grid.SetRow(t, i / 2); Grid.SetColumn(t, i % 2);
            _rejilla.Children.Add(t);
        }
    }

    private Border TarjetaTema(Paleta p)
    {
        var actual = p == Tema.Actual;
        var sp = new StackPanel { Spacing = 10 };
        sp.Children.Add(VistaPrevia(p));

        // Colores originales de la imagen
        var muestras = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var c in p.Muestras)
        {
            var e = new Ellipse { Width = 26, Height = 26, Fill = Tema.Pincel(c), Stroke = R("CardStrokeColorDefaultBrush"), StrokeThickness = 1 };
            ToolTipService.SetToolTip(e, Tema.Hex(c));
            muestras.Children.Add(e);
        }
        sp.Children.Add(muestras);

        var titulo = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        titulo.Children.Add(new TextBlock { Text = p.Nombre, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        if (actual) titulo.Children.Add(Insignia("Tema actual", Tono.Bien));
        sp.Children.Add(titulo);
        sp.Children.Add(new TextBlock { Text = $"Inspirado en la {p.Inspiracion}", FontSize = 12, Foreground = R("TextFillColorTertiaryBrush") });
        sp.Children.Add(new TextBlock { Text = p.Descripcion, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush") });
        sp.Children.Add(new TextBlock
        {
            Text = $"Fondo {Tema.Hex(p.Fondo[3])} · acento {Tema.Hex(p.Acento)} · texto {Tema.Hex(p.Texto)}",
            FontSize = 11, Foreground = R("TextFillColorTertiaryBrush"), IsTextSelectionEnabled = true
        });

        if (!actual)
        {
            var aplicar = new Button { Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Left };
            var c = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            c.Children.Add(Fa.Icono(Fa.Paleta)); c.Children.Add(new TextBlock { Text = "Aplicar tema" });
            aplicar.Content = c;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(aplicar, $"Aplicar tema {p.Nombre}");
            aplicar.Click += (_, _) => Tema.Cambiar(p);
            sp.Children.Add(aplicar);
        }

        return new Border
        {
            Child = sp, Padding = new Thickness(16), CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(actual ? 2 : 1),
            BorderBrush = actual ? R("AccentFillColorDefaultBrush") : R("CardStrokeColorDefaultBrush"),
            Background = R("CardBackgroundFillColorDefaultBrush")
        };
    }

    /// <summary>Miniatura de la app con los colores del tema (no los del tema actual).</summary>
    private static Border VistaPrevia(Paleta p)
    {
        var fondo = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0.55, 1) };
        for (var i = 0; i < p.Fondo.Length; i++) fondo.GradientStops.Add(new GradientStop { Color = p.Fondo[i], Offset = i / (double)(p.Fondo.Length - 1) });

        var barra = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var icono = Fa.Icono(Fa.Escudo, 11); icono.Foreground = Tema.Pincel(p.AcentoTexto);
        barra.Children.Add(icono);
        barra.Children.Add(new TextBlock { Text = "des-telemetria", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Tema.Pincel(p.Texto) });

        Border Boton(string texto, bool acento) => new()
        {
            Padding = new Thickness(10, 4, 10, 4), CornerRadius = new CornerRadius(4),
            Background = acento ? Tema.Pincel(p.Acento) : Tema.Pincel(p.Texto, 0x1A),
            Child = new TextBlock { Text = texto, FontSize = 11, Foreground = acento ? Tema.Pincel(p.SobreAcento) : Tema.Pincel(p.Texto) }
        };
        var botones = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        botones.Children.Add(Boton("Aplicar", true));
        botones.Children.Add(Boton("Abrir", false));

        var estado = new Border
        {
            Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(4), Background = Tema.Pincel(p.Texto, 0x14),
            Child = new TextBlock { Text = "87 protegidos · 3 sin revisar", FontSize = 10.5, Foreground = Tema.Pincel(p.TextoSec) }
        };

        var tarjeta = new StackPanel { Spacing = 6 };
        tarjeta.Children.Add(new TextBlock { Text = "Telemetría", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Tema.Pincel(p.Texto) });
        tarjeta.Children.Add(new TextBlock { Text = "Audita y desactiva la telemetría", FontSize = 11, Foreground = Tema.Pincel(p.TextoSec) });
        tarjeta.Children.Add(estado);
        tarjeta.Children.Add(botones);

        var mini = new Border
        {
            Padding = new Thickness(10), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            Background = Tema.Pincel(p.Tarjeta, 0x8C), BorderBrush = Tema.Pincel(p.Borde, 0x47), Child = tarjeta
        };

        var lateral = new StackPanel { Spacing = 7, Width = 92 };
        foreach (var (txt, sel) in new[] { ("Privacidad", true), ("Seguridad", false), ("Sistema", false) })
            lateral.Children.Add(new Border
            {
                Padding = new Thickness(6, 3, 6, 3), CornerRadius = new CornerRadius(4), Background = sel ? Tema.Pincel(p.Texto, 0x1A) : null,
                Child = new TextBlock { Text = txt, FontSize = 11, Foreground = sel ? Tema.Pincel(p.Texto) : Tema.Pincel(p.TextoTer) }
            });

        var cuerpo = new Grid { ColumnSpacing = 10 };
        cuerpo.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cuerpo.ColumnDefinitions.Add(new ColumnDefinition());
        cuerpo.Children.Add(lateral);
        Grid.SetColumn(mini, 1); cuerpo.Children.Add(mini);

        var contenido = new StackPanel { Spacing = 10 };
        contenido.Children.Add(barra);
        contenido.Children.Add(cuerpo);
        return new Border
        {
            Background = fondo, CornerRadius = new CornerRadius(8), Padding = new Thickness(12),
            BorderThickness = new Thickness(1), BorderBrush = Tema.Pincel(p.Borde, 0x59), Child = contenido
        };
    }
}
