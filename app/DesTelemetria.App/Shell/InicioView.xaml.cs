using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DesTelemetria;

/// <summary>Inicio: tarjetas de herramientas agrupadas por categoría, con estado y acción rápida.</summary>
public sealed partial class InicioView : UserControl
{
    private readonly List<TarjetaHerramienta> _tarjetas;
    private readonly Dictionary<string, (FrameworkElement Grupo, ItemsRepeater Repeater)> _grupos = new();

    /// <summary>(herramienta, abrir en ventana nueva)</summary>
    public event Action<Herramienta, bool>? AbrirSolicitado;

    public InicioView()
    {
        InitializeComponent();
        _tarjetas = Herramientas.Todas.Select(h => new TarjetaHerramienta(h)).ToList();
        ConstruirGrupos();
    }

    private void ConstruirGrupos()
    {
        foreach (var cat in Categorias.Orden)
        {
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock { Text = cat.ToUpperInvariant(), Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], CharacterSpacing = 60 });
            panel.Children.Add(new TextBlock
            {
                Text = Categorias.Descripcion(cat), Margin = new Thickness(0, -8, 0, 4),
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            var rep = new ItemsRepeater
            {
                ItemTemplate = (DataTemplate)Resources["PlantillaTarjeta"],
                Layout = new UniformGridLayout { MinItemWidth = 240, MinItemHeight = 165, MinRowSpacing = 10, MinColumnSpacing = 10, ItemsStretch = UniformGridLayoutItemsStretch.Fill }
            };
            panel.Children.Add(rep);
            Grupos.Children.Add(panel);
            _grupos[cat] = (panel, rep);
        }
        Filtrar();
    }

    private string? _categoria;   // null = todas

    /// <summary>Muestra solo las herramientas de una categoría (la elegida en el menú lateral); null = todas.</summary>
    public void MostrarCategoria(string? cat)
    {
        _categoria = cat;
        TxtTitulo.Text = cat ?? "Herramientas";
        TxtSubtitulo.Text = cat is null ? "Elige una herramienta para abrirla, o ejecuta su acción rápida desde la tarjeta."
                                        : Categorias.Descripcion(cat) + ".";
        Buscar.PlaceholderText = cat is null ? "Buscar herramienta…" : $"Buscar en {cat}…";
        Filtrar();
    }

    private void Filtrar()
    {
        var q = Buscar.Text?.Trim() ?? "";
        foreach (var (cat, (grupo, rep)) in _grupos)
        {
            var items = _tarjetas.Where(t => t.H.Categoria == cat && (_categoria is null || cat == _categoria) &&
                (q.Length == 0 || t.Nombre.Contains(q, StringComparison.CurrentCultureIgnoreCase) || t.Descripcion.Contains(q, StringComparison.CurrentCultureIgnoreCase)))
                .ToList();
            rep.ItemsSource = items;
            grupo.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            // Con una sola categoría, su nombre ya está en el encabezado.
            if (grupo is StackPanel sp)
                for (var i = 0; i < 2 && i < sp.Children.Count; i++) sp.Children[i].Visibility = _categoria is null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ------------------------------------------------------------ resúmenes
    public void ActualizarTodo()
    {
        foreach (var t in _tarjetas) _ = ActualizarAsync(t);
    }

    /// <summary>Primera carga: usa los resúmenes que la pantalla de carga ya calculó y solo pide los que faltan.</summary>
    public void ActualizarInicial()
    {
        foreach (var t in _tarjetas)
        {
            if (Precarga.Resumenes.TryRemove(t.H.Id, out var tarea)) _ = EsperarPrecarga(t, tarea);
            else _ = ActualizarAsync(t);
        }
    }

    private static async Task EsperarPrecarga(TarjetaHerramienta t, Task<Resumen> tarea)
    {
        if (tarea.IsCompletedSuccessfully) { t.Resumen = tarea.Result; return; }
        t.Cargando = true;
        try { t.Resumen = await tarea; }
        catch (Exception ex) { t.Resumen = new Resumen("Error: " + ex.Message, NivelResumen.Aviso); }
        finally { t.Cargando = false; }
    }

    public Task Actualizar(string id) =>
        _tarjetas.FirstOrDefault(t => t.H.Id == id) is { } t ? ActualizarAsync(t) : Task.CompletedTask;

    private async Task ActualizarAsync(TarjetaHerramienta t)
    {
        if (t.H.Resumen is null || t.Cargando) return;
        t.Cargando = true;
        try { t.Resumen = await Task.Run(t.H.Resumen); }
        catch (Exception ex) { t.Resumen = new Resumen("Error: " + ex.Message, NivelResumen.Aviso); }
        finally { t.Cargando = false; }
    }

    // ------------------------------------------------------------ eventos
    private Herramienta? Desde(object sender) => (sender as FrameworkElement)?.Tag is string id ? Herramientas.Buscar(id) : null;

    private void Abrir_Click(object sender, RoutedEventArgs e)
    {
        if (Desde(sender) is { } h) AbrirSolicitado?.Invoke(h, false);
    }

    private void Ventana_Click(object sender, RoutedEventArgs e)
    {
        if (Desde(sender) is { } h) AbrirSolicitado?.Invoke(h, true);
    }

    private async void Accion_Click(object sender, RoutedEventArgs e)
    {
        if (Desde(sender) is not { EjecutarAccion: { } accion } h) return;
        var t = _tarjetas.First(x => x.H == h);
        if (t.Cargando) return;
        t.Cargando = true;
        try
        {
            t.Resumen = await Task.Run(accion);
            InfoInicio.Severity = InfoBarSeverity.Success;
            InfoInicio.Title = $"{h.Nombre}: {h.AccionRapida} completado";
            InfoInicio.Message = t.Resumen.Texto;
            InfoInicio.IsOpen = true;
            AccionCompletada?.Invoke(h);
        }
        catch (Exception ex)
        {
            InfoInicio.Severity = InfoBarSeverity.Error;
            InfoInicio.Title = $"{h.Nombre}: error";
            InfoInicio.Message = ex.Message;
            InfoInicio.IsOpen = true;
        }
        finally { t.Cargando = false; }
    }

    /// <summary>Se avisa al shell para que recargue la vista de esa herramienta si ya estaba abierta.</summary>
    public event Action<Herramienta>? AccionCompletada;

    private void Buscar_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Filtrar();
    private void Actualizar_Click(object sender, RoutedEventArgs e) => ActualizarTodo();
}
