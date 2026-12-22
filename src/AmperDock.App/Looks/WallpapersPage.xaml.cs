using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AmperDock.Core;
using AmperDock.Shell;

namespace AmperDock.App.Looks;

/// <summary>
/// Wallpapers (a tab of the AmperDock window): the wallpaper slideshow made visible. Shows every picture in
/// the slideshow folder, lets people add and remove pictures, switch the slideshow on or off, and pick its
/// timing. Windows does the actual slideshow (IDesktopWallpaper); this page only drives it.
/// </summary>
public partial class WallpapersPage : UserControl
{
    private static readonly string[] PictureTypes = [".jpg", ".jpeg", ".jfif", ".png", ".bmp", ".gif", ".tif", ".tiff"];
    private const string FolderSetting = "slideshow_folder";

    private readonly LookService _looks;
    private readonly SettingsStore _store;
    private string _folder = "";
    private bool _syncing;
    private int _thumbGeneration;
    private readonly Dictionary<string, (DateTime Written, ImageSource Thumb)> _thumbs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Where AmperDock keeps a slideshow when the person hasn't picked a folder: easy to find in Pictures.</summary>
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "AmperDock Slideshow");

    public WallpapersPage(LookService looks, SettingsStore store)
    {
        _looks = looks;
        _store = store;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            WallpaperWatcher.Shared.Changed -= OnWallpaperChanged;
            WallpaperWatcher.Shared.Changed += OnWallpaperChanged;
            Refresh();
        };
        Unloaded += (_, _) => WallpaperWatcher.Shared.Changed -= OnWallpaperChanged;
    }

    private Window? Owner => Window.GetWindow(this);

    private void OnWallpaperChanged() => Dispatcher.BeginInvoke(Refresh);

    // ---------------------------------------------------------------- reading what Windows is doing

    /// <summary>Read the slideshow from Windows and redraw everything.</summary>
    public void Refresh()
    {
        WallpaperSnapshot? snap = null;
        try { snap = Wallpapers.Snapshot(); } catch (Exception ex) { App.Log(ex); }
        var running = snap is { Slideshow: true };
        var runningFolder = running && snap!.SlideshowItems.Count == 1 && Directory.Exists(snap.SlideshowItems[0]) ? snap.SlideshowItems[0] : null;
        _folder = runningFolder ?? (SavedFolder() is { } saved && Directory.Exists(saved) ? saved : DefaultFolder);

        _syncing = true;
        try
        {
            SlideshowOn.IsChecked = running;
            if (running)
            {
                ShowShuffle.IsChecked = Wallpapers.IsShuffled(snap!);
                SelectInterval(TimeSpan.FromMilliseconds(snap!.SlideshowTick));
            }
        }
        finally { _syncing = false; }

        NextButton.IsEnabled = running;
        StateText.Text = running
            ? $"On. The picture changes every {IntervalName()}{(ShowShuffle.IsChecked == true ? ", in a random order" : "")}."
            : "Off. Turn it on to change your wallpaper by itself, using the pictures below.";
        FolderText.Text = runningFolder is null && running
            ? "Windows is showing a list of pictures from different places. Turn the slideshow off and on to use the folder below instead."
            : $"These are the pictures in {FriendlyFolder(_folder)}.";

        var current = SafeCurrentPicture();
        BuildPictures(Pictures(), current);
        BuildGallery(current);
    }

    private string? SavedFolder()
    {
        try { return _store.GetSetting(FolderSetting) is { } json ? System.Text.Json.JsonSerializer.Deserialize<string?>(json) : null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private void SaveFolder() => _store.SetSetting(FolderSetting, System.Text.Json.JsonSerializer.Serialize(_folder));

    private List<string> Pictures()
    {
        try
        {
            return Directory.Exists(_folder)
                ? Directory.EnumerateFiles(_folder).Where(IsPicture).OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool IsPicture(string path) => PictureTypes.Contains(Path.GetExtension(path).ToLowerInvariant());

    private static string? SafeCurrentPicture()
    {
        try { return Wallpapers.CurrentPicture(); } catch (Exception) { return null; }
    }

    private string FriendlyFolder(string folder)
    {
        if (string.Equals(folder, LookService.SlideshowDir, StringComparison.OrdinalIgnoreCase)) return "AmperDock's look pack slideshow";
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        return folder.StartsWith(pictures, StringComparison.OrdinalIgnoreCase) ? "Pictures" + folder[pictures.Length..] : folder;
    }

    // ---------------------------------------------------------------- timing

    private TimeSpan ChosenInterval() =>
        TimeSpan.FromMinutes((ShowInterval.SelectedItem as ComboBoxItem)?.Tag is string tag && int.TryParse(tag, out var m) ? m : 10);

    private string IntervalName() => (ShowInterval.SelectedItem as ComboBoxItem)?.Content as string ?? "10 minutes";

    /// <summary>Pick the timing closest to what Windows is using.</summary>
    private void SelectInterval(TimeSpan tick)
    {
        var best = ShowInterval.Items.Cast<ComboBoxItem>()
            .MinBy(i => Math.Abs(int.Parse((string)i.Tag) - tick.TotalMinutes));
        ShowInterval.SelectedItem = best;
    }

    private void OnTimingChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        if (SlideshowOn.IsChecked == true) Try(() => Start(first: null), "Couldn't change the timing");
        else Refresh();
    }

    // ---------------------------------------------------------------- on / off

    private void OnSlideshowToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        if (SlideshowOn.IsChecked == true)
        {
            if (Pictures().Count == 0)
            {
                Say("Add some pictures first, then turn the slideshow on.", error: true);
                _syncing = true; SlideshowOn.IsChecked = false; _syncing = false;
                return;
            }
            Try(() => Start(first: null), "Couldn't start the slideshow", "Slideshow on.");
        }
        else
        {
            // Windows stops a slideshow when one picture is set: keep the one that's showing now
            var keep = SafeCurrentPicture() ?? Pictures().FirstOrDefault();
            if (keep is null) { Refresh(); return; }
            Try(() => Wallpapers.Set(keep), "Couldn't stop the slideshow", "Slideshow off. Your wallpaper stays on this picture.");
        }
    }

    /// <summary>(Re)start the slideshow on the folder with the chosen timing; <paramref name="first"/> shows straight away.</summary>
    private void Start(string? first)
    {
        Directory.CreateDirectory(_folder);
        Wallpapers.StartSlideshow(_folder, ChosenInterval(), ShowShuffle.IsChecked == true, first);
        SaveFolder();
    }

    private void OnNext(object sender, RoutedEventArgs e) => Try(Wallpapers.NextPicture, "Couldn't move to the next picture");

    // ---------------------------------------------------------------- adding and removing pictures

    private void OnAddPictures(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add pictures to your slideshow",
            Multiselect = true,
            Filter = "Pictures|" + string.Join(";", PictureTypes.Select(t => "*" + t)),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dialog.ShowDialog(Owner) != true) return;
        Try(() =>
        {
            var added = dialog.FileNames.Count(f => CopyIn(f, Path.GetFileName(f)));
            AfterAdding(added);
        }, "Couldn't add those pictures");
    }

    /// <summary>Every wallpaper that comes with AmperDock: the look packs' and the extra ones, Christmas first.</summary>
    private List<(string Name, string Wallpaper)> AmperDockWallpapers()
    {
        var catalog = _looks.Catalog;
        return catalog.ThemePacks.Select(p => (p.Name, p.Wallpaper))
            .Concat(catalog.SlideshowWallpapers.Select(w => (w.Name, w.Wallpaper)))
            .Where(p => p.Wallpaper.Length > 0 && File.Exists(LookCatalog.FullPath(p.Wallpaper)))
            .DistinctBy(p => p.Wallpaper)
            .OrderBy(p => p.Name.Contains("Christmas", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();
    }

    private static string SlideshowName((string Name, string Wallpaper) w) => $"AmperDock - {Safe(w.Name)}{Path.GetExtension(w.Wallpaper)}";

    private void OnAddAmperDock(object sender, RoutedEventArgs e) => Try(() =>
    {
        var added = AmperDockWallpapers().Count(w => CopyIn(LookCatalog.FullPath(w.Wallpaper), SlideshowName(w)));
        AfterAdding(added);
    }, "Couldn't add the AmperDock wallpapers");

    private void AddOne((string Name, string Wallpaper) w) => Try(() =>
    {
        var added = CopyIn(LookCatalog.FullPath(w.Wallpaper), SlideshowName(w)) ? 1 : 0;
        AfterAdding(added);
        if (added == 1) Say($"Added {w.Name} to your slideshow.");
    }, "Couldn't add that wallpaper");

    /// <summary>Make one AmperDock wallpaper the desktop picture (a copy in AmperDock's own folder, so updates can't move it).</summary>
    private void UseNow((string Name, string Wallpaper) w) => Try(() =>
    {
        var inShow = Path.Combine(_folder, SlideshowName(w));
        if (SlideshowOn.IsChecked == true && File.Exists(inShow)) { Start(first: inShow); Refresh(); Say($"Showing {w.Name}."); return; }
        var dir = Path.Combine(LookService.LooksDir, "wallpapers");
        Directory.CreateDirectory(dir);
        var copy = Path.Combine(dir, Path.GetFileName(w.Wallpaper));
        File.Copy(LookCatalog.FullPath(w.Wallpaper), copy, overwrite: true);
        Wallpapers.Set(copy);
        Refresh();
        Say(SlideshowOn.IsChecked == true ? $"Showing {w.Name}." : $"{w.Name} is your wallpaper now.");
    }, "Couldn't set that wallpaper");

    /// <summary>Copy a picture into the slideshow folder. False when it's missing or already there.</summary>
    private bool CopyIn(string source, string name)
    {
        if (!File.Exists(source)) return false;
        Directory.CreateDirectory(_folder);
        var dest = Path.Combine(_folder, name);
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) return false;
        if (File.Exists(dest))
        {
            if (new FileInfo(dest).Length == new FileInfo(source).Length) return false;   // the same picture, added before
            var stem = Path.GetFileNameWithoutExtension(name);
            var n = 2;
            do dest = Path.Combine(_folder, $"{stem} ({n++}){Path.GetExtension(name)}"); while (File.Exists(dest));
        }
        File.Copy(source, dest);
        return true;
    }

    private static string Safe(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c));

    private void AfterAdding(int added)
    {
        SaveFolder();
        if (added > 0 && SlideshowOn.IsChecked == true) Start(first: null);   // so Windows picks the new pictures up
        Refresh();
        Say(added switch
        {
            0 => "Those pictures are already in your slideshow.",
            1 => "Added 1 picture.",
            _ => $"Added {added} pictures.",
        });
    }

    private void Remove(string path)
    {
        var showing = string.Equals(SafeCurrentPicture(), path, StringComparison.OrdinalIgnoreCase);
        Try(() =>
        {
            if (showing && SlideshowOn.IsChecked == true) Wallpapers.NextPicture();
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            Refresh();
            Say($"Removed {Path.GetFileNameWithoutExtension(path)}. It's in the Recycle Bin if you want it back.");
        }, "Couldn't remove that picture");
    }

    private void ShowNow(string path) => Try(() =>
    {
        if (SlideshowOn.IsChecked == true) Start(first: path);   // carry on with the slideshow from this picture
        else Wallpapers.Set(path);
        Refresh();
    }, "Couldn't show that picture");

    // ---------------------------------------------------------------- the folder

    private void OnPickFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose the folder of pictures for your slideshow",
            InitialDirectory = Directory.Exists(_folder) ? _folder : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dialog.ShowDialog(Owner) != true) return;
        _folder = dialog.FolderName;
        SaveFolder();
        if (SlideshowOn.IsChecked == true && Pictures().Count > 0) Try(() => Start(first: null), "Couldn't switch folders");
        Refresh();
        Say($"Now using {FriendlyFolder(_folder)}.");
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) => Try(() =>
    {
        Directory.CreateDirectory(_folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_folder}\"") { UseShellExecute = true });
    }, "Couldn't open the folder");

    // ---------------------------------------------------------------- picture cards

    private void BuildPictures(List<string> pictures, string? current)
    {
        PictureCards.Children.Clear();
        EmptyText.Visibility = pictures.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var generation = ++_thumbGeneration;
        foreach (var path in pictures)
        {
            var showing = string.Equals(path, current, StringComparison.OrdinalIgnoreCase);
            var pic = new Image { Width = 200, Height = 112, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(pic, BitmapScalingMode.HighQuality);
            var clip = new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = pic, Width = 200, Height = 112 };
            clip.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
            clip.Clip = new RectangleGeometry(new Rect(0, 0, 200, 112), 10, 10);

            var name = new TextBlock
            {
                Text = Path.GetFileNameWithoutExtension(path), TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(2, 8, 0, 0), ToolTip = Path.GetFileName(path),
            };
            name.SetResourceReference(StyleProperty, "Text.BodyStrong");
            var note = new TextBlock { Text = showing ? "Showing now" : "Click to show now", Margin = new Thickness(2, 0, 0, 0) };
            note.SetResourceReference(StyleProperty, "Text.Caption");

            var remove = new Button { Content = "Remove", Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            remove.SetResourceReference(StyleProperty, "Btn.Ghost");
            AutomationProperties.SetName(remove, $"Remove {Path.GetFileNameWithoutExtension(path)} from the slideshow");
            remove.Click += (_, e) => { e.Handled = true; Remove(path); };

            var card = new Border
            {
                Width = 218, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(8), CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(showing ? 2 : 1), Focusable = true, Cursor = Cursors.Hand,
                Child = new StackPanel { Children = { clip, name, note, remove } },
            };
            card.SetResourceReference(Border.BorderBrushProperty, showing ? "Brush.FocusRing" : "Brush.Border");
            card.SetResourceReference(Border.BackgroundProperty, showing ? "Brush.AccentSoft" : "Brush.SurfaceRaised");
            AutomationProperties.SetName(card, $"{Path.GetFileNameWithoutExtension(path)}{(showing ? ", showing now" : "")}");
            clip.MouseLeftButtonUp += (_, _) => ShowNow(path);
            name.MouseLeftButtonUp += (_, _) => ShowNow(path);
            card.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { ShowNow(path); e.Handled = true; } };
            PictureCards.Children.Add(card);

            // thumbnails load off the UI thread, small and without locking the file (so it can be removed),
            // and are kept, so a slideshow moving on doesn't decode every picture again
            SetThumb(pic, path, generation);
        }
    }

    /// <summary>All of AmperDock's wallpapers, always visible, so people can look at them before adding any.</summary>
    private void BuildGallery(string? current)
    {
        GalleryCards.Children.Clear();
        var all = AmperDockWallpapers();
        GalleryText.Text = $"All {all.Count} wallpapers that come with AmperDock. Click one to use it now, or add it to your slideshow.";
        var generation = _thumbGeneration;
        foreach (var w in all)
        {
            var source = LookCatalog.FullPath(w.Wallpaper);
            var inShow = File.Exists(Path.Combine(_folder, SlideshowName(w)));
            var showing = current is not null && (string.Equals(Path.GetFileName(current), Path.GetFileName(w.Wallpaper), StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(current), SlideshowName(w), StringComparison.OrdinalIgnoreCase));
            var pic = new Image { Width = 200, Height = 112, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(pic, BitmapScalingMode.HighQuality);
            var clip = new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = pic, Width = 200, Height = 112 };
            clip.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
            clip.Clip = new RectangleGeometry(new Rect(0, 0, 200, 112), 10, 10);
            var name = new TextBlock { Text = w.Name, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 8, 0, 0) };
            name.SetResourceReference(StyleProperty, "Text.BodyStrong");
            var note = new TextBlock { Text = showing ? "Showing now" : inShow ? "In your slideshow" : "Click to use it now", Margin = new Thickness(2, 0, 0, 0) };
            note.SetResourceReference(StyleProperty, "Text.Caption");
            var add = new Button
            {
                Content = inShow ? "In your slideshow" : "Add to slideshow", IsEnabled = !inShow,
                Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
            };
            add.SetResourceReference(StyleProperty, "Btn.Ghost");
            AutomationProperties.SetName(add, $"Add {w.Name} to the slideshow");
            add.Click += (_, e) => { e.Handled = true; AddOne(w); };
            var card = new Border
            {
                Width = 218, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(8), CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(showing ? 2 : 1), Focusable = true, Cursor = Cursors.Hand,
                Child = new StackPanel { Children = { clip, name, note, add } },
            };
            card.SetResourceReference(Border.BorderBrushProperty, showing ? "Brush.FocusRing" : "Brush.Border");
            card.SetResourceReference(Border.BackgroundProperty, showing ? "Brush.AccentSoft" : "Brush.SurfaceRaised");
            AutomationProperties.SetName(card, $"{w.Name} wallpaper{(showing ? ", showing now" : "")}");
            clip.MouseLeftButtonUp += (_, _) => UseNow(w);
            name.MouseLeftButtonUp += (_, _) => UseNow(w);
            card.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { UseNow(w); e.Handled = true; } };
            GalleryCards.Children.Add(card);
            SetThumb(pic, source, generation);
        }
    }

    /// <summary>Show a picture's thumbnail: from the cache, or decoded off the UI thread.</summary>
    private void SetThumb(Image pic, string path, int generation)
    {
        var written = File.GetLastWriteTimeUtc(path);
        if (_thumbs.TryGetValue(path, out var cached) && cached.Written == written) { pic.Source = cached.Thumb; return; }
        Task.Run(() => LoadThumb(path)).ContinueWith(t =>
        {
            if (t.Result is not { } source) return;
            _thumbs[path] = (written, source);
            if (generation == _thumbGeneration) pic.Source = source;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static ImageSource? LoadThumb(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 400;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception) { return null; }   // a picture Windows can't read just shows an empty card
    }

    // ---------------------------------------------------------------- messages

    private void Say(string text, bool error = false)
    {
        Status.Text = text;
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "Brush.Danger" : "Brush.TextMuted");
    }

    private void Try(Action action, string what, string? done = null)
    {
        try
        {
            action();
            if (done is not null) { Refresh(); Say(done); }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Refresh();
            Say($"{what}: {ex.Message}", error: true);
        }
    }
}
