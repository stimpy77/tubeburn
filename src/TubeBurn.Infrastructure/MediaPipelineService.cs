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

            var picture = await response.Content.ReadAsByteArrayAsync(ct);
            ct.ThrowIfCancellationRequested();
            using var partial = new PartialFolder(string.IsNullOrWhiteSpace(dir) ? "." : dir);
            var finished = Path.Combine(partial.FullName, Path.GetFileName(outputPath));
            await File.WriteAllBytesAsync(finished, picture, ct);
            File.Move(finished, outputPath);
            return outputPath;
        }
        catch
        {
            return File.Exists(outputPath) ? outputPath : null; // another lookup may have been faster
        }
    }
}

/// <summary>What a link leads to: one video's details, a list of videos, or the reason yt-dlp could not say.</summary>
/// <param name="VideosOnPage">More than one when a page holds several videos without a link of their own; only the first is used.</param>
public sealed record LinkResolution(YtDlpMetadata? Video, PlaylistResolution? Playlist, string? Error, int VideosOnPage = 1);

public sealed class MediaPipelineService
{
    private readonly IExternalToolRunner _toolRunner;

    public MediaPipelineService(IExternalToolRunner? toolRunner = null)
    {
        _toolRunner = toolRunner ?? new ProcessExternalToolRunner(killOnCancel: true);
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

        var needsYtDlp = !skipDownload && project.Videos.Any(static video => !video.IsLocalFile);
        if ((ytDlp is null && needsYtDlp) || ffmpeg is null)
        {
            var missing = string.Join(", ", new[] { ytDlp is null && needsYtDlp ? "yt-dlp" : null, ffmpeg is null ? "ffmpeg" : null }.Where(static item => item is not null));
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

        if (FindOriginalInTheWay(allVideos) is { } inTheWay)
            return inTheWay;
        var madeFiles = new MadeFiles(project.Settings.OutputDirectory);

        var totalCount = Math.Max(1, allVideos.Count);
        var downloadedCount = 0;
        var transcodedCount = 0;
        var resolvedSourcePaths = new Dictionary<VideoSource, string>();
        var detectedAspectRatios = new Dictionary<string, DvdAspectRatio>(StringComparer.Ordinal);

        foreach (var video in allVideos)
        {
            var sourcePath = video.SourcePath;
            var downloadDirectory = Path.GetDirectoryName(sourcePath);
            var videoTranscodeDir = Path.GetDirectoryName(video.TranscodedPath);

            if (video.IsLocalFile)
            {
                // The viewer's own file: use it where it is.
                if (!File.Exists(sourcePath))
                {
                    return new MediaPipelineResult(
                        false,
                        $"'{video.Title}' is no longer at {sourcePath}. Move it back, or remove it and choose it again.",
                        "Download",
                        video.Url);
                }

                if (!string.IsNullOrWhiteSpace(videoTranscodeDir))
                    Directory.CreateDirectory(videoTranscodeDir);
                resolvedSourcePaths[video] = sourcePath;
                downloadedCount++;
                onProgress?.Invoke(
                    new MediaPipelineProgress(
                        video.Url, "Download", "Done", "Using the file on this computer.", 35,
                        PhasePercentage(downloadedCount, totalCount, 0, phaseStart: 0, phaseSpan: 35)));
                continue;
            }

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

                var metadataArgs = new List<string> { "--no-playlist", "--dump-json", "--no-download", "--playlist-items", "1", "--", video.Url };
                var metadataResult = await _toolRunner.RunAsync(ytDlp!, metadataArgs, workingDirectory, cancellationToken);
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

                if (FindDownload(sourcePath, madeFiles) is null)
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

                    using var partial = new PartialFolder(sourceDirectory);
                    var ytdlpOutputTemplate = Path.Combine(partial.FullName, sourceStem).Replace("%", "%%") + ".%(ext)s";
                    var downloadArgs = new List<string>
                    {
                        "--no-playlist",
                        "--output",
                        ytdlpOutputTemplate,
                        // A page can hold several videos; they would all be saved under this one name.
                        "--playlist-items",
                        "1",
                        "--",
                        video.Url,
                    };
                    if (isBluray)
                    {
                        // Nothing larger than the disc's picture, and no HDR, which Blu-ray cannot show.
                        downloadArgs.InsertRange(0, ["-S", "res:1080,hdr:sdr"]);
                    }

                    var downloadResult = await _toolRunner.RunAsync(ytDlp!, downloadArgs, workingDirectory, cancellationToken);
                    if (downloadResult.ExitCode != 0)
                    {
                        return new MediaPipelineResult(
                            false,
                            $"yt-dlp failed for '{video.Title}' (exit {downloadResult.ExitCode}). {ExtractFailureReason(downloadResult)}{OldDownloadHint(sourcePath)}",
                            "Download",
                            video.Url);
                    }

                    if (ResolveSourcePath(Path.Combine(partial.FullName, $"{sourceStem}.mp4")) is not { } downloaded)
                    {
                        return new MediaPipelineResult(
                            false, $"yt-dlp reported success for '{video.Title}', but saved no video.", "Download", video.Url);
                    }
                    var finished = Path.Combine(sourceDirectory, Path.GetFileName(downloaded));
                    SetAside(finished);
                    File.Move(downloaded, finished);
                    madeFiles.Record(finished);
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

            sourcePath = FindDownload(sourcePath, madeFiles);
            if (sourcePath is null)
            {
                return new MediaPipelineResult(
                    false,
                    skipDownload
                        ? $"Source file not found for '{video.Title}' at or near '{video.SourcePath}'. Download may be needed.{OldDownloadHint(video.SourcePath)}"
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
        var videosNeedingBlurFill = new HashSet<string>(StringComparer.Ordinal);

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
                madeFiles, project, new BlurayClipEncoder(ffmpeg, tsMuxer!), ffmpeg, resolvedSourcePaths, videosNeedingBlurFill,
                manifest, transcodeDirectory, onProgress, cancellationToken);
        }

        // A DVD states one picture shape for all the videos in a submenu, so one wide video makes them all wide.
        // dvdauthor puts the whole disc in one such group.
        var shapes = project.Channels
            .SelectMany(channel => channel.Videos.Select(video => (video.Url, IsWide: (project.Settings.PreferExternalAuthoring ? allVideos : channel.Videos).Any(other => EffectiveAspect(other) == DvdAspectRatio.Wide16x9))))
            .ToDictionary(static pair => pair.Url, static pair => pair.IsWide ? DvdAspectRatio.Wide16x9 : DvdAspectRatio.Standard4x3, StringComparer.Ordinal);

        foreach (var video in allVideos)
        {
            var sourcePath = resolvedSourcePaths[video];
            var needsBlurFill = videosNeedingBlurFill.Contains(video.Url);
            var format = DvdFormat(project.Settings, shapes[video.Url], needsBlurFill);

            if (!manifest.IsCacheValid(video.TranscodedPath, SourceKey(video, sourcePath), bitrateKbps, format))
            {
                var sourceKey = SourceKey(video, sourcePath);
                using var partial = new PartialFolder(Path.GetDirectoryName(video.TranscodedPath)!);
                var outputPath = Path.Combine(partial.FullName, Path.GetFileName(video.TranscodedPath));

                var targetPreset = project.Settings.Standard == VideoStandard.Ntsc ? "ntsc-dvd" : "pal-dvd";
                var probe = await _toolRunner.RunAsync(ffmpeg, ["-hide_banner", "-i", sourcePath], workingDirectory, cancellationToken);
                var isHdr = BlurayClipEncoder.IsHdr(probe.StandardError);
                var hasAudio = probe.StandardError.Contains(" Audio: ") || !probe.StandardError.Contains(" Video: ");
                if (isHdr && await HdrProblemAsync(ffmpeg, workingDirectory, cancellationToken) is { } hdrProblem)
                    return new MediaPipelineResult(false, $"'{video.Title}' {hdrProblem}", "Transcode", video.Url);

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
                        sourcePath, outputPath, targetPreset, bitrateKbps,
                        project.Settings.NormalizeVignette, project.Settings.Standard, isHdr, hasAudio);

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

                    var effectiveAspect = shapes[video.Url];
                    var transcodeArgs = BuildTranscodeArguments(sourcePath, targetPreset, outputPath, bitrateKbps, useHardwareAcceleration: true, effectiveAspect, isHdr, hasAudio);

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
                        var softwareArgs = BuildTranscodeArguments(sourcePath, targetPreset, outputPath, bitrateKbps, useHardwareAcceleration: false, effectiveAspect, isHdr, hasAudio);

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

                MakeRoom(manifest, video.TranscodedPath);
                File.Move(outputPath, video.TranscodedPath);
                // Saved after each video, so that stopping a long build keeps the finished ones.
                manifest.RecordEntry(video.TranscodedPath, sourceKey, bitrateKbps, format);
                SaveManifest(manifest, transcodeDirectory, madeFiles);
            }
            madeFiles.Record(video.TranscodedPath);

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

        return new MediaPipelineResult(true, "Download and transcode preparation completed.");
    }

    private async Task<MediaPipelineResult> PrepareBlurayClipsAsync(
        MadeFiles madeFiles, TubeBurnProject project, BlurayClipEncoder encoder, string ffmpeg, Dictionary<VideoSource, string> sourcePaths,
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
            if (sources.FirstOrDefault(static pair => pair.Value.IsHdr) is { Key: { } hdrVideo } &&
                await HdrProblemAsync(ffmpeg, transcodeDirectory, cancellationToken) is { } hdrProblem)
            {
                return new MediaPipelineResult(false, $"'{hdrVideo.Title}' {hdrProblem}", "Transcode", hdrVideo.Url);
            }
            var format = BlurayClipEncoder.ChooseFormat(sources.Values, settings.Standard);

            for (var i = 0; i < videos.Count; i++)
            {
                var video = current = videos[i];
                var blurFill = videosNeedingBlurFill.Contains(video.Url);
                var cacheKey = $"{format}{(blurFill ? settings.NormalizeVignette ? "+blur+vignette" : "+blur" : "")}";
                var clip = BlurayClipEncoder.ClipAt(video.TranscodedPath);
                if (!manifest.IsOwn(clip.InfoPath) || !manifest.IsCacheValid(clip.StreamPath, SourceKey(video, sourcePaths[video]), settings.VideoBitrateKbps, cacheKey))
                {
                    var sourceKey = SourceKey(video, sourcePaths[video]);
                    using var partial = new PartialFolder(transcodeDirectory);
                    var unfinished = BlurayClipEncoder.ClipAt(Path.Combine(partial.FullName, Path.GetFileName(clip.StreamPath)));
                    var videoPath = Path.ChangeExtension(unfinished.StreamPath, ".264");
                    var audioPath = Path.ChangeExtension(unfinished.StreamPath, ".ac3");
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
                    await encoder.MuxAsync(videoPath, audioPath, format, unfinished.StreamPath, cancellationToken);

                    MakeRoom(manifest, clip.StreamPath);
                    MakeRoom(manifest, clip.InfoPath);
                    File.Move(unfinished.InfoPath, clip.InfoPath);
                    File.Move(unfinished.StreamPath, clip.StreamPath);

                    // Saved after each video, so that stopping a long build keeps the finished ones.
                    manifest.RecordEntry(clip.StreamPath, sourceKey, settings.VideoBitrateKbps, cacheKey);
                    manifest.RecordEntry(clip.InfoPath, sourceKey, settings.VideoBitrateKbps, cacheKey);
                    SaveManifest(manifest, transcodeDirectory, madeFiles);
                }
                madeFiles.Record(clip.StreamPath, clip.InfoPath);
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
        int videoBitrateKbps, bool applyVignette, VideoStandard standard, bool isHdr = false, bool hasAudio = true)
    {
        // Square-pixel display dimensions for 16:9 DVD frame:
        //   NTSC 720×480 at SAR 32:27 → 854×480 display
        //   PAL  720×576 at SAR 64:45 → 1024×576 display
        var (displayWidth, frameHeight) = standard == VideoStandard.Ntsc ? (854, 480) : (1024, 576);
        var vignetteFilter = applyVignette ? ",vignette=PI/4" : "";

        var filterComplex =
            // Normalize source to square pixels so pixel dimensions = display dimensions
            $"[0:v]{(isHdr ? BlurayClipEncoder.HdrToSdr + "," : "")}scale=trunc(iw*sar/2)*2:ih,setsar=1,split[bg][fg];" +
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
            .. hasAudio ? [] : SilentSound,
            "-filter_complex", filterComplex,
            "-map", "[out]",
            "-map", hasAudio ? "0:a?" : "1:a",
            .. hasAudio ? Array.Empty<string>() : ["-shortest"],
            "-target", targetPreset,
            "-aspect", "16:9",
            "-b:v", $"{videoBitrateKbps}k",
            "-maxrate", $"{videoBitrateKbps}k",
            "-bufsize", $"{videoBitrateKbps * 2}k",
            outputPath,
        ];
    }

    /// <summary>A silent second input. Every video on a disc needs a sound track.</summary>
    private static readonly string[] SilentSound = ["-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo"];

    /// <summary>Everything besides the source and bitrate that decides what a DVD file looks like.</summary>
    internal static string DvdFormat(ProjectSettings settings, DvdAspectRatio shape, bool blurFill) =>
        $"{settings.Standard} {(blurFill ? DvdAspectRatio.Wide16x9 : shape)}{(blurFill ? settings.NormalizeVignette ? "+blur+vignette" : "+blur" : "")}";

    private static void SaveManifest(TranscodeManifest manifest, string directory, MadeFiles madeFiles)
    {
        manifest.Save(directory);
        madeFiles.Record(Path.Combine(directory, TranscodeManifest.FileName));
    }

    /// <summary>Clears the place for a finished file. A file there that TubeBurn doesn't know is renamed, not deleted.</summary>
    private static void MakeRoom(TranscodeManifest manifest, string path)
    {
        if (manifest.IsOwn(path))
            File.Delete(path);
        else
            SetAside(path);
    }

    private static void SetAside(string path)
    {
        if (!File.Exists(path))
            return;
        var stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        var number = 1;
        while (File.Exists($"{stem} (kept {number}){Path.GetExtension(path)}"))
            number++;
        File.Move(path, $"{stem} (kept {number}){Path.GetExtension(path)}");
    }

    /// <summary>Null when this ffmpeg can turn HDR into normal color.</summary>
    private async Task<string?> HdrProblemAsync(string ffmpeg, string workingDirectory, CancellationToken cancellationToken)
    {
        var help = await _toolRunner.RunAsync(ffmpeg, ["-hide_banner", "-h", "filter=scale"], workingDirectory, cancellationToken);
        return help.StandardOutput.Contains("out_transfer")
            ? null
            : "is an HDR video, which needs ffmpeg 8 or newer. Update ffmpeg, or remove this video.";
    }

    /// <summary>Changes when the file does: a local one may be edited, and a site may put another video at the same link.</summary>
    internal static string SourceKey(VideoSource video, string sourcePath)
    {
        var file = new FileInfo(sourcePath);
        return $"{video.Url}?{file.Length}-{file.LastWriteTimeUtc.Ticks}";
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
        return (await ResolveLinkAsync(url, ytDlpPath, workingDirectory, cancellationToken)).Playlist;
    }

    /// <summary>
    /// Asks yt-dlp what a link leads to: one video, or a playlist, album or page with several.
    /// </summary>
    public async Task<LinkResolution> ResolveLinkAsync(
        string url,
        string ytDlpPath,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ytDlpPath) || string.IsNullOrWhiteSpace(workingDirectory))
            return new LinkResolution(null, null, "yt-dlp is not available.");

        // A newly created project commonly points at an output folder that does
        // not exist yet. ProcessStartInfo requires its working directory to
        // exist, so create it before launching yt-dlp for playlist metadata.
        Directory.CreateDirectory(workingDirectory);

        var args = new List<string>
        {
            "--no-playlist", // a link to one video inside a playlist means that video
            "--flat-playlist",
            "--dump-single-json",
            "--playlist-items", "1:200", // no more than are used below; a big channel would take very long
            "--no-warnings",
            "--",
            url,
        };

        ExternalToolRunResult result;
        try
        {
            result = await _toolRunner.RunAsync(ytDlpPath, args, workingDirectory, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new LinkResolution(null, null, ex.Message);
        }

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
            return new LinkResolution(null, null, ExtractFailureReason(result));

        // YouTube playlists stay playlists even with one video. Elsewhere, one entry is just a page with a video.
        var parsed = ParsePlaylistResolution(url, result.StandardOutput);
        if (parsed is null || (parsed.VideoUrls.Count < 2 && !IsPureYouTubePlaylistUrl(url)))
            return new LinkResolution(ParseSingleVideo(result.StandardOutput), null, null, CountEntries(result.StandardOutput));

        var thumbnailPath = parsed.ThumbnailPath;
        if (!string.IsNullOrWhiteSpace(thumbnailPath) &&
            Uri.TryCreate(thumbnailPath, UriKind.Absolute, out _))
        {
            var slug = BuildPlaylistSlug(url);
            var localThumb = Path.Combine(workingDirectory, "playlist-thumbnails", $"{slug}.jpg");
            var existed = File.Exists(localThumb);
            var downloaded = await ThumbnailDownloader.DownloadAsync(thumbnailPath, localThumb, cancellationToken);
            if (downloaded is not null && !existed)
                new MadeFiles(workingDirectory).Record(downloaded);
            thumbnailPath = downloaded ?? string.Empty;
        }

        return new LinkResolution(null, parsed with { ThumbnailPath = thumbnailPath ?? string.Empty }, null);
    }

    private static int CountEntries(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == System.Text.Json.JsonValueKind.Array
                ? Math.Max(1, entries.GetArrayLength())
                : 1;
        }
        catch (System.Text.Json.JsonException)
        {
            return 1;
        }
    }

    /// <summary>Reads a video's details, also when a page wraps its only video in a list.</summary>
    internal static YtDlpMetadata ParseSingleVideo(string json)
    {
        var metadata = ParseYtDlpMetadata(json);
        if (metadata.DurationSeconds is not null)
            return metadata;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("entries", out var entries) &&
                entries.ValueKind == System.Text.Json.JsonValueKind.Array && entries.GetArrayLength() > 0)
            {
                var first = ParseYtDlpMetadata(entries[0].GetRawText());
                return first with { Title = first.Title ?? metadata.Title };
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Keep what was found.
        }
        return metadata;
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

            var isYouTube = IsPureYouTubePlaylistUrl(playlistUrl);
            var videoUrls = new List<string>();
            if (root.TryGetProperty("entries", out var entriesProp) && entriesProp.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var entry in entriesProp.EnumerateArray())
                {
                    // "url" is the video's page only in short entries. In full ones it is a media file
                    // whose address soon expires.
                    var isShortEntry = Text(entry, "_type")?.StartsWith("url", StringComparison.Ordinal) ?? Text(entry, "webpage_url") is null;
                    var entryUrl = isShortEntry ? Text(entry, "url") : Text(entry, "webpage_url");
                    if (string.IsNullOrWhiteSpace(entryUrl) && isYouTube &&
                        entry.TryGetProperty("id", out var entryIdProp) &&
                        entryIdProp.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var id = entryIdProp.GetString();
                        if (!string.IsNullOrWhiteSpace(id))
                            entryUrl = $"https://www.youtube.com/watch?v={id}";
                    }
                    // The list comes from the site, so accept only web links from it.
                    if (Uri.TryCreate(entryUrl, UriKind.Absolute, out var entryUri) &&
                        (entryUri.Scheme == Uri.UriSchemeHttps || entryUri.Scheme == Uri.UriSchemeHttp) &&
                        !videoUrls.Contains(entryUrl!, StringComparer.Ordinal))
                    {
                        videoUrls.Add(entryUrl!);
                    }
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

    private static string? Text(System.Text.Json.JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;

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
            if (root.TryGetProperty("duration", out var durationProp) &&
                durationProp.ValueKind == System.Text.Json.JsonValueKind.Number && durationProp.GetDouble() is > 0 and < 1e6 and var seconds)
                duration = (int)Math.Ceiling(seconds);
            if (root.TryGetProperty("thumbnail", out var thumbProp) && thumbProp.ValueKind == System.Text.Json.JsonValueKind.String)
                thumbnailUrl = thumbProp.GetString();
            if (root.TryGetProperty("channel_url", out var chUrlProp) && chUrlProp.ValueKind == System.Text.Json.JsonValueKind.String)
                channelUrl = chUrlProp.GetString();
            else if (root.TryGetProperty("uploader_url", out var upUrlProp) && upUrlProp.ValueKind == System.Text.Json.JsonValueKind.String)
                channelUrl = upUrlProp.GetString();
            if (root.TryGetProperty("aspect_ratio", out var arProp) && arProp.ValueKind == System.Text.Json.JsonValueKind.Number && arProp.TryGetDouble(out var ar))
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
        DvdAspectRatio aspectRatio = DvdAspectRatio.Wide16x9,
        bool isHdr = false,
        bool hasAudio = true)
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
        if (!hasAudio)
            arguments.AddRange([.. SilentSound, "-map", "0:v:0", "-map", "1:a", "-shortest"]);
        arguments.Add("-vf");
        arguments.Add((isHdr ? BlurayClipEncoder.HdrToSdr + "," : "") + FitDvdFrame(targetPreset, aspectRatio));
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

    /// <summary>
    /// Fits any picture into the frame, with black bars where the shapes differ. Differences too small
    /// to notice are stretched away instead, so ordinary 16:9 and 4:3 videos fill the frame.
    /// </summary>
    internal static string FitDvdFrame(string targetPreset, DvdAspectRatio aspectRatio)
    {
        var height = targetPreset.StartsWith("ntsc", StringComparison.Ordinal) ? 480 : 576;
        var shape = aspectRatio == DvdAspectRatio.Standard4x3 ? "4/3" : "16/9";
        var ratio = $"(dar/({shape}))";
        return $"scale=w='if(lt({ratio},0.97),trunc(720*{ratio}/2)*2,720)':h='if(gt({ratio},1.03),trunc({height}/{ratio}/2)*2,{height})'," +
               $"pad=720:{height}:trunc((ow-iw)/4)*2:trunc((oh-ih)/4)*2";
    }

    /// <summary>
    /// The finished download, whatever its extension. A file that isn't listed may be the user's own,
    /// or cut short: older versions left interrupted downloads looking finished.
    /// </summary>
    private static string? FindDownload(string expectedPath, MadeFiles madeFiles) => FilesNamedLike(expectedPath).FirstOrDefault(madeFiles.IsOwn);

    public static bool IsDownloaded(string sourcePath, string outputFolder) => FindDownload(sourcePath, new MadeFiles(outputFolder)) is not null;

    private static string OldDownloadHint(string expectedPath) => ResolveSourcePath(expectedPath) is { } old
        ? $" TubeBurn can't tell whether the file {old} is complete. To use it, add it with \"Choose videos\"."
        : string.Empty;

    private static string? ResolveSourcePath(string expectedPath) => FilesNamedLike(expectedPath).FirstOrDefault();

    private static IReadOnlyList<string> FilesNamedLike(string expectedPath)
    {
        var directory = Path.GetDirectoryName(expectedPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return [];

        var stem = Path.GetFileNameWithoutExtension(expectedPath);
        return Directory.EnumerateFiles(directory)
            .Where(path => Path.GetFileNameWithoutExtension(path).Equals(stem, StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(path).ToLowerInvariant() is not (".part" or ".ytdl" or ".jpg" or ".jpeg" or ".png" or ".webp" or ".json"))
            .OrderByDescending(path => path == expectedPath)
            .ThenByDescending(File.GetLastWriteTimeUtc)
            .ToList();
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

    /// <summary>One of the user's own files, where a file with the same name is about to be made.</summary>
    private static MediaPipelineResult? FindOriginalInTheWay(IReadOnlyList<VideoSource> videos)
    {
        static string Place(string path) =>
            Path.Combine(MadeFiles.RealPath(Path.GetDirectoryName(Path.GetFullPath(path))!), Path.GetFileNameWithoutExtension(path));

        var made = videos.Select(static video => video.TranscodedPath)
            .Concat(videos.Where(static video => !video.IsLocalFile).Select(static video => video.SourcePath))
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(Place)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var original = videos.FirstOrDefault(video => video.IsLocalFile &&
            (made.Contains(Place(video.SourcePath)) || made.Contains(Place(MadeFiles.RealPath(video.SourcePath)))));
        return original is null ? null : new MediaPipelineResult(
            false,
            $"TubeBurn needs to make a file where '{original.Title}' is ({original.SourcePath}). Choose another output folder, or move that video and add it again.",
            "Download",
            original.Url);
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
