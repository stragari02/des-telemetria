using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DesTelemetria;

/// <summary>Separate window with its own instance of a tool (to have several side by side).</summary>
public sealed class ToolWindow : Window
{
    private readonly FrameworkElement _view;

    public ToolWindow(Tool h)
    {
        Title = $"{h.Name} · des-telemetria";
        ExtendsContentIntoTitleBar = true;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1400, 900));

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new Grid { Padding = new Thickness(16, 0, 140, 0) };
        bar.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FontIcon { Glyph = h.Glyph, FontSize = 14 },
                new TextBlock { Text = $"{Categories.Title(h.Category)} › {h.Name}", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] }
            }
        });
        root.Children.Add(bar);
        SetTitleBar(bar);

        if (h.Sensitive)
        {
            var warning = Ui.SensitiveWarning();
            warning.Margin = new Thickness(16, 0, 16, 0);
            Grid.SetRow(warning, 1);
            root.Children.Add(warning);
        }

        _view = h.Create();
        Grid.SetRow(_view, 2);
        root.Children.Add(_view);
        Content = root;
        Theme.Apply(this);

        (_view as IToolView)?.Activate();
        Closed += (_, _) => (_view as IToolView)?.Deactivate();
    }

    public int PendingChanges => (_view as IToolView)?.PendingChanges ?? 0;
}
