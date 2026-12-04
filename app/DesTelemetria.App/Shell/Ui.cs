using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

public enum Tone { Neutral, Good, Warning, Critical }

/// <summary>Interface pieces built in code that the system tools share.</summary>
internal static class Ui
{
    public static Brush R(string k) =>
        Application.Current.Resources.TryGetValue(k, out var b) && b is Brush br ? br : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    public static Brush Color(Tone t) => R(t switch
    {
        Tone.Good => "SystemFillColorSuccessBrush", Tone.Warning => "SystemFillColorCautionBrush",
        Tone.Critical => "SystemFillColorCriticalBrush", _ => "TextFillColorSecondaryBrush"
    });

    public static Border Badge(string text, Tone t = Tone.Neutral) => new()
    {
        Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center,
        Background = R(t switch
        {
            Tone.Good => "SystemFillColorSuccessBackgroundBrush", Tone.Warning => "SystemFillColorCautionBackgroundBrush",
            Tone.Critical => "SystemFillColorCriticalBackgroundBrush", _ => "ControlFillColorDefaultBrush"
        }),
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = Color(t) }
    };

    public static TextBlock Note(string t) => new()
    {
        Text = t, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush"), Margin = new Thickness(2, 0, 0, 4)
    };

    /// <summary>Warning shown on top of every tool that changes sensitive settings (<see cref="Tool.Sensitive"/>).</summary>
    public static InfoBar SensitiveWarning()
    {
        var b = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false, IsOpen = true, Margin = new Thickness(0, 0, 0, 8) };
        SensitiveTexts(b);
        return b;
    }

    /// <summary>Texts of the sensitive settings warning (separate so they follow a language change).</summary>
    public static void SensitiveTexts(InfoBar b)
    {
        b.Title = T("Sensitive settings");
        b.Message = T("This tool changes sensitive settings of Windows and your programs. Know the consequences before enabling or disabling anything: changes are designed to be reversible, but they can still affect how the computer works. Use it at your own risk; the developer is not responsible for the consequences.");
    }

    public static TextBlock Heading(string t) => new() { Text = t, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 10, 0, 2) };

    public static StackPanel Empty(string title, string text = "", string glyph = "")
    {
        var sp = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 36, 0, 0) };
        sp.Children.Add(new FontIcon { Glyph = glyph, FontSize = 30, Foreground = R("TextFillColorTertiaryBrush") });
        sp.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        if (text.Length > 0) sp.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 540, TextAlignment = TextAlignment.Center, Foreground = R("TextFillColorSecondaryBrush") });
        return sp;
    }

    public static Button IconButton(string glyph, string help, Action click)
    {
        var b = new Button { Content = Fa.Icon(Fa.FromSegoe(glyph)), Padding = new Thickness(9, 8, 9, 8), VerticalAlignment = VerticalAlignment.Center };
        Fa.Label(b, help);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>One-row card: [checkbox or icon] title + badges / detail · [right] · [buttons].</summary>
    public static Border Card(UIElement left, string title, string detail, string? right = null, Tone rightTone = Tone.Neutral,
                              IEnumerable<UIElement>? badges = null, IEnumerable<UIElement>? buttons = null)
    {
        var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 8, 8, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (left is FrameworkElement fe) fe.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(left);

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (badges is not null) foreach (var i in badges) head.Children.Add(i);
        info.Children.Add(head);
        if (detail.Length > 0)
            info.Children.Add(new TextBlock { Text = detail, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextFillColorSecondaryBrush"), IsTextSelectionEnabled = true });
        Grid.SetColumn(info, 1);
        g.Children.Add(info);

        if (right is not null)
        {
            var d = new TextBlock { Text = right, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Foreground = rightTone == Tone.Neutral ? R("TextFillColorPrimaryBrush") : Color(rightTone) };
            Grid.SetColumn(d, 2);
            g.Children.Add(d);
        }
        if (buttons is not null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            foreach (var b in buttons) sp.Children.Add(b);
            Grid.SetColumn(sp, 3);
            g.Children.Add(sp);
        }
        return new Border
        {
            CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Child = g,
            Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("HudStrokeBrush")
        };
    }

    public static FontIcon Icon(string glyph, Tone t = Tone.Neutral) =>
        new() { Glyph = glyph, FontSize = 16, Width = 20, Foreground = t == Tone.Neutral ? R("TextFillColorTertiaryBrush") : Color(t) };

    /// <summary>Relative time: «just now», «5 min ago», «yesterday»…</summary>
    public static string Ago(DateTime f)
    {
        var t = DateTime.Now - f;
        return t.TotalMinutes < 2 ? T("just now") : t.TotalHours < 1 ? T("{0:0} min ago", t.TotalMinutes) : t.TotalDays < 1 ? T("{0:0} h ago", t.TotalHours)
             : t.TotalDays < 2 ? T("yesterday") : T("{0:0} days ago", t.TotalDays);
    }
}
