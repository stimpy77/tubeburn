using System.Buffers.Binary;
using System.Text;
using TubeBurn.BlurayAuthoring;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;

namespace TubeBurn.Tests;

/// <summary>Builds small Blu-ray discs from a two-second clip and checks what players would read.</summary>
public sealed class BlurayDiscTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tubeburn-bd-").FullName;
    private static readonly BlurayClipFiles Clip = new(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "bluray", "clip.m2ts"),
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "bluray", "clip.clpi"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Every_video_starts_a_chapter_and_has_a_gate_to_the_menu_after_it()
    {
        Build(TitleEndBehavior.GoToMenu, 2, 8);

        // Menu pages: channels, Alpha, Beta 1, Beta 2. Clip 4 is the gate.
        var (items, marks) = ReadPlaylist(4);
        Assert.Equal(["00005", "00004", "00006", "00004"], items);
        Assert.Equal([0, 2, 3], marks); // the last mark lets "next" leave the last video
    }

    [Fact]
    public void Videos_follow_each_other_when_they_should_play_on()
    {
        Build(TitleEndBehavior.PlayNextVideo, 2, 8);

        var (items, marks) = ReadPlaylist(4);
        Assert.Equal(["00005", "00006", "00004"], items);
        Assert.Equal([0, 1, 2], marks);
    }

    [Fact]
    public void Returning_to_the_menu_picks_the_page_that_lists_the_video()
    {
        Build(TitleEndBehavior.GoToMenu, 2, 8);

        // Objects: start, 4 menu pages, then play and return for each channel.
        var objects = ReadMovieObjects();
        Assert.Equal(9, objects.Count);
        Assert.Equal([HdmvCommand.JumpObject(2)], objects[6]);
        Assert.Equal(
            [HdmvCommand.IfAtLeast(HdmvCommand.Gpr(2), 12), HdmvCommand.JumpObject(4), HdmvCommand.JumpObject(3)],
            objects[8]); // the seventh video, first on page 2, is item 12
    }

    [Fact]
    public void Single_channel_disc_starts_at_its_video_menu()
    {
        Build(TitleEndBehavior.GoToMenu, 2);

        var index = File.ReadAllBytes(Path.Combine(_dir, "disc", "BDMV", "index.bdmv"));
        var start = (int)BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(8)) + 4;
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(index.AsSpan(start + 12 + 6))); // Top Menu runs object 1
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(index.AsSpan(start + 24)));     // one title
        Assert.Equal(HdmvCommand.PlayPlaylist(0), ReadMovieObjects()[1][0]);
    }

    [Fact]
    public void Clips_announce_and_carry_the_graphics_without_disturbing_the_video()
    {
        Build(TitleEndBehavior.GoToMenu, 1);
        var stream = File.ReadAllBytes(Path.Combine(_dir, "disc", "BDMV", "STREAM", "00000.m2ts"));
        var original = File.ReadAllBytes(Clip.StreamPath);

        Assert.Equal(0, stream.Length % 6144);
        Assert.Equal(Contents(original), Contents(stream));

        static IEnumerable<string> Contents(byte[] clip) => Packets(clip, 0x1011).Select(packet => packet[8..]); // without arrival times

        var graphics = Packets(stream, 0x1400);
        Assert.NotEmpty(graphics);
        for (var i = 0; i < graphics.Count; i++)
            Assert.Equal(i & 15, Convert.FromHexString(graphics[i])[7] & 15);

        long clock = -1;
        for (var i = 0; i < stream.Length; i += 192)
        {
            var arrival = BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(i)) & 0x3FFFFFFF;
            Assert.True(clock < 0 || ((arrival - clock) & 0x3FFFFFFF) is >= 846 and < 0x20000000, $"Packet {i / 192} arrives too soon.");
            clock = arrival;
        }

        // A section with a correct checksum has a remainder of zero.
        foreach (var map in Packets(stream, 0x100).Select(Convert.FromHexString))
        {
            var length = (map[10] & 0x0F) << 8 | map[11];
            Assert.Equal(0u, Crc32(map.AsSpan(9, length + 3)));
            Assert.Contains("91F400F000", Convert.ToHexString(map.AsSpan(9, length + 3)));
        }

        var info = File.ReadAllBytes(Path.Combine(_dir, "disc", "BDMV", "CLIPINF", "00000.clpi"));
        Assert.Equal((uint)(stream.Length / 192), BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(56)));
        Assert.Contains(ClipInfo.Parse(info).Streams, s => s.Pid == 0x1400 && s.CodingType == 0x91);

        // The first indexed picture must point at a packet that starts a video frame.
        var index = (int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(16));
        var picture = (int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(index + 6 + 14 + 8));
        Assert.Equal(0x50, stream[picture * 192 + 5] & 0x50);
        Assert.Equal(0x11, stream[picture * 192 + 6]);
    }

    [Fact]
    public void Image_holds_every_file_in_both_copies_of_the_file_system()
    {
        Build(TitleEndBehavior.GoToMenu, 2, 8);
        var path = Path.Combine(_dir, "disc.iso");
        BlurayImageWriter.Write(Path.Combine(_dir, "disc"), path, "Test disc", CancellationToken.None);
        var image = File.ReadAllBytes(path);

        Assert.Equal("NSR03", Encoding.ASCII.GetString(image, 17 * 2048 + 1, 5));
        foreach (var anchor in new[] { 256, image.Length / 2048 - 257, image.Length / 2048 - 1 })
            Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(anchor * 2048)));

        const int partition = 288;
        var mirrorEntry = (int)BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(35 * 2048 + 490));
        var metadataBytes = (int)BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(partition * 2048 + 56));
        var metadata = image.AsSpan((partition + 32) * 2048, metadataBytes);
        Assert.True(metadata.SequenceEqual(image.AsSpan((partition + mirrorEntry + 32) * 2048, metadataBytes)));

        var expected = Directory.GetFiles(Path.Combine(_dir, "disc"), "*", SearchOption.AllDirectories);
        var found = 0;
        for (var block = 2; block < metadataBytes / 2048; block++)
        {
            var entry = metadata[(block * 2048)..];
            if (BinaryPrimitives.ReadUInt16LittleEndian(entry) != 266 || entry[27] is not (5 or 249) || BinaryPrimitives.ReadUInt64LittleEndian(entry[200..]) == 0)
                continue;
            var length = (int)BinaryPrimitives.ReadUInt64LittleEndian(entry[56..]);
            var data = image.AsSpan((partition + (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[220..])) * 2048, length).ToArray();
            Assert.Contains(expected, file => new FileInfo(file).Length == length && File.ReadAllBytes(file).AsSpan().SequenceEqual(data));
            found++;
        }
        Assert.Equal(expected.Length, found);
    }

    private void Build(TitleEndBehavior endOfVideo, params int[] videosPerChannel)
    {
        var planner = new MenuHighlightPlanner();
        var multiple = videosPerChannel.Length > 1;
        var projects = videosPerChannel.Select((count, c) => new ChannelProject($"Channel {c + 1}", "", "",
            Enumerable.Range(1, count).Select(v => new VideoSource("", $"Video {v}", "", TimeSpan.FromSeconds(2), "", "")).ToList())).ToList();
        var channels = projects.Select((project, c) => new BlurayChannel(
            project.Videos.Select(_ => Clip).ToList(),
            Menu(planner.BuildVideoSelectPages(project, c + 1, isMultiChannel: multiple)))).ToList();
        BlurayDiscBuilder.Build(Path.Combine(_dir, "disc"), channels,
            multiple ? Menu(planner.BuildChannelSelectPages(projects)) : null, Clip, endOfVideo);

        static BlurayMenu Menu(IReadOnlyList<MenuPage> pages) => new(pages, pages.Select(_ => Clip).ToList());
    }

    private (List<string> Items, List<int> Marks) ReadPlaylist(int number)
    {
        var data = File.ReadAllBytes(Path.Combine(_dir, "disc", "BDMV", "PLAYLIST", $"{number:00000}.mpls"));
        var position = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8));
        var items = new List<string>();
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 6));
        position += 10;
        for (var i = 0; i < count; i++)
        {
            items.Add(Encoding.ASCII.GetString(data, position + 2, 5));
            position += 2 + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position));
        }
        position = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12));
        var marks = Enumerable.Range(0, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 4)))
            .Select(i => (int)BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 6 + i * 14 + 2))).ToList();
        return (items, marks);
    }

    private List<List<HdmvCommand>> ReadMovieObjects()
    {
        var data = File.ReadAllBytes(Path.Combine(_dir, "disc", "BDMV", "MovieObject.bdmv"));
        var objects = new List<List<HdmvCommand>>();
        var position = 50;
        for (var i = 0; i < BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(48)); i++)
        {
            var count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 2));
            position += 4;
            objects.Add(Enumerable.Range(0, count).Select(c => new HdmvCommand(
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position + c * 12)),
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position + c * 12 + 4)),
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position + c * 12 + 8)))).ToList());
            position += count * 12;
        }
        return objects;
    }

    private static List<string> Packets(byte[] stream, int pid) => Enumerable.Range(0, stream.Length / 192)
        .Select(i => stream.AsSpan(i * 192, 192).ToArray())
        .Where(packet => ((packet[5] & 0x1F) << 8 | packet[6]) == pid)
        .Select(Convert.ToHexString).ToList();

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x80000000) != 0 ? crc << 1 ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }
}
