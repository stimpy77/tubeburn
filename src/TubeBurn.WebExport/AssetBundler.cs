using System.Security.Cryptography;

namespace TubeBurn.WebExport;

/// <summary>
/// Copies source image files into <c>&lt;output&gt;/assets/</c> with a stable
/// SHA1-derived filename. Dedups (same bytes → single destination file) and
/// sniffs magic bytes to determine the real extension (yt-dlp thumbnails
/// sometimes ship as <c>.jpg</c> but are actually WebP).
/// </summary>
internal sealed class AssetBundler
{
    private const int SlugHexChars = 16; // 8 bytes of SHA1, ~no collision risk at this scale
    private readonly string _assetsDir;
    private readonly Dictionary<string, string> _sourceToRelative = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _writtenRelatives = new(StringComparer.Ordinal);

    public AssetBundler(string outputDirectory)
    {
        _assetsDir = Path.Combine(outputDirectory, "assets");
        Directory.CreateDirectory(_assetsDir);
    }

    public int AssetCount => _writtenRelatives.Count;

    /// <summary>
    /// Returns a relative path (e.g. "assets/ab12cd34ef567890.jpg") for the given
    /// source file. Returns empty string if the source is missing or unreadable;
    /// callers should treat that as "use fallback styling".
    /// </summary>
    public string Bundle(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return string.Empty;

        if (_sourceToRelative.TryGetValue(sourcePath, out var cached))
            return cached;

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(sourcePath);
        }
        catch
        {
            return string.Empty;
        }

        if (bytes.Length == 0)
            return string.Empty;

        var hashHex = Sha1Hex(bytes, SlugHexChars);
        var ext = SniffExtension(bytes) ?? SafeExtension(sourcePath);
        var relative = $"assets/{hashHex}{ext}";

        if (!_writtenRelatives.Contains(relative))
        {
            // Always rewrite: a file of the same name may be left over from a
            // previous aborted export and could be corrupt / partially written.
            var destPath = Path.Combine(_assetsDir, $"{hashHex}{ext}");
            File.WriteAllBytes(destPath, bytes);
            _writtenRelatives.Add(relative);
        }

        _sourceToRelative[sourcePath] = relative;
        return relative;
    }

    private static string Sha1Hex(byte[] bytes, int hexChars)
    {
        var hash = SHA1.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant()[..hexChars];
    }

    /// <summary>Magic-byte detection — returns extension incl. dot, or null.</summary>
    internal static string? SniffExtension(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg";
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return ".png";
        if (bytes.Length >= 12 &&
            bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return ".webp";
        if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
            return ".gif";
        return null;
    }

    private static string SafeExtension(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" ? ext : ".bin";
    }
}
