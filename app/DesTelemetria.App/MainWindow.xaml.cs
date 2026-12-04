using System.Diagnostics;
using DesTelemetria.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DesTelemetria;

/// <summary>
/// Shell: home with tool cards + host of the open tool, with a breadcrumb.
/// Open views are kept (their state is not lost when going back home).
/// When the language changes, the menu, the home page and the views are rebuilt in the new language.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly Dictionary<string, FrameworkElement> _views = new();
    private readonly List<ToolWindow> _windows = new();
    private Tool? _current;
    private HomeView _home = null!;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarGrid);
        Theme.Apply(this);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1480, 940));

        BtnRelaunchAdmin.Visibility = App.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        AdminIndicator.Visibility = App.IsAdmin ? Visibility.Visible : Visibility.Collapsed;

        CreateHome();
        ApplyTexts();
        BuildMenu();
        UpdateBreadcrumb();
        Lang.Changed += OnLanguageChanged;
        Closed += (_, _) =>
        {
            Lang.Changed -= OnLanguageChanged;
            foreach (var v in _views.Values.OfType<IToolView>()) v.Deactivate();
            foreach (var w in _windows.ToList()) w.Close();
        };
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _home.RefreshInitial());
    }

    private void CreateHome()
    {
        if (_home is not null) ContentArea.Children.Remove(_home);
        _home = new HomeView { Visibility = _current is null ? Visibility.Visible : Visibility.Collapsed };
        _home.OpenRequested += (h, newWindow) => { if (newWindow) OpenInWindow(h); else Open(h); };
        _home.ActionCompleted += h => (_views.GetValueOrDefault(h.Id) as IToolView)?.Reload();
        ContentArea.Children.Insert(0, _home);
    }

    /// <summary>Texts of the window itself (they are not in XAML so they follow a language change).</summary>
    private void ApplyTexts()
    {
        TxtMode.Text = App.IsAdmin ? T("· Administrator") : T("· Standard user");
        TxtNewWindow.Text = T("New window");
        TxtAdmin.Text = T("Administrator");
        Menu.PaneTitle = T("Categories");
        ToolTipService.SetToolTip(BtnBack, T("Back to Tools (Alt+←)"));
        ToolTipService.SetToolTip(BtnNewWindow, T("Also open this tool in a new window (to have several side by side)"));
        Fa.Label(BtnLanguage, T("Language"), T("Change the language of the app"));
        Fa.Label(BtnThemes, T("Themes"), T("Change the colors of the app"));
        Fa.Label(BtnRelaunchAdmin, T("Relaunch as administrator"),
            T("Closes and reopens the app with administrator permissions (Windows will ask for confirmation). Keeps the open tool."));
        ToolTipService.SetToolTip(AdminIndicator, T("The app runs with administrator permissions: all tools have full access."));
        Ui.SensitiveTexts(SensitiveInfo);
    }

    // ------------------------------------------------------------ language
    /// <summary>Unapplied changes in the open views and windows.</summary>
    public int PendingChanges => _views.Values.OfType<IToolView>().Sum(v => v.PendingChanges) + _windows.Sum(w => w.PendingChanges);

    /// <summary>Rebuilds everything in the new language: menu, home, catalog and the open tool (as a new instance).</summary>
    private void OnLanguageChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var reopen = _current;
            var category = _categoryShown;
            (Host.Content as IToolView)?.Deactivate();
            foreach (var v in _views.Values.OfType<IToolView>()) v.Deactivate();
            _views.Clear();
            Host.Content = null;
            _current = null;
            Context.ResetCatalog();

            ApplyTexts();
            CreateHome();
            Menu.MenuItems.Clear();
            _menu.Clear();
            BuildMenu();
            _home.RefreshAll();
            if (reopen is not null) Open(reopen);
            else ShowCategory(category);
        });
    }

    // ------------------------------------------------------------ side menu
    private readonly Dictionary<string, NavigationViewItem> _menu = new();
    private string? _categoryShown;   // category shown by the home page (null = all)
    private bool _syncing;            // avoids that selecting from code navigates again

    private static string CategoryGlyph(string c) => c switch
    {
        Categories.Privacy => Fa.Privacy, Categories.Security => Fa.Shield, Categories.System => Fa.Repair,
        Categories.Settings => Fa.Palette, _ => Fa.Folder
    };

    private void BuildMenu()
    {
        var all = new NavigationViewItem { Content = T("All tools"), Tag = "*", Icon = Fa.Icon(Fa.Grid, 15) };
        Menu.MenuItems.Add(all); _menu["*"] = all;
        Menu.MenuItems.Add(new NavigationViewItemSeparator());
        foreach (var cat in Categories.Order)
        {
            var item = new NavigationViewItem { Content = Categories.Title(cat), Tag = "cat:" + cat, Icon = Fa.Icon(CategoryGlyph(cat), 15), SelectsOnInvoked = true };
            ToolTipService.SetToolTip(item, Categories.Description(cat));
            foreach (var h in Tools.All.Where(h => h.Category == cat))
            {
                var hi = new NavigationViewItem { Content = h.Name, Tag = "h:" + h.Id, Icon = new FontIcon { Glyph = h.Glyph } };
                ToolTipService.SetToolTip(hi, h.Description);
                item.MenuItems.Add(hi); _menu["h:" + h.Id] = hi;
            }
            Menu.MenuItems.Add(item); _menu["cat:" + cat] = item;
        }
        Select("*");
    }

    /// <summary>Marks a menu item without navigating (expanding its category if it is a tool).</summary>
    private void Select(string key)
    {
        if (!_menu.TryGetValue(key, out var item)) return;
        _syncing = true;
        try
        {
            if (key.StartsWith("h:") && Tools.Find(key[2..]) is { } h && _menu.TryGetValue("cat:" + h.Category, out var parent)) Expand(parent);
            if (key.StartsWith("cat:")) Expand(item);
            Menu.SelectedItem = item;
        }
        finally { _syncing = false; }
    }

    /// <summary>Expands a menu category. Deferred one cycle: inside SelectionChanged NavigationView reverts it.</summary>
    private void Expand(NavigationViewItem item) =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => item.IsExpanded = true);

    private void Menu_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncing || args.SelectedItem is not NavigationViewItem { Tag: string t }) return;
        if (t == "*") ShowCategory(null);
        else if (t.StartsWith("cat:")) ShowCategory(t[4..]);
        else if (t.StartsWith("h:")) Open(t[2..]);
    }

    // ------------------------------------------------------------ navigation
    public FrameworkElement Open(Tool h)
    {
        if (_current == h && Host.Content is FrameworkElement already) return already;
        (Host.Content as IToolView)?.Deactivate();
        if (!_views.TryGetValue(h.Id, out var view)) _views[h.Id] = view = h.Create();
        _current = h;
        _categoryShown = h.Category;
        Host.Content = view;
        Host.Visibility = Visibility.Visible;
        SensitiveInfo.IsOpen = h.Sensitive;
        _home.Visibility = Visibility.Collapsed;
        (view as IToolView)?.Activate();
        Select("h:" + h.Id);
        UpdateBreadcrumb();
        return view;
    }

    public FrameworkElement? Open(string id) => Tools.Find(id) is { } h ? Open(h) : null;

    /// <summary>Shows the tools of one category on the home page (null = all), closing the open tool.</summary>
    public void ShowCategory(string? cat)
    {
        if (_current is { } open)
        {
            (Host.Content as IToolView)?.Deactivate();
            Host.Content = null;
            _current = null;
            Host.Visibility = Visibility.Collapsed;
            _home.Visibility = Visibility.Visible;
            _ = _home.Refresh(open.Id);
        }
        SensitiveInfo.IsOpen = false;
        _categoryShown = cat;
        _home.ShowCategory(cat);
        Select(cat is null ? "*" : "cat:" + cat);
        UpdateBreadcrumb();
    }

    /// <summary>Back: from the tool to its category, and from the category to all.</summary>
    public void GoHome() => ShowCategory(_current is not null ? _current.Category : null);

    private void UpdateBreadcrumb()
    {
        var items = new List<string> { T("Tools") };
        if (_current is not null) { items.Add(Categories.Title(_current.Category)); items.Add(_current.Name); }
        else if (_categoryShown is not null) items.Add(Categories.Title(_categoryShown));
        Breadcrumb.ItemsSource = items;
        BtnBack.IsEnabled = _current is not null || _categoryShown is not null;
        BtnNewWindow.Visibility = _current is null ? Visibility.Collapsed : Visibility.Visible;
        Title = _current is not null ? $"{_current.Name} · des-telemetria"
              : _categoryShown is not null ? $"{Categories.Title(_categoryShown)} · des-telemetria" : "des-telemetria";
    }

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0) ShowCategory(null);
        else if (args.Index == 1) ShowCategory(_current?.Category ?? _categoryShown);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoHome();

    private void NewWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_current is { } h) OpenInWindow(h);
    }

    public void OpenInWindow(Tool h)
    {
        var w = new ToolWindow(h);
        _windows.Add(w);
        w.Closed += (_, _) => _windows.Remove(w);
        w.Activate();
    }

    // ------------------------------------------------------------ relaunch as administrator
    private void Elevate_Click(object sender, RoutedEventArgs e) => RelaunchAsAdmin();
    private void Themes_Click(object sender, RoutedEventArgs e) => Open("themes");
    private void Language_Click(object sender, RoutedEventArgs e) => Open("language");

    /// <summary>Relaunches the app elevated (UAC) reopening the current tool and closes this instance.</summary>
    public async void RelaunchAsAdmin()
    {
        if (App.IsAdmin) return;

        var pending = PendingChanges;
        if (pending > 0)
        {
            var dlg = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = T("There are unapplied changes"),
                Content = T("You have {0} pending changes that will be lost when relaunching the app. Relaunch anyway?", pending),
                PrimaryButtonText = T("Relaunch"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Close
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = _current is null ? "" : $"--tool {_current.Id}",
                WorkingDirectory = AppContext.BaseDirectory
            });
            foreach (var v in _views.Values.OfType<IToolView>()) v.Deactivate();
            Application.Current.Exit();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            await Notice(T("Elevation cancelled"), T("Administrator permissions were not granted; the app stays in standard user mode."));
        }
        catch (Exception ex)
        {
            await Notice(T("Could not relaunch as administrator"), ex.Message);
        }
    }

    private async Task Notice(string title, string text) =>
        await new ContentDialog { XamlRoot = Root.XamlRoot, Title = title, Content = text, CloseButtonText = T("Close") }.ShowAsync();

    // ------------------------------------------------------------ command line arguments
    /// <summary>--tool &lt;id&gt; · --processes · --detail &lt;PID&gt; · --find-hidden (the Spanish names still work).</summary>
    public void ProcessArguments(string[] a)
    {
        string? Value(params string[] names)
        {
            var i = Array.FindIndex(a, x => names.Any(n => x.Equals(n, StringComparison.OrdinalIgnoreCase)));
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }
        bool Has(params string[] names) => a.Any(x => names.Any(n => x.Equals(n, StringComparison.OrdinalIgnoreCase)));

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            if (Value("--tool", "--herramienta") is { } id) Open(id);
            var detail = Value("--detail", "--detalle");
            var hidden = Has("--find-hidden", "--buscar-ocultos");
            if (Has("--processes", "--procesos") || hidden || detail is not null)
            {
                var v = (ProcessesView)Open("processes")!;
                if (int.TryParse(detail, out var pid)) await v.OpenDetailPid(pid);
                if (hidden) await v.FindHidden();
            }
        });
    }
}
