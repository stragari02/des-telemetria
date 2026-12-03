using System.Collections.ObjectModel;
using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

public sealed class DispositivoItem
{
    public DispositivoItem(Dispositivo d) { D = d; }
    public Dispositivo D { get; }
    public string IpTexto => D.Ip;
    public string TipoTexto => D.Tipo;
    public string NombreMac => string.Join("  ·  ", new[]
    {
        D.Nombre,
        D.Mac is null ? null : $"MAC {D.Mac}{(RedLocal.MacAleatoria(D.Mac) ? " (aleatoria)" : "")}"
    }.Where(x => x is not null));
    public string PuertosTexto => D.Puertos.Count == 0 ? "sin puertos abiertos" : string.Join(" ", D.Puertos.Select(p => $"{p.Puerto}/{p.Servicio}"));
    public Visibility NuevoVis => D.Nuevo ? Visibility.Visible : Visibility.Collapsed;
    public string Glifo => D.Tipo switch
    {
        "Este equipo" => "", "Router / puerta de enlace" => "", "Impresora" => "", "Cámara IP / grabador" => "",
        "Chromecast / Smart TV" => "", "Android / TV (ADB)" => "", "PC con Windows" => "", _ when D.Tipo.Contains("NAS") => "",
        _ => ""
    };
    public Brush ColorRiesgo => R(D.Riesgo switch { NivelHallazgo.Critico => "SystemFillColorCriticalBrush", NivelHallazgo.Aviso => "SystemFillColorCautionBrush", _ => "ControlStrongStrokeColorDefaultBrush" });
    internal static Brush R(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}

/// <summary>Herramienta Escáner de red local: dispositivos, puertos abiertos y servicios peligrosos.</summary>
public sealed partial class RedLocalView : UserControl, IVistaHerramienta
{
    public ObservableCollection<DispositivoItem> Dispositivos { get; } = new();
    private bool _ocupado;

    public RedLocalView()
    {
        InitializeComponent();
        var s = RedLocal.SubredActual();
        TxtSubRL.Text = s is null
            ? "No hay una red local privada activa."
            : $"Red: {s}. Solo se escanea esta red local privada; nunca direcciones de Internet.";
    }

    public void Activar() { }
    public void Desactivar() { }

    public static Resumen CalcularResumen()
    {
        var r = RedLocal.LeerResumen();
        if (r is null) return new("Sin escanear todavía", NivelResumen.Neutro);
        return new($"{r.Dispositivos} dispositivos · {r.Nuevos} nuevos · {r.Criticos} con servicios peligrosos ({r.Fecha:dd/MM HH:mm})",
                   r.Criticos > 0 ? NivelResumen.Critico : r.Nuevos > 0 || r.Avisos > 0 ? NivelResumen.Aviso : NivelResumen.Bien);
    }

    public static Resumen EscanearDesdeInicio() { RedLocal.Escanear(); return CalcularResumen(); }

    private async void EscanearRL_Click(object sender, RoutedEventArgs e)
    {
        if (_ocupado) return;
        _ocupado = true; BtnEscanearRL.IsEnabled = false; BarraRL.Visibility = Visibility.Visible; BarraRL.Value = 0;
        try
        {
            var prog = new Progress<(int Pct, string Texto)>(x => { BarraRL.Value = x.Pct; TxtSubRL.Text = x.Texto; });
            var r = await Task.Run(() => RedLocal.Escanear(prog));
            Dispositivos.Clear();
            foreach (var d in r.Dispositivos.OrderByDescending(d => d.Riesgo).ThenByDescending(d => d.Nuevo)) Dispositivos.Add(new DispositivoItem(d));
            NumDispRL.Text = r.Dispositivos.Count.ToString();
            NumNuevosRL.Text = r.Primero ? "—" : r.Dispositivos.Count(d => d.Nuevo).ToString();
            NumCritRL.Text = r.Dispositivos.Count(d => d.Riesgo == NivelHallazgo.Critico).ToString();
            NumPuertosRL.Text = r.Dispositivos.Sum(d => d.Puertos.Count).ToString();
            TxtSubRL.Text = $"Red {r.Subred} · escaneada {r.Fecha:dd/MM HH:mm}";
            var crit = r.Dispositivos.Where(d => d.Riesgo == NivelHallazgo.Critico).ToList();
            if (crit.Count > 0)
                Info(InfoBarSeverity.Error, $"{crit.Count} dispositivos con servicios peligrosos",
                     string.Join("\n", crit.Select(d => $"{d.Ip} ({d.Tipo}): {string.Join(", ", d.Puertos.Where(p => p.Riesgo == NivelHallazgo.Critico).Select(p => p.Servicio))}")));
            else if (r.Primero)
                Info(InfoBarSeverity.Informational, "Inventario de referencia guardado",
                     "En los próximos escaneos se marcarán como «Nuevo» los dispositivos que se conecten a tu red por primera vez.");
            else
                Info(InfoBarSeverity.Success, "Sin servicios peligrosos", $"{r.Dispositivos.Count(d => d.Nuevo)} dispositivos nuevos desde el último escaneo.");
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo escanear", ex.Message); }
        finally { _ocupado = false; BtnEscanearRL.IsEnabled = true; BarraRL.Visibility = Visibility.Collapsed; }
    }

    private void ListaRL_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ListaRL.SelectedItem is not DispositivoItem i) { DetPanelRL.Visibility = Visibility.Collapsed; DetVacioRL.Visibility = Visibility.Visible; return; }
        DetPanelRL.Visibility = Visibility.Visible; DetVacioRL.Visibility = Visibility.Collapsed;
        var d = i.D;
        var c = DetContenidoRL.Children;
        c.Clear();
        c.Add(new TextBlock { Text = d.Ip, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], IsTextSelectionEnabled = true });
        c.Add(new TextBlock { Text = $"{d.Tipo}{(d.Nombre is null ? "" : " · " + d.Nombre)}", Foreground = DispositivoItem.R("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
        if (d.Mac is not null)
            c.Add(new TextBlock
            {
                Text = $"MAC {d.Mac}" + (RedLocal.MacAleatoria(d.Mac) ? "\nDirección MAC aleatoria: normal en móviles con «dirección privada» de Wi-Fi." : ""),
                FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            });
        if (d.Nuevo)
            c.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = "Dispositivo nuevo", Message = "No estaba en la red en el escaneo anterior. Si no lo reconoces, cambia la contraseña de tu Wi-Fi." });

        c.Add(new TextBlock { Text = d.Puertos.Count == 0 ? "Sin puertos abiertos de la lista revisada." : "Servicios abiertos", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        foreach (var p in d.Puertos.OrderByDescending(p => p.Riesgo))
        {
            var (fondo, color, txt) = p.Riesgo switch
            {
                NivelHallazgo.Critico => ("SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush", "Peligroso"),
                NivelHallazgo.Aviso => ("SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush", "Revisar"),
                _ => ("ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush", "Normal")
            };
            var panel = new StackPanel { Spacing = 2 };
            panel.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    new TextBlock { Text = $"{p.Puerto} · {p.Servicio}", FontWeight = FontWeights.SemiBold },
                    new Border { Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), Background = DispositivoItem.R(fondo),
                                 Child = new TextBlock { Text = txt, FontSize = 11, Foreground = DispositivoItem.R(color) } }
                }
            });
            panel.Children.Add(new TextBlock { Text = p.Explicacion, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = DispositivoItem.R("TextFillColorSecondaryBrush") });
            if (p.Puerto is 80 or 443 or 8000 or 8080 or 8443 or 5000)
            {
                var url = $"{(p.Puerto is 443 or 8443 ? "https" : "http")}://{d.Ip}:{p.Puerto}/";
                var b = new HyperlinkButton { Content = $"Abrir panel {url}", Padding = new Thickness(0) };
                b.Click += (_, _) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                panel.Children.Add(b);
            }
            c.Add(new Border { Padding = new Thickness(10), CornerRadius = new CornerRadius(6), Background = DispositivoItem.R("ControlFillColorDefaultBrush"), Child = panel });
        }
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoRL.Severity = s; InfoRL.Title = t; InfoRL.Message = m; InfoRL.IsOpen = true;
    }
}
