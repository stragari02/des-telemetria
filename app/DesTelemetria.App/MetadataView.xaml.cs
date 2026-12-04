using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using DesTelemetria.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace DesTelemetria;

public sealed class MetaItem : INotifyPropertyChanged
{
    public MetaItem(FileMetadata m) { M = m; }
    public FileMetadata M { get; }
    public string Name => Path.GetFileName(M.Path);
    public string Glyph => M.Kind switch { "Photo" => "\uEB9F", "Office" => "\uE8A5", "PDF" => "\uEA90", _ => "\uE8A5" };
    public Visibility GpsVis => M.HasGps ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PersonalVis => M.HasPersonal ? Visibility.Visible : Visibility.Collapsed;
    public string SummaryText => M.Error is not null ? T("Error: {0}", M.Error)
        : !M.HasAnything ? T("No relevant metadata")
        : string.Join(" · ", M.Data.Take(4).Select(d => $"{T(d.Field)}: {d.Value}"));
    private string _state = "";
    public string State { get => _state; set { _state = value; PropertyChanged?.Invoke(this, new(nameof(State))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Metadata cleaner tool.</summary>
public sealed partial class MetadataView : UserControl, IToolView
{
    public ObservableCollection<MetaItem> Items { get; } = new();

    public MetadataView() { InitializeComponent(); }

    public void Activate() { }
    public void Deactivate() { }

    public static Summary ComputeSummary()
    {
        var photos = Metadata.RecentPhotos(150).ToList();
        if (photos.Count == 0) return new(T("Drag photos or documents to review them"), SummaryLevel.Neutral);
        // Persistent cache per photo (date + size) and parallel reading of the missing ones.
        var cache = FileCache<bool>.Load("gps-cache.json");
        var missing = photos.Where(f => !cache.TryGet(f, out _)).ToList();
        Parallel.ForEach(missing, new ParallelOptions { MaxDegreeOfParallelism = 8 }, f =>
        {
            try { cache.Set(f, Metadata.Read(f).GetAwaiter().GetResult().HasGps); } catch { }
        });
        cache.Save(photos);
        var gps = photos.Count(f => cache.TryGet(f, out var has) && has);
        return new(T("{0} of your {1} recent photos reveal their GPS location", gps, photos.Count), gps > 0 ? SummaryLevel.Warning : SummaryLevel.Good);
    }

    // ------------------------------------------------------------ file input
    private async Task Add(IEnumerable<string> paths)
    {
        var list = paths.Where(r => Metadata.Extensions.Contains(Path.GetExtension(r), StringComparer.OrdinalIgnoreCase))
                        .Where(r => !Items.Any(e => e.M.Path.Equals(r, StringComparison.OrdinalIgnoreCase))).ToList();
        if (list.Count == 0) { Info(InfoBarSeverity.Informational, T("Nothing to add"), T("Supported types: JPG, PNG, HEIC, TIFF, DOCX, XLSX, PPTX and PDF.")); return; }
        Bar.Visibility = Visibility.Visible;
        try
        {
            foreach (var r in list)
            {
                var m = await Task.Run(() => Metadata.Read(r));
                Items.Add(new MetaItem(m));
            }
            Sort();
            var gps = Items.Count(e => e.M.HasGps);
            TxtSubtitle.Text = T("{0} files · {1} with GPS location · {2} with personal data", Items.Count, gps, Items.Count(e => e.M.HasPersonal));
            UpdateButtons();
        }
        finally { Bar.Visibility = Visibility.Collapsed; }
    }

    private void Sort()
    {
        var order = Items.OrderByDescending(e => e.M.HasGps).ThenByDescending(e => e.M.HasPersonal).ThenByDescending(e => e.M.HasAnything).ToList();
        Items.Clear();
        foreach (var e in order) Items.Add(e);
    }

    private void UpdateButtons()
    {
        var n = Items.Count(e => e.M.Cleanable && e.M.HasAnything && e.State.Length == 0);
        BtnCleanAll.IsEnabled = n > 0;
        TxtCleanAll.Text = n > 0 ? T("Clean {0}", n) : T("Clean all");
    }

    private void Zone_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = T("Review metadata");
    }

    private async void Zone_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = new List<string>();
        foreach (var i in items)
        {
            if (i is StorageFile f) paths.Add(f.Path);
            else if (i is StorageFolder d)
                try { paths.AddRange(Directory.EnumerateFiles(d.Path, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true }).Take(500)); } catch { }
        }
        await Add(paths);
    }

    private async void PickFiles_Click(object sender, RoutedEventArgs e)
    {
        // Classic dialog: the WinUI picker fails (and closed the app) when it runs as administrator.
        List<string> files;
        try { files = NativeDialogs.PickFiles(this, T("Photos and documents"), Metadata.Extensions); }
        catch (Exception ex) { Info(InfoBarSeverity.Error, T("Could not open the file dialog"), ex.Message); return; }
        if (files.Count > 0) await Add(files);
    }

    private async void RecentPhotos_Click(object sender, RoutedEventArgs e)
    {
        Bar.Visibility = Visibility.Visible;
        var photos = await Task.Run(() => Metadata.RecentPhotos(150).ToList());
        await Add(photos);
        var gps = Items.Count(x => x.M.HasGps);
        Info(gps > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
             gps > 0 ? Plural(gps, "{0} photo reveals where it was taken", "{0} photos reveal where they were taken") : T("No recent photo has a GPS location"),
             gps > 0 ? T("Before sharing them, create clean copies. To keep the phone from saving the location, turn off «Location tags» in the camera app.")
                     : T("Still, review Office documents before sending them: they usually carry your name and your company name."));
    }

    // ------------------------------------------------------------ detail
    private MetaItem? Sel => FileList.SelectedItem as MetaItem;

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs? e)
    {
        if (Sel is not { } i) { DetPanel.Visibility = Visibility.Collapsed; DetEmpty.Visibility = Visibility.Visible; return; }
        DetPanel.Visibility = Visibility.Visible; DetEmpty.Visibility = Visibility.Collapsed;
        var m = i.M;
        DetName.Text = Path.GetFileName(m.Path);
        DetGps.IsOpen = m.HasGps;
        if (m.HasGps)
            DetGps.Message = T("Coordinates: {0}, {1}.", m.Latitude!.Value.ToString("0.00000", CultureInfo.InvariantCulture), m.Longitude!.Value.ToString("0.00000", CultureInfo.InvariantCulture)) + " "
                             + T("Anyone who receives this photo can see on a map where it was taken (for example, your home).");
        var data = new List<(string, string)> { (T("File"), Scanner.Compact(m.Path)), (T("Type"), T(m.Kind)) };
        data.AddRange(m.Data.Select(d => (T(d.Field), d.Value)));
        if (m.Error is not null) data.Add((T("Error"), m.Error));
        DetData.Children.Clear(); DetData.RowDefinitions.Clear();
        for (var k = 0; k < data.Count; k++)
        {
            DetData.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var a = new TextBlock { Text = data[k].Item1, FontSize = 12, Foreground = Ui.R("TextFillColorSecondaryBrush") };
            var b = new TextBlock { Text = data[k].Item2, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(a, k); Grid.SetRow(b, k); Grid.SetColumn(b, 1);
            DetData.Children.Add(a); DetData.Children.Add(b);
        }
        BtnCleanOne.IsEnabled = m.Cleanable && m.HasAnything;
        DetNote.Text = !m.Cleanable
            ? (m.Kind == "PDF" ? T("PDFs are only reviewed. To clean them, in Acrobat: File > Properties, or Microsoft «Print to PDF».")
               : T("HEIC and TIFF are only reviewed. To clean them, convert them to JPG and add them again."))
            : m.Kind == "Office"
                ? T("Author, last author, company, manager, keywords and description are emptied. Names in comments and tracked changes are removed with File > Info > Inspect Document.")
                : T("EXIF (including GPS), XMP, IPTC and comments are removed without recompressing the image. The original is not touched.");
        if (i.State.Length > 0) DetNote.Text = i.State + "\n" + DetNote.Text;
    }

    private async void CleanOne_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is { } i) { await CleanItem(i); FileList_SelectionChanged(this, null); UpdateButtons(); }
    }

    private async void CleanAll_Click(object sender, RoutedEventArgs e)
    {
        var list = Items.Where(x => x.M.Cleanable && x.M.HasAnything && x.State.Length == 0).ToList();
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = Plural(list.Count, "Create {0} clean copy?", "Create {0} clean copies?"),
            Content = T("A «(clean)» copy without metadata will be created next to each file. The originals are not modified."),
            PrimaryButtonText = T("Create copies"), CloseButtonText = T("Cancel"), DefaultButton = ContentDialogButton.Primary
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        Bar.Visibility = Visibility.Visible;
        var ok = 0;
        foreach (var i in list) if (await CleanItem(i)) ok++;
        Bar.Visibility = Visibility.Collapsed;
        Info(InfoBarSeverity.Success, T("{0} of {1} clean copies created", ok, list.Count), T("Share the «(clean)» copies. You can delete the originals if you no longer need them."));
        UpdateButtons();
    }

    private async Task<bool> CleanItem(MetaItem i)
    {
        try
        {
            var target = await Metadata.Clean(i.M.Path);
            var check = await Metadata.Read(target);
            var left = check.Data.Where(d => d.Field is not ("Program" or "Date taken")).ToList();
            i.State = check.HasGps ? "⚠ " + T("The copy still has GPS")
                    : left.Count == 0 ? "✓ " + T("Clean copy: {0}", Path.GetFileName(target))
                    : "✓ " + T("Copy created ({0} data left): {1}", left.Count, Path.GetFileName(target));
            return !check.HasGps;
        }
        catch (Exception ex) { i.State = T("Error: {0}", ex.Message); return false; }
    }

    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (Sel is { } i && File.Exists(i.M.Path)) Process.Start("explorer.exe", $"/select,\"{i.M.Path}\"");
    }

    private void Info(InfoBarSeverity s, string t, string m)
    {
        InfoResult.Severity = s; InfoResult.Title = t; InfoResult.Message = m; InfoResult.IsOpen = true;
    }
}
