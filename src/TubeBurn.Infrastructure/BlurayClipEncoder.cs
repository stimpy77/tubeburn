using System.Globalization;
using System.Text.RegularExpressions;
using TubeBurn.BlurayAuthoring;
using TubeBurn.Domain;

namespace TubeBurn.Infrastructure;

/// <summary>What the encoder needs to know about a video.</summary>
public sealed record SourceMediaInfo(double FrameRate, TimeSpan Duration, bool HasAudio, bool IsHdr = false);

/// <summary>
/// Makes the clips of a Blu-ray disc: ffmpeg encodes H.264 video and Dolby Digital audio, and tsMuxeR
/// joins them into the stream format and index that players require.
/// </summary>
public sealed partial class BlurayClipEncoder(string ffmpegPath, string tsMuxerPath, IExternalToolRunner? toolRunner = null)
{
    private const string InterlaceFilter = "interlace=scan=tff:lowpass=complex";
    /// <summary>Converts HDR, as phones record it, to the ordinary colors discs hold. Without it the picture looks washed out.</summary>
    internal const string HdrToSdr = "scale=out_transfer=bt709:out_primaries=bt709:out_color_matrix=bt709:out_range=tv,format=yuv420p";
    private const string Bt709 = "out_color_matrix=bt709:out_range=tv";
    // Data arrives this long before it is shown. The encoder's buffer must not hold more than that much
    // video, or a busy scene at the start would have to arrive faster than players can read.
    private const int LeadMilliseconds = 900;
    private const int MenuBitrateKbps = 20_000;
    private const int StillSeconds = 2;

    private readonly IExternalToolRunner _toolRunner = toolRunner ?? new ProcessExternalToolRunner(killOnCancel: true);

    /// <summary>A clip's information file is kept next to its stream file.</summary>
    public static BlurayClipFiles ClipAt(string streamPath) => new(streamPath, Path.ChangeExtension(streamPath, ".clpi"));

    /// <summary>
    /// Picks the one format for a disc. Blu-ray has no 1080-line format with 30 or 60 whole frames per
    /// second, but the interlaced format holds 60 half-frames, so it can carry every common frame rate.
    /// </summary>
    public static BlurayPictureFormat ChooseFormat(IEnumerable<SourceMediaInfo> sources, VideoStandard standard) =>
        sources.All(source => source.FrameRate is > 23.9 and < 24.1) ? BlurayPictureFormat.Progressive24
        : standard == VideoStandard.Pal ? BlurayPictureFormat.Interlaced50
        : BlurayPictureFormat.Interlaced60;

    public async Task<SourceMediaInfo> ProbeAsync(string sourcePath, string workingDirectory, CancellationToken cancellationToken)
    {
        // Without an output, ffmpeg describes the file and exits with an error.
        var result = await _toolRunner.RunAsync(ffmpegPath, ["-hide_banner", "-i", sourcePath], workingDirectory, cancellationToken);
        return ParseProbe(result.StandardError)
            ?? throw new InvalidDataException($"ffmpeg found no usable video in {Path.GetFileName(sourcePath)}.");
    }

    internal static bool IsHdr(string ffmpegOutput) => HdrPattern().IsMatch(ffmpegOutput);

    internal static SourceMediaInfo? ParseProbe(string ffmpegOutput)
    {
        var video = ffmpegOutput.Split('\n').FirstOrDefault(line => line.Contains(" Video: ") && !line.Contains("(attached pic)"));
        var duration = DurationPattern().Match(ffmpegOutput);
        if (video is null || !duration.Success)
            return null;
        var rate = FrameRatePattern().Match(video);
        if (!rate.Success)
            rate = BaseRatePattern().Match(video);
        return new SourceMediaInfo(
            rate.Success ? double.Parse(rate.Groups[1].Value, CultureInfo.InvariantCulture) : 0,
            TimeSpan.Parse(duration.Groups[1].Value, CultureInfo.InvariantCulture),
            ffmpegOutput.Split('\n').Any(line => line.Contains(" Audio: ")),
            IsHdr(ffmpegOutput));
    }

    /// <summary>Arguments that encode a video to <paramref name="videoPath"/> and <paramref name="audioPath"/>.</summary>
    internal static List<string> BuildVideoArguments(
        string sourcePath, SourceMediaInfo source, BlurayPictureFormat format, int bitrateKbps,
        bool blurFill, bool vignette, string videoPath, string audioPath)
    {
        var (frameRate, fieldRate) = RatesOf(format);
        var frames = double.Parse(frameRate.Split('/')[0], CultureInfo.InvariantCulture) / (frameRate.Contains('/') ? 1001 : 1);
        var progressive = format == BlurayPictureFormat.Progressive24 || Math.Abs(source.FrameRate - frames) < 0.1;
        var timing = progressive ? $"fps={frameRate}:start_time=0" : $"fps={fieldRate}:start_time=0,{InterlaceFilter}";

        const string fit = $"scale=1920:1080:force_original_aspect_ratio=decrease:force_divisible_by=2:{Bt709}";
        var input = source.IsHdr ? $"[0:v:0]{HdrToSdr}," : "[0:v:0]";
        var picture = blurFill
            ? $"{input}scale=trunc(iw*sar/2)*2:ih,setsar=1,split[bg][fg];" +
              $"[bg]scale=1920:1080:force_original_aspect_ratio=increase:{Bt709},crop=1920:1080,gblur=sigma=40{(vignette ? ",vignette=PI/4" : "")}[blurred];" +
              $"[fg]{fit}[scaled];[blurred][scaled]overlay=(W-w)/2:(H-h)/2"
            : $"{input}scale=trunc(iw*sar/2)*2:ih,setsar=1,{fit},pad=1920:1080:-1:-1";

        List<string> arguments = ["-y", "-progress", "pipe:1", "-nostats", "-i", sourcePath];
        if (!source.HasAudio)
            arguments.AddRange(["-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo"]);
        arguments.AddRange(["-filter_complex", $"{picture},setsar=1,{timing},format=yuv420p[v]", "-map", "[v]"]);
        arguments.AddRange(EncoderArguments(format, progressive, bitrateKbps, videoPath));

        // The clips hold no timing of their own, so the sound must start with the picture and last as long.
        arguments.AddRange([
            "-map", source.HasAudio ? "0:a:0" : "1:a:0", "-af", "aresample=48000:async=1:first_pts=0,apad",
            "-t", source.Duration.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-ac", "2", "-c:a", "ac3", "-b:a", "192k", "-f", "ac3", audioPath]);
        return arguments;
    }

    /// <summary>Makes a short clip of a picture, or of black when <paramref name="imagePath"/> is null.</summary>
    public async Task<BlurayClipFiles> EncodeStillAsync(
        string? imagePath, BlurayPictureFormat format, string outputPath, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(outputPath)!;
        var videoPath = Path.ChangeExtension(outputPath, ".264");
        var (frameRate, _) = RatesOf(format);
        List<string> arguments = imagePath is null
            ? ["-y", "-f", "lavfi", "-i", $"color=black:s=1920x1080:r={frameRate}"]
            : ["-y", "-loop", "1", "-framerate", frameRate, "-i", imagePath];
        arguments.AddRange(["-vf", $"scale={Bt709},format=yuv420p", "-t", $"{StillSeconds}"]);
        arguments.AddRange(EncoderArguments(format, isProgressive: true, MenuBitrateKbps, videoPath));

        await RunAsync(ffmpegPath, arguments, directory, cancellationToken);
        await MuxAsync(videoPath, null, format, outputPath, cancellationToken);
        File.Delete(videoPath);
        return ClipAt(outputPath);
    }

    /// <summary>Joins encoded video and audio into the clip at <paramref name="outputPath"/>.</summary>
    public async Task MuxAsync(
        string videoPath, string? audioPath, BlurayPictureFormat format, string outputPath, CancellationToken cancellationToken)
    {
        var folder = outputPath + ".mux";
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true); // left by an interrupted run
        Directory.CreateDirectory(folder);
        try
        {
            var rate = format switch
            {
                BlurayPictureFormat.Progressive24 => "23.976",
                BlurayPictureFormat.Interlaced50 => "25",
                _ => "29.97",
            };
            var instructions = $"MUXOPT --blu-ray --vbr --vbv-len={LeadMilliseconds}\nV_MPEG4/ISO/AVC, \"{videoPath}\", fps={rate}, insertSEI, contSPS\n";
            if (audioPath is not null)
                instructions += $"A_AC3, \"{audioPath}\", lang=eng\n";
            var instructionsPath = Path.Combine(folder, "clip.meta");
            await File.WriteAllTextAsync(instructionsPath, instructions, cancellationToken);

            var disc = Path.Combine(folder, "disc");
            await RunAsync(tsMuxerPath, [instructionsPath, disc], folder, cancellationToken);
            var clip = ClipAt(outputPath);
            File.Move(Path.Combine(disc, "BDMV", "CLIPINF", "00000.clpi"), clip.InfoPath, overwrite: true);
            File.Move(Path.Combine(disc, "BDMV", "STREAM", "00000.m2ts"), clip.StreamPath, overwrite: true);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private async Task RunAsync(string tool, IReadOnlyList<string> arguments, string directory, CancellationToken cancellationToken)
    {
        var result = await _toolRunner.RunAsync(tool, arguments, directory, cancellationToken);
        if (result.ExitCode == 0)
            return;
        var output = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        throw new InvalidOperationException(
            $"{Path.GetFileName(tool)} failed (exit {result.ExitCode}): {output.Trim().Split('\n').LastOrDefault()}");
    }

    private static (string FrameRate, string FieldRate) RatesOf(BlurayPictureFormat format) => format switch
    {
        BlurayPictureFormat.Progressive24 => ("24000/1001", ""),
        BlurayPictureFormat.Interlaced50 => ("25", "50"),
        _ => ("30000/1001", "60000/1001"),
    };

    private static List<string> EncoderArguments(BlurayPictureFormat format, bool isProgressive, int bitrateKbps, string outputPath)
    {
        // Players need a picture they can start from every second, and limits on bitrate and buffering.
        var (keyInterval, structure) = format switch
        {
            BlurayPictureFormat.Progressive24 => (24, ""),
            BlurayPictureFormat.Interlaced50 => (25, isProgressive ? ":fake-interlaced=1:pic-struct=1" : ":tff=1"),
            _ => (30, isProgressive ? ":fake-interlaced=1:pic-struct=1" : ":tff=1"),
        };
        List<string> arguments = ["-c:v", "libx264", "-preset", "medium", "-profile:v", "high", "-crf", "18"];
        if (!isProgressive)
            arguments.AddRange(["-flags", "+ildct+ilme"]);
        arguments.AddRange([
            "-x264-params",
            $"bluray-compat=1:level=4.1:vbv-maxrate={bitrateKbps}:vbv-bufsize={bitrateKbps * LeadMilliseconds / 1000}:slices=4:keyint={keyInterval}:min-keyint=1:" +
            $"open-gop=1:bframes=3:ref=4:aud=1:nal-hrd=vbr:colorprim=bt709:transfer=bt709:colormatrix=bt709{structure}",
            "-f", "h264", outputPath]);
        return arguments;
    }

    [GeneratedRegex(@" Video: .*(smpte2084|arib-std-b67)")]
    private static partial Regex HdrPattern();

    [GeneratedRegex(@"Duration: (\d+:\d+:\d+(?:\.\d+)?)")]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"([\d.]+) fps")]
    private static partial Regex FrameRatePattern();

    [GeneratedRegex(@"([\d.]+) tbr")]
    private static partial Regex BaseRatePattern();
}
