using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using CControl = DesTelemetria.Core.Control;

namespace DesTelemetria;

/// <summary>Herramienta Telemetría: catálogo + escaneo, con interruptores, cambios pendientes, respaldo y reversión.</summary>
public sealed partial class TelemetriaView : UserControl, IVistaHerramienta
{
    private readonly Motor _motor = new();
    private readonly List<ControlItem> _todos = new();
    private readonly Dictionary<string, NavigationViewItem> _nav = new();
    private readonly Respaldos _respaldos = Contexto.Respaldos;
    private string _categoria = "*";
    private bool _ocupado, _analizado;
    private DateTime? _fechaEscaneo;

    public ObservableCollection<ControlItem> Vista { get; } = new();

    private static readonly Dictionary<string, string> Iconos = new()
    {
        ["Windows - Telemetría"] = "",
        ["Windows - Tareas"] = "",
        ["Windows - Publicidad"] = "",
        ["Windows - IA y búsqueda"] = "",
        ["Windows - Actividad y permisos"] = "",
        ["Microsoft Office"] = "",
        ["Navegadores"] = "",
        ["Desarrollo"] = "",
        ["Fabricante y terceros"] = "",
        [Escaner.CatServicios] = "",
        [Escaner.CatTareas] = "",
        [Escaner.CatInicio] = "",
        [Escaner.CatEjecutables] = "",
        [Escaner.CatApps] = "",
    };

    private static string RutaDetectados => Path.Combine(Contexto.Escaneo, "detectados.json");

    public TelemetriaView()
    {
        InitializeComponent();
        InfoAdmin.IsOpen = !App.EsAdmin;
        CargarControles();
        InfoEscaneo.IsOpen = _fechaEscaneo is null || (DateTime.Now - _fechaEscaneo.Value).TotalDays > 7;
        if (_fechaEscaneo is not null && InfoEscaneo.IsOpen)
        {
            InfoEscaneo.Title = $"Último escaneo hace {(int)(DateTime.Now - _fechaEscaneo.Value).TotalDays} días";
            InfoEscaneo.Message = "Vuelve a escanear para detectar telemetría de apps instaladas o actualizadas desde entonces.";
        }
    }

    // ------------------------------------------------------------ IVistaHerramienta
    public void Activar()
    {
        if (!_analizado) { _analizado = true; DispatcherQueue.TryEnqueue(async () => await Analizar()); }
    }

    public void Desactivar() { }

    public int CambiosPendientes => _todos.Count(i => i.Pendiente);

    public void Recargar()
    {
        if (_todos.Any(i => i.Pendiente)) return; // no pisar cambios del usuario
        CargarControles();
        DispatcherQueue.TryEnqueue(async () => await Analizar());
    }

    // ------------------------------------------------------------ resumen y acción rápida (para la tarjeta)
    private static List<CControl> ControlesActuales(out DateTime? fecha)
    {
        var controles = new List<CControl>(Contexto.Catalogo);
        fecha = null;
        if (File.Exists(RutaDetectados))
        {
            var det = CatalogoArchivo.Leer(RutaDetectados);
            fecha = det.Fecha;
            controles.AddRange(det.Controles);
        }
        return controles;
    }

    public static Resumen CalcularResumen()
    {
        var controles = ControlesActuales(out _);
        var m = new Motor();
        m.PrepararInstantanea();
        var r = controles.Select(c => (c, e: m.Evaluar(c))).ToList();
        var exp = r.Count(x => x.e.Estado == Estado.EXPUESTO);
        var altas = r.Count(x => x.e.Estado == Estado.EXPUESTO && x.c.Severidad == "Alta");
        var ok = r.Count(x => x.e.Estado == Estado.OK);
        return new($"{exp} expuestos · {ok} protegidos", altas > 0 ? NivelResumen.Critico : exp > 0 ? NivelResumen.Aviso : NivelResumen.Bien);
    }

    public static Resumen EscanearDesdeInicio()
    {
        var (res, anterior) = Escaner.EjecutarYGuardar(Contexto.Escaneo, Contexto.Firmas, Contexto.Catalogo, Contexto.Respaldos);
        var r = CalcularResumen();
        var extra = anterior is null ? "primer escaneo" : res.Nuevos == 0 ? "sin novedades" : $"{res.Nuevos} novedades";
        return r with { Texto = $"{r.Texto} · escaneo: {res.Controles.Count} hallazgos, {extra}" };
    }

    // ------------------------------------------------------------ carga / análisis
    /// <summary>Catálogo fijo + lo detectado por el último escaneo (escaneo/detectados.json).</summary>
    private void CargarControles()
    {
        foreach (var it in _todos) it.PropertyChanged -= Item_PropertyChanged;
        _todos.Clear();
        List<CControl> controles;
        try { controles = ControlesActuales(out _fechaEscaneo); }
        catch (Exception ex)
        {
            controles = new List<CControl>(Contexto.Catalogo);
            Mostrar(InfoBarSeverity.Warning, "No se pudo leer el último escaneo", ex.Message);
        }
        foreach (var c in controles)
        {
            var it = new ControlItem(c);
            it.PropertyChanged += Item_PropertyChanged;
            _todos.Add(it);
        }
        ConstruirNav();
    }

    private void ConstruirNav()
    {
        var previa = _categoria;
        Nav.MenuItems.Clear(); _nav.Clear();
        var todo = new NavigationViewItem { Content = "Todo", Tag = "*", Icon = new FontIcon { Glyph = "" } };
        Nav.MenuItems.Add(todo); _nav["*"] = todo;

        void Grupo(string titulo, IEnumerable<string> cats)
        {
            Nav.MenuItems.Add(new NavigationViewItemHeader { Content = titulo });
            foreach (var cat in cats)
            {
                var n = new NavigationViewItem
                {
                    Content = cat.StartsWith("Windows - ") ? cat["Windows - ".Length..] : cat,
                    Tag = cat,
                    Icon = new FontIcon { Glyph = Iconos.TryGetValue(cat, out var g) ? g : "" }
                };
                ToolTipService.SetToolTip(n, cat);
                Nav.MenuItems.Add(n); _nav[cat] = n;
            }
        }
        var cats = _todos.Select(i => i.C.Categoria).Distinct().ToList();
        Grupo("Sistema operativo", cats.Where(c => c.StartsWith("Windows")));
        Grupo("Aplicaciones", cats.Where(c => !c.StartsWith("Windows") && !c.StartsWith("Escaneo")));

        var escaneo = cats.Where(c => c.StartsWith("Escaneo")).ToList();
        Nav.MenuItems.Add(new NavigationViewItemHeader
        {
            Content = _fechaEscaneo is null ? "Detectado por escaneo" : $"Detectado por escaneo ({_fechaEscaneo:dd/MM HH:mm})"
        });
        var todoScan = new NavigationViewItem { Content = "Todo lo detectado", Tag = "scan", Icon = new FontIcon { Glyph = "" } };
        Nav.MenuItems.Add(todoScan); _nav["scan"] = todoScan;
        foreach (var cat in escaneo)
        {
            var n = new NavigationViewItem
            {
                Content = cat["Escaneo - ".Length..], Tag = cat,
                Icon = new FontIcon { Glyph = Iconos.TryGetValue(cat, out var g) ? g : "" }
            };
            Nav.MenuItems.Add(n); _nav[cat] = n;
        }
        if (escaneo.Count == 0) todoScan.Content = "Sin escanear aún";

        _categoria = _nav.ContainsKey(previa) ? previa : "*";
        Nav.SelectedItem = _nav[_categoria];
    }

    private bool EnCategoria(ControlItem i) => _categoria switch
    {
        "*" => true,
        "scan" => i.C.Origen == "Escaneo",
        _ => i.C.Categoria == _categoria
    };

    private async Task Analizar()
    {
        if (_ocupado) return;
        SetOcupado(true, "Analizando el sistema…");
        try
        {
            var controles = _todos.Select(i => i.C).ToList();
            var res = await Task.Run(() =>
            {
                _motor.PrepararInstantanea();
                return controles.Select(_motor.Evaluar).ToList();
            });
            _respaldos.Recargar();
            for (var i = 0; i < _todos.Count; i++) _todos[i].Actualizar(res[i], _respaldos.Tiene(_todos[i].Id));
            ActualizarBadges();
            AplicarFiltro();
        }
        catch (Exception ex) { Mostrar(InfoBarSeverity.Error, "Error al analizar", ex.Message); }
        finally { SetOcupado(false); }
    }

    private void SetOcupado(bool on, string? texto = null)
    {
        _ocupado = on;
        Progreso.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (texto is not null) SubtituloVista.Text = texto;
        ActualizarPendientes();
    }

    private void ActualizarBadges()
    {
        foreach (var (cat, item) in _nav)
        {
            var n = _todos.Count(i => (cat == "*" || (cat == "scan" ? i.C.Origen == "Escaneo" : i.C.Categoria == cat)) && i.Estado == Estado.EXPUESTO);
            item.InfoBadge = n > 0 ? new InfoBadge { Value = n } : null;
        }
    }

    // ------------------------------------------------------------ filtros
    private static int Orden(Estado e) => e switch
    { Estado.EXPUESTO => 0, Estado.ERROR => 1, Estado.REVISAR => 2, Estado.OK => 3, _ => 4 };

    private static int OrdenSev(string s) => s switch { "Alta" => 0, "Media" => 1, _ => 2 };

    private void AplicarFiltro()
    {
        var enCategoria = _todos.Where(EnCategoria).ToList();
        NumExpuestos.Text = enCategoria.Count(i => i.Estado is Estado.EXPUESTO or Estado.ERROR).ToString();
        NumOk.Text = enCategoria.Count(i => i.Estado == Estado.OK).ToString();
        NumRevisar.Text = enCategoria.Count(i => i.Estado == Estado.REVISAR).ToString();
        NumNa.Text = enCategoria.Count(i => i.Estado == Estado.NA).ToString();

        var q = Buscar.Text?.Trim() ?? "";
        var est = FiltroEstado.SelectedIndex;
        var niv = FiltroNivel.SelectedItem as string;

        var filas = enCategoria.Where(i =>
                (q.Length == 0 || i.Titulo.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                               || i.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || i.C.Porque.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                && (est switch
                {
                    1 => i.Estado is Estado.EXPUESTO or Estado.ERROR,
                    2 => i.Estado == Estado.OK,
                    3 => i.Estado == Estado.REVISAR,
                    4 => i.Estado == Estado.NA,
                    _ => true
                })
                && (niv is null || niv == "Todo nivel" || i.Nivel == niv))
            .OrderBy(i => Orden(i.Estado)).ThenBy(i => OrdenSev(i.Severidad)).ThenBy(i => i.Id)
            .ToList();

        var sel = Lista.SelectedItem as ControlItem;
        Vista.Clear();
        foreach (var f in filas) Vista.Add(f);
        if (sel is not null && Vista.Contains(sel)) Lista.SelectedItem = sel;

        TituloVista.Text = _categoria switch { "*" => "Toda la telemetría", "scan" => "Detectado por escaneo", _ => _categoria };
        SubtituloVista.Text = $"{filas.Count} de {enCategoria.Count} controles";
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag }) { _categoria = tag; AplicarFiltro(); }
    }

    private void Buscar_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => AplicarFiltro();

    private void Filtro_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Lista is not null) AplicarFiltro();
    }

    // ------------------------------------------------------------ detalle
    private void Lista_SelectionChanged(object sender, SelectionChangedEventArgs e) => MostrarDetalle(Lista.SelectedItem as ControlItem);

    private void MostrarDetalle(ControlItem? i)
    {
        DetVacio.Visibility = i is null ? Visibility.Visible : Visibility.Collapsed;
        DetPanel.Visibility = i is null ? Visibility.Collapsed : Visibility.Visible;
        if (i is null) return;
        DetTitulo.Text = i.Titulo;
        DetMeta.Text = $"{i.Id}  ·  Severidad {i.Severidad}  ·  Nivel {i.Nivel}  ·  {i.EstadoTexto}{(i.C.RequiereAdmin ? "  ·  Requiere administrador" : "")}";
        DetPorque.Text = i.C.Porque;
        DetActual.Text = string.IsNullOrEmpty(i.Actual) ? "-" : i.Actual;
        DetEsperado.Text = string.IsNullOrEmpty(i.Esperado) ? "-" : i.Esperado;
        DetAccion.Text = i.C.Tipo == "Manual" ? "Se hace a mano: ver la nota." : Motor.AccionTexto(i.C);
        var nota = i.C.Nota ?? "";
        DetNota.IsOpen = nota.Length > 0;
        DetNota.Message = nota;
        DetNota.Title = i.Nivel == "Agresivo" ? "Efecto secundario" : i.C.EsManual ? "Cómo hacerlo" : "Nota";
        DetNota.Severity = i.Nivel == "Agresivo" ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        DetMotivo.Text = i.MotivoBloqueo;
    }

    // ------------------------------------------------------------ cambios pendientes
    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ControlItem.Deseado) or null) ActualizarPendientes();
    }

    private void ActualizarPendientes()
    {
        var p = _todos.Where(i => i.Pendiente).ToList();
        var bloquear = p.Count(i => i.Deseado);
        var restaurar = p.Count - bloquear;
        TextoPendientes.Text = p.Count == 0
            ? "Sin cambios pendientes"
            : $"{p.Count} cambios pendientes: {bloquear} por bloquear, {restaurar} por restaurar";
        BtnAplicar.IsEnabled = p.Count > 0 && !_ocupado;
        BtnDescartar.IsEnabled = p.Count > 0 && !_ocupado;
    }

    private void MarcarRecomendados_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in Vista.Where(i => i.Estado == Estado.EXPUESTO && i.Nivel == "Recomendado" && i.PuedeAlternar))
            i.Deseado = true;
    }

    private void Descartar_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in _todos.Where(i => i.Pendiente)) i.Deseado = i.Protegido;
    }

    private async void Aplicar_Click(object sender, RoutedEventArgs e)
    {
        var cambios = _todos.Where(i => i.Pendiente).ToList();
        if (cambios.Count == 0) return;
        var aBloquear = cambios.Where(i => i.Deseado).ToList();
        var aRestaurar = cambios.Where(i => !i.Deseado).ToList();
        var agresivos = aBloquear.Count(i => i.Nivel == "Agresivo");

        var cuerpo = new StackPanel { Spacing = 8 };
        if (aBloquear.Count > 0) cuerpo.Children.Add(new TextBlock { Text = $"Bloquear {aBloquear.Count}: {Lista10(aBloquear)}", TextWrapping = TextWrapping.Wrap });
        if (aRestaurar.Count > 0) cuerpo.Children.Add(new TextBlock { Text = $"Restaurar al valor original {aRestaurar.Count}: {Lista10(aRestaurar)}", TextWrapping = TextWrapping.Wrap });
        if (agresivos > 0)
            cuerpo.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = $"{agresivos} cambios de nivel Agresivo", Message = "Pueden quitar funciones. Revisa la nota de cada uno en el panel de detalle." });
        cuerpo.Children.Add(new TextBlock
        {
            Text = (App.EsAdmin && aBloquear.Count > 0 ? "Se intentará crear un punto de restauración del sistema. " : "")
                   + "Se guardará un respaldo en respaldos\\ para poder deshacerlo desde aquí o con Revertir.ps1.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "¿Aplicar los cambios?",
            Content = cuerpo,
            PrimaryButtonText = "Aplicar",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var originales = aRestaurar.ToDictionary(i => i.Id, i => _respaldos.Original(i.Id));
        var bloquear = aBloquear.Select(i => i.C).ToList();
        var restaurar = aRestaurar.Select(i => i.Id).ToList();

        SetOcupado(true, "Aplicando cambios…");
        var (respaldos, errores) = await Task.Run(() =>
        {
            var bk = new List<JsonObject>();
            var err = new List<string>();
            if (App.EsAdmin && bloquear.Count > 0) { try { Motor.CrearPuntoRestauracion(); } catch { } }
            foreach (var c in bloquear)
            {
                try { bk.Add(_motor.Aplicar(c)); }
                catch (Exception ex) { err.Add($"{c.Id}: {ex.Message}"); }
            }
            foreach (var id in restaurar)
            {
                try
                {
                    var o = originales[id] ?? throw new InvalidOperationException("no hay respaldo");
                    _motor.Revertir(o);
                }
                catch (Exception ex) { err.Add($"{id}: {ex.Message}"); }
            }
            return (bk, err);
        });

        string? archivo = null;
        if (respaldos.Count > 0) archivo = _respaldos.Guardar(respaldos);
        SetOcupado(false);
        await Analizar();

        var ok = cambios.Count - errores.Count;
        var msg = $"{ok} de {cambios.Count} cambios aplicados. Reinicia el equipo para que todo surta efecto."
                  + (archivo is null ? "" : $"\nRespaldo: {archivo}")
                  + (errores.Count > 0 ? "\nFallaron:\n" + string.Join("\n", errores) : "");
        Mostrar(errores.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, "Cambios aplicados", msg);
    }

    private static string Lista10(List<ControlItem> l) =>
        string.Join(", ", l.Take(12).Select(i => i.Id)) + (l.Count > 12 ? $" y {l.Count - 12} más" : "");

    // ------------------------------------------------------------ escaneo
    private async void Escanear_Click(object sender, RoutedEventArgs e)
    {
        if (_ocupado) return;
        if (_todos.Any(i => i.Pendiente))
        {
            Mostrar(InfoBarSeverity.Warning, "Hay cambios pendientes", "Aplica o descarta los cambios pendientes antes de escanear.");
            return;
        }
        InfoEscaneo.IsOpen = false;
        SetOcupado(true, "Escaneando…");
        BtnEscanear.IsEnabled = false;
        try
        {
            var progreso = new Progress<string>(s => SubtituloVista.Text = s);
            var (res, anterior) = await Task.Run(() =>
                Escaner.EjecutarYGuardar(Contexto.Escaneo, Contexto.Firmas, Contexto.Catalogo, _respaldos, progreso));

            CargarControles();
            _categoria = "scan";
            ConstruirNav();
            SetOcupado(false);
            await Analizar();

            var expuestos = _todos.Count(i => i.C.Origen == "Escaneo" && i.Estado == Estado.EXPUESTO);
            var msg = $"{res.Controles.Count} hallazgos, {expuestos} expuestos. "
                      + (res.PrimerEscaneo
                          ? "Primer escaneo: se guardó el inventario de referencia. En los siguientes escaneos se marcarán como «Nuevo» las apps, servicios, tareas, programas de inicio y ejecutables que aparezcan."
                          : res.Nuevos == 0
                              ? $"Sin novedades desde el escaneo anterior ({anterior!.Fecha:dd/MM/yyyy HH:mm})."
                              : $"{res.Nuevos} novedades desde el escaneo anterior ({anterior!.Fecha:dd/MM/yyyy HH:mm}), marcadas como «Nuevo».");
            Mostrar(InfoBarSeverity.Success, "Escaneo completado", msg);
        }
        catch (Exception ex) { Mostrar(InfoBarSeverity.Error, "Error al escanear", ex.Message); }
        finally { SetOcupado(false); BtnEscanear.IsEnabled = true; }
    }

    // ------------------------------------------------------------ otras acciones
    private async void Analizar_Click(object sender, RoutedEventArgs e) => await Analizar();

    private void Exportar_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var f = Informe.Exportar(_todos.Select(i => (i.C, new ResultadoEstado(i.Estado, i.Actual, i.Esperado))).ToList(),
                                     Path.Combine(Contexto.Raiz, "reportes"), App.EsAdmin);
            var abrir = Fa.Boton(Fa.CarpetaAbierta, "Mostrar en carpeta");
            abrir.Click += (_, _) => Process.Start("explorer.exe", $"/select,\"{f}\"");
            Mostrar(InfoBarSeverity.Success, "Informe exportado", f, abrir);
        }
        catch (Exception ex) { Mostrar(InfoBarSeverity.Error, "No se pudo exportar", ex.Message); }
    }

    private void Elevar_Click(object sender, RoutedEventArgs e) => App.Shell?.RelanzarComoAdmin();

    private void Mostrar(InfoBarSeverity sev, string titulo, string mensaje, ButtonBase? accion = null)
    {
        InfoResultado.Severity = sev;
        InfoResultado.Title = titulo;
        InfoResultado.Message = mensaje;
        InfoResultado.ActionButton = accion;
        InfoResultado.IsOpen = true;
    }
}
