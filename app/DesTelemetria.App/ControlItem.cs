using System.ComponentModel;
using System.Runtime.CompilerServices;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>Fila de la lista: un control del catálogo con su estado actual y el estado deseado por el usuario.</summary>
public sealed class ControlItem : INotifyPropertyChanged
{
    public ControlItem(Control c) { C = c; }

    public Control C { get; }
    public string Id => C.Id;
    public string Titulo => C.Titulo;
    public string Subtitulo => $"{C.Id}  ·  {C.Categoria.Replace("Escaneo - ", "").Replace("Windows - ", "Windows · ")}";
    public string Nivel => C.Nivel;
    public string Severidad => C.Severidad;

    private Estado _estado = Estado.NA;
    public Estado Estado => _estado;
    public string Actual { get; private set; } = "";
    public string Esperado { get; private set; } = "";
    public bool TieneRespaldo { get; private set; }

    public void Actualizar(ResultadoEstado r, bool tieneRespaldo)
    {
        _estado = r.Estado; Actual = r.Actual; Esperado = r.Esperado; TieneRespaldo = tieneRespaldo;
        _deseado = r.Estado == Estado.OK;
        Notificar(null); // refresca todas las propiedades
    }

    private bool _deseado;
    /// <summary>true = telemetría bloqueada (control aplicado).</summary>
    public bool Deseado
    {
        get => _deseado;
        set
        {
            if (_deseado == value) return;
            _deseado = value;
            Notificar(); Notificar(nameof(Pendiente)); Notificar(nameof(PendienteVisibility));
        }
    }

    public bool Protegido => _estado == Estado.OK;
    public bool Pendiente => PuedeAlternar && _deseado != Protegido;

    public bool PuedeAlternar =>
        !C.EsManual
        && _estado is Estado.OK or Estado.EXPUESTO
        && (!C.RequiereAdmin || App.EsAdmin)
        && (_estado == Estado.EXPUESTO || TieneRespaldo);

    public string MotivoBloqueo =>
        C.EsManual ? "Se configura a mano dentro de la app (ver detalle)."
        : _estado == Estado.NA ? "No aplica en este equipo."
        : C.RequiereAdmin && !App.EsAdmin ? "Requiere ejecutar la app como administrador."
        : _estado == Estado.OK && !TieneRespaldo ? "Ya estaba protegido antes; no hay respaldo para restaurar."
        : _estado == Estado.OK ? "Desactiva para restaurar el valor original." : "Activa para bloquear.";

    public string EstadoTexto => _estado switch
    {
        Estado.OK => "Protegido",
        Estado.EXPUESTO => "Expuesto",
        Estado.REVISAR => "Revisar",
        Estado.NA => "N/A",
        _ => "Error"
    };

    public Visibility ToggleVisibility => !C.EsManual && _estado != Estado.NA ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ManualVisibility => C.EsManual ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PendienteVisibility => Pendiente ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AdminVisibility => C.RequiereAdmin ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NuevoVisibility => C.Nuevo == true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EscaneoVisibility => C.Origen == "Escaneo" ? Visibility.Visible : Visibility.Collapsed;

    public Brush EstadoFondo => Recurso(_estado switch
    {
        Estado.OK => "SystemFillColorSuccessBackgroundBrush",
        Estado.EXPUESTO or Estado.ERROR => "SystemFillColorCriticalBackgroundBrush",
        Estado.REVISAR => "SystemFillColorCautionBackgroundBrush",
        _ => "SystemFillColorSolidNeutralBackgroundBrush"
    });

    public Brush EstadoColor => Recurso(_estado switch
    {
        Estado.OK => "SystemFillColorSuccessBrush",
        Estado.EXPUESTO or Estado.ERROR => "SystemFillColorCriticalBrush",
        Estado.REVISAR => "SystemFillColorCautionBrush",
        _ => "TextFillColorTertiaryBrush"
    });

    public Brush SeveridadColor => Recurso(C.Severidad switch
    {
        "Alta" => "SystemFillColorCriticalBrush",
        "Media" => "SystemFillColorCautionBrush",
        _ => "ControlStrongStrokeColorDefaultBrush"
    });

    private static Brush Recurso(string clave) =>
        Application.Current.Resources.TryGetValue(clave, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notificar([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
