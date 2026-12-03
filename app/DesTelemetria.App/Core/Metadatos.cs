using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace DesTelemetria.Core;

public sealed class MetadatosArchivo
{
    public string Ruta { get; init; } = "";
    public string Tipo { get; init; } = "";               // Foto, PNG, Office, PDF
    public double? Latitud { get; set; }
    public double? Longitud { get; set; }
    public List<(string Campo, string Valor)> Datos { get; } = new();
    public bool Limpiable { get; set; }
    public string? Error { get; set; }
    public bool TieneGps => Latitud is not null && Longitud is not null;
    public bool TienePersonales => Datos.Any(d => d.Campo is "Autor" or "Último autor" or "Empresa" or "Administrador" or "Personas" or "Comentario");
    public bool TieneAlgo => TieneGps || Datos.Count > 0;
}

/// <summary>
/// Lector y limpiador de metadatos (estilo ExifTool). Fotos JPEG/PNG y documentos de Office se limpian creando una copia
/// «(limpio)»; el original nunca se modifica. En JPEG/PNG se eliminan segmentos sin recomprimir la imagen.
/// </summary>
public static class Metadatos
{
    public static readonly string[] Extensiones = { ".jpg", ".jpeg", ".png", ".heic", ".tif", ".tiff", ".docx", ".xlsx", ".pptx", ".pdf" };
    private static readonly string[] Fotos = { ".jpg", ".jpeg", ".png", ".heic", ".tif", ".tiff" };
    private static readonly string[] Office = { ".docx", ".xlsx", ".pptx" };

    // ------------------------------------------------------------------ lectura
    public static async Task<MetadatosArchivo> Leer(string ruta)
    {
        var ext = Path.GetExtension(ruta).ToLowerInvariant();
        var m = new MetadatosArchivo
        {
            Ruta = ruta,
            Tipo = Fotos.Contains(ext) ? "Foto" : Office.Contains(ext) ? "Office" : ext == ".pdf" ? "PDF" : "Otro",
            Limpiable = ext is ".jpg" or ".jpeg" or ".png" || Office.Contains(ext)
        };
        try
        {
            var f = await StorageFile.GetFileFromPathAsync(ruta);
            if (m.Tipo == "Foto")
            {
                var ip = await f.Properties.GetImagePropertiesAsync();
                m.Latitud = ip.Latitude; m.Longitud = ip.Longitude;
                Add(m, "Cámara", $"{ip.CameraManufacturer} {ip.CameraModel}".Trim());
                if (ip.DateTaken.Year > 1601) Add(m, "Fecha de captura", ip.DateTaken.ToString("dd/MM/yyyy HH:mm"));
                Add(m, "Título", ip.Title);
                if (ip.PeopleNames.Count > 0) Add(m, "Personas", string.Join(", ", ip.PeopleNames));
                if (ip.Keywords.Count > 0) Add(m, "Etiquetas", string.Join(", ", ip.Keywords));
                if (ip.Orientation != PhotoOrientation.Normal && ip.Orientation != PhotoOrientation.Unspecified) Add(m, "Orientación", ip.Orientation.ToString());
            }
            var extra = await f.Properties.RetrievePropertiesAsync(new[]
            {
                "System.Author", "System.Document.LastAuthor", "System.Company", "System.Document.Manager", "System.Comment",
                "System.ApplicationName", "System.Photo.CameraSerialNumber", "System.Copyright", "System.Keywords"
            });
            Add(m, "Autor", Texto(extra, "System.Author"));
            Add(m, "Último autor", Texto(extra, "System.Document.LastAuthor"));
            Add(m, "Empresa", Texto(extra, "System.Company"));
            Add(m, "Administrador", Texto(extra, "System.Document.Manager"));
            Add(m, "Comentario", Texto(extra, "System.Comment"));
            Add(m, "Programa", Texto(extra, "System.ApplicationName"));
            Add(m, "N.º de serie de cámara", Texto(extra, "System.Photo.CameraSerialNumber"));
            Add(m, "Copyright", Texto(extra, "System.Copyright"));
            if (m.Tipo != "Foto") Add(m, "Palabras clave", Texto(extra, "System.Keywords"));
            if (m.Tipo == "PDF") LeerPdf(m);
        }
        catch (Exception ex) { m.Error = ex.Message; }
        // Eliminar duplicados (p. ej. Autor leído dos veces)
        var vistos = new HashSet<string>();
        m.Datos.RemoveAll(d => !vistos.Add(d.Campo + "|" + d.Valor));
        return m;
    }

    private static void Add(MetadatosArchivo m, string campo, string? valor)
    {
        if (!string.IsNullOrWhiteSpace(valor)) m.Datos.Add((campo, valor.Trim()));
    }

    private static string? Texto(IDictionary<string, object> p, string k) => p.TryGetValue(k, out var v) ? v switch
    {
        null => null,
        string s => s,
        string[] a => string.Join(", ", a),
        IEnumerable<string> e => string.Join(", ", e),
        _ => v.ToString()
    } : null;

    private static void LeerPdf(MetadatosArchivo m)
    {
        // Lectura básica del diccionario /Info (solo textos literales)
        var buf = File.ReadAllBytes(m.Ruta);
        var txt = Encoding.Latin1.GetString(buf, 0, Math.Min(buf.Length, 4_000_000));
        foreach (var (clave, campo) in new[] { ("Author", "Autor"), ("Creator", "Programa"), ("Producer", "Generador"), ("Title", "Título") })
        {
            var r = Regex.Match(txt, $@"/{clave}\s*\(([^)]{{1,200}})\)");
            if (r.Success && !m.Datos.Any(d => d.Campo == campo)) Add(m, campo, r.Groups[1].Value);
        }
    }

    // ------------------------------------------------------------------ limpieza
    /// <summary>Crea una copia limpia junto al original y devuelve su ruta.</summary>
    public static async Task<string> Limpiar(string ruta)
    {
        var ext = Path.GetExtension(ruta).ToLowerInvariant();
        var destino = RutaLimpia(ruta);
        if (ext is ".jpg" or ".jpeg")
        {
            var meta = await Leer(ruta);
            if (meta.Datos.Any(d => d.Campo == "Orientación")) await ReencodarSinMetadatos(ruta, destino); // conserva la rotación
            else File.WriteAllBytes(destino, LimpiarJpeg(File.ReadAllBytes(ruta)));
        }
        else if (ext == ".png") File.WriteAllBytes(destino, LimpiarPng(File.ReadAllBytes(ruta)));
        else if (Office.Contains(ext)) { File.Copy(ruta, destino); LimpiarOffice(destino); }
        else throw new NotSupportedException("Este tipo de archivo solo se puede revisar, no limpiar.");
        return destino;
    }

    private static string RutaLimpia(string ruta)
    {
        var dir = Path.GetDirectoryName(ruta)!; var nom = Path.GetFileNameWithoutExtension(ruta); var ext = Path.GetExtension(ruta);
        var d = Path.Combine(dir, $"{nom} (limpio){ext}");
        for (var i = 2; File.Exists(d); i++) d = Path.Combine(dir, $"{nom} (limpio {i}){ext}");
        return d;
    }

    /// <summary>Quita APP1 (EXIF/XMP, incluye GPS), APP13 (IPTC), APP12 y comentarios. Conserva JFIF, ICC y Adobe. Sin recompresión.</summary>
    public static byte[] LimpiarJpeg(byte[] b)
    {
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) throw new InvalidDataException("No es un JPEG válido.");
        using var o = new MemoryStream(b.Length);
        o.Write(b, 0, 2);
        var i = 2;
        while (i + 4 <= b.Length)
        {
            if (b[i] != 0xFF) throw new InvalidDataException("Estructura JPEG inesperada.");
            var marca = b[i + 1];
            if (marca == 0xDA) { o.Write(b, i, b.Length - i); return o.ToArray(); } // SOS: el resto es la imagen
            var len = (b[i + 2] << 8) | b[i + 3];
            var quitar = marca is 0xE1 or 0xED or 0xEC or 0xFE || (marca >= 0xE3 && marca <= 0xEB);
            if (!quitar) o.Write(b, i, len + 2);
            i += len + 2;
        }
        throw new InvalidDataException("JPEG truncado.");
    }

    /// <summary>Quita los chunks de texto, EXIF y fecha de un PNG. Sin recompresión.</summary>
    public static byte[] LimpiarPng(byte[] b)
    {
        var firma = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        if (!b.Take(8).SequenceEqual(firma)) throw new InvalidDataException("No es un PNG válido.");
        var quitar = new[] { "tEXt", "zTXt", "iTXt", "eXIf", "tIME" };
        using var o = new MemoryStream(b.Length);
        o.Write(b, 0, 8);
        var i = 8;
        while (i + 12 <= b.Length)
        {
            var len = (b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3];
            var tipo = Encoding.ASCII.GetString(b, i + 4, 4);
            var total = len + 12;
            if (!quitar.Contains(tipo)) o.Write(b, i, total);
            i += total;
            if (tipo == "IEND") break;
        }
        return o.ToArray();
    }

    private static async Task ReencodarSinMetadatos(string origen, string destino)
    {
        var fin = await StorageFile.GetFileFromPathAsync(origen);
        using var sin = await fin.OpenAsync(FileAccessMode.Read);
        var dec = await BitmapDecoder.CreateAsync(sin);
        var px = await dec.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
                                             ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        var bytes = px.DetachPixelData();
        var (w, h) = dec.OrientedPixelWidth > 0 ? (dec.OrientedPixelWidth, dec.OrientedPixelHeight) : (dec.PixelWidth, dec.PixelHeight);
        File.WriteAllBytes(destino, Array.Empty<byte>());
        var fout = await StorageFile.GetFileFromPathAsync(destino);
        using var sout = await fout.OpenAsync(FileAccessMode.ReadWrite);
        var props = new BitmapPropertySet { { "ImageQuality", new BitmapTypedValue(0.95, Windows.Foundation.PropertyType.Single) } };
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, sout, props);
        enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, w, h, dec.DpiX, dec.DpiY, bytes);
        await enc.FlushAsync();
    }

    /// <summary>Vacía autor, último autor, empresa, administrador, palabras clave y descripción en docProps de un .docx/.xlsx/.pptx.</summary>
    private static void LimpiarOffice(string ruta)
    {
        using var zip = ZipFile.Open(ruta, ZipArchiveMode.Update);
        Reescribir(zip, "docProps/core.xml", x =>
        {
            foreach (var tag in new[] { "dc:creator", "cp:lastModifiedBy", "cp:keywords", "dc:description", "cp:lastPrinted", "cp:category", "cp:contentStatus" })
                x = Regex.Replace(x, $@"<{tag}(\s[^>]*)?>.*?</{tag}>", $"<{tag}$1></{tag}>", RegexOptions.Singleline);
            return x;
        });
        Reescribir(zip, "docProps/app.xml", x =>
        {
            foreach (var tag in new[] { "Company", "Manager", "HyperlinkBase" })
                x = Regex.Replace(x, $@"<{tag}>.*?</{tag}>", $"<{tag}></{tag}>", RegexOptions.Singleline);
            return x;
        });
    }

    private static void Reescribir(ZipArchive zip, string nombre, Func<string, string> f)
    {
        var e = zip.GetEntry(nombre);
        if (e is null) return;
        string x;
        using (var r = new StreamReader(e.Open())) x = r.ReadToEnd();
        e.Delete();
        var n = zip.CreateEntry(nombre, CompressionLevel.Optimal);
        using var w = new StreamWriter(n.Open(), new UTF8Encoding(false));
        w.Write(f(x));
    }

    // ------------------------------------------------------------------ resumen: fotos recientes con GPS
    public static IEnumerable<string> FotosRecientes(int max = 150)
    {
        var up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Path.Combine(up, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop), Path.Combine(up, "OneDrive", "Pictures"), Path.Combine(up, "OneDrive", "Imágenes")
        };
        return dirs.Where(Directory.Exists).SelectMany(d =>
        {
            try
            {
                return Directory.EnumerateFiles(d, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true })
                    .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".jpg" or ".jpeg" or ".heic" or ".png");
            }
            catch { return Enumerable.Empty<string>(); }
        }).Distinct(StringComparer.OrdinalIgnoreCase)
          .Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTime).Take(max).Select(f => f.FullName);
    }
}
