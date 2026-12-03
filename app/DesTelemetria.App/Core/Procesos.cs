using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using static DesTelemetria.Core.Nativo;

namespace DesTelemetria.Core;

/// <summary>Datos dinámicos de un proceso tomados de NtQuerySystemInformation (lista completa del kernel).</summary>
public sealed class Muestra
{
    public int Pid, Ppid, Hilos, Handles, Sesion, Prioridad;
    public string Nombre = "";
    public long Creacion, TiempoCpu, WsPrivado, WorkingSet, PicoWs, BytesPrivados, Virtual, Lecturas, Escrituras;
    public uint FallosPagina;
    public (int, long) Clave => (Pid, Creacion);
}

/// <summary>Datos estáticos (no cambian mientras vive el proceso).</summary>
public sealed class InfoProceso
{
    public string? Ruta, Usuario, Integridad, Empresa, Descripcion, Version, LineaComandos;
    public bool Protegido, Bits32, AccesoDenegado, Nucleo;
}

public sealed record Conexion(string Protocolo, string Local, string Remoto, string Estado, int Pid, IPAddress? IpRemota);
public sealed record Modulo(string Nombre, string Ruta, long Tamano, string? Empresa);

public static class Procesos
{
    private static readonly string[] Nucleo = { "System Idle Process", "System", "Registry", "Memory Compression", "Secure System", "Interrupts", "LsaIso.exe" };

    // ------------------------------------------------------------------ muestreo completo
    public static List<Muestra> Muestrear()
    {
        int tam = 1 << 20;
        while (true)
        {
            var buf = Marshal.AllocHGlobal(tam);
            try
            {
                var st = NtQuerySystemInformation(SystemProcessInformation, buf, tam, out var necesario);
                if (st == STATUS_INFO_LENGTH_MISMATCH) { tam = Math.Max(tam * 2, necesario + 65536); continue; }
                if (st != 0) throw new InvalidOperationException($"NtQuerySystemInformation: 0x{st:X8}");
                return Parsear(buf);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    // Desplazamientos de SYSTEM_PROCESS_INFORMATION en x64.
    private static List<Muestra> Parsear(IntPtr buf)
    {
        var res = new List<Muestra>(400);
        long off = 0;
        while (true)
        {
            var p = buf + (nint)off;
            var m = new Muestra
            {
                Hilos = Marshal.ReadInt32(p, 4),
                WsPrivado = Marshal.ReadInt64(p, 8),
                Creacion = Marshal.ReadInt64(p, 32),
                TiempoCpu = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48),
                Prioridad = Marshal.ReadInt32(p, 72),
                Pid = (int)Marshal.ReadInt64(p, 80),
                Ppid = (int)Marshal.ReadInt64(p, 88),
                Handles = Marshal.ReadInt32(p, 96),
                Sesion = Marshal.ReadInt32(p, 100),
                Virtual = Marshal.ReadInt64(p, 120),
                FallosPagina = (uint)Marshal.ReadInt32(p, 128),
                PicoWs = Marshal.ReadInt64(p, 136),
                WorkingSet = Marshal.ReadInt64(p, 144),
                BytesPrivados = Marshal.ReadInt64(p, 184),
                Lecturas = Marshal.ReadInt64(p, 232),
                Escrituras = Marshal.ReadInt64(p, 240),
            };
            var len = (ushort)Marshal.ReadInt16(p, 56);
            var ptr = Marshal.ReadIntPtr(p, 64);
            m.Nombre = m.Pid == 0 ? "System Idle Process" : ptr == IntPtr.Zero ? "?" : Marshal.PtrToStringUni(ptr, len / 2);
            res.Add(m);
            var next = Marshal.ReadInt32(p, 0);
            if (next == 0) break;
            off += next;
        }
        return res;
    }

    public static (double Cpu, ulong RamUsada, ulong RamTotal) Sistema(ref (long idle, long kernel, long user) previo)
    {
        GetSystemTimes(out var idle, out var kernel, out var user);
        double cpu = 0;
        var dTot = (kernel - previo.kernel) + (user - previo.user);
        if (previo.kernel != 0 && dTot > 0) cpu = Math.Clamp(100.0 * (1 - (double)(idle - previo.idle) / dTot), 0, 100);
        previo = (idle, kernel, user);
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref ms);
        return (cpu, ms.ullTotalPhys - ms.ullAvailPhys, ms.ullTotalPhys);
    }

    // ------------------------------------------------------------------ información estática
    private static readonly ConcurrentDictionary<string, string> CacheUsuarios = new();
    private static readonly ConcurrentDictionary<string, (string?, string?, string?)> CacheVersion = new(StringComparer.OrdinalIgnoreCase);

    public static InfoProceso Info(int pid, string nombre, bool conLineaComandos = false)
    {
        var info = new InfoProceso();
        if (pid <= 4 || Nucleo.Contains(nombre, StringComparer.OrdinalIgnoreCase))
        {
            info.Nucleo = true;
            info.Usuario = "SYSTEM";
            info.Ruta = pid == 4 || nombre == "System" ? Path.Combine(Environment.SystemDirectory, "ntoskrnl.exe") : null;
            info.Descripcion = "Proceso del núcleo de Windows";
            info.Empresa = "Microsoft Corporation";
            return info;
        }
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) { info.AccesoDenegado = true; return info; }
        try
        {
            var sb = new char[32768]; var n = sb.Length;
            if (QueryFullProcessImageName(h, 0, sb, ref n)) info.Ruta = new string(sb, 0, n);
            if (IsWow64Process(h, out var w)) info.Bits32 = w;
            info.Protegido = LeerByte(h, ProcessProtectionInformation) is > 0;
            (info.Usuario, info.Integridad) = Token(h);
            if (conLineaComandos) info.LineaComandos = LineaComandos(h);
        }
        finally { CloseHandle(h); }

        if (info.Ruta is not null)
            (info.Empresa, info.Descripcion, info.Version) = CacheVersion.GetOrAdd(info.Ruta, r =>
            {
                try { var v = FileVersionInfo.GetVersionInfo(r); return (Limpio(v.CompanyName), Limpio(v.FileDescription), Limpio(v.FileVersion)); }
                catch { return (null, null, null); }
            });
        return info;
    }

    private static string? Limpio(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static int? LeerByte(IntPtr h, int clase)
    {
        var b = Marshal.AllocHGlobal(8);
        try { return NtQueryInformationProcess(h, clase, b, 1, out _) == 0 ? Marshal.ReadByte(b) : null; }
        finally { Marshal.FreeHGlobal(b); }
    }

    private static string? LineaComandos(IntPtr h)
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
            string? usuario = null, integ = null;
            var buf = Marshal.AllocHGlobal(512);
            try
            {
                if (GetTokenInformation(tok, TokenUser, buf, 512, out _))
                {
                    var sid = new SecurityIdentifier(Marshal.ReadIntPtr(buf));
                    usuario = CacheUsuarios.GetOrAdd(sid.Value, _ =>
                    {
                        try { return sid.Translate(typeof(NTAccount)).Value; } catch { return sid.Value; }
                    });
                }
                if (GetTokenInformation(tok, TokenIntegrityLevel, buf, 512, out _))
                {
                    var psid = Marshal.ReadIntPtr(buf);
                    var cnt = Marshal.ReadByte(GetSidSubAuthorityCount(psid));
                    var rid = (uint)Marshal.ReadInt32(GetSidSubAuthority(psid, (uint)(cnt - 1)));
                    integ = rid switch
                    {
                        < 0x1000 => "No confiable",
                        < 0x2000 => "Baja",
                        < 0x3000 => "Media",
                        < 0x4000 => "Alta (elevado)",
                        < 0x5000 => "Sistema",
                        _ => "Proceso protegido"
                    };
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return (usuario, integ);
        }
        finally { CloseHandle(tok); }
    }

    // ------------------------------------------------------------------ firma digital
    private static readonly ConcurrentDictionary<string, string> CacheFirmas = new(StringComparer.OrdinalIgnoreCase);

    public static bool FirmaEnCache(string ruta, out string firma) => CacheFirmas.TryGetValue(ruta, out firma!);

    /// <summary>Verifica la firma Authenticode (incrustada o por catálogo de Windows) sin consultar Internet.</summary>
    public static string Firma(string ruta) => CacheFirmas.GetOrAdd(ruta, VerificarFirma);

    private static string VerificarFirma(string ruta)
    {
        if (!File.Exists(ruta)) return "Archivo no accesible";
        var fi = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = ruta };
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
        var accion = WINTRUST_ACTION_GENERIC_VERIFY_V2;
        int r;
        try
        {
            r = WinVerifyTrust(IntPtr.Zero, ref accion, ref wd);
            wd.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref accion, ref wd);
        }
        finally { Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile); Marshal.FreeHGlobal(pFile); }

        if (r == 0) return "Firmado: " + Firmante(ruta);
        if (r == unchecked((int)0x800B0100)) // TRUST_E_NOSIGNATURE
            return EnCatalogo(ruta) ? "Firmado (catálogo de Windows)" : "Sin firma";
        return r switch
        {
            unchecked((int)0x800B0101) => "Firma caducada: " + Firmante(ruta),
            unchecked((int)0x800B0109) => "Firma de raíz no confiable",
            unchecked((int)0x80096010) => "Firma NO VÁLIDA (archivo alterado)",
            _ => $"Firma no válida (0x{r:X8})"
        };
    }

    private static string Firmante(string ruta)
    {
        try
        {
#pragma warning disable SYSLIB0057
            var c = X509Certificate.CreateFromSignedFile(ruta);
#pragma warning restore SYSLIB0057
            var cn = c.Subject.Split(',').Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith("CN=", StringComparison.Ordinal));
            return cn is null ? c.Subject : cn[3..].Trim('"');
        }
        catch { return "?"; }
    }

    private static bool EnCatalogo(string ruta)
    {
        if (!CryptCATAdminAcquireContext2(out var admin, IntPtr.Zero, "SHA256", IntPtr.Zero, 0)) return false;
        try
        {
            using var fs = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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

    // ------------------------------------------------------------------ módulos en memoria
    public static List<Modulo> Modulos(int pid, out string? error)
    {
        error = null;
        var res = new List<Modulo>();
        var h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero)
        {
            error = Marshal.GetLastWin32Error() == 5
                ? (App.EsAdmin ? "Windows no permite leer la memoria de este proceso (protegido)." : "Acceso denegado: abre la app como administrador.")
                : "No se pudo abrir el proceso.";
            return res;
        }
        try
        {
            var mods = new IntPtr[2048];
            if (!EnumProcessModulesEx(h, mods, mods.Length * IntPtr.Size, out var needed, 0x03 /*LIST_MODULES_ALL*/))
            {
                error = "No se pudieron enumerar los módulos (proceso protegido o terminando).";
                return res;
            }
            var n = Math.Min(needed / IntPtr.Size, mods.Length);
            var nombre = new char[1024];
            for (var i = 0; i < n; i++)
            {
                var l = GetModuleFileNameEx(h, mods[i], nombre, nombre.Length);
                if (l <= 0) continue;
                var ruta = new string(nombre, 0, l);
                GetModuleInformation(h, mods[i], out var mi, Marshal.SizeOf<MODULEINFO>());
                var emp = CacheVersion.GetOrAdd(ruta, r =>
                {
                    try { var v = FileVersionInfo.GetVersionInfo(r); return (Limpio(v.CompanyName), Limpio(v.FileDescription), Limpio(v.FileVersion)); }
                    catch { return (null, null, null); }
                }).Item1;
                res.Add(new Modulo(Path.GetFileName(ruta), ruta, mi.SizeOfImage, emp));
            }
        }
        finally { CloseHandle(h); }
        return res;
    }

    // ------------------------------------------------------------------ conexiones de red
    private static readonly string[] EstadosTcp = { "", "CLOSED", "LISTEN", "SYN_SENT", "SYN_RCVD", "ESTABLISHED", "FIN_WAIT1", "FIN_WAIT2", "CLOSE_WAIT", "CLOSING", "LAST_ACK", "TIME_WAIT", "DELETE_TCB" };

    public static List<Conexion> Conexiones()
    {
        var res = new List<Conexion>();
        LeerTabla(true, 2, res); LeerTabla(true, 23, res);
        LeerTabla(false, 2, res); LeerTabla(false, 23, res);
        return res;
    }

    private static void LeerTabla(bool tcp, int af, List<Conexion> res)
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
            var tamFila = tcp ? (v6 ? 56 : 24) : (v6 ? 28 : 12);
            for (var i = 0; i < n; i++)
            {
                var p = buf + 4 + i * tamFila;
                if (tcp && !v6)
                {
                    var st = Marshal.ReadInt32(p, 0);
                    var rem = new IPAddress((uint)Marshal.ReadInt32(p, 12));
                    res.Add(new("TCP", $"{new IPAddress((uint)Marshal.ReadInt32(p, 4))}:{Puerto(p, 8)}", st == 2 ? "" : $"{rem}:{Puerto(p, 16)}",
                        Estado(st), Marshal.ReadInt32(p, 20), st == 2 ? null : rem));
                }
                else if (tcp)
                {
                    var rem = new IPAddress(LeerBytes(p + 24, 16));
                    var st = Marshal.ReadInt32(p, 48);
                    res.Add(new("TCPv6", $"[{new IPAddress(LeerBytes(p, 16))}]:{Puerto(p, 20)}", st == 2 ? "" : $"[{rem}]:{Puerto(p, 44)}",
                        Estado(st), Marshal.ReadInt32(p, 52), st == 2 ? null : rem));
                }
                else if (!v6)
                    res.Add(new("UDP", $"{new IPAddress((uint)Marshal.ReadInt32(p, 0))}:{Puerto(p, 4)}", "", "", Marshal.ReadInt32(p, 8), null));
                else
                    res.Add(new("UDPv6", $"[{new IPAddress(LeerBytes(p, 16))}]:{Puerto(p, 20)}", "", "", Marshal.ReadInt32(p, 24), null));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static string Estado(int st) => st >= 0 && st < EstadosTcp.Length ? EstadosTcp[st] : st.ToString();
    private static int Puerto(IntPtr p, int off) { var v = Marshal.ReadInt32(p, off); return ((v & 0xFF) << 8) | ((v >> 8) & 0xFF); }
    private static byte[] LeerBytes(IntPtr p, int n) { var b = new byte[n]; Marshal.Copy(p, b, 0, n); return b; }

    // ------------------------------------------------------------------ procesos ocultos (vista cruzada)
    /// <summary>
    /// Prueba cada PID posible con OpenProcess y lo compara con la lista del kernel. Un PID vivo que no aparece
    /// en la lista indica ocultación en modo usuario. Un rootkit de kernel (DKOM) puede evadir esta prueba.
    /// </summary>
    public static List<(int Pid, string? Ruta)> BuscarOcultos(IProgress<int>? progreso = null)
    {
        var visibles = Muestrear().Select(m => m.Pid).ToHashSet();
        var max = Math.Max(visibles.Max() * 2, 0x20000);
        var candidatos = new List<int>();
        for (var pid = 8; pid <= max; pid += 4)
        {
            if (pid % 4096 == 0) progreso?.Report(pid * 100 / max);
            if (visibles.Contains(pid)) continue;
            var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) continue;
            try { if (GetExitCodeProcess(h, out var code) && code == STILL_ACTIVE) candidatos.Add(pid); }
            finally { CloseHandle(h); }
        }
        // Confirmación: descarta procesos que se crearon durante la prueba.
        var ahora = Muestrear().Select(m => m.Pid).ToHashSet();
        var res = new List<(int, string?)>();
        foreach (var pid in candidatos.Where(p => !ahora.Contains(p)))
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
        progreso?.Report(100);
        return res;
    }

    // ------------------------------------------------------------------ acciones
    public static void Terminar(int pid)
    {
        var h = OpenProcess(PROCESS_TERMINATE, false, pid);
        if (h == IntPtr.Zero) throw new UnauthorizedAccessException("Acceso denegado (proceso protegido o requiere administrador).");
        try { if (!TerminateProcess(h, 1)) throw new InvalidOperationException($"TerminateProcess falló (error {Marshal.GetLastWin32Error()})."); }
        finally { CloseHandle(h); }
    }

    public static string Bytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{b / 1024.0:0} KB",
        _ => $"{b} B"
    };

    public static DateTime FechaCreacion(long filetime) => filetime > 0 ? DateTime.FromFileTime(filetime) : DateTime.MinValue;
}
