using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace DesTelemetria;

public sealed class FilaRed : INotifyPropertyChanged
{
    public string Protocolo { get; init; } = "";
    public string Local { get; init; } = "";
    public string Remoto { get; init; } = "";
    public string Estado { get; init; } = "";
    public IPAddress? Ip { get; init; }
    private string _host = "";
    public string Host { get => _host; set { _host = value; PropertyChanged?.Invoke(this, new(nameof(Host))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Ventana emergente con el detalle de un proceso: origen, uso en vivo, módulos en memoria y red.</summary>
public sealed partial class ProcesoWindow : Window
{
    private static readonly string[] Criticos = { "csrss.exe", "wininit.exe", "smss.exe", "lsass.exe", "services.exe", "winlogon.exe", "System", "Registry", "Secure System", "Memory Compression", "LsaIso.exe" };

    private readonly int _pid;
    private readonly long _creacion;
    private readonly string _nombre;
    private readonly bool _oculto;
    private InfoProceso? _info;
    private readonly DispatcherQueueTimer _timer;
    private readonly Stopwatch _reloj = Stopwatch.StartNew();
    private long _cpuPrevio = -1, _ticksPrevio, _lecPrevio, _escPrevio;
    private readonly List<double> _histCpu = new(), _histMem = new();
    private readonly Dictionary<string, TextBlock> _valoresUso = new();
    private List<Modulo> _modulos = new();
    private bool _modulosCargados, _redCargada;
    private List<FilaRed> _red = new();

    public ProcesoWindow(int pid, long creacion, string nombre, InfoProceso? info, string firma, bool telemetria, bool oculto)
    {
        InitializeComponent();
        _pid = pid; _creacion = creacion; _nombre = nombre; _info = info; _oculto = oculto;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(BarraTitulo);
        Tema.Aplicar(this);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1180, 860));
        Title = $"{nombre} (PID {pid}) · des-telemetria";
        TextoTitulo.Text = Title;
        TxtNombre.Text = nombre;

        if (telemetria) Marca("Indicios de telemetría", "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush");
        if (oculto) Marca("OCULTO para el sistema", "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush");

        InfoEstado.IsOpen = false;
        if (oculto) Estado(InfoBarSeverity.Error, "Proceso oculto", "Este proceso está vivo pero no aparece en la lista del kernel. Los datos de uso no están disponibles. Analiza el equipo con Microsoft Defender Offline.");

        CrearFilasUso();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += async (_, _) => await ActualizarUso();
        Closed += (_, _) => _timer.Stop();

        DispatcherQueue.TryEnqueue(async () =>
        {
            await CargarGeneral(firma);
            if (!_oculto) { _timer.Start(); await ActualizarUso(); }
        });
    }

    // ------------------------------------------------------------------ origen
    private async Task CargarGeneral(string firma)
    {
        var (info, muestras, firmaCalc) = await Task.Run(() =>
        {
            var i = Procesos.Info(_pid, _nombre, conLineaComandos: true);
            if (i.Ruta is null && _info?.Ruta is not null) i.Ruta = _info.Ruta;
            var f = string.IsNullOrEmpty(firma) && i.Ruta is not null ? Procesos.Firma(i.Ruta) : firma;
            return (i, Procesos.Muestrear(), f);
        });
        _info = info;
        var yo = muestras.FirstOrDefault(m => m.Pid == _pid && m.Creacion == _creacion);

        TxtDescripcion.Text = string.Join("  ·  ", new[] { info.Descripcion, info.Empresa, info.Version is null ? null : "v" + info.Version }.Where(x => x is not null));
        if (info.Protegido) Marca("Protegido (PPL)", "SystemFillColorSolidNeutralBackgroundBrush", "TextFillColorPrimaryBrush");
        if (info.Integridad == "Alta (elevado)") Marca("Ejecuta como administrador", "SystemFillColorSolidNeutralBackgroundBrush", "TextFillColorPrimaryBrush");
        if (firmaCalc.StartsWith("Sin firma") || firmaCalc.Contains("NO VÁLIDA") || firmaCalc.StartsWith("Firma no válida"))
            Marca(firmaCalc, "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush");
        if (info.Ruta?.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase) == true)
            Marca("Se ejecuta desde Temp", "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush");

        TxtRuta.Text = info.Ruta ?? (info.Nucleo ? "(proceso del núcleo de Windows, sin archivo propio)" : "(no disponible: acceso denegado)");
        TxtComando.Text = info.LineaComandos ?? (info.Nucleo ? "(no aplica)" : App.EsAdmin ? "(no disponible: proceso protegido)" : "(no disponible: abre la app como administrador)");

        // Cadena de padres (validando la hora de creación para no confundir PIDs reutilizados)
        Cadena.Children.Clear();
        var porPid = muestras.GroupBy(m => m.Pid).ToDictionary(g => g.Key, g => g.First());
        var cadena = new List<string>();
        var actual = yo;
        for (var n = 0; actual is not null && n < 16; n++)
        {
            if (!porPid.TryGetValue(actual.Ppid, out var padre) || actual.Ppid == actual.Pid || (padre.Creacion > actual.Creacion && padre.Pid > 4))
            {
                if (actual.Ppid != 0) cadena.Add($"PID {actual.Ppid}  (el proceso padre ya terminó)");
                break;
            }
            var ruta = Procesos.Info(padre.Pid, padre.Nombre).Ruta;
            cadena.Add($"{padre.Nombre}  (PID {padre.Pid}){(ruta is null ? "" : "  ·  " + ruta)}");
            actual = padre;
        }
        if (yo is null) cadena.Add(_oculto ? "(desconocido: el proceso está oculto)" : "(el proceso ya terminó)");
        cadena.Reverse();
        for (var i = 0; i < cadena.Count; i++)
            Cadena.Children.Add(new TextBlock { Text = new string(' ', i * 3) + (i == 0 ? "" : "└ ") + cadena[i], FontSize = 12, IsTextSelectionEnabled = true, FontFamily = new FontFamily("Cascadia Mono, Consolas") });
        Cadena.Children.Add(new TextBlock { Text = new string(' ', cadena.Count * 3) + "└ " + _nombre + $"  (PID {_pid})  ← este proceso", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontFamily = new FontFamily("Cascadia Mono, Consolas") });

        var hijos = muestras.Where(m => m.Ppid == _pid && m.Creacion >= _creacion).Select(m => $"{m.Nombre} ({m.Pid})").ToList();
        TxtHijos.Text = hijos.Count == 0 ? "Ninguno" : string.Join(",  ", hijos);

        // Datos
        var inicio = Procesos.FechaCreacion(_creacion);
        var datos = new List<(string, string)>
        {
            ("PID", _pid.ToString()),
            ("Proceso padre (PID)", yo?.Ppid.ToString() ?? "-"),
            ("Usuario", info.Usuario ?? "(no disponible)"),
            ("Nivel de integridad", info.Integridad ?? "-"),
            ("Sesión", yo?.Sesion.ToString() ?? "-"),
            ("Arquitectura", info.Nucleo ? "Núcleo" : info.Bits32 ? "32 bits (WOW64)" : "64 bits"),
            ("Protegido (PPL)", info.Protegido ? "Sí" : "No"),
            ("Iniciado", inicio == DateTime.MinValue || _creacion <= 0 ? "-" : $"{inicio:dd/MM/yyyy HH:mm:ss}  (hace {Duracion(DateTime.Now - inicio)})"),
            ("Firma digital", string.IsNullOrEmpty(firmaCalc) ? "-" : firmaCalc),
            ("Empresa", info.Empresa ?? "-"),
            ("Descripción", info.Descripcion ?? "-"),
            ("Versión", info.Version ?? "-"),
        };
        if (info.Ruta is not null && File.Exists(info.Ruta))
        {
            var fi = new FileInfo(info.Ruta);
            datos.Add(("Tamaño del ejecutable", Procesos.Bytes(fi.Length)));
            datos.Add(("Fecha del ejecutable", $"creado {fi.CreationTime:dd/MM/yyyy HH:mm} · modificado {fi.LastWriteTime:dd/MM/yyyy HH:mm}"));
        }
        GridDatos.RowDefinitions.Clear(); GridDatos.Children.Clear();
        for (var i = 0; i < datos.Count; i++)
        {
            GridDatos.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = datos[i].Item1, Foreground = Recurso("TextFillColorSecondaryBrush") };
            var v = new TextBlock { Text = datos[i].Item2, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(k, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            GridDatos.Children.Add(k); GridDatos.Children.Add(v);
        }
    }

    private static string Duracion(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min {t.Seconds} s";

    // ------------------------------------------------------------------ uso en vivo
    private static readonly string[] CamposUso =
    {
        "Memoria privada en RAM", "Conjunto de trabajo (total)", "Pico de conjunto de trabajo", "Memoria comprometida (privada)",
        "Memoria virtual reservada", "Hilos", "Handles abiertos", "Fallos de página",
        "Prioridad base", "Leído del disco/red (total)", "Escrito (total)", "Lectura / Escritura por segundo",
        "Tiempo de CPU acumulado", "Conexiones de red"
    };

    private void CrearFilasUso()
    {
        for (var i = 0; i < CamposUso.Length; i++)
        {
            var fila = i / 2; var col = (i % 2) * 2;
            if (GridUso.RowDefinitions.Count <= fila) GridUso.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = CamposUso[i], Foreground = Recurso("TextFillColorSecondaryBrush") };
            var v = new TextBlock { Text = "–", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            Grid.SetRow(k, fila); Grid.SetColumn(k, col); Grid.SetRow(v, fila); Grid.SetColumn(v, col + 1);
            GridUso.Children.Add(k); GridUso.Children.Add(v);
            _valoresUso[CamposUso[i]] = v;
        }
    }

    private async Task ActualizarUso()
    {
        var datos = await Task.Run(() =>
        {
            var m = Procesos.Muestrear().FirstOrDefault(x => x.Pid == _pid && x.Creacion == _creacion);
            var red = m is null ? 0 : Procesos.Conexiones().Count(c => c.Pid == _pid);
            return (m, red);
        });
        var (m, red) = datos;
        if (m is null)
        {
            _timer.Stop();
            Estado(InfoBarSeverity.Error, "El proceso terminó", "Ya no está en ejecución. Los datos mostrados son los últimos disponibles.");
            return;
        }
        var ahora = _reloj.Elapsed.Ticks;
        var dt = _ticksPrevio == 0 ? 0 : ahora - _ticksPrevio;
        double cpu = 0;
        if (_cpuPrevio >= 0 && dt > 0) cpu = Math.Clamp(100.0 * (m.TiempoCpu - _cpuPrevio) / (dt * (double)Environment.ProcessorCount), 0, 100);
        var seg = dt / 1e7;
        var lecS = seg > 0 && _ticksPrevio != 0 ? (m.Lecturas - _lecPrevio) / seg : 0;
        var escS = seg > 0 && _ticksPrevio != 0 ? (m.Escrituras - _escPrevio) / seg : 0;
        _cpuPrevio = m.TiempoCpu; _ticksPrevio = ahora; _lecPrevio = m.Lecturas; _escPrevio = m.Escrituras;

        UsoCpu.Text = $"{cpu:0.0} %";
        UsoMem.Text = Procesos.Bytes(m.WsPrivado);
        Set("Memoria privada en RAM", Procesos.Bytes(m.WsPrivado));
        Set("Conjunto de trabajo (total)", Procesos.Bytes(m.WorkingSet));
        Set("Pico de conjunto de trabajo", Procesos.Bytes(m.PicoWs));
        Set("Memoria comprometida (privada)", Procesos.Bytes(m.BytesPrivados));
        Set("Memoria virtual reservada", Procesos.Bytes(m.Virtual));
        Set("Hilos", m.Hilos.ToString("N0"));
        Set("Handles abiertos", m.Handles.ToString("N0"));
        Set("Fallos de página", m.FallosPagina.ToString("N0"));
        Set("Prioridad base", m.Prioridad.ToString());
        Set("Leído del disco/red (total)", Procesos.Bytes(m.Lecturas));
        Set("Escrito (total)", Procesos.Bytes(m.Escrituras));
        Set("Lectura / Escritura por segundo", $"{Procesos.Bytes((long)lecS)}/s  ·  {Procesos.Bytes((long)escS)}/s");
        Set("Tiempo de CPU acumulado", TimeSpan.FromTicks(m.TiempoCpu).ToString(@"hh\:mm\:ss\.ff"));
        Set("Conexiones de red", red.ToString());

        Agregar(_histCpu, cpu); Agregar(_histMem, m.WsPrivado);
        Dibujar(GraficoCpu, _histCpu, Math.Max(10, _histCpu.Max() * 1.2));
        Dibujar(GraficoMem, _histMem, Math.Max(1, _histMem.Max() * 1.2));
    }

    private void Set(string k, string v) { if (_valoresUso.TryGetValue(k, out var t)) t.Text = v; }

    private static void Agregar(List<double> l, double v) { l.Add(v); if (l.Count > 60) l.RemoveAt(0); }

    private void Dibujar(Canvas c, List<double> datos, double max)
    {
        c.Children.Clear();
        var w = c.ActualWidth; var h = c.ActualHeight;
        if (w <= 0 || datos.Count < 2) return;
        var acento = Recurso("AccentFillColorDefaultBrush");
        var pts = new PointCollection();
        var relleno = new PointCollection { new(w - (datos.Count - 1) * w / 59.0, h) };
        for (var i = 0; i < datos.Count; i++)
        {
            var x = w - (datos.Count - 1 - i) * w / 59.0;
            var y = h - Math.Min(1, datos[i] / max) * (h - 4);
            pts.Add(new(x, y)); relleno.Add(new(x, y));
        }
        relleno.Add(new(w, h));
        c.Children.Add(new Polygon { Points = relleno, Fill = acento, Opacity = 0.18 });
        c.Children.Add(new Polyline { Points = pts, Stroke = acento, StrokeThickness = 2 });
    }

    // ------------------------------------------------------------------ pestañas
    private async void Pestanas_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag as string;
        PanelGeneral.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        PanelUso.Visibility = tag == "Uso" ? Visibility.Visible : Visibility.Collapsed;
        PanelModulos.Visibility = tag == "Modulos" ? Visibility.Visible : Visibility.Collapsed;
        PanelRed.Visibility = tag == "Red" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "Modulos" && !_modulosCargados) await CargarModulos();
        if (tag == "Red" && !_redCargada) await CargarRed();
    }

    private async Task CargarModulos()
    {
        _modulosCargados = true;
        TxtModulos.Text = "Leyendo módulos cargados en la memoria del proceso…";
        string? error = null;
        _modulos = await Task.Run(() => Procesos.Modulos(_pid, out error));
        var total = _modulos.Sum(m => m.Tamano);
        var usuario = _modulos.Count(m => m.Ruta.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || m.Ruta.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase));
        TxtModulos.Text = error ?? $"{_modulos.Count} módulos (DLL) cargados · {Procesos.Bytes(total)} de imágenes en memoria"
                                    + (usuario > 0 ? $" · {usuario} cargados desde carpetas de usuario/Temp" : "");
        FiltrarModulos();
    }

    private void FiltrarModulos()
    {
        var q = BuscarModulo.Text?.Trim() ?? "";
        ListaModulos.ItemsSource = _modulos.Where(m => q.Length == 0 || m.Ruta.Contains(q, StringComparison.OrdinalIgnoreCase) || (m.Empresa?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                                           .OrderBy(m => m.Nombre, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void BuscarModulo_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => FiltrarModulos();
    private async void CargarModulos_Click(object sender, RoutedEventArgs e) => await CargarModulos();

    private async Task CargarRed()
    {
        _redCargada = true;
        var con = await Task.Run(() => Procesos.Conexiones().Where(c => c.Pid == _pid).ToList());
        _red = con.OrderBy(c => c.Estado == "LISTEN" || c.Remoto.Length == 0).ThenBy(c => c.Remoto)
                  .Select(c => new FilaRed { Protocolo = c.Protocolo, Local = c.Local, Remoto = c.Remoto, Estado = c.Estado, Ip = c.IpRemota })
                  .ToList();
        var externas = con.Count(c => c.IpRemota is { } ip && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any));
        TxtRed.Text = con.Count == 0 ? "Sin conexiones de red abiertas en este momento." : $"{con.Count} conexiones · {externas} hacia direcciones remotas";
        ListaRed.ItemsSource = _red;
    }

    private async void CargarRed_Click(object sender, RoutedEventArgs e) => await CargarRed();

    private async void ResolverNombres_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in _red.Where(f => f.Ip is not null && !IPAddress.IsLoopback(f.Ip) && !f.Ip.Equals(IPAddress.Any) && !f.Ip.Equals(IPAddress.IPv6Any)))
        {
            f.Host = "resolviendo…";
            try
            {
                var t = Dns.GetHostEntryAsync(f.Ip!);
                f.Host = await Task.WhenAny(t, Task.Delay(3000)) == t ? t.Result.HostName : "(sin respuesta)";
            }
            catch { f.Host = "(sin nombre)"; }
        }
    }

    // ------------------------------------------------------------------ acciones
    private void AbrirUbicacion_Click(object sender, RoutedEventArgs e)
    {
        if (_info?.Ruta is { } r && File.Exists(r)) Process.Start("explorer.exe", $"/select,\"{r}\"");
    }

    private async void Terminar_Click(object sender, RoutedEventArgs e)
    {
        if (await ConfirmarYTerminar(Raiz.XamlRoot, _pid, _nombre, _info?.Ruta))
            Estado(InfoBarSeverity.Warning, "Proceso terminado", "Se envió la orden de terminar el proceso.");
    }

    /// <summary>Pide confirmación y termina el proceso. Se niega con los procesos críticos de Windows.</summary>
    public static async Task<bool> ConfirmarYTerminar(XamlRoot root, int pid, string nombre, string? ruta)
    {
        if (Criticos.Contains(nombre, StringComparer.OrdinalIgnoreCase) || pid <= 4)
        {
            await new ContentDialog
            {
                XamlRoot = root, Title = "Proceso crítico del sistema",
                Content = $"{nombre} es esencial para Windows: terminarlo provoca un cierre inmediato del sistema (pantalla azul). No se permite desde aquí.",
                CloseButtonText = "Entendido"
            }.ShowAsync();
            return false;
        }
        var dlg = new ContentDialog
        {
            XamlRoot = root,
            Title = $"¿Terminar {nombre} (PID {pid})?",
            Content = $"Se cerrará de inmediato, sin guardar datos.\n{ruta}\n\nSi es un servicio o un componente de Windows, puede volver a iniciarse o afectar al sistema.",
            PrimaryButtonText = "Terminar", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return false;
        try { await Task.Run(() => Procesos.Terminar(pid)); return true; }
        catch (Exception ex)
        {
            await new ContentDialog { XamlRoot = root, Title = "No se pudo terminar", Content = ex.Message, CloseButtonText = "Cerrar" }.ShowAsync();
            return false;
        }
    }

    // ------------------------------------------------------------------ utilidades
    private void Marca(string texto, string fondo, string color) =>
        Marcas.Children.Add(new Border
        {
            Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(4), Background = Recurso(fondo),
            Child = new TextBlock { Text = texto, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Recurso(color) }
        });

    private void Estado(InfoBarSeverity s, string t, string m)
    {
        InfoEstado.Severity = s; InfoEstado.Title = t; InfoEstado.Message = m; InfoEstado.IsOpen = true;
    }

    private static Brush Recurso(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}
