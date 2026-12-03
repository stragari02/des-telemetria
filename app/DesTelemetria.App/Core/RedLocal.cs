using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DesTelemetria.Core;

public sealed record PuertoInfo(int Puerto, string Servicio, NivelHallazgo Riesgo, string Explicacion);

public sealed class Dispositivo
{
    public string Ip { get; set; } = "";
    public string? Mac { get; set; }
    public string? Nombre { get; set; }
    public bool EsEsteEquipo { get; set; }
    public bool EsPuertaEnlace { get; set; }
    public bool Nuevo { get; set; }
    public List<PuertoInfo> Puertos { get; } = new();
    public string Tipo { get; set; } = "Desconocido";
    public NivelHallazgo Riesgo => Puertos.Count == 0 ? NivelHallazgo.Normal : Puertos.Max(p => p.Riesgo);
}

public sealed record Subred(IPAddress Ip, IPAddress Mascara, IPAddress? PuertaEnlace, string Interfaz, int Prefijo)
{
    public override string ToString() => $"{Red()}/{Prefijo} ({Interfaz})";
    public IPAddress Red()
    {
        var a = Ip.GetAddressBytes(); var m = Mascara.GetAddressBytes();
        return new IPAddress(a.Zip(m, (x, y) => (byte)(x & y)).ToArray());
    }
}

public sealed record ResultadoRedLocal(DateTime Fecha, Subred Subred, List<Dispositivo> Dispositivos, bool Primero);

/// <summary>
/// Escáner de la red local (estilo Nmap, defensivo). Solo actúa sobre la subred privada a la que está conectado este equipo.
/// </summary>
public static class RedLocal
{
    public static readonly PuertoInfo[] PuertosComunes =
    {
        new(21, "FTP", NivelHallazgo.Aviso, "Transferencia de archivos sin cifrar: usuarios y contraseñas viajan en texto claro."),
        new(22, "SSH", NivelHallazgo.Normal, "Acceso remoto cifrado (NAS, Linux, routers). Normal si lo usas; usa contraseñas fuertes o claves."),
        new(23, "Telnet", NivelHallazgo.Critico, "Acceso remoto SIN cifrar. Muy común en cámaras y routers baratos; lo explotan botnets como Mirai. Desactívalo."),
        new(53, "DNS", NivelHallazgo.Normal, "Servidor DNS (normal en el router)."),
        new(80, "HTTP", NivelHallazgo.Normal, "Panel web sin cifrar (router, impresora, cámara). Cambia la contraseña por defecto."),
        new(135, "RPC", NivelHallazgo.Normal, "Servicio de Windows (normal en PCs)."),
        new(139, "NetBIOS", NivelHallazgo.Normal, "Compartición de Windows antigua."),
        new(443, "HTTPS", NivelHallazgo.Normal, "Panel web cifrado."),
        new(445, "SMB", NivelHallazgo.Aviso, "Carpetas compartidas de Windows. Revisa qué compartes y que no sea con acceso de invitado."),
        new(554, "RTSP", NivelHallazgo.Aviso, "Vídeo en directo (cámaras IP). Comprueba que exige contraseña."),
        new(1883, "MQTT", NivelHallazgo.Aviso, "Mensajería IoT; a menudo sin autenticación."),
        new(3306, "MySQL", NivelHallazgo.Aviso, "Base de datos expuesta en la red."),
        new(3389, "RDP", NivelHallazgo.Aviso, "Escritorio remoto de Windows. Muy atacado; desactívalo si no lo usas."),
        new(5000, "UPnP/HTTP", NivelHallazgo.Normal, "UPnP o panel web (NAS, routers)."),
        new(5357, "WSD", NivelHallazgo.Normal, "Descubrimiento de dispositivos de Windows."),
        new(5555, "ADB", NivelHallazgo.Critico, "Depuración Android abierta: cualquiera en la red puede controlar el dispositivo (TV, TV box, móvil). Desactiva la depuración de red."),
        new(5900, "VNC", NivelHallazgo.Aviso, "Control remoto de escritorio; a menudo con contraseña débil."),
        new(7547, "TR-069", NivelHallazgo.Aviso, "Gestión remota del router por el proveedor de Internet."),
        new(8000, "HTTP alt.", NivelHallazgo.Normal, "Panel web alternativo (cámaras, DVR)."),
        new(8008, "Cast", NivelHallazgo.Normal, "Chromecast / Google TV."),
        new(8009, "Cast", NivelHallazgo.Normal, "Chromecast / Google TV."),
        new(8080, "HTTP alt.", NivelHallazgo.Normal, "Panel web alternativo."),
        new(8443, "HTTPS alt.", NivelHallazgo.Normal, "Panel web cifrado alternativo."),
        new(9100, "Impresión", NivelHallazgo.Normal, "Impresora de red (RAW)."),
        new(49152, "UPnP", NivelHallazgo.Normal, "UPnP: el dispositivo puede abrir puertos en el router automáticamente."),
    };

    // ------------------------------------------------------------------ subred
    private static bool EsPrivada(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    public static Subred? SubredActual()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()
                     .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                                 && !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                                 && !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                                 && !n.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)))
        {
            var props = ni.GetIPProperties();
            var gw = props.GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            foreach (var u in props.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && EsPrivada(u.Address)))
            {
                // Por seguridad y tiempo se limita a /22 (1.022 hosts) como máximo
                var prefijo = Math.Max(u.PrefixLength, 22);
                var mascara = new IPAddress(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(prefijo == 0 ? 0 : unchecked((int)(0xFFFFFFFFu << (32 - prefijo))))));
                return new Subred(u.Address, mascara, gw, ni.Name, prefijo);
            }
        }
        return null;
    }

    private static IEnumerable<IPAddress> Hosts(Subred s)
    {
        var red = BitConverter.ToUInt32(s.Red().GetAddressBytes().Reverse().ToArray(), 0);
        var n = (1u << (32 - s.Prefijo)) - 2;
        for (uint i = 1; i <= n; i++) yield return new IPAddress(BitConverter.GetBytes(red + i).Reverse().ToArray());
    }

    // ------------------------------------------------------------------ escaneo
    public static ResultadoRedLocal Escanear(IProgress<(int Pct, string Texto)>? p = null, CancellationToken ct = default)
    {
        var s = SubredActual() ?? throw new InvalidOperationException("No hay una red local privada activa (10.x, 172.16-31.x o 192.168.x).");
        var hosts = Hosts(s).ToList();
        var vivos = new ConcurrentDictionary<string, bool>();

        // 1) Barrido de ping (rellena también la tabla ARP)
        p?.Report((2, $"Buscando dispositivos en {s} ({hosts.Count} direcciones)…"));
        var hechos = 0;
        Parallel.ForEach(hosts, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = ct }, ip =>
        {
            try { using var ping = new Ping(); if (ping.Send(ip, 600).Status == IPStatus.Success) vivos[ip.ToString()] = true; } catch { }
            var h = Interlocked.Increment(ref hechos);
            if (h % 32 == 0) p?.Report((2 + h * 38 / hosts.Count, $"Buscando dispositivos… {h}/{hosts.Count}"));
        });

        // 2) Tabla ARP: dispositivos que no responden a ping pero sí están en la red
        var arp = TablaArp();
        var red = s.Red().GetAddressBytes();
        foreach (var (ip, _) in arp)
            if (hosts.Any(h => h.ToString() == ip)) vivos[ip] = true;
        vivos[s.Ip.ToString()] = true;

        var dispositivos = vivos.Keys.Select(ip => new Dispositivo
        {
            Ip = ip, Mac = arp.TryGetValue(ip, out var m) ? m : null,
            EsEsteEquipo = ip == s.Ip.ToString(), EsPuertaEnlace = s.PuertaEnlace?.ToString() == ip
        }).OrderBy(d => IPAddress.Parse(d.Ip).GetAddressBytes(), Comparer<byte[]>.Create((a, b) =>
        {
            for (var i = 0; i < 4; i++) { var c = a[i].CompareTo(b[i]); if (c != 0) return c; }
            return 0;
        })).ToList();
        if (dispositivos.FirstOrDefault(d => d.EsEsteEquipo) is { } yo) yo.Mac ??= MacPropia(s.Interfaz);

        // 3) Puertos y nombres
        var total = dispositivos.Count; hechos = 0;
        Parallel.ForEach(dispositivos, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, d =>
        {
            Parallel.ForEach(PuertosComunes, new ParallelOptions { MaxDegreeOfParallelism = PuertosComunes.Length }, pi =>
            {
                if (PuertoAbierto(d.Ip, pi.Puerto, 700)) lock (d.Puertos) d.Puertos.Add(pi);
            });
            try
            {
                var t = Dns.GetHostEntryAsync(d.Ip);
                if (t.Wait(1500) && t.Result.HostName != d.Ip) d.Nombre = t.Result.HostName;
            }
            catch { }
            d.Tipo = Adivinar(d);
            var h = Interlocked.Increment(ref hechos);
            p?.Report((40 + h * 58 / Math.Max(1, total), $"Revisando puertos… {h}/{total} dispositivos"));
        });
        foreach (var d in dispositivos) d.Puertos.Sort((a, b) => a.Puerto.CompareTo(b.Puerto));

        // 4) Novedades respecto al inventario anterior
        var conocidos = LeerConocidos();
        var primero = conocidos is null;
        foreach (var d in dispositivos) d.Nuevo = !primero && !conocidos!.Contains(Clave(d));
        GuardarConocidos((conocidos ?? new HashSet<string>()).Union(dispositivos.Select(Clave)));
        var r = new ResultadoRedLocal(DateTime.Now, s, dispositivos, primero);
        GuardarResumen(r);
        p?.Report((100, "Listo"));
        return r;
    }

    private static string Clave(Dispositivo d) => d.Mac ?? d.Ip;

    private static bool PuertoAbierto(string ip, int puerto, int ms)
    {
        try
        {
            using var c = new TcpClient();
            var t = c.ConnectAsync(ip, puerto);
            return t.Wait(ms) && c.Connected;
        }
        catch { return false; }
    }

    private static string Adivinar(Dispositivo d)
    {
        var p = d.Puertos.Select(x => x.Puerto).ToHashSet();
        if (d.EsEsteEquipo) return "Este equipo";
        if (d.EsPuertaEnlace) return "Router / puerta de enlace";
        if (p.Contains(5555)) return "Android / TV (ADB)";
        if (p.Contains(554)) return "Cámara IP / grabador";
        if (p.Contains(9100)) return "Impresora";
        if (p.Contains(8008) || p.Contains(8009)) return "Chromecast / Smart TV";
        if (p.Contains(445) && p.Contains(135)) return "PC con Windows";
        if (p.Contains(445) || p.Contains(5000)) return "NAS / almacenamiento";
        if (p.Contains(1883)) return "Dispositivo IoT";
        if (p.Contains(22)) return "Linux / NAS";
        if (p.Contains(80) || p.Contains(443)) return "Dispositivo con panel web";
        return p.Count == 0 ? "Sin puertos abiertos (móvil, IoT…)" : "Desconocido";
    }

    // ------------------------------------------------------------------ ARP
    [DllImport("iphlpapi.dll")]
    private static extern int GetIpNetTable(IntPtr table, ref int size, bool order);

    private static Dictionary<string, string> TablaArp()
    {
        var res = new Dictionary<string, string>();
        var size = 0;
        GetIpNetTable(IntPtr.Zero, ref size, false);
        if (size <= 0) return res;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpNetTable(buf, ref size, false) != 0) return res;
            var n = Marshal.ReadInt32(buf);
            for (var i = 0; i < n; i++)
            {
                var row = buf + 4 + i * 24;                      // MIB_IPNETROW
                var len = Marshal.ReadInt32(row, 4);
                var tipo = Marshal.ReadInt32(row, 20);           // 3 = dinámica, 4 = estática, 2 = inválida
                if (len != 6 || tipo == 2) continue;
                var mac = new byte[6]; Marshal.Copy(row + 8, mac, 0, 6);
                if (mac.All(b => b == 0) || mac.All(b => b == 0xFF) || (mac[0] & 1) == 1) continue; // nula, broadcast o multicast
                var ip = new IPAddress((uint)Marshal.ReadInt32(row, 16)).ToString();
                res[ip] = string.Join(":", mac.Select(b => b.ToString("X2")));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return res;
    }

    private static string? MacPropia(string interfaz)
    {
        var ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == interfaz);
        var b = ni?.GetPhysicalAddress().GetAddressBytes();
        return b is { Length: 6 } ? string.Join(":", b.Select(x => x.ToString("X2"))) : null;
    }

    /// <summary>Las MAC con el bit «administrada localmente» suelen ser aleatorias (móviles con privacidad Wi-Fi).</summary>
    public static bool MacAleatoria(string? mac) =>
        mac is { Length: >= 2 } && (Convert.ToByte(mac[..2], 16) & 0x02) != 0;

    // ------------------------------------------------------------------ persistencia
    private static string Ruta(string f) => Path.Combine(DesTelemetria.Contexto.Escaneo, f);

    private static HashSet<string>? LeerConocidos()
    {
        try { return File.Exists(Ruta("red-local-conocidos.json")) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(Ruta("red-local-conocidos.json"))) : null; }
        catch { return null; }
    }

    private static void GuardarConocidos(IEnumerable<string> c)
    {
        Directory.CreateDirectory(DesTelemetria.Contexto.Escaneo);
        File.WriteAllText(Ruta("red-local-conocidos.json"), JsonSerializer.Serialize(c.Distinct().OrderBy(x => x)));
    }

    public sealed record ResumenRedLocal(DateTime Fecha, string Subred, int Dispositivos, int Nuevos, int Criticos, int Avisos);

    private static void GuardarResumen(ResultadoRedLocal r) =>
        File.WriteAllText(Ruta("red-local.json"), JsonSerializer.Serialize(new ResumenRedLocal(r.Fecha, r.Subred.ToString(), r.Dispositivos.Count,
            r.Dispositivos.Count(d => d.Nuevo), r.Dispositivos.Count(d => d.Riesgo == NivelHallazgo.Critico), r.Dispositivos.Count(d => d.Riesgo == NivelHallazgo.Aviso))));

    public static ResumenRedLocal? LeerResumen()
    {
        try { return File.Exists(Ruta("red-local.json")) ? JsonSerializer.Deserialize<ResumenRedLocal>(File.ReadAllText(Ruta("red-local.json"))) : null; }
        catch { return null; }
    }
}
