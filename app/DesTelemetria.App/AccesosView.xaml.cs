using System.Diagnostics;
using System.Text.Json.Nodes;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>Herramienta Accesos y rutas: accesos directos y enlaces rotos, PATH y desinstaladores huérfanos.</summary>
public sealed partial class AccesosView : UserControl, IVistaHerramienta
{
    private sealed record Datos(List<AccesoRoto> Accesos, int LnkRevisados, List<EnlaceRoto> Enlaces, int EnlRevisados,
                                List<EntradaPath> Path, Dictionary<string, int> PathTotales, List<Huerfano> Huerfanos, int Programas, List<string> Raices);

    private Datos? _d;
    private readonly HashSet<string> _marcados = new(StringComparer.OrdinalIgnoreCase);
    private bool _analizado, _ocupado;
    private string _seccion = "lnk";

    public AccesosView() => InitializeComponent();

    public void Activar() { if (!_analizado) { _analizado = true; _ = Analizar(); } }
    public void Desactivar() { }
    public void Recargar() { if (!_ocupado) _ = Analizar(); }

    // ------------------------------------------------------------ inicio (rápido: sin recorrer el disco)
    public static Resumen CalcularResumen()
    {
        var (lnk, _) = AccesosRutas.AccesosRotos();
        var (path, _) = AccesosRutas.ProblemasPath();
        var (hue, _) = AccesosRutas.Huerfanos();
        var utiles = lnk.Count(a => !a.Reciente);
        var total = utiles + path.Count + hue.Count;
        if (total == 0) return new("Sin accesos rotos ni entradas inútiles en el PATH", NivelResumen.Bien);
        var partes = new List<string>();
        if (utiles > 0) partes.Add($"{utiles} accesos rotos");
        if (path.Count > 0) partes.Add($"{path.Count} entradas inútiles en el PATH");
        if (hue.Count > 0) partes.Add($"{hue.Count} desinstaladores huérfanos");
        return new(string.Join(" · ", partes), utiles + path.Count > 0 ? NivelResumen.Aviso : NivelResumen.Neutro);
    }

    // ------------------------------------------------------------ análisis
    private static string Clave(AccesoRoto a) => "lnk|" + a.Ruta;
    private static string Clave(EnlaceRoto e) => "enl|" + e.Ruta;
    private static string Clave(EntradaPath p) => $"path|{p.Ambito}|{p.Indice}";
    private static bool PuedePath(EntradaPath p) => p.Ambito == "User" || App.EsAdmin;

    private void Analizar_Click(object sender, RoutedEventArgs e) => _ = Analizar();

    private async Task Analizar()
    {
        if (_ocupado) return;
        Ocupado(true, "Analizando accesos directos, PATH y programas instalados…");
        try
        {
            var raices = EspacioDisco.Cargar()?.Raices is { Count: > 0 } r ? r : EspacioDisco.RaicesPorDefecto();
            var prog = new Progress<string>(s => TxtProgreso.Text = s);
            var tLnk = Task.Run(AccesosRutas.AccesosRotos);
            var tPath = Task.Run(AccesosRutas.ProblemasPath);
            var tHue = Task.Run(AccesosRutas.Huerfanos);
            var tEnl = Task.Run(() => AccesosRutas.EnlacesRotos(raices, prog));
            await Task.WhenAll(tLnk, tPath, tHue, tEnl);
            _d = new(tLnk.Result.Rotos, tLnk.Result.Revisados, tEnl.Result.Rotos, tEnl.Result.Revisados,
                     tPath.Result.Problemas, tPath.Result.Entradas, tHue.Result.Huerfanos, tHue.Result.Programas, raices);
            _marcados.Clear();
            foreach (var a in _d.Accesos.Where(a => !a.Reciente)) _marcados.Add(Clave(a));
            foreach (var en in _d.Enlaces) _marcados.Add(Clave(en));
            foreach (var p in _d.Path.Where(PuedePath)) _marcados.Add(Clave(p));
            TxtProgreso.Text = $"{_d.LnkRevisados:N0} accesos directos, {_d.EnlRevisados:N0} enlaces, {_d.PathTotales.Values.Sum()} entradas de PATH y {_d.Programas:N0} programas revisados.";
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al analizar", ex.Message); }
        finally { Ocupado(false); Pintar(); }
    }

    private void Ocupado(bool si, string? texto = null)
    {
        _ocupado = si;
        Barra.Visibility = si ? Visibility.Visible : Visibility.Collapsed;
        BtnAnalizarAcc.IsEnabled = !si;
        if (texto is not null) TxtProgreso.Text = texto;
        ActualizarTotal();
    }

    private void Secciones_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _seccion = sender.SelectedItem?.Tag as string ?? "lnk";
        Pintar();
    }

    private void ActualizarTotal()
    {
        TxtTotal.Text = _d is null ? "Analizando…" : $"Marcados: {_marcados.Count}";
        TxtBtnCorregir.Text = _marcados.Count > 0 ? $"Corregir {_marcados.Count} marcado{(_marcados.Count == 1 ? "" : "s")}" : "Corregir marcados";
        BtnCorregir.IsEnabled = !_ocupado && _marcados.Count > 0;
    }

    private CheckBox Casilla(string clave, bool habilitada = true)
    {
        var c = new CheckBox { IsChecked = _marcados.Contains(clave), MinWidth = 0, IsEnabled = habilitada && !_ocupado };
        c.Checked += (_, _) => { _marcados.Add(clave); ActualizarTotal(); };
        c.Unchecked += (_, _) => { _marcados.Remove(clave); ActualizarTotal(); };
        return c;
    }

    private static void Mostrar(string ruta)
    {
        if (File.Exists(ruta) || Directory.Exists(ruta)) Process.Start("explorer.exe", $"/select,\"{ruta}\"");
    }

    // ------------------------------------------------------------ listas
    private void Pintar()
    {
        PanelLista.Children.Clear();
        var d = _d;
        SecLnk.Text = d is null ? "Accesos directos rotos" : $"Accesos directos rotos ({d.Accesos.Count})";
        SecEnl.Text = d is null ? "Enlaces rotos" : $"Enlaces rotos ({d.Enlaces.Count})";
        SecPath.Text = d is null ? "PATH" : $"PATH ({d.Path.Count})";
        SecHue.Text = d is null ? "Desinstaladores huérfanos" : $"Desinstaladores huérfanos ({d.Huerfanos.Count})";
        ActualizarTotal();
        if (d is null) return;

        switch (_seccion)
        {
            case "lnk":
                PanelLista.Children.Add(Nota("Accesos (.lnk) del escritorio, menú Inicio, barra de tareas, inicio automático y Recientes cuyo destino ya no existe. "
                    + "No se juzgan los que apuntan a la red, a unidades no conectadas o a apps de la Tienda. Van a la papelera."));
                if (d.Accesos.Count == 0) { PanelLista.Children.Add(Vacio("Sin accesos directos rotos", $"{d.LnkRevisados:N0} revisados.")); break; }
                foreach (var grupo in d.Accesos.GroupBy(a => a.Ubicacion))
                {
                    PanelLista.Children.Add(Titulo($"{grupo.Key} ({grupo.Count()})" + (grupo.First().Reciente ? " · historial de archivos abiertos, sin marcar por defecto" : "")));
                    foreach (var a in grupo)
                        PanelLista.Children.Add(Tarjeta(Casilla(Clave(a)), Path.GetFileNameWithoutExtension(a.Ruta), $"Apunta a: {a.Destino}\n{a.Ruta}",
                            botones: new[] { BotonIcono("", "Mostrar en el Explorador", () => Mostrar(a.Ruta)) }));
                }
                break;

            case "enl":
                PanelLista.Children.Add(Nota($"Enlaces simbólicos y junctions cuyo destino ya no existe, en: {string.Join(", ", d.Raices)}. "
                    + "Se elimina SOLO el enlace (nunca un destino) y se puede recrear desde «Sesiones guardadas»."));
                if (d.Enlaces.Count == 0) { PanelLista.Children.Add(Vacio("Sin enlaces rotos", $"{d.EnlRevisados:N0} enlaces revisados.")); break; }
                foreach (var e in d.Enlaces)
                    PanelLista.Children.Add(Tarjeta(Casilla(Clave(e)), Path.GetFileName(e.Ruta), $"Apunta a: {e.Destino}\n{e.Ruta}",
                        insignias: new[] { Insignia(e.EsDirectorio ? "Carpeta" : "Archivo") },
                        botones: new[] { BotonIcono("", "Mostrar en el Explorador", () => Mostrar(e.Ruta)) }));
                break;

            case "path":
                PanelLista.Children.Add(Nota($"Carpetas del PATH que no existen o están repetidas: Windows las recorre cada vez que se busca un programa. "
                    + $"El PATH del sistema tiene {d.PathTotales.GetValueOrDefault("Machine")} entradas y el de usuario {d.PathTotales.GetValueOrDefault("User")}. "
                    + "Se guarda el valor completo anterior para restaurarlo; las %VARIABLES% se conservan."));
                if (!App.EsAdmin && d.Path.Any(p => p.Ambito == "Machine"))
                    PanelLista.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational, Title = "PATH del sistema", Message = "Corregir el PATH del sistema requiere ejecutar la app como administrador." });
                if (d.Path.Count == 0) { PanelLista.Children.Add(Vacio("El PATH está limpio")); break; }
                foreach (var p in d.Path)
                    PanelLista.Children.Add(Tarjeta(Casilla(Clave(p), PuedePath(p)), p.Entrada.Trim().Length == 0 ? "(vacía)" : p.Entrada.Trim(), p.Problema,
                        insignias: new[] { Insignia(p.Ambito == "User" ? "Usuario" : "Sistema", p.Ambito == "User" ? Tono.Neutro : Tono.Aviso) }));
                break;

            case "hue":
                PanelLista.Children.Add(Nota("Programas que siguen en «Aplicaciones instaladas» aunque su carpeta o su desinstalador ya no existen. Solo informativo: "
                    + "prueba primero a desinstalarlo desde Configuración o con «winget uninstall»; si falla, la clave del registro se puede borrar a mano tras revisarla."));
                if (d.Huerfanos.Count == 0) { PanelLista.Children.Add(Vacio("Sin desinstaladores huérfanos", $"{d.Programas:N0} programas registrados.")); break; }
                foreach (var h in d.Huerfanos)
                    PanelLista.Children.Add(Tarjeta(Icono("", Tono.Aviso), h.Nombre, string.Join("\n", h.Motivos) + "\nClave: " + h.Clave,
                        insignias: h.Editor.Length > 0 ? new[] { Insignia(h.Editor) } : null,
                        botones: new[] { BotonIcono("", "Copiar la clave del registro", () =>
                        {
                            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                            dp.SetText(h.Clave);
                            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                        }) }));
                break;
        }
    }

    // ------------------------------------------------------------ corregir
    private async void Corregir_Click(object sender, RoutedEventArgs e)
    {
        if (_d is null || _marcados.Count == 0) return;
        var lnk = _d.Accesos.Where(a => _marcados.Contains(Clave(a))).ToList();
        var enl = _d.Enlaces.Where(x => _marcados.Contains(Clave(x))).ToList();
        var path = _d.Path.Where(p => _marcados.Contains(Clave(p)) && PuedePath(p)).ToList();

        var cuerpo = new StackPanel { Spacing = 6 };
        if (lnk.Count > 0) cuerpo.Children.Add(new TextBlock { Text = $"• {lnk.Count} accesos directos rotos → a la papelera" });
        if (enl.Count > 0) cuerpo.Children.Add(new TextBlock { Text = $"• {enl.Count} enlaces rotos → se elimina solo el enlace" });
        if (path.Count > 0) cuerpo.Children.Add(new TextBlock { Text = $"• {path.Count} entradas del PATH → se quitan (las apps abiertas siguen con el PATH anterior hasta reiniciarlas)" });
        cuerpo.Children.Add(Nota("Todo queda registrado en «Sesiones guardadas» y se puede deshacer desde allí o con el botón «Deshacer»."));
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "¿Corregir lo marcado?", Content = cuerpo,
            PrimaryButtonText = "Corregir", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        Ocupado(true, "Corrigiendo…");
        var registros = new List<JsonObject>();
        var errores = new List<string>();
        try
        {
            var sesion = await Task.Run(() =>
            {
                foreach (var a in lnk)
                    try { registros.Add(ArchivosSeguro.EnviarAPapelera(a.Ruta, AccesosRutas.Herramienta, $"acceso directo roto (apuntaba a {a.Destino})", accesoDirecto: true)); }
                    catch (Exception ex) { errores.Add($"{Path.GetFileName(a.Ruta)}: {ex.Message}"); }
                foreach (var x in enl)
                    try { registros.Add(ArchivosSeguro.EliminarEnlace(x.Ruta, x.Destino, AccesosRutas.Herramienta)); }
                    catch (Exception ex) { errores.Add($"{Path.GetFileName(x.Ruta)}: {ex.Message}"); }
                foreach (var g in path.GroupBy(p => p.Ambito))
                    try { registros.Add(AccesosRutas.QuitarDelPath(g.Key, g.ToList())); }
                    catch (Exception ex) { errores.Add($"PATH de {AccesosRutas.Nombre(g.Key)}: {ex.Message}"); }
                return registros.Count > 0 ? Contexto.Respaldos.Guardar(registros) : null;
            });
            Button? deshacer = null;
            if (sesion is not null)
            {
                deshacer = new Button { Content = "Deshacer" };
                deshacer.Click += async (_, _) => await Deshacer(sesion);
            }
            Info(errores.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, $"{registros.Count} correcciones aplicadas",
                 errores.Count == 0 ? "Puedes deshacerlas aquí o desde «Sesiones guardadas»." : $"{errores.Count} fallaron: " + string.Join("; ", errores.Take(4)), deshacer);
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al corregir", ex.Message); }
        finally { Ocupado(false); }
        await Analizar();
    }

    private async Task Deshacer(string archivo)
    {
        InfoAcc.IsOpen = false;
        Ocupado(true, "Deshaciendo…");
        try
        {
            var (ok, err) = await Task.Run(() => Sesiones.Restaurar(
                Sesiones.Listar().FirstOrDefault(x => x.Archivo.Equals(archivo, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("No se encontró la sesión guardada.")));
            Info(err.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, $"{ok.Count} cambios deshechos",
                 err.Count == 0 ? "" : string.Join("; ", err.Values.Take(3)));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo deshacer", ex.Message); }
        finally { Ocupado(false); }
        await Analizar();
    }

    private void Info(InfoBarSeverity s, string t, string m, ButtonBase? accion = null)
    {
        InfoAcc.Severity = s; InfoAcc.Title = t; InfoAcc.Message = m; InfoAcc.ActionButton = accion; InfoAcc.IsOpen = true;
    }
}
