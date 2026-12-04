using Microsoft.UI.Xaml;

namespace DesTelemetria;

public partial class App : Application
{
    public static bool IsAdmin { get; } = Core.Engine.IsAdmin();
    public static MainWindow? Shell { get; private set; }

    public App()
    {
        InitializeComponent();
        // With administrator, SeDebugPrivilege allows reading the path, user and modules of system and other users' processes.
        if (IsAdmin) Core.Native.EnableDebugPrivilege();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        // Data saved by the Spanish version (respaldos/, escaneo/, cuarentena/…) is moved to the new names once.
        Core.Migration.Run(Context.Root);
        Core.Lang.Init(Context.Root, Settings.Get("Language"));
        Theme.Initialize();   // saved theme (data/settings.json), before creating any window
        // Loading screen with the «breathing» logo while resources are preloaded (--no-splash skips it).
        LoadingScreen? loading = arguments.Any(a => a.Equals("--no-splash", StringComparison.OrdinalIgnoreCase) || a.Equals("--sin-pantalla", StringComparison.OrdinalIgnoreCase))
            ? null : new LoadingScreen();
        loading?.Activate();
        await Preload.Run((text, progress, step) => loading?.Status(text, progress, step));

        Shell = new MainWindow();
        Shell.Activate();
        if (loading is not null) await loading.CloseAsync();
        // --tool <id> · --processes · --detail <PID> · --find-hidden
        Shell.ProcessArguments(arguments);
    }
}
