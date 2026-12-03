using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>Herramienta Salud del sistema: discos y SMART, reinicio pendiente, actualizaciones y errores graves.</summary>
public sealed partial class SaludView : UserControl, IVistaHerramienta
{
    private List<Volumen> _vol = new();
    private List<DiscoFisico> _discos = new();
    private List<EventoAgrupado> _eventos = new();
    private List<AppQueFalla> _apps = new();
    private List<ActualizacionApp>? _winget;
    private List<ActualizacionWindows>? _wu;
    private bool _buscandoAct, _cargado, _ocupado;
    private string _seccion = "discos";

    public SaludView() => InitializeComponent();

    public void Activar() { if (!_cargado) { _cargado = true; _ = Comprobar(); } }
    public void Desactivar() { }
    public void Recargar() { if (!_ocupado) _ = Comprobar(); }

    public static Resumen CalcularResumen()
    {
        var vol = SaludSistema.Volumenes();
        var discos = SaludSistema.Discos(conSmart: false);
        var reinicio = SaludSistema.ReinicioPendiente();
        var (ev, _) = SaludSistema.Eventos();
        var graves = ev.Where(e => e.Gravedad == Gravedad.Critico).Sum(e => e.Veces);
        var partes = new List<string>();
        var malos = discos.Count(d => d.Gravedad >= Gravedad.Alto);
        partes.Add(malos > 0 ? $"{malos} disco{(malos == 1 ? "" : "s")} con problemas" : $"{discos.Count} discos sanos");
        if (vol.FirstOrDefault(v => v.PorcentajeLibre < 10) is { } lleno) partes.Add($"{lleno.Letra} al {100 - lleno.PorcentajeLibre:0}%");
        if (graves > 0) partes.Add($"{graves} errores graves en 7 días");
        if (reinicio.Count > 0) partes.Add("reinicio pendiente");
        var nivel = malos > 0 || vol.Any(v => v.Gravedad == Gravedad.Critico) || graves > 0 ? NivelResumen.Critico
                  : vol.Any(v => v.Gravedad >= Gravedad.Medio) || reinicio.Count > 0 ? NivelResumen.Aviso : NivelResumen.Bien;
        return new(string.Join(" · ", partes), nivel);
    }

    private static Tono T(Gravedad g) => g switch
    {
        Gravedad.Critico => Tono.Critico, Gravedad.Alto or Gravedad.Medio => Tono.Aviso, Gravedad.Ok => Tono.Bien, _ => Tono.Neutro
    };

    // ------------------------------------------------------------ comprobación
    private void Actualizar_Click(object sender, RoutedEventArgs e) => _ = Comprobar();

    private async Task Comprobar()
    {
        if (_ocupado) return;
        _ocupado = true; BtnActualizar.IsEnabled = false; Barra.Visibility = Visibility.Visible;
        TxtProgreso.Text = "Comprobando discos y errores del sistema…";
        try
        {
            var admin = App.EsAdmin;
            var tVol = Task.Run(SaludSistema.Volumenes);
            var tDis = Task.Run(() => SaludSistema.Discos(admin));
            var tRei = Task.Run(SaludSistema.ReinicioPendiente);
            var tEv = Task.Run(() => SaludSistema.Eventos());
            await Task.WhenAll(tVol, tDis, tRei, tEv);
            _vol = tVol.Result; _discos = tDis.Result; (_eventos, _apps) = tEv.Result;
            InfoReinicio.Message = tRei.Result.Count == 0 ? "" : $"Windows necesita reiniciar para terminar: {string.Join(", ", tRei.Result)}.";
            InfoReinicio.IsOpen = tRei.Result.Count > 0;
            TxtProgreso.Text = $"Comprobado {DateTime.Now:HH:mm}.";
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error al comprobar", ex.Message); }
        finally { _ocupado = false; BtnActualizar.IsEnabled = true; Barra.Visibility = Visibility.Collapsed; Pintar(); }
        _ = BuscarActualizaciones();
    }

    /// <summary>winget y Windows Update pueden tardar minutos: se buscan aparte, sin bloquear el resto.</summary>
    private async Task BuscarActualizaciones()
    {
        if (_buscandoAct) return;
        _buscandoAct = true; _winget = null; _wu = null;
        if (_seccion == "act") Pintar();
        try
        {
            var tW = Task.Run(SaludSistema.ActualizacionesWinget);
            var tU = Task.Run(() => SaludSistema.ActualizacionesWindows());
            _winget = await tW;
            if (_seccion == "act") Pintar();
            _wu = await tU;
        }
        catch { }
        finally { _buscandoAct = false; Pintar(); }
    }

    private void Secciones_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _seccion = sender.SelectedItem?.Tag as string ?? "discos";
        Pintar();
    }

    // ------------------------------------------------------------ listas
    private void Pintar()
    {
        PanelLista.Children.Clear();
        SecDiscos.Text = _discos.Any(d => d.Gravedad >= Gravedad.Alto) || _vol.Any(v => v.Gravedad >= Gravedad.Alto) ? "Discos ⚠" : "Discos";
        SecAct.Text = _buscandoAct && _winget is null ? "Actualizaciones (buscando…)" : $"Actualizaciones ({(_winget?.Count ?? 0) + (_wu?.Count ?? 0)})";
        SecEv.Text = $"Errores del sistema ({_eventos.Count + _apps.Count})";
        switch (_seccion)
        {
            case "discos": PintarDiscos(); break;
            case "act": PintarActualizaciones(); break;
            case "ev": PintarEventos(); break;
        }
    }

    private void PintarDiscos()
    {
        PanelLista.Children.Add(Titulo("Unidades"));
        foreach (var v in _vol)
        {
            var tarjeta = Tarjeta(Icono("", T(v.Gravedad)), $"{v.Letra} {v.Etiqueta}".Trim(),
                $"{Procesos.Bytes(v.Libre)} libres de {Procesos.Bytes(v.Total)} · volumen {v.Salud.ToLowerInvariant()}",
                $"{v.PorcentajeLibre:0} % libre", T(v.Gravedad),
                v.Gravedad >= Gravedad.Medio ? new[] { Insignia(v.PorcentajeLibre < 10 ? "Casi lleno" : "Poco espacio", T(v.Gravedad)) } : null,
                new[] { BotonIcono("", "Abrir la unidad", () => Process.Start("explorer.exe", v.Letra + "\\")) });
            ((StackPanel)((Grid)tarjeta.Child).Children[1]).Children.Add(new ProgressBar
            {
                Value = 100 - v.PorcentajeLibre, Maximum = 100, Height = 4, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0)
            });
            PanelLista.Children.Add(tarjeta);
        }

        PanelLista.Children.Add(Titulo("Discos físicos"));
        if (!App.EsAdmin) PanelLista.Children.Add(Nota("El desgaste, la temperatura y los errores de lectura (SMART) solo se leen ejecutando la app como administrador."));
        foreach (var d in _discos)
        {
            var det = $"{d.Tipo} · {d.Bus} · {Procesos.Bytes(d.Tamano)} · salud: {d.Salud.ToLowerInvariant()} · estado: {d.Estado.ToLowerInvariant()}";
            if (d.Desgaste is { } w) det += $"\nDesgaste {w} %";
            if (d.Temperatura is { } t) det += $" · {t} °C";
            if (d.ErroresLectura is { } er) det += $" · {er} errores de lectura sin corregir";
            if (d.Horas is { } h) det += $" · {h:N0} h encendido";
            PanelLista.Children.Add(Tarjeta(Icono(d.Tipo == "HDD" ? "" : "", T(d.Gravedad)), d.Nombre, det,
                d.Gravedad == Gravedad.Ok ? "Sano" : d.Gravedad == Gravedad.Critico ? "Revisar YA" : "Atención", T(d.Gravedad)));
        }

        PanelLista.Children.Add(Titulo("Integridad de Windows"));
        var reparar = Fa.Boton(Fa.Reparar, "Reparar archivos de Windows (DISM + SFC)", App.EsAdmin ? null : "Requiere ejecutar la app como administrador");
        reparar.IsEnabled = App.EsAdmin; reparar.HorizontalAlignment = HorizontalAlignment.Left;
        reparar.Click += async (_, _) =>
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "¿Reparar los archivos de Windows?",
                Content = "Se abrirá una ventana que ejecuta «DISM /Online /Cleanup-Image /RestoreHealth» y después «sfc /scannow». Tarda entre 10 y 30 minutos; no la cierres hasta que termine. DISM descarga de Windows Update los archivos dañados.",
                PrimaryButtonText = "Reparar", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
            };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary)
                Process.Start(new ProcessStartInfo("cmd.exe", "/k \"DISM /Online /Cleanup-Image /RestoreHealth && sfc /scannow\"") { UseShellExecute = true });
        };
        PanelLista.Children.Add(reparar);
        PanelLista.Children.Add(Nota(App.EsAdmin ? "Útil si hay pantallazos azules, errores raros de Windows o «Sistema de archivos dañado» en los errores del sistema."
                                                 : "Requiere ejecutar la app como administrador."));
    }

    private void PintarActualizaciones()
    {
        PanelLista.Children.Add(Titulo("Programas (winget)"));
        if (_winget is null)
        {
            PanelLista.Children.Add(_buscandoAct ? Nota("Buscando con winget… (puede tardar hasta un minuto)")
                : Nota(SaludSistema.HayWinget() ? "winget no respondió a tiempo." : "winget no está instalado (se instala con «Instalador de aplicación» desde la Microsoft Store)."));
        }
        else if (_winget.Count == 0) PanelLista.Children.Add(Vacio("Todos tus programas están al día"));
        else
        {
            var todo = Fa.Boton(Fa.Descargar, $"Actualizar los {_winget.Count} programas", "winget upgrade --all", acento: true);
            todo.HorizontalAlignment = HorizontalAlignment.Left;
            todo.Click += async (_, _) => await Winget("upgrade --all", $"los {_winget.Count} programas");
            PanelLista.Children.Add(todo);
            foreach (var u in _winget)
            {
                var b = new Button { Content = "Actualizar", VerticalAlignment = VerticalAlignment.Center };
                b.Click += async (_, _) => await Winget($"upgrade --id \"{u.Id}\" --exact", u.Nombre);
                PanelLista.Children.Add(Tarjeta(Icono(""), u.Nombre, u.Id, $"{(u.Actual == "Unknown" ? "?" : u.Actual)} → {u.Disponible}", botones: new UIElement[] { b }));
            }
        }

        PanelLista.Children.Add(Titulo("Windows Update"));
        var abrir = Fa.Boton(Fa.Windows, "Abrir Windows Update", marca: true);
        abrir.HorizontalAlignment = HorizontalAlignment.Left;
        abrir.Click += (_, _) => Process.Start(new ProcessStartInfo("ms-settings:windowsupdate") { UseShellExecute = true });
        if (_wu is null) PanelLista.Children.Add(Nota(_buscandoAct ? "Buscando en Windows Update… (puede tardar unos minutos)" : "Windows Update no respondió a tiempo."));
        else if (_wu.Count == 0) PanelLista.Children.Add(Vacio("Windows está al día"));
        else
            foreach (var u in _wu)
                PanelLista.Children.Add(Tarjeta(Icono("", T(u.Gravedad)), u.Titulo, "",
                    insignias: new[] { Insignia(u.Gravedad switch { Gravedad.Alto => "Seguridad", Gravedad.Bajo => "Firmas de Defender (se instalan solas)", _ => "Opcional / controlador" }, T(u.Gravedad)) }));
        PanelLista.Children.Add(abrir);
    }

    private async Task Winget(string args, string que)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"¿Actualizar {que}?",
            Content = "Se abrirá una ventana con winget que descarga e instala las nuevas versiones desde sus fuentes oficiales. Algunos instaladores pueden pedir permiso de administrador o cerrar el programa si está abierto.",
            PrimaryButtonText = "Actualizar", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        Process.Start(new ProcessStartInfo("cmd.exe", $"/k winget {args} --accept-source-agreements --accept-package-agreements") { UseShellExecute = true });
        Info(InfoBarSeverity.Informational, "Actualización en marcha", "Cuando termine la ventana de winget, pulsa «Volver a comprobar».");
    }

    private void PintarEventos()
    {
        var visor = Fa.Boton(Fa.Lista, "Abrir el Visor de eventos");
        visor.HorizontalAlignment = HorizontalAlignment.Left;
        visor.Click += (_, _) => Process.Start(new ProcessStartInfo("eventvwr.msc") { UseShellExecute = true });
        PanelLista.Children.Add(Nota("Errores graves del registro del sistema en los últimos 7 días, agrupados. Los más importantes: apagados inesperados, pantallazos azules, sectores defectuosos y errores de hardware."));
        PanelLista.Children.Add(Titulo("Sistema"));
        if (_eventos.Count == 0) PanelLista.Children.Add(Vacio("Sin errores del sistema en 7 días"));
        foreach (var e in _eventos)
            PanelLista.Children.Add(Tarjeta(Icono(e.Gravedad == Gravedad.Critico ? "" : "", T(e.Gravedad)), e.Titulo,
                $"{e.Veces} {(e.Veces == 1 ? "vez" : "veces")} · última {e.Ultimo:dd/MM HH:mm}" + (e.Mensaje.Length > 0 ? "\n" + e.Mensaje : ""),
                insignias: new[] { Insignia(e.Gravedad switch { Gravedad.Critico => "Grave", Gravedad.Alto => "Importante", Gravedad.Medio => "Medio", _ => "Menor" }, T(e.Gravedad)) }));
        PanelLista.Children.Add(Titulo("Aplicaciones que se cierran solas"));
        if (_apps.Count == 0) PanelLista.Children.Add(Vacio("Ninguna aplicación se ha cerrado inesperadamente"));
        foreach (var a in _apps)
            PanelLista.Children.Add(Tarjeta(Icono("", a.Veces >= 5 ? Tono.Aviso : Tono.Neutro), a.Nombre, $"Último cierre {a.Ultimo:dd/MM HH:mm}",
                $"{a.Veces} {(a.Veces == 1 ? "vez" : "veces")}", a.Veces >= 5 ? Tono.Aviso : Tono.Neutro));
        PanelLista.Children.Add(visor);
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoSalud.Severity = s; InfoSalud.Title = t; InfoSalud.Message = m; InfoSalud.IsOpen = true;
    }
}
