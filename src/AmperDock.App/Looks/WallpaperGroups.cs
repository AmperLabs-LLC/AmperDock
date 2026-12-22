using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmperDock.Core;

namespace AmperDock.App.Looks;

/// <summary>A group someone made themselves: AmperDock wallpapers they picked (by id) plus their own pictures,
/// which are copied into the group's folder so they stay put even if the originals move.</summary>
public sealed class CustomWallpaperGroup
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("wallpapers")] public List<string> Wallpapers { get; set; } = [];
}

/// <summary>One wallpaper: an AmperDock wallpaper, or one of the person's own pictures in a group they made.</summary>
public sealed record WallpaperItem(string Id, string Name, string Source, string SlideshowName, bool Own)
{
    public string Key => Own ? Source : "amperdock:" + Id;
}

/// <summary>
/// The tabs of the Wallpapers page (and the "matching wallpapers" slideshow of a look pack). The built-in groups are kept here (not in lookpacks.json, which the
/// studio build rewrites), and a wallpaper can sit in more than one group. A wallpaper nobody filed yet
/// lands in a group by its name (christmas, neon, leaves...) or, failing that, only in "All".
/// </summary>
public static class WallpaperGroups
{
    public const string All = "All";
    private const string CustomSetting = "wallpaper_groups";
    private const string OpenSetting = "wallpaper_slideshow_open";

    /// <summary>The built-in tabs, in the order they show.</summary>
    public static readonly (string Name, string[] Ids, string[] Words)[] BuiltIn =
    [
        ("Christmas", ["mochis-christmas", "christmas-tree-room", "christmas-sweets", "christmas-fireside", "mochi-snow", "mochi-ski",
                       "tree-bella", "tree-mochi", "cartoon-tree-mochi", "cartoon-tree-bella"],
                      ["christmas", "xmas", "snow", "santa", "holiday", "winter", "ski"]),
        ("Fall", ["cozy-leaves", "leaf-wreath", "bella-in-leaves", "mochi-in-leaves", "frog-leaves"],
                 ["fall", "autumn", "leaf", "leaves"]),
        ("Halloween", ["boo-patch", "pumpkin-lane", "firefly-ghost", "ghosty-mochi", "moon-castle", "moonlit-library"],
                      ["halloween", "pumpkin", "ghost", "boo", "witch", "spooky"]),
        ("Planets & Stars", ["cosmic-pals", "melty-planets", "neon-ring", "cat-constellation", "twilight-cats"],
                            ["planet", "space", "star", "cosmic", "galaxy", "constellation", "moon"]),
        ("Neon", ["neon-drive", "neon-ring", "neon-grid", "neon-skyline", "neon-stripes", "neon-alley", "block-city", "light-ribbons", "rooftop-cafe"],
                 ["neon", "glow", "synth", "city"]),
        ("Sweets", ["sweet-shop", "valentine-sweets", "christmas-sweets"],
                   ["sweet", "candy", "valentine", "cake", "dessert"]),
        ("Cozy", ["cloud-meadow", "hilltop-breeze", "study-desk", "rainy-lane", "lavender-keys", "inventor-sketch", "helix-glow",
                  "christmas-fireside", "moonlit-library", "cozy-leaves", "library-pals", "night-library"],
                 ["cozy", "rain", "tea", "cafe", "meadow", "study", "book"]),
        ("Mochi & Bella", ["mochis-christmas", "christmas-tree-room", "christmas-sweets", "christmas-fireside", "mochi-snow", "mochi-ski",
                           "tree-bella", "tree-mochi", "cartoon-tree-mochi", "cartoon-tree-bella", "bella-in-leaves", "mochi-in-leaves",
                           "ghosty-mochi", "rainy-lane", "sweet-shop", "study-desk", "cozy-leaves", "leaf-wreath", "hilltop-breeze", "pumpkin-lane",
                           "library-pals", "night-library"],
                          ["mochi", "bella"]),
    ];

    /// <summary>Which group a look pack's matching slideshow uses (Mochi's Christmas uses Christmas, and so on).</summary>
    private static readonly Dictionary<string, string> PackGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mochis-christmas"] = "Christmas", ["bellas-christmas"] = "Christmas", ["christmas-red"] = "Christmas",
        ["christmas-green"] = "Christmas", ["christmas-ornaments"] = "Christmas",
        ["cozy-leaves"] = "Fall", ["boo-patch"] = "Halloween", ["neon-drive"] = "Neon", ["moonlit-library"] = "Cozy",
        ["cosmic-pals"] = "Planets & Stars", ["cloud-meadow"] = "Cozy", ["sweet-shop"] = "Sweets",
        ["candy-hearts"] = "Sweets", ["valentine-sweets"] = "Sweets",
    };

    /// <summary>The group whose wallpapers go with a look pack: from the list above, else the first group its
    /// wallpaper is in (not Mochi &amp; Bella, which is about who's in the picture), else null.</summary>
    public static string? GroupForPack(ThemePackInfo pack)
    {
        if (PackGroups.TryGetValue(pack.Id, out var g)) return g;
        var id = Path.GetFileNameWithoutExtension(pack.Wallpaper);
        return BuiltIn.Where(b => b.Name != "Mochi & Bella").Select(b => b.Name).FirstOrDefault(name => InBuiltIn(name, id));
    }

    private static (LookCatalog Catalog, List<WallpaperItem> Items)? _builtInCache;

    /// <summary>Every wallpaper that comes with AmperDock, each picture once, Christmas first then by name.</summary>
    public static List<WallpaperItem> BuiltInWallpapers(LookCatalog catalog)
    {
        if (_builtInCache is { } c && ReferenceEquals(c.Catalog, catalog)) return c.Items;
        var all = catalog.SlideshowWallpapers.Select(w => (w.Name, w.Wallpaper))
            .Concat(catalog.ThemePacks.Select(p => (p.Name, p.Wallpaper)))
            .Where(p => p.Wallpaper.Length > 0 && File.Exists(LookCatalog.FullPath(p.Wallpaper)))
            .DistinctBy(p => p.Wallpaper, StringComparer.OrdinalIgnoreCase);
        // a look pack can borrow another wallpaper's picture (Boo Patch uses Pumpkin Lane): show that picture once,
        // under the wallpaper's own name (the extra wallpapers come first, so theirs wins)
        var kept = new List<WallpaperItem>();
        foreach (var (name, wallpaper) in all)
        {
            var full = LookCatalog.FullPath(wallpaper);
            if (kept.Any(k => SamePicture(k.Source, full))) continue;
            var id = Path.GetFileNameWithoutExtension(wallpaper);
            kept.Add(new WallpaperItem(id, name, full, $"AmperDock - {Safe(name)}{Path.GetExtension(wallpaper)}", Own: false));
        }
        var items = kept
            .OrderBy(w => InBuiltIn("Christmas", w.Id) ? 0 : 1)
            .ThenBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _builtInCache = (catalog, items);
        return items;
    }

    private static bool SamePicture(string a, string b)
    {
        try
        {
            return new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The wallpapers in a tab: a built-in group, "All", or a group the person made.</summary>
    public static List<WallpaperItem> ItemsIn(string tab, LookCatalog catalog, IEnumerable<CustomWallpaperGroup> custom)
    {
        var builtIn = BuiltInWallpapers(catalog);
        var group = custom.FirstOrDefault(g => string.Equals(g.Name, tab, StringComparison.CurrentCultureIgnoreCase));
        if (group is null) return builtIn.Where(w => InBuiltIn(tab, w.Id)).ToList();
        return group.Wallpapers.Select(id => builtIn.FirstOrDefault(w => w.Id == id)).OfType<WallpaperItem>()
            .Concat(OwnPictures(group.Name)).ToList();
    }

    public static readonly string[] PictureTypes = [".jpg", ".jpeg", ".jfif", ".png", ".bmp", ".gif", ".tif", ".tiff"];

    public static bool IsPicture(string path) => PictureTypes.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>The person's own pictures in one of their groups (the files in that group's folder).</summary>
    public static List<WallpaperItem> OwnPictures(string group)
    {
        var dir = FolderFor(group);
        try
        {
            return Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir).Where(IsPicture).OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
                    .Select(f => new WallpaperItem(Path.GetFileNameWithoutExtension(f), Path.GetFileNameWithoutExtension(f), f, Path.GetFileName(f), Own: true))
                    .ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The folder the Wallpapers page uses for the person's own slideshow.</summary>
    public static string MySlideshowFolder(SettingsStore store)
    {
        try
        {
            if (store.GetSetting("slideshow_folder") is { } json && JsonSerializer.Deserialize<string?>(json) is { } saved && Directory.Exists(saved)) return saved;
        }
        catch (JsonException) { }
        return WallpapersPage.DefaultFolder;
    }

    /// <summary>Is the wallpaper with this id (file name without extension) in this built-in group?</summary>
    public static bool InBuiltIn(string group, string id)
    {
        if (group == All) return true;
        var g = BuiltIn.FirstOrDefault(b => b.Name == group);
        if (g.Name is null) return false;
        if (g.Ids.Contains(id, StringComparer.OrdinalIgnoreCase)) return true;
        // only guess from the name for wallpapers that aren't filed anywhere yet
        return !BuiltIn.Any(b => b.Ids.Contains(id, StringComparer.OrdinalIgnoreCase))
               && g.Words.Any(w => id.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The folder that holds a custom group's own pictures.</summary>
    public static string FolderFor(string group) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "AmperDock Groups", Safe(group));

    public static string Safe(string name) => string.Concat(name.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c));

    public static List<CustomWallpaperGroup> LoadCustom(SettingsStore store)
    {
        try
        {
            return store.GetSetting(CustomSetting) is { } json
                ? JsonSerializer.Deserialize<List<CustomWallpaperGroup>>(json)?.Where(g => g.Name.Length > 0).ToList() ?? []
                : [];
        }
        catch (JsonException) { return []; }
    }

    public static void SaveCustom(SettingsStore store, List<CustomWallpaperGroup> groups) =>
        store.SetSetting(CustomSetting, JsonSerializer.Serialize(groups));

    /// <summary>Whether "Your slideshow" is open (it starts open).</summary>
    public static bool SlideshowOpen(SettingsStore store) => store.GetSetting(OpenSetting) != "false";

    public static void SetSlideshowOpen(SettingsStore store, bool open) => store.SetSetting(OpenSetting, open ? "true" : "false");
}
