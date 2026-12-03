using System.ComponentModel;
using System.Runtime.CompilerServices;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;

namespace DesTelemetria;

/// <summary>Fila de la pestaña Procesos. Solo notifica las propiedades que cambian para no recargar la lista.</summary>
public sealed class ProcesoItem : INotifyPropertyChanged
{
    public ProcesoItem(Muestra m) { Pid = m.Pid; Creacion = m.Creacion; Nombre = m.Nombre; Ppid = m.Ppid; }

    public int Pid { get; }
    public long Creacion { get; }
    public int Ppid { get; private set; }
    public string Nombre { get; }
    public string PidTexto => Pid.ToString();

    // estáticos (se rellenan una vez)
    public InfoProceso? Info { get; private set; }
    public string Ruta => Info?.Ruta ?? (Info?.AccesoDenegado == true ? "(acceso denegado: requiere administrador)" : Info?.Nucleo == true ? "(núcleo de Windows)" : "");
    public string Usuario => Info?.Usuario is { } u ? (u.Contains('\\') ? u[(u.IndexOf('\\') + 1)..] : u) : "";
    public string Empresa => Info?.Empresa ?? "";

    public void SetInfo(InfoProceso i)
    {
        Info = i;
        Notificar(nameof(Ruta)); Notificar(nameof(Usuario)); Notificar(nameof(Empresa));
        Notificar(nameof(ProtegidoVis)); Notificar(nameof(ElevadoVis)); Notificar(nameof(UbicacionVis)); Notificar(nameof(UbicacionTexto));
    }

    // dinámicos
    public double Cpu { get; private set; }
    public long Memoria { get; private set; }     // working set privado (como el Administrador de tareas)
    public int Conexiones { get; private set; }
    public Muestra? Ultima { get; private set; }

    public string CpuTexto => Cpu < 0.05 ? "0" : Cpu.ToString(Cpu < 10 ? "0.0" : "0");
    public string MemoriaTexto => Procesos.Bytes(Memoria);
    public string ConexionesTexto => Conexiones == 0 ? "" : Conexiones.ToString();

    public void Actualizar(Muestra m, double cpu, int conexiones)
    {
        Ultima = m;
        if (Ppid != m.Ppid) { Ppid = m.Ppid; }
        if (Math.Abs(Cpu - cpu) > 0.04) { Cpu = cpu; Notificar(nameof(CpuTexto)); }
        if (Memoria != m.WsPrivado) { Memoria = m.WsPrivado; Notificar(nameof(MemoriaTexto)); }
        if (Conexiones != conexiones) { Conexiones = conexiones; Notificar(nameof(ConexionesTexto)); }
    }

    // firma (se calcula en segundo plano)
    public string Firma { get; private set; } = "";
    public bool SinFirma => Firma.StartsWith("Sin firma") || Firma.Contains("NO VÁLIDA") || Firma.StartsWith("Firma no válida");
    public void SetFirma(string f) { Firma = f; Notificar(nameof(Firma)); Notificar(nameof(SinFirmaVis)); }

    // marcas
    private bool _telemetria, _oculto;
    public bool Telemetria { get => _telemetria; set { _telemetria = value; Notificar(nameof(TelemetriaVis)); } }
    public bool Oculto { get => _oculto; set { _oculto = value; Notificar(nameof(OcultoVis)); } }

    public bool EnTemp => Ruta.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase);
    public bool EnPerfil => Ruta.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || Ruta.Contains(@"\Users\", StringComparison.OrdinalIgnoreCase);

    public Visibility TelemetriaVis => _telemetria ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OcultoVis => _oculto ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SinFirmaVis => SinFirma ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProtegidoVis => Info?.Protegido == true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ElevadoVis => Info?.Integridad is "Alta (elevado)" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UbicacionVis => EnTemp || EnPerfil ? Visibility.Visible : Visibility.Collapsed;
    public string UbicacionTexto => EnTemp ? "Temp" : "Perfil";

    public bool Coincide(string q) =>
        Nombre.Contains(q, StringComparison.OrdinalIgnoreCase) || PidTexto == q
        || Ruta.Contains(q, StringComparison.OrdinalIgnoreCase) || Usuario.Contains(q, StringComparison.OrdinalIgnoreCase)
        || Empresa.Contains(q, StringComparison.OrdinalIgnoreCase);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notificar([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
