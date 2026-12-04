using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>Model of a home page card.</summary>
public sealed class ToolCard : INotifyPropertyChanged
{
    public ToolCard(Tool h) { H = h; }

    public Tool H { get; }
    public string Name => H.Name;
    public string Description => H.Description;
    public string Glyph => H.Glyph;
    public string ActionText => H.QuickAction ?? "";
    public Visibility ActionVisibility => H.QuickAction is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AdminVisibility => !App.IsAdmin && H.AdminNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string AdminNote => H.AdminNote;

    private Summary? _summary;
    private bool _loading;

    public bool Loading
    {
        get => _loading;
        set { _loading = value; Notify(); Notify(nameof(LoadingVisibility)); Notify(nameof(ActionEnabled)); Notify(nameof(SummaryText)); }
    }

    public Visibility LoadingVisibility => _loading ? Visibility.Visible : Visibility.Collapsed;
    public bool ActionEnabled => !_loading;

    public Summary? Summary
    {
        get => _summary;
        set { _summary = value; Notify(nameof(SummaryText)); Notify(nameof(SummaryColor)); Notify(nameof(SummaryBackground)); }
    }

    public string SummaryText => _summary?.Text ?? (_loading ? T("Computing…") : T("No data"));

    public Brush SummaryColor => Resource((_summary?.Level ?? SummaryLevel.Neutral) switch
    {
        SummaryLevel.Good => "SystemFillColorSuccessBrush",
        SummaryLevel.Warning => "SystemFillColorCautionBrush",
        SummaryLevel.Critical => "SystemFillColorCriticalBrush",
        _ => "TextFillColorSecondaryBrush"
    });

    public Brush SummaryBackground => Resource((_summary?.Level ?? SummaryLevel.Neutral) switch
    {
        SummaryLevel.Good => "SystemFillColorSuccessBackgroundBrush",
        SummaryLevel.Warning => "SystemFillColorCautionBackgroundBrush",
        SummaryLevel.Critical => "SystemFillColorCriticalBackgroundBrush",
        _ => "ControlFillColorDefaultBrush"
    });

    private static Brush Resource(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
