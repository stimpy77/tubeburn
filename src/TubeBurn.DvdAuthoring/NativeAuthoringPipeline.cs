using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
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
            tempVobPaths.Add(tempVobPath);
            nextStartSector += (int)(muxResult.FileSizeBytes / 2048);
        }

        await ConcatenateTitleVobs(tempVobPaths, videoTsDirectory, "VTS_01", cancellationToken);

        var channelAspect = request.Project.Videos.FirstOrDefault()?.AspectRatio ?? DvdAspectRatio.Wide16x9;
        var vtsIfo = DvdIfoWriter.WriteVtsIfo(standard, vobFileSizes, vobDurationsPts, allVobuSectorOffsets,
            aspectRatio: channelAspect);
        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VTS_01_0.IFO"), vtsIfo, cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VTS_01_0.BUP"), vtsIfo, cancellationToken);

        var vmgIfo = DvdIfoWriter.WriteVmgIfo(vobFileSizes.Count, standard, [vtsIfo]);
        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VIDEO_TS.IFO"), vmgIfo, cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(videoTsDirectory, "VIDEO_TS.BUP"), vmgIfo, cancellationToken);

        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "AUDIO_TS"));

        var isoPath = Path.Combine(request.WorkingDirectory, "tubeburn.iso");
        var isoError = await BuildIsoAsync(request.WorkingDirectory, isoPath, cancellationToken);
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
                tempVobPaths.Add(tempVobPath);
                nextStartSector += (int)(muxResult.FileSizeBytes / 2048);
            }

            await ConcatenateTitleVobs(tempVobPaths, videoTsDirectory, vtsTag, cancellationToken);

            // Write VTS IFO with menu support — aspect ratio from channel's videos
            var channelAspect = channel.Videos.FirstOrDefault()?.AspectRatio ?? DvdAspectRatio.Wide16x9;
            var vtsIfo = DvdIfoWriter.WriteVtsIfo(
                standard, vobFileSizes, vobDurationsPts, allVobuSectorOffsets,
                menuPages: videoMenuPages.Count > 0 ? videoMenuPages : null,
                menuVobSizeBytes: menuVobSize,
                endOfVideoAction: project.Settings.EndOfVideoAction,
                nextChapterAction: useChapters ? TitleEndBehavior.PlayNextVideo : TitleEndBehavior.GoToMenu,
                menuPageSectorOffsets: menuPageSectorOffsets.Count > 0 ? menuPageSectorOffsets : null,
                aspectRatio: channelAspect);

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
        var isoError = await BuildIsoAsync(request.WorkingDirectory, isoPath, cancellationToken);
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
    /// Concatenates per-video temp VOB files into proper DVD title VOBs.
    /// DVD spec: title VOBs are a single logical stream named VTS_xx_1.VOB through
    /// VTS_xx_9.VOB, split at 1 GiB boundaries. Max ~9 GiB of title data per VTS.
    /// </summary>
    private static async Task ConcatenateTitleVobs(
        List<string> tempVobPaths, string videoTsDirectory, string vtsTag,
        CancellationToken cancellationToken)
    {
        const long maxVobFileSize = 1_073_741_824; // 1 GiB per DVD spec
        const int maxVobFiles = 9; // VTS_xx_1.VOB through VTS_xx_9.VOB

        var vobFileNumber = 1;
        var currentPath = Path.Combine(videoTsDirectory, $"{vtsTag}_{vobFileNumber}.VOB");
        var currentStream = new FileStream(currentPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        long currentFileSize = 0;

        try
        {
            foreach (var tempPath in tempVobPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tempSize = new FileInfo(tempPath).Length;

                // Split to next VOB file if adding this video would exceed 1 GiB
                if (currentFileSize > 0 && currentFileSize + tempSize > maxVobFileSize)
                {
                    await currentStream.DisposeAsync();
                    vobFileNumber++;
                    if (vobFileNumber > maxVobFiles)
                        throw new InvalidOperationException(
                            $"Title VOB data exceeds DVD maximum (~{maxVobFiles} GiB). Reduce video count or bitrate.");
                    currentPath = Path.Combine(videoTsDirectory, $"{vtsTag}_{vobFileNumber}.VOB");
                    currentStream = new FileStream(currentPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    currentFileSize = 0;
                }

                {
                    await using var src = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await src.CopyToAsync(currentStream, cancellationToken);
                    currentFileSize += tempSize;
                }

                File.Delete(tempPath);
            }
        }
        finally
        {
            await currentStream.DisposeAsync();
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
    private static async Task<string?> BuildIsoAsync(string dvdRootDirectory, string isoPath, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var isoBuilt = await RunStaAsync(() => TryBuildIsoWithImapi(dvdRootDirectory, isoPath, cancellationToken), cancellationToken);
                if (isoBuilt)
                    return null;

                return "IMAPI2FS returned false (MsftFileSystemImage may be unavailable or VIDEO_TS is missing).";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"IMAPI2FS ISO creation failed: {ex.GetType().Name}: {ex.Message}";
            }
        }

        if (OperatingSystem.IsMacOS())
            return await BuildIsoWithMkisofsAsync(dvdRootDirectory, isoPath, cancellationToken);

        return "ISO creation requires IMAPI2FS on Windows or mkisofs on macOS.";
    }

    private static async Task<string?> BuildIsoWithMkisofsAsync(
        string dvdRootDirectory,
        string isoPath,
        CancellationToken cancellationToken)
    {
        var mkisofsPath = new[]
        {
            "/opt/homebrew/bin/mkisofs",
            "/usr/local/bin/mkisofs",
            "mkisofs",
        }.FirstOrDefault(File.Exists) ?? "mkisofs";
        var temporaryIsoPath = Path.Combine(Path.GetTempPath(), $"tubeburn-{Guid.NewGuid():N}.iso");

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = mkisofsPath,
                WorkingDirectory = dvdRootDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            var videoTsPath = Path.Combine(dvdRootDirectory, "VIDEO_TS");
            var audioTsPath = Path.Combine(dvdRootDirectory, "AUDIO_TS");
            if (!Directory.Exists(videoTsPath) || !Directory.Exists(audioTsPath))
                return "VIDEO_TS and AUDIO_TS are required before ISO creation.";

            // cdrtools' -dvd-video validation can loop on some valid native
            // layouts. Graft only the two DVD directories into a UDF ISO.
            startInfo.ArgumentList.Add("-udf");
            startInfo.ArgumentList.Add("-iso-level");
            startInfo.ArgumentList.Add("3");
            startInfo.ArgumentList.Add("-R");
            startInfo.ArgumentList.Add("-graft-points");
            startInfo.ArgumentList.Add("-o");
            startInfo.ArgumentList.Add(temporaryIsoPath);
            startInfo.ArgumentList.Add($"VIDEO_TS={videoTsPath}");
            startInfo.ArgumentList.Add($"AUDIO_TS={audioTsPath}");

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start '{mkisofsPath}'.");
            var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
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
        }
    }

    private static bool TryBuildIsoWithImapi(string workingDirectory, string isoPath, CancellationToken cancellationToken)
    {
        var imageType = Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage");
        if (imageType is null)
            return false;

        var videoTsPath = Path.Combine(workingDirectory, "VIDEO_TS");
        if (!Directory.Exists(videoTsPath))
            return false;

        object? comImage = null;
        object? comResult = null;
        try
        {
            dynamic image = Activator.CreateInstance(imageType)
                ?? throw new InvalidOperationException("Failed to create IMAPI2FS image instance.");
            comImage = image;
            image.FileSystemsToCreate = 5; // ISO9660 + UDF bridge for DVD-Video compatibility
            try { image.UDFRevision = 0x102; } catch { /* best-effort UDF 1.02 */ }
            image.VolumeName = "DVD_VIDEO";
            // Default FreeMediaBlocks is too small for DVD content. Set to DVD-9 capacity
            // (~8.5 GB / 2048 bytes per sector) so the image builder doesn't reject large VOBs.
            try { image.FreeMediaBlocks = 4_200_000; } catch { /* best-effort */ }

            // Explicit DVD-Video directory layout — only VIDEO_TS and AUDIO_TS.
            // AddTree with includeBaseDirectory=true creates the named subdirectory.
            dynamic root = image.Root;
            root.AddTree(videoTsPath, true);
            root.AddDirectory("AUDIO_TS");

            dynamic result = image.CreateResultImage();
            comResult = result;

            // COM interop may not satisfy 'is IStream' — cast explicitly.
            var stream = (IStream)result.ImageStream;
            CopyComStreamToFile(stream, isoPath, cancellationToken);
            return true;
        }
        finally
        {
            if (comResult is not null)
                try { Marshal.ReleaseComObject(comResult); } catch { }
            if (comImage is not null)
                try { Marshal.ReleaseComObject(comImage); } catch { }
        }
    }

    private static void CopyComStreamToFile(IStream stream, string outputPath, CancellationToken cancellationToken)
    {
        var tempPath = outputPath + ".tmp";
        var buffer = new byte[64 * 1024];
        var bytesReadPtr = IntPtr.Zero;

        try
        {
            bytesReadPtr = Marshal.AllocCoTaskMem(sizeof(int));

            using (var file = File.Create(tempPath))
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stream.Read(buffer, buffer.Length, bytesReadPtr);
                    var bytesRead = Marshal.ReadInt32(bytesReadPtr);
                    if (bytesRead <= 0)
                        break;

                    file.Write(buffer, 0, bytesRead);
                }
            }

            File.Move(tempPath, outputPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { }
            throw;
        }
        finally
        {
            if (bytesReadPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(bytesReadPtr);
        }
    }

    private static Task<T> RunStaAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }

                var result = action();
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }
}
