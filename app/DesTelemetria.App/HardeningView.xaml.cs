using DesTelemetria.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static DesTelemetria.Ui;

namespace DesTelemetria;

/// <summary>Hardening tool: score of the Windows protections, with fix and undo.</summary>
public sealed partial class HardeningView : UserControl, IToolView
{
    private bool _reviewed, _busy;

    public HardeningView()
    {
        InitializeComponent();
        InfoAdmin.IsOpen = !App.IsAdmin;
    }

    public void Activate() { if (!_reviewed) { _reviewed = true; _ = Review(); } }
    public void Deactivate() { }

    public static Summary ComputeSummary()
    {
        var (l, score) = Hardening.Evaluate();
        var weak = l.Count(c => c.State == CheckState.Weak);
        return new(T("Score {0}/100 · {1} weak protections", score, weak),
            score >= 85 ? SummaryLevel.Good : score >= 60 ? SummaryLevel.Warning : SummaryLevel.Critical);
    }

    private async Task Review()
    {
        if (_busy) return;
        _busy = true; BtnReview.IsEnabled = false; Bar.Visibility = Visibility.Visible;
        try
        {
            var (list, score) = await Task.Run(Hardening.Evaluate);
            Context.Backups.Reload();
            Paint(list, score);
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Error while reviewing"), ex.Message); }
        finally { _busy = false; BtnReview.IsEnabled = true; Bar.Visibility = Visibility.Collapsed; }
    }

    private void Paint(List<Check> list, int score)
    {
        TxtScore.Text = score.ToString();
        var (background, color) = score >= 85 ? ("SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush")
                                : score >= 60 ? ("SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush")
                                : ("SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush");
        ScoreBox.Background = R(background);
        TxtScore.Foreground = R(color);
        var weak = list.Where(c => c.State == CheckState.Weak).ToList();
        TxtSummary.Text = weak.Count == 0
            ? T("All the reviewed protections are in good shape.")
            : T("{0} weak protections: {1}.", weak.Count, string.Join(", ", weak.OrderByDescending(c => c.Weight).Select(c => c.Title)));

        GroupsPanel.Children.Clear();
        foreach (var g in list.GroupBy(c => c.Group))
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = g.Key.ToUpper(), FontWeight = FontWeights.SemiBold, CharacterSpacing = 60 });
            foreach (var c in g.OrderBy(c => c.State == CheckState.Weak ? 0 : 1).ThenByDescending(c => c.Weight))
                panel.Children.Add(Row(c));
            GroupsPanel.Children.Add(panel);
        }
    }

    private FrameworkElement Row(Check c)
    {
        var (txt, background, color, glyph) = c.State switch
        {
            CheckState.Good => (T("Good"), "SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush", ""),
            CheckState.Weak => (T("Weak"), "SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush", ""),
            CheckState.Info => (T("Info"), "SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush", ""),
            _ => (T("Not available"), "ControlFillColorDefaultBrush", "TextFillColorSecondaryBrush", "")
        };
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 12, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badge = new Border
        {
            Width = 112, Padding = new Thickness(8, 4, 8, 4), CornerRadius = new CornerRadius(3), Background = R(background), VerticalAlignment = VerticalAlignment.Top,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center,
                Children = { new FontIcon { Glyph = glyph, FontSize = 12, Foreground = R(color) }, new TextBlock { Text = txt, FontWeight = FontWeights.SemiBold, Foreground = R(color), FontSize = 12 } }
            }
        };
        grid.Children.Add(badge);

        var info = new StackPanel { Spacing = 3 };
        info.Children.Add(new TextBlock { Text = c.Title + (c.Weight == 3 ? "  ·  " + T("important") : ""), FontWeight = FontWeights.SemiBold });
        info.Children.Add(new TextBlock { Text = c.Detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        info.Children.Add(new TextBlock { Text = c.Recommendation, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("TextFillColorSecondaryBrush"), IsTextSelectionEnabled = true });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        if (c.Fixes.Count > 0)
        {
            var withBackup = c.Fixes.All(x => Context.Backups.Has(x.Id));
            var allowed = App.IsAdmin || c.Fixes.All(x => !x.RequiresAdmin);
            Button? b = null;
            if (c.State == CheckState.Weak)
            {
                b = new Button { Content = T("Fix"), Style = (Style)Application.Current.Resources["AccentButtonStyle"], IsEnabled = allowed };
                b.Click += async (_, _) => await Fix(c, undo: false);
            }
            else if (withBackup)
            {
                b = new Button { Content = T("Undo"), IsEnabled = allowed };
                b.Click += async (_, _) => await Fix(c, undo: true);
            }
            if (b is not null)
            {
                if (!b.IsEnabled) ToolTipService.SetToolTip(b, T("Requires running the app as administrator."));
                b.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(b, 2);
                grid.Children.Add(b);
            }
        }

        return new Border
        {
            CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1),
            Background = R("CardBackgroundFillColorDefaultBrush"), BorderBrush = R("HudStrokeBrush"), Child = grid
        };
    }

    private async Task Fix(Check c, bool undo)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = undo ? T("Undo «{0}»?", c.Title) : T("Fix «{0}»?", c.Title),
            Content = undo ? T("The original value saved in the backup will be restored.")
                : string.Join("\n", c.Fixes.Select(Engine.ActionText))
                  + (c.FixWarning is null ? "" : "\n\n" + T("Warning: {0}", c.FixWarning))
                  + "\n\n" + T("A backup is saved so it can be undone."),
            PrimaryButtonText = undo ? T("Undo") : T("Fix"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await Task.Run(() =>
            {
                var e = new Engine();
                if (undo)
                    foreach (var x in c.Fixes) e.Revert(Context.Backups.Original(x.Id) ?? throw new InvalidOperationException(T("There is no backup of {0}", x.Id)));
                else
                    Context.Backups.Save(c.Fixes.Select(e.Apply).ToList());
            });
            var needsRestart = c.FixWarning?.Contains(T("restart"), StringComparison.OrdinalIgnoreCase) == true;
            Info(InfoBarSeverity.Success, undo ? T("Undone") : T("Fix applied"),
                 $"{c.Title}. " + (needsRestart ? T("Restart the computer for it to take effect.") : T("Some changes require a restart.")));
        }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not complete"), ex.Message); }
        await Review();
    }

    private async void Review_Click(object sender, RoutedEventArgs e) => await Review();

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
