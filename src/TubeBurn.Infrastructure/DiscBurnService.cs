using TubeBurn.Domain;
using System.Collections;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using TubeBurn.DvdAuthoring;

namespace TubeBurn.Infrastructure;

public enum DiscBurnOutcome
{
    Succeeded,
    Failed,
    Skipped,
}

public sealed record DiscBurnResult(
    DiscBurnOutcome Outcome,
    string Summary,
    string? CommandPreview = null);

public sealed class DiscBurnService
{
    private readonly IExternalToolRunner _toolRunner;

    public DiscBurnService(IExternalToolRunner? toolRunner = null)
    {
        _toolRunner = toolRunner ?? new ProcessExternalToolRunner();
    }

    public async Task<DiscBurnResult> BurnAsync(
        string workingDirectory,
        ProjectSettings settings,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(settings);

        if (string.Equals(Environment.GetEnvironmentVariable("TB_DISABLE_BURN"), "1", StringComparison.Ordinal))
        {
            return new DiscBurnResult(DiscBurnOutcome.Succeeded, "Burn execution disabled by TB_DISABLE_BURN=1 (test/development mode).");
        }

        var isoPath = Path.Combine(workingDirectory, "tubeburn.iso");
        var videoTsPath = Path.Combine(workingDirectory, "VIDEO_TS");
        var preferredDevice = string.IsNullOrWhiteSpace(settings.BurnDevice)
            ? Environment.GetEnvironmentVariable("TB_BURN_DEVICE")
            : settings.BurnDevice;
        var requestedSpeed = Math.Clamp(settings.WriteSpeed <= 0 ? 1 : settings.WriteSpeed, 1, 16);
        if (!File.Exists(isoPath))
        {
            if (!Directory.Exists(videoTsPath))
            {
                return new DiscBurnResult(DiscBurnOutcome.Failed, "Neither ISO nor VIDEO_TS authoring output exists; burn cannot start.");
            }
        }

        if (OperatingSystem.IsWindows())
        {
            if (settings.PreferredBurnBackend == BurnBackendKind.Spti)
            {
                return new DiscBurnResult(
                    DiscBurnOutcome.Failed,
                    "Native (SPTI) burn backend is not yet implemented. Select Native (IMAPI2) or External (ImgBurn).");
            }

            var preferImgBurn = settings.PreferredBurnBackend == BurnBackendKind.ImgBurn;
            var allowImgBurnFallback = preferImgBurn || string.Equals(
                Environment.GetEnvironmentVariable("TB_ENABLE_IMGBURN_FALLBACK"),
                "1",
                StringComparison.Ordinal);

            if (!File.Exists(isoPath))
            {
                try
                {
                    await Task.Run(() => DvdImageWriter.Write(workingDirectory, isoPath, cancellationToken), cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return new DiscBurnResult(DiscBurnOutcome.Failed, $"Could not create the disc image to burn: {ex.Message}");
                }
            }

            string? nativeFailureSummary = null;

            if (!preferImgBurn)
            {
                // Try once, and if it fails with a "not ready" style error, wait 10s
                // and auto-retry once before surfacing the failure to the user.
                var nativeBurnAttempt = await TryBurnWithImapiAsync(isoPath, preferredDevice, requestedSpeed, settings.MediaKind.IsBluray, cancellationToken);
                if (nativeBurnAttempt.Outcome == DiscBurnOutcome.Succeeded)
                {
                    return nativeBurnAttempt;
                }

                // Auto-retry once after a short delay — the drive often just needs
                // a moment to settle after initial disc insertion.
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                var retryAttempt = await TryBurnWithImapiAsync(isoPath, preferredDevice, requestedSpeed, settings.MediaKind.IsBluray, cancellationToken);
                if (retryAttempt.Outcome == DiscBurnOutcome.Succeeded)
                {
                    return retryAttempt;
                }

                nativeFailureSummary = $"Native {requestedSpeed}x: {nativeBurnAttempt.Summary} | Auto-retry: {retryAttempt.Summary}";
            }

            if (!allowImgBurnFallback)
            {
                return new DiscBurnResult(
                    DiscBurnOutcome.Failed,
                    $"Windows native burn failed. {nativeFailureSummary} ImgBurn fallback is disabled; set TB_ENABLE_IMGBURN_FALLBACK=1 only for emergency fallback.",
                    null);
            }

            var imgBurnResolution = ExternalToolPathResolver.Resolve("ImgBurn", settings.ImgBurnToolPath);
            var imgBurn = imgBurnResolution.ResolvedPath;
            var imgBurnContext = preferImgBurn ? "ImgBurn selected but" : $"Windows native burn failed. {nativeFailureSummary} ImgBurn failover";
            if (imgBurn is null)
            {
                return new DiscBurnResult(
                    DiscBurnOutcome.Failed,
                    $"{imgBurnContext} unavailable: {imgBurnResolution.Message}",
                    "ImgBurn /MODE WRITE /SRC <iso> /SPEED <Nx> /START");
            }

            var imgBurnArgs = new List<string>
            {
                "/MODE",
                "WRITE",
                "/SRC",
                isoPath,
                "/SPEED",
                $"{requestedSpeed}x",
                "/START",
                "/CLOSE",
                "SUCCESS",
            };

            var imgBurnCommandPreview = $"ImgBurn {string.Join(' ', imgBurnArgs)}";
            var imgBurnRun = await _toolRunner.RunAsync(imgBurn, imgBurnArgs, workingDirectory, cancellationToken);
            if (imgBurnRun.ExitCode == 0)
            {
                return new DiscBurnResult(
                    DiscBurnOutcome.Succeeded,
                    $"Disc burn completed through ImgBurn at {requestedSpeed}x.",
                    imgBurnCommandPreview);
            }

            return new DiscBurnResult(
                DiscBurnOutcome.Failed,
                $"{imgBurnContext}: ImgBurn {requestedSpeed}x failed (exit {imgBurnRun.ExitCode}).",
                imgBurnCommandPreview);
        }

        if (OperatingSystem.IsMacOS())
        {
            if (!File.Exists(isoPath))
            {
                return new DiscBurnResult(
                    DiscBurnOutcome.Failed,
                    "macOS burns from an ISO image, but no ISO exists. Complete ISO authoring before starting the burn.",
                    "drutil burn -speed <Nx> -verify -eject <iso>");
            }

            var drutilResolution = ExternalToolPathResolver.Resolve("drutil", null);
            var drutil = drutilResolution.ResolvedPath;
            if (drutil is null)
            {
                return new DiscBurnResult(
                    DiscBurnOutcome.Failed,
                    drutilResolution.Message,
                    "drutil burn -speed <Nx> -verify -eject <iso>");
            }

            var status = await _toolRunner.RunAsync(drutil, ["status"], workingDirectory, cancellationToken);
            if (CheckMacDisc(status.StandardOutput, settings.MediaKind.IsBluray, new FileInfo(isoPath).Length) is { } discProblem)
            {
                return new DiscBurnResult(DiscBurnOutcome.Failed, discProblem);
            }

            var macArgs = new List<string> { "burn", "-speed", requestedSpeed.ToString(), "-verify", "-eject", isoPath };

            var macPreview = $"drutil {string.Join(' ', macArgs)}";
            var macRun = await _toolRunner.RunAsync(drutil, macArgs, workingDirectory, cancellationToken);
            if (macRun.ExitCode == 0)
            {
                return new DiscBurnResult(DiscBurnOutcome.Succeeded, $"Disc burn completed through drutil at {requestedSpeed}x.", macPreview);
            }

            return new DiscBurnResult(
                DiscBurnOutcome.Failed,
                $"drutil {requestedSpeed}x failed (exit {macRun.ExitCode}).",
                macPreview);
        }

        var growisofsResolution = ExternalToolPathResolver.Resolve("growisofs", settings.GrowisofsToolPath);
        var growisofs = growisofsResolution.ResolvedPath;
        if (growisofs is null)
        {
            return new DiscBurnResult(
                DiscBurnOutcome.Failed,
                $"{growisofsResolution.Message} Browse to growisofs binary or install growisofs/cdrecord backend.",
                "growisofs -dvd-compat -Z <device>=<iso>");
        }

        var device = preferredDevice;
        if (string.IsNullOrWhiteSpace(device))
        {
            return new DiscBurnResult(
                DiscBurnOutcome.Failed,
                "No burn device configured. Choose one in Project Settings or set TB_BURN_DEVICE (example: /dev/dvd).",
                "growisofs -dvd-compat -Z <device>=<iso>");
        }

        var linuxArgs = new List<string>
        {
            "-dvd-compat",
            $"-speed={requestedSpeed}",
            "-Z",
            $"{device}={isoPath}",
        };

        var linuxPreview = $"growisofs {string.Join(' ', linuxArgs)}";
        var linuxRun = await _toolRunner.RunAsync(growisofs, linuxArgs, workingDirectory, cancellationToken);
        if (linuxRun.ExitCode == 0)
        {
            return new DiscBurnResult(DiscBurnOutcome.Succeeded, $"Disc burn completed through growisofs at {requestedSpeed}x.", linuxPreview);
        }

        return new DiscBurnResult(
            DiscBurnOutcome.Failed,
            $"growisofs {requestedSpeed}x failed (exit {linuxRun.ExitCode}).",
            linuxPreview);
    }

    private const uint StgmShareDenyWrite = 0x20; // combined with STGM_READ, which is 0

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateStreamOnFileEx(
        string path, uint mode, uint attributes, [MarshalAs(UnmanagedType.Bool)] bool create,
        IntPtr template, out IStream stream);

    [SupportedOSPlatform("windows")]
    private static DiscBurnResult TryBurnWithImapi(string isoPath, string? preferredDevice, int writeSpeed, bool isBluray, CancellationToken cancellationToken)
    {
            var discMasterType = Type.GetTypeFromProgID("IMAPI2.MsftDiscMaster2");
            var recorderType = Type.GetTypeFromProgID("IMAPI2.MsftDiscRecorder2");
            var dataWriterType = Type.GetTypeFromProgID("IMAPI2.MsftDiscFormat2Data");

            if (discMasterType is null || recorderType is null || dataWriterType is null)
            {
                return new DiscBurnResult(DiscBurnOutcome.Failed, "IMAPI2 components are unavailable on this system.");
            }

            dynamic discMaster = Activator.CreateInstance(discMasterType)
                ?? throw new InvalidOperationException("Failed to initialize IMAPI2 disc master.");
            if (!(bool)discMaster.IsSupportedEnvironment)
            {
                return new DiscBurnResult(DiscBurnOutcome.Failed, "IMAPI2 reports an unsupported burn environment.");
            }

            var recorderCount = (int)discMaster.Count;
            if (recorderCount == 0)
            {
                return new DiscBurnResult(DiscBurnOutcome.Failed, "No optical recorder detected for native burn.");
            }

            var normalizedPreferredDevice = NormalizeDeviceToken(preferredDevice);
            string? selectedRecorderId = null;
            string? selectedDevicePath = null;

            for (var index = 0; index < recorderCount; index++)
            {
                var candidateRecorderId = (string)discMaster[index];
                dynamic probeRecorder = Activator.CreateInstance(recorderType)
                    ?? throw new InvalidOperationException("Failed to initialize IMAPI2 recorder.");
                probeRecorder.InitializeDiscRecorder(candidateRecorderId);
                var volumePathNames = ReadVolumePathNames((object)probeRecorder).ToList();

                if (selectedRecorderId is null)
                {
                    selectedRecorderId = candidateRecorderId;
                    selectedDevicePath = volumePathNames.FirstOrDefault();
                }

                if (string.IsNullOrWhiteSpace(normalizedPreferredDevice))
                {
                    continue;
                }

                var matchedPath = volumePathNames.FirstOrDefault(path =>
                    string.Equals(NormalizeDeviceToken(path), normalizedPreferredDevice, StringComparison.OrdinalIgnoreCase));
                if (matchedPath is null)
                {
                    continue;
                }

                selectedRecorderId = candidateRecorderId;
                selectedDevicePath = matchedPath;
                break;
            }

            if (selectedRecorderId is null)
            {
                return new DiscBurnResult(DiscBurnOutcome.Failed, "No usable optical recorder detected for native burn.");
            }

            if (!string.IsNullOrWhiteSpace(normalizedPreferredDevice) && string.IsNullOrWhiteSpace(selectedDevicePath))
            {
                return new DiscBurnResult(
                    DiscBurnOutcome.Failed,
                    $"Selected burn drive '{preferredDevice}' is not available.",
                    null);
            }

            dynamic recorder = Activator.CreateInstance(recorderType)
                ?? throw new InvalidOperationException("Failed to initialize IMAPI2 recorder.");
            recorder.InitializeDiscRecorder(selectedRecorderId);

            // Increase the SCSI command timeout so that disc finalization (lead-out,
            // session close) does not abort prematurely.  The default is far too low
            // for DVD media.  ImgBurn uses similarly generous values.  1800 s (30 min)
            // covers even worst-case DVD-9 finalization at 1x.
            try { recorder.CommandTimeout = 1800; } catch { /* best-effort */ }

            // Suppress Media Change Notification so that Windows AutoPlay does not
            // detect the blank disc and launch ImgBurn (or any other default handler)
            // while we are mid-burn.  Re-enabled in the finally block.
            var mcnDisabled = false;
            try { recorder.DisableMcn(); mcnDisabled = true; } catch { /* best-effort */ }

            // Acquire exclusive access so Explorer, shell extensions, and antivirus
            // cannot probe the drive mid-burn (a common cause of command timeouts).
            var exclusiveAccess = false;
            try { recorder.AcquireExclusiveAccess(false, "TubeBurn"); exclusiveAccess = true; } catch { /* best-effort */ }

            object? comDataWriter = null;
            IStream? image = null;
            var writing = false;
            try
            {
                // Burn the finished image as is. Letting IMAPI build one from VIDEO_TS would reorder
                // the files, and the DVD's sector addresses would then point to the wrong places.
                Marshal.ThrowExceptionForHR(SHCreateStreamOnFileEx(
                    isoPath, StgmShareDenyWrite, 0, false, IntPtr.Zero, out image));

                dynamic dataWriter = Activator.CreateInstance(dataWriterType)
                    ?? throw new InvalidOperationException("Failed to initialize IMAPI2 data writer.");
                comDataWriter = dataWriter;
                dataWriter.Recorder = recorder;
                dataWriter.ClientName = "TubeBurn";
                dataWriter.ForceMediaToBeClosed = true;
                // Wait for the drive to become ready.  Slow drives may still be
                // spinning up, seeking, or reading the disc TOC when we reach this
                // point.  Poll IsCurrentMediaSupported with back-off so the initial
                // write commands don't hit a "device not ready" SCSI error.
                WaitForDriveReady(dataWriter, recorder, maxWaitSeconds: 90);

                var mediaSupport = TryDescribeCurrentMediaSupport(dataWriter, recorder);
                if (mediaSupport is not null)
                {
                    return new DiscBurnResult(DiscBurnOutcome.Failed, mediaSupport);
                }
                if (DescribeWrongDiscType((object)dataWriter, isBluray) is { } wrongDisc)
                {
                    return new DiscBurnResult(DiscBurnOutcome.Failed, wrongDisc);
                }
                TrySetImapiWriteSpeed(dataWriter, writeSpeed);

                // Last chance to stop: interrupting a write ruins the disc.
                cancellationToken.ThrowIfCancellationRequested();
                writing = true;
                dataWriter.Write(image);

                var selectedDeviceLabel = string.IsNullOrWhiteSpace(selectedDevicePath) ? "auto-selected drive" : selectedDevicePath;
                return new DiscBurnResult(
                    DiscBurnOutcome.Succeeded,
                    $"Disc burn completed through Windows IMAPI2 native path at {writeSpeed}x ({selectedDeviceLabel}).",
                    $"IMAPI2 native burn {writeSpeed}x ({selectedDeviceLabel})");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (COMException comEx)
            {
                // IMAPI's data writer refused the job (disc not blank, image too large, ...),
                // so nothing was written.
                if ((comEx.ErrorCode & 0xFFFFFF00) == 0xC0AA0400)
                    writing = false;

                // USB DVD drives commonly do a bus reset during finalization (lead-out /
                // session close), which IMAPI surfaces as a COMException even though the
                // burn completed successfully.  Wait for the drive to settle and check
                // if the disc is actually readable before declaring failure.
                // Without a write, a readable disc is only one that was already in the drive.
                var verifyResult = writing ? VerifyDiscAfterError(recorder) : null;
                if (verifyResult is not null)
                    return verifyResult;

                return new DiscBurnResult(DiscBurnOutcome.Failed, $"Windows native burn failed (COM {comEx.ErrorCode:X8}): {comEx.Message}");
            }
            catch (Exception ex)
            {
                // Without a write, a readable disc is only one that was already in the drive.
                var verifyResult = writing ? VerifyDiscAfterError(recorder) : null;
                if (verifyResult is not null)
                    return verifyResult;

                return new DiscBurnResult(DiscBurnOutcome.Failed, $"Windows native burn failed: {ex.Message}");
            }
            finally
            {
                // Release COM objects so the drive handle is freed and other
                // applications (VLC, Explorer) can access the disc immediately.
                if (comDataWriter is not null)
                    try { Marshal.ReleaseComObject(comDataWriter); } catch { }
                if (image is not null)
                    try { Marshal.ReleaseComObject(image); } catch { }
                if (exclusiveAccess)
                    try { recorder.ReleaseExclusiveAccess(); } catch { }
                if (mcnDisabled)
                    try { recorder.EnableMcn(); } catch { }
                try { Marshal.ReleaseComObject((object)recorder); } catch { }
            }
    }

    [SupportedOSPlatform("windows")]
    private static Task<DiscBurnResult> TryBurnWithImapiAsync(string isoPath, string? preferredDevice, int writeSpeed, bool isBluray, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<DiscBurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }

                var result = TryBurnWithImapi(isoPath, preferredDevice, writeSpeed, isBluray, cancellationToken);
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

    private static void TrySetImapiWriteSpeed(dynamic dataWriter, int writeSpeed)
    {
        if (writeSpeed <= 0)
        {
            return;
        }

        // Drives pick the fastest speed not above the request, so round up: 1x is 676.27 sectors per second.
        var sectorsPerSecond = (int)Math.Ceiling(writeSpeed * 1_385_000.0 / 2048);

        try
        {
            dataWriter.SetWriteSpeed(sectorsPerSecond, false);
        }
        catch
        {
            // The drive keeps its default speed.
        }
    }

    /// <summary>
    /// Ejects the disc tray for convenience after a successful burn. No reinsert wait.
    /// </summary>
    public static void EjectDrive(string? preferredDevice)
    {
        if (!OperatingSystem.IsWindows())
            return;

        EjectDriveWindows(preferredDevice);
    }

    [SupportedOSPlatform("windows")]
    private static void EjectDriveWindows(string? preferredDevice)
    {
        try
        {
            var recorderType = Type.GetTypeFromProgID("IMAPI2.MsftDiscRecorder2");
            var discMasterType = Type.GetTypeFromProgID("IMAPI2.MsftDiscMaster2");
            if (recorderType is null || discMasterType is null) return;

            dynamic discMaster = Activator.CreateInstance(discMasterType)!;
            var count = (int)discMaster.Count;
            if (count == 0) return;

            var normalizedPreferred = NormalizeDeviceToken(preferredDevice);
            string? recorderId = null;

            for (var i = 0; i < count; i++)
            {
                var candidateId = (string)discMaster[i];
                if (recorderId is null)
                    recorderId = candidateId;

                if (string.IsNullOrWhiteSpace(normalizedPreferred)) continue;

                dynamic probe = Activator.CreateInstance(recorderType)!;
                probe.InitializeDiscRecorder(candidateId);
                var paths = ReadVolumePathNames((object)probe).ToList();
                var match = paths.FirstOrDefault(p =>
                    string.Equals(NormalizeDeviceToken(p), normalizedPreferred, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    recorderId = candidateId;
                    try { Marshal.ReleaseComObject((object)probe); } catch { }
                    break;
                }
                try { Marshal.ReleaseComObject((object)probe); } catch { }
            }

            if (recorderId is null) return;

            dynamic recorder = Activator.CreateInstance(recorderType)!;
            recorder.InitializeDiscRecorder(recorderId);
            try { recorder.EjectMedia(); }
            finally { try { Marshal.ReleaseComObject((object)recorder); } catch { } }

            Marshal.ReleaseComObject((object)discMaster);
        }
        catch
        {
            // Best-effort eject — don't fail the workflow.
        }
    }

    [SupportedOSPlatform("windows")]
    private static void EjectAndWaitForReinsert(dynamic recorder, int maxWaitSeconds)
    {
        // Eject the tray so the drive fully resets its session state.
        try { recorder.EjectMedia(); } catch { return; /* if eject fails, skip the cycle */ }

        // Poll until media is detected again (user pushes the tray back in).
        // For spring-loaded/slot-load drives there's no CloseTray — the user
        // must physically close it.
        var elapsed = 0;
        while (elapsed < maxWaitSeconds)
        {
            Thread.Sleep(2000);
            elapsed += 2;
            try
            {
                // VolumePathNames is non-empty when the OS has re-mounted the media.
                var paths = ReadVolumePathNames((object)recorder).ToList();
                if (paths.Count > 0)
                    return;
            }
            catch
            {
                // Drive still resetting — keep waiting.
            }
        }
        // Timed out — proceed anyway; WaitForDriveReady will catch if still not ready.
    }

    [SupportedOSPlatform("windows")]
    private static void WaitForDriveReady(dynamic dataWriter, dynamic recorder, int maxWaitSeconds)
    {
        // Some drives (especially older/slower ones) need time after
        // InitializeDiscRecorder before the media is reported as ready.
        // Poll with increasing back-off: 1s, 2s, 3s, …
        var elapsed = 0;
        var interval = 1;
        while (elapsed < maxWaitSeconds)
        {
            try
            {
                bool ready = dataWriter.IsCurrentMediaSupported(recorder);
                if (ready)
                    return;
            }
            catch
            {
                // Drive may throw while still initialising — treat as not-ready.
            }

            Thread.Sleep(interval * 1000);
            elapsed += interval;
            interval = Math.Min(interval + 1, 5);
        }
        // Proceed anyway after timeout — the subsequent media-support check
        // will produce a clear error if the drive truly isn't ready.
    }

    /// <summary>
    /// After a burn error (typically a USB bus reset during finalization), wait for
    /// the drive to settle and check whether the disc was actually written successfully.
    /// Returns a Succeeded result if VIDEO_TS is found on the disc, or null if verification
    /// fails (caller should report the original error).
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static DiscBurnResult? VerifyDiscAfterError(dynamic recorder)
    {
        // Give the USB drive time to complete finalization and remount.
        // Poll for up to 60 seconds with increasing back-off.
        var elapsed = 0;
        var interval = 2;
        while (elapsed < 60)
        {
            Thread.Sleep(interval * 1000);
            elapsed += interval;
            interval = Math.Min(interval + 1, 5);

            try
            {
                var paths = ReadVolumePathNames((object)recorder).ToList();
                foreach (var mountPath in paths)
                {
                    var videoTsIfo = Path.Combine(mountPath, "VIDEO_TS", "VIDEO_TS.IFO");
                    if (!File.Exists(videoTsIfo))
                        continue;

                    // Actually read the file — Directory.Exists and File.Exists can
                    // succeed from cached metadata even when the disc data is unreadable
                    // (e.g. finalization was interrupted by a USB bus reset).
                    try
                    {
                        var ifoBytes = File.ReadAllBytes(videoTsIfo);
                        if (ifoBytes.Length < 2048)
                            continue; // IFO must be at least one DVD sector

                        return new DiscBurnResult(
                            DiscBurnOutcome.Succeeded,
                            "Burn completed (drive reset during finalization but disc verified OK).",
                            "IMAPI2 native burn (verified after bus reset)");
                    }
                    catch
                    {
                        // Data unreadable — disc is a coaster despite metadata being visible.
                        continue;
                    }
                }
            }
            catch
            {
                // Drive still resetting — keep polling.
            }
        }

        return null;
    }

    private static string? TryDescribeCurrentMediaSupport(dynamic dataWriter, dynamic recorder)
    {
        bool? isSupported = null;
        try
        {
            isSupported = dataWriter.IsCurrentMediaSupported(recorder);
        }
        catch
        {
            return null;
        }

        if (isSupported != false)
        {
            return null;
        }

        var mediaType = ReadDynamicValueAsString(recorder, "CurrentPhysicalMediaType");
        var mediaState = ReadDynamicValueAsString(recorder, "MediaHeuristicallyBlank");
        var supportedTypes = ReadSupportedMediaTypes(dataWriter);
        var mediaTypeText = string.IsNullOrWhiteSpace(mediaType) ? "unknown" : mediaType;
        var mediaStateText = string.IsNullOrWhiteSpace(mediaState) ? "unknown" : mediaState;
        var supportedTypesText = supportedTypes.Count == 0
            ? "unavailable"
            : string.Join(", ", supportedTypes);

        return $"Current disc media is not supported by the selected recorder. MediaType={mediaTypeText}, HeuristicallyBlank={mediaStateText}, SupportedMediaTypes={supportedTypesText}.";
    }

    private static string? DescribeWrongDiscType(dynamic dataWriter, bool isBluray)
    {
        // IMAPI_MEDIA_PHYSICAL_TYPE: 5 to 11 and 13 are recordable DVDs, 18 and 19 recordable Blu-rays.
        if (!int.TryParse(ReadDynamicValueAsString(dataWriter, "CurrentPhysicalMediaType"), out int type) || type == 0)
            return null;
        var matches = isBluray ? type is 18 or 19 : type is (>= 5 and <= 11) or 13;
        return matches ? null : WrongDiscMessage(isBluray, type is >= 17 and <= 19 ? "a Blu-ray disc" : "of another kind");
    }

    private static string WrongDiscMessage(bool isBluray, string found) =>
        $"This project needs a blank {(isBluray ? "Blu-ray disc (BD-R)" : "DVD")}, but the disc in the drive is {found}. Nothing was written.";

    /// <summary>
    /// Checks the disc described by "drutil status". Returns what is wrong with it, or null only if it
    /// is certainly a blank disc of the right kind.
    /// </summary>
    internal static string? CheckMacDisc(string drutilStatus, bool isBluray, long imageBytes)
    {
        var type = Regex.Match(drutilStatus, @"^\s*Type:\s*(.+?)(?:\s{2,}|\s*$)", RegexOptions.Multiline).Groups[1].Value;
        if (type.Length == 0)
            return "TubeBurn could not find a disc burner or read what is in it. Check that it is connected, then try again.";
        if (type.StartsWith("No Media", StringComparison.OrdinalIgnoreCase))
            return $"There is no disc in the drive. Insert a blank {(isBluray ? "Blu-ray disc (BD-R)" : "DVD")} and try again.";
        if (!type.StartsWith(isBluray ? "BD" : "DVD", StringComparison.OrdinalIgnoreCase))
            return WrongDiscMessage(isBluray, $"a {type}");

        // A rewritable disc can be "overwritable" while it holds data, so only "blank" counts.
        var writability = Regex.Match(drutilStatus, @"^\s*Writability:(.*)$", RegexOptions.Multiline);
        var isBlank = writability.Success
            ? writability.Groups[1].Value.Contains("blank")
            : Regex.IsMatch(drutilStatus, @"^\s*Space Used:.*?blocks:\s*0\s", RegexOptions.Multiline);
        if (!isBlank)
            return "The disc in the drive is not blank. Insert a blank one, or erase it first if it is rewritable. Nothing was written.";

        // "Space Free: 510:28:20 blocks: 2297888 / 4.71GB / 4.38GiB"; a block holds 2048 bytes.
        var free = Regex.Match(drutilStatus, @"^\s*Space Free:.*?blocks:\s*(\d+)", RegexOptions.Multiline);
        if (free.Success && long.TryParse(free.Groups[1].Value, out var blocks) && blocks > 0 && blocks * 2048 < imageBytes)
            return $"The disc is too small: it holds {blocks * 2048 / 1e9:0.0} GB and this project needs {imageBytes / 1e9:0.0} GB. Nothing was written.";
        return null;
    }

    private static IReadOnlyList<string> ReadSupportedMediaTypes(dynamic dataWriter)
    {
        var results = new List<string>();
        object? value;
        try
        {
            value = dataWriter.SupportedMediaTypes;
        }
        catch
        {
            return results;
        }

        if (value is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                if (item is not null)
                {
                    results.Add(item.ToString() ?? string.Empty);
                }
            }
        }

        return results.Where(static entry => !string.IsNullOrWhiteSpace(entry)).ToList();
    }

    private static string? ReadDynamicValueAsString(dynamic target, string memberName)
    {
        try
        {
            object? value = memberName switch
            {
                "CurrentPhysicalMediaType" => target.CurrentPhysicalMediaType,
                "MediaHeuristicallyBlank" => target.MediaHeuristicallyBlank,
                _ => null,
            };
            return value?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> ReadVolumePathNames(object recorder)
    {
        dynamic dynamicRecorder = recorder;
        object? rawVolumeNames;
        try
        {
            rawVolumeNames = dynamicRecorder.VolumePathNames;
        }
        catch
        {
            yield break;
        }

        if (rawVolumeNames is string singlePath && !string.IsNullOrWhiteSpace(singlePath))
        {
            yield return singlePath;
            yield break;
        }

        if (rawVolumeNames is not IEnumerable volumeNames)
        {
            yield break;
        }

        foreach (var path in volumeNames)
        {
            if (path is string volumePath && !string.IsNullOrWhiteSpace(volumePath))
            {
                yield return volumePath;
            }
        }
    }

    private static string NormalizeDeviceToken(string? device)
    {
        if (string.IsNullOrWhiteSpace(device))
        {
            return string.Empty;
        }

        return device.Trim().TrimEnd('\\', '/').ToUpperInvariant();
    }
}
