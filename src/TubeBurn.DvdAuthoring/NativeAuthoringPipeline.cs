using System.Diagnostics;
using System.Text.Json;
using TubeBurn.Domain;

namespace TubeBurn.DvdAuthoring;

public sealed record NativeAuthoringPlan(
    IfoSummary Ifo,
    IReadOnlyList<CompiledPgc> Pgcs,
    IReadOnlyList<VobSegmentPlan> VobSegments,
    IReadOnlyList<ChannelMenuLayout> Menus);

/// <summary>
/// Callback for rendering menu backgrounds. The pipeline calls this to generate
/// MPEG-2 still frames; the actual rendering lives in Infrastructure (MenuBackgroundRenderer).
/// </summary>
public delegate Task<string> MenuBackgroundRenderCallback(
    string outputDirectory, MenuPage page, VideoStandard standard, CancellationToken cancellationToken);

public sealed class NativeAuthoringPipeline : IDvdAuthoringBackend
{
    private const int MaxTitles = 99;

    private readonly DvdIfoSerializer _ifoSerializer = new();
    private readonly DvdPgcCompiler _pgcCompiler = new();
    private readonly DvdVobPlanner _vobPlanner = new();
    private readonly MenuHighlightPlanner _highlightPlanner = new();

    /// <summary>
    /// Optional callback for rendering menu backgrounds.
    /// When null, menus are skipped (backward-compatible auto-play behavior).
    /// </summary>
    public MenuBackgroundRenderCallback? MenuRenderer { get; set; }

    public AuthoringBackendKind Kind => AuthoringBackendKind.NativePort;

    public NativeAuthoringPlan CreatePlan(TubeBurnProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        return new NativeAuthoringPlan(
            _ifoSerializer.CreateSummary(project),
            _pgcCompiler.Compile(project),
            _vobPlanner.Plan(project),
            _highlightPlanner.BuildLayouts(project));
    }

    public async Task<AuthoringResult> AuthorAsync(DvdBuildRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var plan = CreatePlan(request.Project);
        Directory.CreateDirectory(request.WorkingDirectory);

        // Title and title set numbers are limited to 99 by the DVD format.
        if (request.Project.Videos.Count > MaxTitles || request.Project.Channels.Count > MaxTitles)
        {
            return new AuthoringResult(Kind, AuthoringResultStatus.Failed,
                $"A DVD can hold at most {MaxTitles} videos and {MaxTitles} channels; this project has " +
                $"{request.Project.Videos.Count} videos in {request.Project.Channels.Count} channels.", [], []);
        }

        var outputPath = Path.Combine(request.WorkingDirectory, "native-authoring-plan.json");
        var payload = JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(outputPath, payload, cancellationToken);

        var videoTsDirectory = Path.Combine(request.WorkingDirectory, "VIDEO_TS");
        Directory.CreateDirectory(videoTsDirectory);

        var standard = request.Project.Settings.Standard;
        var project = request.Project;

        if (MenuRenderer is not null)
        {
            return await AuthorWithMenusAsync(request, plan, videoTsDirectory, outputPath, cancellationToken);
        }

        return await AuthorAutoPlayAsync(request, plan, videoTsDirectory, outputPath, cancellationToken);
    }

    /// <summary>
    /// Original auto-play authoring flow (no menus).
    /// </summary>
    private async Task<AuthoringResult> AuthorAutoPlayAsync(
        DvdBuildRequest request, NativeAuthoringPlan plan,
        string videoTsDirectory, string planPath,
        CancellationToken cancellationToken)
    {
        var standard = request.Project.Settings.Standard;

        var vobFileSizes = new List<long>();
        var vobDurationsPts = new List<long>();
        var allVobuSectorOffsets = new List<IReadOnlyList<int>>();
        var allVobuStartPts = new List<IReadOnlyList<long>>();
        var tempVobPaths = new List<string>();
        var tempWorkDir = Path.Combine(request.WorkingDirectory, "vob-work");
        Directory.CreateDirectory(tempWorkDir);
        var nextStartSector = 0;

        for (var vi = 0; vi < request.Project.Videos.Count; vi++)
        {
            var video = request.Project.Videos[vi];
            if (!File.Exists(video.TranscodedPath))
            {
                return FailedResult($"Missing transcoded file: {video.TranscodedPath}", planPath, videoTsDirectory);
            }

            var tempVobPath = Path.Combine(tempWorkDir, $"VTS_01_title_{vi}.tmp");
            var muxResult = await DvdVobMuxer.MuxAsync(
                video.TranscodedPath, tempVobPath,
                vobId: vi + 1, cellId: 1, standard, cancellationToken,
                startSector: nextStartSector);
            vobFileSizes.Add(muxResult.FileSizeBytes);
            vobDurationsPts.Add(muxResult.DurationPts);
            allVobuSectorOffsets.Add(muxResult.VobuSectorOffsets);
            allVobuStartPts.Add(muxResult.VobuStartPts);
            tempVobPaths.Add(tempVobPath);
            nextStartSector += (int)(muxResult.FileSizeBytes / 2048);
        }

        await ConcatenateTitleVobs(tempVobPaths, videoTsDirectory, "VTS_01", cancellationToken);

        var channelAspect = Mpeg2AspectReader.ReadFirst(request.Project.Videos);
        var vtsIfo = DvdIfoWriter.WriteVtsIfo(standard, vobFileSizes, vobDurationsPts, allVobuSectorOffsets,
            aspectRatio: channelAspect, vobuStartPts: allVobuStartPts);
        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VTS_01_0.IFO"), vtsIfo, cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VTS_01_0.BUP"), vtsIfo, cancellationToken);

        var vmgIfo = DvdIfoWriter.WriteVmgIfo(vobFileSizes.Count, standard, [vtsIfo]);
        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VIDEO_TS.IFO"), vmgIfo, cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VIDEO_TS.BUP"), vmgIfo, cancellationToken);

        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "AUDIO_TS"));

        var isoPath = Path.Combine(request.WorkingDirectory, "tubeburn.iso");
        var isoError = await BuildIsoAsync(request.WorkingDirectory, isoPath, OperatingSystem.IsMacOS() ? FindMkisofs() : null, cancellationToken);
        var isoCreated = isoError is null;

        return new AuthoringResult(
            Kind,
            AuthoringResultStatus.Succeeded,
            isoCreated
                ? "Native authoring generated VIDEO_TS and ISO."
                : $"Native authoring generated VIDEO_TS. ISO skipped: {isoError}",
            isoCreated ? [planPath, videoTsDirectory, isoPath] : [planPath, videoTsDirectory],
            []);
    }

    /// <summary>
    /// Menu-enabled authoring flow.
    /// </summary>
    private async Task<AuthoringResult> AuthorWithMenusAsync(
        DvdBuildRequest request, NativeAuthoringPlan plan,
        string videoTsDirectory, string planPath,
        CancellationToken cancellationToken)
    {
        var standard = request.Project.Settings.Standard;
        var project = request.Project;
        var isMultiChannel = project.Channels.Count > 1;
        var menuWorkDir = Path.Combine(request.WorkingDirectory, "menu-work");
        Directory.CreateDirectory(menuWorkDir);

        var allVtsIfos = new List<byte[]>();
        var titlesPerVts = new List<int>();
        var chaptersPerTitle = new List<int>();
        // Multi-title topology: each video is its own PGC/title, JumpVtsTt button commands.
        // PlayNextVideo behavior is handled by LinkPGCN post-commands in WriteMultiTitlePgcs.
        // Multi-chapter topology (JumpVtsPtt) was tried and disabled — VLC doesn't activate it
        // from VTSM domain, and hardware compat issues remain (see commits b0bbf66, 340a801).
        var useChapters = false;

        // Process each channel as a separate VTS
        for (var ch = 0; ch < project.Channels.Count; ch++)
        {
            var channel = project.Channels[ch];
            var vtsNumber = ch + 1;
            var vtsTag = $"VTS_{vtsNumber:D2}";

            // Build video-select menu pages
            var videoMenuPages = _highlightPlanner.BuildVideoSelectPages(
                channel, vtsNumber, isMultiChannel: isMultiChannel,
                useChapterNavigation: useChapters);

            // Render menu backgrounds & build menu VOB for all pages
            long menuVobSize = 0;
            var menuPageSectorOffsets = new List<int>();
            if (videoMenuPages.Count > 0)
            {
                var menuVobPath = Path.Combine(videoTsDirectory, $"{vtsTag}_0.VOB");
                await using var menuVobStream = new FileStream(menuVobPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                foreach (var page in videoMenuPages)
                {
                    var pageSector = (int)(menuVobSize / 2048);
                    menuPageSectorOffsets.Add(pageSector);

                    var bgPath = await MenuRenderer!(menuWorkDir, page, standard, cancellationToken);
                    var spuPacket = BuildSpuPacket(page.Buttons, standard);

                    var tempVobPath = Path.Combine(menuWorkDir, $"{vtsTag}_menu_p{page.PageNumber}.vob");
                    var cellId = page.PageNumber; // 1-based cell within the single menu VOB
                    await MenuVobBuilder.BuildAsync(
                        bgPath, spuPacket, page.Buttons, standard, tempVobPath, cancellationToken,
                        navPackLbn: pageSector, cellId: cellId);

                    var tempData = await File.ReadAllBytesAsync(tempVobPath, cancellationToken);
                    await menuVobStream.WriteAsync(tempData, cancellationToken);
                    menuVobSize += tempData.Length;
                }
            }

            // Mux title VOBs into temp files, then concatenate into proper DVD VOBs.
            // DVD spec: title VOBs are a single logical stream split at 1 GiB into
            // VTS_xx_1.VOB through VTS_xx_9.VOB. One file per video breaks playback
            // because ISO builders order files alphabetically (10 before 2) and
            // libdvdread only opens files numbered 1-9.
            var vobFileSizes = new List<long>();
            var vobDurationsPts = new List<long>();
            var allVobuSectorOffsets = new List<IReadOnlyList<int>>();
            var allVobuStartPts = new List<IReadOnlyList<long>>();
            var tempVobPaths = new List<string>();
            var nextStartSector = 0;

            for (var vi = 0; vi < channel.Videos.Count; vi++)
            {
                var video = channel.Videos[vi];
                if (!File.Exists(video.TranscodedPath))
                {
                    return FailedResult($"Missing transcoded file: {video.TranscodedPath}", planPath, videoTsDirectory);
                }

                var tempVobPath = Path.Combine(menuWorkDir, $"{vtsTag}_title_{vi}.tmp");
                var muxResult = await DvdVobMuxer.MuxAsync(
                    video.TranscodedPath, tempVobPath,
                    vobId: vi + 1, cellId: 1, standard, cancellationToken,
                    startSector: nextStartSector);
                vobFileSizes.Add(muxResult.FileSizeBytes);
                vobDurationsPts.Add(muxResult.DurationPts);
                allVobuSectorOffsets.Add(muxResult.VobuSectorOffsets);
                allVobuStartPts.Add(muxResult.VobuStartPts);
                tempVobPaths.Add(tempVobPath);
                nextStartSector += (int)(muxResult.FileSizeBytes / 2048);
            }

            await ConcatenateTitleVobs(tempVobPaths, videoTsDirectory, vtsTag, cancellationToken);

            // Write VTS IFO with menu support — aspect ratio from channel's videos
            var channelAspect = Mpeg2AspectReader.ReadFirst(channel.Videos);
            var vtsIfo = DvdIfoWriter.WriteVtsIfo(
                standard, vobFileSizes, vobDurationsPts, allVobuSectorOffsets,
                menuPages: videoMenuPages.Count > 0 ? videoMenuPages : null,
                menuVobSizeBytes: menuVobSize,
                endOfVideoAction: project.Settings.EndOfVideoAction,
                nextChapterAction: project.Settings.NextChapterAction,
                separateTitles: !useChapters,
                menuPageSectorOffsets: menuPageSectorOffsets.Count > 0 ? menuPageSectorOffsets : null,
                aspectRatio: channelAspect,
                vobuStartPts: allVobuStartPts);

            await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, $"{vtsTag}_0.IFO"), vtsIfo, cancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, $"{vtsTag}_0.BUP"), vtsIfo, cancellationToken);

            allVtsIfos.Add(vtsIfo);

            if (useChapters)
            {
                // Multi-chapter: 1 title per VTS with N chapters
                titlesPerVts.Add(1);
                chaptersPerTitle.Add(channel.Videos.Count);
            }
            else
            {
                // Multi-title: N titles per VTS with 1 chapter each
                titlesPerVts.Add(channel.Videos.Count);
                for (var v = 0; v < channel.Videos.Count; v++)
                    chaptersPerTitle.Add(1);
            }
        }

        // Build VMG (Video Manager)
        int vmgMenuVobSectors = 0;
        IReadOnlyList<MenuPage>? channelSelectPages = null;
        var vmgPageSectorOffsets = new List<int>();

        if (isMultiChannel)
        {
            // Build channel-select menu (may be multiple pages when many channels)
            var channelPages = _highlightPlanner.BuildChannelSelectPages(project.Channels, project.Settings.MenuTitle);
            channelSelectPages = channelPages;

            var vmgMenuVobPath = Path.Combine(videoTsDirectory, "VIDEO_TS.VOB");
            long vmgMenuVobSize = 0;

            await using var vmgVobStream = new FileStream(vmgMenuVobPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            foreach (var page in channelPages)
            {
                var pageSector = (int)(vmgMenuVobSize / 2048);
                vmgPageSectorOffsets.Add(pageSector);

                var bgPath = await MenuRenderer!(menuWorkDir, page, standard, cancellationToken);
                var spuPacket = BuildSpuPacket(page.Buttons, standard);

                var tempVobPath = Path.Combine(menuWorkDir, $"VMG_menu_p{page.PageNumber}.vob");
                var cellId = page.PageNumber; // 1-based cell within the single VMGM VOB
                await MenuVobBuilder.BuildAsync(
                    bgPath, spuPacket, page.Buttons, standard, tempVobPath, cancellationToken,
                    navPackLbn: pageSector, cellId: cellId);

                var tempBytes = await File.ReadAllBytesAsync(tempVobPath, cancellationToken);
                await vmgVobStream.WriteAsync(tempBytes, cancellationToken);
                vmgMenuVobSize += tempBytes.Length;
            }

            vmgMenuVobSectors = (int)(vmgMenuVobSize / 2048);
        }

        // Each channel = 1 VTS; topology per VTS depends on NextChapterAction:
        // - PlayNextVideo: 1 title with N chapters
        // - GoToMenu: N titles with 1 chapter each
        var vmgTitleCount = titlesPerVts.Sum();
        var vmgIfo = DvdIfoWriter.WriteVmgIfo(
            vmgTitleCount, standard, allVtsIfos,
            vtsCount: project.Channels.Count,
            titlesPerVts: titlesPerVts,
            menuPages: channelSelectPages,
            menuVobSectors: vmgMenuVobSectors,
            hasVtsmMenus: true,
            chaptersPerTitle: chaptersPerTitle,
            menuPageSectorOffsets: vmgPageSectorOffsets.Count > 0 ? vmgPageSectorOffsets : null);

        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VIDEO_TS.IFO"), vmgIfo, cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VIDEO_TS.BUP"), vmgIfo, cancellationToken);

        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "AUDIO_TS"));

        var isoPath = Path.Combine(request.WorkingDirectory, "tubeburn.iso");
        var isoError = await BuildIsoAsync(request.WorkingDirectory, isoPath, OperatingSystem.IsMacOS() ? FindMkisofs() : null, cancellationToken);
        var isoCreated = isoError is null;

        return new AuthoringResult(
            Kind,
            AuthoringResultStatus.Succeeded,
            isoCreated
                ? "Native authoring with menus generated VIDEO_TS and ISO."
                : $"Native authoring with menus generated VIDEO_TS. ISO skipped: {isoError}",
            isoCreated ? [planPath, videoTsDirectory, isoPath] : [planPath, videoTsDirectory],
            []);
    }

    /// <summary>
    /// Joins per-video temp VOBs into the title VOBs. DVD-Video treats these as one continuous
    /// stream stored in VTS_xx_1.VOB to VTS_xx_9.VOB, each just under 1 GiB. A video may continue
    /// from one file into the next, so files are always filled before moving on.
    /// </summary>
    internal static async Task ConcatenateTitleVobs(
        IReadOnlyList<string> tempVobPaths, string videoTsDirectory, string vtsTag,
        CancellationToken cancellationToken, long maxVobFileSize = 524_272L * 2048) // dvdauthor's limit
    {
        const int maxVobFiles = 9; // VTS_xx_1.VOB through VTS_xx_9.VOB

        var vobFileNumber = 0;
        long remaining = 0;
        FileStream? output = null;
        var buffer = new byte[1 << 20];

        try
        {
            OpenNext();
            foreach (var tempPath in tempVobPaths)
            {
                await using (var source = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
                {
                    while (true)
                    {
                        var read = await source.ReadAsync(buffer, cancellationToken);
                        if (read == 0)
                            break;

                        for (var written = 0; written < read;)
                        {
                            if (remaining == 0)
                            {
                                await output!.DisposeAsync();
                                OpenNext();
                            }
                            var count = (int)Math.Min(read - written, remaining);
                            await output!.WriteAsync(buffer.AsMemory(written, count), cancellationToken);
                            written += count;
                            remaining -= count;
                        }
                    }
                }

                File.Delete(tempPath);
            }
        }
        finally
        {
            if (output is not null)
                await output.DisposeAsync();
        }

        void OpenNext()
        {
            if (++vobFileNumber > maxVobFiles)
                throw new InvalidOperationException(
                    $"Title VOB data exceeds DVD maximum (~{maxVobFiles} GiB). Reduce video count or bitrate.");
            output = new FileStream(
                Path.Combine(videoTsDirectory, $"{vtsTag}_{vobFileNumber}.VOB"),
                FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            remaining = maxVobFileSize;
        }
    }

    private AuthoringResult FailedResult(string message, string planPath, string videoTsDir)
    {
        return new AuthoringResult(
            Kind,
            AuthoringResultStatus.Failed,
            message,
            [planPath, videoTsDir],
            []);
    }

    private static byte[] BuildSpuPacket(IReadOnlyList<MenuButton> buttons, VideoStandard standard)
    {
        var highlightBitmap = MenuButtonHighlightRenderer.Render(buttons, standard);
        var width = MenuButtonHighlightRenderer.GetWidth();
        var height = MenuButtonHighlightRenderer.GetHeight(standard);
        return SubpictureEncoder.Encode(
            highlightBitmap, width, height, 0, 0,
            [0, 1, 0, 0], // CLUT indices: pixel 1 → white (border)
            [0, 0, 0, 0]); // Initially transparent; BTN_COLI overrides for selected button
    }

    /// <summary>
    /// Attempts to build an ISO. Returns null on success, or an error message on failure.
    /// Authoring is still considered successful without an ISO — native burn uses VIDEO_TS directly.
    /// </summary>
    internal static async Task<string?> BuildIsoAsync(string dvdRootDirectory, string isoPath, string? mkisofs, CancellationToken cancellationToken)
    {
        // An image of an earlier build must not survive, since burning uses whatever is there.
        // If it cannot be deleted, let the build fail.
        File.Delete(isoPath);
        string? mkisofsError = null;

        try
        {
            // Without mkisofs, or when it fails, TubeBurn's own writer takes over.
            if (mkisofs is not null)
            {
                mkisofsError = await BuildIsoWithMkisofsAsync(mkisofs, dvdRootDirectory, isoPath, cancellationToken);
                if (mkisofsError is null)
                    return null;
            }

            await Task.Run(() => DvdImageWriter.Write(dvdRootDirectory, isoPath, cancellationToken), cancellationToken);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"{mkisofsError}\nISO creation failed: {ex.GetType().Name}: {ex.Message}".TrimStart();
        }
    }

    private static string? FindMkisofs() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Prepend("/usr/local/bin").Prepend("/opt/homebrew/bin")
        .Select(static folder => Path.Combine(folder, "mkisofs"))
        .FirstOrDefault(File.Exists);

    private static async Task<string?> BuildIsoWithMkisofsAsync(
        string mkisofsPath,
        string dvdRootDirectory,
        string isoPath,
        CancellationToken cancellationToken)
    {
        var videoTsPath = Path.GetFullPath(Path.Combine(dvdRootDirectory, "VIDEO_TS"));
        var audioTsPath = Path.GetFullPath(Path.Combine(dvdRootDirectory, "AUDIO_TS"));
        if (!Directory.Exists(videoTsPath) || !Directory.Exists(audioTsPath))
            return "VIDEO_TS and AUDIO_TS are required before ISO creation.";

        var stagingDirectory = Path.Combine(Path.GetTempPath(), $"tubeburn-{Guid.NewGuid():N}");
        var temporaryIsoPath = stagingDirectory + ".iso";

        try
        {
            // -dvd-video places the files in the order, and at the sectors, that the IFOs promise.
            // It needs a root holding only the DVD directories, so link just those two.
            Directory.CreateDirectory(stagingDirectory);
            Directory.CreateSymbolicLink(Path.Combine(stagingDirectory, "VIDEO_TS"), videoTsPath);
            Directory.CreateSymbolicLink(Path.Combine(stagingDirectory, "AUDIO_TS"), audioTsPath);

            var startInfo = new ProcessStartInfo
            {
                FileName = mkisofsPath,
                WorkingDirectory = dvdRootDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var argument in new[] { "-f", "-dvd-video", "-udf", "-o", temporaryIsoPath, stagingDirectory })
                startInfo.ArgumentList.Add(argument);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start '{mkisofsPath}'.");
            var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                throw;
            }
            _ = await standardOutput;
            var error = await standardError;

            if (process.ExitCode != 0 || !File.Exists(temporaryIsoPath))
                return $"mkisofs failed with exit code {process.ExitCode}: {error.Trim()}";

            File.Move(temporaryIsoPath, isoPath, overwrite: true);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"mkisofs ISO creation failed: {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            if (File.Exists(temporaryIsoPath))
                File.Delete(temporaryIsoPath);
            if (Directory.Exists(stagingDirectory))
                Directory.Delete(stagingDirectory, recursive: true); // removes the links, not their targets
        }
    }
}
