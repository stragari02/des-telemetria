using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using static DesTelemetria.Core.Native;

namespace DesTelemetria.Core;

/// <summary>Dynamic data of a process taken from NtQuerySystemInformation (the kernel's full list).</summary>
public sealed class Sample
{
    public int Pid, Ppid, Threads, Handles, Session, Priority;
    public string Name = "";
    public long Created, CpuTime, PrivateWs, WorkingSet, PeakWs, PrivateBytes, Virtual, Reads, Writes;
    public uint PageFaults;
    public (int, long) Key => (Pid, Created);
}

/// <summary>Static data (does not change while the process lives).</summary>
public sealed class ProcessInfo
{
    public string? Path, User, Integrity, Company, Description, Version, CommandLine;
    public bool Protected, Is32Bit, AccessDenied, Kernel;
}

public sealed record Connection(string Protocol, string Local, string Remote, string State, int Pid, IPAddress? RemoteIp);
public sealed record Module(string Name, string Path, long Size, string? Company);

public enum SignatureKind { Signed, Catalog, Unsigned, Expired, UntrustedRoot, Tampered, Invalid, Inaccessible }

/// <summary>Result of an Authenticode check. <see cref="Text"/> is in the current language.</summary>
public sealed record SignatureResult(SignatureKind Kind, string? Signer = null, int Code = 0)
{
    /// <summary>Unsigned, tampered or invalid: worth a warning.</summary>
    public bool IsBad => Kind is SignatureKind.Unsigned or SignatureKind.Tampered or SignatureKind.Invalid;
    public bool IsSigned => Kind is SignatureKind.Signed or SignatureKind.Catalog;

    public string Text => Kind switch
    {
        SignatureKind.Signed => T("Signed: {0}", Signer),
        SignatureKind.Catalog => T("Signed (Windows catalog)"),
        SignatureKind.Unsigned => T("Unsigned"),
        SignatureKind.Expired => T("Expired signature: {0}", Signer),
        SignatureKind.UntrustedRoot => T("Signature with an untrusted root"),
        SignatureKind.Tampered => T("INVALID signature (file tampered)"),
        SignatureKind.Inaccessible => T("File not accessible"),
        _ => T("Invalid signature (0x{0:X8})", Code)
    };

    public override string ToString() => Text;
}

public static class Processes
{
    private static readonly string[] KernelNames = { "System Idle Process", "System", "Registry", "Memory Compression", "Secure System", "Interrupts", "LsaIso.exe" };

    // ------------------------------------------------------------------ full sampling
    public static List<Sample> TakeSamples()
    {
        int size = 1 << 20;
        while (true)
        {
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                var st = NtQuerySystemInformation(SystemProcessInformation, buf, size, out var needed);
                if (st == STATUS_INFO_LENGTH_MISMATCH) { size = Math.Max(size * 2, needed + 65536); continue; }
                if (st != 0) throw new InvalidOperationException($"NtQuerySystemInformation: 0x{st:X8}");
                return Parse(buf);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    // SYSTEM_PROCESS_INFORMATION offsets on x64.
    private static List<Sample> Parse(IntPtr buf)
    {
        var res = new List<Sample>(400);
        long off = 0;
        while (true)
        {
            var p = buf + (nint)off;
            var m = new Sample
            {
                Threads = Marshal.ReadInt32(p, 4),
                PrivateWs = Marshal.ReadInt64(p, 8),
                Created = Marshal.ReadInt64(p, 32),
                CpuTime = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48),
                Priority = Marshal.ReadInt32(p, 72),
                Pid = (int)Marshal.ReadInt64(p, 80),
                Ppid = (int)Marshal.ReadInt64(p, 88),
                Handles = Marshal.ReadInt32(p, 96),
                Session = Marshal.ReadInt32(p, 100),
                Virtual = Marshal.ReadInt64(p, 120),
                PageFaults = (uint)Marshal.ReadInt32(p, 128),
                PeakWs = Marshal.ReadInt64(p, 136),
                WorkingSet = Marshal.ReadInt64(p, 144),
                PrivateBytes = Marshal.ReadInt64(p, 184),
                Reads = Marshal.ReadInt64(p, 232),
                Writes = Marshal.ReadInt64(p, 240),
            };
            var len = (ushort)Marshal.ReadInt16(p, 56);
            var ptr = Marshal.ReadIntPtr(p, 64);
            m.Name = m.Pid == 0 ? "System Idle Process" : ptr == IntPtr.Zero ? "?" : Marshal.PtrToStringUni(ptr, len / 2);
            res.Add(m);
            var next = Marshal.ReadInt32(p, 0);
            if (next == 0) break;
            off += next;
        }
        return res;
    }

    public static (double Cpu, ulong RamUsed, ulong RamTotal) SystemUsage(ref (long idle, long kernel, long user) previous)
    {
        GetSystemTimes(out var idle, out var kernel, out var user);
        double cpu = 0;
        var dTot = (kernel - previous.kernel) + (user - previous.user);
        if (previous.kernel != 0 && dTot > 0) cpu = Math.Clamp(100.0 * (1 - (double)(idle - previous.idle) / dTot), 0, 100);
        previous = (idle, kernel, user);
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref ms);
        return (cpu, ms.ullTotalPhys - ms.ullAvailPhys, ms.ullTotalPhys);
    }

    // ------------------------------------------------------------------ static information
    private static readonly ConcurrentDictionary<string, string> UserCache = new();
    private static readonly ConcurrentDictionary<string, (string?, string?, string?)> VersionCache = new(StringComparer.OrdinalIgnoreCase);

    public static ProcessInfo Info(int pid, string name, bool withCommandLine = false)
    {
        var info = new ProcessInfo();
        if (pid <= 4 || KernelNames.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            info.Kernel = true;
            info.User = "SYSTEM";
            info.Path = pid == 4 || name == "System" ? System.IO.Path.Combine(Environment.SystemDirectory, "ntoskrnl.exe") : null;
            info.Description = T("Windows kernel process");
            info.Company = "Microsoft Corporation";
            return info;
        }
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) { info.AccessDenied = true; return info; }
        try
        {
            var sb = new char[32768]; var n = sb.Length;
            if (QueryFullProcessImageName(h, 0, sb, ref n)) info.Path = new string(sb, 0, n);
            if (IsWow64Process(h, out var w)) info.Is32Bit = w;
            info.Protected = ReadByte(h, ProcessProtectionInformation) is > 0;
            (info.User, info.Integrity) = Token(h);
            if (withCommandLine) info.CommandLine = CommandLine(h);
        }
        finally { CloseHandle(h); }

        if (info.Path is not null)
            (info.Company, info.Description, info.Version) = VersionCache.GetOrAdd(info.Path, r =>
            {
                try { var v = FileVersionInfo.GetVersionInfo(r); return (Clean(v.CompanyName), Clean(v.FileDescription), Clean(v.FileVersion)); }
                catch { return (null, null, null); }
            });
        return info;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static int? ReadByte(IntPtr h, int infoClass)
    {
        var b = Marshal.AllocHGlobal(8);
        try { return NtQueryInformationProcess(h, infoClass, b, 1, out _) == 0 ? Marshal.ReadByte(b) : null; }
        finally { Marshal.FreeHGlobal(b); }
    }

    private static string? CommandLine(IntPtr h)
    {
        NtQueryInformationProcess(h, ProcessCommandLineInformation, IntPtr.Zero, 0, out var len);
        if (len <= 0) return null;
        var b = Marshal.AllocHGlobal(len);
        try
        {
            if (NtQueryInformationProcess(h, ProcessCommandLineInformation, b, len, out _) != 0) return null;
            var l = (ushort)Marshal.ReadInt16(b, 0);
            var p = Marshal.ReadIntPtr(b, 8);
            return p == IntPtr.Zero ? null : Marshal.PtrToStringUni(p, l / 2);
        }
        finally { Marshal.FreeHGlobal(b); }
    }

    private static (string?, string?) Token(IntPtr h)
    {
        if (!OpenProcessToken(h, TOKEN_QUERY, out var tok)) return (null, null);
        try
        {
            string? user = null, integrity = null;
            var buf = Marshal.AllocHGlobal(512);
            try
            {
                if (GetTokenInformation(tok, TokenUser, buf, 512, out _))
                {
                    var sid = new SecurityIdentifier(Marshal.ReadIntPtr(buf));
                    user = UserCache.GetOrAdd(sid.Value, _ =>
                    {
                        try { return sid.Translate(typeof(NTAccount)).Value; } catch { return sid.Value; }
                    });
                }
                if (GetTokenInformation(tok, TokenIntegrityLevel, buf, 512, out _))
                {
                    var psid = Marshal.ReadIntPtr(buf);
                    var cnt = Marshal.ReadByte(GetSidSubAuthorityCount(psid));
                    var rid = (uint)Marshal.ReadInt32(GetSidSubAuthority(psid, (uint)(cnt - 1)));
                    integrity = rid switch
                    {
                        < 0x1000 => T("Untrusted"),
                        < 0x2000 => T("Low"),
                        < 0x3000 => T("Medium"),
                        < 0x4000 => T("High (elevated)"),
                        < 0x5000 => T("System"),
                        _ => T("Protected process")
                    };
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return (user, integrity);
        }
        finally { CloseHandle(tok); }
    }

    // ------------------------------------------------------------------ digital signature
    private static readonly ConcurrentDictionary<string, SignatureResult> SignatureCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool CachedSignature(string path, out SignatureResult signature) => SignatureCache.TryGetValue(path, out signature!);

    /// <summary>Checks the Authenticode signature (embedded or by Windows catalog) without going to the Internet.</summary>
    public static SignatureResult Signature(string path) => SignatureCache.GetOrAdd(path, VerifySignature);

    private static SignatureResult VerifySignature(string path)
    {
        if (!File.Exists(path)) return new(SignatureKind.Inaccessible);
        var fi = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        Marshal.StructureToPtr(fi, pFile, false);
        var wd = new WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
            dwUIChoice = 2,           // WTD_UI_NONE
            fdwRevocationChecks = 0,  // WTD_REVOKE_NONE
            dwUnionChoice = 1,        // WTD_CHOICE_FILE
            pFile = pFile,
            dwStateAction = 1,        // WTD_STATEACTION_VERIFY
            dwProvFlags = 0x1000 | 0x80, // WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE
        };
        var action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
        int r;
        try
        {
            r = WinVerifyTrust(IntPtr.Zero, ref action, ref wd);
            wd.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref action, ref wd);
        }
        finally { Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile); Marshal.FreeHGlobal(pFile); }

        if (r == 0) return new(SignatureKind.Signed, Signer(path));
        if (r == unchecked((int)0x800B0100)) // TRUST_E_NOSIGNATURE
            return new(InCatalog(path) ? SignatureKind.Catalog : SignatureKind.Unsigned);
        return r switch
        {
            unchecked((int)0x800B0101) => new(SignatureKind.Expired, Signer(path)),
            unchecked((int)0x800B0109) => new(SignatureKind.UntrustedRoot),
            unchecked((int)0x80096010) => new(SignatureKind.Tampered),
            _ => new(SignatureKind.Invalid, null, r)
        };
    }

    private static string Signer(string path)
    {
        try
        {
#pragma warning disable SYSLIB0057
            var c = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            var cn = c.Subject.Split(',').Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith("CN=", StringComparison.Ordinal));
            return cn is null ? c.Subject : cn[3..].Trim('"');
        }
        catch { return "?"; }
    }

    private static bool InCatalog(string path)
    {
        if (!CryptCATAdminAcquireContext2(out var admin, IntPtr.Zero, "SHA256", IntPtr.Zero, 0)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var h = fs.SafeFileHandle.DangerousGetHandle();
            int cb = 0;
            CryptCATAdminCalcHashFromFileHandle2(admin, h, ref cb, null, 0);
            if (cb <= 0) return false;
            var hash = new byte[cb];
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, h, ref cb, hash, 0)) return false;
            var cat = CryptCATAdminEnumCatalogFromHash(admin, hash, cb, 0, IntPtr.Zero);
            if (cat == IntPtr.Zero) return false;
            CryptCATAdminReleaseCatalogContext(admin, cat, 0);
            return true;
        }
        catch { return false; }
        finally { CryptCATAdminReleaseContext(admin, 0); }
    }

    // ------------------------------------------------------------------ modules in memory
    public static List<Module> Modules(int pid, out string? error)
    {
        error = null;
        var res = new List<Module>();
        var h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero)
        {
            error = Marshal.GetLastWin32Error() == 5
                ? (App.IsAdmin ? T("Windows does not allow reading the memory of this process (protected).") : T("Access denied: open the app as administrator."))
                : T("Could not open the process.");
            return res;
        }
        try
        {
            var mods = new IntPtr[2048];
            if (!EnumProcessModulesEx(h, mods, mods.Length * IntPtr.Size, out var needed, 0x03 /*LIST_MODULES_ALL*/))
            {
                error = T("Could not list the modules (protected or terminating process).");
                return res;
            }
            var n = Math.Min(needed / IntPtr.Size, mods.Length);
            var name = new char[1024];
            for (var i = 0; i < n; i++)
            {
                var l = GetModuleFileNameEx(h, mods[i], name, name.Length);
                if (l <= 0) continue;
                var path = new string(name, 0, l);
                GetModuleInformation(h, mods[i], out var mi, Marshal.SizeOf<MODULEINFO>());
                var company = VersionCache.GetOrAdd(path, r =>
                {
                    try { var v = FileVersionInfo.GetVersionInfo(r); return (Clean(v.CompanyName), Clean(v.FileDescription), Clean(v.FileVersion)); }
                    catch { return (null, null, null); }
                }).Item1;
                res.Add(new Module(System.IO.Path.GetFileName(path), path, mi.SizeOfImage, company));
            }
        }
        finally { CloseHandle(h); }
        return res;
    }

    // ------------------------------------------------------------------ network connections
    private static readonly string[] TcpStates = { "", "CLOSED", "LISTEN", "SYN_SENT", "SYN_RCVD", "ESTABLISHED", "FIN_WAIT1", "FIN_WAIT2", "CLOSE_WAIT", "CLOSING", "LAST_ACK", "TIME_WAIT", "DELETE_TCB" };

    public static List<Connection> Connections()
    {
        var res = new List<Connection>();
        ReadTable(true, 2, res); ReadTable(true, 23, res);
        ReadTable(false, 2, res); ReadTable(false, 23, res);
        return res;
    }

    private static void ReadTable(bool tcp, int af, List<Connection> res)
    {
        var size = 0;
        _ = tcp ? GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, 5, 0) : GetExtendedUdpTable(IntPtr.Zero, ref size, false, af, 1, 0);
        if (size <= 0) return;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            var r = tcp ? GetExtendedTcpTable(buf, ref size, false, af, 5, 0) : GetExtendedUdpTable(buf, ref size, false, af, 1, 0);
            if (r != 0) return;
            var n = Marshal.ReadInt32(buf);
            var v6 = af == 23;
            var rowSize = tcp ? (v6 ? 56 : 24) : (v6 ? 28 : 12);
            for (var i = 0; i < n; i++)
            {
                var p = buf + 4 + i * rowSize;
                if (tcp && !v6)
                {
                    var st = Marshal.ReadInt32(p, 0);
                    var rem = new IPAddress((uint)Marshal.ReadInt32(p, 12));
                    res.Add(new("TCP", $"{new IPAddress((uint)Marshal.ReadInt32(p, 4))}:{Port(p, 8)}", st == 2 ? "" : $"{rem}:{Port(p, 16)}",
                        State(st), Marshal.ReadInt32(p, 20), st == 2 ? null : rem));
                }
                else if (tcp)
                {
                    var rem = new IPAddress(ReadBytes(p + 24, 16));
                    var st = Marshal.ReadInt32(p, 48);
                    res.Add(new("TCPv6", $"[{new IPAddress(ReadBytes(p, 16))}]:{Port(p, 20)}", st == 2 ? "" : $"[{rem}]:{Port(p, 44)}",
                        State(st), Marshal.ReadInt32(p, 52), st == 2 ? null : rem));
                }
                else if (!v6)
                    res.Add(new("UDP", $"{new IPAddress((uint)Marshal.ReadInt32(p, 0))}:{Port(p, 4)}", "", "", Marshal.ReadInt32(p, 8), null));
                else
                    res.Add(new("UDPv6", $"[{new IPAddress(ReadBytes(p, 16))}]:{Port(p, 20)}", "", "", Marshal.ReadInt32(p, 24), null));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static string State(int st) => st >= 0 && st < TcpStates.Length ? TcpStates[st] : st.ToString();
    private static int Port(IntPtr p, int off) { var v = Marshal.ReadInt32(p, off); return ((v & 0xFF) << 8) | ((v >> 8) & 0xFF); }
    private static byte[] ReadBytes(IntPtr p, int n) { var b = new byte[n]; Marshal.Copy(p, b, 0, n); return b; }

    // ------------------------------------------------------------------ hidden processes (cross view)
    /// <summary>
    /// Probes every possible PID with OpenProcess and compares it with the kernel's list. A live PID missing
    /// from the list means user-mode hiding. A kernel rootkit (DKOM) can evade this test.
    /// </summary>
    public static List<(int Pid, string? Path)> FindHidden(IProgress<int>? progress = null)
    {
        var visible = TakeSamples().Select(m => m.Pid).ToHashSet();
        var max = Math.Max(visible.Max() * 2, 0x20000);
        var candidates = new List<int>();
        for (var pid = 8; pid <= max; pid += 4)
        {
            if (pid % 4096 == 0) progress?.Report(pid * 100 / max);
            if (visible.Contains(pid)) continue;
            var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) continue;
            try { if (GetExitCodeProcess(h, out var code) && code == STILL_ACTIVE) candidates.Add(pid); }
            finally { CloseHandle(h); }
        }
        // Confirmation: discard processes created during the probe.
        var now = TakeSamples().Select(m => m.Pid).ToHashSet();
        var res = new List<(int, string?)>();
        foreach (var pid in candidates.Where(p => !now.Contains(p)))
        {
            var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) continue;
            try
            {
                if (!GetExitCodeProcess(h, out var code) || code != STILL_ACTIVE) continue;
                var sb = new char[32768]; var n = sb.Length;
                res.Add((pid, QueryFullProcessImageName(h, 0, sb, ref n) ? new string(sb, 0, n) : null));
            }
            finally { CloseHandle(h); }
        }
        progress?.Report(100);
        return res;
    }

    // ------------------------------------------------------------------ actions
    public static void Terminate(int pid)
    {
        var h = OpenProcess(PROCESS_TERMINATE, false, pid);
        if (h == IntPtr.Zero) throw new UnauthorizedAccessException(T("Access denied (protected process or requires administrator)."));
        try { if (!TerminateProcess(h, 1)) throw new InvalidOperationException(T("TerminateProcess failed (error {0}).", Marshal.GetLastWin32Error())); }
        finally { CloseHandle(h); }
    }

    public static string Bytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{b / 1024.0:0} KB",
        _ => $"{b} B"
    };

    public static DateTime CreationDate(long filetime) => filetime > 0 ? DateTime.FromFileTime(filetime) : DateTime.MinValue;
}
