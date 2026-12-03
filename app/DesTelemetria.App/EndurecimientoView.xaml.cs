using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>Herramienta Endurecimiento: puntuación de protecciones de Windows con corrección y deshacer.</summary>
public sealed partial class EndurecimientoView : UserControl, IVistaHerramienta
{
    private bool _revisado, _ocupado;

    public EndurecimientoView()
    {
        InitializeComponent();
        InfoEndAdmin.IsOpen = !App.EsAdmin;
    }

    public void Activar() { if (!_revisado) { _revisado = true; _ = Revisar(); } }
    public void Desactivar() { }

    public static Resumen CalcularResumen()
    {
        var (l, p) = Endurecimiento.Evaluar();
        var deb = l.Count(c => c.Estado == EstadoComp.Debil);
        return new($"Puntuación {p}/100 · {deb} protecciones débiles", p >= 85 ? NivelResumen.Bien : p >= 60 ? NivelResumen.Aviso : NivelResumen.Critico);
    }

    private async Task Revisar()
    {
        if (_ocupado) return;
        _ocupado = true; BtnRevisarEnd.IsEnabled = false; BarraEnd.Visibility = Visibility.Visible;
        try
        {
            var (lista, punt) = await Task.Run(Endurecimiento.Evaluar);
            Contexto.Respaldos.Recargar();
            Pintar(lista, punt);
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al revisar", ex.Message); }
        finally { _ocupado = false; BtnRevisarEnd.IsEnabled = true; BarraEnd.Visibility = Visibility.Collapsed; }
    }

    private void Pintar(List<Comprobacion> lista, int punt)
    {
        TxtPuntuacion.Text = punt.ToString();
        var (fondo, color) = punt >= 85 ? ("SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush")
                           : punt >= 60 ? ("SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush")
                           : ("SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush");
        CajaPuntuacion.Background = R(fondo);
        TxtPuntuacion.Foreground = R(color);
        var deb = lista.Where(c => c.Estado == EstadoComp.Debil).ToList();
        TxtResumenEnd.Text = deb.Count == 0
            ? "Todas las protecciones revisadas están en buen estado."
            : $"{deb.Count} protecciones débiles: {string.Join(", ", deb.OrderByDescending(c => c.Peso).Select(c => c.Titulo))}.";

        PanelGruposEnd.Children.Clear();
        foreach (var g in lista.GroupBy(c => c.Grupo))
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = g.Key.ToUpperInvariant(), FontWeight = FontWeights.SemiBold, CharacterSpacing = 60 });
            foreach (var c in g.OrderBy(c => c.Estado == EstadoComp.Debil ? 0 : 1).ThenByDescending(c => c.Peso))
                panel.Children.Add(Fila(c));
            PanelGruposEnd.Children.Add(panel);
        }
    }

    private FrameworkElement Fila(Comprobacion c)
    {
        var (txt, fondo, color, glifo) = c.Estado switch
        {
            EstadoComp.Bien => ("Bien", "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush", ""),
            EstadoComp.Debil => ("Débil", "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush", ""),
            EstadoComp.Info => ("Info", "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush", ""),
            _ => ("No disponible", "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush", "")
        };
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 12, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var insignia = new Border
        {
            Width = 112, Padding = new Thickness(8, 4, 8, 4), CornerRadius = new CornerRadius(12), Background = R(fondo), VerticalAlignment = VerticalAlignment.Top,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center,
                Children = { new FontIcon { Glyph = glifo, FontSize = 12, Foreground = R(color) }, new TextBlock { Text = txt, FontWeight = FontWeights.SemiBold, Foreground = R(color), FontSize = 12 } }
            }
        };
        grid.Children.Add(insignia);

        var info = new StackPanel { Spacing = 3 };
        info.Children.Add(new TextBlock { Text = c.Titulo + (c.Peso == 3 ? "  ·  importante" : ""), FontWeight = FontWeights.SemiBold });
        info.Children.Add(new TextBlock { Text = c.Detalle, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        info.Children.Add(new TextBlock { Text = c.Recomendacion, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush"), IsTextSelectionEnabled = true });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        if (c.Correcciones.Count > 0)
        {
            var conRespaldo = c.Correcciones.All(x => Contexto.Respaldos.Tiene(x.Id));
            Button? b = null;
            if (c.Estado == EstadoComp.Debil)
            {
                b = new Button { Content = "Corregir", Style = (Style)Application.Current.Resources["AccentButtonStyle"], IsEnabled = App.EsAdmin || c.Correcciones.All(x => !x.RequiereAdmin) };
                b.Click += async (_, _) => await Corregir(c, deshacer: false);
            }
            else if (conRespaldo)
            {
                b = new Button { Content = "Deshacer", IsEnabled = App.EsAdmin || c.Correcciones.All(x => !x.RequiereAdmin) };
                b.Click += async (_, _) => await Corregir(c, deshacer: true);
            }
            if (b is not null)
            {
                if (!b.IsEnabled) ToolTipService.SetToolTip(b, "Requiere ejecutar la app como administrador.");
                b.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(b, 2);
                grid.Children.Add(b);
            }
        }

        return new Border
        {
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("CardStrokeColorDefaultBrush"), Child = grid
        };
    }

    private async Task Corregir(Comprobacion c, bool deshacer)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = deshacer ? $"¿Deshacer «{c.Titulo}»?" : $"¿Corregir «{c.Titulo}»?",
            Content = deshacer ? "Se restaurará el valor original guardado en el respaldo."
                : string.Join("\n", c.Correcciones.Select(Motor.AccionTexto))
                  + (c.AvisoCorreccion is null ? "" : $"\n\nAtención: {c.AvisoCorreccion}")
                  + "\n\nSe guarda un respaldo para poder deshacerlo.",
            PrimaryButtonText = deshacer ? "Deshacer" : "Corregir", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await Task.Run(() =>
            {
                var m = new Motor();
                if (deshacer)
                    foreach (var x in c.Correcciones) m.Revertir(Contexto.Respaldos.Original(x.Id) ?? throw new InvalidOperationException("No hay respaldo de " + x.Id));
                else
                    Contexto.Respaldos.Guardar(c.Correcciones.Select(m.Aplicar).ToList());
            });
            Info(InfoBarSeverity.Success, deshacer ? "Deshecho" : "Corregido",
                 $"{c.Titulo}. " + (c.AvisoCorreccion?.Contains("reiniciar", StringComparison.OrdinalIgnoreCase) == true ? "Reinicia el equipo para que surta efecto." : "Algunos cambios requieren reiniciar."));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo completar", ex.Message); }
        await Revisar();
    }

    private async void RevisarEnd_Click(object sender, RoutedEventArgs e) => await Revisar();

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoEnd.Severity = s; InfoEnd.Title = t; InfoEnd.Message = m; InfoEnd.IsOpen = true;
    }

    private static Brush R(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}
