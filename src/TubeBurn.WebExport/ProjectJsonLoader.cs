using System.Text.Json;
using TubeBurn.Domain;

namespace TubeBurn.WebExport;

/// <summary>
/// Loads a <see cref="TubeBurnProject"/> from JSON using the same options as
/// ProjectFileService in Infrastructure (PropertyNameCaseInsensitive=true).
/// Kept inline here so WebExport doesn't need an Infrastructure (SkiaSharp) dep.
/// </summary>
internal static class ProjectJsonLoader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static async Task<TubeBurnProject> LoadAsync(string path, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(path);
        var project = await JsonSerializer.DeserializeAsync<TubeBurnProject>(stream, Options, ct)
            .ConfigureAwait(false);
        return project ?? throw new InvalidDataException($"Project JSON deserialized to null: {path}");
    }
}
