using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>
/// Herramienta Sesiones guardadas: guardado y restauración unificados de TODAS las herramientas.
/// Lista cada respaldo como una sesión, muestra sus cambios y los restaura (completa o por cambio).
/// </summary>
public sealed partial class SesionesView : UserControl, IVistaHerramienta
{
    private List<SesionGuardada> _sesiones = new();
    private SesionGuardada? _actual;
    private readonly Dictionary<string, CheckBox> _marcas = new();
    private bool _ocupado;

    public SesionesView()
    {
        InitializeComponent();
        BtnPunto.IsEnabled = App.EsAdmin;
        ToolTipService.SetToolTip(BtnPunto, App.EsAdmin
            ? "Crea un punto de restauración del sistema de Windows (Windows solo permite uno cada 24 h)."
            : "Requiere ejecutar la app como administrador.");
        InfoConflicto.IsOpen = false;
    }

    public void Activar() => _ = Cargar();
    public void Desactivar() { }
    public void Recargar() => _ = Cargar();

    public static Resumen CalcularResumen()
    {
        var s = Sesiones.Listar();
        if (s.Count == 0) return new("Aún no hay cambios guardados", NivelResumen.Neutro);
        var pend = s.Sum(x => x.Pendientes);
        return new($"{s.Count} sesiones · {pend} cambios restaurables", NivelResumen.Neutro);
    }

    // ------------------------------------------------------------ lista
    private async Task Cargar(string? seleccionar = null)
    {
        var previa = seleccionar ?? _actual?.Nombre;
        _sesiones = await Task.Run(Sesiones.Listar);
        ListaSesiones.Items.Clear();
        foreach (var s in _sesiones) ListaSesiones.Items.Add(new ListViewItem { Content = FilaSesion(s), Tag = s, Padding = new Thickness(12, 8, 12, 8) });
        var i = _sesiones.FindIndex(s => s.Nombre == previa);
        ListaSesiones.SelectedIndex = _sesiones.Count == 0 ? -1 : Math.Max(0, i);
        if (_sesiones.Count == 0) MostrarVacio();
    }

    private static FrameworkElement FilaSesion(SesionGuardada s)
    {
        var p = new StackPanel { Spacing = 2 };
        var cab = new Grid();
        cab.Children.Add(new TextBlock { Text = s.Fecha.ToString("dd/MM/yyyy HH:mm:ss"), FontWeight = FontWeights.SemiBold });
        var estado = s.Pendientes == 0 ? ("Restaurada", "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush")
                   : s.RestauradaEn is not null ? ("Parcial", "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush")
                   : ("Aplicada", "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush");
        var ins = Insignia(estado.Item1, estado.Item2, estado.Item3);
        ins.HorizontalAlignment = HorizontalAlignment.Right;
        cab.Children.Add(ins);
        p.Children.Add(cab);
        p.Children.Add(new TextBlock { Text = s.Herramientas, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
        p.Children.Add(new TextBlock { Text = $"{s.Cambios.Count} cambios · {s.Pendientes} pendientes de restaurar", FontSize = 11, Foreground = R("TextFillColorTertiaryBrush") });
        return p;
    }

    private void Sesion_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if ((ListaSesiones.SelectedItem as ListViewItem)?.Tag is SesionGuardada s) Mostrar(s);
    }

    // ------------------------------------------------------------ detalle
    private void MostrarVacio()
    {
        _actual = null; PanelCambios.Children.Clear(); _marcas.Clear();
        TxtTituloSesion.Text = "No hay sesiones guardadas";
        TxtDetalleSesion.Text = "Se crean al aplicar cambios desde cualquier herramienta (Telemetría, Persistencia, Endurecimiento, Red, Espacio en disco…).";
        InfoConflicto.IsOpen = false;
        ActualizarBotones();
    }

    private void Mostrar(SesionGuardada s)
    {
        _actual = s;
        TxtTituloSesion.Text = $"Sesión del {s.Fecha:dddd d 'de' MMMM, HH:mm}";
        TxtDetalleSesion.Text = $"{s.Cambios.Count} cambios de {s.Herramientas} · archivo {Path.GetFileName(s.Archivo)}"
                                + (s.RestauradaEn is { } r ? $" · restaurada el {r:dd/MM/yyyy HH:mm}" : "");
        var conflictos = Sesiones.Conflictos(s, _sesiones);
        InfoConflicto.IsOpen = conflictos.Count > 0;
        InfoConflicto.Message = conflictos.Count > 0
            ? $"{conflictos.Count} de estos cambios se volvieron a modificar en una sesión posterior. Restaura antes las sesiones más recientes para volver exactamente al estado anterior."
            : "";

        PanelCambios.Children.Clear(); _marcas.Clear();
        foreach (var c in s.Cambios)
        {
            var caja = new CheckBox { IsChecked = !c.Restaurado && c.Reversible, IsEnabled = !c.Restaurado && c.Reversible, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            caja.Checked += (_, _) => ActualizarBotones(); caja.Unchecked += (_, _) => ActualizarBotones();
            _marcas[c.Id] = caja;
            var info = new StackPanel { Spacing = 2 };
            var t = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            t.Children.Add(new TextBlock { Text = c.Descripcion, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 640 });
            t.Children.Add(c.Restaurado ? Insignia("Restaurado", "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush")
                                        : Insignia("Aplicado", "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush"));
            if (conflictos.Contains(c.Id)) t.Children.Add(Insignia("Cambiado después", "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush"));
            info.Children.Add(t);
            info.Children.Add(new TextBlock { Text = $"{c.Herramienta} · {c.Tipo} · {c.Id}", FontSize = 11, Foreground = R("TextFillColorTertiaryBrush") });
            var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 8, 14, 8) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(info, 1);
            g.Children.Add(caja); g.Children.Add(info);
            PanelCambios.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Opacity = c.Restaurado ? 0.65 : 1,
                Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("CardStrokeColorDefaultBrush"), Child = g
            });
        }
        ActualizarBotones();
    }

    private IEnumerable<CambioGuardado> Marcados => _actual?.Cambios.Where(c => _marcas.TryGetValue(c.Id, out var m) && m.IsChecked == true && m.IsEnabled) ?? Enumerable.Empty<CambioGuardado>();

    private void ActualizarBotones()
    {
        var marcados = Marcados.Count();
        var pend = _actual?.Pendientes ?? 0;
        TxtSeleccion.Text = _actual is null ? "" : pend == 0 ? "Todo restaurado" : $"{marcados} de {pend} cambios pendientes marcados";
        BtnRestaurarSel.IsEnabled = !_ocupado && marcados > 0 && marcados < pend;
        BtnRestaurarTodo.IsEnabled = !_ocupado && pend > 0;
    }

    // ------------------------------------------------------------ restaurar
    private async void RestaurarTodo_Click(object sender, RoutedEventArgs e) => await Restaurar(null);
    private async void RestaurarSel_Click(object sender, RoutedEventArgs e) => await Restaurar(Marcados.Select(c => c.Id).ToList());

    private async Task Restaurar(List<string>? ids)
    {
        if (_actual is not { } s) return;
        var lista = ids is null ? s.Cambios.Where(c => c.Reversible && !c.Restaurado).ToList() : s.Cambios.Where(c => ids.Contains(c.Id)).ToList();
        if (lista.Count == 0) return;
        var necesitaAdmin = lista.Any(c => c.Tipo is "Servicio" or "Tarea" or "Firewall" or "FirewallPrograma" or "EventLog"
                                           || (c.Registro["Path"]?.GetValue<string>()?.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) ?? false));
        var cuerpo = new StackPanel { Spacing = 6 };
        foreach (var c in lista.Take(12)) cuerpo.Children.Add(new TextBlock { Text = "• " + c.Descripcion, TextWrapping = TextWrapping.Wrap });
        if (lista.Count > 12) cuerpo.Children.Add(new TextBlock { Text = $"… y {lista.Count - 12} más" });
        cuerpo.Children.Add(new TextBlock
        {
            Text = "Se vuelve al estado previo de cada cambio, del último al primero. Lo que se envió a la papelera vuelve a su sitio. Nunca se sobrescribe algo que ya exista.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush")
        });
        if (necesitaAdmin && !App.EsAdmin)
            cuerpo.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = "Algunos cambios requieren administrador", Message = "Los de servicios, tareas, firewall o HKLM fallarán sin elevar. Usa «Relanzar como administrador»." });
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"¿Restaurar {lista.Count} cambios?", Content = cuerpo,
            PrimaryButtonText = "Restaurar", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _ocupado = true; ActualizarBotones();
        try
        {
            var (ok, errores) = await Task.Run(() => Sesiones.Restaurar(s, ids));
            if (errores.Count == 0) Info(InfoBarSeverity.Success, $"{ok.Count} cambios restaurados", "Algunos cambios del sistema pueden requerir reiniciar para completarse.");
            else Info(InfoBarSeverity.Warning, $"{ok.Count} restaurados, {errores.Count} con error",
                      string.Join("\n", errores.Take(5).Select(x => $"{x.Key}: {x.Value}")) + (errores.Count > 5 ? $"\n… y {errores.Count - 5} más" : ""));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al restaurar", ex.Message); }
        finally { _ocupado = false; await Cargar(s.Nombre); }
    }

    // ------------------------------------------------------------ otros
    private async void Punto_Click(object sender, RoutedEventArgs e)
    {
        BtnPunto.IsEnabled = false;
        try
        {
            Info(InfoBarSeverity.Informational, "Creando punto de restauración…", "Puede tardar un minuto.");
            await Task.Run(Motor.CrearPuntoRestauracion);
            Info(InfoBarSeverity.Success, "Punto de restauración solicitado", "Si ya se creó uno en las últimas 24 h, Windows reutiliza el más reciente.");
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo crear", ex.Message); }
        finally { BtnPunto.IsEnabled = App.EsAdmin; }
    }

    private void Carpeta_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Sesiones.Directorio);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Sesiones.Directorio}\"") { UseShellExecute = true });
    }

    private async void Recargar_Click(object sender, RoutedEventArgs e) => await Cargar();

    private void Info(InfoBarSeverity s, string t, string m) { InfoSes.Severity = s; InfoSes.Title = t; InfoSes.Message = m; InfoSes.IsOpen = true; }

    private static Border Insignia(string t, string fondo, string color) => new()
    {
        Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), Background = R(fondo), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = t, FontSize = 11, Foreground = R(color) }
    };

    private static Brush R(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}
