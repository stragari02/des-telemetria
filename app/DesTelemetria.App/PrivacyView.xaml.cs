using System.Collections.ObjectModel;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static DesTelemetria.Ui;

namespace DesTelemetria;

public sealed class UseItem
{
    public UseItem(CapabilityUse u) { U = u; }
    public CapabilityUse U { get; }
    public string Glyph => U.Cap.Glyph;
    public string CapName => U.Cap.Name;
    public string AppName => U.App;
    public string KindText => U.Desktop ? T("Desktop") : "Store";
    public string PathText => U.Desktop ? Scanner.Compact(U.Path ?? "") : U.Path ?? "";
    public string LastText => U.InUse ? T("right now") : PrivacyUsage.Relative(U.LastUse);
    public string LastDetail => U.Start is null ? T("No usage record")
        : U.InUse ? T("In use since {0}", U.Start.Value.ToString("G"))
        : T("Used from {0} to {1} ({2})", U.Start.Value.ToString("G"), U.Stop?.ToString("G"), (U.Stop - U.Start)?.ToString(@"hh\:mm\:ss"));
    public bool Allowed => U.Permission != "Deny";
    public Visibility InUseVis => U.InUse ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToggleVis => U.Desktop ? Visibility.Collapsed : Visibility.Visible;
    public Visibility DesktopVis => U.Desktop ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Privacy in use tool: history and current use of camera, microphone, location and screen capture.</summary>
public sealed partial class PrivacyView : UserControl, IToolView
{
    public ObservableCollection<UseItem> Uses { get; } = new();
    private DispatcherQueueTimer? _timer;
    private string _signature = "";
    private bool _loading;
    private List<CapabilityState> _state = new();
    private readonly Dictionary<string, (TextBlock State, TextBlock Use, ToggleSwitch Global, ToggleSwitch Desktop, Border Card)> _cards = new();

    public PrivacyView()
    {
        InitializeComponent();
        CmbCapability.Items.Add(T("All capabilities"));
        foreach (var c in PrivacyUsage.Capabilities) CmbCapability.Items.Add(c.Name);
        CmbCapability.SelectedIndex = 0;
        BuildCards();
    }

    public static Summary ComputeSummary()
    {
        var e = PrivacyUsage.Read();
        var inUse = e.SelectMany(x => x.Uses).Where(u => u.InUse).ToList();
        if (inUse.Count > 0)
            return new(T("Being used now: {0}", string.Join(", ", inUse.Select(u => $"{u.Cap.Name} ({u.App})").Distinct().Take(3))), SummaryLevel.Critical);
        var week = e.SelectMany(x => x.Uses).Where(u => u.LastUse > DateTime.Now.AddDays(-7)).ToList();
        var cam = week.Where(u => u.Cap.Key is "webcam" or "microphone").Select(u => u.App).Distinct().Count();
        return new(T("Nothing in use now · {0} apps used the camera or microphone in 7 days", cam),
                   e.Any(x => x.Global == "Allow" && x.Cap.Key is "webcam" or "microphone") ? SummaryLevel.Neutral : SummaryLevel.Good);
    }

    // ------------------------------------------------------------ life cycle
    public void Activate()
    {
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(2);
            _timer.Tick += (_, _) => Refresh();
        }
        _timer.Start();
        Refresh(force: true);
    }

    public void Deactivate() => _timer?.Stop();

    // ------------------------------------------------------------ cards
    private void BuildCards()
    {
        var caps = PrivacyUsage.Capabilities;
        for (var i = 0; i < caps.Length; i++)
        {
            CapabilitiesGrid.ColumnDefinitions.Add(new ColumnDefinition());
            var c = caps[i];
            var state = new TextBlock { FontSize = 12, Foreground = R("TextFillColorSecondaryBrush") };
            var use = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            var global = new ToggleSwitch { Header = T("Allow apps"), OnContent = T("Yes"), OffContent = T("No"), Tag = c.Key };
            var desktop = new ToggleSwitch { Header = T("Desktop apps"), OnContent = T("Yes"), OffContent = T("No"), Tag = c.Key };
            global.Toggled += Global_Toggled;
            desktop.Toggled += Desktop_Toggled;
            ToolTipService.SetToolTip(desktop, T("Desktop apps (not from the Store) can only be allowed or denied together."));
            var card = new Border
            {
                Style = (Style)Application.Current.Resources["Card"],
                Background = R("CardBackgroundFillColorDefaultBrush"),
                Child = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children =
                        {
                            new FontIcon { Glyph = c.Glyph, FontSize = 20 },
                            new TextBlock { Text = c.Name, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] }
                        }},
                        state, use,
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { global, desktop } }
                    }
                }
            };
            Grid.SetColumn(card, i);
            CapabilitiesGrid.Children.Add(card);
            _cards[c.Key] = (state, use, global, desktop, card);
        }
    }

    // ------------------------------------------------------------ refresh
    private void Refresh(bool force = false)
    {
        try { _state = PrivacyUsage.Read(); }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("The registry could not be read"), ex.Message); return; }

        _loading = true;
        foreach (var e in _state)
        {
            if (!_cards.TryGetValue(e.Cap.Key, out var t)) continue;
            var inUse = e.Uses.Where(u => u.InUse).Select(u => u.App).Distinct().ToList();
            var week = e.Uses.Count(u => u.LastUse > DateTime.Now.AddDays(-7));
            t.State.Text = e.Machine == "Deny" ? T("Turned off for the whole computer")
                : e.Global == "Deny" ? T("Denied to all apps")
                : T("{0} apps with history · {1} in the last 7 days", e.Uses.Count, week);
            t.Use.Text = inUse.Count > 0 ? T("IN USE NOW: {0}", string.Join(", ", inUse)) : T("Not in use");
            t.Use.Foreground = inUse.Count > 0 ? R("SystemFillColorCriticalBrush") : R("SystemFillColorSuccessBrush");
            t.Card.Background = inUse.Count > 0 ? R("SystemFillColorCriticalBackgroundBrush") : R("CardBackgroundFillColorDefaultBrush");
            t.Global.IsOn = e.Global != "Deny";
            t.Desktop.IsOn = e.Desktop != "Deny";
            t.Desktop.IsEnabled = e.Global != "Deny";
        }
        _loading = false;

        var signature = string.Join("|", _state.SelectMany(e => e.Uses).Select(u => $"{u.RegistryKey}{u.Start?.Ticks}{u.Stop?.Ticks}{u.Permission}"));
        if (!force && signature == _signature) return;
        _signature = signature;
        Filter();
    }

    private void Filter()
    {
        var idx = CmbCapability.SelectedIndex;
        var caps = PrivacyUsage.Capabilities;
        var uses = _state.SelectMany(e => e.Uses)
            .Where(u => idx <= 0 || u.Cap.Key == caps[idx - 1].Key)
            .OrderByDescending(u => u.InUse).ThenByDescending(u => u.LastUse ?? DateTime.MinValue)
            .ToList();
        Uses.Clear();
        foreach (var u in uses) Uses.Add(new UseItem(u));
        TxtSubtitle.Text = T("{0} access records · {1} in use now · refreshed every 2 s", uses.Count, uses.Count(u => u.InUse));
    }

    private void CmbCapability_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UseList is not null && _state.Count > 0) Filter();
    }

    // ------------------------------------------------------------ permission changes (with backup)
    private void Global_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not ToggleSwitch { Tag: string cap } t) return;
        Change(cap, t.IsOn, t.IsOn ? T("{0}: allowed to all apps", NameOf(cap)) : T("{0}: denied to all apps", NameOf(cap)));
    }

    private void Desktop_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not ToggleSwitch { Tag: string cap } t) return;
        Change($@"{cap}\NonPackaged", t.IsOn, t.IsOn ? T("{0}: allowed to desktop apps", NameOf(cap)) : T("{0}: denied to desktop apps", NameOf(cap)));
    }

    private void AppPermission_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not ToggleSwitch { DataContext: UseItem u } t || t.IsOn == u.Allowed) return;
        Change(u.U.RegistryKey, t.IsOn, t.IsOn ? T("{0}: {1} allowed", u.AppName, u.CapName) : T("{0}: {1} denied", u.AppName, u.CapName));
    }

    private void Change(string subkey, bool allow, string title)
    {
        try
        {
            var c = PrivacyUsage.PermissionControl(subkey, allow, title);
            var b = new Engine().Apply(c);
            Context.Backups.Save(new[] { b });
            Info(InfoBarSeverity.Success, title, T("Change applied (with a backup in the backups folder). Open apps may need to be restarted to notice it."));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("The permission could not be changed"), ex.Message); }
        Refresh(force: true);
    }

    private static string NameOf(string cap) => PrivacyUsage.Capabilities.First(c => c.Key == cap).Name;

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
