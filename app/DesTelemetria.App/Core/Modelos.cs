using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesTelemetria.Core;

public enum Estado { OK, EXPUESTO, REVISAR, NA, ERROR }

/// <summary>Un control del catálogo (mismo esquema que catalogo.json usado por los scripts).</summary>
public sealed class Control
{
    public string Id { get; set; } = "";
    public string Categoria { get; set; } = "";
    public string Titulo { get; set; } = "";
    public string Severidad { get; set; } = "Baja";
    public string Nivel { get; set; } = "Recomendado";
    public string Tipo { get; set; } = "Manual";
    public string Porque { get; set; } = "";
    public string? Nota { get; set; }
    public string? RequiereRuta { get; set; }
    public bool? Admin { get; set; }

    // Reg
    public string? Path { get; set; }
    public string? Name { get; set; }
    public JsonElement? Valor { get; set; }
    public string? TipoValor { get; set; }
    // Servicio
    public string? Servicio { get; set; }
    public string? Inicio { get; set; }
    // Tarea
    public string? Tarea { get; set; }
    // Env
    public string? Variable { get; set; }
    // Firewall
    public string? Regla { get; set; }
    public string? ServicioFw { get; set; }
    // EventLog
    public string? Log { get; set; }
    // Texto
    public string? Archivo { get; set; }
    public string? Clave { get; set; }
    // FirewallPrograma
    public string? Programa { get; set; }
    // Inicio (Path/Name = clave StartupApproved y nombre del valor)
    public string? Comando { get; set; }
    // Metadatos del escáner
    public string? Origen { get; set; }
    public bool? Nuevo { get; set; }

    [JsonIgnore]
    public string ValorTexto => Valor is { } v
        ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()
        : "";

    [JsonIgnore]
    public bool RequiereAdmin => Admin ?? Tipo switch
    {
        "Reg" or "Inicio" => Path?.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) == true,
        "Servicio" or "Tarea" or "Firewall" or "FirewallPrograma" or "EventLog" => true,
        _ => false
    };

    [JsonIgnore]
    public bool EsManual => Tipo == "Manual" || Nivel == "Manual";

    [JsonIgnore]
    public bool EsSistema => Categoria.StartsWith("Windows", StringComparison.OrdinalIgnoreCase);
}

public sealed record ResultadoEstado(Estado Estado, string Actual, string Esperado);

public sealed class CatalogoArchivo
{
    public DateTime? Fecha { get; set; }
    public List<Control> Controles { get; set; } = new();
    /// <summary>Controles que solo se añaden si se detecta su software en el equipo (catálogo dinámico).</summary>
    public List<Regla>? Reglas { get; set; }

    public static readonly JsonSerializerOptions Opciones = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static CatalogoArchivo Leer(string ruta) =>
        JsonSerializer.Deserialize<CatalogoArchivo>(File.ReadAllText(ruta), Opciones)
        ?? throw new InvalidDataException(ruta + " vacío");

    /// <summary>Controles fijos + los de las reglas cuyo software está en este equipo.</summary>
    public static List<Control> Cargar(string ruta)
    {
        var c = Leer(ruta);
        var todos = new List<Control>(c.Controles);
        var vistos = todos.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        todos.AddRange(Core.Reglas.Expandir(c.Reglas).Where(x => vistos.Add(x.Id)));
        return todos;
    }

    public void Guardar(string ruta)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ruta)!);
        File.WriteAllText(ruta, JsonSerializer.Serialize(this, Opciones), new System.Text.UTF8Encoding(false));
    }
}
