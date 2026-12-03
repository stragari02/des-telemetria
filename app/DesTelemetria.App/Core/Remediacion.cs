using System.Diagnostics;
using System.Management;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DesTelemetria.Core;

public sealed record ProcesoActivo(int Pid, string Nombre, string Relacion);
public sealed record ElementoCuarentena(string Id, string Original, string Sha256, DateTime Fecha, string Motivo, long Tamano);

/// <summary>Resultado de un remedio: pasos realizados, errores y registros de respaldo (para Sesiones guardadas).</summary>
public sealed class ResultadoRemedio
{
    public List<string> Pasos { get; } = new();
    public List<string> Errores { get; } = new();
    public List<JsonObject> Registros { get; } = new();
    public bool Ok => Errores.Count == 0;
}

/// <summary>
/// Remedio de archivos maliciosos detectados por el Analizador de archivos:
///  1. Detener su ejecución: procesos que SON el archivo o que lo ejecutan (scripts vía wscript, powershell, mshta…).
///  2. Quitarlo del arranque automático (Run, carpeta Inicio, servicios, tareas…), con respaldo.
///  3. Una de tres acciones:
///     · Desinfectar: Microsoft Defender aplica su remedio (limpia el archivo si puede; si todo el archivo es malware, lo retiene en su cuarentena).
///     · Cuarentena: el archivo se mueve a cuarentena/ NEUTRALIZADO (contenido cifrado con XOR, no ejecutable ni abrible por error), restaurable.
///     · Eliminar: borrado definitivo (no va a la papelera, donde seguiría siendo ejecutable).
/// Nunca ejecuta el archivo.
/// </summary>
public static class Remediacion
{
    public const string Herramienta = "Analizador de archivos";
    private const byte Clave = 0xA5;
    public static string Carpeta => Path.Combine(Contexto.Raiz, "cuarentena");

    private static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s.ToLowerInvariant())))[..8];

    // ------------------------------------------------------------------ 1. ejecución
    /// <summary>Procesos cuya imagen es el archivo, o cuya línea de comandos lo incluye (scripts, DLL con rundll32…).</summary>
    public static List<ProcesoActivo> ProcesosQueLoEjecutan(string ruta)
    {
        var r = new List<ProcesoActivo>();
        var full = Path.GetFullPath(ruta);
        var propio = Environment.ProcessId;
        try
        {
            using var s = new ManagementObjectSearcher("SELECT ProcessId, Name, ExecutablePath, CommandLine FROM Win32_Process");
            foreach (var o in s.Get())
                using (o)
                {
                    var pid = Convert.ToInt32(o["ProcessId"]);
                    if (pid == propio || pid <= 4) continue;
                    var exe = o["ExecutablePath"] as string;
                    var cmd = o["CommandLine"] as string ?? "";
                    if (exe is not null && exe.Equals(full, StringComparison.OrdinalIgnoreCase))
                        r.Add(new(pid, o["Name"] as string ?? "?", "es el archivo"));
                    else if (cmd.Contains(full, StringComparison.OrdinalIgnoreCase))
                        r.Add(new(pid, o["Name"] as string ?? "?", "lo está ejecutando"));
                }
        }
        catch { }
        return r;
    }

    public static void DetenerEjecucion(string ruta, ResultadoRemedio res)
    {
        // Dos pasadas: matar un proceso puede dejar huérfano a un hijo que también lo ejecuta.
        for (var pasada = 0; pasada < 2; pasada++)
            foreach (var p in ProcesosQueLoEjecutan(ruta))
            {
                try
                {
                    using var pr = Process.GetProcessById(p.Pid);
                    pr.Kill(entireProcessTree: true);
                    pr.WaitForExit(5000);
                    res.Pasos.Add($"Detenido: {p.Nombre} (PID {p.Pid}), que {p.Relacion}");
                }
                catch (ArgumentException) { /* ya terminó */ }
                catch (Exception ex) { if (pasada == 1) res.Errores.Add($"No se pudo detener {p.Nombre} (PID {p.Pid}): {ex.Message}"); }
            }
    }

    // ------------------------------------------------------------------ 2. arranque automático
    public static List<EntradaPersistencia> ArranquesQueLoUsan(string ruta, List<EntradaPersistencia>? inventario = null)
    {
        var full = Path.GetFullPath(ruta);
        return (inventario ?? Persistencia.Analizar())
            .Where(e => (e.Ruta is not null && e.Ruta.Equals(full, StringComparison.OrdinalIgnoreCase))
                        || e.Comando.Contains(full, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static void QuitarArranques(IEnumerable<EntradaPersistencia> entradas, ResultadoRemedio res)
    {
        var motor = new Motor();
        foreach (var e in entradas)
        {
            if (e.Accion is null) { res.Errores.Add($"«{e.Nombre}» ({e.Tipo}) no se puede quitar automáticamente: revísalo en Persistencia."); continue; }
            try
            {
                var b = motor.Aplicar(e.Accion);
                b["Herramienta"] = Herramienta;
                res.Registros.Add(b);
                res.Pasos.Add($"Quitado del arranque automático: {e.Tipo} «{e.Nombre}»");
            }
            catch (Exception ex) { res.Errores.Add($"No se pudo quitar «{e.Nombre}» del arranque: {ex.Message}"); }
        }
    }

    // ------------------------------------------------------------------ 3a. desinfectar (Defender)
    public static string? RutaDefender()
    {
        var mp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        return File.Exists(mp) ? mp : null;
    }

    private static (int Codigo, string Salida) Escanear(string ruta, bool remediar)
    {
        var mp = RutaDefender() ?? throw new InvalidOperationException("Microsoft Defender no está disponible en este equipo.");
        var psi = new ProcessStartInfo(mp, $"-Scan -ScanType 3 -File \"{ruta}\"" + (remediar ? "" : " -DisableRemediation"))
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        using var pr = Process.Start(psi)!;
        var salida = pr.StandardOutput.ReadToEndAsync();
        _ = pr.StandardError.ReadToEndAsync();
        if (!pr.WaitForExit(300_000)) { try { pr.Kill(); } catch { } throw new TimeoutException("Defender no terminó en 5 minutos."); }
        return (pr.ExitCode, salida.Result);
    }

    public static string? Amenaza(string salida) =>
        Regex.Match(salida, @"Threat\s*:\s*(.+)") is { Success: true } m ? m.Groups[1].Value.Trim() : null;

    /// <summary>
    /// Estado de la detección más reciente de Defender para el archivo (MSFT_MpThreatDetection.ThreatStatusID):
    /// 1 detectado (pendiente), 2 limpiado, 3 en cuarentena, 4 eliminado, 6 bloqueado, ≥ 100 falló la acción. null = sin detección.
    /// </summary>
    public static int? EstadoDefender(string ruta, DateTime desde)
    {
        try
        {
            var clave = "file:_" + Path.GetFullPath(ruta);
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender", "SELECT ThreatStatusID, Resources, LastThreatStatusChangeTime FROM MSFT_MpThreatDetection");
            int? estado = null; var cuando = DateTime.MinValue;
            foreach (var o in s.Get())
                using (o)
                {
                    if (o["Resources"] is not string[] rec || !rec.Any(r => r.Equals(clave, StringComparison.OrdinalIgnoreCase))) continue;
                    var t = o["LastThreatStatusChangeTime"] is string ts ? ManagementDateTimeConverter.ToDateTime(ts) : DateTime.MinValue;
                    if (t >= desde.AddSeconds(-5) && t >= cuando) { cuando = t; estado = Convert.ToInt32(o["ThreatStatusID"]); }
                }
            return estado;
        }
        catch { return null; }
    }

    public static void Desinfectar(string ruta, ResultadoRemedio res)
    {
        var sha = Sha(ruta);
        var inicio = DateTime.Now;
        var (codigo, salida) = Escanear(ruta, remediar: true);
        var amenaza = Amenaza(salida);
        // MpCmdRun devuelve 0 aunque encuentre algo cuando remedia: se mira «found N threats».
        var encontradas = Regex.Match(salida, @"found (\d+) threat", RegexOptions.IgnoreCase) is { Success: true } mf ? int.Parse(mf.Groups[1].Value) : codigo == 2 ? 1 : 0;
        if (encontradas == 0) { res.Pasos.Add("Defender no detecta ninguna amenaza en el archivo: no había nada que desinfectar."); return; }

        // El remedio lo aplica el servicio de Defender EN SEGUNDO PLANO (suele tardar entre 10 y 60 s).
        int? estado = null;
        for (var i = 0; i < 90 && File.Exists(ruta); i++)
        {
            estado = EstadoDefender(ruta, inicio);
            if (estado is 2 or >= 100) break;
            Thread.Sleep(1000);
        }
        if (estado is >= 100)
        {
            res.Errores.Add($"Defender detectó la amenaza{(amenaza is null ? "" : $" ({amenaza})")} pero no pudo tratarla (estado {estado}). Usa Eliminar o ejecuta la app como administrador.");
            return;
        }
        if (!File.Exists(ruta))
        {
            res.Pasos.Add($"Defender retiró el archivo{(amenaza is null ? "" : $" ({amenaza})")}: no tenía parte sana que recuperar, así que lo guardó en SU cuarentena. "
                        + "Si fuera un falso positivo, se recupera en Seguridad de Windows › Protección antivirus › Historial de protección.");
            res.Registros.Add(Registro("Defender", ruta, sha, $"retirado por Defender{(amenaza is null ? "" : $": {amenaza}")}"));
            return;
        }
        var (despues, salida2) = Escanear(ruta, remediar: false);
        if (despues == 0)
        {
            res.Pasos.Add($"Desinfectado por Defender{(amenaza is null ? "" : $" ({amenaza})")}: el archivo sigue en su sitio y ya no contiene la amenaza.");
            res.Registros.Add(Registro("Defender", ruta, sha, $"desinfectado por Defender{(amenaza is null ? "" : $": {amenaza}")}"));
        }
        else res.Errores.Add($"Defender detectó la amenaza ({Amenaza(salida2) ?? amenaza ?? "sin nombre"}) pero en 90 s no la ha retirado"
                             + (estado == 1 ? " (sigue pendiente de acción: Defender puede estar pidiendo tu confirmación en Seguridad de Windows)" : "")
                             + ". Usa Eliminar, o revísalo en Seguridad de Windows › Protección antivirus.");
    }

    // ------------------------------------------------------------------ 3b. cuarentena propia
    public static void Cuarentena(string ruta, string motivo, ResultadoRemedio res)
    {
        if (ArchivosSeguro.Protegida(ruta) && !Path.GetFullPath(ruta).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Archivo del sistema protegido: usa Desinfectar (Defender).");
        byte[] datos;
        try { datos = File.ReadAllBytes(ruta); }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 225 or 226)   // ERROR_VIRUS_INFECTED / ERROR_VIRUS_DELETED
        { throw new IOException("Defender ya bloquea este archivo y no deja leerlo: usa Desinfectar para que Defender lo retire.", ex); }
        string? zona = null;
        try { zona = File.ReadAllText(ruta + ":Zone.Identifier"); } catch { }
        var sha = Convert.ToHexString(SHA256.HashData(datos));
        var id = $"QUAR-{Hash(ruta)}-{DateTime.Now:yyyyMMddHHmmssfff}";
        Directory.CreateDirectory(Carpeta);
        var destino = Path.Combine(Carpeta, id + ".cuarentena");
        for (var i = 0; i < datos.Length; i++) datos[i] ^= Clave;   // neutralizado: no es ejecutable ni lo abre ningún programa
        File.WriteAllBytes(destino, datos);
        var b = new JsonObject
        {
            ["Id"] = id, ["Tipo"] = "Cuarentena", ["Original"] = Path.GetFullPath(ruta), ["Archivo"] = destino, ["Sha256"] = sha,
            ["Tamano"] = datos.LongLength, ["Zona"] = zona, ["Fecha"] = DateTime.Now.ToString("o"), ["Herramienta"] = Herramienta, ["Motivo"] = motivo,
        };
        File.WriteAllText(Path.Combine(Carpeta, id + ".json"), b.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        try { BorrarConReintentos(ruta); }
        catch { File.Delete(destino); File.Delete(Path.Combine(Carpeta, id + ".json")); throw; }
        res.Registros.Add(b);
        res.Pasos.Add($"En cuarentena (neutralizado): {Path.GetFileName(ruta)} → cuarentena\\{id}.cuarentena");
    }

    public static void RestaurarCuarentena(JsonObject b)
    {
        var original = b["Original"]!.GetValue<string>();
        var archivo = b["Archivo"]!.GetValue<string>();
        if (File.Exists(original) || Directory.Exists(original)) throw new IOException("Ya existe algo en la ruta original; no se sobrescribe: " + original);
        if (!File.Exists(archivo)) throw new FileNotFoundException("El archivo de cuarentena ya no existe", archivo);
        var datos = File.ReadAllBytes(archivo);
        for (var i = 0; i < datos.Length; i++) datos[i] ^= Clave;
        if (b["Sha256"]?.GetValue<string>() is { Length: 64 } sha && Convert.ToHexString(SHA256.HashData(datos)) != sha)
            throw new InvalidDataException("El archivo de cuarentena está dañado (el SHA-256 no coincide).");
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        File.WriteAllBytes(original, datos);
        // Se conserva la marca «descargado de Internet»: Windows seguirá avisando antes de abrirlo.
        if (b["Zona"]?.GetValue<string>() is { Length: > 0 } zona) try { File.WriteAllText(original + ":Zone.Identifier", zona); } catch { }
        File.Delete(archivo);
        try { File.Delete(Path.ChangeExtension(archivo, ".json")); } catch { }
    }

    public static List<ElementoCuarentena> ListarCuarentena()
    {
        var r = new List<ElementoCuarentena>();
        if (!Directory.Exists(Carpeta)) return r;
        foreach (var j in Directory.EnumerateFiles(Carpeta, "QUAR-*.json"))
            try
            {
                var b = JsonNode.Parse(File.ReadAllText(j))!.AsObject();
                if (!File.Exists(b["Archivo"]!.GetValue<string>())) continue;
                r.Add(new(b["Id"]!.GetValue<string>(), b["Original"]!.GetValue<string>(), b["Sha256"]?.GetValue<string>() ?? "",
                          DateTime.TryParse(b["Fecha"]?.GetValue<string>(), out var f) ? f : File.GetCreationTime(j), b["Motivo"]?.GetValue<string>() ?? "",
                          b["Tamano"]?.GetValue<long>() ?? 0));
            }
            catch { }
        return r.OrderByDescending(x => x.Fecha).ToList();
    }

    public static JsonObject? RegistroCuarentena(string id)
    {
        var j = Path.Combine(Carpeta, id + ".json");
        return File.Exists(j) ? JsonNode.Parse(File.ReadAllText(j))!.AsObject() : null;
    }

    /// <summary>Borra definitivamente un elemento de la cuarentena.</summary>
    public static void VaciarElemento(string id)
    {
        foreach (var ext in new[] { ".cuarentena", ".json" })
        {
            var f = Path.Combine(Carpeta, id + ext);
            if (File.Exists(f)) File.Delete(f);
        }
    }

    // ------------------------------------------------------------------ 3c. eliminar
    public static void Eliminar(string ruta, string motivo, ResultadoRemedio res)
    {
        if (ArchivosSeguro.Protegida(ruta) && !Path.GetFullPath(ruta).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Archivo del sistema protegido: usa Desinfectar (Defender).");
        var sha = Sha(ruta);
        BorrarConReintentos(ruta);
        res.Registros.Add(Registro("Eliminado", ruta, sha, motivo));
        res.Pasos.Add($"Eliminado definitivamente: {Path.GetFileName(ruta)}");
    }

    // ------------------------------------------------------------------ utilidades
    private static JsonObject Registro(string tipo, string ruta, string sha, string motivo) => new()
    {
        ["Id"] = $"{(tipo == "Eliminado" ? "DEL" : "AV")}-{Hash(ruta)}-{DateTime.Now:yyyyMMddHHmmssfff}", ["Tipo"] = tipo,
        ["Original"] = Path.GetFullPath(ruta), ["Sha256"] = sha, ["Fecha"] = DateTime.Now.ToString("o"), ["Herramienta"] = Herramienta, ["Motivo"] = motivo,
    };

    private static string Sha(string ruta)
    {
        try { using var s = File.OpenRead(ruta); return Convert.ToHexString(SHA256.HashData(s)); } catch { return ""; }
    }

    private static void BorrarConReintentos(string ruta)
    {
        File.SetAttributes(ruta, FileAttributes.Normal);   // quita «solo lectura», «oculto», «sistema»
        for (var i = 0; ; i++)
        {
            try { File.Delete(ruta); return; }
            catch (Exception) when (i < 6) { Thread.Sleep(500); }   // el proceso recién detenido puede tardar en soltarlo
        }
    }
}
