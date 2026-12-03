using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace DesTelemetria.Core;

/// <summary>
/// Caché persistente de un valor calculado por archivo (p. ej. «tiene GPS», tamaño de carpeta).
/// Una entrada es válida mientras el archivo conserve su fecha de modificación y tamaño, así
/// los análisis repetidos solo procesan lo que cambió. Se guarda en escaneo/ (excluido de git).
/// Segura entre hilos.
/// </summary>
public sealed class CacheArchivos<T>
{
    private sealed record Entrada(long Marca, long Tamano, T Valor);
    private readonly string _ruta;
    private readonly ConcurrentDictionary<string, Entrada> _datos;
    private bool _cambios;

    private CacheArchivos(string ruta, ConcurrentDictionary<string, Entrada> datos) { _ruta = ruta; _datos = datos; }

    public static CacheArchivos<T> Cargar(string nombreArchivo)
    {
        var ruta = Path.Combine(Contexto.Escaneo, nombreArchivo);
        var datos = new ConcurrentDictionary<string, Entrada>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(ruta) && JsonSerializer.Deserialize<Dictionary<string, Entrada>>(File.ReadAllText(ruta)) is { } d)
                foreach (var (k, v) in d) datos[k] = v;
        }
        catch { /* caché dañada: se reconstruye */ }
        return new CacheArchivos<T>(ruta, datos);
    }

    private static (long Marca, long Tamano) Firma(string ruta)
    {
        var fi = new FileInfo(ruta);
        if (fi.Exists) return (fi.LastWriteTimeUtc.Ticks, fi.Length);
        var di = new DirectoryInfo(ruta);
        return di.Exists ? (di.LastWriteTimeUtc.Ticks, -1) : (0, 0);
    }

    public bool TryObtener(string ruta, out T valor)
    {
        valor = default!;
        if (!_datos.TryGetValue(ruta, out var e)) return false;
        var (m, t) = Firma(ruta);
        if (e.Marca != m || e.Tamano != t) return false;
        valor = e.Valor;
        return true;
    }

    public void Poner(string ruta, T valor)
    {
        var (m, t) = Firma(ruta);
        _datos[ruta] = new Entrada(m, t, valor);
        _cambios = true;
    }

    /// <summary>Guarda solo las entradas de <paramref name="vigentes"/> (si se indican), para que la caché no crezca sin límite.</summary>
    public void Guardar(IEnumerable<string>? vigentes = null)
    {
        if (!_cambios && vigentes is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_ruta)!);
            var conservar = vigentes is null ? _datos.ToDictionary(kv => kv.Key, kv => kv.Value)
                : vigentes.Where(_datos.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(k => k, k => _datos[k]);
            File.WriteAllText(_ruta, JsonSerializer.Serialize(conservar), new UTF8Encoding(false));
            _cambios = false;
        }
        catch { /* la caché es opcional */ }
    }
}
