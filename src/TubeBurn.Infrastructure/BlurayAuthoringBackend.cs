using TubeBurn.BlurayAuthoring;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;

namespace TubeBurn.Infrastructure;

/// <summary>Authors a Blu-ray disc image with the same two menu levels as TubeBurn's DVDs.</summary>
public sealed class BlurayAuthoringBackend : IDvdAuthoringBackend
{
    private const long SpareBytes = 500_000_000;
    private const int MaxVideosPerChannel = 400; // a playlist holds 999 items, and each video can take two

    public AuthoringBackendKind Kind => AuthoringBackendKind.NativePort;

    public async Task<AuthoringResult> AuthorAsync(DvdBuildRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var project = request.Project;
        var settings = project.Settings;

        var ffmpeg = ExternalToolPathResolver.Resolve("ffmpeg", settings.FfmpegToolPath);
        var tsMuxer = ExternalToolPathResolver.Resolve("tsMuxeR", settings.TsMuxerToolPath);
        if (ffmpeg.ResolvedPath is null || tsMuxer.ResolvedPath is null)
            return Failed(ffmpeg.ResolvedPath is null ? ffmpeg.Message : MissingTsMuxerMessage);
        if (project.Videos.Count == 0)
            return Failed("Add at least one video.");
        if (project.Channels.Any(channel => channel.Videos.Count > MaxVideosPerChannel))
            return Failed($"A Blu-ray channel can hold at most {MaxVideosPerChannel} videos.");

        var clips = project.Channels
            .Select(channel => channel.Videos.Select(video => BlurayClipEncoder.ClipAt(video.TranscodedPath)).ToList()).ToList();
        var missing = clips.SelectMany(channel => channel).FirstOrDefault(clip => !File.Exists(clip.StreamPath) || !File.Exists(clip.InfoPath));
        if (missing is not null)
            return Failed($"Missing Blu-ray clip: {missing.StreamPath}. Run the Transcode stage again.");

        // The videos are copied twice: into the disc's folders, then into the image.
        Directory.CreateDirectory(request.WorkingDirectory);
        var needed = clips.SelectMany(channel => channel).Sum(clip => new FileInfo(clip.StreamPath).Length) * 2 + SpareBytes;
        var free = new DriveInfo(Path.GetFullPath(request.WorkingDirectory)).AvailableFreeSpace;
        if (free < needed)
            return Failed($"Building this disc needs {needed / 1e9:0.0} GB of free disk space, but only {free / 1e9:0.0} GB is free.");

        // Holds a second copy of the videos, so it must not stay behind when a build fails.
        var staging = Path.Combine(request.WorkingDirectory, $"staging-{Guid.NewGuid():N}");
        var menuDirectory = Path.Combine(staging, "menus");
        var isoPath = Path.Combine(request.WorkingDirectory, "tubeburn.iso");
        var encoder = new BlurayClipEncoder(ffmpeg.ResolvedPath, tsMuxer.ResolvedPath);
        var format = clips[0][0].ReadPictureFormat();
        try
        {
            Directory.CreateDirectory(menuDirectory);
            var gateClip = await encoder.EncodeStillAsync(null, format, Path.Combine(menuDirectory, "black.m2ts"), cancellationToken);

            var planner = new MenuHighlightPlanner();
            var isMultiChannel = project.Channels.Count > 1;
            var channelMenu = isMultiChannel
                ? await MakeMenuAsync("channels", planner.BuildChannelSelectPages(project.Channels, settings.MenuTitle))
                : null;
            var channels = new List<BlurayChannel>();
            for (var c = 0; c < project.Channels.Count; c++)
            {
                var pages = planner.BuildVideoSelectPages(project.Channels[c], c + 1, isMultiChannel: isMultiChannel);
                channels.Add(new BlurayChannel(clips[c], await MakeMenuAsync($"channel{c + 1}", pages)));
            }

            var discDirectory = Path.Combine(staging, "disc");
            await Task.Run(() =>
            {
                BlurayDiscBuilder.Build(discDirectory, channels, channelMenu, gateClip, settings.EndOfVideoAction, cancellationToken);
                BlurayImageWriter.Write(discDirectory, isoPath, project.Name, cancellationToken, consumeFiles: true);
            }, cancellationToken);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }

        return new AuthoringResult(Kind, AuthoringResultStatus.Succeeded, "Blu-ray disc image with menus created.", [isoPath], []);

        async Task<BlurayMenu> MakeMenuAsync(string name, IReadOnlyList<MenuPage> pages)
        {
            var pageClips = new List<BlurayClipFiles>();
            for (var p = 0; p < pages.Count; p++)
            {
                var picture = Path.Combine(menuDirectory, $"{name}-{p + 1}.png");
                await File.WriteAllBytesAsync(picture, SkiaMenuRenderer.RenderHdPng(pages[p], settings.FontFamily, settings.FontSize), cancellationToken);
                pageClips.Add(await encoder.EncodeStillAsync(picture, format, Path.ChangeExtension(picture, ".m2ts"), cancellationToken));
            }
            return new BlurayMenu(pages, pageClips);
        }
    }

    internal static string MissingTsMuxerMessage =>
        "Blu-ray discs need tsMuxeR (free, github.com/justdan96/tsMuxer/releases). " +
        $"Set its location under Tool Paths, or put it in {ExternalToolPathResolver.ToolsDirectory}.";

    private AuthoringResult Failed(string message) => new(Kind, AuthoringResultStatus.Failed, message, [], []);
}
