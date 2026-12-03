using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesTelemetria.Core;

public sealed class ArchivoAnalizado
{
    public string Ruta { get; init; } = "";
    public long Tamano { get; init; }
    public DateTime Modificado { get; init; }
    public string Sha256 { get; set; } = "";
    public string Firma { get; set; } = "";
    public string? Origen { get; set; }          // URL de descarga (Mark of the Web)
    public int? Zona { get; set; }               // 3 = Internet
    public string? Destino { get; set; }         // destino de accesos directos .lnk
    public NivelHallazgo Nivel { get; set; }
    public List<string> Motivos { get; } = new();
    public string Defender { get; set; } = "";   // resultado del análisis bajo demanda
}

public sealed record ResumenArchivos(DateTime Fecha, int Total, int Sospechosos, int Criticos);

/// <summary>
/// Analizador de archivos (estilo ClamAV/YARA, defensivo): busca ejecutables y scripts en carpetas de riesgo,
/// calcula hashes, verifica firmas, lee el origen de descarga y aplica heurísticas. Puede pedir a Defender un análisis bajo demanda.
/// </summary>
public static class AnalizadorArchivos
{
    public static readonly string[] Extensiones =
    {
        ".exe", ".dll", ".scr", ".msi", ".msix", ".com", ".pif", ".cpl", ".sys", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".hta", ".lnk", ".jar", ".iso", ".img", ".vhd", ".docm", ".xlsm", ".pptm", ".one", ".url"
    };

    private static readonly string[] Documentos = { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".jpg", ".png", ".txt", ".mp4", ".mp3", ".zip", ".rar" };
    private static readonly string[] Scripts = { ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".hta" };

    public static Dictionary<string, string> CarpetasPredeterminadas()
    {
        var up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new()
        {
            ["Descargas"] = Path.Combine(up, "Downloads"),
            ["Escritorio"] = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            ["Temp del usuario"] = Path.GetTempPath(),
            ["Inicio (usuario)"] = Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            ["Inicio (todos)"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            ["AppData\\Roaming (raíz)"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["Público"] = Path.Combine(Path.GetPathRoot(up)!, "Users", "Public"),
        };
    }

    public static List<ArchivoAnalizado> Analizar(IEnumerable<string> carpetas, IProgress<(int, string)>? p = null, int max = 4000)
    {
        var archivos = new List<string>();
        foreach (var c in carpetas.Where(Directory.Exists))
        {
            // AppData\Roaming solo la raíz y un nivel (ahí no deberían vivir ejecutables sueltos)
            var prof = c.EndsWith("Roaming", StringComparison.OrdinalIgnoreCase) ? 1 : 4;
            try
            {
                archivos.AddRange(Directory.EnumerateFiles(c, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = prof, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
                }).Where(f => Extensiones.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).Take(max));
            }
            catch { }
        }
        archivos = archivos.Distinct(StringComparer.OrdinalIgnoreCase).Take(max).ToList();

        var res = new List<ArchivoAnalizado>();
        var hechos = 0;
        foreach (var f in archivos)
        {
            hechos++;
            if (hechos % 10 == 0) p?.Report((hechos * 100 / Math.Max(1, archivos.Count), $"Analizando {hechos}/{archivos.Count}: {Path.GetFileName(f)}"));
            try { res.Add(AnalizarUno(f)); } catch { }
        }
        res = res.OrderByDescending(a => a.Nivel).ThenByDescending(a => a.Modificado).ToList();
        Guardar(new ResumenArchivos(DateTime.Now, res.Count, res.Count(a => a.Nivel >= NivelHallazgo.Aviso), res.Count(a => a.Nivel == NivelHallazgo.Critico)));
        return res;
    }

    public static ArchivoAnalizado AnalizarUno(string f)
    {
        var fi = new FileInfo(f);
        var a = new ArchivoAnalizado { Ruta = f, Tamano = fi.Length, Modificado = fi.LastWriteTime };
        var ext = fi.Extension.ToLowerInvariant();
        var nombre = fi.Name;
        var esPe = ext is ".exe" or ".dll" or ".scr" or ".sys" or ".cpl" or ".com" or ".pif" or ".msi";

        // Hash (hasta 200 MB)
        if (fi.Length <= 200L * 1024 * 1024)
            try { using var s = File.OpenRead(f); a.Sha256 = Convert.ToHexString(SHA256.HashData(s)); } catch { }

        // Origen de descarga (Mark of the Web)
        try
        {
            var zi = File.ReadAllText(f + ":Zone.Identifier");
            if (Regex.Match(zi, @"ZoneId=(\d)") is { Success: true } z) a.Zona = int.Parse(z.Groups[1].Value);
            a.Origen = Regex.Match(zi, @"HostUrl=(.+)").Groups[1].Value.Trim() is { Length: > 0 } h ? h
                     : Regex.Match(zi, @"ReferrerUrl=(.+)").Groups[1].Value.Trim() is { Length: > 0 } rf ? rf : null;
        }
        catch { }

        // Firma
        if (esPe || ext is ".ps1" or ".vbs" or ".js" or ".msix")
        {
            a.Firma = Procesos.Firma(f);
            if (a.Firma.Contains("NO VÁLIDA") || a.Firma.StartsWith("Firma no válida")) { a.Motivos.Add("Firma digital inválida (archivo alterado)"); Subir(a, NivelHallazgo.Critico); }
            else if (esPe && a.Firma.StartsWith("Sin firma")) { a.Motivos.Add("Ejecutable sin firma digital"); Subir(a, NivelHallazgo.Aviso); }
        }
        else a.Firma = "—";

        // Heurísticas
        var partes = nombre.Split('.');
        if (partes.Length >= 3 && Documentos.Contains("." + partes[^2].ToLowerInvariant()))
        { a.Motivos.Add($"Doble extensión «.{partes[^2]}.{partes[^1]}»: se hace pasar por documento"); Subir(a, NivelHallazgo.Critico); }
        if (nombre.Contains('‮')) { a.Motivos.Add("Nombre con carácter de inversión (RLO) para ocultar la extensión real"); Subir(a, NivelHallazgo.Critico); }
        if (Regex.IsMatch(nombre, @"\s{5,}\.\w+$")) { a.Motivos.Add("Muchos espacios antes de la extensión para ocultarla"); Subir(a, NivelHallazgo.Critico); }
        if (fi.Attributes.HasFlag(FileAttributes.Hidden) && (esPe || Scripts.Contains(ext))) { a.Motivos.Add("Ejecutable o script oculto"); Subir(a, NivelHallazgo.Aviso); }
        if (Scripts.Contains(ext) && f.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase)) { a.Motivos.Add("Script en carpeta temporal"); Subir(a, NivelHallazgo.Aviso); }
        if (ext is ".hta" or ".vbe" or ".jse" or ".wsf" or ".scr" or ".pif") { a.Motivos.Add($"Tipo de archivo muy usado por malware ({ext})"); Subir(a, NivelHallazgo.Aviso); }
        if (ext is ".iso" or ".img" or ".vhd" or ".one") { a.Motivos.Add("Contenedor usado para saltarse avisos de descarga"); Subir(a, NivelHallazgo.Aviso); }
        if (ext is ".docm" or ".xlsm" or ".pptm") { a.Motivos.Add("Documento de Office con macros"); Subir(a, NivelHallazgo.Aviso); }
        if (a.Zona == 3 && esPe && a.Firma.StartsWith("Sin firma")) { a.Motivos.Add("Descargado de Internet y sin firma"); Subir(a, NivelHallazgo.Aviso); }
        if (f.Contains(@"\Startup\", StringComparison.OrdinalIgnoreCase) && (esPe || Scripts.Contains(ext))) { a.Motivos.Add("Se ejecuta al iniciar sesión (carpeta Inicio)"); Subir(a, NivelHallazgo.Aviso); }

        // Accesos directos que lanzan intérpretes
        if (ext == ".lnk")
        {
            try
            {
                dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                dynamic lnk = sh.CreateShortcut(f);
                a.Destino = $"{lnk.TargetPath} {lnk.Arguments}".Trim();
                if (Regex.IsMatch(a.Destino, @"(powershell|pwsh|cmd\.exe|mshta|wscript|cscript|rundll32|regsvr32|certutil|bitsadmin)", RegexOptions.IgnoreCase)
                    && Regex.IsMatch(a.Destino, @"(-enc|-e |http|downloadstring|iex|frombase64|\.hta|javascript:|/c )", RegexOptions.IgnoreCase))
                { a.Motivos.Add("Acceso directo que lanza un intérprete con comandos (típico de phishing)"); Subir(a, NivelHallazgo.Critico); }
            }
            catch { }
        }
        return a;
    }

    private static void Subir(ArchivoAnalizado a, NivelHallazgo n) { if (n > a.Nivel) a.Nivel = n; }

    // ------------------------------------------------------------------ Defender bajo demanda
    /// <summary>Analiza un archivo con Microsoft Defender sin eliminar nada (-DisableRemediation).</summary>
    public static string AnalizarConDefender(string ruta)
    {
        var mp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        if (!File.Exists(mp)) return "Defender no disponible";
        var psi = new ProcessStartInfo(mp, $"-Scan -ScanType 3 -File \"{ruta}\" -DisableRemediation")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        using var pr = Process.Start(psi)!;
        var salida = pr.StandardOutput.ReadToEnd();
        pr.WaitForExit(180_000);
        return pr.ExitCode switch
        {
            0 => "Defender: limpio",
            2 => "Defender: AMENAZA DETECTADA" + (Regex.Match(salida, @"Threat\s*:\s*(.+)") is { Success: true } m ? $" ({m.Groups[1].Value.Trim()})" : ""),
            _ => $"Defender: no se pudo analizar (código {pr.ExitCode})"
        };
    }

    // ------------------------------------------------------------------ resumen persistido
    private static string Ruta => Path.Combine(DesTelemetria.Contexto.Escaneo, "archivos.json");
    private static void Guardar(ResumenArchivos r)
    {
        Directory.CreateDirectory(DesTelemetria.Contexto.Escaneo);
        File.WriteAllText(Ruta, JsonSerializer.Serialize(r));
    }
    public static ResumenArchivos? LeerResumen()
    {
        try { return File.Exists(Ruta) ? JsonSerializer.Deserialize<ResumenArchivos>(File.ReadAllText(Ruta)) : null; } catch { return null; }
    }
}
