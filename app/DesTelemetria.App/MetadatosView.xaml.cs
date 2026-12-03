using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace DesTelemetria;

public sealed class MetaItem : INotifyPropertyChanged
{
    public MetaItem(MetadatosArchivo m) { M = m; }
    public MetadatosArchivo M { get; }
    public string NombreMeta => Path.GetFileName(M.Ruta);
    public string GlifoMeta => M.Tipo switch { "Foto" => "", "Office" => "", "PDF" => "", _ => "" };
    public Visibility GpsVis => M.TieneGps ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PersonalVis => M.TienePersonales ? Visibility.Visible : Visibility.Collapsed;
    public string ResumenMeta => M.Error is not null ? "Error: " + M.Error
        : !M.TieneAlgo ? "Sin metadatos relevantes"
        : string.Join(" · ", M.Datos.Take(4).Select(d => $"{d.Campo}: {d.Valor}"));
    private string _estado = "";
    public string EstadoMeta { get => _estado; set { _estado = value; PropertyChanged?.Invoke(this, new(nameof(EstadoMeta))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Herramienta Limpiador de metadatos.</summary>
public sealed partial class MetadatosView : UserControl, IVistaHerramienta
{
    public ObservableCollection<MetaItem> Elementos { get; } = new();

    public MetadatosView() { InitializeComponent(); }

    public void Activar() { }
    public void Desactivar() { }

    public static Resumen CalcularResumen()
    {
        var fotos = Metadatos.FotosRecientes(150).ToList();
        if (fotos.Count == 0) return new("Arrastra fotos o documentos para revisarlos", NivelResumen.Neutro);
        // Optimizado: caché persistente por foto (fecha + tamaño) y lectura en paralelo de las que faltan.
        // Antes: 150 lecturas WinRT en serie en cada arranque (~3 s).
        var cache = CacheArchivos<bool>.Cargar("cache-gps.json");
        var faltan = fotos.Where(f => !cache.TryObtener(f, out _)).ToList();
        Parallel.ForEach(faltan, new ParallelOptions { MaxDegreeOfParallelism = 8 }, f =>
        {
            try { cache.Poner(f, Metadatos.Leer(f).GetAwaiter().GetResult().TieneGps); } catch { }
        });
        cache.Guardar(fotos);
        var gps = fotos.Count(f => cache.TryObtener(f, out var tiene) && tiene);
        return new($"{gps} de tus {fotos.Count} fotos recientes revelan su ubicación GPS", gps > 0 ? NivelResumen.Aviso : NivelResumen.Bien);
    }

    // ------------------------------------------------------------ entrada de archivos
    private async Task Agregar(IEnumerable<string> rutas)
    {
        var lista = rutas.Where(r => Metadatos.Extensiones.Contains(Path.GetExtension(r), StringComparer.OrdinalIgnoreCase))
                         .Where(r => !Elementos.Any(e => e.M.Ruta.Equals(r, StringComparison.OrdinalIgnoreCase))).ToList();
        if (lista.Count == 0) { Info(InfoBarSeverity.Informational, "Nada que añadir", "Tipos admitidos: JPG, PNG, HEIC, TIFF, DOCX, XLSX, PPTX y PDF."); return; }
        BarraMeta.Visibility = Visibility.Visible;
        try
        {
            foreach (var r in lista)
            {
                var m = await Task.Run(() => Metadatos.Leer(r));
                Elementos.Add(new MetaItem(m));
            }
            Ordenar();
            var gps = Elementos.Count(e => e.M.TieneGps);
            TxtSubMeta.Text = $"{Elementos.Count} archivos · {gps} con ubicación GPS · {Elementos.Count(e => e.M.TienePersonales)} con datos personales";
            ActualizarBotones();
        }
        finally { BarraMeta.Visibility = Visibility.Collapsed; }
    }

    private void Ordenar()
    {
        var orden = Elementos.OrderByDescending(e => e.M.TieneGps).ThenByDescending(e => e.M.TienePersonales).ThenByDescending(e => e.M.TieneAlgo).ToList();
        Elementos.Clear();
        foreach (var e in orden) Elementos.Add(e);
    }

    private void ActualizarBotones()
    {
        var n = Elementos.Count(e => e.M.Limpiable && e.M.TieneAlgo && e.EstadoMeta.Length == 0);
        BtnLimpiarTodos.IsEnabled = n > 0;
        TxtLimpiarTodos.Text = n > 0 ? $"Limpiar {n}" : "Limpiar todos";
    }

    private void Zona_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Revisar metadatos";
    }

    private async void Zona_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var rutas = new List<string>();
        foreach (var i in items)
        {
            if (i is StorageFile f) rutas.Add(f.Path);
            else if (i is StorageFolder d)
                try { rutas.AddRange(Directory.EnumerateFiles(d.Path, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true }).Take(500)); } catch { }
        }
        await Agregar(rutas);
    }

    private async void ElegirArchivos_Click(object sender, RoutedEventArgs e)
    {
        var p = new Windows.Storage.Pickers.FileOpenPicker();
        foreach (var x in Metadatos.Extensiones) p.FileTypeFilter.Add(x);
        WinRT.Interop.InitializeWithWindow.Initialize(p, WinRT.Interop.WindowNative.GetWindowHandle(App.Shell));
        var fs = await p.PickMultipleFilesAsync();
        if (fs is { Count: > 0 }) await Agregar(fs.Select(f => f.Path));
    }

    private async void FotosRecientes_Click(object sender, RoutedEventArgs e)
    {
        BarraMeta.Visibility = Visibility.Visible;
        var fotos = await Task.Run(() => Metadatos.FotosRecientes(150).ToList());
        await Agregar(fotos);
        var gps = Elementos.Count(x => x.M.TieneGps);
        Info(gps > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
             gps > 0 ? $"{gps} fotos revelan dónde se tomaron" : "Ninguna foto reciente tiene ubicación GPS",
             gps > 0 ? "Antes de compartirlas, crea copias limpias. Para que el móvil no guarde la ubicación, desactiva «Etiquetas de ubicación» en la app de cámara."
                     : "Aun así, revisa los documentos de Office antes de enviarlos: suelen llevar tu nombre y el de tu empresa.");
    }

    // ------------------------------------------------------------ detalle
    private MetaItem? Sel => ListaMeta.SelectedItem as MetaItem;

    private void ListaMeta_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Sel is not { } i) { DetPanelMeta.Visibility = Visibility.Collapsed; DetVacioMeta.Visibility = Visibility.Visible; return; }
        DetPanelMeta.Visibility = Visibility.Visible; DetVacioMeta.Visibility = Visibility.Collapsed;
        var m = i.M;
        DetNombreMeta.Text = Path.GetFileName(m.Ruta);
        DetGpsMeta.IsOpen = m.TieneGps;
        if (m.TieneGps)
            DetGpsMeta.Message = $"Coordenadas: {m.Latitud!.Value.ToString("0.00000", CultureInfo.InvariantCulture)}, {m.Longitud!.Value.ToString("0.00000", CultureInfo.InvariantCulture)}. "
                                 + "Cualquiera que reciba esta foto puede ver en un mapa dónde se tomó (por ejemplo, tu casa).";
        var datos = new List<(string, string)> { ("Archivo", Escaner.Compactar(m.Ruta)), ("Tipo", m.Tipo) };
        datos.AddRange(m.Datos);
        if (m.Error is not null) datos.Add(("Error", m.Error));
        DetDatosMeta.Children.Clear(); DetDatosMeta.RowDefinitions.Clear();
        for (var k = 0; k < datos.Count; k++)
        {
            DetDatosMeta.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var a = new TextBlock { Text = datos[k].Item1, FontSize = 12, Foreground = ArchivoItem.R("TextFillColorSecondaryBrush") };
            var b = new TextBlock { Text = datos[k].Item2, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(a, k); Grid.SetRow(b, k); Grid.SetColumn(b, 1);
            DetDatosMeta.Children.Add(a); DetDatosMeta.Children.Add(b);
        }
        BtnLimpiarUno.IsEnabled = m.Limpiable && m.TieneAlgo;
        DetNotaMeta.Text = !m.Limpiable
            ? (m.Tipo == "PDF" ? "Los PDF solo se revisan. Para limpiarlos, en Acrobat: Archivo > Propiedades, o «Imprimir como PDF» de Microsoft."
               : "HEIC y TIFF solo se revisan. Para limpiarlos, conviértelos a JPG y vuelve a añadirlos.")
            : m.Tipo == "Office"
                ? "Se vacían autor, último autor, empresa, administrador, palabras clave y descripción. Los nombres en comentarios y control de cambios se quitan con Archivo > Información > Inspeccionar documento."
                : "Se quitan EXIF (incluido GPS), XMP, IPTC y comentarios sin volver a comprimir la imagen. El original no se toca.";
        if (i.EstadoMeta.Length > 0) DetNotaMeta.Text = i.EstadoMeta + "\n" + DetNotaMeta.Text;
    }

    private async void LimpiarUno_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is { } i) { await LimpiarItem(i); ListaMeta_SelectionChanged(this, null!); ActualizarBotones(); }
    }

    private async void LimpiarTodos_Click(object sender, RoutedEventArgs e)
    {
        var lista = Elementos.Where(x => x.M.Limpiable && x.M.TieneAlgo && x.EstadoMeta.Length == 0).ToList();
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"¿Crear {lista.Count} copias limpias?",
            Content = "Se creará una copia «(limpio)» junto a cada archivo, sin metadatos. Los originales no se modifican.",
            PrimaryButtonText = "Crear copias", CloseButtonText = "Cancelar", DefaultButton = ContentDialogButton.Primary
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        BarraMeta.Visibility = Visibility.Visible;
        var ok = 0;
        foreach (var i in lista) if (await LimpiarItem(i)) ok++;
        BarraMeta.Visibility = Visibility.Collapsed;
        Info(InfoBarSeverity.Success, $"{ok} de {lista.Count} copias limpias creadas", "Comparte las copias «(limpio)». Puedes borrar los originales si ya no los necesitas.");
        ActualizarBotones();
    }

    private async Task<bool> LimpiarItem(MetaItem i)
    {
        try
        {
            var destino = await Metadatos.Limpiar(i.M.Ruta);
            var verif = await Metadatos.Leer(destino);
            var quedan = verif.Datos.Where(d => d.Campo is not ("Programa" or "Fecha de captura")).ToList();
            i.EstadoMeta = verif.TieneGps ? "⚠ La copia aún tiene GPS"
                         : quedan.Count == 0 ? $"✓ Copia limpia: {Path.GetFileName(destino)}"
                         : $"✓ Copia creada ({quedan.Count} datos restantes): {Path.GetFileName(destino)}";
            return !verif.TieneGps;
        }
        catch (Exception ex) { i.EstadoMeta = "Error: " + ex.Message; return false; }
    }

    private void AbrirMeta_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is { } i && File.Exists(i.M.Ruta)) Process.Start("explorer.exe", $"/select,\"{i.M.Ruta}\"");
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoMeta.Severity = s; InfoMeta.Title = t; InfoMeta.Message = m; InfoMeta.IsOpen = true;
    }
}
