using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>
/// Language section: language of the app and of the PowerShell scripts (Audit.ps1, Apply.ps1, Revert.ps1).
/// English by default. The choice is saved in data/settings.json and the interface is rebuilt instantly.
/// </summary>
public sealed class LanguageView : UserControl, IToolView
{
    public LanguageView()
    {
        var root = new StackPanel { Padding = new Thickness(24, 8, 16, 12), Spacing = 14, MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left };
        root.Children.Add(new TextBlock { Text = T("Language"), Style = (Style)Application.Current.Resources["TitleTextBlockStyle"] });
        root.Children.Add(new TextBlock
        {
            Text = T("Language of the app and of the PowerShell scripts. The change applies instantly; open tools are reloaded. Tools already open in separate windows keep their language until they are reopened."),
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = R("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap
        });

        foreach (var l in Lang.Available)
        {
            var current = l.Code == Lang.Code;
            var badges = new List<UIElement>();
            if (current) badges.Add(Badge(T("Current language"), Tone.Good));
            if (l.Code == Lang.Default) badges.Add(Badge(T("Default")));
            var buttons = new List<UIElement>();
            if (!current)
            {
                var b = new Button { Content = T("Use {0}", l.NativeName), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
                b.Click += async (_, _) => await Switch(l.Code);
                buttons.Add(b);
            }
            var title = l.Code == Lang.Code || l.NativeName == T(l.Name) ? l.NativeName : $"{l.NativeName} · {T(l.Name)}";
            root.Children.Add(Card(Fa.Icon(Fa.Language, 16), title, LanguageNote(l.Code), badges: badges, buttons: buttons));
        }

        root.Children.Add(Heading(T("PowerShell scripts")));
        root.Children.Add(Note(T("Audit.ps1, Apply.ps1 and Revert.ps1 use this same language. To use another one only once, pass -Language es or -Language en.")));
        Content = new ScrollViewer { Content = root };
    }

    private static string LanguageNote(string code) => code switch
    {
        "en" => T("Interface, reports and scripts in English."),
        "es" => T("Interface, reports and scripts in Spanish."),
        _ => ""
    };

    private async Task Switch(string code)
    {
        var pending = App.Shell?.PendingChanges ?? 0;
        if (pending > 0)
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = T("There are unapplied changes"),
                Content = T("You have {0} pending changes that will be lost when the views are reloaded in the new language. Change the language anyway?", pending),
                PrimaryButtonText = T("Change language"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }
        Settings.Set("Language", code);
        Lang.Set(code);
    }

    public void Activate() { }
    public void Deactivate() { }

    public static Summary ComputeSummary() =>
        new(T("Current language: {0}", Lang.Available.First(l => l.Code == Lang.Code).NativeName));
}
