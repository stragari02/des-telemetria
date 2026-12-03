using Microsoft.UI.Xaml;

namespace DesTelemetria;

public partial class App : Application
{
    public static bool EsAdmin { get; } = Core.Motor.EsAdmin();
    public static MainWindow? Shell { get; private set; }

    public App()
    {
        InitializeComponent();
        // Con administrador, SeDebugPrivilege permite leer ruta, usuario y módulos de procesos del sistema y de otros usuarios.
        if (EsAdmin) Core.Nativo.HabilitarDepuracion();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var argumentos = Environment.GetCommandLineArgs();
        Tema.Inicializar();   // tema guardado (escaneo/tema.json), antes de crear cualquier ventana
        // Pantalla de carga con el logo «respirando» mientras se precargan recursos (--sin-pantalla la omite).
        PantallaCarga? carga = argumentos.Any(a => a.Equals("--sin-pantalla", StringComparison.OrdinalIgnoreCase)) ? null : new PantallaCarga();
        carga?.Activate();
        await Precarga.Ejecutar((texto, progreso, paso) => carga?.Estado(texto, progreso, paso));

        Shell = new MainWindow();
        Shell.Activate();
        if (carga is not null) await carga.CerrarAsync();
        // --herramienta <id> · --procesos · --detalle <PID> · --buscar-ocultos
        Shell.ProcesarArgumentos(argumentos);
    }
}
