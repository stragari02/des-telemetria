using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public sealed record Capability(string Key, string Name, string Glyph);

/// <summary>Use of a capability (camera, microphone…) by an app, as recorded by Windows.</summary>
public sealed class CapabilityUse
{
    public Capability Cap { get; init; } = null!;
    public string App { get; init; } = "";
    public string? Path { get; init; }
    public bool Desktop { get; init; }           // desktop app (cannot be denied one by one)
    public string? Permission { get; init; }     // Allow / Deny (Store apps only)
    public string RegistryKey { get; init; } = "";
    public DateTime? Start { get; init; }
    public DateTime? Stop { get; init; }
    public bool InUse => Start is not null && Stop is null;
    public DateTime? LastUse => Stop ?? Start;
}

public sealed record CapabilityState(Capability Cap, string Global, string Desktop, string Machine, List<CapabilityUse> Uses);

/// <summary>
/// Reads the Windows access record (CapabilityAccessManager\ConsentStore): which app used each capability, when, and
/// whether it is using it now (LastUsedTimeStop = 0). Does not require administrator.
/// </summary>
public static class PrivacyUsage
{
    public static Capability[] Capabilities => new[]
    {
        new Capability("webcam", T("Camera"), ""),
        new Capability("microphone", T("Microphone"), ""),
        new Capability("location", T("Location"), ""),
        new Capability("graphicsCaptureProgrammatic", T("Screen capture"), ""),
    };

    private const string Base = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
    public static string HkcuPath(string cap, string? sub = null) => $@"HKCU:\{Base}\{cap}" + (sub is null ? "" : $@"\{sub}");

    public static List<CapabilityState> Read()
    {
        var res = new List<CapabilityState>();
        using var cu = Microsoft.Win32.RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var lm = Microsoft.Win32.RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        foreach (var cap in Capabilities)
        {
            using var k = cu.OpenSubKey($@"{Base}\{cap.Key}");
            using var kl = lm.OpenSubKey($@"{Base}\{cap.Key}");
            var uses = new List<CapabilityUse>();
            string global = k?.GetValue("Value") as string ?? "Allow";
            string desktop = "Allow";
            if (k is not null)
            {
                foreach (var sub in k.GetSubKeyNames())
                {
                    using var s = k.OpenSubKey(sub);
                    if (s is null) continue;
                    if (sub.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
                    {
                        desktop = s.GetValue("Value") as string ?? "Allow";
                        foreach (var app in s.GetSubKeyNames())
                        {
                            using var a = s.OpenSubKey(app);
                            if (a is null) continue;
                            var path = app.Replace('#', '\\');
                            uses.Add(new CapabilityUse
                            {
                                Cap = cap, App = System.IO.Path.GetFileName(path), Path = path, Desktop = true,
                                RegistryKey = $@"{cap.Key}\NonPackaged\{app}",
                                Start = Date(a.GetValue("LastUsedTimeStart")), Stop = Date(a.GetValue("LastUsedTimeStop"))
                            });
                        }
                    }
                    else
                    {
                        uses.Add(new CapabilityUse
                        {
                            Cap = cap, App = PackageName(sub), Path = sub, Desktop = false,
                            Permission = s.GetValue("Value") as string, RegistryKey = $@"{cap.Key}\{sub}",
                            Start = Date(s.GetValue("LastUsedTimeStart")), Stop = Date(s.GetValue("LastUsedTimeStop"))
                        });
                    }
                }
            }
            res.Add(new CapabilityState(cap, global, desktop, kl?.GetValue("Value") as string ?? "Allow", uses));
        }
        return res;
    }

    private static DateTime? Date(object? v) => v switch
    {
        long l when l > 0 => DateTime.FromFileTime(l),
        _ => null
    };

    private static string PackageName(string pfn)
    {
        var n = pfn.Split('_')[0];
        var i = n.LastIndexOf('.');
        // "Microsoft.WindowsCamera" -> "WindowsCamera"; names without a dot stay the same
        return i > 0 && i < n.Length - 1 ? n[(i + 1)..] : n;
    }

    /// <summary>Registry control to change a permission (with a backup through the Engine).</summary>
    public static Control PermissionControl(string subkey, bool allow, string title) => new()
    {
        Id = "PRIV-" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(subkey.ToLowerInvariant())))[..8],
        Category = T("Privacy in use"), Type = "Reg", Level = "Recommended", Severity = "Medium",
        Path = $@"HKCU:\{Base}\{subkey}", Name = "Value", ValueKind = "String",
        Value = System.Text.Json.JsonSerializer.SerializeToElement(allow ? "Allow" : "Deny"),
        Title = title, Why = T("Windows privacy permission.")
    };

    public static string Relative(DateTime? t)
    {
        if (t is null) return T("never");
        var d = DateTime.Now - t.Value;
        return d.TotalMinutes < 1 ? T("a moment ago")
             : d.TotalHours < 1 ? T("{0} min ago", (int)d.TotalMinutes)
             : d.TotalDays < 1 ? T("{0} h ago", (int)d.TotalHours)
             : d.TotalDays < 30 ? T("{0} d ago", (int)d.TotalDays)
             : t.Value.ToString("d");
    }
}
