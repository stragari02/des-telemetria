using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace DesTelemetria;

/// <summary>
/// Borderless loading window, centered and always on top, with the «breathing» logo.
/// The app shows it while it preloads resources (see <see cref="App"/>) and closes it with a fade.
/// </summary>
public sealed partial class LoadingScreen : Window
{
    private const int WidthDip = 420, HeightDip = 380;
    private readonly Stopwatch _visible = Stopwatch.StartNew();

    public LoadingScreen()
    {
        InitializeComponent();
        var p = OverlappedPresenter.Create();
        p.SetBorderAndTitleBar(false, false);
        p.IsResizable = false; p.IsMaximizable = false; p.IsMinimizable = false;
        p.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(p);
        AppWindow.Title = "des-telemetria";

        // Size in physical pixels according to the DPI, centered in the work area.
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = GetDpiForWindow(hwnd) / 96.0;
        var width = (int)(WidthDip * scale); var height = (int)(HeightDip * scale);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));

        // Windows 11 rounded corners (without a title bar DWM does not apply them by itself).
        var preference = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaCornerPreference, ref preference, sizeof(int));

        TxtStatus.Text = T("Starting…");
        ApplyTheme(Theme.Current);
        Root.Loaded += (_, _) => { FadeIn.Begin(); Breathe.Begin(); };
    }

    /// <summary>Colors of the saved theme: background, logo, breathing halo, texts and bar.</summary>
    private void ApplyTheme(Palette p)
    {
        for (var i = 0; i < LoadingBackground.GradientStops.Count && i < p.Loading.Length; i++) LoadingBackground.GradientStops[i].Color = p.Loading[i];
        for (var i = 0; i < LogoBrush.GradientStops.Count && i < p.Logo.Length; i++) LogoBrush.GradientStops[i].Color = p.Logo[i];
        byte[] alphas = { 0xCC, 0x55, 0x00 };
        for (var i = 0; i < HaloBrush.GradientStops.Count && i < alphas.Length; i++) HaloBrush.GradientStops[i].Color = Theme.WithAlpha(p.Halo, alphas[i]);
        ShieldPath.Stroke = Theme.Brush(p.Text); ShieldPath.Fill = Theme.Brush(p.Text, 0x26);
        CheckPath.Stroke = Theme.Brush(p.Text);
        Frame.BorderBrush = Theme.Brush(p.Text, 0x4D);
        Track.Background = Theme.Brush(p.Text, 0x33);
        BarBrush.GradientStops[0].Color = p.Accent; BarBrush.GradientStops[1].Color = p.Border;
        TxtTitle.Foreground = Theme.Brush(p.Text);
        TxtStatus.Foreground = Theme.Brush(p.TextSec);
        TxtStep.Foreground = Theme.Brush(p.TextTer);
    }

    /// <summary>Status text and progress (0–100). Call from the UI thread.</summary>
    public void Status(string text, double progress, string step = "")
    {
        TxtStatus.Text = text;
        TxtStep.Text = step;
        var a = new DoubleAnimation { To = 250 * Math.Clamp(progress, 0, 100) / 100, Duration = TimeSpan.FromMilliseconds(220), EnableDependentAnimation = true };
        Storyboard.SetTarget(a, Bar);
        Storyboard.SetTargetProperty(a, "Width");
        var sb = new Storyboard(); sb.Children.Add(a); sb.Begin();
    }

    /// <summary>Waits the minimum visible time (so it does not flicker), fades and closes.</summary>
    public async Task CloseAsync(int minimumMs = 1200)
    {
        var rest = minimumMs - (int)_visible.ElapsedMilliseconds;
        if (rest > 0) await Task.Delay(rest);
        var end = new TaskCompletionSource();
        FadeOut.Completed += (_, _) => end.TrySetResult();
        FadeOut.Begin();
        await Task.WhenAny(end.Task, Task.Delay(800));
        Breathe.Stop();
        Close();
    }

    private const int DwmwaCornerPreference = 33, DwmwcpRound = 2;
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
}
