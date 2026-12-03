using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Runtime.CompilerServices;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DesTelemetria;

public sealed class AppRedItem : INotifyPropertyChanged
{
    public AppRedItem(AppRed a, bool telemetria) { A = a; Clave = a.Clave; Telemetria = telemetria; }
    public string Clave { get; }
    public AppRed A { get; private set; }
    public bool Telemetria { get; }
    public bool Nueva { get; private set; }
    public string Nombre => A.Nombre;
    public string Subtitulo => $"{A.Empresa ?? "Empresa desconocida"}  ·  {(A.Ruta is null ? "(ruta no disponible)" : Escaner.Compactar(A.Ruta))}";
    public string RemotasTexto => A.Remotas.ToString();
    public string EscuchandoTexto => A.Escuchando == 0 ? "–" : A.Escuchando.ToString();
    public Visibility NuevaVis => Nueva ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BloqueadaVis => A.Bloqueada ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TelemetriaVis => Telemetria ? Visibility.Visible : Visibility.Collapsed;

    public void Actualizar(AppRed a, bool nueva)
    {
        var cambio = a.Remotas != A.Remotas || a.Escuchando != A.Escuchando || a.Bloqueada != A.Bloqueada || nueva != Nueva || a.Empresa != A.Empresa;
        A = a; Nueva = nueva;
        if (cambio) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Herramienta Red: qué apps se conectan, a dónde, y bloqueo de su salida a Internet con el firewall.</summary>
public sealed partial class RedView : UserControl, IVistaHerramienta
{
    public ObservableCollection<AppRedItem> Vista { get; } = new();
    private readonly Dictionary<string, AppRedItem> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(int, long), InfoProceso> _info = new();
    private static readonly ConcurrentDictionary<string, string> CacheDns = new();
    private HashSet<string>? _conocidas;
    private bool _primeraVez, _actualizando;
    private DispatcherQueueTimer? _timer;
    private readonly List<System.Text.RegularExpressions.Regex> _patrones;
    private readonly List<string> _palabras;

    public RedView()
    {
        InitializeComponent();
        InfoAdmin.IsOpen = !App.EsAdmin;
        _patrones = Contexto.Firmas.Ejecutables.Select(Motor.Comodin).ToList();
        _palabras = Contexto.Firmas.PalabrasFuertes;
        _conocidas = Red.LeerConocidas(Contexto.Escaneo);
        _primeraVez = _conocidas is null;
        _conocidas ??= new(StringComparer.OrdinalIgnoreCase);
    }

    public static Resumen CalcularResumen()
    {
        var (apps, remotas, bloq) = Red.Contar();
        return new($"{apps} apps con red · {remotas} conexiones a Internet · {bloq} bloqueadas", NivelResumen.Neutro);
    }

    // ------------------------------------------------------------ ciclo de vida
    public void Activar()
    {
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(3);
            _timer.Tick += async (_, _) => await Refrescar();
        }
        _timer.Start();
        _ = Refrescar();
    }

    public void Desactivar() => _timer?.Stop();

    private async Task Refrescar(bool forzar = false)
    {
        if (_actualizando || (!forzar && BtnPausa.IsChecked == true)) return;
        _actualizando = true;
        try
        {
            var snap = await Task.Run(() => Red.Tomar(m => _info.GetOrAdd(m.Clave, _ => Procesos.Info(m.Pid, m.Nombre))));
            Aplicar(snap);
        }
        catch (Exception ex) { SubtituloRed.Text = "Error al leer la red: " + ex.Message; }
        finally { _actualizando = false; }
    }

    private void Aplicar(InstantaneaRed snap)
    {
        var vivas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nuevasParaGuardar = false;
        foreach (var a in snap.Apps)
        {
            vivas.Add(a.Clave);
            var compacta = Escaner.Compactar(a.Clave);
            var esNueva = !_primeraVez && !_conocidas!.Contains(compacta) && a.Ruta is not null;
            if (!_conocidas!.Contains(compacta) && a.Ruta is not null) { _conocidas.Add(compacta); nuevasParaGuardar = true; }
            if (_items.TryGetValue(a.Clave, out var it)) it.Actualizar(a, it.Nueva || esNueva);
            else
            {
                it = new AppRedItem(a, EsTelemetria(a.Nombre));
                it.Actualizar(a, esNueva);
                _items[a.Clave] = it;
            }
        }
        foreach (var k in _items.Keys.Where(k => !vivas.Contains(k)).ToList()) _items.Remove(k);

        if (nuevasParaGuardar)
        {
            try { Red.GuardarConocidas(Contexto.Escaneo, _conocidas!); } catch { }
            if (_primeraVez)
            {
                _primeraVez = false;
                Info(InfoBarSeverity.Informational, "Referencia guardada",
                     "Se registraron las apps que usan la red ahora. A partir de este momento, cualquier app que se conecte por primera vez aparecerá marcada como «Nueva».");
            }
        }

        NumApps.Text = _items.Values.Count(i => i.A.Conexiones.Count > 0).ToString();
        NumRemotas.Text = _items.Values.Sum(i => i.A.Remotas).ToString();
        NumNuevas.Text = _items.Values.Count(i => i.Nueva).ToString();
        NumBloqueadas.Text = _items.Values.Count(i => i.A.Bloqueada).ToString();
        Filtrar();
        if (Lista.SelectedItem is AppRedItem sel) MostrarDetalle(sel, soloConexiones: true);
    }

    private bool EsTelemetria(string nombre) =>
        _patrones.Any(r => r.IsMatch(nombre)) || _palabras.Any(p => nombre.Contains(p, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------ filtro
    private void Filtrar()
    {
        var q = Buscar.Text?.Trim() ?? "";
        IEnumerable<AppRedItem> f = _items.Values;
        if (q.Length > 0)
            f = f.Where(i => i.Nombre.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || (i.A.Ruta?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                          || (i.A.Empresa?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                          || i.A.Conexiones.Any(c => c.Remoto.Contains(q)));
        f = Filtro.SelectedIndex switch
        {
            1 => f.Where(i => i.A.Remotas > 0),
            2 => f.Where(i => i.Nueva),
            3 => f.Where(i => i.A.Bloqueada),
            4 => f.Where(i => i.A.Escuchando > 0 && i.A.Remotas == 0),
            _ => f.Where(i => i.A.Conexiones.Count > 0 || i.A.Bloqueada)
        };
        var orden = f.OrderByDescending(i => i.Nueva).ThenByDescending(i => i.A.Remotas).ThenBy(i => i.Nombre, StringComparer.OrdinalIgnoreCase).ToList();
        var set = orden.ToHashSet();
        for (var i = Vista.Count - 1; i >= 0; i--) if (!set.Contains(Vista[i])) Vista.RemoveAt(i);
        for (var i = 0; i < orden.Count; i++)
        {
            if (i < Vista.Count && ReferenceEquals(Vista[i], orden[i])) continue;
            var j = Vista.IndexOf(orden[i]);
            if (j >= 0) Vista.Move(j, i); else Vista.Insert(i, orden[i]);
        }
        SubtituloRed.Text = $"{orden.Count} apps · se actualiza cada 3 s{(BtnPausa.IsChecked == true ? " (en pausa)" : "")}";
    }

    private void Buscar_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => Filtrar();
    private void Filtro_SelectionChanged(object s, SelectionChangedEventArgs e) { if (Lista is not null) Filtrar(); }

    // ------------------------------------------------------------ detalle
    private void Lista_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Lista.SelectedItem is AppRedItem i) MostrarDetalle(i, false);
        else { DetPanel.Visibility = Visibility.Collapsed; DetVacio.Visibility = Visibility.Visible; }
    }

    private void MostrarDetalle(AppRedItem i, bool soloConexiones)
    {
        DetVacio.Visibility = Visibility.Collapsed; DetPanel.Visibility = Visibility.Visible;
        var a = i.A;
        if (!soloConexiones)
        {
            DetNombre.Text = a.Nombre;
            DetEmpresa.Text = $"{a.Empresa ?? "Empresa desconocida"}  ·  PID {string.Join(", ", a.Pids.OrderBy(p => p))}";
            DetRuta.Text = a.Ruta ?? "(ruta no disponible: abre la app como administrador)";
        }
        Fa.Nombrar(BtnBloquear, a.Bloqueada ? "Desbloquear Internet" : "Bloquear Internet");
        IconoBloquear.Glyph = a.Bloqueada ? Fa.CandadoAbierto : Fa.Bloquear;
        var motivo = Red.MotivoNoBloquear(a);
        BtnBloquear.IsEnabled = App.EsAdmin && motivo is null;
        DetMotivo.Text = !App.EsAdmin ? "Bloquear requiere ejecutar la app como administrador."
            : motivo ?? (a.Bloqueada
                ? "Bloqueada con una regla de firewall de salida. La app no puede conectarse a Internet."
                : "El bloqueo crea una regla de firewall de salida solo para este ejecutable, con respaldo para deshacerlo.");

        var filas = a.Conexiones
            .OrderByDescending(Red.EsRemota).ThenBy(c => c.Remoto)
            .Select(c => new FilaRed
            {
                Protocolo = c.Protocolo, Local = c.Local,
                Remoto = c.Remoto.Length == 0 ? $"(escucha en {c.Local})" : c.Remoto,
                Estado = c.Estado, Ip = c.IpRemota,
                Host = c.IpRemota is { } ip && CacheDns.TryGetValue(ip.ToString(), out var h) ? h : ""
            }).ToList();
        ListaConexiones.ItemsSource = filas;
    }

    private async void Resolver_Click(object sender, RoutedEventArgs e)
    {
        if (ListaConexiones.ItemsSource is not List<FilaRed> filas) return;
        foreach (var f in filas.Where(f => f.Ip is { } ip && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)))
        {
            var k = f.Ip!.ToString();
            if (CacheDns.TryGetValue(k, out var h)) { f.Host = h; continue; }
            f.Host = "resolviendo…";
            try
            {
                var t = Dns.GetHostEntryAsync(f.Ip!);
                f.Host = await Task.WhenAny(t, Task.Delay(3000)) == t ? t.Result.HostName : "(sin respuesta)";
            }
            catch { f.Host = "(sin nombre)"; }
            CacheDns[k] = f.Host;
        }
    }

    private void VerProceso_Click(object sender, RoutedEventArgs e)
    {
        if (Lista.SelectedItem is not AppRedItem i || i.A.Pids.Count == 0) return;
        var pid = i.A.Pids.Min();
        var m = Procesos.Muestrear().FirstOrDefault(x => x.Pid == pid);
        if (m is null) return;
        new ProcesoWindow(m.Pid, m.Creacion, m.Nombre, _info.GetValueOrDefault(m.Clave), "", i.Telemetria, false).Activate();
    }

    private async void Bloquear_Click(object sender, RoutedEventArgs e)
    {
        if (Lista.SelectedItem is not AppRedItem i || i.A.Ruta is null) return;
        var a = i.A;
        var bloquear = !a.Bloqueada;
        var enWindows = a.Ruta.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase);
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = bloquear ? $"¿Bloquear Internet a {a.Nombre}?" : $"¿Desbloquear {a.Nombre}?",
            Content = bloquear
                ? $"{a.Nombre} no podrá conectarse a Internet ni a la red local (todas sus conexiones salientes).\n{a.Ruta}"
                  + (enWindows ? "\n\nAtención: es un componente de Windows. Bloquearlo puede afectar funciones del sistema." : "")
                  + "\n\nSe guarda un respaldo para deshacerlo desde aquí, desde Telemetría o con Revertir.ps1."
                : $"Se eliminará la regla de firewall y {a.Nombre} volverá a tener acceso a la red.",
            PrimaryButtonText = bloquear ? "Bloquear" : "Desbloquear",
            CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            if (bloquear) await Task.Run(() => Red.Bloquear(a, Contexto.Respaldos));
            else await Task.Run(() => Red.Desbloquear(a, Contexto.Respaldos));
            Info(InfoBarSeverity.Success, bloquear ? $"{a.Nombre} bloqueada" : $"{a.Nombre} desbloqueada",
                 bloquear ? "Las conexiones ya abiertas pueden tardar unos segundos en cerrarse." : "La app vuelve a tener acceso a la red.");
            await Refrescar(forzar: true);
            if (_items.TryGetValue(i.Clave, out var nuevo)) { Lista.SelectedItem = nuevo; MostrarDetalle(nuevo, false); }
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo completar", ex.Message); }
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoRed.Severity = s; InfoRed.Title = t; InfoRed.Message = m; InfoRed.IsOpen = true;
    }
}
