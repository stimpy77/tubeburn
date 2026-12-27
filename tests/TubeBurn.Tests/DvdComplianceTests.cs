using System.Buffers.Binary;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;

namespace TubeBurn.Tests;

/// <summary>
/// Checks fields that software players mostly ignore but standalone players rely on.
/// Expected layouts come from dvdauthor and libdvdread.
/// </summary>
public sealed class DvdComplianceTests : IDisposable
{
    private const int Sector = 2048;
    private readonly string _dir = Directory.CreateTempSubdirectory("tubeburn-dvd-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "media", "test-video-1.mpg");

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));

    private static VideoSource Video(int i) => new($"u{i}", $"V{i}", "", TimeSpan.FromSeconds(1), "", "");

    [Fact]
    public async Task Muxer_does_not_alter_audio_that_looks_like_a_nav_marker()
    {
        var source = await File.ReadAllBytesAsync(Fixture);
        byte[] marker = [0, 0, 1, 0xBF];
        var audioPack = Enumerable.Range(0, source.Length / Sector)
            .First(i => source[i * Sector + 14 + 3] == 0xBD) * Sector;
        marker.CopyTo(source, audioPack + 1000);
        var input = Path.Combine(_dir, "in.mpg");
        await File.WriteAllBytesAsync(input, source);

        var output = Path.Combine(_dir, "out.vob");
        await DvdVobMuxer.MuxAsync(input, output, 1, 1, VideoStandard.Ntsc, CancellationToken.None);

        // NAV packs are replaced one for one, so everything else must be unchanged.
        var result = await File.ReadAllBytesAsync(output);
        Assert.Equal(source.Length, result.Length);
        Assert.Equal(source.AsSpan(audioPack, Sector), result.AsSpan(audioPack, Sector));
    }

    [Fact]
    public async Task Muxer_nav_packs_use_picture_times_and_point_to_audio()
    {
        var output = Path.Combine(_dir, "out.vob");
        var mux = await DvdVobMuxer.MuxAsync(Fixture, output, 1, 1, VideoStandard.Ntsc, CancellationToken.None);
        var vob = await File.ReadAllBytesAsync(output);

        Assert.Equal(mux.VobuCount, mux.VobuStartPts.Count);
        for (var i = 0; i < mux.VobuCount; i++)
        {
            var nav = mux.VobuSectorOffsets[i] * Sector;
            var scr = U32(vob, nav + 0x407);
            Assert.True(U32(vob, nav + 0x39) > scr, "pictures are shown after they are read");
            if (i > 0)
                Assert.Equal(U32(vob, mux.VobuSectorOffsets[i - 1] * Sector + 0x3D), U32(vob, nav + 0x39));

            var audio = U16(vob, nav + 0x599);
            Assert.NotEqual(0x3FFF, audio);
            var target = mux.VobuSectorOffsets[i] + ((audio & 0x8000) != 0 ? -(audio & 0x7FFF) : audio);
            Assert.Equal(0xBD, vob[target * Sector + 14 + 3]);
        }

        // No jump target exists before the start or after the end.
        Assert.Equal(0x3FFFFFFFu, U32(vob, 0x549) & 0x3FFFFFFF);
        Assert.Equal(0x3FFFFFFFu, U32(vob, 0x4F5) & 0x3FFFFFFF);
    }

    [Theory]
    [InlineData(VideoStandard.Ntsc, DvdAspectRatio.Wide16x9, 0x4C00)]
    [InlineData(VideoStandard.Pal, DvdAspectRatio.Wide16x9, 0x5C00)]
    [InlineData(VideoStandard.Ntsc, DvdAspectRatio.Standard4x3, 0x4300)]
    [InlineData(VideoStandard.Pal, DvdAspectRatio.Standard4x3, 0x5300)]
    public void VtsIfo_declares_aspect_ratio(VideoStandard standard, DvdAspectRatio aspect, int expected)
    {
        var ifo = DvdIfoWriter.WriteVtsIfo(standard, [204_800L], aspectRatio: aspect);
        Assert.Equal(expected, U16(ifo, 0x200));
        Assert.Equal(0u, U32(ifo, 0x22)); // title set category: unspecified
    }

    [Theory]
    [InlineData(2, DvdAspectRatio.Wide16x9, 0x4300, "4:3")]
    [InlineData(3, DvdAspectRatio.Standard4x3, 0x4C00, "16:9")] // a 4:3 source widened with blurred sides
    public async Task Disc_declares_the_shape_of_the_encoded_video(int code, DvdAspectRatio source, int expected, string expectedName)
    {
        Directory.CreateDirectory(_dir);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "media", "test-video-1.mpg"));
        for (var i = 0; i + 7 < bytes.Length; i++)
        {
            if (bytes.AsSpan(i, 4).SequenceEqual(new byte[] { 0, 0, 1, 0xB3 }))
                bytes[i + 7] = (byte)(code << 4 | bytes[i + 7] & 0x0F);
        }
        var path = Path.Combine(_dir, "video.mpg");
        await File.WriteAllBytesAsync(path, bytes);
        var project = new TubeBurnProject("P", new ProjectSettings(VideoStandard.Ntsc, DiscMediaKind.Dvd5, 8, _dir),
            [new ChannelProject("C", "", "", [new VideoSource("", "V", "", TimeSpan.FromSeconds(2), path, path, AspectRatio: source)])]);

        await new NativeAuthoringPipeline().AuthorAsync(new DvdBuildRequest(project, _dir), CancellationToken.None);
        var ifo = await File.ReadAllBytesAsync(Directory.GetFiles(_dir, "VTS_01_0.IFO", SearchOption.AllDirectories).Single());
        Assert.Equal(expected, U16(ifo, 0x200));

        var xml = await File.ReadAllTextAsync(new TubeBurn.Infrastructure.DvdauthorProjectFileWriter().Write(project, Path.Combine(_dir, "x")));
        Assert.Contains($"aspect=\"{expectedName}\"", xml);
    }

    [Fact]
    public void Menu_ifo_enables_highlights_and_lists_menu_cells()
    {
        var pages = new MenuHighlightPlanner().BuildVideoSelectPages(
            new ChannelProject("C", "", "", Enumerable.Range(1, 8).Select(Video).ToList()), 1);
        Assert.Equal(2, pages.Count);
        var ifo = DvdIfoWriter.WriteVtsIfo(VideoStandard.Ntsc, Enumerable.Repeat(204_800L, 8).ToList(),
            menuPages: pages, menuVobSizeBytes: 30 * Sector, menuPageSectorOffsets: [0, 12]);

        var unit = (int)U32(ifo, 0xD0) * Sector + 16;
        for (var page = 0; page < 2; page++)
        {
            var pgc = unit + (int)U32(ifo, unit + 8 + page * 8 + 4);
            Assert.Equal(0x80000000u, U32(ifo, pgc + 0x1C)); // subpicture stream 0
            Assert.Equal(0u, U32(ifo, pgc + 0x14));          // not an audio stream
        }

        var cells = (int)U32(ifo, 0xD8) * Sector;
        Assert.Equal((0u, 11u), (U32(ifo, cells + 12), U32(ifo, cells + 16)));
        Assert.Equal((12u, 29u), (U32(ifo, cells + 24), U32(ifo, cells + 28)));

        var map = (int)U32(ifo, 0xDC) * Sector;
        Assert.Equal((11u, 0u, 12u), (U32(ifo, map), U32(ifo, map + 4), U32(ifo, map + 8)));
    }

    [Fact]
    public void Title_table_locates_each_title_set_without_parental_limits()
    {
        var first = DvdIfoWriter.WriteVtsIfo(VideoStandard.Ntsc, [204_800L]);
        var second = DvdIfoWriter.WriteVtsIfo(VideoStandard.Ntsc, [409_600L]);
        var vmg = DvdIfoWriter.WriteVmgIfo(2, VideoStandard.Ntsc, [first, second], vtsCount: 2, titlesPerVts: [1, 1]);

        var managerSectors = U32(vmg, 0x0C) + 1;
        Assert.Equal(managerSectors, U32(vmg, Sector + 8 + 8));
        Assert.Equal(managerSectors + U32(first, 0x0C) + 1, U32(vmg, Sector + 8 + 12 + 8));
        Assert.Equal(0, U16(vmg, Sector + 8 + 4));
        Assert.Equal(0, U16(vmg, Sector + 8 + 12 + 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Time_map_finds_the_vobu_for_each_second(bool singleTitle)
    {
        // Two videos of 5 s and 3 s, with a VOBU every half second.
        const int second = 90090;
        List<long> durations = [5 * second, 3 * second];
        List<IReadOnlyList<long>> starts = [Halves(10), Halves(6)];
        List<IReadOnlyList<int>> sectors =
            [Enumerable.Range(0, 10).Select(i => i * 10).ToList(), Enumerable.Range(0, 6).Select(i => 100 + i * 10).ToList()];
        var pages = new MenuHighlightPlanner().BuildVideoSelectPages(new ChannelProject("C", "", "", [Video(1), Video(2)]), 1);

        var ifo = DvdIfoWriter.WriteVtsIfo(VideoStandard.Ntsc, [204_800L, 122_880L], durations, sectors,
            menuPages: singleTitle ? pages : null, vobuStartPts: starts);

        var table = (int)U32(ifo, 0xD4) * Sector;
        const uint lastInCell = 0x80000000;
        uint[][] expected = singleTitle
            ? [[20, 40, 60, 80 | lastInCell, 100, 120, 140 | lastInCell]]
            : [[20, 40, 60, 80 | lastInCell], [120, 140 | lastInCell]];
        Assert.Equal(expected.Length, U16(ifo, table));
        for (var pgc = 0; pgc < expected.Length; pgc++)
        {
            var map = table + (int)U32(ifo, table + 8 + pgc * 4);
            Assert.Equal(1, ifo[map]); // seconds per entry
            Assert.Equal(expected[pgc], Enumerable.Range(0, U16(ifo, map + 2)).Select(i => U32(ifo, map + 4 + i * 4)));
        }

        static List<long> Halves(int count) => Enumerable.Range(0, count).Select(i => i * (long)second / 2).ToList();
    }

    [Fact]
    public void Time_map_for_a_long_title_stays_within_the_entry_limit()
    {
        const long duration = 3 * 3600 * 90090L;
        var starts = Enumerable.Range(0, 3 * 3600).Select(i => i * 90090L).ToList();
        var sectors = Enumerable.Range(0, 3 * 3600).ToList();
        var ifo = DvdIfoWriter.WriteVtsIfo(VideoStandard.Ntsc, [3 * 3600 * 2048L], [duration], [sectors], vobuStartPts: [starts]);

        var table = (int)U32(ifo, 0xD4) * Sector;
        var map = table + (int)U32(ifo, table + 8);
        Assert.Equal(6, ifo[map]);
        Assert.Equal(10799 / 6, U16(ifo, map + 2));
        Assert.Equal(600u, U32(ifo, map + 4 + 99 * 4));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2012)]
    [InlineData(2013)] // smallest padding packet no longer fits
    [InlineData(2018)]
    [InlineData(2019)] // exactly fills the first pack
    [InlineData(2020)]
    [InlineData(4043)] // exactly fills two packs
    [InlineData(9001)]
    public void Subpicture_is_split_into_complete_packs(int size)
    {
        var spu = Enumerable.Range(0, size).Select(i => (byte)(i * 7)).ToArray();
        var packs = MenuVobBuilder.BuildSubpicturePacks(spu, 12345);

        Assert.Equal(0, packs.Length % Sector);
        var joined = new List<byte>();
        for (var start = 0; start < packs.Length; start += Sector)
        {
            var pack = packs.AsSpan(start, Sector);
            Assert.True(MpegPack.IsPack(pack));
            var position = MpegPack.FirstPes(pack);
            while (MpegPack.TryReadPes(pack, ref position, out var pes))
            {
                if (pes.StreamId != MpegPack.PrivateStream1)
                    continue;
                Assert.Equal(start == 0 ? 12345 : null, pes.Pts);
                Assert.Equal(0x20, pack[pes.PayloadStart]);
                joined.AddRange(pack[(pes.PayloadStart + 1)..pes.PayloadEnd]);
            }
            Assert.Equal(Sector, position); // packets fill the pack exactly
        }
        Assert.Equal(spu, joined);
    }

    [Theory]
    [InlineData(VideoStandard.Ntsc, 79)]
    [InlineData(VideoStandard.Pal, 120)]
    public void Highlight_border_lines_up_with_the_squeezed_menu_picture(VideoStandard standard, int left)
    {
        var button = new MenuButton("b", 20, 70, 680, 46, "B", new ButtonNavigation(1, 1, 1, 1),
            new DvdButtonCommand(DvdButtonCommandKind.JumpVtsTt, 1));
        var row = MenuButtonHighlightRenderer.Render([button], standard).AsSpan(90 * 720, 720).ToArray();
        Assert.Equal(left, Array.IndexOf(row, (byte)1));
        Assert.InRange(Array.LastIndexOf(row, (byte)1), 720 - left - 3, 720 - left);
    }

    [Fact]
    public async Task Title_vobs_are_filled_before_starting_the_next_file()
    {
        var parts = new List<string>();
        var expected = new List<byte>();
        for (var i = 0; i < 3; i++)
        {
            var bytes = Enumerable.Repeat((byte)(i + 1), 5 * Sector).ToArray();
            expected.AddRange(bytes);
            parts.Add(Path.Combine(_dir, $"{i}.tmp"));
            await File.WriteAllBytesAsync(parts[i], bytes);
        }

        await NativeAuthoringPipeline.ConcatenateTitleVobs(parts, _dir, "VTS_01", CancellationToken.None, 4 * Sector);

        var files = Directory.GetFiles(_dir, "VTS_01_*.VOB").Order().ToList();
        Assert.Equal([4L, 4L, 4L, 3L], files.Select(f => new FileInfo(f).Length / Sector));
        Assert.Equal(expected, files.SelectMany(File.ReadAllBytes));
    }

    [Fact]
    public async Task More_than_99_videos_is_reported_instead_of_authored()
    {
        var settings = new ProjectSettings(VideoStandard.Ntsc, DiscMediaKind.Dvd5, 4, _dir);
        var project = new TubeBurnProject("P", settings,
            [new ChannelProject("C", "", "", Enumerable.Range(1, 100).Select(Video).ToList())]);

        var result = await new NativeAuthoringPipeline().AuthorAsync(new DvdBuildRequest(project, _dir), CancellationToken.None);

        Assert.Equal(AuthoringResultStatus.Failed, result.Status);
        Assert.Contains("99", result.Summary);
    }
}
