using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using TubeBurn.BlurayAuthoring;
using TubeBurn.Domain;

namespace TubeBurn.Infrastructure;

public sealed record YtDlpMetadata(
    string? Title,
    string? Channel,
    int? DurationSeconds,
    string? ThumbnailUrl,
    string? ChannelUrl,
    double? AspectRatio = null);

public sealed record MediaPipelineProgress(
    string Url,
    string Stage,
    string Status,
    string Detail,
    double ItemProgress,
    double OverallProgress,
    string? ResolvedTitle = null,
    string? ResolvedChannel = null,
    int? DurationSeconds = null,
    double? AspectRatio = null);

public sealed record MediaPipelineResult(
    bool Succeeded,
    string Summary,
    string? FailedStage = null,
    string? FailedUrl = null);

/// <summary>
/// Downloads thumbnail images from URLs to local files.
/// </summary>
public static class ThumbnailDownloader
{
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// Downloads an image from <paramref name="url"/> to <paramref name="outputPath"/>.
    /// Returns the output path on success, null on failure.
    /// </summary>
    public static async Task<string?> DownloadAsync(string url, string outputPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        // Skip if already downloaded
        if (File.Exists(outputPath))
            return outputPath;

        try
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            using var response = await HttpClient.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var fileStream = File.Create(outputPath);
            await response.Content.CopyToAsync(fileStream, ct);
            return outputPath;
        }
        catch
        {
            return null;
        }
    }
}

public sealed class MediaPipelineService
{
    private readonly IExternalToolRunner _toolRunner;

    public MediaPipelineService(IExternalToolRunner? toolRunner = null)
    {
        _toolRunner = toolRunner ?? new ProcessExternalToolRunner();
    }

    public async Task<MediaPipelineResult> ExecuteAsync(
        TubeBurnProject project,
        string workingDirectory,
        Action<MediaPipelineProgress>? onProgress,
        CancellationToken cancellationToken,
        bool skipDownload = false)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var ytDlpResolution = ExternalToolPathResolver.Resolve("yt-dlp", project.Settings.YtDlpToolPath);
        var ffmpegResolution = ExternalToolPathResolver.Resolve("ffmpeg", project.Settings.FfmpegToolPath);
        var ytDlp = ytDlpResolution.ResolvedPath;
        var ffmpeg = ffmpegResolution.ResolvedPath;

        if (ytDlp is null || ffmpeg is null)
        {
            var missing = string.Join(", ", new[] { ytDlp is null ? "yt-dlp" : null, ffmpeg is null ? "ffmpeg" : null }.Where(static item => item is not null));
            return new MediaPipelineResult(false, $"Media preparation requires missing tool(s): {missing}.", "Download");
        }

        var isBluray = project.Settings.MediaKind.IsBluray;
        var tsMuxer = isBluray ? ExternalToolPathResolver.Resolve("tsMuxeR", project.Settings.TsMuxerToolPath).ResolvedPath : null;
        if (isBluray && tsMuxer is null)
        {
            return new MediaPipelineResult(false, BlurayAuthoringBackend.MissingTsMuxerMessage, "Download");
        }

        Directory.CreateDirectory(workingDirectory);

        var allVideos = project.Videos;
        var duplicatePathFailure = ValidateUniqueArtifactPaths(allVideos);
        if (duplicatePathFailure is not null)
        {
            return duplicatePathFailure;
        }

        var totalCount = Math.Max(1, allVideos.Count);
        var downloadedCount = 0;
        var transcodedCount = 0;
        var resolvedSourcePaths = new Dictionary<VideoSource, string>();
        var detectedAspectRatios = new Dictionary<string, DvdAspectRatio>(StringComparer.OrdinalIgnoreCase);

        foreach (var video in allVideos)
        {
            var sourcePath = video.SourcePath;
            var downloadDirectory = Path.GetDirectoryName(sourcePath);
            var videoTranscodeDir = Path.GetDirectoryName(video.TranscodedPath);

            if (!string.IsNullOrWhiteSpace(downloadDirectory))
            {
                Directory.CreateDirectory(downloadDirectory);
            }

            if (!string.IsNullOrWhiteSpace(videoTranscodeDir))
            {
                Directory.CreateDirectory(videoTranscodeDir);
            }

            if (!skipDownload)
            {
                // Fetch metadata (title, channel, duration) via yt-dlp --dump-json.
                onProgress?.Invoke(
                    new MediaPipelineProgress(
                        video.Url,
                        "Download",
                        "Active",
                        "Fetching video metadata.",
                        5,
                        PhasePercentage(downloadedCount, totalCount, 0.05, phaseStart: 0, phaseSpan: 35)));

                var metadataArgs = new List<string> { "--no-playlist", "--dump-json", "--no-download", video.Url };
                var metadataResult = await _toolRunner.RunAsync(ytDlp, metadataArgs, workingDirectory, cancellationToken);
                if (metadataResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(metadataResult.StandardOutput))
                {
                    var meta = ParseYtDlpMetadata(metadataResult.StandardOutput);

                    // Track detected aspect ratio for use at transcode time
                    if (meta.AspectRatio is not null)
                        detectedAspectRatios[video.Url] = meta.AspectRatio.Value < 1.5 ? DvdAspectRatio.Standard4x3 : DvdAspectRatio.Wide16x9;

                    if (meta.Title is not null || meta.Channel is not null || meta.DurationSeconds is not null)
                    {
                        onProgress?.Invoke(
                            new MediaPipelineProgress(
                                video.Url,
                                "Download",
                                "Active",
                                $"Metadata resolved: {meta.Title ?? video.Title}",
                                8,
                                PhasePercentage(downloadedCount, totalCount, 0.08, phaseStart: 0, phaseSpan: 35),
                                ResolvedTitle: meta.Title,
                                ResolvedChannel: meta.Channel,
                                DurationSeconds: meta.DurationSeconds,
                                AspectRatio: meta.AspectRatio));
                    }

                    // Download thumbnail if URL available
                    if (!string.IsNullOrWhiteSpace(meta.ThumbnailUrl) && string.IsNullOrWhiteSpace(video.ThumbnailPath))
                    {
                        var thumbDir = Path.Combine(workingDirectory, "thumbnails");
                        var thumbSlug = Path.GetFileNameWithoutExtension(video.SourcePath);
                        var thumbPath = Path.Combine(thumbDir, $"{thumbSlug}.jpg");
                        await ThumbnailDownloader.DownloadAsync(meta.ThumbnailUrl, thumbPath, cancellationToken);
                    }
                }

                if (!File.Exists(sourcePath))
                {
                    onProgress?.Invoke(
                        new MediaPipelineProgress(
                            video.Url,
                            "Download",
                            "Active",
                            "Downloading source via yt-dlp.",
                            10,
                            PhasePercentage(downloadedCount, totalCount, 0.1, phaseStart: 0, phaseSpan: 35)));

                    var sourceDirectory = Path.GetDirectoryName(sourcePath) ?? workingDirectory;
                    var sourceStem = Path.GetFileNameWithoutExtension(sourcePath);
                    if (string.IsNullOrWhiteSpace(sourceStem))
                    {
                        sourceStem = "video";
                    }

                    var ytdlpOutputTemplate = Path.Combine(sourceDirectory, $"{sourceStem}.%(ext)s");
                    var downloadArgs = new List<string>
                    {
                        "--no-playlist",
                        "--no-part",
                        "--output",
                        ytdlpOutputTemplate,
                        video.Url,
                    };
                    if (isBluray)
                    {
                        // Nothing larger than the disc's picture, and no HDR, which Blu-ray cannot show.
                        downloadArgs.InsertRange(0, ["-S", "res:1080,hdr:sdr"]);
                    }

                    var downloadResult = await _toolRunner.RunAsync(ytDlp, downloadArgs, workingDirectory, cancellationToken);
                    if (downloadResult.ExitCode != 0)
                    {
                        return new MediaPipelineResult(
                            false,
                            $"yt-dlp failed for '{video.Title}' (exit {downloadResult.ExitCode}). {ExtractFailureReason(downloadResult)}",
                            "Download",
                            video.Url);
                    }
                }

                downloadedCount++;
                onProgress?.Invoke(
                    new MediaPipelineProgress(
                        video.Url,
                        "Download",
                        "Done",
                        "Source media available.",
                        35,
                        PhasePercentage(downloadedCount, totalCount, 0, phaseStart: 0, phaseSpan: 35)));
            }

            sourcePath = ResolveSourcePath(sourcePath);
            if (sourcePath is null)
            {
                return new MediaPipelineResult(
                    false,
                    skipDownload
                        ? $"Source file not found for '{video.Title}' at or near '{video.SourcePath}'. Download may be needed."
                        : $"yt-dlp reported success for '{video.Title}', but no source file was found at or near '{video.SourcePath}'.",
                    "Download",
                    video.Url);
            }

            resolvedSourcePaths[video] = sourcePath;
        }

        onProgress?.Invoke(
            new MediaPipelineProgress(
                string.Empty,
                "Download",
                "Done",
                "All queued videos downloaded. Starting transcode stage.",
                0,
                35));

        var transcodeDirectory = Path.GetDirectoryName(allVideos[0].TranscodedPath) ?? workingDirectory;
        var manifest = TranscodeManifest.Load(transcodeDirectory);
        var bitrateKbps = project.Settings.VideoBitrateKbps;

        // Pre-compute which videos need blur-fill normalization.
        // Must happen before the transcode loop because blur-fill must use the
        // original source file — the transcoded DVD file is always 720×480 regardless
        // of aspect ratio, so post-transcode blur-fill has no visible effect.
        var videosNeedingBlurFill = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        DvdAspectRatio EffectiveAspect(VideoSource v) =>
            detectedAspectRatios.GetValueOrDefault(v.Url, v.AspectRatio);

        if (project.Settings.ForceWidescreen)
        {
            // Force all 4:3 videos to 16:9 via blur-fill, regardless of mix.
            foreach (var v in allVideos.Where(v => EffectiveAspect(v) != DvdAspectRatio.Wide16x9))
                videosNeedingBlurFill.Add(v.Url);
        }
        else if (project.Settings.NormalizeResolution)
        {
            foreach (var channel in project.Channels)
            {
                var has16x9 = channel.Videos.Any(v => EffectiveAspect(v) == DvdAspectRatio.Wide16x9);
                var hasNon16x9 = channel.Videos.Any(v => EffectiveAspect(v) != DvdAspectRatio.Wide16x9);

                if (!has16x9 || !hasNon16x9)
                    continue; // All same ratio in this channel — nothing to normalize

                foreach (var v in channel.Videos.Where(v => EffectiveAspect(v) != DvdAspectRatio.Wide16x9))
                    videosNeedingBlurFill.Add(v.Url);
            }
        }

        if (isBluray)
        {
            return await PrepareBlurayClipsAsync(
                project, new BlurayClipEncoder(ffmpeg, tsMuxer!), ffmpeg, resolvedSourcePaths, videosNeedingBlurFill,
                manifest, transcodeDirectory, onProgress, cancellationToken);
        }

        foreach (var video in allVideos)
        {
            var sourcePath = resolvedSourcePaths[video];
            var needsBlurFill = videosNeedingBlurFill.Contains(video.Url);

            // Cache doesn't track normalize state, so always re-transcode blur-fill videos.
            if (manifest.IsCacheValid(video.TranscodedPath, video.Url, bitrateKbps) && !needsBlurFill)
            {
                // Cached transcode matches current settings — skip.
            }
            else
            {
                // Delete stale cached file.
                if (File.Exists(video.TranscodedPath))
                    File.Delete(video.TranscodedPath);

                var targetPreset = project.Settings.Standard == VideoStandard.Ntsc ? "ntsc-dvd" : "pal-dvd";

                if (needsBlurFill)
                {
                    onProgress?.Invoke(
                        new MediaPipelineProgress(
                            video.Url,
                            "Transcode",
                            "Active",
                            $"Blur-fill normalizing '{video.Title}' to 16:9.",
                            55,
                            PhasePercentage(transcodedCount, totalCount, 0.1, phaseStart: 35, phaseSpan: 65)));

                    var blurFillArgs = BuildBlurFillArguments(
                        sourcePath, video.TranscodedPath, targetPreset, bitrateKbps,
                        project.Settings.NormalizeVignette, project.Settings.Standard);

                    var blurResult = await _toolRunner.RunAsync(ffmpeg, blurFillArgs, workingDirectory, cancellationToken);
                    if (blurResult.ExitCode != 0)
                    {
                        return new MediaPipelineResult(
                            false,
                            $"Blur-fill normalization failed for '{video.Title}' (exit {blurResult.ExitCode}). {ExtractFailureReason(blurResult)}",
                            "Transcode",
                            video.Url);
                    }
                }
                else
                {
                    onProgress?.Invoke(
                        new MediaPipelineProgress(
                            video.Url,
                            "Transcode",
                            "Active",
                            "Transcoding to DVD-compliant MPEG-2.",
                            55,
                            PhasePercentage(transcodedCount, totalCount, 0.1, phaseStart: 35, phaseSpan: 65)));

                    var effectiveAspect = detectedAspectRatios.GetValueOrDefault(video.Url, video.AspectRatio);
                    var transcodeArgs = BuildTranscodeArguments(sourcePath, targetPreset, video.TranscodedPath, bitrateKbps, useHardwareAcceleration: true, effectiveAspect);

                    var transcodeResult = await RunFfmpegWithProgressAsync(
                        ffmpeg,
                        transcodeArgs,
                        workingDirectory,
                        video,
                        transcodedCount,
                        totalCount,
                        onProgress,
                        cancellationToken);

                    if (transcodeResult.ExitCode != 0)
                    {
                        var softwareArgs = BuildTranscodeArguments(sourcePath, targetPreset, video.TranscodedPath, bitrateKbps, useHardwareAcceleration: false, effectiveAspect);

                        transcodeResult = await RunFfmpegWithProgressAsync(
                            ffmpeg,
                            softwareArgs,
                            workingDirectory,
                            video,
                            transcodedCount,
                            totalCount,
                            onProgress,
                            cancellationToken);
                    }

                    if (transcodeResult.ExitCode != 0)
                    {
                        return new MediaPipelineResult(
                            false,
                            $"ffmpeg failed for '{video.Title}' (exit {transcodeResult.ExitCode}). {ExtractFailureReason(transcodeResult)}",
                            "Transcode",
                            video.Url);
                    }
                }

                manifest.RecordEntry(video.TranscodedPath, video.Url, bitrateKbps);
            }

            transcodedCount++;
            onProgress?.Invoke(
                new MediaPipelineProgress(
                    video.Url,
                    "Transcode",
                    "Done",
                    "Disc-ready media prepared.",
                    100,
                    PhasePercentage(transcodedCount, totalCount, 0, phaseStart: 35, phaseSpan: 65)));
        }

        manifest.Save(transcodeDirectory);

        return new MediaPipelineResult(true, "Download and transcode preparation completed.");
    }

    private static async Task<MediaPipelineResult> PrepareBlurayClipsAsync(
        TubeBurnProject project, BlurayClipEncoder encoder, string ffmpeg, Dictionary<VideoSource, string> sourcePaths,
        HashSet<string> videosNeedingBlurFill, TranscodeManifest manifest, string transcodeDirectory,
        Action<MediaPipelineProgress>? onProgress, CancellationToken cancellationToken)
    {
        var videos = project.Videos;
        var settings = project.Settings;
        VideoSource? current = null;
        try
        {
            var sources = new Dictionary<VideoSource, SourceMediaInfo>();
            foreach (var video in videos)
            {
                current = video;
                sources[video] = await encoder.ProbeAsync(sourcePaths[video], transcodeDirectory, cancellationToken);
            }
            var format = BlurayClipEncoder.ChooseFormat(sources.Values, settings.Standard);

            for (var i = 0; i < videos.Count; i++)
            {
                var video = current = videos[i];
                var blurFill = videosNeedingBlurFill.Contains(video.Url);
                var cacheKey = $"{format}{(blurFill ? settings.NormalizeVignette ? "+blur+vignette" : "+blur" : "")}";
                var clip = BlurayClipEncoder.ClipAt(video.TranscodedPath);
                if (!File.Exists(clip.InfoPath) || !manifest.IsCacheValid(clip.StreamPath, video.Url, settings.VideoBitrateKbps, cacheKey))
                {
                    File.Delete(clip.StreamPath);
                    var videoPath = Path.ChangeExtension(clip.StreamPath, ".264");
                    var audioPath = Path.ChangeExtension(clip.StreamPath, ".ac3");
                    try
                    {
                        Report("Active", "Encoding for Blu-ray.", 1, i);
                        var result = await RunFfmpegWithProgressAsync(
                            ffmpeg,
                            BlurayClipEncoder.BuildVideoArguments(
                                sourcePaths[video], sources[video], format, settings.VideoBitrateKbps,
                                blurFill, settings.NormalizeVignette, videoPath, audioPath),
                            transcodeDirectory, video with { Duration = sources[video].Duration }, i, videos.Count, onProgress, cancellationToken);
                        if (result.ExitCode != 0)
                        {
                            return new MediaPipelineResult(
                                false, $"ffmpeg failed for '{video.Title}' (exit {result.ExitCode}). {ExtractFailureReason(result)}", "Transcode", video.Url);
                        }
                        await encoder.MuxAsync(videoPath, audioPath, format, clip.StreamPath, cancellationToken);
                    }
                    finally
                    {
                        File.Delete(videoPath);
                        File.Delete(audioPath);
                    }

                    // Saved after each video, so that stopping a long build keeps the finished ones.
                    manifest.RecordEntry(clip.StreamPath, video.Url, settings.VideoBitrateKbps, cacheKey);
                    manifest.Save(transcodeDirectory);
                }
                Report("Done", "Blu-ray clip prepared.", 100, i + 1);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new MediaPipelineResult(false, $"Preparing '{current?.Title}' for Blu-ray failed: {ex.Message}", "Transcode", current?.Url);
        }

        return new MediaPipelineResult(true, "Download and Blu-ray encoding completed.");

        void Report(string status, string detail, double progress, int completed) => onProgress?.Invoke(new MediaPipelineProgress(
            current!.Url, "Transcode", status, detail, progress,
            PhasePercentage(completed, videos.Count, 0, phaseStart: 35, phaseSpan: 65)));
    }

    /// <summary>
    /// Builds ffmpeg arguments for blur-fill normalization from the original source video.
    /// Works in square-pixel space to correctly preserve the source aspect ratio:
    ///   1. Normalize source to square pixels (handles anamorphic sources)
    ///   2. Scale+crop a blurred copy to fill the 16:9 display area
    ///   3. Scale the foreground to fit within the display area (preserving AR)
    ///   4. Overlay foreground centered on blurred background
    ///   5. Scale to DVD resolution (720×480/576) — the non-square DVD pixels
    ///      combined with the 16:9 aspect flag reconstruct the correct display
    /// </summary>
    internal static List<string> BuildBlurFillArguments(
        string inputPath, string outputPath, string targetPreset,
        int videoBitrateKbps, bool applyVignette, VideoStandard standard)
    {
        // Square-pixel display dimensions for 16:9 DVD frame:
        //   NTSC 720×480 at SAR 32:27 → 854×480 display
        //   PAL  720×576 at SAR 64:45 → 1024×576 display
        var (displayWidth, frameHeight) = standard == VideoStandard.Ntsc ? (854, 480) : (1024, 576);
        var vignetteFilter = applyVignette ? ",vignette=PI/4" : "";

        var filterComplex =
            // Normalize source to square pixels so pixel dimensions = display dimensions
            $"[0:v]setsar=1,scale=trunc(iw*sar/2)*2:ih,split[bg][fg];" +
            // Background: scale to fill, crop, blur
            $"[bg]scale={displayWidth}:{frameHeight}:force_original_aspect_ratio=increase," +
            $"crop={displayWidth}:{frameHeight},gblur=sigma=20{vignetteFilter}[blurred];" +
            // Foreground: scale to fit within display area, preserving aspect ratio
            $"[fg]scale={displayWidth}:{frameHeight}:force_original_aspect_ratio=decrease[scaled];" +
            // Composite and scale back to DVD pixel dimensions
            $"[blurred][scaled]overlay=(W-w)/2:(H-h)/2[comp];" +
            $"[comp]scale=720:{frameHeight}[out]";

        return
        [
            "-y",
            "-i", inputPath,
            "-filter_complex", filterComplex,
            "-map", "[out]",
            "-map", "0:a?",
            "-target", targetPreset,
            "-aspect", "16:9",
            "-b:v", $"{videoBitrateKbps}k",
            "-maxrate", $"{videoBitrateKbps}k",
            "-bufsize", $"{videoBitrateKbps * 2}k",
            outputPath,
        ];
    }

    private static double PhasePercentage(int complete, int total, double offsetWithinItem, double phaseStart, double phaseSpan)
    {
        var value = phaseStart + (((complete + offsetWithinItem) / total) * phaseSpan);
        return Math.Clamp(value, 0, 100);
    }

    /// <summary>
    /// Returns true when <paramref name="url"/> is a YouTube URL carrying a usable
    /// <c>list=</c> playlist id. Rejects auth-required system playlists (WL, LL).
    /// </summary>
    public static bool IsPureYouTubePlaylistUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        var host = uri.Host.ToLowerInvariant();
        var isYouTube =
            host == "youtube.com" ||
            host == "www.youtube.com" ||
            host == "m.youtube.com" ||
            host == "music.youtube.com" ||
            host == "youtu.be";
        if (!isYouTube)
            return false;

        var listId = ExtractQueryParam(uri, "list");
        if (string.IsNullOrWhiteSpace(listId))
            return false;

        if (listId.StartsWith("WL", StringComparison.Ordinal) ||
            listId.StartsWith("LL", StringComparison.Ordinal))
            return false;

        return true;
    }

    /// <summary>
    /// Invokes yt-dlp to enumerate a playlist and download its thumbnail. Returns
    /// null when the URL is not a playlist, yt-dlp fails, or no entries are found.
    /// </summary>
    public async Task<PlaylistResolution?> ResolvePlaylistAsync(
        string url,
        string ytDlpPath,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!IsPureYouTubePlaylistUrl(url))
            return null;
        if (string.IsNullOrWhiteSpace(ytDlpPath) || string.IsNullOrWhiteSpace(workingDirectory))
            return null;

        // A newly created project commonly points at an output folder that does
        // not exist yet. ProcessStartInfo requires its working directory to
        // exist, so create it before launching yt-dlp for playlist metadata.
        Directory.CreateDirectory(workingDirectory);

        var args = new List<string>
        {
            "--flat-playlist",
            "--dump-single-json",
            "--no-warnings",
            url,
        };

        ExternalToolRunResult result;
        try
        {
            result = await _toolRunner.RunAsync(ytDlpPath, args, workingDirectory, cancellationToken);
        }
        catch
        {
            return null;
        }

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
            return null;

        var parsed = ParsePlaylistResolution(url, result.StandardOutput);
        if (parsed is null || parsed.VideoUrls.Count == 0)
            return null;

        var thumbnailPath = parsed.ThumbnailPath;
        if (!string.IsNullOrWhiteSpace(thumbnailPath) &&
            Uri.TryCreate(thumbnailPath, UriKind.Absolute, out _))
        {
            var slug = BuildPlaylistSlug(url);
            var localThumb = Path.Combine(workingDirectory, "playlist-thumbnails", $"{slug}.jpg");
            var downloaded = await ThumbnailDownloader.DownloadAsync(thumbnailPath, localThumb, cancellationToken);
            thumbnailPath = downloaded ?? string.Empty;
        }

        return parsed with { ThumbnailPath = thumbnailPath ?? string.Empty };
    }

    /// <summary>
    /// Parses yt-dlp <c>--flat-playlist --dump-single-json</c> output into a
    /// <see cref="PlaylistResolution"/>. Caps entries at 200. Pure function — no I/O.
    /// </summary>
    public static PlaylistResolution? ParsePlaylistResolution(string playlistUrl, string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                return null;

            string title = string.Empty;
            string? uploader = null;
            string? thumbnailUrl = null;

            if (root.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == System.Text.Json.JsonValueKind.String)
                title = titleProp.GetString() ?? string.Empty;
            if (root.TryGetProperty("uploader", out var uploaderProp) && uploaderProp.ValueKind == System.Text.Json.JsonValueKind.String)
                uploader = uploaderProp.GetString();
            else if (root.TryGetProperty("channel", out var channelProp) && channelProp.ValueKind == System.Text.Json.JsonValueKind.String)
                uploader = channelProp.GetString();

            if (root.TryGetProperty("thumbnails", out var thumbsProp) && thumbsProp.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var bestScore = -1;
                foreach (var t in thumbsProp.EnumerateArray())
                {
                    if (!t.TryGetProperty("url", out var u) || u.ValueKind != System.Text.Json.JsonValueKind.String)
                        continue;
                    var w = 0;
                    var h = 0;
                    if (t.TryGetProperty("width", out var wp) && wp.TryGetInt32(out var wi)) w = wi;
                    if (t.TryGetProperty("height", out var hp) && hp.TryGetInt32(out var hi)) h = hi;
                    var score = w * h;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        thumbnailUrl = u.GetString();
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(thumbnailUrl) &&
                root.TryGetProperty("thumbnail", out var singleThumbProp) &&
                singleThumbProp.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                thumbnailUrl = singleThumbProp.GetString();
            }

            var videoUrls = new List<string>();
            if (root.TryGetProperty("entries", out var entriesProp) && entriesProp.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var entry in entriesProp.EnumerateArray())
                {
                    string? entryUrl = null;
                    if (entry.TryGetProperty("url", out var entryUrlProp) && entryUrlProp.ValueKind == System.Text.Json.JsonValueKind.String)
                        entryUrl = entryUrlProp.GetString();
                    if (string.IsNullOrWhiteSpace(entryUrl) &&
                        entry.TryGetProperty("id", out var entryIdProp) &&
                        entryIdProp.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var id = entryIdProp.GetString();
                        if (!string.IsNullOrWhiteSpace(id))
                            entryUrl = $"https://www.youtube.com/watch?v={id}";
                    }
                    if (!string.IsNullOrWhiteSpace(entryUrl))
                        videoUrls.Add(entryUrl);
                    if (videoUrls.Count >= 200)
                        break;
                }
            }

            if (videoUrls.Count == 0)
                return null;

            return new PlaylistResolution(
                playlistUrl,
                title,
                uploader,
                thumbnailUrl ?? string.Empty,
                videoUrls);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractQueryParam(Uri uri, string key)
    {
        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            if (string.Equals(pair[..eq], key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return null;
    }

    private static string BuildPlaylistSlug(string playlistUrl)
    {
        if (Uri.TryCreate(playlistUrl, UriKind.Absolute, out var uri))
        {
            var listId = ExtractQueryParam(uri, "list");
            if (!string.IsNullOrWhiteSpace(listId))
            {
                var filtered = new string(listId.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());
                if (filtered.Length > 0)
                    return filtered;
            }
        }
        using var sha = System.Security.Cryptography.SHA1.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(playlistUrl));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..8];
    }

    public static YtDlpMetadata ParseYtDlpMetadata(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? title = null;
            string? channel = null;
            int? duration = null;
            string? thumbnailUrl = null;
            string? channelUrl = null;
            double? aspectRatio = null;

            if (root.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == System.Text.Json.JsonValueKind.String)
                title = titleProp.GetString();
            if (root.TryGetProperty("channel", out var channelProp) && channelProp.ValueKind == System.Text.Json.JsonValueKind.String)
                channel = channelProp.GetString();
            else if (root.TryGetProperty("uploader", out var uploaderProp) && uploaderProp.ValueKind == System.Text.Json.JsonValueKind.String)
                channel = uploaderProp.GetString();
            if (root.TryGetProperty("duration", out var durationProp) && durationProp.TryGetInt32(out var dur))
                duration = dur;
            if (root.TryGetProperty("thumbnail", out var thumbProp) && thumbProp.ValueKind == System.Text.Json.JsonValueKind.String)
                thumbnailUrl = thumbProp.GetString();
            if (root.TryGetProperty("channel_url", out var chUrlProp) && chUrlProp.ValueKind == System.Text.Json.JsonValueKind.String)
                channelUrl = chUrlProp.GetString();
            else if (root.TryGetProperty("uploader_url", out var upUrlProp) && upUrlProp.ValueKind == System.Text.Json.JsonValueKind.String)
                channelUrl = upUrlProp.GetString();
            if (root.TryGetProperty("aspect_ratio", out var arProp) && arProp.TryGetDouble(out var ar))
                aspectRatio = ar;

            return new YtDlpMetadata(title, channel, duration, thumbnailUrl, channelUrl, aspectRatio);
        }
        catch
        {
            return new YtDlpMetadata(null, null, null, null, null);
        }
    }

    private static string ExtractFailureReason(ExternalToolRunResult result)
    {
        var stderrLines = result.StandardError
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var stdoutLines = result.StandardOutput
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var candidate = stderrLines.LastOrDefault()
            ?? stdoutLines.LastOrDefault()
            ?? "No additional error output was captured.";

        if (candidate.Length > 240)
        {
            candidate = $"{candidate[..240]}...";
        }

        return $"Reason: {candidate}";
    }

    private static List<string> BuildTranscodeArguments(
        string sourcePath,
        string targetPreset,
        string outputPath,
        int videoBitrateKbps,
        bool useHardwareAcceleration,
        DvdAspectRatio aspectRatio = DvdAspectRatio.Wide16x9)
    {
        var arguments = new List<string>
        {
            "-y",
            "-progress",
            "pipe:1",
            "-nostats",
        };

        if (useHardwareAcceleration)
        {
            arguments.Add("-hwaccel");
            arguments.Add("auto");
        }

        arguments.Add("-i");
        arguments.Add(sourcePath);
        arguments.Add("-target");
        arguments.Add(targetPreset);
        arguments.Add("-aspect");
        arguments.Add(aspectRatio == DvdAspectRatio.Standard4x3 ? "4:3" : "16:9");
        arguments.Add("-b:v");
        arguments.Add($"{videoBitrateKbps}k");
        arguments.Add("-maxrate");
        arguments.Add($"{videoBitrateKbps}k");
        arguments.Add("-bufsize");
        arguments.Add($"{videoBitrateKbps * 2}k");
        arguments.Add(outputPath);
        return arguments;
    }

    private static string? ResolveSourcePath(string expectedPath)
    {
        if (File.Exists(expectedPath))
        {
            return expectedPath;
        }

        var directory = Path.GetDirectoryName(expectedPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        var stem = Path.GetFileNameWithoutExtension(expectedPath);
        var candidates = Directory.EnumerateFiles(directory, $"{stem}*")
            .Where(path => !path.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();

        return candidates.FirstOrDefault();
    }

    private static async Task<ExternalToolRunResult> RunFfmpegWithProgressAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        VideoSource video,
        int completeCount,
        int totalCount,
        Action<MediaPipelineProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start process '{executablePath}'.");

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();
        var expectedDuration = video.Duration;
        var latestOutTimeMs = 0L;

        void ReportProgress(long outTimeMs, string detail)
        {
            if (expectedDuration <= TimeSpan.Zero)
            {
                return;
            }

            var percent = Math.Clamp((outTimeMs / 1000.0) / expectedDuration.TotalSeconds * 100.0, 0, 99.0);
            var offset = Math.Clamp(percent / 100.0, 0, 0.99);
            onProgress?.Invoke(
                new MediaPipelineProgress(
                    video.Url,
                    "Transcode",
                    "Active",
                    detail,
                    percent,
                    PhasePercentage(completeCount, totalCount, offset, phaseStart: 35, phaseSpan: 65)));
        }

        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (string.IsNullOrWhiteSpace(eventArgs.Data))
            {
                return;
            }

            var line = eventArgs.Data.Trim();
            stdoutBuilder.AppendLine(line);

            if (line.StartsWith("out_time_ms=", StringComparison.Ordinal))
            {
                if (long.TryParse(line["out_time_ms=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    latestOutTimeMs = Math.Max(parsed / 1000, latestOutTimeMs); // despite its name, in microseconds
                    ReportProgress(latestOutTimeMs, $"Transcoding '{video.Title}' ({Math.Round((latestOutTimeMs / 1000.0), 1)}s processed).");
                }
            }
            else if (line.StartsWith("out_time=", StringComparison.Ordinal))
            {
                if (TimeSpan.TryParse(line["out_time=".Length..], CultureInfo.InvariantCulture, out var parsedTime))
                {
                    latestOutTimeMs = Math.Max((long)parsedTime.TotalMilliseconds, latestOutTimeMs);
                    ReportProgress(latestOutTimeMs, $"Transcoding '{video.Title}' ({Math.Round(parsedTime.TotalSeconds, 1)}s processed).");
                }
            }
            else if (line.StartsWith("progress=", StringComparison.Ordinal))
            {
                var state = line["progress=".Length..];
                if (string.Equals(state, "end", StringComparison.OrdinalIgnoreCase))
                {
                    onProgress?.Invoke(
                        new MediaPipelineProgress(
                            video.Url,
                            "Transcode",
                            "Active",
                            $"Transcoding '{video.Title}' finalized.",
                            100,
                            PhasePercentage(completeCount, totalCount, 0.95, phaseStart: 35, phaseSpan: 65)));
                }
            }
        };

        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (!string.IsNullOrWhiteSpace(eventArgs.Data))
            {
                stderrBuilder.AppendLine(eventArgs.Data.Trim());
            }
        };

        using var cancellationRegistration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort cancellation.
            }
        });

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(cancellationToken);

        return new ExternalToolRunResult(process.ExitCode, stdoutBuilder.ToString(), stderrBuilder.ToString());
    }

    private static MediaPipelineResult? ValidateUniqueArtifactPaths(IReadOnlyList<VideoSource> videos)
    {
        var duplicateSource = videos
            .GroupBy(static video => video.SourcePath, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateSource is not null)
        {
            var titles = string.Join(", ", duplicateSource.Select(static video => video.Title));
            return new MediaPipelineResult(
                false,
                $"Multiple queue items map to the same download artifact '{duplicateSource.Key}' ({titles}). Fix duplicate URLs or reload the project to regenerate unique media names.",
                "Download",
                duplicateSource.First().Url);
        }

        var duplicateTranscode = videos
            .GroupBy(static video => video.TranscodedPath, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateTranscode is not null)
        {
            var titles = string.Join(", ", duplicateTranscode.Select(static video => video.Title));
            return new MediaPipelineResult(
                false,
                $"Multiple queue items map to the same transcode artifact '{duplicateTranscode.Key}' ({titles}). Fix duplicate URLs or reload the project to regenerate unique media names.",
                "Transcode",
                duplicateTranscode.First().Url);
        }

        return null;
    }

}
