using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DesTelemetria.Core;

public enum TipoGenerada { Regenerable, Revisar }

public sealed record ArchivoGrande(string Ruta, long Bytes, DateTime Modificado, DateTime UltimoAcceso);
public sealed record CarpetaTamano(string Ruta, long Bytes, double Porcentaje, int Nivel);
public sealed record CarpetaVacia(string Ruta, int Anidadas);
public sealed record CarpetaGenerada(string Ruta, string Proyecto, TipoGenerada Tipo, long Bytes, DateTime UltimaActividad);

/// <summary>Archivos idénticos (SHA-256). <c>Rutas[0]</c> es el que se conserva: el más antiguo.</summary>
public sealed record GrupoDuplicados(long Bytes, List<string> Rutas)
{
    [JsonIgnore] public long Recuperable => Bytes * (Rutas.Count - 1);
}

public sealed class ResultadoEspacio
{
    public DateTime Fecha { get; set; }
    public List<string> Raices { get; set; } = new();
    public string Medio { get; set; } = "";
    public int Hilos { get; set; }
    public double Segundos { get; set; }
    public long Archivos { get; set; }
    public long Bytes { get; set; }
    public int HashesDeCache { get; set; }
    public List<ArchivoGrande> Grandes { get; set; } = new();
    public List<CarpetaTamano> Carpetas { get; set; } = new();
    public List<GrupoDuplicados> Duplicados { get; set; } = new();
    public List<CarpetaVacia> Vacias { get; set; } = new();
    public List<CarpetaGenerada> Generadas { get; set; } = new();
    public int GeneradasActivas { get; set; }
    public int GeneradasPequenas { get; set; }
    public long BytesPequenas { get; set; }

    /// <summary>Lo que se puede liberar sin dudas: copias duplicadas + carpetas regenerables de proyectos inactivos.</summary>
    [JsonIgnore]
    public long Recuperable => Duplicados.Sum(d => d.Recuperable) + Generadas.Where(g => g.Tipo == TipoGenerada.Regenerable).Sum(g => g.Bytes);
}

/// <summary>
/// Análisis de espacio (portado del kit de mantenimiento): UN solo recorrido del árbol calcula
/// tamaños de carpetas, archivos grandes, candidatos a duplicado, carpetas vacías y carpetas
/// generadas por herramientas de desarrollo. En paralelo en SSD; en serie en discos mecánicos
/// (el paralelismo hace saltar el cabezal y es más lento). Solo lee: las acciones van por
/// <see cref="ArchivosSeguro"/> (papelera, con respaldo).
/// </summary>
public static class EspacioDisco
{
    public const long MinGrande = 100L << 20, MinDuplicado = 1L << 20;
    private const long PequenaGenerada = 5L << 20;
    private const int TopGrandes = 50, TopCarpetas = 40, ProfundidadCarpetas = 2, DiasInactivo = 90;
    // Archivos solo en la nube (OneDrive…): leerlos los descargaría; no ocupan disco.
    private const FileAttributes EnNube = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    private static readonly StringComparer Ci = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> Saltar = new(Ci) { "$Recycle.Bin", "System Volume Information" };
    /// <summary>Dentro de estas no se buscan duplicados, vacías ni carpetas generadas (sí cuentan para tamaños).</summary>
    private static readonly HashSet<string> Excluidas = new(Ci) { ".git", "node_modules", "AppData", "WindowsApps", "WinSxS", "Program Files", "Program Files (x86)", "Windows", "ProgramData" };
    private static readonly HashSet<string> Regenerables = new(Ci)
        { "node_modules", "__pycache__", ".next", ".nuxt", ".turbo", ".parcel-cache", ".pytest_cache", ".mypy_cache", ".ruff_cache", ".gradle", ".svelte-kit", ".angular" };
    private static readonly HashSet<string> ARevisar = new(Ci) { "dist", "build", "out", ".cache", "coverage" };
    private static readonly Regex NodeRenombrado = new(@"^_+node_modules|^node_modules[._ -]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly System.IO.EnumerationOptions Opciones = new() { IgnoreInaccessible = false, RecurseSubdirectories = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };

    public static string Archivo => Path.Combine(Contexto.Escaneo, "espacio.json");
    public static List<string> RaicesPorDefecto() => new() { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };

    // ------------------------------------------------------------------ medio (SSD/HDD)
    private static readonly ConcurrentDictionary<char, string> _medios = new();

    public static string TipoMedio(string ruta)
    {
        var letra = char.ToUpperInvariant(Path.GetFullPath(ruta)[0]);
        return _medios.GetOrAdd(letra, l =>
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
                string? disco = null;
                using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DriveLetter, DiskNumber FROM MSFT_Partition")))
                    foreach (var o in s.Get())
                        using (o)
                            if (o["DriveLetter"] is { } d && char.ToUpperInvariant(Convert.ToChar(d)) == l) disco = Convert.ToString(o["DiskNumber"]);
                if (disco is null) return "Desconocido";
                using var s2 = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DeviceId, MediaType FROM MSFT_PhysicalDisk"));
                foreach (var o in s2.Get())
                    using (o)
                        if (Convert.ToString(o["DeviceId"]) == disco)
                            return Convert.ToInt32(o["MediaType"]) switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "Desconocido" };
            }
            catch { }
            return "Desconocido";
        });
    }

    /// <summary>Hilos de E/S: varios en SSD, uno en discos mecánicos (o si alguno no se identifica).</summary>
    public static int HilosES(IEnumerable<string> raices, int enSsd) =>
        raices.All(r => TipoMedio(r) is "SSD" or "SCM") ? enSsd : 1;

    // ------------------------------------------------------------------ recorrido
    private sealed class Estado
    {
        public long Archivos, Bytes, Aviso = 20_000;
        public readonly ConcurrentBag<ArchivoGrande> Grandes = new();
        public readonly ConcurrentBag<(string Ruta, long Bytes, DateTime Creado)> Candidatos = new();
        public readonly ConcurrentBag<CarpetaTamano> Carpetas = new();
        public readonly ConcurrentBag<CarpetaVacia> Vacias = new();
        public readonly ConcurrentBag<string> DestinosEnlace = new();
        public readonly ConcurrentBag<(string Ruta, string Proyecto, TipoGenerada Tipo, long Bytes)> Generadas = new();
        public required HashSet<string> Conocidas { get; init; }
        public IProgress<string>? Progreso;
        public CancellationToken Cancelar;
        public int Hilos;
    }

    private readonly record struct Nodo(long Bytes, bool Vacia, int VaciasDentro);

    /// <summary>
    /// Carpetas que gestiona un programa (AppData, .git…) o una herramienta («.nuget», «.vscode»,
    /// «.claude», «.cargo»…): sus «duplicados» y carpetas vacías son deliberados y quitarlos
    /// rompería paquetes o extensiones. Se miden, pero no se propone nada dentro.
    /// </summary>
    private static bool Gestionada(string nombre) => Excluidas.Contains(nombre) || nombre.StartsWith('.');

    private static TipoGenerada? Clasificar(DirectoryInfo d, string padre)
    {
        if (Regenerables.Contains(d.Name)) return TipoGenerada.Regenerable;
        if (d.Name is ".venv" or "venv" or "env" && File.Exists(Path.Combine(d.FullName, "pyvenv.cfg"))) return TipoGenerada.Regenerable;
        if (d.Name == "target" && File.Exists(Path.Combine(padre, "Cargo.toml"))) return TipoGenerada.Regenerable;
        if (ARevisar.Contains(d.Name) && File.Exists(Path.Combine(padre, "package.json"))) return TipoGenerada.Revisar;
        if (NodeRenombrado.IsMatch(d.Name)) return TipoGenerada.Revisar;
        return null;
    }

    /// <param name="excluida">dentro de una carpeta excluida: no cuenta para duplicados ni vacías.</param>
    /// <param name="sinGeneradas">no buscar carpetas generadas (dentro de otra, de AppData o de carpetas «.algo» como .vscode).</param>
    private static Nodo Recorrer(DirectoryInfo d, int nivel, bool excluida, bool sinGeneradas, Estado e)
    {
        e.Cancelar.ThrowIfCancellationRequested();
        long bytes = 0;
        var vacia = true;
        var subs = new List<DirectoryInfo>();
        try
        {
            foreach (var i in d.EnumerateFileSystemInfos("*", Opciones))
            {
                if (i is FileInfo f)
                {
                    vacia = false;
                    var a = f.Attributes;
                    if ((a & (EnNube | FileAttributes.ReparsePoint)) != 0) continue;
                    var len = f.Length;
                    bytes += len;
                    var n = Interlocked.Increment(ref e.Archivos);
                    Interlocked.Add(ref e.Bytes, len);
                    if (n >= Interlocked.Read(ref e.Aviso))
                    {
                        Interlocked.Add(ref e.Aviso, 20_000);
                        e.Progreso?.Report($"{n:N0} archivos · {Procesos.Bytes(Interlocked.Read(ref e.Bytes))} · {d.FullName}");
                    }
                    if (len >= MinGrande) e.Grandes.Add(new(f.FullName, len, f.LastWriteTime, f.LastAccessTime));
                    if (len >= MinDuplicado && !excluida) e.Candidatos.Add((f.FullName, len, f.CreationTime));
                }
                else if (i is DirectoryInfo sub)
                {
                    if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        vacia = false;   // nunca se sigue un enlace (evita bucles y contar dos veces)
                        try
                        {
                            if (sub.LinkTarget is { Length: > 0 } t)
                                e.DestinosEnlace.Add(Path.GetFullPath(Path.IsPathRooted(t) ? t : Path.Combine(d.FullName, t)).TrimEnd('\\'));
                        }
                        catch { }
                        continue;
                    }
                    if (Saltar.Contains(sub.Name)) { vacia = false; continue; }
                    subs.Add(sub);
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            vacia = false;   // no se pudo leer entera: nunca se considera vacía
        }

        // Clasificación (barata, en serie) y recorrido de las subcarpetas.
        var tipos = new TipoGenerada?[subs.Count];
        for (var k = 0; k < subs.Count; k++)
            if (!sinGeneradas) tipos[k] = Clasificar(subs[k], d.FullName);
        var res = new Nodo[subs.Count];
        void Uno(int k)
        {
            var s = subs[k];
            var gen = tipos[k] is not null;
            var exc = excluida || gen || Gestionada(s.Name);
            var sinGen = sinGeneradas || gen || Gestionada(s.Name);
            res[k] = Recorrer(s, nivel + 1, exc, sinGen, e);
        }
        if (nivel == 0 && e.Hilos > 1 && subs.Count > 1)
            Parallel.For(0, subs.Count, new ParallelOptions { MaxDegreeOfParallelism = e.Hilos, CancellationToken = e.Cancelar }, Uno);
        else
            for (var k = 0; k < subs.Count; k++) Uno(k);

        var hijasVacias = new List<(string Ruta, int Anidadas)>();
        var vaciasDentro = 0;
        for (var k = 0; k < subs.Count; k++)
        {
            var r = res[k];
            bytes += r.Bytes;
            if (tipos[k] is { } t) e.Generadas.Add((subs[k].FullName, d.FullName, t, r.Bytes));
            var exc = excluida || tipos[k] is not null || Gestionada(subs[k].Name);
            if (r.Vacia && !exc) { hijasVacias.Add((subs[k].FullName, r.VaciasDentro)); vaciasDentro += r.VaciasDentro + 1; }
            else vacia = false;
        }
        // Carpetas conocidas (Música, Vídeos…) nunca se proponen aunque estén vacías.
        if (e.Conocidas.Contains(d.FullName)) vacia = false;
        if (nivel is >= 1 and <= ProfundidadCarpetas) e.Carpetas.Add(new(d.FullName, bytes, 0, nivel));
        // Solo la carpeta vacía «superior» de cada rama.
        if (!vacia || nivel == 0) foreach (var (ruta, anidadas) in hijasVacias) e.Vacias.Add(new(ruta, anidadas));
        return new(bytes, vacia && nivel > 0, vaciasDentro);
    }

    private static HashSet<string> CarpetasConocidas()
    {
        var p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var r = new HashSet<string>(Ci);
        foreach (var f in new[] { Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyMusic,
                                  Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.Favorites })
            if (Environment.GetFolderPath(f) is { Length: > 0 } x) r.Add(x.TrimEnd('\\'));
        foreach (var n in new[] { "Downloads", "Contacts", "Links", "Saved Games", "Searches", "3D Objects", "OneDrive", "Desktop", "Documents", "Music", "Pictures", "Videos" })
            r.Add(Path.Combine(p, n));
        return r;
    }

    // ------------------------------------------------------------------ análisis completo
    public static ResultadoEspacio Analizar(IReadOnlyList<string> raices, IProgress<string>? progreso = null, CancellationToken cancelar = default)
    {
        var reloj = Stopwatch.StartNew();
        raices = raices.Where(Directory.Exists).Select(r => Path.GetFullPath(r).TrimEnd('\\')).Distinct(Ci).ToList();
        var hilos = HilosES(raices, Math.Clamp(Environment.ProcessorCount, 2, 8));
        var medio = string.Join(", ", raices.Select(r => $"{r[0]}: {TipoMedio(r)}").Distinct());
        var e = new Estado { Conocidas = CarpetasConocidas(), Progreso = progreso, Cancelar = cancelar, Hilos = hilos };
        var res = new ResultadoEspacio { Fecha = DateTime.Now, Raices = raices.ToList(), Medio = medio, Hilos = hilos };

        progreso?.Report($"Recorriendo ({medio} → {hilos} hilo{(hilos == 1 ? "" : "s")})…");
        var totales = new Dictionary<string, long>(Ci);
        foreach (var r in raices)
        {
            var nombre = Path.GetFileName(r);
            var n = Recorrer(new DirectoryInfo(r), 0, Excluidas.Contains(nombre), Excluidas.Contains(nombre), e);
            totales[r] = n.Bytes;
            res.Carpetas.Add(new(r, n.Bytes, 100, 0));
        }
        res.Archivos = e.Archivos; res.Bytes = e.Bytes;

        // Carpetas que más ocupan (niveles 1-2), con % de su raíz.
        foreach (var c in e.Carpetas.OrderByDescending(c => c.Bytes).Take(TopCarpetas))
        {
            var raiz = raices.FirstOrDefault(r => c.Ruta.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase));
            var total = raiz is null ? 0 : totales[raiz];
            res.Carpetas.Add(c with { Porcentaje = total == 0 ? 0 : Math.Round(100.0 * c.Bytes / total, 1) });
        }
        res.Grandes = e.Grandes.OrderByDescending(g => g.Bytes).Take(TopGrandes).ToList();

        // Vacías: nunca destinos de enlaces (moverlos rompería el enlace) ni rutas protegidas.
        var destinos = e.DestinosEnlace.ToList();
        res.Vacias = e.Vacias
            .Where(v => !ArchivosSeguro.Protegida(v.Ruta) && !e.Conocidas.Contains(v.Ruta)
                        && !destinos.Any(t => v.Ruta.Equals(t, StringComparison.OrdinalIgnoreCase) || v.Ruta.StartsWith(t + "\\", StringComparison.OrdinalIgnoreCase)
                                              || t.StartsWith(v.Ruta + "\\", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(v => v.Ruta, Ci).ToList();

        // Carpetas generadas: solo las de proyectos inactivos.
        progreso?.Report("Comprobando la actividad de los proyectos…");
        var limite = DateTime.Now.AddDays(-DiasInactivo);
        foreach (var g in e.Generadas)
        {
            var ultima = UltimaActividad(g.Proyecto, g.Ruta);
            if (ultima >= limite) { res.GeneradasActivas++; continue; }
            if (g.Tipo == TipoGenerada.Revisar && g.Bytes < PequenaGenerada && !Path.GetFileName(g.Ruta).Contains("node_modules", StringComparison.OrdinalIgnoreCase))
            { res.GeneradasPequenas++; res.BytesPequenas += g.Bytes; continue; }
            if (!ArchivosSeguro.Protegida(g.Ruta)) res.Generadas.Add(new(g.Ruta, g.Proyecto, g.Tipo, g.Bytes, ultima));
        }
        res.Generadas = res.Generadas.OrderByDescending(g => g.Bytes).ToList();

        res.Duplicados = BuscarDuplicados(e.Candidatos, hilos, progreso, cancelar, out var deCache);
        res.HashesDeCache = deCache;
        res.Segundos = Math.Round(reloj.Elapsed.TotalSeconds, 1);
        return res;
    }

    private static DateTime UltimaActividad(string proyecto, string excepto)
    {
        var d = new DirectoryInfo(proyecto);
        var ultima = d.LastWriteTime;
        try
        {
            foreach (var i in d.EnumerateFileSystemInfos("*", new System.IO.EnumerationOptions { IgnoreInaccessible = true }))
                if (!i.FullName.Equals(excepto, StringComparison.OrdinalIgnoreCase) && i is FileInfo && i.LastWriteTime > ultima) ultima = i.LastWriteTime;
        }
        catch { }
        return ultima;
    }

    // ------------------------------------------------------------------ duplicados
    private static List<GrupoDuplicados> BuscarDuplicados(IEnumerable<(string Ruta, long Bytes, DateTime Creado)> candidatos, int hilos,
                                                          IProgress<string>? progreso, CancellationToken cancelar, out int deCache)
    {
        var porTamano = candidatos.GroupBy(c => c.Bytes).Where(g => g.Count() > 1).Select(g => g.ToList()).ToList();
        var cache = CacheArchivos<string>.Cargar("cache-hash.json");
        var grupos = new ConcurrentBag<GrupoDuplicados>();
        int hechos = 0, cacheados = 0;
        progreso?.Report($"Comparando {porTamano.Sum(g => g.Count):N0} archivos con el mismo tamaño…");
        Parallel.ForEach(porTamano, new ParallelOptions { MaxDegreeOfParallelism = hilos, CancellationToken = cancelar }, g =>
        {
            // 1º hash de los primeros 64 KB (barato); 2º SHA-256 completo solo si coincide.
            foreach (var p in g.GroupBy(x => Hash(x.Ruta, 64 * 1024)).Where(p => p.Key is not null && p.Count() > 1))
                foreach (var c in p.GroupBy(x => HashCompleto(x.Ruta, cache, ref cacheados)).Where(c => c.Key is not null && c.Count() > 1))
                {
                    var rutas = c.OrderBy(x => x.Creado).ThenBy(x => x.Ruta, Ci).Select(x => x.Ruta).Where(r => !ArchivosSeguro.Protegida(r)).ToList();
                    if (rutas.Count > 1) grupos.Add(new(c.First().Bytes, rutas));
                }
            var n = Interlocked.Increment(ref hechos);
            if (n % 50 == 0) progreso?.Report($"Duplicados: {n:N0} de {porTamano.Count:N0} grupos de tamaño comparados…");
        });
        cache.Guardar(porTamano.SelectMany(g => g).Select(x => x.Ruta));
        deCache = cacheados;
        return grupos.OrderByDescending(g => g.Recuperable).ToList();
    }

    private static string? HashCompleto(string ruta, CacheArchivos<string> cache, ref int cacheados)
    {
        if (cache.TryObtener(ruta, out var h)) { Interlocked.Increment(ref cacheados); return h; }
        h = Hash(ruta, long.MaxValue);
        if (h is not null) cache.Poner(ruta, h);
        return h;
    }

    private static string? Hash(string ruta, long maximo)
    {
        try
        {
            using var fs = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            if (maximo >= fs.Length) return Convert.ToHexString(SHA256.HashData(fs));
            var buf = new byte[maximo];
            var leidos = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
            return Convert.ToHexString(SHA256.HashData(buf.AsSpan(0, leidos)));
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ persistencia
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public static void Guardar(ResultadoEspacio r)
    {
        Directory.CreateDirectory(Contexto.Escaneo);
        File.WriteAllText(Archivo, JsonSerializer.Serialize(r, Json), new UTF8Encoding(false));
    }

    public static ResultadoEspacio? Cargar()
    {
        try { return File.Exists(Archivo) ? JsonSerializer.Deserialize<ResultadoEspacio>(File.ReadAllText(Archivo), Json) : null; }
        catch { return null; }
    }
}
