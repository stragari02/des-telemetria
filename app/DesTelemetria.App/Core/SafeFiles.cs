using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace DesTelemetria.Core;

/// <summary>
/// RECOVERABLE file operations for the space and link tools: send to the Recycle Bin
/// (never permanent deletion), restore from the Recycle Bin, delete and recreate links.
/// Each operation returns its backup record (same format as the rest of backups/),
/// so it can be undone from the Sessions view, from the tool itself or with Revert.ps1.
/// </summary>
public static class SafeFiles
{
    private static readonly string[] ProtectedFolders = new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft"),
    }.Where(p => !string.IsNullOrEmpty(p)).Select(p => p.TrimEnd('\\')).ToArray();

    /// <summary>Drive roots, the whole user folder and system folders: never touched.</summary>
    public static bool IsProtected(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        var full = Path.GetFullPath(path).TrimEnd('\\');
        if (full.Length <= 2) return true;
        if (full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
        return ProtectedFolders.Any(p => full.Equals(p, StringComparison.OrdinalIgnoreCase) || full.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase));
    }

    private static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s.ToLowerInvariant())))[..8];

    // ------------------------------------------------------------------ Recycle Bin
    /// <summary>Sends a file or folder to the Recycle Bin and returns its backup record.</summary>
    /// <param name="shortcut">true = a .lnk from the Start menu, Recent…: allowed even under AppData\Microsoft (never under Windows).</param>
    public static JsonObject SendToRecycleBin(string path, string tool, string reason, bool shortcut = false)
    {
        var isLnk = shortcut && path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                    && !Path.GetFullPath(path).StartsWith(ProtectedFolders[0] + "\\", StringComparison.OrdinalIgnoreCase);
        if (!isLnk && IsProtected(path)) throw new InvalidOperationException(T("Protected path: {0}", path));
        var isDir = Directory.Exists(path);
        if (!isDir && !File.Exists(path)) throw new FileNotFoundException(T("It no longer exists"), path);
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = Path.GetFullPath(path) + "\0\0",
            // FOF_WANTNUKEWARNING: if it does not fit in the Recycle Bin, Windows ASKS before deleting it
            // permanently (without it, FOF_NOCONFIRMATION would delete it silently).
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING,
        };
        var since = DateTime.Now;
        var r = SHFileOperation(ref op);
        if (r != 0 || op.fAnyOperationsAborted || Directory.Exists(path) || File.Exists(path))
            throw new IOException(T("Could not send to the Recycle Bin (code {0}): {1}", r, path));
        var full = Path.GetFullPath(path);
        if (!RecycleBinItems(full).Any(e => e.Original.Equals(full, StringComparison.OrdinalIgnoreCase) && e.Deleted >= since.AddMinutes(-1)))
            throw new IOException(T("It was deleted permanently because it did not fit in the Recycle Bin (you accepted the Windows warning): {0}", path));
        return new JsonObject
        {
            ["Id"] = $"ARCH-{Hash(path)}-{DateTime.Now:yyyyMMddHHmmssfff}",
            ["Type"] = "File",
            ["Original"] = Path.GetFullPath(path),
            ["IsDirectory"] = isDir,
            ["Method"] = "RecycleBin",
            ["Date"] = DateTime.Now.ToString("o"),
            ["Tool"] = tool,
            ["Reason"] = reason,
        };
    }

    /// <summary>Recycle Bin items of the drive of <paramref name="path"/> (reads the $I metadata).</summary>
    public static IEnumerable<(string Original, DateTime Deleted, string Meta, string Data)> RecycleBinItems(string path)
    {
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var dir = $@"{Path.GetPathRoot(Path.GetFullPath(path))}$Recycle.Bin\{sid}";
        if (!Directory.Exists(dir)) yield break;
        foreach (var i in Directory.EnumerateFiles(dir, "$I*"))
        {
            string original; DateTime deleted;
            try
            {
                var b = File.ReadAllBytes(i);
                var version = BitConverter.ToInt64(b, 0);
                deleted = DateTime.FromFileTime(BitConverter.ToInt64(b, 16));
                original = version >= 2
                    ? Encoding.Unicode.GetString(b, 28, Math.Max(0, (BitConverter.ToInt32(b, 24) - 1) * 2))
                    : Encoding.Unicode.GetString(b, 24, 520).TrimEnd('\0');
            }
            catch { continue; }
            yield return (original, deleted, i, Path.Combine(dir, "$R" + Path.GetFileName(i)[2..]));
        }
    }

    /// <summary>Puts back an item sent to the Recycle Bin (the most recent one with that path).</summary>
    public static void RestoreFromRecycleBin(string original, DateTime since)
    {
        if (File.Exists(original) || Directory.Exists(original))
            throw new IOException(T("Something already exists at the original path; it is not overwritten: {0}", original));
        var c = RecycleBinItems(original)
            .Where(e => e.Original.Equals(original, StringComparison.OrdinalIgnoreCase) && e.Deleted >= since.AddMinutes(-1)
                        && (File.Exists(e.Data) || Directory.Exists(e.Data)))
            .OrderByDescending(e => e.Deleted).FirstOrDefault();
        if (c.Data is null) throw new FileNotFoundException(T("It is not in the Recycle Bin (was it emptied?)"), original);
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        if (Directory.Exists(c.Data)) Directory.Move(c.Data, original); else File.Move(c.Data, original);
        try { File.Delete(c.Meta); } catch { /* Windows cleans up the orphan $I */ }
    }

    // ------------------------------------------------------------------ links
    /// <summary>Deletes ONLY the link (junction or symlink), never its target.</summary>
    public static JsonObject DeleteLink(string path, string target, string tool)
    {
        if (IsProtected(path)) throw new InvalidOperationException(T("Protected path: {0}", path));
        var isDir = Directory.Exists(path) || (new DirectoryInfo(path).Attributes & FileAttributes.Directory) != 0;
        if (isDir) Directory.Delete(path, false); else File.Delete(path);
        return new JsonObject
        {
            ["Id"] = $"LINK-{Hash(path)}-{DateTime.Now:yyyyMMddHHmmssfff}",
            ["Type"] = "Link", ["Original"] = path, ["Target"] = target, ["IsDirectory"] = isDir,
            ["Date"] = DateTime.Now.ToString("o"), ["Tool"] = tool, ["Reason"] = "broken link",
        };
    }

    public static void RecreateLink(JsonObject b)
    {
        var path = b["Original"]!.GetValue<string>();
        var target = b["Target"]!.GetValue<string>();
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException(T("Something already exists at the original path: {0}", path));
        if (b["IsDirectory"]?.GetValue<bool>() == true)
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{path}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
            p.WaitForExit(10_000);
            if (p.ExitCode != 0) throw new IOException(T("mklink failed"));
        }
        else File.CreateSymbolicLink(path, target);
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
