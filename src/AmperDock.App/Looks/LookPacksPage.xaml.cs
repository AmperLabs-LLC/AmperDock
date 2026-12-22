using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AmperDock.App.Looks;

/// <summary>
/// Look packs (a tab of the AmperDock window): theme packs, cursors, a cursor trail and folder icons.
/// Every choice applies immediately and can be undone.
/// </summary>
public partial class LookPacksPage : UserControl
{
    private readonly LookService _looks;
    private readonly IDockLooks _docks;
    private readonly AmperDock.Core.SettingsStore _store;
    private bool _wallDefaultSet;
    private FolderIconInfo? _selectedIcon;
    private ThemePackInfo? _selectedPack;

    public LookPacksPage(LookService looks, IDockLooks docks, AmperDock.Core.SettingsStore store)
    {
        _looks = looks;
        _docks = docks;
        _store = store;
        InitializeComponent();
        _selectedIcon = looks.Catalog.FolderChoices.FirstOrDefault();
        _selectedPack = looks.Catalog.ThemePacks.FirstOrDefault(p => p.Id == looks.AppliedPack?.PackId) ?? looks.Catalog.ThemePacks.FirstOrDefault();
        Rebuild();
        // listen only while on screen, so a closed window doesn't keep rebuilding
        Loaded += (_, _) => { looks.Changed -= OnChanged; looks.Changed += OnChanged; Rebuild(); };
        Unloaded += (_, _) => looks.Changed -= OnChanged;
    }

    private Window? Owner => Window.GetWindow(this);

    private void OnChanged() => Dispatcher.BeginInvoke(Rebuild);

    private void Rebuild()
    {
        BuildPacks();
        BuildCursors();
        BuildTrails();
        BuildFolders();
    }

    // ---------------------------------------------------------------- theme packs

    /// <summary>Pick a pack by id (the Holiday page uses this), so its Apply button is ready.</summary>
    public void SelectPack(string id)
    {
        if (_looks.Catalog.ThemePacks.FirstOrDefault(p => p.Id == id) is not { } pack) return;
        _selectedPack = pack;
        _wallDefaultSet = false;
        BuildPacks();
    }

    private void BuildPacks()
    {
        PackCards.Children.Clear();
        var applied = _looks.AppliedPack?.PackId;
        foreach (var pack in _looks.Catalog.ThemePacks)
        {
            var pic = new Image { Source = LookCatalog.Image(pack.Preview), Width = 208, Height = 117, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(pic, BitmapScalingMode.HighQuality);
            var clip = new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = pic };
            clip.Clip = new RectangleGeometry(new Rect(0, 0, 208, 117), 10, 10);
            var title = new TextBlock { Text = pack.Name, Margin = new Thickness(2, 8, 0, 0) };
            title.SetResourceReference(StyleProperty, "Text.BodyStrong");
            var mood = new TextBlock { Text = applied == pack.Id ? $"{pack.Mood} · applied" : pack.Mood, Margin = new Thickness(2, 0, 0, 0) };
            mood.SetResourceReference(StyleProperty, "Text.Caption");
            var selected = _selectedPack?.Id == pack.Id;
            var card = new Border
            {
                Width = 226, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(8), CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(selected ? 2 : 1), Focusable = true, Cursor = Cursors.Hand,
                Child = new StackPanel { Children = { clip, title, mood } },
            };
            card.SetResourceReference(Border.BorderBrushProperty, selected ? "Brush.FocusRing" : "Brush.Border");
            card.SetResourceReference(Border.BackgroundProperty, selected ? "Brush.AccentSoft" : "Brush.SurfaceRaised");
            AutomationProperties.SetName(card, $"{pack.Name} theme pack, {pack.Mood}{(selected ? ", selected" : "")}");
            void Pick() { _selectedPack = pack; _wallDefaultSet = false; BuildPacks(); }
            card.MouseLeftButtonUp += (_, _) => Pick();
            card.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { Pick(); e.Handled = true; } };
            PackCards.Children.Add(card);
        }

        PackPanel.Visibility = _selectedPack is null ? Visibility.Collapsed : Visibility.Visible;
        if (_selectedPack is { } p)
        {
            PackTitle.Text = p.Name;
            PackBlurb.Text = p.Blurb;
            ApplyPackButton.Content = $"Apply {p.Name}";
        }
        string? slideshow = null;
        try { slideshow = AmperDock.Shell.Wallpapers.SlideshowFolder(); } catch (System.Runtime.InteropServices.COMException) { }
        SlideshowNote.Visibility = WallAdd.Visibility = slideshow is null ? Visibility.Collapsed : Visibility.Visible;
        BuildWallpaperChoices();
        if (slideshow is null && WallAdd.IsChecked == true) WallShow.IsChecked = true;
        foreach (var r in new[] { WallGroup, WallSet, WallShow, WallMine, WallAdd })
        {
            r.Checked -= OnWallModeChanged; r.Unchecked -= OnWallModeChanged;
            r.Checked += OnWallModeChanged; r.Unchecked += OnWallModeChanged;
        }
        OnWallModeChanged(this, new RoutedEventArgs());
        UndoPackButton.IsEnabled = _looks.AppliedPack is not null;
    }

    private void OnApplyPack(object sender, RoutedEventArgs e)
    {
        if (_selectedPack is not { } pack) return;
        var parts = PackParts.None;
        if (PartWallpaper.IsChecked == true) parts |= PackParts.Wallpaper;
        if (PartDock.IsChecked == true) parts |= PackParts.Dock;
        if (PartCursors.IsChecked == true) parts |= PackParts.Cursors;
        if (PartTrail.IsChecked == true) parts |= PackParts.Trail;
        if (PartFolders.IsChecked == true) parts |= PackParts.Folders;
        if (parts == PackParts.None) { PackStatus.Text = "Tick at least one thing to change."; return; }
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            IReadOnlyList<string>? pictures = null;
            string? folder = null;
            var mode = WallpaperMode.Set;
            if (WallShow.IsChecked == true) mode = WallpaperMode.AmperDockSlideshow;
            else if (WallAdd.IsChecked == true) mode = WallpaperMode.AddToMySlideshow;
            else if (WallGroup.IsChecked == true && MatchingPictures(pack) is { Count: > 0 } matching) { mode = WallpaperMode.GroupSlideshow; pictures = matching; }
            else if (WallMine.IsChecked == true && MineChoice.SelectedItem is ComboBoxItem { Tag: string mine })
            {
                if (mine.Length == 0) { mode = WallpaperMode.FolderSlideshow; folder = WallpaperGroups.MySlideshowFolder(_store); }
                else
                {
                    mode = WallpaperMode.GroupSlideshow;
                    pictures = WallpaperGroups.ItemsIn(mine, _looks.Catalog, WallpaperGroups.LoadCustom(_store)).Select(w => w.Source).ToList();
                    if (pictures.Count == 0) { PackStatus.Text = $"Your group {mine} is empty. Add pictures to it on the Wallpapers page first."; return; }
                }
            }
            var minutes = (ShowInterval.SelectedItem as ComboBoxItem)?.Tag is string tag && int.TryParse(tag, out var m) ? m : 1;
            var timing = new SlideshowTiming(TimeSpan.FromMinutes(minutes), ShowShuffle.IsChecked == true);
            var problems = _looks.ApplyPack(pack, parts, mode, _docks, timing, pictures, folder);
            PackStatus.Text = problems.Count > 0 ? string.Join(" ", problems)
                : mode is WallpaperMode.AmperDockSlideshow or WallpaperMode.GroupSlideshow or WallpaperMode.FolderSlideshow && parts.HasFlag(PackParts.Wallpaper)
                    ? $"{pack.Name} is on, with the wallpaper slideshow running. Undo puts everything back."
                    : $"{pack.Name} is on. Undo puts everything back.";
        }
        catch (Exception ex) { App.Log(ex); PackStatus.Text = $"That didn't work: {ex.Message}"; }
        finally { Mouse.OverrideCursor = null; }
    }

    private void OnWallModeChanged(object sender, RoutedEventArgs e) =>
        ShowOptions.IsEnabled = WallShow.IsChecked == true || WallGroup.IsChecked == true || WallMine.IsChecked == true;

    private void OnMineChoice(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && MineChoice.IsDropDownOpen) WallMine.IsChecked = true;
    }

    /// <summary>The pictures of the pack's matching group, the pack's own wallpaper first.</summary>
    private List<string> MatchingPictures(ThemePackInfo pack)
    {
        if (WallpaperGroups.GroupForPack(pack) is not { } group) return [];
        var own = LookCatalog.FullPath(pack.Wallpaper);
        var items = WallpaperGroups.ItemsIn(group, _looks.Catalog, []).Select(w => w.Source).ToList();
        if (File.Exists(own)) { items.RemoveAll(p => string.Equals(p, own, StringComparison.OrdinalIgnoreCase)); items.Insert(0, own); }
        return items;
    }

    /// <summary>Fill in the wallpaper choices for the chosen pack: its matching group (picked first), and the person's own slideshows.</summary>
    private void BuildWallpaperChoices()
    {
        if (_selectedPack is not { } pack) return;
        var group = WallpaperGroups.GroupForPack(pack);
        var count = MatchingPictures(pack).Count;
        WallGroup.Visibility = group is not null && count > 1 ? Visibility.Visible : Visibility.Collapsed;
        WallGroup.Content = $"Slideshow of the {group} wallpapers ({count} pictures), starting with this one";
        if (WallGroup.Visibility != Visibility.Visible && WallGroup.IsChecked == true) WallShow.IsChecked = true;
        else if (WallGroup.Visibility == Visibility.Visible && !_wallDefaultSet) WallGroup.IsChecked = true;
        _wallDefaultSet = true;

        var previous = (MineChoice.SelectedItem as ComboBoxItem)?.Tag as string;
        MineChoice.Items.Clear();
        MineChoice.Items.Add(new ComboBoxItem { Content = "My slideshow (Wallpapers page)", Tag = "" });
        foreach (var g in WallpaperGroups.LoadCustom(_store))
            MineChoice.Items.Add(new ComboBoxItem { Content = $"My group: {g.Name}", Tag = g.Name });
        MineChoice.SelectedItem = MineChoice.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == previous) ?? MineChoice.Items[0];
    }

    private void OnUndoPack(object sender, RoutedEventArgs e)
    {
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var problems = _looks.UndoPack(_docks);
            PackStatus.Text = problems.Count == 0 ? "Everything is back the way it was." : string.Join(" ", problems);
        }
        catch (Exception ex) { App.Log(ex); PackStatus.Text = $"That didn't work: {ex.Message}"; }
        finally { Mouse.OverrideCursor = null; }
    }

    // ---------------------------------------------------------------- cursors

    private void BuildCursors()
    {
        CursorCards.Children.Clear();
        var current = _looks.CursorSetId;
        CursorCards.Children.Add(Card("Your original cursors", "Windows", null, null, current is null, () => _looks.RestoreCursors()));
        foreach (var set in _looks.Catalog.CursorSets)
            CursorCards.Children.Add(Card(set.Name, null, LookCatalog.Image(set.PreviewArrow), LookCatalog.Image(set.PreviewHand),
                current == set.Id, () => Try(() => _looks.ApplyCursors(set))));
    }

    // ---------------------------------------------------------------- trails

    private void BuildTrails()
    {
        TrailCards.Children.Clear();
        if (!LookService.AnimationsAllowed)
            TrailNote.Text = "Windows animation effects are turned off (Settings → Accessibility → Visual effects), so trails stay paused.";
        var current = _looks.TrailId;
        TrailCards.Children.Add(Card("Off", "No trail", null, null, current is null, () => _looks.SetTrail(null)));
        foreach (var t in _looks.Catalog.Trails)
            TrailCards.Children.Add(Card(t.Name, t.Tag, LookCatalog.Image(t.Preview), null, current == t.Id, () => _looks.SetTrail(t.Id)));
    }

    // ---------------------------------------------------------------- folders

    private void BuildFolders()
    {
        FolderCards.Children.Clear();
        foreach (var icon in _looks.Catalog.FolderChoices)
            FolderCards.Children.Add(Card(icon.Name, null, LookCatalog.Image(icon.Preview), null, _selectedIcon?.Id == icon.Id,
                () => { _selectedIcon = icon; BuildFolders(); }, compact: true));
        ApplyFolderButton.Content = _selectedIcon is null ? "Choose folders…" : $"Give folders the {_selectedIcon.Name} icon…";
        EverywhereButton.Content = _selectedIcon is null ? "Use for every folder…" : $"Use {_selectedIcon.Name} for every folder…";
        EverywhereButton.IsEnabled = _selectedIcon is not null;
        var everywhere = _looks.FolderIconEverywhere;
        EverywhereUndo.Visibility = everywhere is null ? Visibility.Collapsed : Visibility.Visible;
        if (everywhere is not null && string.IsNullOrEmpty(EverywhereStatus.Text))
            EverywhereStatus.Text = $"Every folder uses {_looks.Catalog.FolderChoices.FirstOrDefault(i => i.Id == everywhere.IconId)?.Name ?? "an AmperDock"} icon.";

        FolderList.Children.Clear();
        var done = _looks.Folders;
        if (done.Count == 0)
        {
            var none = new TextBlock { Text = "None yet." };
            none.SetResourceReference(StyleProperty, "Text.Muted");
            FolderList.Children.Add(none);
        }
        foreach (var f in done)
        {
            var icon = _looks.Catalog.FolderChoices.FirstOrDefault(i => i.Id == f.IconId);
            var img = new Image { Width = 28, Height = 28, Margin = new Thickness(0, 0, 10, 0), Source = icon is null ? null : LookCatalog.Image(icon.Preview) };
            var path = new TextBlock { Text = f.Path, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            path.SetResourceReference(StyleProperty, "Text.Body");
            var restore = new Button { Content = "Restore", Margin = new Thickness(12, 0, 0, 0) };
            restore.SetResourceReference(StyleProperty, "Btn.Secondary");
            AutomationProperties.SetName(restore, $"Restore the original icon for {f.Path}");
            restore.Click += (_, _) => Report(_looks.RestoreFolder(f));
            DockPanel.SetDock(img, System.Windows.Controls.Dock.Left);
            DockPanel.SetDock(restore, System.Windows.Controls.Dock.Right);
            var row = new Border
            {
                Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 0, 6), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                Child = new DockPanel { Children = { img, restore, path } },
            };
            row.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
            row.SetResourceReference(Border.BackgroundProperty, "Brush.SurfaceRaised");
            FolderList.Children.Add(row);
        }
    }

    private void OnApplyFolder(object sender, RoutedEventArgs e)
    {
        if (_selectedIcon is null) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = $"Give folders the {_selectedIcon.Name} icon", Multiselect = true };
        if ((Owner is { } owner ? dlg.ShowDialog(owner) : dlg.ShowDialog()) != true) return;
        var errors = dlg.FolderNames.Select(f => _looks.ApplyFolderIcon(_selectedIcon, f)).Where(err => err is not null).ToList();
        Report(errors.Count == 0
            ? null
            : errors.Count == 1 ? errors[0] : $"{errors.Count} folders couldn't be changed. {errors[0]}",
            okText: dlg.FolderNames.Length == 1 ? "Done. Explorer may take a moment to show it." : $"Done: {dlg.FolderNames.Length - errors.Count} folders.");
    }

    private async void OnEverywhere(object sender, RoutedEventArgs e)
    {
        if (_selectedIcon is not { } icon) return;
        EverywhereStatus.Text = "Waiting for Windows to ask for permission…";
        var error = await System.Threading.Tasks.Task.Run(() => _looks.SetFolderIconEverywhere(icon));
        EverywhereStatus.Text = error ?? $"Done: every folder now uses the {icon.Name} icon. Explorer may take a moment.";
    }

    private async void OnEverywhereUndo(object sender, RoutedEventArgs e)
    {
        EverywhereStatus.Text = "Waiting for Windows to ask for permission…";
        var error = await System.Threading.Tasks.Task.Run(() => _looks.UndoFolderIconEverywhere());
        EverywhereStatus.Text = error ?? "The usual folder icon is back.";
    }

    private void Report(string? error, string? okText = null)
    {
        FolderStatus.Text = error ?? okText ?? "";
        FolderStatus.SetResourceReference(TextBlock.ForegroundProperty, error is null ? "Brush.TextMuted" : "Brush.Danger");
    }

    private void Try(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            App.Log(ex);
            var text = $"That didn't work: {ex.Message}";
            if (Owner is { } owner) MessageBox.Show(owner, text, "Look packs", MessageBoxButton.OK, MessageBoxImage.Warning);
            else MessageBox.Show(text, "Look packs", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------------------------------------------------------------- cards

    /// <summary>A selectable card: one or two preview images (or a caption), a name, and a selected state.</summary>
    private static Border Card(string name, string? sub, ImageSource? img1, ImageSource? img2, bool selected, Action onPick, bool compact = false)
    {
        var size = compact ? 48 : 40;
        var pics = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Height = 52 };
        if (img1 is not null) pics.Children.Add(new Image { Source = img1, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center });
        if (img2 is not null) pics.Children.Add(new Image { Source = img2, Width = size, Height = size, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        if (img1 is null)
        {
            var glyph = new TextBlock { Text = sub == "No trail" ? "○" : "↖", FontSize = 26, VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
            pics.Children.Add(glyph);
        }
        var title = new TextBlock { Text = name, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        title.SetResourceReference(StyleProperty, "Text.BodyStrong");
        var panel = new StackPanel { Children = { pics, title } };
        if (sub is not null)
        {
            var s = new TextBlock { Text = sub, TextAlignment = TextAlignment.Center };
            s.SetResourceReference(StyleProperty, "Text.Caption");
            panel.Children.Add(s);
        }
        var card = new Border
        {
            Width = compact ? 104 : 128, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(8, 10, 8, 10),
            CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(selected ? 2 : 1), Focusable = true, Cursor = Cursors.Hand, Child = panel,
        };
        card.SetResourceReference(Border.BorderBrushProperty, selected ? "Brush.FocusRing" : "Brush.Border");
        card.SetResourceReference(Border.BackgroundProperty, selected ? "Brush.AccentSoft" : "Brush.SurfaceRaised");
        AutomationProperties.SetName(card, $"{name}{(sub is null ? "" : $", {sub}")}{(selected ? ", selected" : "")}");
        card.MouseLeftButtonUp += (_, _) => onPick();
        card.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { onPick(); e.Handled = true; } };
        card.GotKeyboardFocus += (_, _) => card.SetResourceReference(Border.BorderBrushProperty, "Brush.FocusRing");
        card.LostKeyboardFocus += (_, _) => card.SetResourceReference(Border.BorderBrushProperty, selected ? "Brush.FocusRing" : "Brush.Border");
        return card;
    }
}
