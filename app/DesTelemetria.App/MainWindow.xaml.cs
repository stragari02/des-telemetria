using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>
/// Armazón: inicio con tarjetas de herramientas + anfitrión de la herramienta abierta, con ruta de navegación.
/// Las vistas abiertas se conservan (no se pierde su estado al volver al inicio).
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly Dictionary<string, FrameworkElement> _vistas = new();
    private readonly List<HerramientaWindow> _ventanas = new();
    private Herramienta? _actual;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(BarraTitulo);
        Tema.Aplicar(this);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1480, 940));

        TextoModo.Text = App.EsAdmin ? "· Administrador" : "· Usuario estándar";
        BtnRelanzarAdmin.Visibility = App.EsAdmin ? Visibility.Collapsed : Visibility.Visible;
        IndicadorAdmin.Visibility = App.EsAdmin ? Visibility.Visible : Visibility.Collapsed;

        Inicio.AbrirSolicitado += (h, nueva) => { if (nueva) AbrirEnVentana(h); else Abrir(h); };
        Inicio.AccionCompletada += h => (_vistas.GetValueOrDefault(h.Id) as IVistaHerramienta)?.Recargar();
        ConstruirMenu();
        ActualizarRuta();
        Closed += (_, _) =>
        {
            foreach (var v in _vistas.Values.OfType<IVistaHerramienta>()) v.Desactivar();
            foreach (var w in _ventanas.ToList()) w.Close();
        };
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => Inicio.ActualizarInicial());
    }

    // ------------------------------------------------------------ menú lateral
    private readonly Dictionary<string, NavigationViewItem> _menu = new();
    private string? _categoria;      // categoría que muestra el inicio (null = todas)
    private bool _sincronizando;     // evita que seleccionar por código vuelva a navegar

    private static string GlifoCategoria(string c) => c switch
    {
        Categorias.Privacidad => Fa.Privacidad, Categorias.Seguridad => Fa.Escudo, Categorias.Sistema => Fa.Reparar,
        Categorias.Apariencia => Fa.Paleta, _ => Fa.Carpeta
    };

    private void ConstruirMenu()
    {
        var todas = new NavigationViewItem { Content = "Todas las herramientas", Tag = "*", Icon = Fa.Icono(Fa.Cuadricula, 15) };
        Menu.MenuItems.Add(todas); _menu["*"] = todas;
        Menu.MenuItems.Add(new NavigationViewItemSeparator());
        foreach (var cat in Categorias.Orden)
        {
            var item = new NavigationViewItem { Content = cat, Tag = "cat:" + cat, Icon = Fa.Icono(GlifoCategoria(cat), 15), SelectsOnInvoked = true };
            ToolTipService.SetToolTip(item, Categorias.Descripcion(cat));
            foreach (var h in Herramientas.Todas.Where(h => h.Categoria == cat))
            {
                var hi = new NavigationViewItem { Content = h.Nombre, Tag = "h:" + h.Id, Icon = new FontIcon { Glyph = h.Glifo } };
                ToolTipService.SetToolTip(hi, h.Descripcion);
                item.MenuItems.Add(hi); _menu["h:" + h.Id] = hi;
            }
            Menu.MenuItems.Add(item); _menu["cat:" + cat] = item;
        }
        Seleccionar("*");
    }

    /// <summary>Marca un elemento del menú sin navegar (desplegando su categoría si es una herramienta).</summary>
    private void Seleccionar(string clave)
    {
        if (!_menu.TryGetValue(clave, out var item)) return;
        _sincronizando = true;
        try
        {
            if (clave.StartsWith("h:") && Herramientas.Buscar(clave[2..]) is { } h && _menu.TryGetValue("cat:" + h.Categoria, out var padre)) Desplegar(padre);
            if (clave.StartsWith("cat:")) Desplegar(item);
            Menu.SelectedItem = item;
        }
        finally { _sincronizando = false; }
    }

    /// <summary>Despliega una categoría del menú. Se aplaza un ciclo: dentro de SelectionChanged NavigationView lo revierte.</summary>
    private void Desplegar(NavigationViewItem item) =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => item.IsExpanded = true);

    private void Menu_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_sincronizando || args.SelectedItem is not NavigationViewItem { Tag: string t } item) return;
        if (t == "*") MostrarCategoria(null);
        else if (t.StartsWith("cat:")) MostrarCategoria(t[4..]);
        else if (t.StartsWith("h:")) Abrir(t[2..]);
    }

    // ------------------------------------------------------------ navegación
    public FrameworkElement Abrir(Herramienta h)
    {
        if (_actual == h && Host.Content is FrameworkElement ya) return ya;
        (Host.Content as IVistaHerramienta)?.Desactivar();
        if (!_vistas.TryGetValue(h.Id, out var vista)) _vistas[h.Id] = vista = h.Crear();
        _actual = h;
        _categoria = h.Categoria;
        Host.Content = vista;
        Host.Visibility = Visibility.Visible;
        Inicio.Visibility = Visibility.Collapsed;
        (vista as IVistaHerramienta)?.Activar();
        Seleccionar("h:" + h.Id);
        ActualizarRuta();
        return vista;
    }

    public FrameworkElement? Abrir(string id) => Herramientas.Buscar(id) is { } h ? Abrir(h) : null;

    /// <summary>Muestra en el inicio las herramientas de una categoría (null = todas), cerrando la herramienta abierta.</summary>
    public void MostrarCategoria(string? cat)
    {
        if (_actual is { } abierta)
        {
            (Host.Content as IVistaHerramienta)?.Desactivar();
            Host.Content = null;
            _actual = null;
            Host.Visibility = Visibility.Collapsed;
            Inicio.Visibility = Visibility.Visible;
            _ = Inicio.Actualizar(abierta.Id);
        }
        _categoria = cat;
        Inicio.MostrarCategoria(cat);
        Seleccionar(cat is null ? "*" : "cat:" + cat);
        ActualizarRuta();
    }

    /// <summary>Volver: de la herramienta a su categoría, y de la categoría a todas.</summary>
    public void IrAInicio() => MostrarCategoria(_actual is not null ? _actual.Categoria : null);

    private void ActualizarRuta()
    {
        var items = new List<string> { "Herramientas" };
        if (_actual is not null) { items.Add(_actual.Categoria); items.Add(_actual.Nombre); }
        else if (_categoria is not null) items.Add(_categoria);
        Ruta.ItemsSource = items;
        BtnVolver.IsEnabled = _actual is not null || _categoria is not null;
        BtnVentanaNueva.Visibility = _actual is null ? Visibility.Collapsed : Visibility.Visible;
        Title = _actual is not null ? $"{_actual.Nombre} · des-telemetria" : _categoria is not null ? $"{_categoria} · des-telemetria" : "des-telemetria";
    }

    private void Ruta_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0) MostrarCategoria(null);
        else if (args.Index == 1) MostrarCategoria(_actual?.Categoria ?? _categoria);
    }

    private void Volver_Click(object sender, RoutedEventArgs e) => IrAInicio();

    private void VentanaNueva_Click(object sender, RoutedEventArgs e)
    {
        if (_actual is { } h) AbrirEnVentana(h);
    }

    public void AbrirEnVentana(Herramienta h)
    {
        var w = new HerramientaWindow(h);
        _ventanas.Add(w);
        w.Closed += (_, _) => _ventanas.Remove(w);
        w.Activate();
    }

    // ------------------------------------------------------------ relanzar como administrador
    private void Elevar_Click(object sender, RoutedEventArgs e) => RelanzarComoAdmin();
    private void Temas_Click(object sender, RoutedEventArgs e) => Abrir("temas");

    /// <summary>Relanza la app elevada (UAC) reabriendo la herramienta actual y cierra esta instancia.</summary>
    public async void RelanzarComoAdmin()
    {
        if (App.EsAdmin) return;

        var pendientes = _vistas.Values.OfType<IVistaHerramienta>().Sum(v => v.CambiosPendientes)
                         + _ventanas.Sum(w => w.CambiosPendientes);
        if (pendientes > 0)
        {
            var dlg = new ContentDialog
            {
                XamlRoot = Raiz.XamlRoot,
                Title = "Hay cambios sin aplicar",
                Content = $"Tienes {pendientes} cambios pendientes que se perderán al relanzar la app. ¿Relanzar igualmente?",
                PrimaryButtonText = "Relanzar", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = _actual is null ? "" : $"--herramienta {_actual.Id}",
                WorkingDirectory = AppContext.BaseDirectory
            });
            foreach (var v in _vistas.Values.OfType<IVistaHerramienta>()) v.Desactivar();
            Application.Current.Exit();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            await Aviso("Elevación cancelada", "No se concedieron permisos de administrador; la app sigue en modo usuario estándar.");
        }
        catch (Exception ex)
        {
            await Aviso("No se pudo relanzar como administrador", ex.Message);
        }
    }

    private async Task Aviso(string titulo, string texto) =>
        await new ContentDialog { XamlRoot = Raiz.XamlRoot, Title = titulo, Content = texto, CloseButtonText = "Cerrar" }.ShowAsync();

    // ------------------------------------------------------------ argumentos de línea de comandos
    /// <summary>--herramienta &lt;id&gt; · --procesos · --detalle &lt;PID&gt; · --buscar-ocultos</summary>
    public void ProcesarArgumentos(string[] a)
    {
        string? Valor(string nombre)
        {
            var i = Array.FindIndex(a, x => x.Equals(nombre, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }
        bool Tiene(string nombre) => a.Any(x => x.Equals(nombre, StringComparison.OrdinalIgnoreCase));

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            if (Valor("--herramienta") is { } id) Abrir(id);
            if (Tiene("--procesos") || Tiene("--buscar-ocultos") || Valor("--detalle") is not null)
            {
                var v = (ProcesosView)Abrir("procesos")!;
                if (int.TryParse(Valor("--detalle"), out var pid)) await v.AbrirDetallePid(pid);
                if (Tiene("--buscar-ocultos")) await v.BuscarOcultos();
            }
        });
    }
}
