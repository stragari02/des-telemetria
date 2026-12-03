using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace DesTelemetria.Core;

public sealed record Capacidad(string Clave, string Nombre, string Glifo);

/// <summary>Uso registrado por Windows de una capacidad (cámara, micrófono…) por una app.</summary>
public sealed class UsoCapacidad
{
    public Capacidad Cap { get; init; } = null!;
    public string App { get; init; } = "";
    public string? Ruta { get; init; }
    public bool Escritorio { get; init; }        // app de escritorio (no se puede denegar individualmente)
    public string? Permiso { get; init; }        // Allow / Deny (solo apps de la Store)
    public string ClaveRegistro { get; init; } = "";
    public DateTime? Inicio { get; init; }
    public DateTime? Fin { get; init; }
    public bool EnUso => Inicio is not null && Fin is null;
    public DateTime? UltimoUso => Fin ?? Inicio;
}

public sealed record EstadoCapacidad(Capacidad Cap, string Global, string Escritorio, string Equipo, List<UsoCapacidad> Usos);

/// <summary>
/// Lee el registro de acceso de Windows (CapabilityAccessManager\ConsentStore): qué app usó cada capacidad, cuándo y si
/// la está usando ahora (LastUsedTimeStop = 0). No requiere administrador.
/// </summary>
public static class PrivacidadUso
{
    public static readonly Capacidad[] Capacidades =
    {
        new("webcam", "Cámara", ""),
        new("microphone", "Micrófono", ""),
        new("location", "Ubicación", ""),
        new("graphicsCaptureProgrammatic", "Captura de pantalla", ""),
    };

    private const string Base = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
    public static string RutaHkcu(string cap, string? sub = null) => $@"HKCU:\{Base}\{cap}" + (sub is null ? "" : $@"\{sub}");

    public static List<EstadoCapacidad> Leer()
    {
        var res = new List<EstadoCapacidad>();
        using var cu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var lm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        foreach (var cap in Capacidades)
        {
            using var k = cu.OpenSubKey($@"{Base}\{cap.Clave}");
            using var kl = lm.OpenSubKey($@"{Base}\{cap.Clave}");
            var usos = new List<UsoCapacidad>();
            string global = k?.GetValue("Value") as string ?? "Allow";
            string escritorio = "Allow";
            if (k is not null)
            {
                foreach (var sub in k.GetSubKeyNames())
                {
                    using var s = k.OpenSubKey(sub);
                    if (s is null) continue;
                    if (sub.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
                    {
                        escritorio = s.GetValue("Value") as string ?? "Allow";
                        foreach (var app in s.GetSubKeyNames())
                        {
                            using var a = s.OpenSubKey(app);
                            if (a is null) continue;
                            var ruta = app.Replace('#', '\\');
                            usos.Add(new UsoCapacidad
                            {
                                Cap = cap, App = Path.GetFileName(ruta), Ruta = ruta, Escritorio = true,
                                ClaveRegistro = $@"{cap.Clave}\NonPackaged\{app}",
                                Inicio = Fecha(a.GetValue("LastUsedTimeStart")), Fin = Fecha(a.GetValue("LastUsedTimeStop"))
                            });
                        }
                    }
                    else
                    {
                        usos.Add(new UsoCapacidad
                        {
                            Cap = cap, App = NombrePaquete(sub), Ruta = sub, Escritorio = false,
                            Permiso = s.GetValue("Value") as string, ClaveRegistro = $@"{cap.Clave}\{sub}",
                            Inicio = Fecha(s.GetValue("LastUsedTimeStart")), Fin = Fecha(s.GetValue("LastUsedTimeStop"))
                        });
                    }
                }
            }
            res.Add(new EstadoCapacidad(cap, global, escritorio, kl?.GetValue("Value") as string ?? "Allow", usos));
        }
        return res;
    }

    private static DateTime? Fecha(object? v) => v switch
    {
        long l when l > 0 => DateTime.FromFileTime(l),
        _ => null
    };

    private static string NombrePaquete(string pfn)
    {
        var n = pfn.Split('_')[0];
        var i = n.LastIndexOf('.');
        // "Microsoft.WindowsCamera" -> "WindowsCamera"; nombres sin punto se dejan igual
        return i > 0 && i < n.Length - 1 ? n[(i + 1)..] : n;
    }

    /// <summary>Control de registro para cambiar un permiso (con respaldo mediante el Motor).</summary>
    public static Control ControlPermiso(string subclave, bool permitir, string titulo) => new()
    {
        Id = "PRIV-" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(subclave.ToLowerInvariant())))[..8],
        Categoria = "Privacidad en uso", Tipo = "Reg", Nivel = "Recomendado", Severidad = "Media",
        Path = $@"HKCU:\{Base}\{subclave}", Name = "Value", TipoValor = "String",
        Valor = System.Text.Json.JsonSerializer.SerializeToElement(permitir ? "Allow" : "Deny"),
        Titulo = titulo, Porque = "Permiso de privacidad de Windows."
    };

    public static string Relativo(DateTime? t)
    {
        if (t is null) return "nunca";
        var d = DateTime.Now - t.Value;
        return d.TotalMinutes < 1 ? "hace un momento"
             : d.TotalHours < 1 ? $"hace {(int)d.TotalMinutes} min"
             : d.TotalDays < 1 ? $"hace {(int)d.TotalHours} h"
             : d.TotalDays < 30 ? $"hace {(int)d.TotalDays} d"
             : t.Value.ToString("dd/MM/yyyy");
    }
}
