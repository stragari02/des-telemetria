using System.ComponentModel;
using System.Runtime.CompilerServices;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;

namespace DesTelemetria;

/// <summary>Row of the Processes tab. It only notifies the properties that change so the list is not reloaded.</summary>
public sealed class ProcessItem : INotifyPropertyChanged
{
    public ProcessItem(Sample m) { Pid = m.Pid; Created = m.Created; Name = m.Name; Ppid = m.Ppid; }

    public int Pid { get; }
    public long Created { get; }
    public int Ppid { get; private set; }
    public string Name { get; }
    public string PidText => Pid.ToString();

    // static (filled once)
    public ProcessInfo? Info { get; private set; }
    public string Path => Info?.Path ?? (Info?.AccessDenied == true ? T("(access denied: requires administrator)") : Info?.Kernel == true ? T("(Windows kernel)") : "");
    public string User => Info?.User is { } u ? (u.Contains('\\') ? u[(u.IndexOf('\\') + 1)..] : u) : "";
    public string Company => Info?.Company ?? "";

    public void SetInfo(ProcessInfo i)
    {
        Info = i;
        Notify(nameof(Path)); Notify(nameof(User)); Notify(nameof(Company));
        Notify(nameof(ProtectedVis)); Notify(nameof(ElevatedVis)); Notify(nameof(LocationVis)); Notify(nameof(LocationText));
    }

    // dynamic
    public double Cpu { get; private set; }
    public long Memory { get; private set; }     // private working set (like Task Manager)
    public int Connections { get; private set; }
    public Sample? Last { get; private set; }

    public string CpuText => Cpu < 0.05 ? "0" : Cpu.ToString(Cpu < 10 ? "0.0" : "0");
    public string MemoryText => Processes.Bytes(Memory);
    public string ConnectionsText => Connections == 0 ? "" : Connections.ToString();

    public void Update(Sample m, double cpu, int connections)
    {
        Last = m;
        if (Ppid != m.Ppid) { Ppid = m.Ppid; }
        if (Math.Abs(Cpu - cpu) > 0.04) { Cpu = cpu; Notify(nameof(CpuText)); }
        if (Memory != m.PrivateWs) { Memory = m.PrivateWs; Notify(nameof(MemoryText)); }
        if (Connections != connections) { Connections = connections; Notify(nameof(ConnectionsText)); }
    }

    // signature (computed in the background)
    public SignatureResult? SignatureResult { get; private set; }
    public string Signature => SignatureResult?.Text ?? "";
    public bool Unsigned => SignatureResult?.IsBad == true;
    public void SetSignature(SignatureResult f) { SignatureResult = f; Notify(nameof(Signature)); Notify(nameof(UnsignedVis)); }

    // marks
    private bool _telemetry, _hidden;
    public bool Telemetry { get => _telemetry; set { _telemetry = value; Notify(nameof(TelemetryVis)); } }
    public bool Hidden { get => _hidden; set { _hidden = value; Notify(nameof(HiddenVis)); } }

    public bool InTemp => Path.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase);
    public bool InProfile => Path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || Path.Contains(@"\Users\", StringComparison.OrdinalIgnoreCase);

    public Visibility TelemetryVis => _telemetry ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HiddenVis => _hidden ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnsignedVis => Unsigned ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProtectedVis => Info?.Protected == true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ElevatedVis => Info?.Integrity == T("High (elevated)") ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LocationVis => InTemp || InProfile ? Visibility.Visible : Visibility.Collapsed;
    public string LocationText => InTemp ? "Temp" : T("Profile");

    public bool Matches(string q) =>
        Name.Contains(q, StringComparison.OrdinalIgnoreCase) || PidText == q
        || Path.Contains(q, StringComparison.OrdinalIgnoreCase) || User.Contains(q, StringComparison.OrdinalIgnoreCase)
        || Company.Contains(q, StringComparison.OrdinalIgnoreCase);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
