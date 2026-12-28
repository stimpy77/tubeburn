using System.Text.Json;

namespace TubeBurn.Infrastructure;

/// <summary>
/// Tracks what was transcoded and at what bitrate, so the pipeline can skip
/// re-transcoding when the cached output already matches the current settings.
/// Stored alongside the transcoded files.
/// </summary>
public sealed class TranscodeManifest
{
    public const string FileName = "tubeburn-manifest.json";
    private const string OldFileName = "manifest.json"; // read, but never written: other programs use this name too

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public Dictionary<string, TranscodeManifestEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public sealed class TranscodeManifestEntry
    {
        public string Url { get; set; } = string.Empty;
        public int BitrateKbps { get; set; }
        public string Format { get; set; } = string.Empty;
        public long FileSizeBytes { get; set; }

        /// <summary>Null in entries from older versions, whose files can't be told from ones the user changed.</summary>
        public DateTime? Written { get; set; }
    }

    /// <summary>
    /// Check whether a cached transcode can be reused for the given file, URL, bitrate,
    /// and for Blu-ray also the picture format.
    /// </summary>
    public bool IsCacheValid(string transcodedPath, string url, int bitrateKbps, string format = "")
    {
        if (!File.Exists(transcodedPath))
            return false;

        var key = Path.GetFileName(transcodedPath);
        return Entries.TryGetValue(key, out var entry)
            && string.Equals(entry.Url, url, StringComparison.Ordinal)
            && entry.BitrateKbps == bitrateKbps
            && entry.Format == format
            && IsOwn(transcodedPath);
    }

    /// <summary>Whether TubeBurn made this file, whatever its settings were.</summary>
    public bool IsOwn(string transcodedPath) =>
        Entries.TryGetValue(Path.GetFileName(transcodedPath), out var entry)
        && File.Exists(transcodedPath) && entry.FileSizeBytes == new FileInfo(transcodedPath).Length
        && entry.Written == File.GetLastWriteTimeUtc(transcodedPath);

    /// <summary>Has everything made again, while still knowing which files are TubeBurn's.</summary>
    public void Invalidate()
    {
        foreach (var entry in Entries.Values)
            entry.Url = string.Empty;
    }

    public void RecordEntry(string transcodedPath, string url, int bitrateKbps, string format = "")
    {
        var key = Path.GetFileName(transcodedPath);
        Entries[key] = new TranscodeManifestEntry
        {
            Url = url,
            BitrateKbps = bitrateKbps,
            Format = format,
            FileSizeBytes = File.Exists(transcodedPath) ? new FileInfo(transcodedPath).Length : 0,
            Written = File.GetLastWriteTimeUtc(transcodedPath),
        };
    }

    public static TranscodeManifest Load(string transcodeDirectory)
    {
        var path = Path.Combine(transcodeDirectory, FileName);
        if (!File.Exists(path))
            path = Path.Combine(transcodeDirectory, OldFileName);
        if (!File.Exists(path))
            return new TranscodeManifest();

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<TranscodeManifest>(json) ?? new TranscodeManifest();
        }
        catch
        {
            return new TranscodeManifest();
        }
    }

    public void Save(string transcodeDirectory)
    {
        Directory.CreateDirectory(transcodeDirectory);
        var path = Path.Combine(transcodeDirectory, FileName);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
