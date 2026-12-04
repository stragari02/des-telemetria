using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesTelemetria.Core;

public sealed class AnalyzedFile
{
    public string Path { get; init; } = "";
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public string Sha256 { get; set; } = "";
    public SignatureResult? SignatureResult { get; set; }
    public string Signature => SignatureResult?.Text ?? "—";
    public string? Source { get; set; }          // download URL (Mark of the Web)
    public int? Zone { get; set; }               // 3 = Internet
    public string? Target { get; set; }          // target of .lnk shortcuts
    public FindingLevel Level { get; set; }
    public List<string> Reasons { get; } = new();
    public string Defender { get; set; } = "";   // result of the on-demand scan
}

public sealed record FilesSummary(DateTime Date, int Total, int Suspicious, int Critical);

/// <summary>
/// File analyzer (ClamAV/YARA style, defensive): finds executables and scripts in risky folders,
/// computes hashes, checks signatures, reads the download origin and applies heuristics. It can ask Defender for an on-demand scan.
/// </summary>
public static class FileAnalyzer
{
    public static readonly string[] Extensions =
    {
        ".exe", ".dll", ".scr", ".msi", ".msix", ".com", ".pif", ".cpl", ".sys", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".hta", ".lnk", ".jar", ".iso", ".img", ".vhd", ".docm", ".xlsm", ".pptm", ".one", ".url"
    };

    private static readonly string[] Documents = { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".jpg", ".png", ".txt", ".mp4", ".mp3", ".zip", ".rar" };
    private static readonly string[] Scripts = { ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".hta" };

    public static Dictionary<string, string> DefaultFolders()
    {
        var up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new()
        {
            [T("Downloads")] = System.IO.Path.Combine(up, "Downloads"),
            [T("Desktop")] = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            [T("User Temp")] = System.IO.Path.GetTempPath(),
            [T("Startup (user)")] = Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            [T("Startup (all)")] = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            [T("AppData\\Roaming (root)")] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            [T("Public")] = System.IO.Path.Combine(System.IO.Path.GetPathRoot(up)!, "Users", "Public"),
        };
    }

    public static List<AnalyzedFile> Analyze(IEnumerable<string> folders, IProgress<(int, string)>? p = null, int max = 4000)
    {
        var files = new List<string>();
        foreach (var c in folders.Where(Directory.Exists))
        {
            // AppData\Roaming: only the root and one level (loose executables should not live there)
            var depth = c.EndsWith("Roaming", StringComparison.OrdinalIgnoreCase) ? 1 : 4;
            try
            {
                files.AddRange(Directory.EnumerateFiles(c, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = depth, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
                }).Where(f => Extensions.Contains(System.IO.Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).Take(max));
            }
            catch { }
        }
        files = files.Distinct(StringComparer.OrdinalIgnoreCase).Take(max).ToList();

        var res = new List<AnalyzedFile>();
        var done = 0;
        foreach (var f in files)
        {
            done++;
            if (done % 10 == 0) p?.Report((done * 100 / Math.Max(1, files.Count), T("Analyzing {0}/{1}: {2}", done, files.Count, System.IO.Path.GetFileName(f))));
            try { res.Add(AnalyzeOne(f)); } catch { }
        }
        res = res.OrderByDescending(a => a.Level).ThenByDescending(a => a.Modified).ToList();
        Save(new FilesSummary(DateTime.Now, res.Count, res.Count(a => a.Level >= FindingLevel.Warning), res.Count(a => a.Level == FindingLevel.Critical)));
        return res;
    }

    public static AnalyzedFile AnalyzeOne(string f)
    {
        var fi = new FileInfo(f);
        var a = new AnalyzedFile { Path = f, Size = fi.Length, Modified = fi.LastWriteTime };
        var ext = fi.Extension.ToLowerInvariant();
        var name = fi.Name;
        var isPe = ext is ".exe" or ".dll" or ".scr" or ".sys" or ".cpl" or ".com" or ".pif" or ".msi";

        // Hash (up to 200 MB)
        if (fi.Length <= 200L * 1024 * 1024)
            try { using var s = File.OpenRead(f); a.Sha256 = Convert.ToHexString(SHA256.HashData(s)); } catch { }

        // Download origin (Mark of the Web)
        try
        {
            var zi = File.ReadAllText(f + ":Zone.Identifier");
            if (Regex.Match(zi, @"ZoneId=(\d)") is { Success: true } z) a.Zone = int.Parse(z.Groups[1].Value);
            a.Source = Regex.Match(zi, @"HostUrl=(.+)").Groups[1].Value.Trim() is { Length: > 0 } h ? h
                     : Regex.Match(zi, @"ReferrerUrl=(.+)").Groups[1].Value.Trim() is { Length: > 0 } rf ? rf : null;
        }
        catch { }

        // Signature
        var unsigned = false;
        if (isPe || ext is ".ps1" or ".vbs" or ".js" or ".msix")
        {
            var sig = a.SignatureResult = Processes.Signature(f);
            unsigned = sig.Kind == SignatureKind.Unsigned;
            if (sig.Kind is SignatureKind.Tampered or SignatureKind.Invalid) { a.Reasons.Add(T("Invalid digital signature (file tampered)")); Raise(a, FindingLevel.Critical); }
            else if (isPe && unsigned) { a.Reasons.Add(T("Executable without a digital signature")); Raise(a, FindingLevel.Warning); }
        }

        // Heuristics
        var parts = name.Split('.');
        if (parts.Length >= 3 && Documents.Contains("." + parts[^2].ToLowerInvariant()))
        { a.Reasons.Add(T("Double extension \".{0}.{1}\": it poses as a document", parts[^2], parts[^1])); Raise(a, FindingLevel.Critical); }
        if (name.Contains('‮')) { a.Reasons.Add(T("Name with a right-to-left override character (RLO) to hide the real extension")); Raise(a, FindingLevel.Critical); }
        if (Regex.IsMatch(name, @"\s{5,}\.\w+$")) { a.Reasons.Add(T("Many spaces before the extension to hide it")); Raise(a, FindingLevel.Critical); }
        if (fi.Attributes.HasFlag(FileAttributes.Hidden) && (isPe || Scripts.Contains(ext))) { a.Reasons.Add(T("Hidden executable or script")); Raise(a, FindingLevel.Warning); }
        if (Scripts.Contains(ext) && f.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase)) { a.Reasons.Add(T("Script in a temporary folder")); Raise(a, FindingLevel.Warning); }
        if (ext is ".hta" or ".vbe" or ".jse" or ".wsf" or ".scr" or ".pif") { a.Reasons.Add(T("File type widely used by malware ({0})", ext)); Raise(a, FindingLevel.Warning); }
        if (ext is ".iso" or ".img" or ".vhd" or ".one") { a.Reasons.Add(T("Container used to bypass download warnings")); Raise(a, FindingLevel.Warning); }
        if (ext is ".docm" or ".xlsm" or ".pptm") { a.Reasons.Add(T("Office document with macros")); Raise(a, FindingLevel.Warning); }
        if (a.Zone == 3 && isPe && unsigned) { a.Reasons.Add(T("Downloaded from the Internet and unsigned")); Raise(a, FindingLevel.Warning); }
        if (f.Contains(@"\Startup\", StringComparison.OrdinalIgnoreCase) && (isPe || Scripts.Contains(ext))) { a.Reasons.Add(T("Runs at sign-in (Startup folder)")); Raise(a, FindingLevel.Warning); }

        // Shortcuts that launch interpreters
        if (ext == ".lnk")
        {
            try
            {
                dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                dynamic lnk = sh.CreateShortcut(f);
                a.Target = $"{lnk.TargetPath} {lnk.Arguments}".Trim();
                if (Regex.IsMatch(a.Target, @"(powershell|pwsh|cmd\.exe|mshta|wscript|cscript|rundll32|regsvr32|certutil|bitsadmin)", RegexOptions.IgnoreCase)
                    && Regex.IsMatch(a.Target, @"(-enc|-e |http|downloadstring|iex|frombase64|\.hta|javascript:|/c )", RegexOptions.IgnoreCase))
                { a.Reasons.Add(T("Shortcut that launches an interpreter with commands (typical of phishing)")); Raise(a, FindingLevel.Critical); }
            }
            catch { }
        }
        return a;
    }

    private static void Raise(AnalyzedFile a, FindingLevel n) { if (n > a.Level) a.Level = n; }

    // ------------------------------------------------------------------ on-demand Defender
    /// <summary>Scans a file with Microsoft Defender without removing anything (-DisableRemediation).</summary>
    public static string ScanWithDefender(string path)
    {
        var mp = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        if (!File.Exists(mp)) return T("Defender not available");
        var psi = new ProcessStartInfo(mp, $"-Scan -ScanType 3 -File \"{path}\" -DisableRemediation")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        using var pr = Process.Start(psi)!;
        var output = pr.StandardOutput.ReadToEnd();
        pr.WaitForExit(180_000);
        return pr.ExitCode switch
        {
            0 => T("Defender: clean"),
            2 => T("Defender: THREAT DETECTED") + (Regex.Match(output, @"Threat\s*:\s*(.+)") is { Success: true } m ? $" ({m.Groups[1].Value.Trim()})" : ""),
            _ => T("Defender: could not scan (code {0})", pr.ExitCode)
        };
    }

    // ------------------------------------------------------------------ saved summary
    private static string SummaryPath => System.IO.Path.Combine(DesTelemetria.Context.Data, "files.json");
    private static void Save(FilesSummary r)
    {
        Directory.CreateDirectory(DesTelemetria.Context.Data);
        File.WriteAllText(SummaryPath, JsonSerializer.Serialize(r));
    }
    public static FilesSummary? ReadSummary()
    {
        try { return File.Exists(SummaryPath) ? JsonSerializer.Deserialize<FilesSummary>(File.ReadAllText(SummaryPath)) : null; } catch { return null; }
    }
}
