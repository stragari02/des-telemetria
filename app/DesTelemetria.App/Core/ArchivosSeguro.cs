using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace DesTelemetria.Core;

/// <summary>
/// Operaciones de archivo RECUPERABLES para las herramientas de espacio y enlaces:
/// enviar a la papelera (nunca borrado definitivo), restaurar desde la papelera,
/// eliminar y recrear enlaces. Cada operación devuelve su registro de respaldo
/// (mismo formato que el resto de respaldos/), así se deshace desde la vista
/// Sesiones, desde la propia herramienta o con Revertir.ps1.
/// </summary>
public static class ArchivosSeguro
{
    private static readonly string[] Protegidas = new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft"),
    }.Where(p => !string.IsNullOrEmpty(p)).Select(p => p.TrimEnd('\\')).ToArray();

    /// <summary>Raíces de unidad, la carpeta de usuario completa y carpetas del sistema: nunca se tocan.</summary>
    public static bool Protegida(string ruta)
    {
        if (string.IsNullOrWhiteSpace(ruta)) return true;
        var full = Path.GetFullPath(ruta).TrimEnd('\\');
        if (full.Length <= 2) return true;
        if (full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
        return Protegidas.Any(p => full.Equals(p, StringComparison.OrdinalIgnoreCase) || full.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase));
    }

    private static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s.ToLowerInvariant())))[..8];

    // ------------------------------------------------------------------ papelera
    /// <summary>Envía un archivo o carpeta a la papelera y devuelve su registro de respaldo.</summary>
    /// <param name="accesoDirecto">true = es un .lnk del menú Inicio, Recientes…: se permite aunque esté bajo AppData\Microsoft (nunca bajo Windows).</param>
    public static JsonObject EnviarAPapelera(string ruta, string herramienta, string motivo, bool accesoDirecto = false)
    {
        var esLnk = accesoDirecto && ruta.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(ruta)
                    && !Path.GetFullPath(ruta).StartsWith(Protegidas[0] + "\\", StringComparison.OrdinalIgnoreCase);
        if (!esLnk && Protegida(ruta)) throw new InvalidOperationException("Ruta protegida: " + ruta);
        var esDir = Directory.Exists(ruta);
        if (!esDir && !File.Exists(ruta)) throw new FileNotFoundException("Ya no existe", ruta);
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = Path.GetFullPath(ruta) + "\0\0",
            // FOF_WANTNUKEWARNING: si no cabe en la papelera, Windows PREGUNTA antes de borrarlo
            // definitivamente (sin él, FOF_NOCONFIRMATION lo borraría sin avisar).
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING,
        };
        var desde = DateTime.Now;
        var r = SHFileOperation(ref op);
        if (r != 0 || op.fAnyOperationsAborted || Directory.Exists(ruta) || File.Exists(ruta))
            throw new IOException($"No se pudo enviar a la papelera (código {r}): {ruta}");
        var full = Path.GetFullPath(ruta);
        if (!ElementosPapelera(full).Any(e => e.Original.Equals(full, StringComparison.OrdinalIgnoreCase) && e.Borrado >= desde.AddMinutes(-1)))
            throw new IOException("Se eliminó definitivamente porque no cabía en la papelera (lo aceptaste en el aviso de Windows): " + ruta);
        return new JsonObject
        {
            ["Id"] = $"ARCH-{Hash(ruta)}-{DateTime.Now:yyyyMMddHHmmssfff}",
            ["Tipo"] = "Archivo",
            ["Original"] = Path.GetFullPath(ruta),
            ["EsDirectorio"] = esDir,
            ["Metodo"] = "Papelera",
            ["Fecha"] = DateTime.Now.ToString("o"),
            ["Herramienta"] = herramienta,
            ["Motivo"] = motivo,
        };
    }

    /// <summary>Elementos de la papelera de la unidad de <paramref name="ruta"/> (lee los metadatos $I).</summary>
    public static IEnumerable<(string Original, DateTime Borrado, string Meta, string Datos)> ElementosPapelera(string ruta)
    {
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var dir = $@"{Path.GetPathRoot(Path.GetFullPath(ruta))}$Recycle.Bin\{sid}";
        if (!Directory.Exists(dir)) yield break;
        foreach (var i in Directory.EnumerateFiles(dir, "$I*"))
        {
            string original; DateTime borrado;
            try
            {
                var b = File.ReadAllBytes(i);
                var version = BitConverter.ToInt64(b, 0);
                borrado = DateTime.FromFileTime(BitConverter.ToInt64(b, 16));
                original = version >= 2
                    ? Encoding.Unicode.GetString(b, 28, Math.Max(0, (BitConverter.ToInt32(b, 24) - 1) * 2))
                    : Encoding.Unicode.GetString(b, 24, 520).TrimEnd('\0');
            }
            catch { continue; }
            yield return (original, borrado, i, Path.Combine(dir, "$R" + Path.GetFileName(i)[2..]));
        }
    }

    /// <summary>Devuelve a su sitio un elemento enviado a la papelera (el más reciente con esa ruta).</summary>
    public static void RestaurarDePapelera(string original, DateTime desde)
    {
        if (File.Exists(original) || Directory.Exists(original))
            throw new IOException("Ya existe algo en la ruta original; no se sobrescribe: " + original);
        var c = ElementosPapelera(original)
            .Where(e => e.Original.Equals(original, StringComparison.OrdinalIgnoreCase) && e.Borrado >= desde.AddMinutes(-1)
                        && (File.Exists(e.Datos) || Directory.Exists(e.Datos)))
            .OrderByDescending(e => e.Borrado).FirstOrDefault();
        if (c.Datos is null) throw new FileNotFoundException("No está en la papelera (¿se vació?)", original);
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        if (Directory.Exists(c.Datos)) Directory.Move(c.Datos, original); else File.Move(c.Datos, original);
        try { File.Delete(c.Meta); } catch { /* el $I huérfano lo limpia Windows */ }
    }

    // ------------------------------------------------------------------ enlaces
    /// <summary>Elimina SOLO el enlace (junction o symlink), nunca su destino.</summary>
    public static JsonObject EliminarEnlace(string ruta, string destino, string herramienta)
    {
        if (Protegida(ruta)) throw new InvalidOperationException("Ruta protegida: " + ruta);
        var esDir = Directory.Exists(ruta) || (new DirectoryInfo(ruta).Attributes & FileAttributes.Directory) != 0;
        if (esDir) Directory.Delete(ruta, false); else File.Delete(ruta);
        return new JsonObject
        {
            ["Id"] = $"LINK-{Hash(ruta)}-{DateTime.Now:yyyyMMddHHmmssfff}",
            ["Tipo"] = "Enlace", ["Original"] = ruta, ["Destino"] = destino, ["EsDirectorio"] = esDir,
            ["Fecha"] = DateTime.Now.ToString("o"), ["Herramienta"] = herramienta, ["Motivo"] = "enlace roto",
        };
    }

    public static void RecrearEnlace(JsonObject b)
    {
        var ruta = b["Original"]!.GetValue<string>();
        var destino = b["Destino"]!.GetValue<string>();
        if (File.Exists(ruta) || Directory.Exists(ruta)) throw new IOException("Ya existe algo en la ruta original: " + ruta);
        if (b["EsDirectorio"]?.GetValue<bool>() == true)
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{ruta}\" \"{destino}\"") { CreateNoWindow = true, UseShellExecute = false })!;
            p.WaitForExit(10_000);
            if (p.ExitCode != 0) throw new IOException("mklink falló");
        }
        else File.CreateSymbolicLink(ruta, destino);
    }

    // ------------------------------------------------------------------ P/Invoke
    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x0004, FOF_NOCONFIRMATION = 0x0010, FOF_ALLOWUNDO = 0x0040, FOF_NOERRORUI = 0x0400, FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);
}
