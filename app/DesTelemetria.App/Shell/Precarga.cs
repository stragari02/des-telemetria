using System.Collections.Concurrent;
using System.Diagnostics;
using DesTelemetria.Core;

namespace DesTelemetria;

/// <summary>
/// Carga de recursos y objetos durante la pantalla de carga: catálogo, firmas, respaldos,
/// motores (JIT y WMI en caliente) y el estado de cada herramienta. TODO se lanza en
/// paralelo (son independientes) y la barra avanza a medida que termina cada parte.
/// Lo que no termine en <see cref="Limite"/> sigue en segundo plano y el inicio espera esa
/// misma tarea (no la repite): la precarga nunca retrasa la app más de ese límite.
/// </summary>
public static class Precarga
{
    public static readonly TimeSpan Limite = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Resúmenes de tarjeta lanzados durante la carga (id → tarea). El inicio espera la tarea en
    /// curso en lugar de repetir el cálculo, aunque no haya terminado dentro del límite.
    /// </summary>
    public static ConcurrentDictionary<string, Task<Resumen>> Resumenes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tiempos por parte, para diagnóstico (también en escaneo/arranque.log).</summary>
    public static ConcurrentQueue<(string Parte, long Ms)> Tiempos { get; } = new();

    public static async Task Ejecutar(Action<string, double, string> estado)
    {
        var total = Stopwatch.StartNew();
        var partes = new List<(string Nombre, Task Tarea)>
        {
            ("catálogo de controles", Medir("catálogo de controles", () => _ = Contexto.Catalogo)),
            ("firmas del escáner", Medir("firmas del escáner", () => _ = Contexto.Firmas)),
            ("respaldos y sesiones", Medir("respaldos y sesiones", () => { _ = Contexto.Respaldos; _ = Sesiones.Listar(); })),
            ("motores (registro, WMI, firewall)", Medir("motores (registro, WMI, firewall)", CalentarMotores)),
        };
        foreach (var h in Herramientas.Todas.Where(h => h.Resumen is not null))
        {
            var tarea = Task.Run(() => { var sw = Stopwatch.StartNew(); var r = h.Resumen!(); Tiempos.Enqueue(("estado: " + h.Nombre, sw.ElapsedMilliseconds)); return r; });
            Resumenes[h.Id] = tarea;
            partes.Add(("estado de " + h.Nombre, tarea));
        }

        // Progreso: cada parte que termina avanza la barra y se nombra en el estado.
        var pendientes = partes.ToList();
        var limite = Task.Delay(Limite);
        estado("Cargando recursos y objetos…", 0, $"0 de {partes.Count}");
        while (pendientes.Count > 0)
        {
            var hecha = await Task.WhenAny(pendientes.Select(p => p.Tarea).Append(limite));
            if (hecha == limite) break;
            var p = pendientes.First(x => x.Tarea == hecha);
            pendientes.Remove(p);
            var listas = partes.Count - pendientes.Count;
            estado(pendientes.Count > 0 ? $"Listo: {p.Nombre}" : "Todo cargado", 100.0 * listas / partes.Count, $"{listas} de {partes.Count}");
        }
        Tiempos.Enqueue(("TOTAL precarga (en paralelo)", total.ElapsedMilliseconds));
        estado(pendientes.Count > 0 ? $"Abriendo ({pendientes.Count} siguen en segundo plano)…" : "Abriendo…", 100, "");
        Registrar();
    }

    private static Task Medir(string nombre, Action accion) => Task.Run(() =>
    {
        var sw = Stopwatch.StartNew();
        try { accion(); } catch { /* una parte de la precarga nunca impide arrancar */ }
        Tiempos.Enqueue((nombre, sw.ElapsedMilliseconds));
    });

    /// <summary>Primera llamada a WMI, firewall COM y registro: son las más lentas en frío.</summary>
    private static void CalentarMotores()
    {
        try
        {
            using var s = new System.Management.ManagementObjectSearcher("SELECT Caption FROM Win32_OperatingSystem");
            foreach (var _ in s.Get()) { }
        }
        catch { }
        try { new Motor().PrepararInstantanea(); } catch { }
        _ = LimpiezaPc.Categorias();
        _ = Procesos.Bytes(0);
    }

    private static void Registrar()
    {
        try
        {
            Directory.CreateDirectory(Contexto.Escaneo);
            var listos = Resumenes.Values.Count(t => t.IsCompletedSuccessfully);
            File.WriteAllLines(Path.Combine(Contexto.Escaneo, "arranque.log"),
                Tiempos.Select(t => $"{t.Ms,7} ms  {t.Parte}")
                       .Prepend($"Arranque {DateTime.Now:yyyy-MM-dd HH:mm:ss} · admin={App.EsAdmin} · resúmenes listos al abrir {listos}/{Resumenes.Count}"));
        }
        catch { }
    }
}
