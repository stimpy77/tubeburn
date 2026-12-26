using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;

namespace TubeBurn.Infrastructure;

public sealed class AuthoringBackendSelector
{
    private readonly ExternalAuthoringBridge _externalBridge = new();

    public IDvdAuthoringBackend Select(ProjectSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.MediaKind.IsBluray)
            return new BlurayAuthoringBackend();

        if (settings.PreferExternalAuthoring)
            return _externalBridge;

        var pipeline = new NativeAuthoringPipeline();

        // Wire up menu background rendering if ffmpeg is available.
        var ffmpegResolution = ExternalToolPathResolver.Resolve("ffmpeg", settings.FfmpegToolPath);
        if (ffmpegResolution.IsAvailable && ffmpegResolution.ResolvedPath is { } ffmpegPath)
        {
            pipeline.MenuRenderer = (outputDir, page, standard, ct) =>
                SkiaMenuRenderer.RenderAsync(ffmpegPath, outputDir, page, standard, ct,
                    settings.FontFamily, settings.FontSize);
        }

        return pipeline;
    }
}
