using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DesTelemetria;

public sealed partial class ProcesosView : UserControl, IVistaHerramienta
{
    public void Activar() => Iniciar();
    public void Desactivar() => Detener();

    public static Resumen CalcularResumen()
    {
        var m = Procesos.Muestrear();
        (long, long, long) prev = default;
        Procesos.Sistema(ref prev);
        Thread.Sleep(300);
        var s = Procesos.Sistema(ref prev);
        var ram = s.RamUsada * 100.0 / Math.Max(1, s.RamTotal);
        return new($"{m.Count} procesos · CPU {s.Cpu:0}% · RAM {ram:0}%",
                   ram > 90 || s.Cpu > 90 ? NivelResumen.Aviso : NivelResumen.Neutro);
    }

    public ObservableCollection<ProcesoItem> Vista { get; } = new();

    private readonly Dictionary<(int, long), ProcesoItem> _items = new();
    private readonly Dictionary<(int, long), long> _cpuPrevio = new();
    private readonly HashSet<(int, long)> _ocultos = new();
    private readonly Dictionary<int, ProcesoWindow> _ventanas = new();
    private readonly ConcurrentQueue<string> _colaFirmas = new();
    private readonly Stopwatch _reloj = Stopwatch.StartNew();
    private (long, long, long) _sistemaPrevio;
    private long _ticksPrevio;
    private DispatcherQueueTimer? _timer;
    private bool _actualizando, _trabajadorFirmas;
    private string _orden = "Memoria";
    private bool _desc = true;
    private List<Regex> _patronesTelemetria = new();
    private List<string> _palabrasTelemetria = new();

    public ProcesosView()
    {
        InitializeComponent();
        InfoAdmin.IsOpen = !App.EsAdmin;
        Configurar(Contexto.Raiz);
        Unloaded += (_, _) => Detener();
    }

    public void Configurar(string raiz)
    {
        try
        {
            var f = Firmas.Cargar(Path.Combine(raiz, "firmas.json"));
            _patronesTelemetria = f.Ejecutables.Select(Motor.Comodin).ToList();
            _palabrasTelemetria = f.PalabrasFuertes;
        }
        catch { /* sin firmas: no se marcan procesos de telemetría */ }
    }

    // ------------------------------------------------------------------ ciclo de vida
    public void Iniciar()
    {
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(2);
            _timer.Tick += async (_, _) => await Refrescar();
        }
        _timer.Start();
        _ = Refrescar();
    }

    public void Detener() => _timer?.Stop();

    // ------------------------------------------------------------------ refresco en vivo
    private async Task Refrescar()
    {
        if (_actualizando || BtnPausa.IsChecked == true) return;
        _actualizando = true;
        try
        {
            var conocidos = new HashSet<(int, long)>(_items.Keys);
            var previo = _sistemaPrevio;
            var datos = await Task.Run(() =>
            {
                var muestras = Procesos.Muestrear();
                var conex = Procesos.Conexiones().GroupBy(c => c.Pid).ToDictionary(g => g.Key, g => g.Count());
                var sis = Procesos.Sistema(ref previo);
                var nuevos = muestras.Where(m => !conocidos.Contains(m.Clave))
                                     .ToDictionary(m => m.Clave, m => Procesos.Info(m.Pid, m.Nombre));
                return (muestras, conex, sis, nuevos);
            });
            _sistemaPrevio = previo;
            Aplicar(datos.muestras, datos.conex, datos.nuevos, datos.sis);
        }
        catch (Exception ex) { Subtitulo.Text = "Error al leer procesos: " + ex.Message; }
        finally { _actualizando = false; }
    }

    private void Aplicar(List<Muestra> muestras, Dictionary<int, int> conex, Dictionary<(int, long), InfoProceso> nuevos,
                         (double Cpu, ulong RamUsada, ulong RamTotal) sis)
    {
        var ahora = _reloj.Elapsed.Ticks;          // 100 ns
        var dt = _ticksPrevio == 0 ? 0 : ahora - _ticksPrevio;
        _ticksPrevio = ahora;
        var nucleos = Environment.ProcessorCount;
        var vivos = new HashSet<(int, long)>();

        foreach (var m in muestras)
        {
            vivos.Add(m.Clave);
            if (!_items.TryGetValue(m.Clave, out var it))
            {
                it = new ProcesoItem(m);
                _items[m.Clave] = it;
                if (nuevos.TryGetValue(m.Clave, out var info))
                {
                    it.SetInfo(info);
                    it.Telemetria = EsTelemetria(m.Nombre);
                    if (info.Ruta is not null)
                    {
                        if (Procesos.FirmaEnCache(info.Ruta, out var f)) it.SetFirma(f);
                        else _colaFirmas.Enqueue(info.Ruta);
                    }
                }
            }
            double cpu = 0;
            if (m.Pid != 0 && dt > 0 && _cpuPrevio.TryGetValue(m.Clave, out var antes))
                cpu = Math.Clamp(100.0 * (m.TiempoCpu - antes) / (dt * (double)nucleos), 0, 100);
            _cpuPrevio[m.Clave] = m.TiempoCpu;
            it.Actualizar(m, cpu, m.Pid == 0 ? 0 : conex.GetValueOrDefault(m.Pid));
        }

        foreach (var k in _items.Keys.Where(k => !vivos.Contains(k) && !_ocultos.Contains(k)).ToList())
        {
            _items.Remove(k); _cpuPrevio.Remove(k);
        }

        NumProcesos.Text = muestras.Count.ToString();
        TxtHilos.Text = $"Procesos · {muestras.Sum(m => m.Hilos):N0} hilos · {muestras.Sum(m => m.Handles):N0} handles";
        NumCpu.Text = $"{sis.Cpu:0}%";
        NumRam.Text = $"{sis.RamUsada * 100.0 / Math.Max(1, sis.RamTotal):0}%";
        TxtRam.Text = $"Memoria · {Procesos.Bytes((long)sis.RamUsada)} de {Procesos.Bytes((long)sis.RamTotal)}";
        NumSospechosos.Text = _items.Values.Count(i => i.Telemetria || i.SinFirma || i.EnTemp || i.Oculto).ToString();

        Filtrar();
        ProcesarFirmas();
    }

    private bool EsTelemetria(string nombre) =>
        _patronesTelemetria.Any(r => r.IsMatch(nombre))
        || _palabrasTelemetria.Any(p => nombre.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>Verifica firmas en segundo plano, una ruta cada vez, sin bloquear la interfaz.</summary>
    private void ProcesarFirmas()
    {
        if (_trabajadorFirmas || _colaFirmas.IsEmpty) return;
        _trabajadorFirmas = true;
        Task.Run(() =>
        {
            while (_colaFirmas.TryDequeue(out var ruta))
            {
                var f = Procesos.Firma(ruta);
                DispatcherQueue.TryEnqueue(() =>
                {
                    foreach (var it in _items.Values.Where(i => string.Equals(i.Info?.Ruta, ruta, StringComparison.OrdinalIgnoreCase)))
                        it.SetFirma(f);
                });
            }
            _trabajadorFirmas = false;
        });
    }

    // ------------------------------------------------------------------ filtro y orden
    private void Filtrar()
    {
        var q = Buscar.Text?.Trim() ?? "";
        IEnumerable<ProcesoItem> filas = _items.Values;
        if (q.Length > 0) filas = filas.Where(i => i.Coincide(q));
        filas = Filtro.SelectedIndex switch
        {
            1 => filas.Where(i => i.Telemetria),
            2 => filas.Where(i => i.SinFirma),
            3 => filas.Where(i => i.Conexiones > 0),
            4 => filas.Where(i => i.EnTemp || i.EnPerfil),
            5 => filas.Where(i => i.ElevadoVis == Visibility.Visible),
            6 => filas.Where(i => i.Info?.Protegido == true),
            7 => filas.Where(i => i.Oculto),
            _ => filas
        };
        Func<ProcesoItem, IComparable> clave = _orden switch
        {
            "Nombre" => i => i.Nombre.ToLowerInvariant(),
            "Pid" => i => i.Pid,
            "Cpu" => i => i.Cpu,
            "Red" => i => i.Conexiones,
            "Usuario" => i => i.Usuario,
            "Firma" => i => i.Firma,
            "Ruta" => i => i.Ruta,
            _ => i => i.Memoria
        };
        var orden = (_desc ? filas.OrderByDescending(clave) : filas.OrderBy(clave)).ThenBy(i => i.Pid).ToList();
        Sincronizar(orden);
        Subtitulo.Text = $"{orden.Count} de {_items.Count} procesos · se actualiza cada 2 s{(BtnPausa.IsChecked == true ? " (en pausa)" : "")} · doble clic para ver detalles";
    }

    /// <summary>Lleva la colección visible al orden deseado con movimientos mínimos (mantiene selección y scroll).</summary>
    private void Sincronizar(List<ProcesoItem> deseado)
    {
        var set = deseado.ToHashSet();
        for (var i = Vista.Count - 1; i >= 0; i--) if (!set.Contains(Vista[i])) Vista.RemoveAt(i);
        for (var i = 0; i < deseado.Count; i++)
        {
            if (i < Vista.Count && ReferenceEquals(Vista[i], deseado[i])) continue;
            var j = Vista.IndexOf(deseado[i]);
            if (j >= 0) Vista.Move(j, i); else Vista.Insert(i, deseado[i]);
        }
    }

    private void Orden_Click(object sender, RoutedEventArgs e)
    {
        var col = (string)((Button)sender).Tag;
        _desc = col == _orden ? !_desc : col is "Cpu" or "Memoria" or "Red";
        _orden = col;
        Filtrar();
    }

    private void Buscar_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => Filtrar();
    private void Filtro_SelectionChanged(object s, SelectionChangedEventArgs e) { if (Lista is not null) Filtrar(); }

    // ------------------------------------------------------------------ acciones
    private ProcesoItem? Seleccionado => Lista.SelectedItem as ProcesoItem;

    private void Lista_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ProcesoItem p) Lista.SelectedItem = p;
    }

    private void Lista_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ProcesoItem p) AbrirDetalle(p);
    }

    private void Detalles_Click(object sender, RoutedEventArgs e)
    {
        if (Seleccionado is { } p) AbrirDetalle(p);
    }

    public async Task AbrirDetallePid(int pid)
    {
        for (var i = 0; i < 20 && !_items.Values.Any(x => x.Pid == pid); i++) { await Refrescar(); await Task.Delay(250); }
        if (_items.Values.FirstOrDefault(x => x.Pid == pid) is { } p) { Lista.SelectedItem = p; AbrirDetalle(p); }
    }

    private void AbrirDetalle(ProcesoItem p)
    {
        if (_ventanas.TryGetValue(p.Pid, out var w)) { w.Activate(); return; }
        var v = new ProcesoWindow(p.Pid, p.Creacion, p.Nombre, p.Info, p.Firma, p.Telemetria, p.Oculto);
        _ventanas[p.Pid] = v;
        v.Closed += (_, _) => _ventanas.Remove(p.Pid);
        v.Activate();
    }

    private void AbrirUbicacion_Click(object sender, RoutedEventArgs e)
    {
        if (Seleccionado?.Info?.Ruta is { } r && File.Exists(r)) Process.Start("explorer.exe", $"/select,\"{r}\"");
    }

    private void CopiarRuta_Click(object sender, RoutedEventArgs e)
    {
        if (Seleccionado?.Info?.Ruta is not { } r) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(r);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    private async void Terminar_Click(object sender, RoutedEventArgs e)
    {
        if (Seleccionado is not { } p) return;
        if (await ProcesoWindow.ConfirmarYTerminar(XamlRoot, p.Pid, p.Nombre, p.Info?.Ruta))
            await Refrescar();
    }

    private async void Ocultos_Click(object sender, RoutedEventArgs e) => await BuscarOcultos();

    public async Task BuscarOcultos()
    {
        if (!BtnOcultos.IsEnabled) return;
        BtnOcultos.IsEnabled = false;
        var sw = Stopwatch.StartNew();
        ProgresoOcultos.Visibility = Visibility.Visible; ProgresoOcultos.Value = 0;
        try
        {
            var prog = new Progress<int>(v => ProgresoOcultos.Value = v);
            var res = await Task.Run(() => Procesos.BuscarOcultos(prog));
            if (res.Count == 0)
            {
                Info(InfoBarSeverity.Success, $"No se encontraron procesos ocultos ({sw.Elapsed.TotalSeconds:0.0} s)",
                     "Todos los procesos vivos aparecen en la lista del kernel. Esta prueba detecta ocultación en modo usuario; un rootkit de kernel podría evadirla. Para una comprobación completa ejecuta «Microsoft Defender Offline» (Seguridad de Windows > Protección antivirus > Opciones de examen)."
                     + (App.EsAdmin ? "" : "\nSin administrador solo se pudieron probar los procesos de tu usuario: abre la app como administrador para cubrir también los del sistema."));
            }
            else
            {
                foreach (var (pid, ruta) in res)
                {
                    var m = new Muestra { Pid = pid, Nombre = ruta is null ? $"PID {pid}" : Path.GetFileName(ruta), Creacion = -pid };
                    var it = new ProcesoItem(m) { Oculto = true };
                    it.SetInfo(new InfoProceso { Ruta = ruta });
                    _items[m.Clave] = it; _ocultos.Add(m.Clave);
                    if (ruta is not null) _colaFirmas.Enqueue(ruta);
                }
                Info(InfoBarSeverity.Error, $"{res.Count} proceso(s) oculto(s) detectado(s)",
                     "Hay procesos vivos que NO aparecen en la lista del sistema: es una técnica típica de malware. Revísalos (filtro «Ocultos»), no los ejecutes de nuevo y analiza el equipo con Microsoft Defender Offline.\n"
                     + string.Join("\n", res.Select(r => $"PID {r.Pid}: {r.Ruta ?? "(ruta no disponible)"}")));
                Filtro.SelectedIndex = 7;
                Filtrar(); ProcesarFirmas();
            }
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error en la búsqueda", ex.Message); }
        finally { BtnOcultos.IsEnabled = true; ProgresoOcultos.Visibility = Visibility.Collapsed; }
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoOcultos.Severity = s; InfoOcultos.Title = t; InfoOcultos.Message = m; InfoOcultos.IsOpen = true;
    }
}
