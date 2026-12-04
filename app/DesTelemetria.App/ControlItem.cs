using System.ComponentModel;
using System.Runtime.CompilerServices;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>List row: a catalog control with its current state and the state the user wants.</summary>
public sealed class ControlItem : INotifyPropertyChanged
{
    public ControlItem(Control c) { C = c; }

    public Control C { get; }
    public string Id => C.Id;
    public string Title => C.Title;
    public string Subtitle => $"{C.Id}  ·  {CategoryText(C.Category)}";
    public string Level => C.Level;
    public string LevelText => T(C.Level);
    public string Severity => C.Severity;
    public string SeverityText => T(C.Severity);

    /// <summary>Category as shown in lists: «Scan - Services» → «Services», «Windows - Ads» → «Windows · Ads».</summary>
    public static string CategoryText(string category)
    {
        var c = T(category);
        foreach (var prefix in new[] { T("Scan - "), "Scan - " }) if (c.StartsWith(prefix)) return c[prefix.Length..];
        return c.Replace("Windows - ", "Windows · ");
    }

    private Status _status = Status.NA;
    public Status Status => _status;
    public string Current { get; private set; } = "";
    public string Expected { get; private set; } = "";
    public bool HasBackup { get; private set; }

    public void Update(StatusResult r, bool hasBackup)
    {
        _status = r.Status; Current = r.Current; Expected = r.Expected; HasBackup = hasBackup;
        _desired = r.Status == Status.OK;
        Notify(null); // refreshes every property
    }

    private bool _desired;
    /// <summary>true = telemetry blocked (control applied).</summary>
    public bool Desired
    {
        get => _desired;
        set
        {
            if (_desired == value) return;
            _desired = value;
            Notify(); Notify(nameof(Pending)); Notify(nameof(PendingVisibility));
        }
    }

    public bool Protected => _status == Status.OK;
    public bool Pending => CanToggle && _desired != Protected;

    public bool CanToggle =>
        !C.IsManual
        && _status is Status.OK or Status.EXPOSED
        && (!C.RequiresAdmin || App.IsAdmin)
        && (_status == Status.EXPOSED || HasBackup);

    public string BlockReason =>
        C.IsManual ? T("It is configured by hand inside the app (see detail).")
        : _status == Status.NA ? T("Does not apply on this computer.")
        : C.RequiresAdmin && !App.IsAdmin ? T("Requires running the app as administrator.")
        : _status == Status.OK && !HasBackup ? T("It was already protected before; there is no backup to restore.")
        : _status == Status.OK ? T("Turn off to restore the original value.") : T("Turn on to block.");

    public string StatusText => _status switch
    {
        Status.OK => T("Protected"),
        Status.EXPOSED => T("Exposed"),
        Status.REVIEW => T("Review"),
        Status.NA => T("N/A"),
        _ => T("Error")
    };

    public Visibility ToggleVisibility => !C.IsManual && _status != Status.NA ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ManualVisibility => C.IsManual ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PendingVisibility => Pending ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AdminVisibility => C.RequiresAdmin ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NewVisibility => C.New == true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ScanVisibility => C.Source == "Scan" ? Visibility.Visible : Visibility.Collapsed;

    public Brush StatusBackground => Resource(_status switch
    {
        Status.OK => "SystemFillColorSuccessBackgroundBrush",
        Status.EXPOSED or Status.ERROR => "SystemFillColorCriticalBackgroundBrush",
        Status.REVIEW => "SystemFillColorCautionBackgroundBrush",
        _ => "SystemFillColorSolidNeutralBackgroundBrush"
    });

    public Brush StatusColor => Resource(_status switch
    {
        Status.OK => "SystemFillColorSuccessBrush",
        Status.EXPOSED or Status.ERROR => "SystemFillColorCriticalBrush",
        Status.REVIEW => "SystemFillColorCautionBrush",
        _ => "TextFillColorTertiaryBrush"
    });

    public Brush SeverityColor => Resource(C.Severity switch
    {
        "High" => "SystemFillColorCriticalBrush",
        "Medium" => "SystemFillColorCautionBrush",
        _ => "ControlStrongStrokeColorDefaultBrush"
    });

    private static Brush Resource(string key) =>
        Application.Current.Resources.TryGetValue(key, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
