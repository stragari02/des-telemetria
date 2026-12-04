using System.Diagnostics;
using System.Management;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DesTelemetria.Core;

public sealed record RunningProcess(int Pid, string Name, string Relation);
public sealed record QuarantineItem(string Id, string Original, string Sha256, DateTime Date, string Reason, long Size);

/// <summary>Result of a remedy: steps done, errors and backup records (for Saved sessions).</summary>
public sealed class RemedyResult
{
    public List<string> Steps { get; } = new();
    public List<string> Errors { get; } = new();
    public List<JsonObject> Records { get; } = new();
    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// Remedy for malicious files detected by the File analyzer:
///  1. Stop it running: processes that ARE the file or that run it (scripts via wscript, powershell, mshta…).
///  2. Remove it from automatic startup (Run, Startup folder, services, tasks…), with backup.
///  3. One of three actions:
///     · Disinfect: Microsoft Defender applies its remedy (cleans the file if it can; if the whole file is malware, it keeps it in its quarantine).
///     · Quarantine: the file is moved to quarantine/ NEUTRALIZED (XOR-encrypted content, not executable nor openable by mistake), restorable.
///     · Delete: permanent deletion (it does not go to the Recycle Bin, where it would still be executable).
/// It never runs the file.
/// </summary>
public static class Remediation
{
    public const string Tool = "File analyzer";
    public const string Extension = ".quarantine";
    private const byte Key = 0xA5;
    public static string Folder => Path.Combine(Context.Root, "quarantine");

    private static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s.ToLowerInvariant())))[..8];

    // ------------------------------------------------------------------ 1. execution
    /// <summary>Processes whose image is the file, or whose command line includes it (scripts, DLL with rundll32…).</summary>
    public static List<RunningProcess> ProcessesRunningIt(string path)
    {
        var r = new List<RunningProcess>();
        var full = Path.GetFullPath(path);
        var own = Environment.ProcessId;
        try
        {
            using var s = new ManagementObjectSearcher("SELECT ProcessId, Name, ExecutablePath, CommandLine FROM Win32_Process");
            foreach (var o in s.Get())
                using (o)
                {
                    var pid = Convert.ToInt32(o["ProcessId"]);
                    if (pid == own || pid <= 4) continue;
                    var exe = o["ExecutablePath"] as string;
                    var cmd = o["CommandLine"] as string ?? "";
                    if (exe is not null && exe.Equals(full, StringComparison.OrdinalIgnoreCase))
                        r.Add(new(pid, o["Name"] as string ?? "?", T("is the file")));
                    else if (cmd.Contains(full, StringComparison.OrdinalIgnoreCase))
                        r.Add(new(pid, o["Name"] as string ?? "?", T("is running it")));
                }
        }
        catch { }
        return r;
    }

    public static void StopExecution(string path, RemedyResult res)
    {
        // Two passes: killing a process can orphan a child that also runs it.
        for (var pass = 0; pass < 2; pass++)
            foreach (var p in ProcessesRunningIt(path))
            {
                try
                {
                    using var pr = Process.GetProcessById(p.Pid);
                    pr.Kill(entireProcessTree: true);
                    pr.WaitForExit(5000);
                    res.Steps.Add(T("Stopped: {0} (PID {1}), which {2}", p.Name, p.Pid, p.Relation));
                }
                catch (ArgumentException) { /* already exited */ }
                catch (Exception ex) { if (pass == 1) res.Errors.Add(T("Could not stop {0} (PID {1}): {2}", p.Name, p.Pid, ex.Message)); }
            }
    }

    // ------------------------------------------------------------------ 2. automatic startup
    public static List<PersistenceEntry> StartupsUsingIt(string path, List<PersistenceEntry>? inventory = null)
    {
        var full = Path.GetFullPath(path);
        return (inventory ?? Persistence.Analyze())
            .Where(e => (e.Path is not null && e.Path.Equals(full, StringComparison.OrdinalIgnoreCase))
                        || e.Command.Contains(full, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static void RemoveStartups(IEnumerable<PersistenceEntry> entries, RemedyResult res)
    {
        var engine = new Engine();
        foreach (var e in entries)
        {
            if (e.Action is null) { res.Errors.Add(T("«{0}» ({1}) cannot be removed automatically: review it in Persistence.", e.Name, T(e.Kind))); continue; }
            try
            {
                var b = engine.Apply(e.Action);
                b["Tool"] = Tool;
                res.Records.Add(b);
                res.Steps.Add(T("Removed from automatic startup: {0} «{1}»", T(e.Kind), e.Name));
            }
            catch (Exception ex) { res.Errors.Add(T("Could not remove «{0}» from startup: {1}", e.Name, ex.Message)); }
        }
    }

    // ------------------------------------------------------------------ 3a. disinfect (Defender)
    public static string? DefenderPath()
    {
        var mp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        return File.Exists(mp) ? mp : null;
    }

    private static (int Code, string Output) Scan(string path, bool remediate)
    {
        var mp = DefenderPath() ?? throw new InvalidOperationException(T("Microsoft Defender is not available on this computer."));
        var psi = new ProcessStartInfo(mp, $"-Scan -ScanType 3 -File \"{path}\"" + (remediate ? "" : " -DisableRemediation"))
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        using var pr = Process.Start(psi)!;
        var output = pr.StandardOutput.ReadToEndAsync();
        _ = pr.StandardError.ReadToEndAsync();
        if (!pr.WaitForExit(300_000)) { try { pr.Kill(); } catch { } throw new TimeoutException(T("Defender did not finish in 5 minutes.")); }
        return (pr.ExitCode, output.Result);
    }

    public static string? Threat(string output) =>
        Regex.Match(output, @"Threat\s*:\s*(.+)") is { Success: true } m ? m.Groups[1].Value.Trim() : null;

    /// <summary>
    /// State of Defender's most recent detection for the file (MSFT_MpThreatDetection.ThreatStatusID):
    /// 1 detected (pending), 2 cleaned, 3 quarantined, 4 removed, 6 blocked, ≥ 100 the action failed. null = no detection.
    /// </summary>
    public static int? DefenderState(string path, DateTime since)
    {
        try
        {
            var key = "file:_" + Path.GetFullPath(path);
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender", "SELECT ThreatStatusID, Resources, LastThreatStatusChangeTime FROM MSFT_MpThreatDetection");
            int? state = null; var when = DateTime.MinValue;
            foreach (var o in s.Get())
                using (o)
                {
                    if (o["Resources"] is not string[] res || !res.Any(r => r.Equals(key, StringComparison.OrdinalIgnoreCase))) continue;
                    var t = o["LastThreatStatusChangeTime"] is string ts ? ManagementDateTimeConverter.ToDateTime(ts) : DateTime.MinValue;
                    if (t >= since.AddSeconds(-5) && t >= when) { when = t; state = Convert.ToInt32(o["ThreatStatusID"]); }
                }
            return state;
        }
        catch { return null; }
    }

    public static void Disinfect(string path, RemedyResult res)
    {
        var sha = Sha(path);
        var start = DateTime.Now;
        var (code, output) = Scan(path, remediate: true);
        var threat = Threat(output);
        var named = threat is null ? "" : $" ({threat})";
        // MpCmdRun returns 0 even when it finds something while remediating: look at «found N threats».
        var found = Regex.Match(output, @"found (\d+) threat", RegexOptions.IgnoreCase) is { Success: true } mf ? int.Parse(mf.Groups[1].Value) : code == 2 ? 1 : 0;
        if (found == 0) { res.Steps.Add(T("Defender detects no threat in the file: there was nothing to disinfect.")); return; }

        // The remedy is applied by the Defender service IN THE BACKGROUND (it usually takes 10 to 60 s).
        int? state = null;
        for (var i = 0; i < 90 && File.Exists(path); i++)
        {
            state = DefenderState(path, start);
            if (state is 2 or >= 100) break;
            Thread.Sleep(1000);
        }
        if (state is >= 100)
        {
            res.Errors.Add(T("Defender detected the threat{0} but could not handle it (state {1}). Use Delete or run the app as administrator.", named, state));
            return;
        }
        if (!File.Exists(path))
        {
            res.Steps.Add(T("Defender removed the file{0}: it had no clean part to recover, so it kept it in ITS quarantine. If it were a false positive, it can be recovered in Windows Security › Virus protection › Protection history.", named));
            res.Records.Add(Record("Defender", path, sha, threat is null ? "removed by Defender" : $"removed by Defender: {threat}"));
            return;
        }
        var (after, output2) = Scan(path, remediate: false);
        if (after == 0)
        {
            res.Steps.Add(T("Disinfected by Defender{0}: the file is still in place and no longer contains the threat.", named));
            res.Records.Add(Record("Defender", path, sha, threat is null ? "disinfected by Defender" : $"disinfected by Defender: {threat}"));
        }
        else res.Errors.Add(T("Defender detected the threat ({0}) but has not removed it in 90 s", Threat(output2) ?? threat ?? T("unnamed"))
                             + (state == 1 ? T(" (it is still pending action: Defender may be asking for your confirmation in Windows Security)") : "")
                             + T(". Use Delete, or review it in Windows Security › Virus protection."));
    }

    // ------------------------------------------------------------------ 3b. own quarantine
    public static void Quarantine(string path, string reason, RemedyResult res)
    {
        if (SafeFiles.IsProtected(path) && !Path.GetFullPath(path).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("Protected system file: use Disinfect (Defender)."));
        byte[] data;
        try { data = File.ReadAllBytes(path); }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 225 or 226)   // ERROR_VIRUS_INFECTED / ERROR_VIRUS_DELETED
        { throw new IOException(T("Defender already blocks this file and does not let it be read: use Disinfect so Defender removes it."), ex); }
        string? zone = null;
        try { zone = File.ReadAllText(path + ":Zone.Identifier"); } catch { }
        var sha = Convert.ToHexString(SHA256.HashData(data));
        var id = $"QUAR-{Hash(path)}-{DateTime.Now:yyyyMMddHHmmssfff}";
        Directory.CreateDirectory(Folder);
        var target = Path.Combine(Folder, id + Extension);
        for (var i = 0; i < data.Length; i++) data[i] ^= Key;   // neutralized: not executable, no program opens it
        File.WriteAllBytes(target, data);
        var b = new JsonObject
        {
            ["Id"] = id, ["Type"] = "Quarantine", ["Original"] = Path.GetFullPath(path), ["File"] = target, ["Sha256"] = sha,
            ["Size"] = data.LongLength, ["Zone"] = zone, ["Date"] = DateTime.Now.ToString("o"), ["Tool"] = Tool, ["Reason"] = reason,
        };
        File.WriteAllText(Path.Combine(Folder, id + ".json"), b.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        try { DeleteWithRetries(path); }
        catch { File.Delete(target); File.Delete(Path.Combine(Folder, id + ".json")); throw; }
        res.Records.Add(b);
        res.Steps.Add(T("In quarantine (neutralized): {0} → {1}", Path.GetFileName(path), $"quarantine\\{id}{Extension}"));
    }

    private static string? Str(JsonObject b, params string[] keys) =>
        keys.Select(k => b[k]?.GetValue<string>()).FirstOrDefault(v => v is not null);

    public static void RestoreQuarantine(JsonObject b)
    {
        var original = b["Original"]!.GetValue<string>();
        var file = Str(b, "File", "Archivo")!;
        if (!File.Exists(file))
        {
            // Record written before the migration: the file now lives in quarantine/ with the new extension
            var moved = Path.Combine(Folder, Path.GetFileNameWithoutExtension(file) + Extension);
            if (File.Exists(moved)) file = moved;
        }
        if (File.Exists(original) || Directory.Exists(original)) throw new IOException(T("Something already exists at the original path; it is not overwritten: {0}", original));
        if (!File.Exists(file)) throw new FileNotFoundException(T("The quarantine file no longer exists"), file);
        var data = File.ReadAllBytes(file);
        for (var i = 0; i < data.Length; i++) data[i] ^= Key;
        if (b["Sha256"]?.GetValue<string>() is { Length: 64 } sha && Convert.ToHexString(SHA256.HashData(data)) != sha)
            throw new InvalidDataException(T("The quarantine file is damaged (the SHA-256 does not match)."));
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        File.WriteAllBytes(original, data);
        // The «downloaded from the Internet» mark is kept: Windows will still warn before opening it.
        if (Str(b, "Zone", "Zona") is { Length: > 0 } zone) try { File.WriteAllText(original + ":Zone.Identifier", zone); } catch { }
        File.Delete(file);
        try { File.Delete(Path.ChangeExtension(file, ".json")); } catch { }
    }

    public static List<QuarantineItem> ListQuarantine()
    {
        var r = new List<QuarantineItem>();
        if (!Directory.Exists(Folder)) return r;
        foreach (var j in Directory.EnumerateFiles(Folder, "QUAR-*.json"))
            try
            {
                var b = JsonNode.Parse(File.ReadAllText(j))!.AsObject();
                if (!File.Exists(Str(b, "File", "Archivo"))) continue;
                r.Add(new(b["Id"]!.GetValue<string>(), b["Original"]!.GetValue<string>(), b["Sha256"]?.GetValue<string>() ?? "",
                          DateTime.TryParse(Str(b, "Date", "Fecha"), System.Globalization.CultureInfo.CurrentCulture, System.Globalization.DateTimeStyles.None, out var f) ? f : File.GetCreationTime(j), Str(b, "Reason", "Motivo") ?? "",
                          (b["Size"] ?? b["Tamano"])?.GetValue<long>() ?? 0));
            }
            catch { }
        return r.OrderByDescending(x => x.Date).ToList();
    }

    public static JsonObject? QuarantineRecord(string id)
    {
        var j = Path.Combine(Folder, id + ".json");
        return File.Exists(j) ? JsonNode.Parse(File.ReadAllText(j))!.AsObject() : null;
    }

    /// <summary>Permanently deletes an item from the quarantine.</summary>
    public static void EmptyItem(string id)
    {
        foreach (var ext in new[] { Extension, ".json" })
        {
            var f = Path.Combine(Folder, id + ext);
            if (File.Exists(f)) File.Delete(f);
        }
    }

    // ------------------------------------------------------------------ 3c. delete
    public static void Delete(string path, string reason, RemedyResult res)
    {
        if (SafeFiles.IsProtected(path) && !Path.GetFullPath(path).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("Protected system file: use Disinfect (Defender)."));
        var sha = Sha(path);
        DeleteWithRetries(path);
        res.Records.Add(Record("Deleted", path, sha, reason));
        res.Steps.Add(T("Permanently deleted: {0}", Path.GetFileName(path)));
    }

    // ------------------------------------------------------------------ utilities
    private static JsonObject Record(string type, string path, string sha, string reason) => new()
    {
        ["Id"] = $"{(type == "Deleted" ? "DEL" : "AV")}-{Hash(path)}-{DateTime.Now:yyyyMMddHHmmssfff}", ["Type"] = type,
        ["Original"] = Path.GetFullPath(path), ["Sha256"] = sha, ["Date"] = DateTime.Now.ToString("o"), ["Tool"] = Tool, ["Reason"] = reason,
    };

    private static string Sha(string path)
    {
        try { using var s = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(s)); } catch { return ""; }
    }

    private static void DeleteWithRetries(string path)
    {
        File.SetAttributes(path, FileAttributes.Normal);   // removes «read-only», «hidden», «system»
        for (var i = 0; ; i++)
        {
            try { File.Delete(path); return; }
            catch (Exception) when (i < 6) { Thread.Sleep(500); }   // a process just stopped may take a while to release it
        }
    }
}
