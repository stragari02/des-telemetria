using System.Collections.ObjectModel;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

public sealed class UsoItem
{
    public UsoItem(UsoCapacidad u) { U = u; }
    public UsoCapacidad U { get; }
    public string Glifo => U.Cap.Glifo;
    public string CapNombre => U.Cap.Nombre;
    public string AppNombre => U.App;
    public string TipoTexto => U.Escritorio ? "Escritorio" : "Store";
    public string RutaTexto => U.Escritorio ? Escaner.Compactar(U.Ruta ?? "") : U.Ruta ?? "";
    public string UltimoTexto => U.EnUso ? "ahora mismo" : PrivacidadUso.Relativo(U.UltimoUso);
    public string UltimoDetalle => U.Inicio is null ? "Sin registro de uso"
        : U.EnUso ? $"En uso desde {U.Inicio:dd/MM/yyyy HH:mm:ss}"
        : $"Usó desde {U.Inicio:dd/MM/yyyy HH:mm:ss} hasta {U.Fin:dd/MM/yyyy HH:mm:ss} ({(U.Fin - U.Inicio)?.ToString(@"hh\:mm\:ss")})";
    public bool Permitido => U.Permiso != "Deny";
    public Visibility EnUsoVis => U.EnUso ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToggleVis => U.Escritorio ? Visibility.Collapsed : Visibility.Visible;
    public Visibility EscritorioVis => U.Escritorio ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Herramienta Privacidad en uso: historial y uso actual de cámara, micrófono, ubicación y captura de pantalla.</summary>
public sealed partial class PrivacidadView : UserControl, IVistaHerramienta
{
    public ObservableCollection<UsoItem> Usos { get; } = new();
    private DispatcherQueueTimer? _timer;
    private string _firma = "";
    private bool _cargando;
    private List<EstadoCapacidad> _estado = new();
    private readonly Dictionary<string, (TextBlock Estado, TextBlock Uso, ToggleSwitch Global, ToggleSwitch Escritorio, Border Tarjeta)> _tarjetas = new();

    public PrivacidadView()
    {
        InitializeComponent();
        CmbCapacidad.Items.Add("Todas las capacidades");
        foreach (var c in PrivacidadUso.Capacidades) CmbCapacidad.Items.Add(c.Nombre);
        CmbCapacidad.SelectedIndex = 0;
        ConstruirTarjetas();
    }

    public static Resumen CalcularResumen()
    {
        var e = PrivacidadUso.Leer();
        var enUso = e.SelectMany(x => x.Usos).Where(u => u.EnUso).ToList();
        if (enUso.Count > 0)
            return new($"En uso ahora: {string.Join(", ", enUso.Select(u => $"{u.Cap.Nombre} ({u.App})").Distinct().Take(3))}", NivelResumen.Critico);
        var semana = e.SelectMany(x => x.Usos).Where(u => u.UltimoUso > DateTime.Now.AddDays(-7)).ToList();
        var cam = semana.Where(u => u.Cap.Clave is "webcam" or "microphone").Select(u => u.App).Distinct().Count();
        return new($"Nada en uso ahora · {cam} apps usaron cámara o micrófono en 7 días",
                   e.Any(x => x.Global == "Allow" && x.Cap.Clave is "webcam" or "microphone") ? NivelResumen.Neutro : NivelResumen.Bien);
    }

    // ------------------------------------------------------------ ciclo de vida
    public void Activar()
    {
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(2);
            _timer.Tick += (_, _) => Refrescar();
        }
        _timer.Start();
        Refrescar(forzar: true);
    }

    public void Desactivar() => _timer?.Stop();

    // ------------------------------------------------------------ tarjetas
    private void ConstruirTarjetas()
    {
        var caps = PrivacidadUso.Capacidades;
        for (var i = 0; i < caps.Length; i++)
        {
            GridCapacidades.ColumnDefinitions.Add(new ColumnDefinition());
            var c = caps[i];
            var estado = new TextBlock { FontSize = 12, Foreground = Recurso("TextFillColorSecondaryBrush") };
            var uso = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            var global = new ToggleSwitch { Header = "Permitir a las apps", OnContent = "Sí", OffContent = "No", Tag = c.Clave };
            var escritorio = new ToggleSwitch { Header = "Apps de escritorio", OnContent = "Sí", OffContent = "No", Tag = c.Clave };
            global.Toggled += Global_Toggled;
            escritorio.Toggled += Escritorio_Toggled;
            ToolTipService.SetToolTip(escritorio, "Las apps de escritorio (no de la Store) solo se pueden permitir o denegar en conjunto.");
            var tarjeta = new Border
            {
                Style = (Style)Application.Current.Resources["Tarjeta"],
                Background = Recurso("CardBackgroundFillColorDefaultBrush"),
                Child = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children =
                        {
                            new FontIcon { Glyph = c.Glifo, FontSize = 20 },
                            new TextBlock { Text = c.Nombre, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] }
                        }},
                        estado, uso,
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { global, escritorio } }
                    }
                }
            };
            Grid.SetColumn(tarjeta, i);
            GridCapacidades.Children.Add(tarjeta);
            _tarjetas[c.Clave] = (estado, uso, global, escritorio, tarjeta);
        }
    }

    // ------------------------------------------------------------ refresco
    private void Refrescar(bool forzar = false)
    {
        try { _estado = PrivacidadUso.Leer(); }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo leer el registro", ex.Message); return; }

        _cargando = true;
        foreach (var e in _estado)
        {
            if (!_tarjetas.TryGetValue(e.Cap.Clave, out var t)) continue;
            var enUso = e.Usos.Where(u => u.EnUso).Select(u => u.App).Distinct().ToList();
            var semana = e.Usos.Count(u => u.UltimoUso > DateTime.Now.AddDays(-7));
            t.Estado.Text = e.Equipo == "Deny" ? "Desactivado para todo el equipo"
                : e.Global == "Deny" ? "Denegado a todas las apps"
                : $"{e.Usos.Count} apps con historial · {semana} en los últimos 7 días";
            t.Uso.Text = enUso.Count > 0 ? $"EN USO AHORA: {string.Join(", ", enUso)}" : "No está en uso";
            t.Uso.Foreground = enUso.Count > 0 ? Recurso("SystemFillColorCriticalBrush") : Recurso("SystemFillColorSuccessBrush");
            t.Tarjeta.Background = enUso.Count > 0 ? Recurso("SystemFillColorCriticalBackgroundBrush") : Recurso("CardBackgroundFillColorDefaultBrush");
            t.Global.IsOn = e.Global != "Deny";
            t.Escritorio.IsOn = e.Escritorio != "Deny";
            t.Escritorio.IsEnabled = e.Global != "Deny";
        }
        _cargando = false;

        var firma = string.Join("|", _estado.SelectMany(e => e.Usos).Select(u => $"{u.ClaveRegistro}{u.Inicio?.Ticks}{u.Fin?.Ticks}{u.Permiso}"));
        if (!forzar && firma == _firma) return;
        _firma = firma;
        Filtrar();
    }

    private void Filtrar()
    {
        var idx = CmbCapacidad.SelectedIndex;
        var usos = _estado.SelectMany(e => e.Usos)
            .Where(u => idx <= 0 || u.Cap == PrivacidadUso.Capacidades[idx - 1])
            .OrderByDescending(u => u.EnUso).ThenByDescending(u => u.UltimoUso ?? DateTime.MinValue)
            .ToList();
        Usos.Clear();
        foreach (var u in usos) Usos.Add(new UsoItem(u));
        TxtSubPriv.Text = $"{usos.Count} registros de acceso · {usos.Count(u => u.EnUso)} en uso ahora · se actualiza cada 2 s";
    }

    private void CmbCapacidad_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ListaUsos is not null && _estado.Count > 0) Filtrar();
    }

    // ------------------------------------------------------------ cambios de permiso (con respaldo)
    private void Global_Toggled(object sender, RoutedEventArgs e)
    {
        if (_cargando || sender is not ToggleSwitch { Tag: string cap } t) return;
        Cambiar(cap, t.IsOn, $"{Nombre(cap)}: {(t.IsOn ? "permitido" : "denegado")} a todas las apps");
    }

    private void Escritorio_Toggled(object sender, RoutedEventArgs e)
    {
        if (_cargando || sender is not ToggleSwitch { Tag: string cap } t) return;
        Cambiar($@"{cap}\NonPackaged", t.IsOn, $"{Nombre(cap)}: {(t.IsOn ? "permitido" : "denegado")} a las apps de escritorio");
    }

    private void PermisoApp_Toggled(object sender, RoutedEventArgs e)
    {
        if (_cargando || sender is not ToggleSwitch { DataContext: UsoItem u } t || t.IsOn == u.Permitido) return;
        Cambiar(u.U.ClaveRegistro, t.IsOn, $"{u.AppNombre}: {u.CapNombre} {(t.IsOn ? "permitido" : "denegado")}");
    }

    private void Cambiar(string subclave, bool permitir, string titulo)
    {
        try
        {
            var c = PrivacidadUso.ControlPermiso(subclave, permitir, titulo);
            var b = new Motor().Aplicar(c);
            Contexto.Respaldos.Guardar(new[] { b });
            Info(InfoBarSeverity.Success, titulo, "Cambio aplicado (con respaldo en respaldos\\). Las apps abiertas pueden necesitar reiniciarse para notarlo.");
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo cambiar el permiso", ex.Message); }
        Refrescar(forzar: true);
    }

    private static string Nombre(string cap) => PrivacidadUso.Capacidades.First(c => c.Clave == cap).Nombre;

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoPriv.Severity = s; InfoPriv.Title = t; InfoPriv.Message = m; InfoPriv.IsOpen = true;
    }

    private static Brush Recurso(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}
