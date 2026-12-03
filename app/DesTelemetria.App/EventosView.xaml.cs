using System.Collections.ObjectModel;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

public sealed class EventoItem
{
    public EventoItem(EventoSeg e) { E = e; }
    public EventoSeg E { get; }
    public string FechaTexto => E.Fecha.ToString("dd/MM/yyyy HH:mm");
    public string HaceTexto => PrivacidadUso.Relativo(E.Fecha);
    public string SevTexto => E.Sev switch { SevEvento.Critico => "CRÍTICO", SevEvento.Alto => "Alto", SevEvento.Medio => "Medio", _ => "Info" };
    public string TituloEv => E.Titulo;
    public string DetalleEv => E.Detalle;
    public string OrigenEv => $"{E.Origen} · evento {E.Id}";
    public Brush ColorSev => R(E.Sev switch { SevEvento.Critico => "SystemFillColorCriticalBrush", SevEvento.Alto => "SystemFillColorCautionBrush", _ => "TextFillColorSecondaryBrush" });
    public Brush FondoSev => R(E.Sev switch { SevEvento.Critico => "SystemFillColorCriticalBackgroundBrush", SevEvento.Alto => "SystemFillColorCautionBackgroundBrush", _ => "ControlFillColorDefaultBrush" });
    private static Brush R(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}

/// <summary>Herramienta Eventos de seguridad: línea de tiempo de cambios y alertas relevantes.</summary>
public sealed partial class EventosView : UserControl, IVistaHerramienta
{
    public ObservableCollection<EventoItem> Eventos { get; } = new();
    private List<EventoSeg> _todos = new();
    private bool _cargado, _ocupado;

    public EventosView() { InitializeComponent(); }

    public void Activar() { if (!_cargado) { _cargado = true; _ = Cargar(); } }
    public void Desactivar() { }

    public static Resumen CalcularResumen()
    {
        var r = EventosSeguridad.Leer(7, 100);
        var crit = r.Eventos.Count(e => e.Sev == SevEvento.Critico);
        var alto = r.Eventos.Count(e => e.Sev == SevEvento.Alto);
        var extra = r.Inaccesibles.Contains("Security") ? " · registro de seguridad requiere admin" : "";
        return new($"7 días: {crit} críticos · {alto} altos · {r.Eventos.Count} eventos{extra}",
                   crit > 0 ? NivelResumen.Critico : alto > 0 ? NivelResumen.Aviso : NivelResumen.Bien);
    }

    private int Dias => CmbDiasEv.SelectedIndex switch { 0 => 1, 2 => 30, _ => 7 };

    private async Task Cargar()
    {
        if (_ocupado) return;
        _ocupado = true; BarraEv.Visibility = Visibility.Visible;
        try
        {
            var dias = Dias;
            var r = await Task.Run(() => EventosSeguridad.Leer(dias));
            _todos = r.Eventos;
            NumCritEv.Text = _todos.Count(e => e.Sev == SevEvento.Critico).ToString();
            NumAltoEv.Text = _todos.Count(e => e.Sev == SevEvento.Alto).ToString();
            NumMedioEv.Text = _todos.Count(e => e.Sev == SevEvento.Medio && e.Id != 4625).ToString();
            NumFallidosEv.Text = r.Inaccesibles.Contains("Security") ? "—" : _todos.Count(e => e.Id == 4625).ToString();

            InfoEvAcceso.IsOpen = r.Inaccesibles.Count > 0;
            InfoEvAcceso.Title = "Registros sin acceso";
            InfoEvAcceso.Message = $"No se pudieron leer: {string.Join(", ", r.Inaccesibles)}. "
                                   + (r.Inaccesibles.Contains("Security") ? "El registro de seguridad (borrado de registros, cuentas creadas, inicios fallidos) requiere abrir la app como administrador." : "");
            ActualizarBotonTareas();
            InfoEvDesact.IsOpen = r.Desactivados.Count > 0;
            InfoEvDesact.Title = "Registros desactivados en Windows";
            InfoEvDesact.Message = $"{string.Join(", ", r.Desactivados)} está desactivado, así que esos eventos no se guardan. "
                                   + "Pulsa «Registrar tareas programadas» para activarlo (equivale a Visor de eventos > Microsoft > Windows > TaskScheduler > Operational > Habilitar registro).";
            Filtrar();
        }
        catch (Exception ex) { TxtSubEv.Text = "Error: " + ex.Message; }
        finally { _ocupado = false; BarraEv.Visibility = Visibility.Collapsed; }
    }

    private void Filtrar()
    {
        var q = BuscarEv.Text?.Trim() ?? "";
        var s = CmbSevEv.SelectedIndex;
        var f = _todos.Where(e =>
                (s switch { 1 => e.Sev >= SevEvento.Alto, 2 => e.Sev == SevEvento.Critico, _ => true })
                && (q.Length == 0 || e.Titulo.Contains(q, StringComparison.CurrentCultureIgnoreCase) || e.Detalle.Contains(q, StringComparison.CurrentCultureIgnoreCase)))
            .ToList();
        Eventos.Clear();
        foreach (var e in f) Eventos.Add(new EventoItem(e));
        TxtSubEv.Text = f.Count == 0 && _todos.Count == 0
            ? "No hay eventos relevantes en el periodo elegido."
            : $"{f.Count} de {_todos.Count} eventos en {(Dias == 1 ? "las últimas 24 horas" : $"los últimos {Dias} días")}";
    }

    // ------------------------------------------------------------ registro de tareas programadas
    /// <summary>El botón está activo solo si el registro está desactivado.</summary>
    private void ActualizarBotonTareas()
    {
        var activo = EventosSeguridad.RegistroTareasActivo();
        BtnRegistroTareas.IsEnabled = activo == false;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BtnRegistroTareas, activo == true ? "Registro de tareas activo" : "Registrar tareas programadas");
        IconoRegistroTareas.Glyph = activo == true ? Fa.Check : Fa.Calendario;
        ToolTipService.SetToolTip(BtnRegistroTareas, activo switch
        {
            true => "El registro de tareas programadas ya está activado: se guardan las tareas que se crean (evento 106).",
            false => "Activa el registro del Programador de tareas para detectar las tareas programadas que se creen a partir de ahora."
                     + (App.EsAdmin ? "" : " Requiere administrador."),
            _ => "No se pudo consultar el estado del registro."
        });
    }

    private async void RegistroTareas_Click(object sender, RoutedEventArgs e)
    {
        if (!App.EsAdmin)
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Se necesitan permisos de administrador",
                Content = "Activar un registro de eventos de Windows requiere administrador. ¿Relanzar la app como administrador? Volverás a esta herramienta y podrás pulsar el botón.",
                PrimaryButtonText = "Relanzar como administrador", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Primary
            };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary) App.Shell?.RelanzarComoAdmin();
            return;
        }
        try
        {
            await Task.Run(EventosSeguridad.ActivarRegistroTareas);
            InfoEvDesact.Severity = InfoBarSeverity.Success;
            InfoEvDesact.Title = "Registro de tareas programadas activado";
            InfoEvDesact.Message = "A partir de ahora se registrarán las tareas programadas que se creen (evento 106). Las creadas antes no aparecen. Para desactivarlo: Visor de eventos > Microsoft > Windows > TaskScheduler > Operational > Deshabilitar registro.";
            InfoEvDesact.IsOpen = true;
        }
        catch (Exception ex)
        {
            InfoEvDesact.Severity = InfoBarSeverity.Error;
            InfoEvDesact.Title = "No se pudo activar el registro";
            InfoEvDesact.Message = ex.Message;
            InfoEvDesact.IsOpen = true;
        }
        ActualizarBotonTareas();
    }

    private void BuscarEv_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => Filtrar();
    private void CmbSevEv_SelectionChanged(object s, SelectionChangedEventArgs e) { if (ListaEv is not null) Filtrar(); }
    private async void CmbDiasEv_SelectionChanged(object s, SelectionChangedEventArgs e) { if (ListaEv is not null && _cargado) await Cargar(); }
    private async void RecargarEv_Click(object sender, RoutedEventArgs e) => await Cargar();
}
