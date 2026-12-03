using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace DesTelemetria;

/// <summary>
/// Ventana de carga sin bordes, centrada y siempre visible, con el logo «respirando».
/// La app la muestra mientras precarga recursos (ver <see cref="App"/>) y la cierra con un fundido.
/// </summary>
public sealed partial class PantallaCarga : Window
{
    private const int AnchoDip = 420, AltoDip = 380;
    private readonly Stopwatch _visible = Stopwatch.StartNew();

    public PantallaCarga()
    {
        InitializeComponent();
        var p = OverlappedPresenter.Create();
        p.SetBorderAndTitleBar(false, false);
        p.IsResizable = false; p.IsMaximizable = false; p.IsMinimizable = false;
        p.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(p);
        AppWindow.Title = "des-telemetria";

        // Tamaño en píxeles físicos según el DPI, y centrada en el área de trabajo.
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var escala = GetDpiForWindow(hwnd) / 96.0;
        var ancho = (int)(AnchoDip * escala); var alto = (int)(AltoDip * escala);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - ancho) / 2, area.Y + (area.Height - alto) / 2, ancho, alto));

        // Esquinas redondeadas de Windows 11 (sin barra de título DWM no las aplica solo).
        var preferencia = DwmwcpRedondo;
        _ = DwmSetWindowAttribute(hwnd, DwmwaPreferenciaEsquinas, ref preferencia, sizeof(int));

        AplicarTema(Tema.Actual);
        Raiz.Loaded += (_, _) => { Entrada.Begin(); Respirar.Begin(); };
    }

    /// <summary>Colores del tema guardado: fondo, logo, halo que respira, textos y barra.</summary>
    private void AplicarTema(Paleta p)
    {
        for (var i = 0; i < FondoCarga.GradientStops.Count && i < p.Carga.Length; i++) FondoCarga.GradientStops[i].Color = p.Carga[i];
        for (var i = 0; i < LogoBrush.GradientStops.Count && i < p.Logo.Length; i++) LogoBrush.GradientStops[i].Color = p.Logo[i];
        byte[] alfas = { 0xCC, 0x55, 0x00 };
        for (var i = 0; i < HaloBrush.GradientStops.Count && i < alfas.Length; i++) HaloBrush.GradientStops[i].Color = Tema.ConAlfa(p.Halo, alfas[i]);
        Escudo.Stroke = Tema.Pincel(p.Texto); Escudo.Fill = Tema.Pincel(p.Texto, 0x26);
        Marca.Stroke = Tema.Pincel(p.Texto);
        Marco.BorderBrush = Tema.Pincel(p.Texto, 0x4D);
        Pista.Background = Tema.Pincel(p.Texto, 0x33);
        BarraBrush.GradientStops[0].Color = p.Acento; BarraBrush.GradientStops[1].Color = p.Borde;
        TxtTitulo.Foreground = Tema.Pincel(p.Texto);
        TxtEstado.Foreground = Tema.Pincel(p.TextoSec);
        TxtPaso.Foreground = Tema.Pincel(p.TextoTer);
    }

    /// <summary>Texto de estado y progreso (0–100). Llamar desde el hilo de la interfaz.</summary>
    public void Estado(string texto, double progreso, string paso = "")
    {
        TxtEstado.Text = texto;
        TxtPaso.Text = paso;
        var a = new DoubleAnimation { To = 250 * Math.Clamp(progreso, 0, 100) / 100, Duration = TimeSpan.FromMilliseconds(220), EnableDependentAnimation = true };
        Storyboard.SetTarget(a, Barra);
        Storyboard.SetTargetProperty(a, "Width");
        var sb = new Storyboard(); sb.Children.Add(a); sb.Begin();
    }

    /// <summary>Espera el tiempo mínimo visible (para que no parpadee), funde y cierra.</summary>
    public async Task CerrarAsync(int minimoMs = 1200)
    {
        var resto = minimoMs - (int)_visible.ElapsedMilliseconds;
        if (resto > 0) await Task.Delay(resto);
        var fin = new TaskCompletionSource();
        Salida.Completed += (_, _) => fin.TrySetResult();
        Salida.Begin();
        await Task.WhenAny(fin.Task, Task.Delay(800));
        Respirar.Stop();
        Close();
    }

    private const int DwmwaPreferenciaEsquinas = 33, DwmwcpRedondo = 2;
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int atributo, ref int valor, int tamano);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
}
