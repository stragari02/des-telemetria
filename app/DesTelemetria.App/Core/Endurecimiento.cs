using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public enum EstadoComp { Bien, Debil, NoDisponible, Info }

/// <summary>Una comprobación de endurecimiento de Windows.</summary>
public sealed class Comprobacion
{
    public string Grupo { get; init; } = "";
    public string Titulo { get; init; } = "";
    public int Peso { get; init; } = 2;               // 3 alta · 2 media · 1 baja
    public EstadoComp Estado { get; set; }
    public string Detalle { get; set; } = "";
    public string Recomendacion { get; init; } = "";
    public List<Control> Correcciones { get; init; } = new();
    public string? AvisoCorreccion { get; init; }     // efecto secundario de corregir
}

/// <summary>Revisa las protecciones de Windows y calcula una puntuación. Solo lectura; las correcciones usan el Motor con respaldo.</summary>
public static class Endurecimiento
{
    private static object? Reg(RegistryHive h, string clave, string valor)
    {
        using var r = RegistryKey.OpenBaseKey(h, RegistryView.Registry64);
        using var k = r.OpenSubKey(clave);
        return k?.GetValue(valor);
    }

    private static Control CReg(string path, string name, object valor, string tipo = "DWord") => new()
    {
        Id = "HARD-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes($"{path}|{name}")))[..8],
        Categoria = "Endurecimiento", Tipo = "Reg", Path = path, Name = name, TipoValor = tipo,
        Valor = JsonSerializer.SerializeToElement(valor), Titulo = $"{name} = {valor}", Porque = "Endurecimiento de Windows"
    };

    private static ManagementObject? Wmi(string ns, string consulta)
    {
        try { using var s = new ManagementObjectSearcher(ns, consulta); return s.Get().Cast<ManagementObject>().FirstOrDefault(); }
        catch { return null; }
    }

    public static (List<Comprobacion> Lista, int Puntuacion) Evaluar()
    {
        var l = new List<Comprobacion>();
        void Add(Func<Comprobacion> f) { try { l.Add(f()); } catch (Exception ex) { l.Add(new Comprobacion { Grupo = "Otros", Titulo = "Comprobación fallida", Estado = EstadoComp.NoDisponible, Detalle = ex.Message }); } }

        // ---------------------------------------------------------------- Antivirus
        Add(() =>
        {
            var avs = new List<string>();
            var activo = false;
            try
            {
                using var s = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct");
                foreach (ManagementObject o in s.Get())
                {
                    var st = Convert.ToInt32(o["productState"]);
                    var on = ((st >> 12) & 0xF) == 1;
                    var aldia = ((st >> 4) & 0xF) == 0;
                    activo |= on;
                    avs.Add($"{o["displayName"]}: {(on ? "activo" : "inactivo")}{(on && !aldia ? " (firmas desactualizadas)" : "")}");
                }
            }
            catch { }
            return new Comprobacion
            {
                Grupo = "Antivirus", Titulo = "Antivirus activo", Peso = 3,
                Estado = activo ? EstadoComp.Bien : avs.Count == 0 ? EstadoComp.NoDisponible : EstadoComp.Debil,
                Detalle = avs.Count == 0 ? "No se pudo consultar el Centro de seguridad." : string.Join(" · ", avs),
                Recomendacion = "Debe haber un antivirus con protección en tiempo real activa."
            };
        });
        var mp = Wmi(@"root\Microsoft\Windows\Defender", "SELECT * FROM MSFT_MpComputerStatus");
        var pref = Wmi(@"root\Microsoft\Windows\Defender", "SELECT * FROM MSFT_MpPreference");
        Add(() => new Comprobacion
        {
            Grupo = "Antivirus", Titulo = "Defender: protección contra alteraciones", Peso = 2,
            Estado = mp is null ? EstadoComp.NoDisponible : mp["IsTamperProtected"] is true ? EstadoComp.Bien : EstadoComp.Debil,
            Detalle = mp is null ? "Defender no disponible o sin acceso." : mp["IsTamperProtected"] is true ? "Activada" : "Desactivada",
            Recomendacion = "Impide que malware desactive Defender. Actívala en Seguridad de Windows > Protección antivirus > Administrar configuración."
        });
        Add(() =>
        {
            var edad = mp?["AntivirusSignatureAge"] is { } a ? Convert.ToInt32(a) : -1;
            return new Comprobacion
            {
                Grupo = "Antivirus", Titulo = "Defender: firmas actualizadas", Peso = 2,
                Estado = edad < 0 ? EstadoComp.NoDisponible : edad <= 3 ? EstadoComp.Bien : EstadoComp.Debil,
                Detalle = edad < 0 ? "No disponible" : edad == 0 ? "Actualizadas hoy" : $"Antigüedad: {edad} días",
                Recomendacion = "Las firmas deben tener menos de 3 días. Ejecuta Windows Update."
            };
        });
        Add(() =>
        {
            var pua = pref?["PUAProtection"] is { } p ? Convert.ToInt32(p) : -1;
            return new Comprobacion
            {
                Grupo = "Antivirus", Titulo = "Bloqueo de aplicaciones potencialmente no deseadas (PUA)", Peso = 1,
                Estado = pua < 0 ? EstadoComp.NoDisponible : pua == 1 ? EstadoComp.Bien : EstadoComp.Debil,
                Detalle = pua switch { 1 => "Activado", 2 => "Solo auditoría", 0 => "Desactivado", _ => "No disponible" },
                Recomendacion = "Bloquea adware, mineros y bundles de instaladores.",
                Correcciones = { CReg(@"HKLM:\SOFTWARE\Policies\Microsoft\Windows Defender", "PUAProtection", 1) }
            };
        });

        // ---------------------------------------------------------------- Red
        Add(() =>
        {
            var perfiles = new[] { ("DomainProfile", "Dominio"), ("StandardProfile", "Privada"), ("PublicProfile", "Pública") };
            var off = perfiles.Where(p => Reg(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{p.Item1}", "EnableFirewall") is int v && v == 0).Select(p => p.Item2).ToList();
            var c = new Comprobacion
            {
                Grupo = "Red y acceso remoto", Titulo = "Firewall activo en todos los perfiles", Peso = 3,
                Estado = off.Count == 0 ? EstadoComp.Bien : EstadoComp.Debil,
                Detalle = off.Count == 0 ? "Activo en Dominio, Privada y Pública" : $"Desactivado en: {string.Join(", ", off)}",
                Recomendacion = "El firewall de Windows debe estar activo en los tres perfiles."
            };
            foreach (var (k, _) in perfiles) c.Correcciones.Add(CReg($@"HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{k}", "EnableFirewall", 1));
            return c;
        });
        Add(() =>
        {
            var deny = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections") is int v ? v : 1;
            var nla = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication") is int n ? n : 1;
            return new Comprobacion
            {
                Grupo = "Red y acceso remoto", Titulo = "Escritorio remoto desactivado", Peso = 2,
                Estado = deny == 1 ? EstadoComp.Bien : EstadoComp.Debil,
                Detalle = deny == 1 ? "Desactivado" : $"ACTIVADO{(nla == 1 ? " (con autenticación de nivel de red)" : " y SIN autenticación de nivel de red")}",
                Recomendacion = "Si no lo usas, desactívalo: es una de las puertas de entrada más atacadas.",
                Correcciones = { CReg(@"HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections", 1) },
                AvisoCorreccion = "No podrás conectarte a este equipo por Escritorio remoto."
            };
        });
        Add(() =>
        {
            var ra = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Remote Assistance", "fAllowToGetHelp") is int v ? v : 1;
            return new Comprobacion
            {
                Grupo = "Red y acceso remoto", Titulo = "Asistencia remota desactivada", Peso = 1,
                Estado = ra == 0 ? EstadoComp.Bien : EstadoComp.Debil, Detalle = ra == 0 ? "Desactivada" : "Permitida",
                Recomendacion = "Se usa en estafas de «soporte técnico». Desactívala si no la necesitas.",
                Correcciones = { CReg(@"HKLM:\SYSTEM\CurrentControlSet\Control\Remote Assistance", "fAllowToGetHelp", 0) }
            };
        });
        Add(() =>
        {
            var existe = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\mrxsmb10", "Start");
            var activo = existe is int s && s != 4;
            var c = new Comprobacion
            {
                Grupo = "Red y acceso remoto", Titulo = "SMBv1 desactivado", Peso = 2,
                Estado = activo ? EstadoComp.Debil : EstadoComp.Bien,
                Detalle = existe is null ? "No instalado" : activo ? "El cliente SMBv1 está activo" : "Instalado pero deshabilitado",
                Recomendacion = "Protocolo obsoleto usado por WannaCry. Quítalo con: Disable-WindowsOptionalFeature -Online -FeatureName SMB1Protocol"
            };
            if (activo) c.Correcciones.Add(new Control { Id = "HARD-SMB1", Tipo = "Servicio", Servicio = "mrxsmb10", Inicio = "Disabled", Titulo = "Deshabilitar SMBv1", Categoria = "Endurecimiento", Porque = "" });
            return c;
        });

        // ---------------------------------------------------------------- Cuentas y credenciales
        Add(() =>
        {
            var lua = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA") is int a ? a : 1;
            var prompt = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin") is int b ? b : 5;
            var seguro = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop") is int c2 ? c2 : 1;
            var ok = lua == 1 && prompt != 0 && seguro == 1;
            return new Comprobacion
            {
                Grupo = "Cuentas y credenciales", Titulo = "Control de cuentas de usuario (UAC) completo", Peso = 3,
                Estado = ok ? EstadoComp.Bien : EstadoComp.Debil,
                Detalle = lua != 1 ? "UAC DESACTIVADO: todo se ejecuta como administrador"
                        : prompt == 0 ? "Eleva sin preguntar" : seguro != 1 ? "La confirmación no usa el escritorio seguro" : "Activo, pide confirmación en escritorio seguro",
                Recomendacion = "UAC activo, pidiendo confirmación en el escritorio seguro (atenuado).",
                Correcciones =
                {
                    CReg(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 1),
                    CReg(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 5),
                    CReg(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop", 1),
                }
            };
        });
        Add(() =>
        {
            var tipo = TipoElevacion();
            return new Comprobacion
            {
                Grupo = "Cuentas y credenciales", Titulo = "Uso diario con cuenta estándar", Peso = 1,
                Estado = tipo == 1 ? EstadoComp.Bien : EstadoComp.Info,
                Detalle = tipo switch { 1 => "Tu cuenta es estándar", 2 or 3 => "Tu cuenta es administradora (protegida por UAC)", _ => "Desconocido" },
                Recomendacion = "Lo más seguro es usar una cuenta estándar a diario y otra de administrador solo para instalar. Con UAC activo el riesgo es moderado."
            };
        });
        Add(() =>
        {
            var ppl = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Lsa", "RunAsPPL") is int v ? v : 0;
            return new Comprobacion
            {
                Grupo = "Cuentas y credenciales", Titulo = "Protección de LSA (RunAsPPL)", Peso = 2,
                Estado = ppl is 1 or 2 ? EstadoComp.Bien : EstadoComp.Debil,
                Detalle = ppl is 1 or 2 ? "Activada" : "Desactivada: herramientas como Mimikatz pueden leer credenciales de la memoria de LSASS",
                Recomendacion = "Protege las contraseñas en memoria frente al robo de credenciales.",
                Correcciones = { CReg(@"HKLM:\SYSTEM\CurrentControlSet\Control\Lsa", "RunAsPPL", 1) },
                AvisoCorreccion = "Requiere reiniciar. Algunos controladores o complementos de seguridad antiguos podrían no cargar."
            };
        });
        var dg = Wmi(@"root\Microsoft\Windows\DeviceGuard", "SELECT * FROM Win32_DeviceGuard");
        Add(() =>
        {
            var servicios = dg?["SecurityServicesRunning"] as uint[] ?? Array.Empty<uint>();
            var vbs = dg?["VirtualizationBasedSecurityStatus"] is { } v ? Convert.ToInt32(v) : -1;
            var hvci = servicios.Contains(2u);
            return new Comprobacion
            {
                Grupo = "Cuentas y credenciales", Titulo = "Integridad de memoria (HVCI)", Peso = 2,
                Estado = dg is null ? EstadoComp.NoDisponible : hvci ? EstadoComp.Bien : EstadoComp.Debil,
                Detalle = dg is null ? "No disponible" : hvci ? "Activa" : vbs == 2 ? "VBS activo pero HVCI desactivado" : "Desactivada",
                Recomendacion = "Impide que controladores maliciosos o vulnerables se carguen en el kernel.",
                Correcciones = { CReg(@"HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 1) },
                AvisoCorreccion = "Requiere reiniciar. Controladores antiguos incompatibles (algunos de RGB, ventiladores o antitrampas) dejarán de cargar; Windows te avisará cuáles. Revísalo en Seguridad de Windows > Seguridad del dispositivo > Aislamiento del núcleo."
            };
        });

        // ---------------------------------------------------------------- Arranque y cifrado
        Add(() =>
        {
            var sb = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled") is int v ? v : -1;
            return new Comprobacion
            {
                Grupo = "Arranque y cifrado", Titulo = "Arranque seguro (Secure Boot)", Peso = 3,
                Estado = sb == 1 ? EstadoComp.Bien : sb == 0 ? EstadoComp.Debil : EstadoComp.NoDisponible,
                Detalle = sb switch { 1 => "Activado", 0 => "Desactivado en la UEFI", _ => "No disponible (BIOS heredada)" },
                Recomendacion = "Impide bootkits. Se activa en la configuración UEFI de la placa (en ASUS: Boot > Secure Boot)."
            };
        });
        Add(() =>
        {
            var tpm = Wmi(@"root\CIMV2", "SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%Trusted Platform Module%'");
            return new Comprobacion
            {
                Grupo = "Arranque y cifrado", Titulo = "Chip de seguridad TPM", Peso = 2,
                Estado = tpm is null ? EstadoComp.Debil : EstadoComp.Bien,
                Detalle = tpm?["Name"]?.ToString() ?? "No detectado",
                Recomendacion = "Necesario para BitLocker y Windows Hello. En placas Intel se llama PTT; actívalo en la UEFI."
            };
        });
        Add(() =>
        {
            var estado = BitLocker(Environment.GetEnvironmentVariable("SystemDrive") ?? "C:");
            return new Comprobacion
            {
                Grupo = "Arranque y cifrado", Titulo = "Cifrado del disco del sistema (BitLocker)", Peso = 2,
                Estado = estado switch { 1 or 3 or 5 => EstadoComp.Bien, 2 => EstadoComp.Debil, _ => EstadoComp.NoDisponible },
                Detalle = estado switch { 1 => "Cifrado y protegido", 3 => "Cifrando…", 5 => "Cifrado", 2 => "Sin cifrar", 6 => "Protección suspendida", _ => "No disponible" },
                Recomendacion = "Si te roban el equipo, sin cifrado se pueden leer todos tus archivos. Actívalo en Configuración > Privacidad y seguridad > Cifrado del dispositivo / BitLocker (guarda la clave de recuperación)."
            };
        });

        // ---------------------------------------------------------------- Sistema
        Add(() =>
        {
            DateTime? ultima = null;
            try
            {
                dynamic ses = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session")!)!;
                dynamic h = ses.CreateUpdateSearcher().QueryHistory(0, 1);
                foreach (dynamic e in h) { ultima = (DateTime)e.Date; break; }
            }
            catch { }
            var pausa = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "PauseUpdatesExpiryTime") as string;
            var pausado = DateTime.TryParse(pausa, out var hasta) && hasta > DateTime.UtcNow;
            var dias = ultima is null ? -1 : (int)(DateTime.Now - ultima.Value.ToLocalTime()).TotalDays;
            return new Comprobacion
            {
                Grupo = "Sistema", Titulo = "Windows Update al día", Peso = 3,
                Estado = pausado || dias > 35 ? EstadoComp.Debil : dias < 0 ? EstadoComp.NoDisponible : EstadoComp.Bien,
                Detalle = (ultima is null ? "Sin historial de instalación" : $"Última actualización instalada: {ultima.Value.ToLocalTime():dd/MM/yyyy} (hace {dias} días)")
                          + (pausado ? $" · ACTUALIZACIONES EN PAUSA hasta {hasta:dd/MM/yyyy}" : ""),
                Recomendacion = "Instala las actualizaciones de seguridad cada mes."
            };
        });
        Add(() =>
        {
            var off = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled") as string;
            var pol = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen");
            var desactivado = off?.Equals("Off", StringComparison.OrdinalIgnoreCase) == true || pol is int p && p == 0;
            return new Comprobacion
            {
                Grupo = "Sistema", Titulo = "SmartScreen para apps y archivos", Peso = 2,
                Estado = desactivado ? EstadoComp.Debil : EstadoComp.Bien,
                Detalle = desactivado ? "Desactivado" : "Activo",
                Recomendacion = "Avisa antes de ejecutar archivos descargados poco comunes o maliciosos.",
                Correcciones = { CReg(@"HKLM:\SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen", 1) }
            };
        });
        Add(() =>
        {
            var ps2 = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\PowerShell\1\PowerShellEngine", "PowerShellVersion") as string;
            return new Comprobacion
            {
                Grupo = "Sistema", Titulo = "PowerShell 2.0 eliminado", Peso = 1,
                Estado = ps2 == "2.0" ? EstadoComp.Debil : EstadoComp.Bien,
                Detalle = ps2 == "2.0" ? "Instalado (permite evadir el registro y AMSI)" : "No instalado",
                Recomendacion = "Quítalo con: Disable-WindowsOptionalFeature -Online -FeatureName MicrosoftWindowsPowerShellV2Root"
            };
        });
        Add(() =>
        {
            var v = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun") is int n ? n : 0;
            return new Comprobacion
            {
                Grupo = "Sistema", Titulo = "Autoejecución de unidades desactivada", Peso = 1,
                Estado = v == 255 ? EstadoComp.Bien : EstadoComp.Debil,
                Detalle = v == 255 ? "Desactivada en todas las unidades" : "Puede ejecutarse contenido al conectar USB/CD",
                Recomendacion = "Evita infecciones por memorias USB.",
                Correcciones = { CReg(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun", 255) }
            };
        });

        // ---------------------------------------------------------------- Certificados
        Add(() =>
        {
            var interceptores = new[] { "Superfish", "eDellRoot", "DSDTestProvider", "Fiddler", "mitmproxy", "Charles", "PortSwigger", "Burp", "Komodia",
                                        "Kaspersky", "Avast", "AVG", "ESET SSL", "Bitdefender", "NetFilter", "Sophos SSL", "Privdog", "Lenovo" };
            var hallados = new List<string>();
            foreach (var loc in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
            {
                using var st = new X509Store(StoreName.Root, loc);
                st.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                foreach (var c in st.Certificates)
                    if (interceptores.Any(i => c.Subject.Contains(i, StringComparison.OrdinalIgnoreCase)))
                        hallados.Add(c.GetNameInfo(X509NameType.SimpleName, false));
            }
            // Raíces añadidas solo para tu usuario (no vienen de Microsoft)
            var usuario = new List<string>();
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\SystemCertificates\Root\Certificates"))
            using (var st = new X509Store(StoreName.Root, StoreLocation.CurrentUser))
            {
                st.Open(OpenFlags.ReadOnly);
                foreach (var tp in k?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    var c = st.Certificates.Find(X509FindType.FindByThumbprint, tp, false).OfType<X509Certificate2>().FirstOrDefault();
                    usuario.Add(c?.GetNameInfo(X509NameType.SimpleName, false) ?? tp[..8]);
                }
            }
            var sosp = usuario.Where(u => !u.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !u.Contains("ASP.NET", StringComparison.OrdinalIgnoreCase)).ToList();
            return new Comprobacion
            {
                Grupo = "Navegación", Titulo = "Sin certificados raíz que intercepten HTTPS", Peso = 2,
                Estado = hallados.Count > 0 ? EstadoComp.Debil : sosp.Count > 0 ? EstadoComp.Info : EstadoComp.Bien,
                Detalle = (hallados.Count > 0 ? $"Certificados de intercepción: {string.Join(", ", hallados.Distinct())}. " : "Ningún certificado conocido de intercepción. ")
                          + (usuario.Count > 0 ? $"Raíces añadidas a tu usuario: {string.Join(", ", usuario.Distinct())}" : "Ninguna raíz añadida a tu usuario."),
                Recomendacion = "Un certificado raíz instalado por un programa permite leer tu tráfico HTTPS (contraseñas incluidas). Los de antivirus que «analizan HTTPS» también debilitan el cifrado. Revisa los desconocidos en certmgr.msc."
            };
        });

        var conPeso = l.Where(c => c.Estado is EstadoComp.Bien or EstadoComp.Debil).ToList();
        var total = conPeso.Sum(c => c.Peso);
        var punt = total == 0 ? 0 : (int)Math.Round(100.0 * conPeso.Where(c => c.Estado == EstadoComp.Bien).Sum(c => c.Peso) / total);
        return (l, punt);
    }

    // ------------------------------------------------------------------ utilidades nativas
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int ret);

    private static int TipoElevacion()
    {
        if (!Nativo.OpenProcessToken(Nativo.GetCurrentProcess(), Nativo.TOKEN_QUERY, out var t)) return 0;
        try { return GetTokenInformation(t, 18 /*TokenElevationType*/, out var v, 4, out _) ? v : 0; }
        finally { Nativo.CloseHandle(t); }
    }

    /// <summary>Estado de BitLocker sin administrador (propiedad del shell System.Volume.BitLockerProtection).</summary>
    private static int BitLocker(string unidad)
    {
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            dynamic item = shell.NameSpace(17).ParseName(unidad.TrimEnd('\\'));
            var v = item.ExtendedProperty("System.Volume.BitLockerProtection");
            return v is null ? 0 : Convert.ToInt32(v);
        }
        catch { return 0; }
    }
}
