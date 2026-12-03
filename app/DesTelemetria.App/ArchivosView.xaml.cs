using System.Collections.ObjectModel;
using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

public sealed class ArchivoItem
{
    public ArchivoItem(ArchivoAnalizado a) { A = a; }
    public ArchivoAnalizado A { get; }
    public string NombreArch => Path.GetFileName(A.Ruta);
    public string MotivosArch => A.Motivos.Count == 0 ? (A.Firma.StartsWith("Firmado") ? A.Firma : "Sin indicios") : string.Join(" · ", A.Motivos);
    public string CarpetaArch => Escaner.Compactar(Path.GetDirectoryName(A.Ruta) ?? "");
    public string TamanoArch => Procesos.Bytes(A.Tamano);
    public string FechaArch => A.Modificado.ToString("dd/MM/yyyy");
    public Brush ColorNivelArch => R(A.Nivel switch { NivelHallazgo.Critico => "SystemFillColorCriticalBrush", NivelHallazgo.Aviso => "SystemFillColorCautionBrush", _ => "TextFillColorSecondaryBrush" });
    internal static Brush R(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}

/// <summary>Herramienta Analizador de archivos.</summary>
public sealed partial class ArchivosView : UserControl, IVistaHerramienta
{
    public ObservableCollection<ArchivoItem> Archivos { get; } = new();
    private readonly Dictionary<string, (string Ruta, CheckBox Caja)> _carpetas = new();
    private List<ArchivoAnalizado> _todos = new();
    private bool _ocupado;

    public ArchivosView()
    {
        InitializeComponent();
        foreach (var (nombre, ruta) in AnalizadorArchivos.CarpetasPredeterminadas())
            AgregarCarpeta(nombre, ruta, marcada: nombre is "Descargas" or "Escritorio" or "Temp del usuario" or "Inicio (usuario)" or "Inicio (todos)");
        ActualizarBotonCuarentena();
    }

    public void Activar() { }
    public void Desactivar() { }

    public static Resumen CalcularResumen()
    {
        var r = AnalizadorArchivos.LeerResumen();
        if (r is null) return new("Sin analizar todavía", NivelResumen.Neutro);
        return new($"{r.Total} archivos · {r.Criticos} críticos · {r.Sospechosos} sospechosos ({r.Fecha:dd/MM HH:mm})",
                   r.Criticos > 0 ? NivelResumen.Critico : r.Sospechosos > 0 ? NivelResumen.Aviso : NivelResumen.Bien);
    }

    public static Resumen AnalizarDesdeInicio()
    {
        var c = AnalizadorArchivos.CarpetasPredeterminadas();
        AnalizadorArchivos.Analizar(new[] { "Descargas", "Escritorio", "Temp del usuario", "Inicio (usuario)", "Inicio (todos)" }.Select(k => c[k]));
        return CalcularResumen();
    }

    private void AgregarCarpeta(string nombre, string ruta, bool marcada)
    {
        if (_carpetas.ContainsKey(nombre)) return;
        var cb = new CheckBox { Content = nombre, IsChecked = marcada, MinWidth = 0, Margin = new Thickness(0, 0, 8, 0) };
        ToolTipService.SetToolTip(cb, Escaner.Compactar(ruta));
        _carpetas[nombre] = (ruta, cb);
        PanelCarpetas.Children.Add(cb);
    }

    private async void ElegirCarpeta_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.Shell));
        var f = await picker.PickSingleFolderAsync();
        if (f is not null) AgregarCarpeta(f.Name, f.Path, marcada: true);
    }

    private async void AnalizarArch_Click(object sender, RoutedEventArgs e)
    {
        if (_ocupado) return;
        var rutas = _carpetas.Values.Where(c => c.Caja.IsChecked == true).Select(c => c.Ruta).ToList();
        if (rutas.Count == 0) { Info(InfoBarSeverity.Warning, "Elige al menos una carpeta", ""); return; }
        _ocupado = true; BtnAnalizarArch.IsEnabled = false; BarraArch.Visibility = Visibility.Visible; BarraArch.Value = 0;
        try
        {
            var prog = new Progress<(int, string)>(x => { BarraArch.Value = x.Item1; TxtSubArch.Text = x.Item2; });
            _todos = await Task.Run(() => AnalizadorArchivos.Analizar(rutas, prog));
            NumTotalArch.Text = _todos.Count.ToString();
            NumCritArch.Text = _todos.Count(a => a.Nivel == NivelHallazgo.Critico).ToString();
            NumAvisoArch.Text = _todos.Count(a => a.Nivel == NivelHallazgo.Aviso).ToString();
            NumDescArch.Text = _todos.Count(a => a.Zona == 3).ToString();
            TxtSubArch.Text = $"{_todos.Count} archivos en {rutas.Count} carpetas";
            Filtrar();
            var crit = _todos.Count(a => a.Nivel == NivelHallazgo.Critico);
            Info(crit > 0 ? InfoBarSeverity.Error : InfoBarSeverity.Success,
                 crit > 0 ? $"{crit} archivos críticos" : "Sin archivos críticos",
                 crit > 0 ? "No los abras. Selecciona cada uno, pulsa «Analizar con Defender» y, si confirma la amenaza, elige Desinfectar, Cuarentena o Eliminar."
                          : "Revisa los avisos: no son necesariamente malware, pero conviene saber de dónde vienen.");
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al analizar", ex.Message); }
        finally { _ocupado = false; BtnAnalizarArch.IsEnabled = true; BarraArch.Visibility = Visibility.Collapsed; }
    }

    private void Filtrar()
    {
        var n = CmbNivelArch.SelectedIndex;
        Archivos.Clear();
        foreach (var a in _todos.Where(a => n switch { 1 => a.Nivel >= NivelHallazgo.Aviso, 2 => a.Nivel == NivelHallazgo.Critico, _ => true }))
            Archivos.Add(new ArchivoItem(a));
    }

    private void CmbNivelArch_SelectionChanged(object s, SelectionChangedEventArgs e) { if (ListaArch is not null) Filtrar(); }

    // ------------------------------------------------------------ detalle
    private ArchivoAnalizado? Sel => (ListaArch.SelectedItem as ArchivoItem)?.A;

    private void ListaArch_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Sel is not { } a) { DetPanelArch.Visibility = Visibility.Collapsed; DetVacioArch.Visibility = Visibility.Visible; return; }
        DetPanelArch.Visibility = Visibility.Visible; DetVacioArch.Visibility = Visibility.Collapsed;
        DetNombreArch.Text = Path.GetFileName(a.Ruta);
        DetMotivosArch.Severity = a.Nivel switch { NivelHallazgo.Critico => InfoBarSeverity.Error, NivelHallazgo.Aviso => InfoBarSeverity.Warning, _ => InfoBarSeverity.Success };
        DetMotivosArch.Title = a.Nivel switch { NivelHallazgo.Critico => "Crítico", NivelHallazgo.Aviso => "Sospechoso", _ => "Sin indicios" };
        DetMotivosArch.Message = a.Motivos.Count == 0 ? "No se encontraron trucos típicos de malware." : string.Join("\n", a.Motivos);
        var datos = new List<(string, string)>
        {
            ("Ruta", Escaner.Compactar(a.Ruta)),
            ("Tamaño", Procesos.Bytes(a.Tamano)),
            ("Modificado", a.Modificado.ToString("dd/MM/yyyy HH:mm")),
            ("Firma", a.Firma),
            ("Descargado de", a.Origen ?? (a.Zona == 3 ? "Internet (URL no registrada)" : "— (sin marca de descarga)")),
            ("SHA-256", a.Sha256.Length == 0 ? "—" : a.Sha256),
        };
        if (a.Destino is not null) datos.Insert(4, ("Ejecuta", a.Destino));
        DetDatosArch.Children.Clear(); DetDatosArch.RowDefinitions.Clear();
        for (var i = 0; i < datos.Count; i++)
        {
            DetDatosArch.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = datos[i].Item1, FontSize = 12, Foreground = ArchivoItem.R("TextFillColorSecondaryBrush") };
            var v = new TextBlock { Text = datos[i].Item2, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                                    FontFamily = datos[i].Item1 == "SHA-256" ? new FontFamily("Cascadia Mono, Consolas") : FontFamily };
            Grid.SetRow(k, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            DetDatosArch.Children.Add(k); DetDatosArch.Children.Add(v);
        }
        DetDefenderArch.Text = a.Defender;
        _ = ActualizarAmenaza(a);
    }

    private async void DefenderArch_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is not { } a) return;
        BtnDefenderArch.IsEnabled = false;
        DetDefenderArch.Text = "Analizando con Defender…";
        try { a.Defender = await Task.Run(() => AnalizadorArchivos.AnalizarConDefender(a.Ruta)); }
        catch (Exception ex) { a.Defender = "Error: " + ex.Message; }
        DetDefenderArch.Text = a.Defender;
        DetDefenderArch.Foreground = ArchivoItem.R(a.Defender.Contains("AMENAZA") ? "SystemFillColorCriticalBrush" : a.Defender.Contains("limpio") ? "SystemFillColorSuccessBrush" : "TextFillColorPrimaryBrush");
        BtnDefenderArch.IsEnabled = true;
        if (Sel == a) _ = ActualizarAmenaza(a);
    }

    // ------------------------------------------------------------ amenaza: desinfectar / cuarentena / eliminar
    private static bool EsAmenaza(ArchivoAnalizado a) => a.Defender.Contains("AMENAZA") || a.Nivel >= NivelHallazgo.Aviso;

    private async Task ActualizarAmenaza(ArchivoAnalizado a)
    {
        PanelAmenaza.Visibility = EsAmenaza(a) ? Visibility.Visible : Visibility.Collapsed;
        if (!EsAmenaza(a)) return;
        var confirmada = a.Defender.Contains("AMENAZA");
        TxtTituloAmenaza.Text = confirmada ? a.Defender.Replace("Defender: ", "Confirmado por Defender: ")
            : a.Nivel == NivelHallazgo.Critico ? "Crítico por heurística (sin confirmar). Conviene «Analizar con Defender» antes de decidir."
            : "Sospechoso (sin confirmar). Analízalo con Defender antes de decidir.";
        BtnDesinfectar.IsEnabled = Remediacion.RutaDefender() is not null;
        TxtEjecucion.Text = "Comprobando si se está ejecutando…";
        var procs = await Task.Run(() => Remediacion.ProcesosQueLoEjecutan(a.Ruta));
        if (Sel != a) return;
        TxtEjecucion.Text = procs.Count == 0 ? "No se está ejecutando ahora."
            : "⚠ SE ESTÁ EJECUTANDO: " + string.Join(", ", procs.Select(p => $"{p.Nombre} (PID {p.Pid}, {p.Relacion})")) + ". Se detendrá antes de actuar.";
        TxtEjecucion.Foreground = ArchivoItem.R(procs.Count > 0 ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
    }

    private void Desinfectar_Click(object sender, RoutedEventArgs e) => _ = Remediar("desinfectar");
    private void PonerEnCuarentena_Click(object sender, RoutedEventArgs e) => _ = Remediar("cuarentena");
    private void Eliminar_Click(object sender, RoutedEventArgs e) => _ = Remediar("eliminar");

    private async Task Remediar(string accion)
    {
        if (Sel is not { } a || _ocupado) return;
        if (!File.Exists(a.Ruta)) { Info(InfoBarSeverity.Warning, "El archivo ya no existe", a.Ruta); return; }
        var procs = await Task.Run(() => Remediacion.ProcesosQueLoEjecutan(a.Ruta));
        var nombre = Path.GetFileName(a.Ruta);

        var cuerpo = new StackPanel { Spacing = 8 };
        cuerpo.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = accion switch
            {
                "desinfectar" => "Microsoft Defender analizará el archivo y aplicará su remedio: si puede, lo limpia y queda en su sitio; si todo el archivo es malware, lo retira a la cuarentena de Defender (recuperable en Seguridad de Windows › Historial de protección).",
                "cuarentena" => "El archivo se aparta a la carpeta «cuarentena» de la app, neutralizado (su contenido se cifra: no se puede ejecutar ni abrir por error). Se puede restaurar desde el botón «Cuarentena» o desde «Sesiones guardadas».",
                _ => "El archivo se borra DEFINITIVAMENTE: no va a la papelera y no se puede recuperar. Si no estás seguro, usa Cuarentena."
            }
        });
        if (procs.Count > 0)
            cuerpo.Children.Add(new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Error, Title = "Se está ejecutando",
                Message = string.Join("\n", procs.Select(p => $"{p.Nombre} (PID {p.Pid}) {p.Relacion}"))
            });
        var detener = new CheckBox
        {
            IsChecked = true,
            Content = procs.Count > 0 ? $"Detener su ejecución ({procs.Count} proceso{(procs.Count == 1 ? "" : "s")}) y quitarlo del arranque automático"
                                      : "Quitarlo del arranque automático si está configurado para iniciarse solo (y detenerlo si arranca mientras tanto)"
        };
        cuerpo.Children.Add(detener);
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Content = cuerpo, CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close,
            Title = accion switch { "desinfectar" => $"¿Desinfectar «{nombre}»?", "cuarentena" => $"¿Poner «{nombre}» en cuarentena?", _ => $"¿Eliminar «{nombre}» definitivamente?" },
            PrimaryButtonText = accion switch { "desinfectar" => "Desinfectar", "cuarentena" => "Poner en cuarentena", _ => "Eliminar definitivamente" },
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _ocupado = true; PanelAmenaza.IsHitTestVisible = false; BtnAnalizarArch.IsEnabled = false; BarraArch.Visibility = Visibility.Visible; BarraArch.IsIndeterminate = true;
        var conArranque = detener.IsChecked == true;
        var motivo = a.Defender.Contains("AMENAZA") ? a.Defender.Replace("Defender: ", "") : string.Join("; ", a.Motivos);
        ResultadoRemedio? res = null;
        try
        {
            TxtSubArch.Text = conArranque ? "Deteniendo su ejecución y revisando el arranque automático…" : "Actuando…";
            res = await Task.Run(() =>
            {
                var r = new ResultadoRemedio();
                if (conArranque)
                {
                    Remediacion.DetenerEjecucion(a.Ruta, r);
                    Remediacion.QuitarArranques(Remediacion.ArranquesQueLoUsan(a.Ruta), r);
                    Remediacion.DetenerEjecucion(a.Ruta, r);   // por si el arranque lo relanzó entretanto
                }
                try
                {
                    switch (accion)
                    {
                        case "desinfectar": Remediacion.Desinfectar(a.Ruta, r); break;
                        case "cuarentena": Remediacion.Cuarentena(a.Ruta, motivo, r); break;
                        default: Remediacion.Eliminar(a.Ruta, motivo, r); break;
                    }
                }
                catch (Exception ex) { r.Errores.Add(ex.Message); }
                if (r.Registros.Count > 0) Contexto.Respaldos.Guardar(r.Registros);
                return r;
            });

            if (!File.Exists(a.Ruta))
            {
                _todos.Remove(a);
                if (Archivos.FirstOrDefault(x => x.A == a) is { } item) Archivos.Remove(item);
            }
            else if (accion == "desinfectar")
            {
                a.Defender = res.Ok ? "Defender: limpio (desinfectado)" : a.Defender;
                ListaArch_SelectionChanged(ListaArch, null!);
            }
            var pasos = res.Pasos.Count == 0 ? "" : "• " + string.Join("\n• ", res.Pasos);
            Info(res.Ok ? InfoBarSeverity.Success : res.Pasos.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                 res.Ok ? accion switch { "desinfectar" => "Desinfección completada", "cuarentena" => "En cuarentena", _ => "Eliminado" } : "Completado con problemas",
                 pasos + (res.Errores.Count == 0 ? "" : (pasos.Length > 0 ? "\n" : "") + "✖ " + string.Join("\n✖ ", res.Errores))
                 + (res.Registros.Count > 0 ? "\nQueda registrado en «Sesiones guardadas»." : ""));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo completar", ex.Message); }
        finally
        {
            _ocupado = false; PanelAmenaza.IsHitTestVisible = true; BtnAnalizarArch.IsEnabled = true;
            BarraArch.IsIndeterminate = false; BarraArch.Visibility = Visibility.Collapsed;
            TxtSubArch.Text = $"{_todos.Count} archivos analizados";
            ActualizarBotonCuarentena();
        }
    }

    // ------------------------------------------------------------ gestión de la cuarentena
    private void ActualizarBotonCuarentena()
    {
        var n = Remediacion.ListarCuarentena().Count;
        TxtBtnCuarentena.Text = n == 0 ? "Cuarentena" : $"Cuarentena ({n})";
    }

    private async void Cuarentena_Click(object sender, RoutedEventArgs e)
    {
        var lista = new StackPanel { Spacing = 6, MinWidth = 520 };
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Cuarentena", CloseButtonText = "Cerrar",
            Content = new ScrollViewer { Content = lista, MaxHeight = 460 }
        };
        void Pintar()
        {
            lista.Children.Clear();
            var items = Remediacion.ListarCuarentena();
            if (items.Count == 0) { lista.Children.Add(new TextBlock { Text = "No hay archivos en cuarentena.", Foreground = ArchivoItem.R("TextFillColorSecondaryBrush") }); return; }
            lista.Children.Add(new TextBlock
            {
                Text = "Los archivos están neutralizados (cifrados): no se pueden ejecutar ni abrir. Restaurar los devuelve tal cual a su sitio, con su marca de descarga.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = ArchivoItem.R("TextFillColorSecondaryBrush")
            });
            foreach (var q in items)
            {
                var restaurar = new Button { Content = "Restaurar" };
                var borrar = new Button { Content = "Eliminar" };
                var aviso = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ArchivoItem.R("SystemFillColorCriticalBrush") };
                restaurar.Click += async (_, _) =>
                {
                    if (restaurar.Content as string != "¿Seguro? Restaurar") { restaurar.Content = "¿Seguro? Restaurar"; aviso.Text = "Volverá a ser un archivo ejecutable en su ubicación original."; return; }
                    try
                    {
                        await Task.Run(() =>
                        {
                            var s = Sesiones.Listar().FirstOrDefault(x => x.Cambios.Any(c => c.Id == q.Id && !c.Restaurado));
                            if (s is not null)
                            {
                                var (_, err) = Sesiones.Restaurar(s, new[] { q.Id });
                                if (err.Count > 0) throw new InvalidOperationException(err.Values.First());
                            }
                            else new Motor().Revertir(Remediacion.RegistroCuarentena(q.Id) ?? throw new FileNotFoundException("Falta el registro de cuarentena"));
                        });
                        Pintar(); ActualizarBotonCuarentena();
                    }
                    catch (Exception ex) { aviso.Text = ex.Message; }
                };
                borrar.Click += (_, _) =>
                {
                    if (borrar.Content as string != "¿Seguro? Eliminar") { borrar.Content = "¿Seguro? Eliminar"; aviso.Text = "Se borrará definitivamente; no se podrá restaurar."; return; }
                    try { Remediacion.VaciarElemento(q.Id); Pintar(); ActualizarBotonCuarentena(); }
                    catch (Exception ex) { aviso.Text = ex.Message; }
                };
                var info = new StackPanel { Spacing = 2 };
                info.Children.Add(new TextBlock { Text = Path.GetFileName(q.Original), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                info.Children.Add(new TextBlock
                {
                    Text = $"{q.Original}\n{q.Fecha:dd/MM/yyyy HH:mm} · {Procesos.Bytes(q.Tamano)}" + (q.Motivo.Length > 0 ? $" · {q.Motivo}" : ""),
                    FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = ArchivoItem.R("TextFillColorSecondaryBrush")
                });
                info.Children.Add(aviso);
                var botones = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                botones.Children.Add(restaurar); botones.Children.Add(borrar);
                var g = new Grid { ColumnSpacing = 10, Padding = new Thickness(10) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(botones, 1);
                g.Children.Add(info); g.Children.Add(botones);
                lista.Children.Add(new Border
                {
                    Child = g, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                    BorderBrush = ArchivoItem.R("CardStrokeColorDefaultBrush"), Background = ArchivoItem.R("CardBackgroundFillColorDefaultBrush")
                });
            }
        }
        Pintar();
        await dlg.ShowAsync();
    }

    private void VirusTotal_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is { Sha256.Length: 64 } a)
            Process.Start(new ProcessStartInfo($"https://www.virustotal.com/gui/file/{a.Sha256.ToLowerInvariant()}") { UseShellExecute = true });
    }

    private void AbrirArch_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is { } a && File.Exists(a.Ruta)) Process.Start("explorer.exe", $"/select,\"{a.Ruta}\"");
    }

    private void CopiarHash_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is not { } a) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(a.Sha256);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoArch.Severity = s; InfoArch.Title = t; InfoArch.Message = m; InfoArch.IsOpen = true;
    }
}
