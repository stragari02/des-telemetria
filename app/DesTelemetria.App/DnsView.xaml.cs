using System.Collections.ObjectModel;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DesTelemetria;

public sealed class AppDnsItem
{
    public AppDnsItem(AppDns a) { A = a; }
    public AppDns A { get; }
    public string NombreApp => A.Nombre;
    public string SubApp => $"{A.Dominios.Count} dominios · {A.Consultas} consultas";
    public string TelemTexto => $"{A.Telemetria} telemetría";
    public Visibility TelemVis => A.Telemetria > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class DominioItem
{
    public DominioItem(DominioConsultado d) { D = d; }
    public DominioConsultado D { get; }
    public string Dominio => D.Nombre;
    public string IpsTexto => D.Ips.Count == 0 ? "sin respuesta / bloqueado" : string.Join(", ", D.Ips);
    public string VecesTexto => $"{D.Veces}×";
    public string UltimaTexto => PrivacidadUso.Relativo(D.Ultima);
    public Visibility TelemVis => D.Telemetria ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Herramienta Consultas DNS por app: qué dominios intenta contactar cada programa.</summary>
public sealed partial class DnsView : UserControl, IVistaHerramienta
{
    public ObservableCollection<AppDnsItem> Apps { get; } = new();
    private readonly Dictionary<int, string> _nombres = new();
    private List<AppDns> _datos = new();
    private DispatcherQueueTimer? _timer;
    private bool _ocupado;

    public DnsView() { InitializeComponent(); }

    public static Resumen CalcularResumen()
    {
        if (ConsultasDns.Activo() != true) return new("Registro DNS desactivado: ábrelo y pulsa «Activar registro DNS»", NivelResumen.Aviso);
        var datos = ConsultasDns.Leer(TimeSpan.FromHours(24), Contexto.Firmas.DominiosTelemetria, new Dictionary<int, string>(), 20000);
        var dom = datos.SelectMany(a => a.Dominios.Values).ToList();
        var tel = dom.Where(d => d.Telemetria).Select(d => d.Nombre).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return new($"24 h: {datos.Count} apps · {dom.Select(d => d.Nombre).Distinct(StringComparer.OrdinalIgnoreCase).Count()} dominios · {tel} de telemetría",
                   tel > 0 ? NivelResumen.Aviso : NivelResumen.Bien);
    }

    // ------------------------------------------------------------ ciclo de vida
    public void Activar()
    {
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(10);
            _timer.Tick += async (_, _) => await Cargar();
        }
        _timer.Start();
        _ = Cargar();
    }

    public void Desactivar() => _timer?.Stop();

    private TimeSpan Periodo => CmbPeriodoDns.SelectedIndex switch { 0 => TimeSpan.FromHours(1), 2 => TimeSpan.FromDays(7), _ => TimeSpan.FromHours(24) };

    private async Task Cargar()
    {
        if (_ocupado) return;
        _ocupado = true;
        try
        {
            var activo = ConsultasDns.Activo();
            ActualizarEstado(activo);
            if (activo != true) { Apps.Clear(); return; }
            var periodo = Periodo;
            _datos = await Task.Run(() => ConsultasDns.Leer(periodo, Contexto.Firmas.DominiosTelemetria, _nombres));
            var dom = _datos.SelectMany(a => a.Dominios.Values).ToList();
            NumAppsDns.Text = _datos.Count.ToString();
            NumDominiosDns.Text = dom.Select(d => d.Nombre).Distinct(StringComparer.OrdinalIgnoreCase).Count().ToString();
            NumTelemDns.Text = dom.Where(d => d.Telemetria).Select(d => d.Nombre).Distinct(StringComparer.OrdinalIgnoreCase).Count().ToString();
            NumConsultasDns.Text = dom.Sum(d => d.Veces).ToString("N0");
            Filtrar();
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo leer el registro DNS", ex.Message); }
        finally { _ocupado = false; }
    }

    private void Filtrar()
    {
        var q = BuscarDns.Text?.Trim() ?? "";
        var solo = TglSoloTelemetria.IsOn;
        var sel = (ListaAppsDns.SelectedItem as AppDnsItem)?.A.Nombre;
        var f = _datos.Where(a => (!solo || a.Telemetria > 0)
                               && (q.Length == 0 || a.Nombre.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Dominios.Keys.Any(k => k.Contains(q, StringComparison.OrdinalIgnoreCase))))
                      .ToList();
        Apps.Clear();
        foreach (var a in f) Apps.Add(new AppDnsItem(a));
        TxtSubDns.Text = $"{f.Count} apps · se actualiza cada 10 s";
        var re = Apps.FirstOrDefault(x => x.A.Nombre == sel) ?? Apps.FirstOrDefault();
        ListaAppsDns.SelectedItem = re;
        MostrarDominios();
    }

    private void MostrarDominios()
    {
        if (ListaAppsDns.SelectedItem is not AppDnsItem i)
        {
            DetTituloDns.Text = "Selecciona una app"; ListaDominios.ItemsSource = null;
            BtnBloquearDns.IsEnabled = BtnCopiarDns.IsEnabled = false;
            return;
        }
        var q = BuscarDns.Text?.Trim() ?? "";
        var doms = i.A.Dominios.Values
            .Where(d => (!TglSoloTelemetria.IsOn || d.Telemetria) && (q.Length == 0 || d.Nombre.Contains(q, StringComparison.OrdinalIgnoreCase) || i.A.Nombre.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(d => d.Telemetria).ThenByDescending(d => d.Veces).Select(d => new DominioItem(d)).ToList();
        DetTituloDns.Text = $"{i.A.Nombre} · {i.A.Dominios.Count} dominios";
        ListaDominios.ItemsSource = doms;
        BtnCopiarDns.IsEnabled = true;
        BtnBloquearDns.IsEnabled = App.EsAdmin && !i.A.Nombre.StartsWith("PID ") && RutaDe(i.A) is not null;
        ToolTipService.SetToolTip(BtnBloquearDns, !App.EsAdmin ? "Requiere administrador" : "Bloquea toda conexión saliente de esta app con el firewall (con respaldo; se deshace desde Red).");
    }

    private string? RutaDe(AppDns a)
    {
        foreach (var pid in a.Pids)
        {
            var m = Procesos.Muestrear().FirstOrDefault(x => x.Pid == pid);
            if (m is not null && Procesos.Info(m.Pid, m.Nombre).Ruta is { } r) return r;
        }
        return null;
    }

    // ------------------------------------------------------------ registro DNS
    private void ActualizarEstado(bool? activo)
    {
        BtnRegistroDns.IsEnabled = activo == false;
        Fa.Nombrar(BtnRegistroDns, activo == true ? "Registro DNS activo" : "Activar registro DNS");
        IconoRegistroDns.Glyph = activo == true ? Fa.Check : Fa.Interruptor;
        InfoDnsEstado.IsOpen = activo != true;
        InfoDnsEstado.Severity = InfoBarSeverity.Warning;
        InfoDnsEstado.Title = "El registro de consultas DNS de Windows está desactivado";
        InfoDnsEstado.Message = "Windows no guarda las consultas DNS por defecto. Pulsa «Activar registro DNS» (requiere administrador): a partir de ese momento se registrará qué dominios consulta cada app. Ocupa como máximo 32 MB (circular) y solo queda en tu equipo.";
    }

    private async void RegistroDns_Click(object sender, RoutedEventArgs e)
    {
        if (!App.EsAdmin)
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "Se necesitan permisos de administrador",
                Content = "Activar un registro de eventos de Windows requiere administrador. ¿Relanzar la app como administrador? Volverás a esta herramienta.",
                PrimaryButtonText = "Relanzar como administrador", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Primary
            };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary) App.Shell?.RelanzarComoAdmin();
            return;
        }
        try
        {
            await Task.Run(ConsultasDns.Activar);
            Info(InfoBarSeverity.Success, "Registro DNS activado", "Navega un poco o deja las apps abiertas: en unos segundos empezarán a aparecer las consultas. Para desactivarlo: Visor de eventos > Microsoft > Windows > DNS Client Events > Operational.");
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo activar", ex.Message); }
        await Cargar();
    }

    // ------------------------------------------------------------ acciones
    private async void BloquearDns_Click(object sender, RoutedEventArgs e)
    {
        if (ListaAppsDns.SelectedItem is not AppDnsItem i || RutaDe(i.A) is not { } ruta) return;
        var app = new AppRed { Clave = ruta.ToLowerInvariant(), Nombre = i.A.Nombre, Ruta = ruta };
        if (Red.MotivoNoBloquear(app) is { } motivo) { Info(InfoBarSeverity.Warning, "No se puede bloquear", motivo); return; }
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"¿Bloquear Internet a {i.A.Nombre}?",
            Content = $"{ruta}\n\nLa app no podrá conectarse a ningún dominio. Se guarda un respaldo; puedes desbloquearla desde la herramienta Red.",
            PrimaryButtonText = "Bloquear", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try { await Task.Run(() => Red.Bloquear(app, Contexto.Respaldos)); Info(InfoBarSeverity.Success, $"{i.A.Nombre} bloqueada", "Regla de firewall de salida creada."); }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo bloquear", ex.Message); }
    }

    private void CopiarDns_Click(object sender, RoutedEventArgs e)
    {
        if (ListaAppsDns.SelectedItem is not AppDnsItem i) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(string.Join(Environment.NewLine, i.A.Dominios.Keys.OrderBy(x => x)));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    private void ListaAppsDns_SelectionChanged(object sender, SelectionChangedEventArgs e) => MostrarDominios();
    private void BuscarDns_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => Filtrar();
    private void TglSoloTelemetria_Toggled(object s, RoutedEventArgs e) { if (ListaAppsDns is not null) Filtrar(); }
    private async void CmbPeriodoDns_SelectionChanged(object s, SelectionChangedEventArgs e) { if (ListaAppsDns is not null && _timer is not null) await Cargar(); }
    private async void RecargarDns_Click(object sender, RoutedEventArgs e) => await Cargar();

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoDns.Severity = s; InfoDns.Title = t; InfoDns.Message = m; InfoDns.IsOpen = true;
    }
}
