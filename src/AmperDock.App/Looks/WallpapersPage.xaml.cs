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

    /// <summary>One wallpaper card: an AmperDock wallpaper, or one of the person's own pictures in a group they made.</summary>
    private sealed record WallItem(string Key, string Id, string Name, string Source, string SlideshowName, bool Own);

    private enum Naming { New, Rename }

    private List<WallItem>? _builtIn;
    private readonly List<CustomWallpaperGroup> _custom;
    private string _tab = WallpaperGroups.All;
    private readonly Dictionary<string, WallItem> _picked = new(StringComparer.OrdinalIgnoreCase);
    private Naming _naming;
    private List<WallItem> _pendingForNewGroup = [];

    /// <summary>Where AmperDock keeps a slideshow when the person hasn't picked a folder: easy to find in Pictures.</summary>
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "AmperDock Slideshow");

    public WallpapersPage(LookService looks, SettingsStore store)
    {
        _looks = looks;
        _store = store;
        _custom = WallpaperGroups.LoadCustom(store);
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
        var pictures = Pictures();
        var open = WallpaperGroups.SlideshowOpen(_store);
        SlideshowBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SlideshowArrow.Text = open ? "▾" : "▸";
        SlideshowCount.Text = pictures.Count == 1 ? "1 picture" : $"{pictures.Count} pictures";
        AutomationProperties.SetName(SlideshowHeader, open ? "Hide the pictures in your slideshow" : "Show the pictures in your slideshow");
        BuildPictures(pictures, current);
        BuildGallery(current);
    }

    private void OnToggleSlideshowList(object sender, RoutedEventArgs e)
    {
        WallpaperGroups.SetSlideshowOpen(_store, !WallpaperGroups.SlideshowOpen(_store));
        Refresh();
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

    /// <summary>Every wallpaper that comes with AmperDock, each picture once, Christmas first then by name.</summary>
    private List<WallItem> AmperDockWallpapers()
    {
        if (_builtIn is not null) return _builtIn;
        var catalog = _looks.Catalog;
        var all = catalog.SlideshowWallpapers.Select(w => (w.Name, w.Wallpaper))
            .Concat(catalog.ThemePacks.Select(p => (p.Name, p.Wallpaper)))
            .Where(p => p.Wallpaper.Length > 0 && File.Exists(LookCatalog.FullPath(p.Wallpaper)))
            .DistinctBy(p => p.Wallpaper, StringComparer.OrdinalIgnoreCase);
        // a look pack can borrow another wallpaper's picture (Boo Patch uses Pumpkin Lane): show that picture once,
        // under the wallpaper's own name (the extra wallpapers come first, so theirs wins)
        var kept = new List<WallItem>();
        foreach (var (name, wallpaper) in all)
        {
            var full = LookCatalog.FullPath(wallpaper);
            if (kept.Any(k => SamePicture(k.Source, full))) continue;
            var id = Path.GetFileNameWithoutExtension(wallpaper);
            kept.Add(new WallItem("amperdock:" + id, id, name, full, $"AmperDock - {Safe(name)}{Path.GetExtension(wallpaper)}", Own: false));
        }
        return _builtIn = kept
            .OrderBy(w => WallpaperGroups.InBuiltIn("Christmas", w.Id) ? 0 : 1)
            .ThenBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static bool SamePicture(string a, string b)
    {
        try
        {
            return new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void OnAddAmperDock(object sender, RoutedEventArgs e) => Try(() =>
    {
        var added = AmperDockWallpapers().Count(w => CopyIn(w.Source, w.SlideshowName));
        AfterAdding(added);
    }, "Couldn't add the AmperDock wallpapers");

    /// <summary>Copy wallpapers into the slideshow, with the message by the wallpapers (where the person clicked).</summary>
    private void AddToSlideshow(IReadOnlyCollection<WallItem> items) => Try(() =>
    {
        var added = items.Count(w => CopyIn(w.Source, w.SlideshowName));
        AfterAdding(added, nearGallery: true);
        if (added == 1 && items.Count == 1) Say($"Added {items.First().Name} to your slideshow.", nearGallery: true);
    }, "Couldn't add to your slideshow", nearGallery: true);

    /// <summary>Make one wallpaper the desktop picture (an AmperDock one is copied to AmperDock's own folder, so updates can't move it).</summary>
    private void UseNow(WallItem w) => Try(() =>
    {
        var inShow = Path.Combine(_folder, w.SlideshowName);
        if (SlideshowOn.IsChecked == true && File.Exists(inShow)) { Start(first: inShow); Refresh(); Say($"Showing {w.Name}.", nearGallery: true); return; }
        var picture = w.Source;
        if (!w.Own)
        {
            var dir = Path.Combine(LookService.LooksDir, "wallpapers");
            Directory.CreateDirectory(dir);
            picture = Path.Combine(dir, Path.GetFileName(w.Source));
            File.Copy(w.Source, picture, overwrite: true);
        }
        Wallpapers.Set(picture);
        Refresh();
        Say(SlideshowOn.IsChecked == true ? $"Showing {w.Name}." : $"{w.Name} is your wallpaper now.", nearGallery: true);
    }, "Couldn't set that wallpaper", nearGallery: true);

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

    private void AfterAdding(int added, bool nearGallery = false)
    {
        SaveFolder();
        if (added > 0 && SlideshowOn.IsChecked == true) Start(first: null);   // so Windows picks the new pictures up
        Refresh();
        Say(added switch
        {
            0 => "Those pictures are already in your slideshow.",
            1 => "Added 1 picture to your slideshow.",
            _ => $"Added {added} pictures to your slideshow.",
        }, nearGallery: nearGallery);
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

    // ---------------------------------------------------------------- the wallpapers, in tabs

    private CustomWallpaperGroup? CustomGroup(string name) =>
        _custom.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.CurrentCultureIgnoreCase));

    /// <summary>The wallpapers in a tab: a built-in group, "All", or a group the person made.</summary>
    private List<WallItem> ItemsIn(string tab)
    {
        var builtIn = AmperDockWallpapers();
        if (CustomGroup(tab) is not { } custom) return builtIn.Where(w => WallpaperGroups.InBuiltIn(tab, w.Id)).ToList();
        return custom.Wallpapers.Select(id => builtIn.FirstOrDefault(w => w.Id == id)).OfType<WallItem>()
            .Concat(OwnPictures(custom.Name)).ToList();
    }

    /// <summary>The person's own pictures in one of their groups (the files in that group's folder).</summary>
    private static List<WallItem> OwnPictures(string group)
    {
        var dir = WallpaperGroups.FolderFor(group);
        try
        {
            return Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir).Where(IsPicture).OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
                    .Select(f => new WallItem(f, Path.GetFileNameWithoutExtension(f), Path.GetFileNameWithoutExtension(f), f, Path.GetFileName(f), Own: true))
                    .ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private void BuildTabs()
    {
        GroupTabs.Children.Clear();
        if (_tab != WallpaperGroups.All && CustomGroup(_tab) is null && WallpaperGroups.BuiltIn.All(b => b.Name != _tab)) _tab = WallpaperGroups.All;
        var tabs = new[] { WallpaperGroups.All }.Concat(WallpaperGroups.BuiltIn.Select(b => b.Name)).ToList();
        foreach (var name in tabs)
        {
            var count = ItemsIn(name).Count;
            if (count == 0 && name != _tab) continue;   // a built-in group with nothing in it yet
            AddTab(name, count);
        }
        foreach (var g in _custom) AddTab(g.Name, ItemsIn(g.Name).Count);

        var add = new Button { Content = "+ New group", Margin = new Thickness(0, 0, 8, 8) };
        add.SetResourceReference(StyleProperty, "Btn.Ghost");
        AutomationProperties.SetName(add, "Make a new group of wallpapers");
        add.Click += (_, _) => StartNaming(Naming.New, []);
        GroupTabs.Children.Add(add);
    }

    private void AddTab(string name, int count)
    {
        var selected = name == _tab;
        var tab = new Button { Content = $"{name}  {count}", Margin = new Thickness(0, 0, 8, 8) };
        tab.SetResourceReference(StyleProperty, selected ? "Btn.Primary" : "Btn.Secondary");
        AutomationProperties.SetName(tab, $"{name}, {count} wallpapers{(selected ? ", open" : "")}");
        tab.Click += (_, _) => { _tab = name; BuildGallery(SafeCurrentPicture()); };
        GroupTabs.Children.Add(tab);
    }

    /// <summary>The tabs, the tools for the open tab, and its wallpapers.</summary>
    private void BuildGallery(string? current)
    {
        BuildTabs();
        var custom = CustomGroup(_tab);
        var items = ItemsIn(_tab);
        var inShowCount = items.Count(w => File.Exists(Path.Combine(_folder, w.SlideshowName)));

        AddTabButton.Content = _tab == WallpaperGroups.All ? $"Add all {items.Count} to slideshow" : $"Add all of {_tab} to slideshow";
        AddTabButton.IsEnabled = items.Count > inShowCount;
        AddOwnButton.Visibility = RenameButton.Visibility = DeleteButton.Visibility = custom is null ? Visibility.Collapsed : Visibility.Visible;
        GalleryText.Text = custom is not null && items.Count == 0
            ? "This group is empty. Tick wallpapers in any tab and choose \"Add to a group\", or add your own pictures."
            : $"{items.Count} {(items.Count == 1 ? "wallpaper" : "wallpapers")}{(_tab == WallpaperGroups.All ? " come with AmperDock" : $" in {_tab}")}"
              + (inShowCount > 0 ? $", {inShowCount} already in your slideshow." : ".");
        UpdatePickBar();

        GalleryCards.Children.Clear();
        var generation = _thumbGeneration;
        foreach (var w in items)
        {
            var inShow = File.Exists(Path.Combine(_folder, w.SlideshowName));
            var showing = current is not null && (string.Equals(Path.GetFileName(current), Path.GetFileName(w.Source), StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(current), w.SlideshowName, StringComparison.OrdinalIgnoreCase));
            var pic = new Image { Width = 200, Height = 112, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(pic, BitmapScalingMode.HighQuality);
            var clip = new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = pic, Width = 200, Height = 112 };
            clip.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
            clip.Clip = new RectangleGeometry(new Rect(0, 0, 200, 112), 10, 10);

            // the tick box sits on the picture's corner, so picking several is quick
            var pick = new CheckBox { IsChecked = _picked.ContainsKey(w.Key), Margin = new Thickness(6, 4, 2, 4), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(pick, $"Pick {w.Name}");
            pick.Checked += (_, _) => { _picked[w.Key] = w; UpdatePickBar(); };
            pick.Unchecked += (_, _) => { _picked.Remove(w.Key); UpdatePickBar(); };
            var pickChip = new Border
            {
                Child = pick, CornerRadius = new CornerRadius(8), Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            };
            pickChip.SetResourceReference(Border.BackgroundProperty, "Brush.SurfaceRaised");
            var picture = new Grid { Children = { clip, pickChip } };

            var name = new TextBlock { Text = w.Name, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 8, 0, 0), ToolTip = w.Name };
            name.SetResourceReference(StyleProperty, "Text.BodyStrong");
            var note = new TextBlock { Text = showing ? "Showing now" : inShow ? "In your slideshow" : "Click to use it now", Margin = new Thickness(2, 0, 0, 0) };
            note.SetResourceReference(StyleProperty, "Text.Caption");

            var add = new Button { Content = inShow ? "In your slideshow" : "Add to slideshow", IsEnabled = !inShow, Margin = new Thickness(0, 6, 4, 0) };
            add.SetResourceReference(StyleProperty, "Btn.Ghost");
            AutomationProperties.SetName(add, $"Add {w.Name} to the slideshow");
            add.Click += (_, e) => { e.Handled = true; AddToSlideshow([w]); };
            var buttons = new WrapPanel { Children = { add } };
            if (custom is not null)
            {
                var drop = new Button { Content = "Take out", Margin = new Thickness(0, 6, 0, 0), ToolTip = $"Take {w.Name} out of {custom.Name}" };
                drop.SetResourceReference(StyleProperty, "Btn.Ghost");
                AutomationProperties.SetName(drop, $"Take {w.Name} out of {custom.Name}");
                drop.Click += (_, e) => { e.Handled = true; TakeOutOfGroup(custom, w); };
                buttons.Children.Add(drop);
            }

            var card = new Border
            {
                Width = 218, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(8), CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(showing ? 2 : 1), Focusable = true, Cursor = Cursors.Hand,
                Child = new StackPanel { Children = { picture, name, note, buttons } },
            };
            card.SetResourceReference(Border.BorderBrushProperty, showing ? "Brush.FocusRing" : "Brush.Border");
            card.SetResourceReference(Border.BackgroundProperty, showing ? "Brush.AccentSoft" : "Brush.SurfaceRaised");
            AutomationProperties.SetName(card, $"{w.Name} wallpaper{(showing ? ", showing now" : "")}");
            clip.MouseLeftButtonUp += (_, _) => UseNow(w);
            name.MouseLeftButtonUp += (_, _) => UseNow(w);
            card.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space && e.OriginalSource == card) { UseNow(w); e.Handled = true; } };
            GalleryCards.Children.Add(card);
            SetThumb(pic, w.Source, generation);
        }
    }

    // ---------------------------------------------------------------- picking several

    private void UpdatePickBar()
    {
        PickBar.Visibility = _picked.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PickText.Text = _picked.Count == 1 ? "1 picked" : $"{_picked.Count} picked";
    }

    private void OnAddPicked(object sender, RoutedEventArgs e)
    {
        var items = _picked.Values.ToList();
        _picked.Clear();
        AddToSlideshow(items);
    }

    private void OnClearPicked(object sender, RoutedEventArgs e)
    {
        _picked.Clear();
        BuildGallery(SafeCurrentPicture());
    }

    private void OnAddWholeTab(object sender, RoutedEventArgs e) => AddToSlideshow(ItemsIn(_tab));

    /// <summary>A menu of the person's groups to put the picked wallpapers in, or a new one.</summary>
    private void OnAddPickedToGroup(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = AddToGroupButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var g in _custom)
        {
            var item = new MenuItem { Header = g.Name };
            item.Click += (_, _) => PutInGroup(g, _picked.Values.ToList(), clearPicks: true);
            menu.Items.Add(item);
        }
        if (_custom.Count > 0) menu.Items.Add(new Separator());
        var fresh = new MenuItem { Header = "New group…" };
        fresh.Click += (_, _) => StartNaming(Naming.New, _picked.Values.ToList());
        menu.Items.Add(fresh);
        menu.IsOpen = true;
    }

    // ---------------------------------------------------------------- the person's own groups

    private void PutInGroup(CustomWallpaperGroup group, IReadOnlyCollection<WallItem> items, bool clearPicks) => Try(() =>
    {
        var added = 0;
        foreach (var w in items)
        {
            if (w.Own)
            {
                var dir = WallpaperGroups.FolderFor(group.Name);
                if (string.Equals(Path.GetDirectoryName(w.Source), dir, StringComparison.OrdinalIgnoreCase)) continue;
                if (CopyInto(dir, w.Source)) added++;
            }
            else if (!group.Wallpapers.Contains(w.Id)) { group.Wallpapers.Add(w.Id); added++; }
        }
        WallpaperGroups.SaveCustom(_store, _custom);
        if (clearPicks) _picked.Clear();
        BuildGallery(SafeCurrentPicture());
        Say(added switch
        {
            0 => $"Those are already in {group.Name}.",
            1 => $"Added 1 picture to {group.Name}.",
            _ => $"Added {added} pictures to {group.Name}.",
        }, nearGallery: true);
    }, "Couldn't add to that group", nearGallery: true);

    /// <summary>Copy a picture into a folder under a name that's free. False when the same picture is already there.</summary>
    private static bool CopyInto(string dir, string source)
    {
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, Path.GetFileName(source));
        if (File.Exists(dest))
        {
            if (new FileInfo(dest).Length == new FileInfo(source).Length) return false;
            var stem = Path.GetFileNameWithoutExtension(source);
            var n = 2;
            do dest = Path.Combine(dir, $"{stem} ({n++}){Path.GetExtension(source)}"); while (File.Exists(dest));
        }
        File.Copy(source, dest);
        return true;
    }

    private void TakeOutOfGroup(CustomWallpaperGroup group, WallItem w) => Try(() =>
    {
        if (w.Own)
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(w.Source,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        else group.Wallpapers.Remove(w.Id);
        WallpaperGroups.SaveCustom(_store, _custom);
        _picked.Remove(w.Key);
        BuildGallery(SafeCurrentPicture());
        Say(w.Own ? $"Took {w.Name} out of {group.Name}. It's in the Recycle Bin if you want it back." : $"Took {w.Name} out of {group.Name}.", nearGallery: true);
    }, "Couldn't take that out of the group", nearGallery: true);

    private void OnAddOwnToGroup(object sender, RoutedEventArgs e)
    {
        if (CustomGroup(_tab) is not { } group) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Add your pictures to {group.Name}",
            Multiselect = true,
            Filter = "Pictures|" + string.Join(";", PictureTypes.Select(t => "*" + t)),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dialog.ShowDialog(Owner) != true) return;
        Try(() =>
        {
            var dir = WallpaperGroups.FolderFor(group.Name);
            var added = dialog.FileNames.Count(f => CopyInto(dir, f));
            BuildGallery(SafeCurrentPicture());
            Say(added switch
            {
                0 => $"Those pictures are already in {group.Name}.",
                1 => $"Added 1 picture to {group.Name}.",
                _ => $"Added {added} pictures to {group.Name}.",
            }, nearGallery: true);
        }, "Couldn't add those pictures", nearGallery: true);
    }

    private void OnRenameGroup(object sender, RoutedEventArgs e)
    {
        if (CustomGroup(_tab) is { } group) StartNaming(Naming.Rename, [], group.Name);
    }

    private void OnDeleteGroup(object sender, RoutedEventArgs e)
    {
        if (CustomGroup(_tab) is not { } group) return;
        var own = OwnPictures(group.Name).Count;
        var text = $"Delete the group \"{group.Name}\"?\n\nPictures already in your slideshow stay there."
                   + (own > 0 ? $" Your {own} own {(own == 1 ? "picture" : "pictures")} in this group go to the Recycle Bin." : "");
        var answer = Owner is { } owner
            ? MessageBox.Show(owner, text, "Delete group", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
            : MessageBox.Show(text, "Delete group", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        Try(() =>
        {
            var dir = WallpaperGroups.FolderFor(group.Name);
            if (Directory.Exists(dir))
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(dir,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            _custom.Remove(group);
            WallpaperGroups.SaveCustom(_store, _custom);
            foreach (var key in _picked.Where(p => p.Value.Own && p.Value.Source.StartsWith(dir, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList())
                _picked.Remove(key);
            _tab = WallpaperGroups.All;
            BuildGallery(SafeCurrentPicture());
            Say($"Deleted the group {group.Name}.", nearGallery: true);
        }, "Couldn't delete that group", nearGallery: true);
    }

    // ---------------------------------------------------------------- naming a group

    private void StartNaming(Naming mode, List<WallItem> pending, string current = "")
    {
        _naming = mode;
        _pendingForNewGroup = pending;
        NamePrompt.Text = mode == Naming.New
            ? pending.Count > 0 ? $"Name the new group for your {pending.Count} {(pending.Count == 1 ? "picture" : "pictures")}" : "Name your new group"
            : "New name for this group";
        NameBox.Text = current;
        NamePanel.Visibility = Visibility.Visible;
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void OnNameKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { OnNameSave(sender, e); e.Handled = true; }
        else if (e.Key == Key.Escape) { OnNameCancel(sender, e); e.Handled = true; }
    }

    private void OnNameCancel(object sender, RoutedEventArgs e)
    {
        NamePanel.Visibility = Visibility.Collapsed;
        _pendingForNewGroup = [];
    }

    private void OnNameSave(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var renaming = _naming == Naming.Rename ? CustomGroup(_tab) : null;
        string? problem = name.Length == 0 ? "Type a name for the group."
            : name.Length > 40 ? "That name is a bit long. Try 40 letters or fewer."
            : WallpaperGroups.Safe(name).Trim('.', ' ').Length == 0 ? "Try a name with some letters in it."
            : name.Equals(WallpaperGroups.All, StringComparison.CurrentCultureIgnoreCase)
              || WallpaperGroups.BuiltIn.Any(b => b.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)) ? "AmperDock already has a group with that name. Try another."
            : CustomGroup(name) is { } same && same != renaming ? "You already have a group with that name. Try another."
            : null;
        if (problem is not null) { Say(problem, error: true, nearGallery: true); NameBox.Focus(); return; }

        Try(() =>
        {
            if (renaming is not null)
            {
                var from = WallpaperGroups.FolderFor(renaming.Name);
                var to = WallpaperGroups.FolderFor(name);
                if (Directory.Exists(from) && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                {
                    if (Directory.Exists(to)) throw new IOException($"There's already a folder called {Path.GetFileName(to)} in Pictures\\AmperDock Groups.");
                    Directory.Move(from, to);
                }
                renaming.Name = name;
                WallpaperGroups.SaveCustom(_store, _custom);
                _picked.Clear();   // picked own pictures pointed at the old folder
                _tab = name;
                NamePanel.Visibility = Visibility.Collapsed;
                BuildGallery(SafeCurrentPicture());
                Say($"Renamed the group to {name}.", nearGallery: true);
                return;
            }
            var group = new CustomWallpaperGroup { Name = name };
            _custom.Add(group);
            WallpaperGroups.SaveCustom(_store, _custom);
            _tab = name;
            NamePanel.Visibility = Visibility.Collapsed;
            var pending = _pendingForNewGroup;
            _pendingForNewGroup = [];
            if (pending.Count > 0) PutInGroup(group, pending, clearPicks: true);
            else
            {
                BuildGallery(SafeCurrentPicture());
                Say($"Made the group {name}. Tick wallpapers in any tab and choose \"Add to a group\", or add your own pictures.", nearGallery: true);
            }
        }, "Couldn't save that group", nearGallery: true);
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

    /// <summary>Show a message next to where the person clicked: under the slideshow, or above the wallpapers.</summary>
    private void Say(string text, bool error = false, bool nearGallery = false)
    {
        var shown = nearGallery ? GalleryStatus : Status;
        var other = nearGallery ? Status : GalleryStatus;
        shown.Text = text;
        shown.Visibility = Visibility.Visible;
        shown.SetResourceReference(TextBlock.ForegroundProperty, error ? "Brush.Danger" : "Brush.TextMuted");
        other.Text = "";
        if (other == GalleryStatus) other.Visibility = Visibility.Collapsed;
    }

    private void Try(Action action, string what, string? done = null, bool nearGallery = false)
    {
        try
        {
            action();
            if (done is not null) { Refresh(); Say(done, nearGallery: nearGallery); }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Refresh();
            Say($"{what}: {ex.Message}", error: true, nearGallery: nearGallery);
        }
    }
}
