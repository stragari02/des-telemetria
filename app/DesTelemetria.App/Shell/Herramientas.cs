using DesTelemetria.Core;
using Microsoft.UI.Xaml;

namespace DesTelemetria;

public enum NivelResumen { Neutro, Bien, Aviso, Critico }

/// <summary>Estado breve que muestra la tarjeta de una herramienta en el inicio.</summary>
public sealed record Resumen(string Texto, NivelResumen Nivel = NivelResumen.Neutro);

/// <summary>Contrato opcional de la vista de una herramienta: el shell la activa al mostrarla y la desactiva al ocultarla.</summary>
public interface IVistaHerramienta
{
    void Activar();
    void Desactivar();
    /// <summary>Cambios sin aplicar que se perderían al relanzar o cerrar.</summary>
    int CambiosPendientes => 0;
    /// <summary>Vuelve a cargar datos (p. ej. tras ejecutar la acción rápida desde el inicio).</summary>
    void Recargar() { }
}

/// <summary>Definición de una herramienta. Añadir una herramienta nueva = registrarla en <see cref="Herramientas.Todas"/>.</summary>
public sealed class Herramienta
{
    public required string Id { get; init; }
    public required string Nombre { get; init; }
    public required string Categoria { get; init; }
    public required string Glifo { get; init; }
    public required string Descripcion { get; init; }
    /// <summary>Qué se pierde sin administrador (vacío = funciona igual sin elevar).</summary>
    public string NotaAdmin { get; init; } = "";
    public required Func<FrameworkElement> Crear { get; init; }
    /// <summary>Calcula el resumen de la tarjeta. Se ejecuta en segundo plano.</summary>
    public Func<Resumen>? Resumen { get; init; }
    /// <summary>Texto y acción del botón rápido de la tarjeta (p. ej. «Escanear»). Se ejecuta en segundo plano.</summary>
    public string? AccionRapida { get; init; }
    public Func<Resumen>? EjecutarAccion { get; init; }
}

/// <summary>Estado compartido por todas las herramientas.</summary>
public static class Contexto
{
    public static string Raiz { get; } = BuscarRaiz();
    public static Respaldos Respaldos { get; } = new(Path.Combine(Raiz, "respaldos"));
    public static string Escaneo => Path.Combine(Raiz, "escaneo");

    // Lazy<T> (seguro entre hilos): la pantalla de carga los pide en paralelo con los resúmenes.
    private static readonly Lazy<List<Control>> _catalogo = new(() => CatalogoArchivo.Cargar(Path.Combine(Raiz, "catalogo.json")));
    public static List<Control> Catalogo => _catalogo.Value;

    private static readonly Lazy<Firmas> _firmas = new(() =>
        File.Exists(Path.Combine(Raiz, "firmas.json")) ? Firmas.Cargar(Path.Combine(Raiz, "firmas.json")) : new Firmas());
    public static Firmas Firmas => _firmas.Value;

    private static string BuscarRaiz()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "catalogo.json")) && File.Exists(Path.Combine(d.FullName, "Auditar.ps1")))
                return d.FullName;
        return AppContext.BaseDirectory;
    }
}

public static class Categorias
{
    public const string Privacidad = "Privacidad";
    public const string Seguridad = "Seguridad";
    public const string Sistema = "Sistema";
    public const string Apariencia = "Apariencia";
    public static readonly string[] Orden = { Privacidad, Seguridad, Sistema, Apariencia };

    public static string Descripcion(string c) => c switch
    {
        Privacidad => "Qué datos salen de tu equipo y quién accede a tu cámara, micrófono y ubicación",
        Seguridad => "Dónde se esconde el software no deseado y qué protecciones de Windows faltan",
        Sistema => "Qué se ejecuta, cuánto ocupa y en qué estado están tus discos y actualizaciones; todo cambio se puede deshacer",
        Apariencia => "Los colores de la app",
        _ => ""
    };
}

/// <summary>Registro de herramientas. El inicio se construye a partir de esta lista.</summary>
public static class Herramientas
{
    public static IReadOnlyList<Herramienta> Todas { get; } = new List<Herramienta>
    {
        new()
        {
            Id = "telemetria", Nombre = "Telemetría", Categoria = Categorias.Privacidad, Glifo = "",
            Descripcion = "Audita y desactiva la telemetría de Windows y de tus apps, con respaldo para revertir.",
            NotaAdmin = "Sin administrador solo se pueden cambiar los controles de usuario.",
            Crear = () => new TelemetriaView(),
            Resumen = TelemetriaView.CalcularResumen,
            AccionRapida = "Escanear apps", EjecutarAccion = TelemetriaView.EscanearDesdeInicio,
        },
        new()
        {
            Id = "red", Nombre = "Red", Categoria = Categorias.Privacidad, Glifo = "",
            Descripcion = "Qué apps se conectan a Internet y a dónde. Marca las que se conectan por primera vez y bloquea las que quieras.",
            NotaAdmin = "Sin administrador no se puede bloquear ni ver la ruta de las apps del sistema.",
            Crear = () => new RedView(),
            Resumen = RedView.CalcularResumen,
        },
        new()
        {
            Id = "dns", Nombre = "Consultas DNS por app", Categoria = Categorias.Privacidad, Glifo = "",
            Descripcion = "A qué dominios intenta conectarse cada programa (estilo Wireshark, sin drivers). Marca los de telemetría y anuncios.",
            NotaAdmin = "Activar el registro DNS de Windows y bloquear apps requiere administrador.",
            Crear = () => new DnsView(),
            Resumen = DnsView.CalcularResumen,
        },
        new()
        {
            Id = "metadatos", Nombre = "Limpiador de metadatos", Categoria = Categorias.Privacidad, Glifo = "",
            Descripcion = "Qué revelan tus fotos y documentos (GPS, cámara, autor, empresa) y crea copias limpias sin tocar el original (estilo ExifTool).",
            Crear = () => new MetadatosView(),
            Resumen = MetadatosView.CalcularResumen,
        },
        new()
        {
            Id = "privacidad", Nombre = "Privacidad en uso", Categoria = Categorias.Privacidad, Glifo = "",
            Descripcion = "Qué apps usaron la cámara, el micrófono, la ubicación o la captura de pantalla, cuándo, y cuáles lo hacen ahora.",
            Crear = () => new PrivacidadView(),
            Resumen = PrivacidadView.CalcularResumen,
        },
        new()
        {
            Id = "persistencia", Nombre = "Persistencia", Categoria = Categorias.Seguridad, Glifo = "",
            Descripcion = "Todo lo que arranca solo: Run, Inicio, servicios, tareas, Winlogon, IFEO, LSA, WMI, extensiones y COM. Marca lo sospechoso.",
            NotaAdmin = "Sin administrador algunas fuentes no se leen y no se pueden deshabilitar servicios.",
            Crear = () => new PersistenciaView(),
            Resumen = PersistenciaView.CalcularResumen,
            AccionRapida = "Analizar", EjecutarAccion = PersistenciaView.AnalizarDesdeInicio,
        },
        new()
        {
            Id = "endurecimiento", Nombre = "Endurecimiento", Categoria = Categorias.Seguridad, Glifo = "",
            Descripcion = "Puntuación de las protecciones de Windows: antivirus, firewall, UAC, LSA, HVCI, Secure Boot, BitLocker, actualizaciones y certificados.",
            NotaAdmin = "Sin administrador se puede revisar todo, pero no corregir.",
            Crear = () => new EndurecimientoView(),
            Resumen = EndurecimientoView.CalcularResumen,
        },
        new()
        {
            Id = "eventos", Nombre = "Eventos de seguridad", Categoria = Categorias.Seguridad, Glifo = "",
            Descripcion = "Línea de tiempo de lo sospechoso: registros borrados, cuentas creadas, servicios y tareas nuevos, alertas de Defender y accesos remotos.",
            NotaAdmin = "Sin administrador no se lee el registro de seguridad (cuentas, inicios fallidos, borrado de registros).",
            Crear = () => new EventosView(),
            Resumen = EventosView.CalcularResumen,
        },
        new()
        {
            Id = "redlocal", Nombre = "Escáner de red local", Categoria = Categorias.Seguridad, Glifo = "",
            Descripcion = "Descubre los dispositivos de tu red y sus puertos abiertos (estilo Nmap). Marca servicios peligrosos y dispositivos nuevos.",
            Crear = () => new RedLocalView(),
            Resumen = RedLocalView.CalcularResumen,
            AccionRapida = "Escanear", EjecutarAccion = RedLocalView.EscanearDesdeInicio,
        },
        new()
        {
            Id = "archivos", Nombre = "Analizador de archivos", Categoria = Categorias.Seguridad, Glifo = "",
            Descripcion = "Ejecutables y scripts en Descargas, Temp e Inicio: hash, firma, origen de descarga, trucos de malware y análisis con Defender.",
            Crear = () => new ArchivosView(),
            Resumen = ArchivosView.CalcularResumen,
            AccionRapida = "Analizar", EjecutarAccion = ArchivosView.AnalizarDesdeInicio,
        },
        new()
        {
            Id = "limpieza", Nombre = "Limpiador de PC", Categoria = Categorias.Sistema, Glifo = "",
            Descripcion = "Libera espacio: temporales, cachés de navegadores y apps, volcados, informes de errores, Windows Update y papelera.",
            NotaAdmin = "Sin administrador no se limpian los temporales del sistema ni Windows Update.",
            Crear = () => new LimpiezaView(),
            Resumen = LimpiezaView.CalcularResumen,
        },
        new()
        {
            Id = "espacio", Nombre = "Espacio en disco", Categoria = Categorias.Sistema, Glifo = "",
            Descripcion = "Duplicados, node_modules y .venv de proyectos abandonados, carpetas vacías, archivos grandes y lo que más ocupa. Todo a la papelera, con deshacer.",
            Crear = () => new EspacioView(),
            Resumen = EspacioView.CalcularResumen,
            AccionRapida = "Analizar", EjecutarAccion = EspacioView.AnalizarDesdeInicio,
        },
        new()
        {
            Id = "accesos", Nombre = "Accesos y rutas", Categoria = Categorias.Sistema, Glifo = "",
            Descripcion = "Accesos directos y enlaces rotos, carpetas inexistentes o repetidas en el PATH y programas desinstalados que siguen en la lista de Windows.",
            NotaAdmin = "Sin administrador no se corrige el PATH del sistema ni los accesos del menú Inicio de todos los usuarios.",
            Crear = () => new AccesosView(),
            Resumen = AccesosView.CalcularResumen,
        },
        new()
        {
            Id = "salud", Nombre = "Salud del sistema", Categoria = Categorias.Sistema, Glifo = "",
            Descripcion = "Estado y desgaste de los discos, espacio libre, reinicio pendiente, actualizaciones de Windows y de tus programas, y errores graves del sistema.",
            NotaAdmin = "Sin administrador no se leen el desgaste ni la temperatura de los discos, ni se reparan los archivos de Windows.",
            Crear = () => new SaludView(),
            Resumen = SaludView.CalcularResumen,
        },
        new()
        {
            Id = "sesiones", Nombre = "Sesiones guardadas", Categoria = Categorias.Sistema, Glifo = "",
            Descripcion = "Todo lo que han cambiado las herramientas, agrupado por sesión. Restaura una sesión completa o cambio a cambio, y crea puntos de restauración.",
            NotaAdmin = "Sin administrador no se restauran servicios, tareas, firewall ni claves HKLM, ni se crean puntos de restauración.",
            Crear = () => new SesionesView(),
            Resumen = SesionesView.CalcularResumen,
        },
        new()
        {
            Id = "procesos", Nombre = "Procesos", Categoria = Categorias.Sistema, Glifo = "",
            Descripcion = "Todos los procesos en vivo: origen, firma, memoria, módulos cargados, red y búsqueda de procesos ocultos.",
            NotaAdmin = "Sin administrador no se ven la ruta, el usuario ni los módulos de los procesos del sistema.",
            Crear = () => new ProcesosView(),
            Resumen = ProcesosView.CalcularResumen,
        },
        new()
        {
            Id = "temas", Nombre = "Temas", Categoria = Categorias.Apariencia, Glifo = "",
            Descripcion = "Elige los colores de la app: Luna de Ciruela, Niebla de Fiordo, Brote de Ámbar o Grulla de Papel. Cambio al instante.",
            Crear = () => new TemasView(),
            Resumen = TemasView.CalcularResumen,
        },
    };

    public static Herramienta? Buscar(string id) => Todas.FirstOrDefault(h => h.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}
