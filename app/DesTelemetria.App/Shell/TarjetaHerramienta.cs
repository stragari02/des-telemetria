using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>Modelo de una tarjeta del inicio.</summary>
public sealed class TarjetaHerramienta : INotifyPropertyChanged
{
    public TarjetaHerramienta(Herramienta h) { H = h; }

    public Herramienta H { get; }
    public string Nombre => H.Nombre;
    public string Descripcion => H.Descripcion;
    public string Glifo => H.Glifo;
    public string AccionTexto => H.AccionRapida ?? "";
    public Visibility AccionVisibility => H.AccionRapida is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AdminVisibility => !App.EsAdmin && H.NotaAdmin.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string NotaAdmin => H.NotaAdmin;

    private Resumen? _resumen;
    private bool _cargando;

    public bool Cargando
    {
        get => _cargando;
        set { _cargando = value; Notificar(); Notificar(nameof(CargandoVisibility)); Notificar(nameof(AccionHabilitada)); }
    }

    public Visibility CargandoVisibility => _cargando ? Visibility.Visible : Visibility.Collapsed;
    public bool AccionHabilitada => !_cargando;

    public Resumen? Resumen
    {
        get => _resumen;
        set { _resumen = value; Notificar(nameof(ResumenTexto)); Notificar(nameof(ResumenColor)); Notificar(nameof(ResumenFondo)); }
    }

    public string ResumenTexto => _resumen?.Texto ?? (_cargando ? "Calculando…" : "Sin datos");

    public Brush ResumenColor => Recurso((_resumen?.Nivel ?? NivelResumen.Neutro) switch
    {
        NivelResumen.Bien => "SystemFillColorSuccessBrush",
        NivelResumen.Aviso => "SystemFillColorCautionBrush",
        NivelResumen.Critico => "SystemFillColorCriticalBrush",
        _ => "TextFillColorSecondaryBrush"
    });

    public Brush ResumenFondo => Recurso((_resumen?.Nivel ?? NivelResumen.Neutro) switch
    {
        NivelResumen.Bien => "SystemFillColorSuccessBackgroundBrush",
        NivelResumen.Aviso => "SystemFillColorCautionBackgroundBrush",
        NivelResumen.Critico => "SystemFillColorCriticalBackgroundBrush",
        _ => "ControlFillColorDefaultBrush"
    });

    private static Brush Recurso(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notificar([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
