using System.Collections.Specialized;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using TubeBurn.App.ViewModels;
using TubeBurn.Domain;
using TubeBurn.Infrastructure;

namespace TubeBurn.App;

/// <summary>Finding out what added links and files are: title, length, picture, and the videos in a playlist.</summary>
public partial class MainWindow
{
    // A channel's page lists its tabs, and those list the videos.
    private const int MaxPlaylistDepth = 2;

    private static readonly TimeSpan MaxLookupTime = TimeSpan.FromMinutes(3);

    private Task _lookups = Task.CompletedTask;

    private void StartLookups()
    {
        // A running lookup also picks up whatever is added meanwhile.
        if (_lookups.IsCompleted)
            _lookups = LookUpVideosAsync();
    }

    /// <summary>Unpacks playlists that could not be read before. Otherwise only their first video would reach the disc.</summary>
    private async Task OpenRemainingPlaylistsAsync(CancellationToken cancellationToken)
    {
        foreach (var item in ViewModel.Queue.Where(static item => item.IsUnopenedPlaylist).ToList())
            LookUpAgain(item);
        await _lookups.WaitAsync(cancellationToken);
        if (ViewModel.Queue.FirstOrDefault(static item => item.IsUnopenedPlaylist) is { } unopened)
            throw new InvalidOperationException($"'{unopened.Title}' leads to a list of videos. Remove it and add the videos separately.");

        // A link that can't be read may be a playlist too, unless its video was downloaded before.
        if (ViewModel.Queue.FirstOrDefault(item => item.ReadProblem is not null && !MediaPipelineService.IsDownloaded(item.SourcePath, LookupFolder())) is { } unread)
            throw new InvalidOperationException($"The link of '{unread.Title}' can't be read: {unread.ReadProblem} Try again later, or remove it.");
    }

    /// <summary>Reads links and files again that needed a tool which has been installed since.</summary>
    private void LookUpWithNewTools()
    {
        foreach (var item in ViewModel.Queue.Where(static item => item.WaitsForTool).ToList())
        {
            var (tool, path) = item.IsLocalFile ? ("ffmpeg", ViewModel.FfmpegToolPath) : ("yt-dlp", ViewModel.YtDlpToolPath);
            if (ExternalToolPathResolver.Resolve(tool, path).IsAvailable)
                LookUpAgain(item);
        }
    }

    private QueuedVideoItem? NextToLookUp() => ViewModel.Queue.FirstOrDefault(static item =>
        !item.IsLookedUp && (item.IsEstimating || !item.IsLocalFile && string.IsNullOrWhiteSpace(item.Channel)));

    private async Task LookUpVideosAsync()
    {
        ViewModel.IsMetadataBusy = true;
        try
        {
            while (NextToLookUp() is not null)
            {
                while (NextToLookUp() is { } item)
                {
                    item.IsLookedUp = true;
                    await LookUpWithinTimeAsync(item);
                }
                await DownloadChannelBannersAsync(LookupFolder());
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Looking up videos failed.", ex);
        }
        finally
        {
            ViewModel.IsMetadataBusy = false;
        }
    }

    /// <summary>Looks a video up, but gives up when it leaves the list or takes far too long, since builds wait for this.</summary>
    private async Task LookUpWithinTimeAsync(QueuedVideoItem item)
    {
        using var cancellation = new CancellationTokenSource(MaxLookupTime);
        var isDone = false;
        void StopIfRemoved(object? sender, NotifyCollectionChangedEventArgs e) => Dispatcher.UIThread.Post(() =>
        {
            // Checked afterwards, because sorting the list also takes videos out for a moment.
            if (!ViewModel.Queue.Contains(item) && !isDone)
                cancellation.Cancel();
        });
        ViewModel.Queue.CollectionChanged += StopIfRemoved;
        try
        {
            await LookUpAsync(item, expandPlaylists: true, cancellation.Token);
        }
        catch (Exception ex) when (cancellation.IsCancellationRequested)
        {
            AppLog.Warn($"Lookup stopped for {item.Url}: {ex.Message}");
            if (ViewModel.Queue.Contains(item))
            {
                item.ReadProblem = item.IsLocalFile ? null : "The site took too long to answer.";
                if (item.IsEstimating)
                    ViewModel.UseDefaultEstimate(item, "This took too long to read.", isProblem: true);
            }
        }
        finally
        {
            isDone = true;
            ViewModel.Queue.CollectionChanged -= StopIfRemoved;
        }
    }

    private string LookupFolder()
    {
        var folder = ViewModel.OutputFolder;
        return string.IsNullOrWhiteSpace(folder) ? Path.GetTempPath() : folder;
    }

    private async Task LookUpAsync(QueuedVideoItem item, bool expandPlaylists, CancellationToken cancellationToken = default)
    {
        try
        {
            if (item.IsLocalFile)
                await LookUpFileAsync(item, cancellationToken);
            else
                await LookUpLinkAsync(item, expandPlaylists, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            AppLog.Warn($"Lookup failed for {item.Url}: {ex.Message}");
            if (!item.IsLocalFile)
                item.ReadProblem = ex.Message;
            if (item.IsEstimating)
                ViewModel.UseDefaultEstimate(item, ex.Message, isProblem: true);
        }
    }

    private async Task LookUpFileAsync(QueuedVideoItem item, CancellationToken cancellationToken)
    {
        if (!File.Exists(item.SourcePath))
        {
            ViewModel.UseDefaultEstimate(item, "This file has been moved or deleted.", isProblem: true);
            return;
        }
        if (ExternalToolPathResolver.Resolve("ffmpeg", ViewModel.FfmpegToolPath).ResolvedPath is not { } ffmpeg)
        {
            item.WaitsForTool = true;
            ViewModel.UseDefaultEstimate(item, "ffmpeg is needed to read this file.", isProblem: true);
            return;
        }

        var runner = new ProcessExternalToolRunner(killOnCancel: true);
        if (await LocalVideoProbe.ProbeAsync(ffmpeg, item.SourcePath, runner, cancellationToken) is not { } info)
        {
            ViewModel.UseDefaultEstimate(item, "ffmpeg finds no video in this file.", isProblem: true);
            return;
        }

        // A picture that the user has put there or changed is used as it is.
        var madeFiles = new MadeFiles(LookupFolder());
        var thumbnail = ThumbnailPathFor(item);
        if (!File.Exists(thumbnail) || madeFiles.IsOwn(thumbnail))
        {
            thumbnail = await LocalVideoProbe.SaveThumbnailAsync(ffmpeg, item.SourcePath, info.Duration, thumbnail, runner, cancellationToken);
            if (thumbnail is not null)
                madeFiles.Record(thumbnail);
        }
        var seconds = Math.Max(1, (int)Math.Ceiling(info.Duration.TotalSeconds));
        ViewModel.ApplyMetadata(item, new YtDlpMetadata(null, null, seconds, null, null, info.AspectRatio), thumbnail);
    }

    private async Task LookUpLinkAsync(QueuedVideoItem item, bool expandPlaylists, CancellationToken cancellationToken)
    {
        if (ExternalToolPathResolver.Resolve("yt-dlp", ViewModel.YtDlpToolPath).ResolvedPath is not { } ytDlp)
        {
            if (item.IsEstimating)
            {
                item.WaitsForTool = true;
                ViewModel.UseDefaultEstimate(item, "yt-dlp is needed to read this link.", isProblem: true);
            }
            return;
        }

        var link = await _mediaPipelineService.ResolveLinkAsync(item.Url, ytDlp, LookupFolder(), cancellationToken);
        if (!ViewModel.Queue.Contains(item))
            return;

        if (link.Playlist is { } playlist)
        {
            if (!expandPlaylists || item.PlaylistDepth >= MaxPlaylistDepth)
            {
                item.IsUnopenedPlaylist = true;
                if (item.IsEstimating)
                    ViewModel.UseDefaultEstimate(item, "This link leads to a list of videos. Add the videos separately.", isProblem: true);
                return;
            }
            var added = ViewModel.ReplaceWithPlaylist(item, playlist);
            ViewModel.Notify($"Added {MainWindowViewModel.CountOf(added, "video")} from {playlist.Title}.");
            return;
        }

        if (link.Video is not { } metadata)
        {
            item.ReadProblem = Explain(link.Error);
            if (item.IsEstimating)
                ViewModel.UseDefaultEstimate(item, item.ReadProblem, isProblem: true);
            return;
        }
        item.IsUnopenedPlaylist = false;
        item.ReadProblem = null;

        string? thumbnail = null;
        if (!string.IsNullOrWhiteSpace(metadata.ThumbnailUrl) && !File.Exists(item.ThumbnailPath))
        {
            var (folder, path) = (LookupFolder(), ThumbnailPathFor(item));
            var existed = File.Exists(path);
            thumbnail = await ThumbnailDownloader.DownloadAsync(metadata.ThumbnailUrl, path, cancellationToken);
            if (thumbnail is not null && !existed)
                new MadeFiles(folder).Record(thumbnail);
        }
        ViewModel.ApplyMetadata(item, metadata, thumbnail);
        if (link.VideosOnPage > 1 && ViewModel.Queue.Contains(item))
            ViewModel.Notify($"That page has {link.VideosOnPage} videos. Only the first one, \"{item.Title}\", was added.");
    }

    /// <summary>Puts yt-dlp's error in a form that fits a list.</summary>
    internal static string Explain(string? error)
    {
        var text = Regex.Replace(error ?? string.Empty, @"^(Reason:\s*)?(ERROR:\s*)?(\[[^\]]+\]\s*([\w-]+:\s*)?)?", string.Empty).Trim();
        return text.Length == 0 ? "yt-dlp can't read this link."
            : text.Contains("logged-in", StringComparison.OrdinalIgnoreCase) || text.Contains("--cookies", StringComparison.Ordinal)
                ? "This site only gives this video to people who are signed in."
                : text;
    }

    private string ThumbnailPathFor(QueuedVideoItem item) =>
        Path.Combine(LookupFolder(), "thumbnails", $"{Path.GetFileNameWithoutExtension(item.TranscodedPath)}.jpg");

    private async Task EnsureThumbnailsDownloadedAsync(CancellationToken cancellationToken = default)
    {
        var missing = ViewModel.Queue.Where(static item => !File.Exists(item.ThumbnailPath)).ToList();
        if (missing.Count > 0)
            ViewModel.BuildStatus = "Getting pictures for the menus.";
        foreach (var item in missing)
            await LookUpAsync(item, expandPlaylists: false, cancellationToken);

        await DownloadChannelBannersAsync(LookupFolder(), cancellationToken);
    }

    /// <summary>Only YouTube channel pages offer a banner and an avatar this way.</summary>
    private static bool IsYouTubeChannel(string channelUrl) =>
        MainWindowViewModel.AsWebUrl(channelUrl) is { } url && MainWindowViewModel.SiteName(url) == "YouTube";
}
