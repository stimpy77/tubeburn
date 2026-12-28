using System.Globalization;
using System.Text.RegularExpressions;

namespace TubeBurn.Infrastructure;

/// <summary>Length and displayed shape (width divided by height) of a video file.</summary>
public sealed record LocalVideoInfo(TimeSpan Duration, double AspectRatio);

/// <summary>Reads what the queue needs to know about a video on this computer, using ffmpeg.</summary>
public static partial class LocalVideoProbe
{
    /// <summary>File types offered when choosing videos. ffmpeg decides what it can actually read.</summary>
    public static readonly IReadOnlyList<string> Extensions =
    [
        ".mp4", ".mov", ".m4v", ".mkv", ".webm", ".avi", ".wmv", ".mpg", ".mpeg", ".vob", ".ts", ".mts", ".m2ts",
        ".flv", ".3gp", ".ogv", ".dv", ".mxf", ".asf", ".divx",
    ];

    public static bool IsVideoFile(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns null when ffmpeg finds no playable video in the file.</summary>
    public static async Task<LocalVideoInfo?> ProbeAsync(
        string ffmpegPath, string path, IExternalToolRunner runner, CancellationToken cancellationToken = default)
    {
        // Without an output, ffmpeg describes the file and exits with an error.
        var result = await runner.RunAsync(ffmpegPath, ["-hide_banner", "-i", path], WorkingDirectoryOf(path), cancellationToken);
        return Parse(result.StandardError);
    }

    /// <summary>Saves a picture from early in the video, past any opening fade. Returns null if that fails.</summary>
    public static async Task<string?> SaveThumbnailAsync(
        string ffmpegPath, string path, TimeSpan duration, string thumbnailPath, IExternalToolRunner runner,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(thumbnailPath)!);
        var position = Math.Min(duration.TotalSeconds * 0.1, 60).ToString("0.###", CultureInfo.InvariantCulture);
        var result = await runner.RunAsync(
            ffmpegPath,
            ["-y", "-v", "error", "-ss", position, "-i", path, "-frames:v", "1", "-update", "1",
             "-vf", "scale=640:360:force_original_aspect_ratio=decrease:force_divisible_by=2,setsar=1", thumbnailPath],
            WorkingDirectoryOf(path), cancellationToken);
        return result.ExitCode == 0 && File.Exists(thumbnailPath) ? thumbnailPath : null;
    }

    internal static LocalVideoInfo? Parse(string ffmpegOutput)
    {
        var lines = ffmpegOutput.Split('\n');
        var videoLine = Array.FindIndex(lines, line => line.Contains(" Video: ") && !line.Contains("(attached pic)"));
        var duration = DurationPattern().Match(ffmpegOutput);
        if (videoLine < 0 || !duration.Success || SizePattern().Match(lines[videoLine]) is not { Success: true } size)
            return null;

        var shape = Ratio(size);
        if (DisplayShapePattern().Match(lines[videoLine]) is { Success: true } declared)
            shape = Ratio(declared);

        // Phones store upright video lying on its side, with a note to turn it.
        var details = lines.Skip(videoLine + 1).TakeWhile(line => !line.Contains("Stream #"));
        var rotation = details.Select(line => RotationPattern().Match(line)).FirstOrDefault(match => match.Success);
        if (rotation is not null && Math.Abs(double.Parse(rotation.Groups[1].Value, CultureInfo.InvariantCulture)) is > 45 and < 135)
            shape = 1 / shape;

        return new LocalVideoInfo(TimeSpan.Parse(duration.Groups[1].Value, CultureInfo.InvariantCulture), shape);

        static double Ratio(Match match) =>
            double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) / double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
    }

    private static string WorkingDirectoryOf(string path) => Path.GetDirectoryName(path) ?? Path.GetTempPath();

    [GeneratedRegex(@"Duration: (\d+:\d+:\d+(?:\.\d+)?)")]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@", ([1-9]\d{1,4})x([1-9]\d{1,4})")]
    private static partial Regex SizePattern();

    [GeneratedRegex(@"DAR ([1-9]\d*):([1-9]\d*)")]
    private static partial Regex DisplayShapePattern();

    [GeneratedRegex(@"rotation of (-?[\d.]+) degrees")]
    private static partial Regex RotationPattern();
}
