using TubeBurn.Domain;

namespace TubeBurn.DvdAuthoring;

/// <summary>
/// Reads the picture shape from an encoded video. Players may trust either the IFO or the video,
/// so the IFO has to repeat what the video says, not what the source looked like before encoding.
/// </summary>
public static class Mpeg2AspectReader
{
    private const int SearchBytes = 1 << 20;

    /// <summary>The shape the video declares, or <paramref name="fallback"/> if it declares none that DVD allows.</summary>
    public static DvdAspectRatio Read(string path, DvdAspectRatio fallback)
    {
        if (!File.Exists(path))
            return fallback;

        using var file = File.OpenRead(path);
        var buffer = new byte[Math.Min(SearchBytes, file.Length)];
        file.ReadExactly(buffer);

        // Sequence header: start code, 12-bit width, 12-bit height, 4-bit aspect ratio.
        var header = buffer.AsSpan().IndexOf(new byte[] { 0, 0, 1, 0xB3 });
        if (header < 0 || header + 7 >= buffer.Length)
            return fallback;
        return (buffer[header + 7] >> 4) switch
        {
            2 => DvdAspectRatio.Standard4x3,
            3 => DvdAspectRatio.Wide16x9,
            _ => fallback,
        };
    }

    /// <summary>The shape for a title set, which can only declare one: that of its first video.</summary>
    public static DvdAspectRatio ReadFirst(IEnumerable<VideoSource> videos) =>
        videos.FirstOrDefault() is { } first ? Read(first.TranscodedPath, first.AspectRatio) : DvdAspectRatio.Wide16x9;
}
