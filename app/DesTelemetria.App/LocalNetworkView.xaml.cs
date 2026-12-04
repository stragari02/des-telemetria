using System.Collections.ObjectModel;
using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static DesTelemetria.Ui;

namespace DesTelemetria;

public sealed class DeviceItem
{
    public DeviceItem(Device d) { D = d; }
    public Device D { get; }
    public string IpText => D.Ip;
    public string KindText => D.Kind;
    public string NameMac => string.Join("  ·  ", new[]
    {
        D.Name,
        D.Mac is null ? null : $"MAC {D.Mac}" + (LocalNetwork.RandomMac(D.Mac) ? " " + T("(random)") : "")
    }.Where(x => x is not null));
    public string PortsText => D.Ports.Count == 0 ? T("no open ports") : string.Join(" ", D.Ports.Select(p => $"{p.Port}/{p.Service}"));
    public Visibility NewVis => D.New ? Visibility.Visible : Visibility.Collapsed;
    public string Glyph =>
        D.IsThisComputer ? ""
        : D.IsGateway ? ""
        : D.Kind == T("Printer") ? ""
        : D.Kind == T("IP camera / recorder") ? ""
        : D.Kind == T("Chromecast / Smart TV") ? ""
        : D.Kind == T("Android / TV (ADB)") ? ""
        : D.Kind == T("Windows PC") ? ""
        : D.Kind.Contains("NAS") ? ""
        : "";
    public Brush RiskColor => R(D.Risk switch { FindingLevel.Critical => "SystemFillColorCriticalBrush", FindingLevel.Warning => "SystemFillColorCautionBrush", _ => "ControlStrongStrokeColorDefaultBrush" });
}

/// <summary>Local network scanner tool: devices, open ports and dangerous services.</summary>
public sealed partial class LocalNetworkView : UserControl, IToolView
{
    public ObservableCollection<DeviceItem> Devices { get; } = new();
    private bool _busy;

    public LocalNetworkView()
    {
        InitializeComponent();
        var s = LocalNetwork.CurrentSubnet();
        TxtSubtitle.Text = s is null
            ? T("There is no active private local network.")
            : T("Network: {0}. Only this private local network is scanned; never Internet addresses.", s);
    }

    public void Activate() { }
    public void Deactivate() { }

    public static Summary ComputeSummary()
    {
        var r = LocalNetwork.ReadSummary();
        if (r is null) return new(T("Not scanned yet"), SummaryLevel.Neutral);
        return new(T("{0} devices · {1} new · {2} with dangerous services ({3})", r.Devices, r.New, r.Critical, r.Date.ToString("g")),
                   r.Critical > 0 ? SummaryLevel.Critical : r.New > 0 || r.Warnings > 0 ? SummaryLevel.Warning : SummaryLevel.Good);
    }

    public static Summary ScanFromHome() { LocalNetwork.Scan(); return ComputeSummary(); }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true; BtnScan.IsEnabled = false; Bar.Visibility = Visibility.Visible; Bar.Value = 0;
        try
        {
            var prog = new Progress<(int Pct, string Text)>(x => { Bar.Value = x.Pct; TxtSubtitle.Text = x.Text; });
            var r = await Task.Run(() => LocalNetwork.Scan(prog));
            Devices.Clear();
            foreach (var d in r.Devices.OrderByDescending(d => d.Risk).ThenByDescending(d => d.New)) Devices.Add(new DeviceItem(d));
            NumDevices.Text = r.Devices.Count.ToString();
            NumNew.Text = r.First ? "—" : r.Devices.Count(d => d.New).ToString();
            NumCritical.Text = r.Devices.Count(d => d.Risk == FindingLevel.Critical).ToString();
            NumPorts.Text = r.Devices.Sum(d => d.Ports.Count).ToString();
            TxtSubtitle.Text = T("Network {0} · scanned {1}", r.Subnet, r.Date.ToString("g"));
            var crit = r.Devices.Where(d => d.Risk == FindingLevel.Critical).ToList();
            if (crit.Count > 0)
                Info(InfoBarSeverity.Error, Plural(crit.Count, "{0} device with dangerous services", "{0} devices with dangerous services"),
                     string.Join("\n", crit.Select(d => $"{d.Ip} ({d.Kind}): {string.Join(", ", d.Ports.Where(p => p.Risk == FindingLevel.Critical).Select(p => p.Service))}")));
            else if (r.First)
                Info(InfoBarSeverity.Informational, T("Reference inventory saved"),
                     T("In the next scans the devices that connect to your network for the first time will be marked as «New»."));
            else
                Info(InfoBarSeverity.Success, T("No dangerous services"), T("{0} new devices since the last scan.", r.Devices.Count(d => d.New)));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not scan"), ex.Message); }
        finally { _busy = false; BtnScan.IsEnabled = true; Bar.Visibility = Visibility.Collapsed; }
    }

    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceItem i) { DetPanel.Visibility = Visibility.Collapsed; DetEmpty.Visibility = Visibility.Visible; return; }
        DetPanel.Visibility = Visibility.Visible; DetEmpty.Visibility = Visibility.Collapsed;
        var d = i.D;
        var c = DetContent.Children;
        c.Clear();
        c.Add(new TextBlock { Text = d.Ip, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], IsTextSelectionEnabled = true });
        c.Add(new TextBlock { Text = $"{d.Kind}{(d.Name is null ? "" : " · " + d.Name)}", Foreground = R("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
        if (d.Mac is not null)
            c.Add(new TextBlock
            {
                Text = $"MAC {d.Mac}" + (LocalNetwork.RandomMac(d.Mac) ? "\n" + T("Random MAC address: normal on phones with a Wi-Fi «private address».") : ""),
                FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            });
        if (d.New)
            c.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = T("New device"), Message = T("It was not on the network in the previous scan. If you do not recognize it, change your Wi-Fi password.") });

        c.Add(new TextBlock { Text = d.Ports.Count == 0 ? T("No open ports from the reviewed list.") : T("Open services"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        foreach (var p in d.Ports.OrderByDescending(p => p.Risk))
        {
            var (background, color, txt) = p.Risk switch
            {
                FindingLevel.Critical => ("SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush", T("Dangerous")),
                FindingLevel.Warning => ("SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush", T("Review")),
                _ => ("ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush", T("Normal"))
            };
            var panel = new StackPanel { Spacing = 2 };
            panel.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    new TextBlock { Text = $"{p.Port} · {p.Service}", FontWeight = FontWeights.SemiBold },
                    new Border { Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), Background = R(background),
                                 Child = new TextBlock { Text = txt, FontSize = 11, Foreground = R(color) } }
                }
            });
            panel.Children.Add(new TextBlock { Text = p.Explanation, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush") });
            if (p.Port is 80 or 443 or 8000 or 8080 or 8443 or 5000)
            {
                var url = $"{(p.Port is 443 or 8443 ? "https" : "http")}://{d.Ip}:{p.Port}/";
                var b = new HyperlinkButton { Content = T("Open panel {0}", url), Padding = new Thickness(0) };
                b.Click += (_, _) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                panel.Children.Add(b);
            }
            c.Add(new Border { Padding = new Thickness(10), CornerRadius = new CornerRadius(2), Background = R("ControlFillColorDefaultBrush"), Child = panel });
        }
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
