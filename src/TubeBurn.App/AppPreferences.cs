using System.Text.Json;

namespace TubeBurn.App;

/// <summary>What the app remembers between runs, apart from projects.</summary>
public sealed record AppPreferences(bool IsAdvanced = true)
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TubeBurn", "preferences.json");

    public static AppPreferences Load()
    {
        try
        {
            return JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Preferences could not be saved: {ex.Message}");
        }
    }
}
