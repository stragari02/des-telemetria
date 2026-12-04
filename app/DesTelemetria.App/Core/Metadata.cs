using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace DesTelemetria.Core;

public sealed class FileMetadata
{
    public string Path { get; init; } = "";
    /// <summary>Photo · Office · PDF · Other (translate with T() to show it).</summary>
    public string Kind { get; init; } = "";
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    /// <summary>Field (English name, translate with T() to show it) and value.</summary>
    public List<(string Field, string Value)> Data { get; } = new();
    public bool Cleanable { get; set; }
    public string? Error { get; set; }
    public bool HasGps => Latitude is not null && Longitude is not null;
    public bool HasPersonal => Data.Any(d => d.Field is "Author" or "Last author" or "Company" or "Manager" or "People" or "Comment");
    public bool HasAnything => HasGps || Data.Count > 0;
}

/// <summary>
/// Metadata reader and cleaner (ExifTool style). JPEG/PNG photos and Office documents are cleaned by creating a
/// "(clean)" copy; the original is never modified. In JPEG/PNG segments are removed without recompressing the image.
/// </summary>
public static class Metadata
{
    public static readonly string[] Extensions = { ".jpg", ".jpeg", ".png", ".heic", ".tif", ".tiff", ".docx", ".xlsx", ".pptx", ".pdf" };
    private static readonly string[] Photos = { ".jpg", ".jpeg", ".png", ".heic", ".tif", ".tiff" };
    private static readonly string[] Office = { ".docx", ".xlsx", ".pptx" };

    // ------------------------------------------------------------------ reading
    public static async Task<FileMetadata> Read(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var m = new FileMetadata
        {
            Path = path,
            Kind = Photos.Contains(ext) ? "Photo" : Office.Contains(ext) ? "Office" : ext == ".pdf" ? "PDF" : "Other",
            Cleanable = ext is ".jpg" or ".jpeg" or ".png" || Office.Contains(ext)
        };
        try
        {
            var f = await StorageFile.GetFileFromPathAsync(path);
            if (m.Kind == "Photo")
            {
                var ip = await f.Properties.GetImagePropertiesAsync();
                m.Latitude = ip.Latitude; m.Longitude = ip.Longitude;
                Add(m, "Camera", $"{ip.CameraManufacturer} {ip.CameraModel}".Trim());
                if (ip.DateTaken.Year > 1601) Add(m, "Date taken", ip.DateTaken.ToString("g"));
                Add(m, "Title", ip.Title);
                if (ip.PeopleNames.Count > 0) Add(m, "People", string.Join(", ", ip.PeopleNames));
                if (ip.Keywords.Count > 0) Add(m, "Tags", string.Join(", ", ip.Keywords));
                if (ip.Orientation != PhotoOrientation.Normal && ip.Orientation != PhotoOrientation.Unspecified) Add(m, "Orientation", ip.Orientation.ToString());
            }
            var extra = await f.Properties.RetrievePropertiesAsync(new[]
            {
                "System.Author", "System.Document.LastAuthor", "System.Company", "System.Document.Manager", "System.Comment",
                "System.ApplicationName", "System.Photo.CameraSerialNumber", "System.Copyright", "System.Keywords"
            });
            Add(m, "Author", Text(extra, "System.Author"));
            Add(m, "Last author", Text(extra, "System.Document.LastAuthor"));
            Add(m, "Company", Text(extra, "System.Company"));
            Add(m, "Manager", Text(extra, "System.Document.Manager"));
            Add(m, "Comment", Text(extra, "System.Comment"));
            Add(m, "Program", Text(extra, "System.ApplicationName"));
            Add(m, "Camera serial number", Text(extra, "System.Photo.CameraSerialNumber"));
            Add(m, "Copyright", Text(extra, "System.Copyright"));
            if (m.Kind != "Photo") Add(m, "Keywords", Text(extra, "System.Keywords"));
            if (m.Kind == "PDF") ReadPdf(m);
        }
        catch (Exception ex) { m.Error = ex.Message; }
        // Remove duplicates (e.g. Author read twice)
        var seen = new HashSet<string>();
        m.Data.RemoveAll(d => !seen.Add(d.Field + "|" + d.Value));
        return m;
    }

    private static void Add(FileMetadata m, string field, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) m.Data.Add((field, value.Trim()));
    }

    private static string? Text(IDictionary<string, object> p, string k) => p.TryGetValue(k, out var v) ? v switch
    {
        null => null,
        string s => s,
        string[] a => string.Join(", ", a),
        IEnumerable<string> e => string.Join(", ", e),
        _ => v.ToString()
    } : null;

    private static void ReadPdf(FileMetadata m)
    {
        // Basic reading of the /Info dictionary (literal strings only)
        var buf = File.ReadAllBytes(m.Path);
        var txt = Encoding.Latin1.GetString(buf, 0, Math.Min(buf.Length, 4_000_000));
        foreach (var (key, field) in new[] { ("Author", "Author"), ("Creator", "Program"), ("Producer", "Producer"), ("Title", "Title") })
        {
            var r = Regex.Match(txt, $@"/{key}\s*\(([^)]{{1,200}})\)");
            if (r.Success && !m.Data.Any(d => d.Field == field)) Add(m, field, r.Groups[1].Value);
        }
    }

    // ------------------------------------------------------------------ cleaning
    /// <summary>Creates a clean copy next to the original and returns its path.</summary>
    public static async Task<string> Clean(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var target = CleanPath(path);
        if (ext is ".jpg" or ".jpeg")
        {
            var meta = await Read(path);
            if (meta.Data.Any(d => d.Field == "Orientation")) await ReencodeWithoutMetadata(path, target); // keeps the rotation
            else await File.WriteAllBytesAsync(target, CleanJpeg(await File.ReadAllBytesAsync(path)));
        }
        else if (ext == ".png") await File.WriteAllBytesAsync(target, CleanPng(await File.ReadAllBytesAsync(path)));
        else if (Office.Contains(ext)) { File.Copy(path, target); CleanOffice(target); }
        else throw new NotSupportedException(T("This file type can only be reviewed, not cleaned."));
        return target;
    }

    private static string CleanPath(string path)
    {
        var dir = Path.GetDirectoryName(path)!; var name = Path.GetFileNameWithoutExtension(path); var ext = Path.GetExtension(path);
        var clean = T("clean");
        var d = Path.Combine(dir, $"{name} ({clean}){ext}");
        for (var i = 2; File.Exists(d); i++) d = Path.Combine(dir, $"{name} ({clean} {i}){ext}");
        return d;
    }

    /// <summary>Removes APP1 (EXIF/XMP, includes GPS), APP13 (IPTC), APP12 and comments. Keeps JFIF, ICC and Adobe. No recompression.</summary>
    public static byte[] CleanJpeg(byte[] b)
    {
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) throw new InvalidDataException(T("Not a valid JPEG."));
        using var o = new MemoryStream(b.Length);
        o.Write(b, 0, 2);
        var i = 2;
        while (i + 4 <= b.Length)
        {
            if (b[i] != 0xFF) throw new InvalidDataException(T("Unexpected JPEG structure."));
            var marker = b[i + 1];
            if (marker == 0xDA) { o.Write(b, i, b.Length - i); return o.ToArray(); } // SOS: the rest is the image
            var len = (b[i + 2] << 8) | b[i + 3];
            var remove = marker is 0xE1 or 0xED or 0xEC or 0xFE || (marker >= 0xE3 && marker <= 0xEB);
            if (!remove) o.Write(b, i, len + 2);
            i += len + 2;
        }
        throw new InvalidDataException(T("Truncated JPEG."));
    }

    /// <summary>Removes the text, EXIF and date chunks of a PNG. No recompression.</summary>
    public static byte[] CleanPng(byte[] b)
    {
        var signature = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        if (!b.Take(8).SequenceEqual(signature)) throw new InvalidDataException(T("Not a valid PNG."));
        var remove = new[] { "tEXt", "zTXt", "iTXt", "eXIf", "tIME" };
        using var o = new MemoryStream(b.Length);
        o.Write(b, 0, 8);
        var i = 8;
        while (i + 12 <= b.Length)
        {
            var len = (b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3];
            var type = Encoding.ASCII.GetString(b, i + 4, 4);
            var total = len + 12;
            if (!remove.Contains(type)) o.Write(b, i, total);
            i += total;
            if (type == "IEND") break;
        }
        return o.ToArray();
    }

    private static async Task ReencodeWithoutMetadata(string source, string target)
    {
        var fin = await StorageFile.GetFileFromPathAsync(source);
        using var sin = await fin.OpenAsync(FileAccessMode.Read);
        var dec = await BitmapDecoder.CreateAsync(sin);
        var px = await dec.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
                                             ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        var bytes = px.DetachPixelData();
        var (w, h) = dec.OrientedPixelWidth > 0 ? (dec.OrientedPixelWidth, dec.OrientedPixelHeight) : (dec.PixelWidth, dec.PixelHeight);
        await File.WriteAllBytesAsync(target, Array.Empty<byte>());
        var fout = await StorageFile.GetFileFromPathAsync(target);
        using var sout = await fout.OpenAsync(FileAccessMode.ReadWrite);
        var props = new BitmapPropertySet { { "ImageQuality", new BitmapTypedValue(0.95, Windows.Foundation.PropertyType.Single) } };
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, sout, props);
        enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, w, h, dec.DpiX, dec.DpiY, bytes);
        await enc.FlushAsync();
    }

    /// <summary>Empties author, last author, company, manager, keywords and description in the docProps of a .docx/.xlsx/.pptx.</summary>
    private static void CleanOffice(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        Rewrite(zip, "docProps/core.xml", x =>
        {
            foreach (var tag in new[] { "dc:creator", "cp:lastModifiedBy", "cp:keywords", "dc:description", "cp:lastPrinted", "cp:category", "cp:contentStatus" })
                x = Regex.Replace(x, $@"<{tag}(\s[^>]*)?>.*?</{tag}>", $"<{tag}$1></{tag}>", RegexOptions.Singleline);
            return x;
        });
        Rewrite(zip, "docProps/app.xml", x =>
        {
            foreach (var tag in new[] { "Company", "Manager", "HyperlinkBase" })
                x = Regex.Replace(x, $@"<{tag}>.*?</{tag}>", $"<{tag}></{tag}>", RegexOptions.Singleline);
            return x;
        });
    }

    private static void Rewrite(ZipArchive zip, string name, Func<string, string> f)
    {
        var e = zip.GetEntry(name);
        if (e is null) return;
        string x;
        using (var r = new StreamReader(e.Open())) x = r.ReadToEnd();
        e.Delete();
        var n = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(n.Open(), new UTF8Encoding(false));
        w.Write(f(x));
    }

    // ------------------------------------------------------------------ summary: recent photos with GPS
    public static IEnumerable<string> RecentPhotos(int max = 150)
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
