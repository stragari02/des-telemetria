using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public enum CheckState { Good, Weak, Unavailable, Info }

/// <summary>One Windows hardening check.</summary>
public sealed class Check
{
    public string Group { get; init; } = "";
    public string Title { get; init; } = "";
    public int Weight { get; init; } = 2;               // 3 high · 2 medium · 1 low
    public CheckState State { get; set; }
    public string Detail { get; set; } = "";
    public string Recommendation { get; init; } = "";
    public List<Control> Fixes { get; init; } = new();
    public string? FixWarning { get; init; }            // side effect of fixing
}

/// <summary>Reviews the Windows protections and computes a score. Read-only; fixes use the Engine with a backup.</summary>
public static class Hardening
{
    private static object? Reg(RegistryHive h, string key, string value)
    {
        using var r = RegistryKey.OpenBaseKey(h, RegistryView.Registry64);
        using var k = r.OpenSubKey(key);
        return k?.GetValue(value);
    }

    private static Control CReg(string path, string name, object value, string kind = "DWord") => new()
    {
        Id = "HARD-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes($"{path}|{name}")))[..8],
        Category = T("Hardening"), Type = "Reg", Path = path, Name = name, ValueKind = kind,
        Value = JsonSerializer.SerializeToElement(value), Title = $"{name} = {value}", Why = T("Windows hardening")
    };

    private static ManagementObject? Wmi(string ns, string query)
    {
        try { using var s = new ManagementObjectSearcher(ns, query); return s.Get().Cast<ManagementObject>().FirstOrDefault(); }
        catch { return null; }
    }

    public static (List<Check> List, int Score) Evaluate()
    {
        var l = new List<Check>();
        void Add(Func<Check> f) { try { l.Add(f()); } catch (Exception ex) { l.Add(new Check { Group = T("Other"), Title = T("Check failed"), State = CheckState.Unavailable, Detail = ex.Message }); } }

        // ---------------------------------------------------------------- Antivirus
        Add(() =>
        {
            var avs = new List<string>();
            var active = false;
            try
            {
                using var s = new ManagementObjectSearcher(@"root\SecurityCenter2", "SELECT displayName, productState FROM AntiVirusProduct");
                foreach (ManagementObject o in s.Get())
                {
                    var st = Convert.ToInt32(o["productState"]);
                    var on = ((st >> 12) & 0xF) == 1;
                    var upToDate = ((st >> 4) & 0xF) == 0;
                    active |= on;
                    avs.Add($"{o["displayName"]}: {(on ? T("active") : T("inactive"))}{(on && !upToDate ? T(" (outdated signatures)") : "")}");
                }
            }
            catch { }
            return new Check
            {
                Group = T("Antivirus"), Title = T("Antivirus active"), Weight = 3,
                State = active ? CheckState.Good : avs.Count == 0 ? CheckState.Unavailable : CheckState.Weak,
                Detail = avs.Count == 0 ? T("Could not query the Security Center.") : string.Join(" · ", avs),
                Recommendation = T("There must be an antivirus with real-time protection turned on.")
            };
        });
        var mp = Wmi(@"root\Microsoft\Windows\Defender", "SELECT * FROM MSFT_MpComputerStatus");
        var pref = Wmi(@"root\Microsoft\Windows\Defender", "SELECT * FROM MSFT_MpPreference");
        Add(() => new Check
        {
            Group = T("Antivirus"), Title = T("Defender: tamper protection"), Weight = 2,
            State = mp is null ? CheckState.Unavailable : mp["IsTamperProtected"] is true ? CheckState.Good : CheckState.Weak,
            Detail = mp is null ? T("Defender not available or no access.") : mp["IsTamperProtected"] is true ? T("On") : T("Off"),
            Recommendation = T("Stops malware from turning Defender off. Turn it on in Windows Security > Virus & threat protection > Manage settings.")
        });
        Add(() =>
        {
            var age = mp?["AntivirusSignatureAge"] is { } a ? Convert.ToInt32(a) : -1;
            return new Check
            {
                Group = T("Antivirus"), Title = T("Defender: signatures up to date"), Weight = 2,
                State = age < 0 ? CheckState.Unavailable : age <= 3 ? CheckState.Good : CheckState.Weak,
                Detail = age < 0 ? T("Not available") : age == 0 ? T("Updated today") : T("Age: {0} days", age),
                Recommendation = T("Signatures should be less than 3 days old. Run Windows Update.")
            };
        });
        Add(() =>
        {
            var pua = pref?["PUAProtection"] is { } p ? Convert.ToInt32(p) : -1;
            return new Check
            {
                Group = T("Antivirus"), Title = T("Blocking of potentially unwanted apps (PUA)"), Weight = 1,
                State = pua < 0 ? CheckState.Unavailable : pua == 1 ? CheckState.Good : CheckState.Weak,
                Detail = pua switch { 1 => T("On"), 2 => T("Audit only"), 0 => T("Off"), _ => T("Not available") },
                Recommendation = T("Blocks adware, miners and installer bundles."),
                Fixes = { CReg(@"HKLM:\SOFTWARE\Policies\Microsoft\Windows Defender", "PUAProtection", 1) }
            };
        });

        // ---------------------------------------------------------------- Network
        Add(() =>
        {
            var profiles = new[] { ("DomainProfile", T("Domain profile")), ("StandardProfile", T("Private profile")), ("PublicProfile", T("Public profile")) };
            var off = profiles.Where(p => Reg(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{p.Item1}", "EnableFirewall") is int v && v == 0).Select(p => p.Item2).ToList();
            var c = new Check
            {
                Group = T("Network and remote access"), Title = T("Firewall on in every profile"), Weight = 3,
                State = off.Count == 0 ? CheckState.Good : CheckState.Weak,
                Detail = off.Count == 0 ? T("On in Domain, Private and Public") : T("Off in: {0}", string.Join(", ", off)),
                Recommendation = T("The Windows firewall must be on in all three profiles.")
            };
            foreach (var (k, _) in profiles) c.Fixes.Add(CReg($@"HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{k}", "EnableFirewall", 1));
            return c;
        });
        Add(() =>
        {
            var deny = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections") is int v ? v : 1;
            var nla = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication") is int n ? n : 1;
            return new Check
            {
                Group = T("Network and remote access"), Title = T("Remote Desktop off"), Weight = 2,
                State = deny == 1 ? CheckState.Good : CheckState.Weak,
                Detail = deny == 1 ? T("Off") : nla == 1 ? T("ON (with Network Level Authentication)") : T("ON and WITHOUT Network Level Authentication"),
                Recommendation = T("If you do not use it, turn it off: it is one of the most attacked entry points."),
                Fixes = { CReg(@"HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections", 1) },
                FixWarning = T("You will not be able to connect to this computer with Remote Desktop.")
            };
        });
        Add(() =>
        {
            var ra = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Remote Assistance", "fAllowToGetHelp") is int v ? v : 1;
            return new Check
            {
                Group = T("Network and remote access"), Title = T("Remote Assistance off"), Weight = 1,
                State = ra == 0 ? CheckState.Good : CheckState.Weak, Detail = ra == 0 ? T("Off") : T("Allowed"),
                Recommendation = T("It is used in \"tech support\" scams. Turn it off if you do not need it."),
                Fixes = { CReg(@"HKLM:\SYSTEM\CurrentControlSet\Control\Remote Assistance", "fAllowToGetHelp", 0) }
            };
        });
        Add(() =>
        {
            var exists = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\mrxsmb10", "Start");
            var active = exists is int s && s != 4;
            var c = new Check
            {
                Group = T("Network and remote access"), Title = T("SMBv1 off"), Weight = 2,
                State = active ? CheckState.Weak : CheckState.Good,
                Detail = exists is null ? T("Not installed") : active ? T("The SMBv1 client is active") : T("Installed but disabled"),
                Recommendation = T("Obsolete protocol used by WannaCry. Remove it with: Disable-WindowsOptionalFeature -Online -FeatureName SMB1Protocol")
            };
            if (active) c.Fixes.Add(new Control { Id = "HARD-SMB1", Type = "Service", Service = "mrxsmb10", StartType = "Disabled", Title = T("Disable SMBv1"), Category = T("Hardening"), Why = "" });
            return c;
        });

        // ---------------------------------------------------------------- Accounts and credentials
        Add(() =>
        {
            var lua = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA") is int a ? a : 1;
            var prompt = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin") is int b ? b : 5;
            var secure = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop") is int c2 ? c2 : 1;
            var ok = lua == 1 && prompt != 0 && secure == 1;
            return new Check
            {
                Group = T("Accounts and credentials"), Title = T("Full User Account Control (UAC)"), Weight = 3,
                State = ok ? CheckState.Good : CheckState.Weak,
                Detail = lua != 1 ? T("UAC OFF: everything runs as administrator")
                        : prompt == 0 ? T("Elevates without asking") : secure != 1 ? T("The prompt does not use the secure desktop") : T("On, asks for confirmation on the secure desktop"),
                Recommendation = T("UAC on, asking for confirmation on the secure (dimmed) desktop."),
                Fixes =
                {
                    CReg(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 1),
                    CReg(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 5),
                    CReg(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop", 1),
                }
            };
        });
        Add(() =>
        {
            var type = ElevationType();
            return new Check
            {
                Group = T("Accounts and credentials"), Title = T("Daily use with a standard account"), Weight = 1,
                State = type == 1 ? CheckState.Good : CheckState.Info,
                Detail = type switch { 1 => T("Your account is standard"), 2 or 3 => T("Your account is an administrator (protected by UAC)"), _ => T("Unknown") },
                Recommendation = T("The safest setup is a standard account for daily use and an administrator account only for installing. With UAC on the risk is moderate.")
            };
        });
        Add(() =>
        {
            var ppl = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Lsa", "RunAsPPL") is int v ? v : 0;
            return new Check
            {
                Group = T("Accounts and credentials"), Title = T("LSA protection (RunAsPPL)"), Weight = 2,
                State = ppl is 1 or 2 ? CheckState.Good : CheckState.Weak,
                Detail = ppl is 1 or 2 ? T("On") : T("Off: tools like Mimikatz can read credentials from the LSASS memory"),
                Recommendation = T("Protects passwords in memory against credential theft."),
                Fixes = { CReg(@"HKLM:\SYSTEM\CurrentControlSet\Control\Lsa", "RunAsPPL", 1) },
                FixWarning = T("Requires a restart. Some old drivers or security add-ons might not load.")
            };
        });
        var dg = Wmi(@"root\Microsoft\Windows\DeviceGuard", "SELECT * FROM Win32_DeviceGuard");
        Add(() =>
        {
            var services = dg?["SecurityServicesRunning"] as uint[] ?? Array.Empty<uint>();
            var vbs = dg?["VirtualizationBasedSecurityStatus"] is { } v ? Convert.ToInt32(v) : -1;
            var hvci = services.Contains(2u);
            return new Check
            {
                Group = T("Accounts and credentials"), Title = T("Memory integrity (HVCI)"), Weight = 2,
                State = dg is null ? CheckState.Unavailable : hvci ? CheckState.Good : CheckState.Weak,
                Detail = dg is null ? T("Not available") : hvci ? T("On") : vbs == 2 ? T("VBS running but HVCI off") : T("Off"),
                Recommendation = T("Stops malicious or vulnerable drivers from loading into the kernel."),
                Fixes = { CReg(@"HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 1) },
                FixWarning = T("Requires a restart. Old incompatible drivers (some RGB, fan or anti-cheat ones) will stop loading; Windows will tell you which. Check it in Windows Security > Device security > Core isolation.")
            };
        });

        // ---------------------------------------------------------------- Boot and encryption
        Add(() =>
        {
            var sb = Reg(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled") is int v ? v : -1;
            return new Check
            {
                Group = T("Boot and encryption"), Title = T("Secure Boot"), Weight = 3,
                State = sb == 1 ? CheckState.Good : sb == 0 ? CheckState.Weak : CheckState.Unavailable,
                Detail = sb switch { 1 => T("On"), 0 => T("Off in the UEFI"), _ => T("Not available (legacy BIOS)") },
                Recommendation = T("Stops bootkits. It is turned on in the motherboard's UEFI settings (usually Boot > Secure Boot).")
            };
        });
        Add(() =>
        {
            var tpm = Wmi(@"root\CIMV2", "SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%Trusted Platform Module%'");
            return new Check
            {
                Group = T("Boot and encryption"), Title = T("TPM security chip"), Weight = 2,
                State = tpm is null ? CheckState.Weak : CheckState.Good,
                Detail = tpm?["Name"]?.ToString() ?? T("Not detected"),
                Recommendation = T("Needed for BitLocker and Windows Hello. On Intel boards it is called PTT; turn it on in the UEFI.")
            };
        });
        Add(() =>
        {
            var state = BitLocker(Environment.GetEnvironmentVariable("SystemDrive") ?? "C:");
            return new Check
            {
                Group = T("Boot and encryption"), Title = T("System drive encryption (BitLocker)"), Weight = 2,
                State = state switch { 1 or 3 or 5 => CheckState.Good, 2 => CheckState.Weak, _ => CheckState.Unavailable },
                Detail = state switch { 1 => T("Encrypted and protected"), 3 => T("Encrypting…"), 5 => T("Encrypted"), 2 => T("Not encrypted"), 6 => T("Protection suspended"), _ => T("Not available") },
                Recommendation = T("If your computer is stolen, without encryption all your files can be read. Turn it on in Settings > Privacy & security > Device encryption / BitLocker (save the recovery key).")
            };
        });

        // ---------------------------------------------------------------- System
        Add(() =>
        {
            DateTime? last = null;
            try
            {
                dynamic ses = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session")!)!;
                dynamic h = ses.CreateUpdateSearcher().QueryHistory(0, 1);
                foreach (dynamic e in h) { last = (DateTime)e.Date; break; }
            }
            catch { }
            var pause = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", "PauseUpdatesExpiryTime") as string;
            var paused = DateTime.TryParse(pause, System.Globalization.CultureInfo.CurrentCulture, System.Globalization.DateTimeStyles.None, out var until) && until > DateTime.UtcNow;
            var days = last is null ? -1 : (int)(DateTime.Now - last.Value.ToLocalTime()).TotalDays;
            return new Check
            {
                Group = T("System"), Title = T("Windows Update up to date"), Weight = 3,
                State = paused || days > 35 ? CheckState.Weak : days < 0 ? CheckState.Unavailable : CheckState.Good,
                Detail = (last is null ? T("No install history") : T("Last update installed: {0:d} ({1} days ago)", last.Value.ToLocalTime(), days))
                          + (paused ? T(" · UPDATES PAUSED until {0:d}", until) : ""),
                Recommendation = T("Install the security updates every month.")
            };
        });
        Add(() =>
        {
            var off = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled") as string;
            var pol = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen");
            var disabled = off?.Equals("Off", StringComparison.OrdinalIgnoreCase) == true || pol is int p && p == 0;
            return new Check
            {
                Group = T("System"), Title = T("SmartScreen for apps and files"), Weight = 2,
                State = disabled ? CheckState.Weak : CheckState.Good,
                Detail = disabled ? T("Off") : T("On"),
                Recommendation = T("Warns before running uncommon or malicious downloaded files."),
                Fixes = { CReg(@"HKLM:\SOFTWARE\Policies\Microsoft\Windows\System", "EnableSmartScreen", 1) }
            };
        });
        Add(() =>
        {
            var ps2 = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\PowerShell\1\PowerShellEngine", "PowerShellVersion") as string;
            return new Check
            {
                Group = T("System"), Title = T("PowerShell 2.0 removed"), Weight = 1,
                State = ps2 == "2.0" ? CheckState.Weak : CheckState.Good,
                Detail = ps2 == "2.0" ? T("Installed (allows evading logging and AMSI)") : T("Not installed"),
                Recommendation = T("Remove it with: Disable-WindowsOptionalFeature -Online -FeatureName MicrosoftWindowsPowerShellV2Root")
            };
        });
        Add(() =>
        {
            var v = Reg(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun") is int n ? n : 0;
            return new Check
            {
                Group = T("System"), Title = T("Drive AutoRun off"), Weight = 1,
                State = v == 255 ? CheckState.Good : CheckState.Weak,
                Detail = v == 255 ? T("Off on every drive") : T("Content may run when a USB/CD is connected"),
                Recommendation = T("Prevents infections from USB sticks."),
                Fixes = { CReg(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun", 255) }
            };
        });

        // ---------------------------------------------------------------- Certificates
        Add(() =>
        {
            var interceptors = new[] { "Superfish", "eDellRoot", "DSDTestProvider", "Fiddler", "mitmproxy", "Charles", "PortSwigger", "Burp", "Komodia",
                                       "Kaspersky", "Avast", "AVG", "ESET SSL", "Bitdefender", "NetFilter", "Sophos SSL", "Privdog", "Lenovo" };
            var found = new List<string>();
            foreach (var loc in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
            {
                using var st = new X509Store(StoreName.Root, loc);
                st.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                foreach (var c in st.Certificates)
                    if (interceptors.Any(i => c.Subject.Contains(i, StringComparison.OrdinalIgnoreCase)))
                        found.Add(c.GetNameInfo(X509NameType.SimpleName, false));
            }
            // Roots added only for your user (they do not come from Microsoft)
            var user = new List<string>();
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\SystemCertificates\Root\Certificates"))
            using (var st = new X509Store(StoreName.Root, StoreLocation.CurrentUser))
            {
                st.Open(OpenFlags.ReadOnly);
                foreach (var tp in k?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    var c = st.Certificates.Find(X509FindType.FindByThumbprint, tp, false).OfType<X509Certificate2>().FirstOrDefault();
                    user.Add(c?.GetNameInfo(X509NameType.SimpleName, false) ?? tp[..8]);
                }
            }
            var suspicious = user.Where(u => !u.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !u.Contains("ASP.NET", StringComparison.OrdinalIgnoreCase)).ToList();
            return new Check
            {
                Group = T("Browsing"), Title = T("No root certificates that intercept HTTPS"), Weight = 2,
                State = found.Count > 0 ? CheckState.Weak : suspicious.Count > 0 ? CheckState.Info : CheckState.Good,
                Detail = (found.Count > 0 ? T("Interception certificates: {0}. ", string.Join(", ", found.Distinct())) : T("No known interception certificate. "))
                          + (user.Count > 0 ? T("Roots added to your user: {0}", string.Join(", ", user.Distinct())) : T("No root added to your user.")),
                Recommendation = T("A root certificate installed by a program can read your HTTPS traffic (passwords included). Antivirus ones that \"scan HTTPS\" also weaken encryption. Review unknown ones in certmgr.msc.")
            };
        });

        var weighted = l.Where(c => c.State is CheckState.Good or CheckState.Weak).ToList();
        var total = weighted.Sum(c => c.Weight);
        var score = total == 0 ? 0 : (int)Math.Round(100.0 * weighted.Where(c => c.State == CheckState.Good).Sum(c => c.Weight) / total);
        return (l, score);
    }

    // ------------------------------------------------------------------ native helpers
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int ret);

    private static int ElevationType()
    {
        if (!Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_QUERY, out var t)) return 0;
        try { return GetTokenInformation(t, 18 /*TokenElevationType*/, out var v, 4, out _) ? v : 0; }
        finally { Native.CloseHandle(t); }
    }

    /// <summary>BitLocker state without administrator (shell property System.Volume.BitLockerProtection).</summary>
    private static int BitLocker(string drive)
    {
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            dynamic item = shell.NameSpace(17).ParseName(drive.TrimEnd('\\'));
            var v = item.ExtendedProperty("System.Volume.BitLockerProtection");
            return v is null ? 0 : Convert.ToInt32(v);
        }
        catch { return 0; }
    }
}
