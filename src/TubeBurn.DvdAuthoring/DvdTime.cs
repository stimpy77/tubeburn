using TubeBurn.Domain;

namespace TubeBurn.DvdAuthoring;

/// <summary>
/// DVD playback-time encoding. DVD times are frame counts written as hh:mm:ss:ff, so an NTSC
/// "second" is 30 frames (90090 ticks), not 90000 (dvdauthor: buildtimeeven).
/// </summary>
internal static class DvdTime
{
    public static int TicksPerFrame(VideoStandard standard) => standard == VideoStandard.Ntsc ? 3003 : 3600;

    public static int TicksPerSecond(VideoStandard standard) => standard == VideoStandard.Ntsc ? 90090 : 90000;

    /// <summary>Writes 4 bytes: BCD hh, mm, ss, and ff with the frame-rate code in the top two bits.</summary>
    public static void WriteBcd(Span<byte> dest, long ticks, VideoStandard standard)
    {
        var fps = standard == VideoStandard.Ntsc ? 30 : 25;
        var rateCode = standard == VideoStandard.Ntsc ? 0xC0 : 0x40;
        var perFrame = TicksPerFrame(standard);
        var frames = (Math.Max(ticks, 0) + perFrame / 2) / perFrame;
        var seconds = frames / fps;

        dest[0] = Bcd((int)Math.Min(seconds / 3600, 99));
        dest[1] = Bcd((int)(seconds / 60 % 60));
        dest[2] = Bcd((int)(seconds % 60));
        dest[3] = (byte)(rateCode | Bcd((int)(frames % fps)));
    }

    private static byte Bcd(int value) => (byte)(((value / 10) << 4) | (value % 10));
}
