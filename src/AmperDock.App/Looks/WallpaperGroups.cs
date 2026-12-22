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

/// <summary>
/// The tabs of the Wallpapers page. The built-in groups are kept here (not in lookpacks.json, which the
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
                  "christmas-fireside", "moonlit-library", "cozy-leaves"],
                 ["cozy", "rain", "tea", "cafe", "meadow", "study", "book"]),
        ("Mochi & Bella", ["mochis-christmas", "christmas-tree-room", "christmas-sweets", "christmas-fireside", "mochi-snow", "mochi-ski",
                           "tree-bella", "tree-mochi", "cartoon-tree-mochi", "cartoon-tree-bella", "bella-in-leaves", "mochi-in-leaves",
                           "ghosty-mochi", "rainy-lane", "sweet-shop", "study-desk", "cozy-leaves", "leaf-wreath", "hilltop-breeze", "pumpkin-lane"],
                          ["mochi", "bella"]),
    ];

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
