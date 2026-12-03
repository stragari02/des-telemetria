using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>Ventana independiente con una instancia propia de una herramienta (para tener varias lado a lado).</summary>
public sealed class HerramientaWindow : Window
{
    private readonly FrameworkElement _vista;

    public HerramientaWindow(Herramienta h)
    {
        Title = $"{h.Nombre} · des-telemetria";
        ExtendsContentIntoTitleBar = true;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1400, 900));

        var raiz = new Grid();
        raiz.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
        raiz.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var barra = new Grid { Padding = new Thickness(16, 0, 140, 0) };
        barra.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FontIcon { Glyph = h.Glifo, FontSize = 14 },
                new TextBlock { Text = $"{h.Categoria} › {h.Nombre}", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] }
            }
        });
        raiz.Children.Add(barra);
        SetTitleBar(barra);

        _vista = h.Crear();
        Grid.SetRow(_vista, 1);
        raiz.Children.Add(_vista);
        Content = raiz;
        Tema.Aplicar(this);

        (_vista as IVistaHerramienta)?.Activar();
        Closed += (_, _) => (_vista as IVistaHerramienta)?.Desactivar();
    }

    public int CambiosPendientes => (_vista as IVistaHerramienta)?.CambiosPendientes ?? 0;
}
