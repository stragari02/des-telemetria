using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DesTelemetria;

/// <summary>Home: tool cards grouped by category, with state and quick action.</summary>
public sealed partial class HomeView : UserControl
{
    private readonly List<ToolCard> _cards;
    private readonly Dictionary<string, (FrameworkElement Group, ItemsRepeater Repeater)> _groups = new();

    /// <summary>(tool, open in a new window)</summary>
    public event Action<Tool, bool>? OpenRequested;

    public HomeView()
    {
        InitializeComponent();
        _cards = Tools.All.Select(h => new ToolCard(h)).ToList();
        BuildGroups();
        ShowCategory(null);
    }

    private void BuildGroups()
    {
        foreach (var cat in Categories.Order)
        {
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock { Text = Categories.Title(cat).ToUpper(), Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], CharacterSpacing = 60 });
            panel.Children.Add(new TextBlock
            {
                Text = Categories.Description(cat), Margin = new Thickness(0, -8, 0, 4),
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            var rep = new ItemsRepeater
            {
                ItemTemplate = (DataTemplate)Resources["CardTemplate"],
                Layout = new UniformGridLayout { MinItemWidth = 240, MinItemHeight = 165, MinRowSpacing = 10, MinColumnSpacing = 10, ItemsStretch = UniformGridLayoutItemsStretch.Fill }
            };
            panel.Children.Add(rep);
            Groups.Children.Add(panel);
            _groups[cat] = (panel, rep);
        }
    }

    private string? _category;   // null = all

    /// <summary>Shows only the tools of one category (the one chosen in the side menu); null = all.</summary>
    public void ShowCategory(string? cat)
    {
        _category = cat;
        TxtTitle.Text = cat is null ? T("Tools") : Categories.Title(cat);
        TxtSubtitle.Text = cat is null ? T("Choose a tool to open it, or run its quick action from the card.")
                                       : Categories.Description(cat) + ".";
        Search.PlaceholderText = cat is null ? T("Search tool…") : T("Search in {0}…", Categories.Title(cat));
        Filter();
    }

    private void Filter()
    {
        var q = Search.Text?.Trim() ?? "";
        foreach (var (cat, (group, rep)) in _groups)
        {
            var items = _cards.Where(t => t.H.Category == cat && (_category is null || cat == _category) &&
                (q.Length == 0 || t.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || t.Description.Contains(q, StringComparison.CurrentCultureIgnoreCase)))
                .ToList();
            rep.ItemsSource = items;
            group.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            // With a single category, its name is already in the header.
            if (group is StackPanel sp)
                for (var i = 0; i < 2 && i < sp.Children.Count; i++) sp.Children[i].Visibility = _category is null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ------------------------------------------------------------ summaries
    public void RefreshAll()
    {
        foreach (var t in _cards) _ = RefreshAsync(t);
    }

    /// <summary>First load: uses the summaries the loading screen already computed and only asks for the missing ones.</summary>
    public void RefreshInitial()
    {
        foreach (var t in _cards)
        {
            if (Preload.Summaries.TryRemove(t.H.Id, out var task)) _ = AwaitPreload(t, task);
            else _ = RefreshAsync(t);
        }
    }

    private static async Task AwaitPreload(ToolCard t, Task<Summary> task)
    {
        if (task.IsCompletedSuccessfully) { t.Summary = task.Result; return; }
        t.Loading = true;
        try { t.Summary = await task; }
        catch (Exception ex) { t.Summary = new Summary(T("Error: {0}", ex.Message), SummaryLevel.Warning); }
        finally { t.Loading = false; }
    }

    public Task Refresh(string id) =>
        _cards.FirstOrDefault(t => t.H.Id == id) is { } t ? RefreshAsync(t) : Task.CompletedTask;

    private async Task RefreshAsync(ToolCard t)
    {
        if (t.H.Summary is null || t.Loading) return;
        t.Loading = true;
        try { t.Summary = await Task.Run(t.H.Summary); }
        catch (Exception ex) { t.Summary = new Summary(T("Error: {0}", ex.Message), SummaryLevel.Warning); }
        finally { t.Loading = false; }
    }

    // ------------------------------------------------------------ events
    private Tool? From(object sender) => (sender as FrameworkElement)?.Tag is string id ? Tools.Find(id) : null;

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (From(sender) is { } h) OpenRequested?.Invoke(h, false);
    }

    private void Window_Click(object sender, RoutedEventArgs e)
    {
        if (From(sender) is { } h) OpenRequested?.Invoke(h, true);
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (From(sender) is not { RunAction: { } action } h) return;
        var t = _cards.First(x => x.H == h);
        if (t.Loading) return;
        t.Loading = true;
        try
        {
            t.Summary = await Task.Run(action);
            InfoHome.Severity = InfoBarSeverity.Success;
            InfoHome.Title = T("{0}: {1} completed", h.Name, h.QuickAction);
            InfoHome.Message = t.Summary.Text;
            InfoHome.IsOpen = true;
            ActionCompleted?.Invoke(h);
        }
        catch (Exception ex)
        {
            InfoHome.Severity = InfoBarSeverity.Error;
            InfoHome.Title = T("{0}: error", h.Name);
            InfoHome.Message = ex.Message;
            InfoHome.IsOpen = true;
        }
        finally { t.Loading = false; }
    }

    /// <summary>The shell is told so it reloads that tool view if it was already open.</summary>
    public event Action<Tool>? ActionCompleted;

    private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Filter();
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshAll();
}
