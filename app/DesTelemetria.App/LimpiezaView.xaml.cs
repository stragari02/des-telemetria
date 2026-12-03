using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>Herramienta Limpiador de PC: analiza y borra temporales, cachés y restos del sistema, con confirmación.</summary>
public sealed partial class LimpiezaView : UserControl, IVistaHerramienta
{
    private readonly List<CategoriaLimpieza> _cats = LimpiezaPc.Categorias();
    private readonly Dictionary<string, (CheckBox Caja, TextBlock Tamano)> _filas = new();
    private bool _analizado, _ocupado;

    public LimpiezaView()
    {
        InitializeComponent();
        InfoLimpAdmin.IsOpen = !App.EsAdmin;
        ConstruirFilas();
        ActualizarDisco();
    }

    public void Activar() { if (!_analizado) { _analizado = true; _ = Analizar(); } }
    public void Desactivar() { }

    public static Resumen CalcularResumen()
    {
        var cats = LimpiezaPc.Categorias().Where(c => c.PorDefecto && (!c.Admin || App.EsAdmin)).ToList();
        foreach (var c in cats) LimpiezaPc.Analizar(c);
        var (libre, total) = LimpiezaPc.Disco();
        var rec = cats.Sum(c => c.Bytes);
        var pct = total == 0 ? 0 : 100.0 * libre / total;
        return new($"{Procesos.Bytes(rec)} recuperables · C: {Procesos.Bytes(libre)} libres ({pct:0}%)",
                   pct < 10 ? NivelResumen.Critico : rec > 1L << 30 ? NivelResumen.Aviso : NivelResumen.Bien);
    }

    // ------------------------------------------------------------ interfaz
    private void ConstruirFilas()
    {
        foreach (var c in _cats)
        {
            var habil = !c.Admin || App.EsAdmin;
            var caja = new CheckBox { IsChecked = c.PorDefecto && habil, IsEnabled = habil, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            caja.Checked += (_, _) => ActualizarTotal();
            caja.Unchecked += (_, _) => ActualizarTotal();
            var tam = new TextBlock { Text = habil ? "…" : "requiere admin", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 110, TextAlignment = TextAlignment.Right };

            var info = new StackPanel { Spacing = 2 };
            var titulo = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titulo.Children.Add(new TextBlock { Text = c.Nombre, FontWeight = FontWeights.SemiBold });
            if (c.Admin) titulo.Children.Add(Insignia("Admin", habil ? "ControlFillColorDefaultBrush" : "SystemFillColorCautionBackgroundBrush", habil ? "TextFillColorSecondaryBrush" : "SystemFillColorCautionBrush"));
            if (c.Id == "papelera") titulo.Children.Add(Insignia("Irreversible", "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush"));
            info.Children.Add(titulo);
            info.Children.Add(new TextBlock { Text = c.Descripcion, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush") });
            if (c.Nota is not null) info.Children.Add(new TextBlock { Text = c.Nota, FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorTertiaryBrush") });

            var g = new Grid { ColumnSpacing = 14, Padding = new Thickness(14, 10, 14, 10) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var ico = new FontIcon { Glyph = c.Glifo, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(ico, 1); Grid.SetColumn(info, 2); Grid.SetColumn(tam, 3);
            g.Children.Add(caja); g.Children.Add(ico); g.Children.Add(info); g.Children.Add(tam);
            if (!habil) ToolTipService.SetToolTip(g, "Requiere ejecutar la app como administrador");

            PanelCategorias.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Opacity = habil ? 1 : 0.6,
                Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("CardStrokeColorDefaultBrush"), Child = g
            });
            _filas[c.Id] = (caja, tam);
        }
    }

    private static Border Insignia(string t, string fondo, string color) => new()
    {
        Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), Background = R(fondo), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = t, FontSize = 11, Foreground = R(color) }
    };

    private void ActualizarDisco()
    {
        var (libre, total) = LimpiezaPc.Disco();
        if (total == 0) return;
        BarraDisco.Value = 100.0 * (total - libre) / total;
        TxtDisco.Text = $"{Procesos.Bytes(libre)} libres de {Procesos.Bytes(total)}";
    }

    private IEnumerable<CategoriaLimpieza> Seleccionadas => _cats.Where(c => _filas[c.Id].Caja.IsChecked == true && _filas[c.Id].Caja.IsEnabled);

    private void ActualizarTotal()
    {
        var sel = Seleccionadas.ToList();
        var bytes = sel.Sum(c => c.Bytes);
        TxtTotalLimp.Text = _analizado ? $"Seleccionado: {Procesos.Bytes(bytes)} en {sel.Sum(c => c.Archivos):N0} archivos" : "Analizando…";
        TxtBtnLimpiar.Text = bytes > 0 ? $"Limpiar {Procesos.Bytes(bytes)}" : "Limpiar";
        BtnLimpiar.IsEnabled = !_ocupado && sel.Count > 0 && bytes > 0;
    }

    // ------------------------------------------------------------ análisis y limpieza
    private async Task Analizar()
    {
        if (_ocupado) return;
        _ocupado = true; BarraLimp.Visibility = Visibility.Visible; BtnAnalizarLimp.IsEnabled = false; BtnLimpiar.IsEnabled = false;
        foreach (var c in _cats.Where(c => !c.Admin || App.EsAdmin)) _filas[c.Id].Tamano.Text = "…";
        try
        {
            foreach (var c in _cats.Where(c => !c.Admin || App.EsAdmin))
            {
                TxtProgresoLimp.Text = $"Analizando: {c.Nombre}…";
                await Task.Run(() => LimpiezaPc.Analizar(c));
                _filas[c.Id].Tamano.Text = c.Bytes == 0 ? "vacío" : Procesos.Bytes(c.Bytes);
                _filas[c.Id].Tamano.Foreground = R(c.Bytes > 500L << 20 ? "SystemFillColorCautionBrush" : "TextFillColorPrimaryBrush");
            }
            foreach (var c in _cats.Where(c => c.Admin && !App.EsAdmin)) _filas[c.Id].Tamano.Text = "requiere admin";
            TxtProgresoLimp.Text = $"Análisis completado · {Procesos.Bytes(_cats.Sum(c => c.Bytes))} en total";
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al analizar", ex.Message); }
        finally
        {
            _ocupado = false; BarraLimp.Visibility = Visibility.Collapsed; BtnAnalizarLimp.IsEnabled = true;
            ActualizarTotal();
        }
    }

    private async void Limpiar_Click(object sender, RoutedEventArgs e)
    {
        var sel = Seleccionadas.Where(c => c.Bytes > 0).ToList();
        if (sel.Count == 0) return;
        var cuerpo = new StackPanel { Spacing = 6 };
        foreach (var c in sel) cuerpo.Children.Add(new TextBlock { Text = $"• {c.Nombre}: {Procesos.Bytes(c.Bytes)}", TextWrapping = TextWrapping.Wrap });
        if (sel.Any(c => c.Id == "papelera"))
            cuerpo.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = "La papelera se vaciará", Message = "Lo que contiene se eliminará definitivamente." });
        cuerpo.Children.Add(new TextBlock
        {
            Text = "Los archivos se eliminan definitivamente (no van a la papelera). Son temporales y cachés que los programas vuelven a crear si los necesitan. Los archivos en uso se omiten.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush")
        });
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"¿Liberar {Procesos.Bytes(sel.Sum(c => c.Bytes))}?", Content = cuerpo,
            PrimaryButtonText = "Limpiar", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _ocupado = true; BtnLimpiar.IsEnabled = false; BtnAnalizarLimp.IsEnabled = false; BarraLimp.Visibility = Visibility.Visible;
        var (libreAntes, _) = LimpiezaPc.Disco();
        long liberados = 0; int borrados = 0, omitidos = 0;
        try
        {
            var prog = new Progress<string>(s => TxtProgresoLimp.Text = s);
            foreach (var c in sel)
            {
                TxtProgresoLimp.Text = $"Limpiando: {c.Nombre}…";
                var r = await Task.Run(() => LimpiezaPc.Limpiar(c, prog));
                liberados += r.Liberados; borrados += r.Borrados; omitidos += r.Omitidos;
                _filas[c.Id].Tamano.Text = c.Bytes == 0 ? "vacío" : Procesos.Bytes(c.Bytes);
            }
            ActualizarDisco();
            var (libreDespues, _) = LimpiezaPc.Disco();
            Info(InfoBarSeverity.Success, $"Liberados {Procesos.Bytes(Math.Max(liberados, libreDespues - libreAntes))}",
                 $"{borrados:N0} archivos eliminados." + (omitidos > 0 ? $" {omitidos:N0} estaban en uso o protegidos y se omitieron (cierra los programas abiertos y vuelve a limpiar para liberarlos)." : ""));
            TxtProgresoLimp.Text = "Limpieza completada";
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al limpiar", ex.Message); }
        finally
        {
            _ocupado = false; BtnAnalizarLimp.IsEnabled = true; BarraLimp.Visibility = Visibility.Collapsed;
            ActualizarTotal();
        }
    }

    private async void AnalizarLimp_Click(object sender, RoutedEventArgs e) => await Analizar();

    private void Recomendados_Click(object sender, RoutedEventArgs e)
    {
        foreach (var c in _cats) if (_filas[c.Id].Caja.IsEnabled) _filas[c.Id].Caja.IsChecked = c.PorDefecto;
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoLimp.Severity = s; InfoLimp.Title = t; InfoLimp.Message = m; InfoLimp.IsOpen = true;
    }

    private static Brush R(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}
