using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

public sealed class PersItem : INotifyPropertyChanged
{
    public PersItem(EntradaPersistencia e) { E = e; }
    public EntradaPersistencia E { get; }
    public string TipoTexto => E.Tipo;
    public string NombreTexto => E.Nombre;
    public string ComandoTexto => E.Comando;
    public string MarcasTexto => string.Join(" · ", E.Marcas);
    public Visibility MarcasVis => E.Marcas.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Glifo => E.Tipo switch
    {
        "Servicio" => "", "Tarea" => "", "Carpeta Inicio" => "", "WMI" => "",
        "Extensión" => "", "COM de usuario" => "", "LSA" => "", _ when E.Tipo.StartsWith("Run") => "", _ => ""
    };
    public Brush ColorNivel => Recurso(E.Nivel switch { NivelHallazgo.Critico => "SystemFillColorCriticalBrush", NivelHallazgo.Aviso => "SystemFillColorCautionBrush", _ => "ControlStrongStrokeColorDefaultBrush" });
    public Brush FondoNivel => Recurso(E.Nivel switch { NivelHallazgo.Critico => "SystemFillColorCriticalBackgroundBrush", NivelHallazgo.Aviso => "SystemFillColorCautionBackgroundBrush", _ => "ControlFillColorDefaultBrush" });

    private string _estado = "";
    public string EstadoTexto { get => _estado; set { _estado = value; PropertyChanged?.Invoke(this, new(nameof(EstadoTexto))); } }
    public bool Deshabilitado { get; set; }

    private static Brush Recurso(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Herramienta Persistencia: todo lo que arranca solo, con marcas de riesgo y opción de deshabilitar con respaldo.</summary>
public sealed partial class PersistenciaView : UserControl, IVistaHerramienta
{
    public ObservableCollection<PersItem> Filas { get; } = new();
    private List<PersItem> _todos = new();
    private bool _analizado, _ocupado;

    public PersistenciaView()
    {
        InitializeComponent();
        InfoPersAdmin.IsOpen = !App.EsAdmin;
        CmbTipoPers.Items.Add("Todos los tipos");
        CmbTipoPers.SelectedIndex = 0;
    }

    public void Activar() { if (!_analizado) { _analizado = true; _ = Analizar(); } }
    public void Desactivar() { }

    public static Resumen CalcularResumen()
    {
        var r = Persistencia.LeerResumen();
        if (r is null) return new("Sin analizar todavía", NivelResumen.Neutro);
        return new($"{r.Total} elementos · {r.Criticos} críticos · {r.Avisos} avisos · {r.SinFirma} sin firma ({r.Fecha:dd/MM HH:mm})",
                   r.Criticos > 0 ? NivelResumen.Critico : r.Avisos > 0 ? NivelResumen.Aviso : NivelResumen.Bien);
    }

    public static Resumen AnalizarDesdeInicio()
    {
        var l = Persistencia.Analizar();
        Persistencia.GuardarResumen(Persistencia.Resumir(l));
        return CalcularResumen();
    }

    // ------------------------------------------------------------ análisis
    private async Task Analizar()
    {
        if (_ocupado) return;
        _ocupado = true; BtnAnalizarPers.IsEnabled = false; BarraPers.Visibility = Visibility.Visible;
        try
        {
            var prog = new Progress<string>(s => TxtSubPers.Text = s);
            var (lista, estados) = await Task.Run(() =>
            {
                var l = Persistencia.Analizar(prog);
                var m = new Motor();
                m.PrepararInstantanea();
                var est = l.Select(e => e.Accion is null ? (string?)null : m.Evaluar(e.Accion).Estado == Estado.OK ? "Deshabilitado" : "Activo").ToList();
                return (l, est);
            });
            Persistencia.GuardarResumen(Persistencia.Resumir(lista));
            _todos = lista.Select((e, i) => new PersItem(e) { EstadoTexto = estados[i] ?? "Revisar a mano", Deshabilitado = estados[i] == "Deshabilitado" }).ToList();

            var tipos = _todos.Select(t => t.E.Tipo).Distinct().OrderBy(x => x).ToList();
            var sel = CmbTipoPers.SelectedItem as string;
            CmbTipoPers.Items.Clear(); CmbTipoPers.Items.Add("Todos los tipos");
            foreach (var t in tipos) CmbTipoPers.Items.Add(t);
            CmbTipoPers.SelectedItem = sel is not null && tipos.Contains(sel) ? sel : "Todos los tipos";

            var r = Persistencia.Resumir(lista);
            NumTotalPers.Text = r.Total.ToString();
            NumCritPers.Text = r.Criticos.ToString();
            NumAvisoPers.Text = r.Avisos.ToString();
            NumSinFirmaPers.Text = r.SinFirma.ToString();
            Filtrar();
            if (r.Criticos > 0)
                Info(InfoBarSeverity.Error, $"{r.Criticos} elementos críticos",
                     "Hay entradas en lugares que el software legítimo casi nunca usa (Winlogon, IFEO, LSA, WMI, AppInit). Revísalas una por una antes de tocar nada; si no reconoces alguna, analiza el equipo con Microsoft Defender Offline.");
            else
                Info(InfoBarSeverity.Success, "Sin elementos críticos",
                     "No hay entradas en las ubicaciones típicas de malware. Revisa los avisos (sin firma, desde carpetas de usuario) y quita del inicio lo que no necesites.");
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "Error en el análisis", ex.Message); }
        finally { _ocupado = false; BtnAnalizarPers.IsEnabled = true; BarraPers.Visibility = Visibility.Collapsed; }
    }

    private void Filtrar()
    {
        var q = BuscarPers.Text?.Trim() ?? "";
        var tipo = CmbTipoPers.SelectedIndex > 0 ? CmbTipoPers.SelectedItem as string : null;
        var nivel = CmbNivelPers.SelectedIndex;
        var f = _todos.Where(i =>
                (tipo is null || i.E.Tipo == tipo)
                && (nivel switch { 1 => i.E.Nivel == NivelHallazgo.Critico, 2 => i.E.Nivel >= NivelHallazgo.Aviso, _ => true })
                && (q.Length == 0 || i.E.Nombre.Contains(q, StringComparison.OrdinalIgnoreCase) || i.E.Comando.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (i.E.Empresa?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)))
            .ToList();
        Filas.Clear();
        foreach (var i in f) Filas.Add(i);
        TxtSubPers.Text = $"{f.Count} de {_todos.Count} elementos";
    }

    private void BuscarPers_TextChanged(AutoSuggestBox s, AutoSuggestBoxTextChangedEventArgs a) => Filtrar();
    private void FiltroPers_SelectionChanged(object s, SelectionChangedEventArgs e) { if (ListaPers is not null && _todos.Count > 0) Filtrar(); }
    private async void AnalizarPers_Click(object sender, RoutedEventArgs e) => await Analizar();

    // ------------------------------------------------------------ detalle y acciones
    private PersItem? Sel => ListaPers.SelectedItem as PersItem;

    private void ListaPers_SelectionChanged(object sender, SelectionChangedEventArgs e) => MostrarDetalle();

    private void MostrarDetalle()
    {
        if (Sel is not { } i) { DetPanelPers.Visibility = Visibility.Collapsed; DetVacioPers.Visibility = Visibility.Visible; return; }
        DetPanelPers.Visibility = Visibility.Visible; DetVacioPers.Visibility = Visibility.Collapsed;
        var e = i.E;
        DetNombrePers.Text = e.Nombre;
        DetMetaPers.Text = $"{e.Tipo}  ·  {i.EstadoTexto}{(e.Marcas.Count > 0 ? "  ·  " + string.Join(", ", e.Marcas) : "")}";
        DetExplPers.Message = e.Explicacion;
        DetExplPers.Title = e.Nivel switch { NivelHallazgo.Critico => "Crítico", NivelHallazgo.Aviso => "Revisar", _ => "Normal" };
        DetExplPers.Severity = e.Nivel switch { NivelHallazgo.Critico => InfoBarSeverity.Error, NivelHallazgo.Aviso => InfoBarSeverity.Warning, _ => InfoBarSeverity.Informational };
        DetComandoPers.Text = e.Comando;
        DetUbicPers.Text = e.Ubicacion;
        DetArchivoPers.Text = e.Ruta is null ? "(sin ejecutable asociado)" : $"{Escaner.Compactar(e.Ruta)}\n{e.Empresa ?? "Empresa desconocida"}\n{e.Firma}";

        if (e.Accion is null)
        {
            BtnAccionPers.Visibility = Visibility.Collapsed;
            DetMotivoPers.Text = e.Tipo == "Extensión"
                ? "Para quitarla, abre la página de extensiones del navegador (chrome://extensions, edge://extensions, brave://extensions)."
                : "Este tipo de entrada se corrige a mano (por ejemplo con el Editor del Registro) solo si estás seguro de que no la necesitas. La app no la modifica para no romper el sistema.";
            return;
        }
        BtnAccionPers.Visibility = Visibility.Visible;
        BtnAccionPers.Content = i.Deshabilitado ? "Restaurar" : e.Tipo is "Run" or "Carpeta Inicio" ? "Quitar del inicio" : "Deshabilitar";
        var admin = e.Accion.RequiereAdmin && !App.EsAdmin;
        var sinRespaldo = i.Deshabilitado && !Contexto.Respaldos.Tiene(e.Accion.Id);
        BtnAccionPers.IsEnabled = !admin && !sinRespaldo;
        DetMotivoPers.Text = admin ? "Requiere ejecutar la app como administrador."
            : sinRespaldo ? "Ya estaba deshabilitado antes de usar esta app: no hay respaldo para restaurarlo desde aquí."
            : i.Deshabilitado ? "Restaura el estado original guardado en el respaldo."
            : "Se guarda un respaldo para poder restaurarlo desde aquí o con Revertir.ps1. No se borra ningún archivo.";
    }

    private async void AccionPers_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is not { E.Accion: { } accion } i) return;
        var restaurar = i.Deshabilitado;
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = restaurar ? $"¿Restaurar «{i.E.Nombre}»?" : $"¿Deshabilitar «{i.E.Nombre}»?",
            Content = restaurar ? "Volverá a ejecutarse automáticamente como antes."
                : $"{i.E.Comando}\n\nDejará de ejecutarse automáticamente. Si es un controlador o una app que necesitas en segundo plano (audio, ventiladores, antivirus), no lo hagas.",
            PrimaryButtonText = restaurar ? "Restaurar" : "Deshabilitar", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await Task.Run(() =>
            {
                var m = new Motor();
                if (restaurar) m.Revertir(Contexto.Respaldos.Original(accion.Id) ?? throw new InvalidOperationException("No hay respaldo."));
                else Contexto.Respaldos.Guardar(new[] { m.Aplicar(accion) });
            });
            var est = await Task.Run(() => { var m = new Motor(); m.PrepararInstantanea(); return m.Evaluar(accion).Estado; });
            i.Deshabilitado = est == Estado.OK;
            i.EstadoTexto = i.Deshabilitado ? "Deshabilitado" : "Activo";
            MostrarDetalle();
            Info(InfoBarSeverity.Success, restaurar ? "Restaurado" : "Deshabilitado", $"{i.E.Nombre}: {i.EstadoTexto}. Los cambios de inicio se notan en el próximo inicio de sesión.");
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, "No se pudo completar", ex.Message); }
    }

    private void AbrirUbicPers_Click(object sender, RoutedEventArgs e)
    {
        if (Sel?.E.Ruta is { } r && File.Exists(r)) Process.Start("explorer.exe", $"/select,\"{r}\"");
    }

    private void CopiarPers_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is not { } i) return;
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(i.E.Comando);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoPers.Severity = s; InfoPers.Title = t; InfoPers.Message = m; InfoPers.IsOpen = true;
    }
}
