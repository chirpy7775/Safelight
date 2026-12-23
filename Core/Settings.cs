using System.Text.Json;
using System.Text.Json.Serialization;

namespace Safelight.Core;

public enum SortBy { Name, Date, Size, Type }

public sealed class Settings
{
    public string Language { get; set; } = "en";
    public string Theme { get; set; } = "System";
    public bool WheelZooms { get; set; } = true;
    public bool ShowFilmstrip { get; set; } = true;
    public bool ShowInfo { get; set; }
    public bool AutoplayVideo { get; set; } = true;
    public bool LoopVideo { get; set; }
    public bool ConfirmDelete { get; set; } = true;
    public bool Mosaic { get; set; }
    public double Volume { get; set; } = 80;
    public bool Muted { get; set; }
    public double GalleryTile { get; set; } = 168;
    public double FolderTile { get; set; } = 168;
    public SortBy FolderSort { get; set; } = SortBy.Name;
    public bool FolderSortDesc { get; set; }
    public bool FolderPreview { get; set; } = true;
    public double TreeWidth { get; set; } = 280;
    public string? LastFolder { get; set; }
    public string StartPage { get; set; } = "Gallery";
    public List<string>? Sources { get; set; }
    public HashSet<string> Favorites { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int[]? Window { get; set; }
    public bool Maximized { get; set; }

    [JsonIgnore] public static Settings Current { get; } = Load();
    [JsonIgnore] public IReadOnlyList<string> EffectiveSources => Sources ?? DefaultSources;

    static readonly List<string> DefaultSources = new[]
        { Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) }
        .Where(p => p.Length > 0).ToList();

    static readonly SettingsJson Writer = new(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    static Settings Load()
    {
        try
        {
            if (File.Exists(Paths.Settings))
            {
                var s = JsonSerializer.Deserialize(File.ReadAllText(Paths.Settings), SettingsJson.Default.Settings);
                if (s != null) { s.Favorites = new(s.Favorites, StringComparer.OrdinalIgnoreCase); return s; }
            }
        }
        catch (Exception e) { Paths.LogError("settings", e); }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Paths.Ensure();
            var tmp = Paths.Settings + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Writer.Settings));
            File.Move(tmp, Paths.Settings, true);
        }
        catch (Exception e) { Paths.LogError("settings", e); }
    }
}

/// <summary>Generated at build time: reading the settings does not slow down the start.</summary>
[JsonSerializable(typeof(Settings))]
sealed partial class SettingsJson : JsonSerializerContext;
