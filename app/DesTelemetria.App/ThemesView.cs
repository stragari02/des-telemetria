using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>
/// Themes section: the glass effect (acrylic) and the themes, with a thumbnail preview and live switching.
/// </summary>
public sealed class ThemesView : UserControl, IToolView
{
    private readonly Grid _grid = new() { ColumnSpacing = 16, RowSpacing = 16 };

    public ThemesView()
    {
        var root = new Grid { Padding = new Thickness(24, 8, 16, 12), RowSpacing = 14 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = T("Themes"), Style = (Style)Application.Current.Resources["TitleTextBlockStyle"] });
        head.Children.Add(new TextBlock
        {
            Text = T("Choose the colors of the app. The change applies instantly to every open window and is remembered for next time (also on the loading screen)."),
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = R("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(head);

        var glass = GlassCard();
        Grid.SetRow(glass, 1);
        root.Children.Add(glass);

        _grid.ColumnDefinitions.Add(new ColumnDefinition());
        _grid.ColumnDefinitions.Add(new ColumnDefinition());
        var sv = new ScrollViewer { Content = new Border { Padding = new Thickness(0, 0, 12, 12), Child = _grid } };
        Grid.SetRow(sv, 2);
        root.Children.Add(sv);
        Content = root;

        void OnChanged(Palette _) => DispatcherQueue.TryEnqueue(Paint);
        Loaded += (_, _) => Theme.Changed += OnChanged;
        Unloaded += (_, _) => Theme.Changed -= OnChanged;
        Paint();
    }

    public void Activate() { }
    public void Deactivate() { }

    public static Summary ComputeSummary() => new(T("Current theme: {0} · {1} themes available", Theme.Current.Name, Theme.All.Count)
        + " · " + (Theme.Glass && Theme.GlassSupported ? T("glass on") : T("glass off")));

    /// <summary>Glass effect: acrylic behind the window, tinted with the theme. Applies live to every window.</summary>
    private static Border GlassCard()
    {
        var supported = Theme.GlassSupported;
        var toggle = new ToggleSwitch
        {
            IsOn = Theme.Glass && supported, IsEnabled = supported, OnContent = T("On"), OffContent = T("Off"),
            VerticalAlignment = VerticalAlignment.Center, MinWidth = 0
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, T("Glass (acrylic)"));
        toggle.Toggled += (_, _) => Theme.SetGlass(toggle.IsOn);

        var info = new StackPanel { Spacing = 4 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var icon = Fa.Icon(Fa.Window, 16); icon.Foreground = R("AccentTextFillColorPrimaryBrush");
        title.Children.Add(icon);
        title.Children.Add(new TextBlock { Text = T("Glass (acrylic)"), Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        info.Children.Add(title);
        info.Children.Add(new TextBlock
        {
            Text = T("The desktop shows through the window, blurred and tinted with the colors of the theme. Turn it off for a solid background (it also uses a little less graphics power)."),
            TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush")
        });
        if (!supported)
            info.Children.Add(Note(T("Windows does not allow it on this computer (transparency effects are turned off or the version is too old): the background stays solid.")));

        var g = new Grid { ColumnSpacing = 16 };
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(info);
        Grid.SetColumn(toggle, 1);
        g.Children.Add(toggle);
        return new Border
        {
            Child = g, Padding = new Thickness(16, 12, 16, 12), CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1),
            BorderBrush = R("HudStrokeBrush"), Background = R("CardBackgroundFillColorDefaultBrush")
        };
    }

    private void Paint()
    {
        _grid.Children.Clear(); _grid.RowDefinitions.Clear();
        // The current one first; the rest in their order.
        var order = Theme.All.OrderBy(p => p == Theme.Current ? 0 : 1).ToList();
        for (var i = 0; i < order.Count; i++)
        {
            if (i % 2 == 0) _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = ThemeCard(order[i]);
            Grid.SetRow(t, i / 2); Grid.SetColumn(t, i % 2);
            _grid.Children.Add(t);
        }
    }

    private Border ThemeCard(Palette p)
    {
        var current = p == Theme.Current;
        var sp = new StackPanel { Spacing = 10 };
        sp.Children.Add(Preview(p));

        // Original colors of the image
        var samples = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var c in p.Samples)
        {
            var e = new Ellipse { Width = 26, Height = 26, Fill = Theme.Brush(c), Stroke = R("CardStrokeColorDefaultBrush"), StrokeThickness = 1 };
            ToolTipService.SetToolTip(e, Theme.Hex(c));
            samples.Children.Add(e);
        }
        sp.Children.Add(samples);

        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        title.Children.Add(new TextBlock { Text = p.Name, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        if (current) title.Children.Add(Badge(T("Current theme"), Tone.Good));
        sp.Children.Add(title);
        sp.Children.Add(new TextBlock { Text = T("Inspired by the {0}", p.Inspiration), FontSize = 12, Foreground = R("TextFillColorTertiaryBrush") });
        sp.Children.Add(new TextBlock { Text = p.Description, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush") });
        sp.Children.Add(new TextBlock
        {
            Text = T("Background {0} · accent {1} · text {2}", Theme.Hex(p.Background[3]), Theme.Hex(p.Accent), Theme.Hex(p.Text)),
            FontSize = 11, Foreground = R("TextFillColorTertiaryBrush"), IsTextSelectionEnabled = true
        });

        if (!current)
        {
            var apply = new Button { Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Left };
            var c = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            c.Children.Add(Fa.Icon(Fa.Palette)); c.Children.Add(new TextBlock { Text = T("Apply theme") });
            apply.Content = c;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(apply, T("Apply theme {0}", p.Name));
            apply.Click += (_, _) => Theme.Change(p);
            sp.Children.Add(apply);
        }

        return new Border
        {
            Child = sp, Padding = new Thickness(16), CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(current ? 2 : 1),
            BorderBrush = current ? R("AccentFillColorDefaultBrush") : R("HudStrokeBrush"),
            Background = R("CardBackgroundFillColorDefaultBrush")
        };
    }

    /// <summary>Thumbnail of the app with the colors of the theme (not those of the current theme).</summary>
    private static Border Preview(Palette p)
    {
        var background = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0.55, 1) };
        for (var i = 0; i < p.Background.Length; i++) background.GradientStops.Add(new GradientStop { Color = p.Background[i], Offset = i / (double)(p.Background.Length - 1) });

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var icon = Fa.Icon(Fa.Shield, 11); icon.Foreground = Theme.Brush(p.AccentText);
        bar.Children.Add(icon);
        bar.Children.Add(new TextBlock { Text = "des-telemetria", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Theme.Brush(p.Text) });

        Border Button(string text, bool accent) => new()
        {
            Padding = new Thickness(10, 4, 10, 4), CornerRadius = new CornerRadius(2),
            Background = accent ? Theme.Brush(p.Accent) : Theme.Brush(p.Text, 0x1A),
            Child = new TextBlock { Text = text, FontSize = 11, Foreground = accent ? Theme.Brush(p.OnAccent) : Theme.Brush(p.Text) }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        buttons.Children.Add(Button(T("Apply"), true));
        buttons.Children.Add(Button(T("Open"), false));

        var status = new Border
        {
            Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(2), Background = Theme.Brush(p.Text, 0x14),
            Child = new TextBlock { Text = T("87 protected · 3 not reviewed"), FontSize = 10.5, Foreground = Theme.Brush(p.TextSec) }
        };

        var card = new StackPanel { Spacing = 6 };
        card.Children.Add(new TextBlock { Text = T("Telemetry"), FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Theme.Brush(p.Text) });
        card.Children.Add(new TextBlock { Text = T("Audits and turns off telemetry"), FontSize = 11, Foreground = Theme.Brush(p.TextSec) });
        card.Children.Add(status);
        card.Children.Add(buttons);

        var mini = new Border
        {
            Padding = new Thickness(10), CornerRadius = new CornerRadius(2), BorderThickness = new Thickness(1),
            Background = Theme.Brush(p.Card, 0x8C), BorderBrush = Theme.Brush(p.Border, 0x47), Child = card
        };

        var side = new StackPanel { Spacing = 7, Width = 92 };
        foreach (var (txt, sel) in new[] { (Categories.Privacy, true), (Categories.Security, false), (Categories.System, false) })
            side.Children.Add(new Border
            {
                Padding = new Thickness(6, 3, 6, 3), CornerRadius = new CornerRadius(2), Background = sel ? Theme.Brush(p.Text, 0x1A) : null,
                Child = new TextBlock { Text = Categories.Title(txt), FontSize = 11, Foreground = sel ? Theme.Brush(p.Text) : Theme.Brush(p.TextTer) }
            });

        var body = new Grid { ColumnSpacing = 10 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.Children.Add(side);
        Grid.SetColumn(mini, 1); body.Children.Add(mini);

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(bar);
        content.Children.Add(body);
        return new Border
        {
            Background = background, CornerRadius = new CornerRadius(3), Padding = new Thickness(12),
            BorderThickness = new Thickness(1), BorderBrush = Theme.Brush(p.Border, 0x59), Child = content
        };
    }
}
