using System.Diagnostics;
using System.Text.Json.Nodes;
using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>
/// Herramienta Espacio en disco: duplicados, carpetas generadas de proyectos inactivos, carpetas
/// vacías, archivos grandes y carpetas que más ocupan. Todo lo que se elimina va a la papelera
/// con respaldo (aparece en Sesiones guardadas y se deshace desde allí o con «Deshacer»).
/// </summary>
public sealed partial class EspacioView : UserControl, IVistaHerramienta
{
    private const string Nombre = "Espacio en disco";
    private const int MaxFilas = 300;
    private ResultadoEspacio? _r;
    private readonly List<string> _raices = EspacioDisco.RaicesPorDefecto();
    private readonly Dictionary<string, (string Motivo, long Bytes)> _marcados = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private bool _cargado, _ocupado;
    private string _seccion = "uni";
    private List<UnidadDisco>? _unidades;
    private List<SistemaDetectado> _sinLetra = new();
    private bool _buscandoUnidades;

    public EspacioView()
    {
        InitializeComponent();
        MostrarRaices();
        ActualizarDisco();
    }

    public void Activar()
    {
        if (_cargado) return;
        _cargado = true;
        _r = EspacioDisco.Cargar();
        if (_r is not null)
        {
            _raices.Clear(); _raices.AddRange(_r.Raices);
            MostrarRaices();
            MarcarRecomendados();
            TxtProgreso.Text = $"Último análisis {Hace(_r.Fecha)} · {_r.Archivos:N0} archivos en {_r.Segundos:0.#} s ({_r.Medio}). Pulsa «Analizar» para actualizarlo.";
        }
        else TxtProgreso.Text = "Pulsa «Analizar» para empezar. Solo se lee: nada se elimina sin tu confirmación.";
        Pintar();
    }

    public void Desactivar() { }
    public void Recargar() { if (!_ocupado) { _cargado = false; Activar(); } }

    // ------------------------------------------------------------ inicio
    public static Resumen CalcularResumen()
    {
        var r = EspacioDisco.Cargar();
        if (r is null)
        {
            var d = new DriveInfo(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!);
            return new($"Sin analizar · {d.Name.TrimEnd('\\')} {Procesos.Bytes(d.AvailableFreeSpace)} libres");
        }
        var rec = r.Recuperable;
        return new($"{Procesos.Bytes(rec)} recuperables · {r.Duplicados.Count} duplicados · {r.Generadas.Count} carpetas de desarrollo · {Hace(r.Fecha)}",
                   rec > 5L << 30 ? NivelResumen.Aviso : NivelResumen.Bien);
    }

    public static Resumen AnalizarDesdeInicio()
    {
        var raices = EspacioDisco.Cargar()?.Raices is { Count: > 0 } g ? g : EspacioDisco.RaicesPorDefecto();
        EspacioDisco.Guardar(EspacioDisco.Analizar(raices));
        return CalcularResumen();
    }

    private static string Hace(DateTime f)
    {
        var t = DateTime.Now - f;
        return t.TotalMinutes < 2 ? "ahora mismo" : t.TotalHours < 1 ? $"hace {t.TotalMinutes:0} min" : t.TotalDays < 1 ? $"hace {t.TotalHours:0} h"
             : t.TotalDays < 2 ? "ayer" : $"hace {t.TotalDays:0} días";
    }

    // ------------------------------------------------------------ carpetas a analizar
    private void MostrarRaices()
    {
        PanelRaices.Children.Clear();
        foreach (var r in _raices)
        {
            var b = new Button { Padding = new Thickness(10, 4, 8, 4) };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            sp.Children.Add(Fa.Icono(Fa.Carpeta, 13));
            sp.Children.Add(new TextBlock { Text = r });
            if (_raices.Count > 1) { var x = Fa.Icono(Fa.Cerrar, 10); x.Foreground = R("TextFillColorTertiaryBrush"); sp.Children.Add(x); }
            b.Content = sp;
            ToolTipService.SetToolTip(b, _raices.Count > 1 ? "Quitar del análisis" : "Carpeta analizada");
            var ruta = r;
            b.Click += (_, _) => { if (_raices.Count > 1 && !_ocupado) { _raices.Remove(ruta); MostrarRaices(); } };
            PanelRaices.Children.Add(b);
        }
        ActualizarDisco();
    }

    private async void AnadirCarpeta_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.Shell));
        var f = await picker.PickSingleFolderAsync();
        if (f is null) return;
        var ruta = f.Path.TrimEnd('\\');
        if (_raices.Any(r => ruta.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase) || ruta.Equals(r, StringComparison.OrdinalIgnoreCase)))
        { Info(InfoBarSeverity.Informational, "Ya incluida", "Esa carpeta ya está dentro de una de las que se analizan."); return; }
        _raices.RemoveAll(r => r.StartsWith(ruta + "\\", StringComparison.OrdinalIgnoreCase));   // la nueva contiene a otra
        _raices.Add(ruta.Length == 2 ? ruta + "\\" : ruta);
        MostrarRaices();
    }

    private void Restablecer_Click(object sender, RoutedEventArgs e)
    {
        if (_ocupado) return;
        _raices.Clear(); _raices.AddRange(EspacioDisco.RaicesPorDefecto());
        MostrarRaices();
    }

    private void ActualizarDisco()
    {
        try
        {
            var d = new DriveInfo(Path.GetPathRoot(_raices[0])!);
            TxtUnidad.Text = $"Disco {d.Name.TrimEnd('\\')}" + (EspacioDisco.TipoMedio(_raices[0]) is var m && m != "Desconocido" ? $" ({m})" : "");
            BarraDisco.Value = 100.0 * (d.TotalSize - d.AvailableFreeSpace) / d.TotalSize;
            TxtDisco.Text = $"{Procesos.Bytes(d.AvailableFreeSpace)} libres de {Procesos.Bytes(d.TotalSize)}";
        }
        catch { TxtDisco.Text = ""; }
    }

    // ------------------------------------------------------------ análisis
    private async void Analizar_Click(object sender, RoutedEventArgs e)
    {
        if (_ocupado) { _cts?.Cancel(); return; }
        await AnalizarAsync();
    }

    private async Task AnalizarAsync()
    {
        if (_ocupado) return;
        _ocupado = true; _cts = new CancellationTokenSource();
        TxtAnalizar.Text = "Cancelar"; IcoAnalizar.Glyph = Fa.Cerrar; BarraEsp.Visibility = Visibility.Visible; BtnPapelera.IsEnabled = false;
        var raices = _raices.ToList();
        var prog = new Progress<string>(s => TxtProgreso.Text = s);
        try
        {
            var r = await Task.Run(() => EspacioDisco.Analizar(raices, prog, _cts.Token));
            EspacioDisco.Guardar(r);
            _r = r;
            MarcarRecomendados();
            TxtProgreso.Text = $"{r.Archivos:N0} archivos ({Procesos.Bytes(r.Bytes)}) en {r.Segundos:0.#} s · {r.Medio}, {r.Hilos} hilo{(r.Hilos == 1 ? "" : "s")}"
                             + (r.HashesDeCache > 0 ? $" · {r.HashesDeCache:N0} hashes reutilizados de la caché" : "");
        }
        catch (OperationCanceledException) { TxtProgreso.Text = "Análisis cancelado."; }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al analizar", ex.Message); }
        finally
        {
            _ocupado = false; TxtAnalizar.Text = "Analizar"; IcoAnalizar.Glyph = Fa.Buscar; BarraEsp.Visibility = Visibility.Collapsed;
            ActualizarDisco();
            Pintar();
        }
    }

    // ------------------------------------------------------------ selección
    private void MarcarRecomendados()
    {
        _marcados.Clear();
        if (_r is null) return;
        foreach (var g in _r.Duplicados)
            foreach (var c in g.Rutas.Skip(1)) _marcados[c] = ($"duplicado de {g.Rutas[0]}", g.Bytes);
        foreach (var d in _r.Generadas.Where(d => d.Tipo == TipoGenerada.Regenerable))
            _marcados[d.Ruta] = ($"carpeta generada de un proyecto sin cambios desde {d.UltimaActividad:yyyy-MM-dd}", d.Bytes);
    }

    private void Recomendados_Click(object sender, RoutedEventArgs e) { MarcarRecomendados(); Pintar(); }
    private void Desmarcar_Click(object sender, RoutedEventArgs e) { _marcados.Clear(); Pintar(); }

    private void Secciones_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _seccion = sender.SelectedItem?.Tag as string ?? "dup";
        Pintar();
    }

    private void ActualizarTotal()
    {
        var bytes = _marcados.Values.Sum(v => v.Bytes);
        TxtTotal.Text = _r is null ? "Sin analizar"
            : $"Marcado: {_marcados.Count:N0} elemento{(_marcados.Count == 1 ? "" : "s")} · {Procesos.Bytes(bytes)}   ·   Recuperable sin dudas: {Procesos.Bytes(_r.Recuperable)}";
        TxtBtnPapelera.Text = _marcados.Count > 0 ? $"Enviar a la papelera ({Procesos.Bytes(bytes)})" : "Enviar a la papelera";
        BtnPapelera.IsEnabled = !_ocupado && _marcados.Count > 0;
    }

    // ------------------------------------------------------------ listas
    private void Pintar()
    {
        PanelLista.Children.Clear();
        var r = _r;
        SecDup.Text = r is null ? "Duplicados" : $"Duplicados ({r.Duplicados.Count})";
        SecDev.Text = r is null ? "Basura de desarrollo" : $"Basura de desarrollo ({r.Generadas.Count})";
        SecVac.Text = r is null ? "Carpetas vacías" : $"Carpetas vacías ({r.Vacias.Count})";
        SecGra.Text = r is null ? "Archivos grandes" : $"Archivos grandes ({r.Grandes.Count})";
        ActualizarTotal();
        if (_seccion == "uni") { PintarUnidades(); return; }
        if (r is null) { Vacio("Todavía no hay análisis", "Elige qué carpetas analizar y pulsa «Analizar». La primera vez puede tardar unos minutos en discos grandes o mecánicos."); return; }

        switch (_seccion)
        {
            case "dup":
                Nota($"Archivos de 1 MB o más con contenido idéntico (SHA-256). Se conserva siempre el más antiguo; las copias quedan marcadas. Recuperable: {Procesos.Bytes(r.Duplicados.Sum(d => d.Recuperable))}.");
                if (r.Duplicados.Count == 0) { Vacio("Sin duplicados", "No hay archivos repetidos de 1 MB o más (fuera de AppData, .git y node_modules)."); break; }
                foreach (var g in r.Duplicados.Take(MaxFilas))
                {
                    var grupo = new StackPanel { Spacing = 2 };
                    grupo.Children.Add(new TextBlock
                    {
                        Text = $"{Path.GetFileName(g.Rutas[0])}  ·  {Procesos.Bytes(g.Bytes)} × {g.Rutas.Count}  ·  recuperable {Procesos.Bytes(g.Recuperable)}",
                        FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 8, 0, 2)
                    });
                    for (var i = 0; i < g.Rutas.Count; i++)
                        grupo.Children.Add(i == 0
                            ? Fila(Path.GetDirectoryName(g.Rutas[i])!, "", g.Bytes, g.Rutas[i], null, false, Insignia("Se conserva", "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush"))
                            : Fila(Path.GetDirectoryName(g.Rutas[i])!, "", g.Bytes, g.Rutas[i], $"duplicado de {g.Rutas[0]}", false, Insignia("Copia", "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush")));
                    PanelLista.Children.Add(grupo);
                }
                Recorte(r.Duplicados.Count);
                break;

            case "dev":
                Nota($"Carpetas que generan las herramientas de desarrollo (node_modules, .venv, __pycache__, target de Rust, .next…) en proyectos sin cambios en 90 días. "
                     + $"«Regenerable» se recrea con la herramienta del proyecto (npm install, pip…); «Revisar» puede ser un resultado deliberado. "
                     + $"No se tocan {r.GeneradasActivas} carpetas de proyectos activos"
                     + (r.GeneradasPequenas > 0 ? $" ni {r.GeneradasPequenas} dist/build pequeñas ({Procesos.Bytes(r.BytesPequenas)})." : "."));
                if (r.Generadas.Count == 0) { Vacio("Nada que limpiar", "No hay carpetas generadas en proyectos inactivos."); break; }
                foreach (var d in r.Generadas.Take(MaxFilas))
                    PanelLista.Children.Add(Fila($"{Path.GetFileName(d.Ruta)}  ·  {Path.GetFileName(d.Proyecto)}",
                        $"{d.Ruta}\nProyecto sin cambios desde {d.UltimaActividad:yyyy-MM-dd} ({(DateTime.Now - d.UltimaActividad).TotalDays:0} días)",
                        d.Bytes, d.Ruta, $"carpeta generada de un proyecto sin cambios desde {d.UltimaActividad:yyyy-MM-dd}", true,
                        d.Tipo == TipoGenerada.Regenerable ? Insignia("Regenerable", "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush")
                                                           : Insignia("Revisar", "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush")));
                Recorte(r.Generadas.Count);
                break;

            case "vac":
                Nota("Carpetas sin ningún archivo (solo se muestra la superior de cada rama). Nunca se proponen tus carpetas de usuario (Música, Vídeos…), destinos de enlaces ni carpetas de AppData o .git. Algunas apps esperan encontrar sus carpetas: revisa antes de marcar.");
                if (r.Vacias.Count == 0) { Vacio("Sin carpetas vacías", ""); break; }
                foreach (var v in r.Vacias.Take(MaxFilas))
                    PanelLista.Children.Add(Fila(Path.GetFileName(v.Ruta), v.Ruta + (v.Anidadas > 0 ? $"\nIncluye {v.Anidadas} subcarpeta{(v.Anidadas == 1 ? "" : "s")} vacía{(v.Anidadas == 1 ? "" : "s")}" : ""),
                        -1, v.Ruta, "carpeta vacía", true));
                Recorte(r.Vacias.Count);
                break;

            case "gra":
                Nota($"Los {r.Grandes.Count} archivos más grandes (≥ {Procesos.Bytes(EspacioDisco.MinGrande)}). Ninguno se marca solo: revisa si los necesitas.");
                if (r.Grandes.Count == 0) { Vacio("Ningún archivo grande", ""); break; }
                foreach (var g in r.Grandes)
                    PanelLista.Children.Add(Fila(Path.GetFileName(g.Ruta), $"{Path.GetDirectoryName(g.Ruta)}\nModificado {g.Modificado:yyyy-MM-dd} · último acceso {g.UltimoAcceso:yyyy-MM-dd}",
                        g.Bytes, g.Ruta, "archivo grande", false));
                break;

            case "car":
                Nota("Lo que ocupa cada carpeta (dos niveles por debajo de lo analizado). Solo informativo: abre la carpeta para revisarla.");
                foreach (var c in r.Carpetas)
                    PanelLista.Children.Add(Fila(c.Nivel == 0 ? c.Ruta : Path.GetFileName(c.Ruta), c.Nivel == 0 ? "Total analizado" : c.Ruta,
                        c.Bytes, c.Ruta, null, true, c.Nivel == 0 ? Insignia("Raíz", "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush") : null,
                        c.Nivel == 0 ? null : c.Porcentaje));
                break;
        }
    }

    // ------------------------------------------------------------ unidades y sistemas
    private async Task BuscarUnidades()
    {
        if (_buscandoUnidades) return;
        _buscandoUnidades = true;
        try
        {
            var t1 = Task.Run(SistemasUnidad.Unidades);
            var t2 = Task.Run(SistemasUnidad.SistemasSinLetra);
            _unidades = await t1; _sinLetra = await t2;
        }
        catch (Exception ex) { _unidades = new(); Info(InfoBarSeverity.Error, "No se pudieron leer las unidades", ex.Message); }
        finally { _buscandoUnidades = false; if (_seccion == "uni") Pintar(); }
    }

    private void PintarUnidades()
    {
        if (_unidades is null)
        {
            Nota("Buscando unidades y sistemas operativos…");
            _ = BuscarUnidades();
            return;
        }
        var cab = new Grid();
        cab.Children.Add(Ui.Nota("Analiza cualquier unidad (duplicados, basura de desarrollo, carpetas vacías…) o limpia el sistema operativo que contiene con la limpieza propia de ese sistema."));
        var refrescar = Ui.BotonIcono("", "Volver a buscar unidades", () => { _unidades = null; Pintar(); });
        refrescar.HorizontalAlignment = HorizontalAlignment.Right;
        cab.Children.Add(refrescar);
        PanelLista.Children.Add(cab);

        foreach (var u in _unidades)
        {
            var usado = u.Total == 0 ? 0 : 100.0 * (u.Total - u.Libre) / u.Total;
            var tono = usado > 90 ? Tono.Critico : usado > 80 ? Tono.Aviso : Tono.Neutro;
            var analizar = Fa.Boton(Fa.Buscar, "Analizar esta unidad", "Duplicados, basura de desarrollo, carpetas vacías y archivos grandes", acento: true);
            analizar.IsEnabled = !_ocupado;
            analizar.Click += async (_, _) =>
            {
                _raices.Clear(); _raices.Add(u.Raiz); MostrarRaices();
                Secciones.SelectedItem = SecDup;
                await AnalizarAsync();
            };
            var anadir = Ui.BotonIcono("", "Añadir esta unidad al análisis", () =>
            {
                if (_ocupado || _raices.Any(x => x.Equals(u.Raiz, StringComparison.OrdinalIgnoreCase))) return;
                _raices.RemoveAll(x => x.StartsWith(u.Raiz, StringComparison.OrdinalIgnoreCase));
                _raices.Add(u.Raiz); MostrarRaices();
                Info(InfoBarSeverity.Informational, $"{u.Letra} añadida", "Pulsa «Analizar» para incluirla.");
            });
            var insignias = new List<UIElement> { Ui.Insignia(u.Medio is "SSD" or "HDD" ? u.Medio : u.Tipo) };
            if (u.Sistemas.Count == 0) insignias.Add(Ui.Insignia("Sin sistema operativo"));
            var tarjeta = Ui.Tarjeta(Ui.Icono("", tono), $"{u.Letra} {u.Etiqueta}".Trim(),
                $"{u.Formato} · {Procesos.Bytes(u.Libre)} libres de {Procesos.Bytes(u.Total)}",
                $"{usado:0} % usado", tono, insignias, new UIElement[] { analizar, anadir });
            ((StackPanel)((Grid)tarjeta.Child).Children[1]).Children.Add(new ProgressBar
            {
                Value = usado, Maximum = 100, Height = 4, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0)
            });
            PanelLista.Children.Add(tarjeta);

            foreach (var s in u.Sistemas)
            {
                var limpiar = Fa.Boton(Fa.Escoba, "Limpiar este sistema…", "Limpieza específica de este sistema operativo");
                limpiar.IsEnabled = !_ocupado;
                limpiar.Click += async (_, _) => await LimpiarSistema(s);
                var fila = Ui.Tarjeta(Ui.Icono(GlifoSistema(s.Tipo), Tono.Neutro), s.Nombre, s.Detalle, botones: new UIElement[] { limpiar });
                fila.Margin = new Thickness(36, 0, 0, 0);
                PanelLista.Children.Add(fila);
            }
        }

        if (_sinLetra.Count > 0)
        {
            PanelLista.Children.Add(Ui.Titulo("Otros sistemas en tus discos (Windows no puede leerlos)"));
            foreach (var s in _sinLetra)
                PanelLista.Children.Add(Ui.Tarjeta(Ui.Icono(GlifoSistema(s.Tipo)), s.Nombre, $"{s.Detalle}\n{SistemasUnidad.Instrucciones(s)}",
                    insignias: new[] { Ui.Insignia("Solo informe") }));
        }
    }

    private static string GlifoSistema(TipoSistema t) => t switch
    {
        TipoSistema.WindowsActual or TipoSistema.WindowsInstalado => "",
        TipoSistema.WindowsAnterior => "",
        TipoSistema.Docker => "",
        _ => ""
    };

    /// <summary>Diálogo con la limpieza específica del sistema: mide cada categoría mientras se muestra y limpia las marcadas.</summary>
    private async Task LimpiarSistema(SistemaDetectado s)
    {
        var cats = SistemasUnidad.Limpieza(s);
        var filas = new List<(CategoriaLimpieza C, CheckBox Caja, TextBlock Tam)>();
        var lista = new StackPanel { Spacing = 6, MinWidth = 560 };
        lista.Children.Add(Ui.Nota(s.Tipo switch
        {
            TipoSistema.WindowsActual => "Las mismas categorías que el Limpiador de PC: temporales y cachés que se regeneran.",
            TipoSistema.WindowsInstalado => "Ese Windows no se está ejecutando, así que sus temporales y cachés se pueden borrar sin que nada los tenga abiertos. Nunca se tocan documentos, cookies, historial ni contraseñas.",
            TipoSistema.WindowsAnterior => "Windows.old es una copia completa de tu Windows anterior.",
            TipoSistema.LinuxWsl => "Los comandos se ejecutan dentro de esa distribución como root (wsl -d … -u root). Después, compactar el disco virtual devuelve el espacio a Windows.",
            TipoSistema.Docker => "Usa la línea de comandos de Docker (docker builder/image/container prune). Nunca toca imágenes con etiqueta ni volúmenes.",
            _ => ""
        }));
        foreach (var c in cats)
        {
            var habil = !c.Admin || App.EsAdmin;
            var caja = new CheckBox { IsChecked = c.PorDefecto && habil, IsEnabled = habil, MinWidth = 0 };
            var tam = new TextBlock { Text = "midiendo…", MinWidth = 110, TextAlignment = TextAlignment.Right };
            var ins = new List<UIElement>();
            if (c.Admin) ins.Add(Ui.Insignia(habil ? "Admin" : "Requiere admin", habil ? Tono.Neutro : Tono.Aviso));
            if (c.Irreversible) ins.Add(Ui.Insignia("Irreversible", Tono.Critico));
            var t = Ui.Tarjeta(caja, c.Nombre, c.Descripcion + (c.Nota is null ? "" : "\n" + c.Nota), insignias: ins);
            Grid.SetColumn(tam, 2); tam.VerticalAlignment = VerticalAlignment.Center; ((Grid)t.Child).Children.Add(tam);
            lista.Children.Add(t);
            filas.Add((c, caja, tam));
        }
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"Limpiar {s.Nombre}", Content = new ScrollViewer { Content = lista, MaxHeight = 520 },
            PrimaryButtonText = "Limpiar lo marcado", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close,
        };
        dlg.Resources["ContentDialogMaxWidth"] = 760.0;

        // Medir en segundo plano mientras el diálogo está abierto.
        _ = Task.Run(() =>
        {
            foreach (var f in filas)
            {
                if (f.C.Admin && !App.EsAdmin) { DispatcherQueue.TryEnqueue(() => f.Tam.Text = "—"); continue; }
                LimpiezaPc.Analizar(f.C);
                DispatcherQueue.TryEnqueue(() =>
                {
                    f.Tam.Text = f.C.Error is { } err ? err : f.C.Bytes == 0 ? "vacío" : Procesos.Bytes(f.C.Bytes);
                    f.Tam.TextWrapping = TextWrapping.Wrap; f.Tam.MaxWidth = 170;
                    f.Tam.Foreground = Ui.R(f.C.Error is not null ? "SystemFillColorCautionBrush" : f.C.Bytes > 500L << 20 ? "SystemFillColorCautionBrush" : "TextFillColorPrimaryBrush");
                });
            }
        });

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var sel = filas.Where(f => f.Caja.IsChecked == true && f.Caja.IsEnabled).Select(f => f.C).ToList();
        if (sel.Count == 0) return;
        if (sel.Any(c => c.Irreversible))
        {
            var conf = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "Hay elementos irreversibles",
                Content = string.Join("\n", sel.Where(c => c.Irreversible).Select(c => $"• {c.Nombre}: {c.Nota ?? c.Descripcion}")) + "\n\n¿Continuar?",
                PrimaryButtonText = "Sí, limpiar", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
            };
            if (await conf.ShowAsync() != ContentDialogResult.Primary) return;
        }

        _ocupado = true; BarraEsp.Visibility = Visibility.Visible; BtnAnalizar.IsEnabled = false; BtnPapelera.IsEnabled = false;
        long liberados = 0; int borrados = 0, omitidos = 0;
        var errores = new List<string>();
        try
        {
            var prog = new Progress<string>(x => TxtProgreso.Text = x);
            foreach (var c in sel)
            {
                TxtProgreso.Text = $"Limpiando: {c.Nombre}…";
                try
                {
                    var r = await Task.Run(() => LimpiezaPc.Limpiar(c, prog));
                    liberados += r.Liberados; borrados += r.Borrados; omitidos += r.Omitidos;
                }
                catch (Exception ex) { errores.Add($"{c.Nombre}: {ex.Message}"); }
            }
            Info(errores.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, $"{s.Nombre}: liberados {Procesos.Bytes(liberados)}",
                 (borrados > 0 ? $"{borrados:N0} archivos eliminados. " : "") + (omitidos > 0 ? $"{omitidos:N0} en uso o sin permiso se omitieron. " : "")
                 + (errores.Count > 0 ? string.Join("; ", errores) : ""));
            TxtProgreso.Text = "Limpieza completada.";
        }
        finally
        {
            _ocupado = false; BarraEsp.Visibility = Visibility.Collapsed; BtnAnalizar.IsEnabled = true;
            ActualizarDisco();
            _unidades = null;
            Pintar();
        }
    }

    private void Recorte(int total)
    {
        if (total > MaxFilas) Nota($"Se muestran los {MaxFilas} primeros de {total:N0}.");
    }

    private void Nota(string t) => PanelLista.Children.Add(new TextBlock
    {
        Text = t, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush"), Margin = new Thickness(2, 0, 0, 4)
    });

    private void Vacio(string titulo, string texto)
    {
        var sp = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 40, 0, 0) };
        sp.Children.Add(new FontIcon { Glyph = "", FontSize = 32, Foreground = R("TextFillColorTertiaryBrush") });
        sp.Children.Add(new TextBlock { Text = titulo, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        if (texto.Length > 0) sp.Children.Add(new TextBlock { Text = texto, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, TextAlignment = TextAlignment.Center, Foreground = R("TextFillColorSecondaryBrush") });
        PanelLista.Children.Add(sp);
    }

    /// <param name="motivo">null = sin casilla (solo informativo o elemento que se conserva).</param>
    private Border Fila(string titulo, string detalle, long bytes, string ruta, string? motivo, bool esDir, Border? insignia = null, double? porcentaje = null)
    {
        var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 8, 8, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (motivo is not null)
        {
            var caja = new CheckBox { IsChecked = _marcados.ContainsKey(ruta), MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, IsEnabled = !_ocupado };
            caja.Checked += (_, _) => { _marcados[ruta] = (motivo, Math.Max(0, bytes)); ActualizarTotal(); };
            caja.Unchecked += (_, _) => { _marcados.Remove(ruta); ActualizarTotal(); };
            g.Children.Add(caja);
        }
        else g.Children.Add(new FontIcon { Glyph = esDir ? "" : "", FontSize = 16, Width = 20, VerticalAlignment = VerticalAlignment.Center, Foreground = R("TextFillColorTertiaryBrush") });

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var cab = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        cab.Children.Add(new TextBlock { Text = titulo, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (insignia is not null) cab.Children.Add(insignia);
        info.Children.Add(cab);
        if (detalle.Length > 0) info.Children.Add(new TextBlock { Text = detalle, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush"), IsTextSelectionEnabled = true });
        if (porcentaje is { } p) info.Children.Add(new ProgressBar { Value = p, Maximum = 100, Height = 4, Margin = new Thickness(0, 4, 0, 0), MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left });
        Grid.SetColumn(info, 1);
        g.Children.Add(info);

        var tam = new TextBlock
        {
            Text = bytes < 0 ? "" : Procesos.Bytes(bytes) + (porcentaje is { } q ? $"\n{q:0.#} %" : ""), FontWeight = FontWeights.SemiBold, MinWidth = 90,
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Foreground = R(bytes >= 1L << 30 ? "SystemFillColorCautionBrush" : "TextFillColorPrimaryBrush")
        };
        Grid.SetColumn(tam, 2);
        g.Children.Add(tam);

        var abrir = new Button { Content = Fa.Icono(Fa.CarpetaAbierta), Padding = new Thickness(9, 8, 9, 8), VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(abrir, "Mostrar en el Explorador");
        abrir.Click += (_, _) => Abrir(ruta);
        Grid.SetColumn(abrir, 3);
        g.Children.Add(abrir);

        return new Border
        {
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = g,
            Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("CardStrokeColorDefaultBrush")
        };
    }

    private void Abrir(string ruta)
    {
        if (File.Exists(ruta) || Directory.Exists(ruta)) Process.Start("explorer.exe", $"/select,\"{ruta}\"");
        else Info(InfoBarSeverity.Warning, "Ya no existe", ruta);
    }

    // ------------------------------------------------------------ enviar a la papelera
    private async void Papelera_Click(object sender, RoutedEventArgs e)
    {
        if (_r is null || _marcados.Count == 0) return;
        var sel = _marcados.ToList();
        var bytes = sel.Sum(s => s.Value.Bytes);
        var cuerpo = new StackPanel { Spacing = 8 };
        void Linea(string t, int n) { if (n > 0) cuerpo.Children.Add(new TextBlock { Text = $"• {t}: {n:N0}" }); }
        var porRuta = sel.Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Linea("Copias duplicadas", _r.Duplicados.Sum(g => g.Rutas.Skip(1).Count(porRuta.Contains)));
        Linea("Carpetas de desarrollo", _r.Generadas.Count(g => porRuta.Contains(g.Ruta)));
        Linea("Carpetas vacías", _r.Vacias.Count(v => porRuta.Contains(v.Ruta)));
        Linea("Archivos grandes", _r.Grandes.Count(g => porRuta.Contains(g.Ruta)));
        cuerpo.Children.Add(new TextBlock
        {
            Text = "Van a la papelera de reciclaje y quedan registrados en «Sesiones guardadas»: puedes deshacerlo desde allí o con el botón «Deshacer». "
                 + "Si algo no cabe en la papelera, Windows te preguntará antes de borrarlo definitivamente.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush")
        });
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"¿Enviar {sel.Count:N0} elemento{(sel.Count == 1 ? "" : "s")} ({Procesos.Bytes(bytes)}) a la papelera?", Content = cuerpo,
            PrimaryButtonText = "Enviar a la papelera", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _ocupado = true; BtnPapelera.IsEnabled = false; BtnAnalizar.IsEnabled = false; BarraEsp.Visibility = Visibility.Visible;
        var registros = new List<JsonObject>();
        var errores = new List<string>();
        string? sesion = null;
        try
        {
            var prog = new Progress<string>(s => TxtProgreso.Text = s);
            sesion = await Task.Run(() =>
            {
                var n = 0;
                foreach (var (ruta, (motivo, _)) in sel)
                {
                    ((IProgress<string>)prog).Report($"Enviando a la papelera ({++n} de {sel.Count}): {ruta}");
                    try { registros.Add(ArchivosSeguro.EnviarAPapelera(ruta, Nombre, motivo)); }
                    catch (Exception ex) { errores.Add($"{Path.GetFileName(ruta)}: {ex.Message}"); }
                }
                return registros.Count > 0 ? Contexto.Respaldos.Guardar(registros) : null;
            });

            var hechos = registros.Select(x => x["Original"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var g in _r.Duplicados) g.Rutas.RemoveAll(x => hechos.Contains(x));
            _r.Duplicados.RemoveAll(g => g.Rutas.Count < 2);
            _r.Generadas.RemoveAll(x => hechos.Contains(x.Ruta));
            _r.Vacias.RemoveAll(x => hechos.Contains(x.Ruta));
            _r.Grandes.RemoveAll(x => hechos.Contains(x.Ruta));
            foreach (var h in hechos) _marcados.Remove(h);
            EspacioDisco.Guardar(_r);

            var liberado = sel.Where(s => hechos.Contains(s.Key)).Sum(s => s.Value.Bytes);
            TxtProgreso.Text = $"{hechos.Count:N0} elementos enviados a la papelera ({Procesos.Bytes(liberado)}).";
            Button? deshacer = null;
            if (sesion is not null)
            {
                deshacer = new Button { Content = "Deshacer" };
                var archivo = sesion;
                deshacer.Click += async (_, _) => await Deshacer(archivo);
            }
            Info(errores.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                 $"{hechos.Count:N0} elementos en la papelera · {Procesos.Bytes(liberado)}",
                 (errores.Count == 0 ? "" : $"{errores.Count} no se pudieron enviar: " + string.Join("; ", errores.Take(5)) + (errores.Count > 5 ? "…" : "") + ". ")
                 + "El espacio se libera del todo al vaciar la papelera.", deshacer);
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al enviar a la papelera", ex.Message); }
        finally
        {
            _ocupado = false; BtnAnalizar.IsEnabled = true; BarraEsp.Visibility = Visibility.Collapsed;
            ActualizarDisco();
            Pintar();
        }
    }

    private async Task Deshacer(string archivo)
    {
        _ocupado = true; BarraEsp.Visibility = Visibility.Visible; InfoEsp.IsOpen = false;
        try
        {
            var (ok, err) = await Task.Run(() =>
            {
                var s = Sesiones.Listar().FirstOrDefault(x => x.Archivo.Equals(archivo, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException("No se encontró la sesión guardada.");
                return Sesiones.Restaurar(s);
            });
            Info(err.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, $"{ok.Count:N0} elementos restaurados",
                 (err.Count == 0 ? "" : $"{err.Count} no se pudieron restaurar: " + string.Join("; ", err.Values.Take(3)) + ". ")
                 + "Vuelve a analizar para verlos en la lista.");
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo deshacer", ex.Message); }
        finally { _ocupado = false; BarraEsp.Visibility = Visibility.Collapsed; ActualizarDisco(); ActualizarTotal(); }
    }

    // ------------------------------------------------------------ utilidades
    private void Info(InfoBarSeverity s, string t, string m, ButtonBase? accion = null)
    {
        InfoEsp.Severity = s; InfoEsp.Title = t; InfoEsp.Message = m; InfoEsp.ActionButton = accion; InfoEsp.IsOpen = true;
    }

    private static Border Insignia(string t, string fondo, string color) => new()
    {
        Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), Background = R(fondo), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = t, FontSize = 11, Foreground = R(color) }
    };

    private static Brush R(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}
