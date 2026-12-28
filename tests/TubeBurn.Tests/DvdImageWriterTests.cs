using System.Buffers.Binary;
using System.Text;
using TubeBurn.DvdAuthoring;

namespace TubeBurn.Tests;

/// <summary>Reads the image back through both of its file systems, independently of the writer's code.</summary>
public sealed class DvdImageWriterTests : IDisposable
{
    private const int Sector = 2048;
    private readonly string _root = Directory.CreateTempSubdirectory("tubeburn-image-").FullName;
    private readonly string _videoTs;

    public DvdImageWriterTests()
    {
        _videoTs = Directory.CreateDirectory(Path.Combine(_root, "VIDEO_TS")).FullName;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(null)]
    [InlineData("/usr/bin/false")]
    public async Task Takes_over_without_a_working_mkisofs(string? mkisofs)
    {
        if (OperatingSystem.IsWindows() && mkisofs is not null)
            return;
        AddSet("VIDEO_TS", "VIDEO_TS.VOB", sectors: [3], titleSets: 1);
        AddSet("VTS_01_0", "VTS_01_{0}.VOB", sectors: [2, 7]);
        Directory.CreateDirectory(Path.Combine(_root, "AUDIO_TS"));
        var (expected, image) = (Path.Combine(_root, "expected.iso"), Path.Combine(_root, "disc.iso"));
        DvdImageWriter.Write(_root, expected, CancellationToken.None);
        Assert.Null(await NativeAuthoringPipeline.BuildIsoAsync(_root, image, mkisofs, CancellationToken.None));
        Assert.Equal(new FileInfo(expected).Length, new FileInfo(image).Length);
    }

    [Fact]
    public void Title_sets_are_stored_in_the_order_their_ifos_expect()
    {
        AddSet("VIDEO_TS", "VIDEO_TS.VOB", sectors: [3], titleSets: 2);
        AddSet("VTS_01_0", "VTS_01_{0}.VOB", sectors: [2, 7, 4]);
        AddSet("VTS_02_0", "VTS_02_{0}.VOB", sectors: [5, 1]);
        var image = Build();

        string[] order =
        [
            "VIDEO_TS.IFO", "VIDEO_TS.VOB", "VIDEO_TS.BUP",
            "VTS_01_0.IFO", "VTS_01_0.VOB", "VTS_01_1.VOB", "VTS_01_2.VOB", "VTS_01_0.BUP",
            "VTS_02_0.IFO", "VTS_02_0.VOB", "VTS_02_1.VOB", "VTS_02_0.BUP",
        ];
        var files = ReadUdf(image);
        Assert.Equal(order, files.OrderBy(f => f.Value.Sector).Select(f => f.Key));

        var next = files["VIDEO_TS.IFO"].Sector;
        foreach (var name in order)
        {
            Assert.Equal(next, files[name].Sector);
            next += files[name].Length / Sector;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(99)] // directories span many sectors
    public void Both_file_systems_return_every_file_intact(int titleSets)
    {
        AddSet("VIDEO_TS", "VIDEO_TS.VOB", sectors: [1], titleSets: titleSets);
        for (var set = 1; set <= titleSets; set++)
            AddSet($"VTS_{set:00}_0", $"VTS_{set:00}_{{0}}.VOB", sectors: titleSets == 1 ? [1, 2] : [1, 1, 1, 1, 1, 1, 1, 1, 1, 1]);
        var image = Build();

        Assert.Equal(0, image.Length % (16 * Sector));
        var udf = ReadUdf(image);
        Assert.Equal(udf.OrderBy(f => f.Key), ReadIso9660(image).OrderBy(f => f.Key));
        Assert.Equal(Directory.GetFiles(_videoTs).Select(Path.GetFileName).Order(), udf.Keys.Order());
        foreach (var (name, (sector, length)) in udf)
            Assert.Equal(File.ReadAllBytes(Path.Combine(_videoTs, name)), image.AsSpan(sector * Sector, length).ToArray());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(70)]
    public void Files_that_disagree_with_their_ifo_are_rejected(int missingSectors)
    {
        AddSet("VIDEO_TS", "VIDEO_TS.VOB", sectors: [3]);
        AddSet("VTS_01_0", "VTS_01_{0}.VOB", sectors: [2, missingSectors]);
        File.Delete(Path.Combine(_videoTs, "VTS_01_1.VOB"));

        var target = Path.Combine(_root, "disc.iso");
        Assert.Throws<InvalidDataException>(() => DvdImageWriter.Write(_root, target, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public void Padding_reserved_by_dvdauthor_goes_before_the_backup()
    {
        AddSet("VIDEO_TS", "", sectors: [], padding: 28);
        AddSet("VTS_01_0", "VTS_01_{0}.VOB", sectors: [2, 7]);
        var files = ReadUdf(Build());

        var start = files["VIDEO_TS.IFO"].Sector;
        Assert.Equal(start + 30, files["VIDEO_TS.BUP"].Sector);
        Assert.Equal(start + 32, files["VTS_01_0.IFO"].Sector);
    }

    [Fact]
    public void A_missing_title_set_is_rejected()
    {
        AddSet("VIDEO_TS", "VIDEO_TS.VOB", sectors: [3], titleSets: 2);
        AddSet("VTS_01_0", "VTS_01_{0}.VOB", sectors: [2, 7]);
        Assert.Throws<FileNotFoundException>(() => Build());
    }

    [Fact]
    public void Cancelling_leaves_no_partial_image()
    {
        AddSet("VIDEO_TS", "VIDEO_TS.VOB", sectors: [3]);
        AddSet("VTS_01_0", "VTS_01_{0}.VOB", sectors: [2, 7]);
        Assert.Throws<OperationCanceledException>(() =>
            DvdImageWriter.Write(_root, Path.Combine(_root, "disc.iso"), new CancellationToken(canceled: true)));
        Assert.Empty(Directory.GetFiles(_root));
    }

    private void AddSet(string index, string vobPattern, int[] sectors, int padding = 0, int titleSets = 1)
    {
        var random = new Random(index.GetHashCode(StringComparison.Ordinal));
        for (var i = 0; i < sectors.Length; i++)
        {
            var vob = new byte[sectors[i] * Sector];
            random.NextBytes(vob);
            File.WriteAllBytes(Path.Combine(_videoTs, string.Format(vobPattern, i)), vob);
        }

        var ifo = new byte[2 * Sector];
        random.NextBytes(ifo);
        BinaryPrimitives.WriteUInt32BigEndian(ifo.AsSpan(0x0C), (uint)(sectors.Sum() + 4 + padding - 1));
        if (index == "VIDEO_TS")
            BinaryPrimitives.WriteUInt16BigEndian(ifo.AsSpan(0x3E), (ushort)titleSets);
        File.WriteAllBytes(Path.Combine(_videoTs, index + ".IFO"), ifo);
        File.WriteAllBytes(Path.Combine(_videoTs, index + ".BUP"), ifo);
    }

    private byte[] Build()
    {
        var path = Path.Combine(_root, "disc.iso");
        DvdImageWriter.Write(_root, path, CancellationToken.None);
        return File.ReadAllBytes(path);
    }

    private static int I32(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
    private static int U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));

    private static Dictionary<string, (int Sector, int Length)> ReadUdf(byte[] image)
    {
        // Both anchors lead to both copies of the volume descriptors.
        foreach (var anchor in new[] { 256, image.Length / Sector - 1 })
            CheckTag(image, anchor * Sector, 2, anchor);
        var results = new List<Dictionary<string, (int, int)>>();
        foreach (var pointer in new[] { 20, 28 })
        {
            var volume = I32(image, 256 * Sector + pointer);
            CheckTag(image, (volume + 2) * Sector, 5, volume + 2);
            CheckTag(image, (volume + 3) * Sector, 6, volume + 3);
            var partition = I32(image, (volume + 2) * Sector + 188);
            var fileSet = I32(image, (volume + 3) * Sector + 252);
            CheckTag(image, (partition + fileSet) * Sector, 256, fileSet);

            var root = ReadDirectory(I32(image, (partition + fileSet) * Sector + 404));
            Assert.Equal(["AUDIO_TS", "VIDEO_TS"], root.Keys.Order());
            Assert.Empty(ReadDirectory(root["AUDIO_TS"]));
            results.Add(ReadDirectory(root["VIDEO_TS"]).ToDictionary(f => f.Key, f => Extent(f.Value, 5)));

            (int Sector, int Length) Extent(int entry, int type)
            {
                var at = (partition + entry) * Sector;
                CheckTag(image, at, 261, entry);
                Assert.Equal(type, image[at + 27]);
                Assert.Equal(8, I32(image, at + 172)); // one extent
                Assert.Equal(0x0230, U16(image, at + 34)); // contiguous and not relocatable
                CheckTag(image, at + 176, 262, entry); // extended attributes
                var extent = at + 176 + I32(image, at + 168);
                Assert.Equal(I32(image, at + 56), I32(image, extent));
                return (partition + I32(image, extent + 4), I32(image, extent));
            }

            Dictionary<string, int> ReadDirectory(int entry)
            {
                var (sector, length) = Extent(entry, 4);
                var names = new Dictionary<string, int>();
                for (var at = sector * Sector; at < sector * Sector + length;)
                {
                    CheckTag(image, at, 257, at / Sector - partition);
                    var nameLength = image[at + 19];
                    if ((image[at + 18] & 8) == 0)
                        names.Add(Encoding.ASCII.GetString(image, at + 39, nameLength - 1), I32(image, at + 24));
                    at += (38 + nameLength + 3) & ~3;
                }
                return names;
            }
        }
        Assert.Equal(results[0], results[1]);
        return results[0];
    }

    private static void CheckTag(byte[] image, int at, int id, int location)
    {
        Assert.Equal(id, U16(image, at));
        Assert.Equal(location, I32(image, at + 12));
        Assert.Equal(image[at + 4], (byte)(image.AsSpan(at, 16).ToArray().Sum(b => b) - image[at + 4]));
    }

    private static Dictionary<string, (int Sector, int Length)> ReadIso9660(byte[] image)
    {
        Assert.Equal("CD001", Encoding.ASCII.GetString(image, 16 * Sector + 1, 5));
        Assert.Equal(image.Length / Sector, I32(image, 16 * Sector + 80));
        var root = ReadDirectory(I32(image, 16 * Sector + 156 + 2), I32(image, 16 * Sector + 156 + 10));
        var (sector, length) = root["VIDEO_TS"];
        return ReadDirectory(sector, length).ToDictionary(f => f.Key.Replace(";1", ""), f => f.Value);

        Dictionary<string, (int, int)> ReadDirectory(int start, int size)
        {
            var entries = new Dictionary<string, (int, int)>();
            for (var at = start * Sector; at < start * Sector + size;)
            {
                if (image[at] == 0)
                {
                    at = (at / Sector + 1) * Sector;
                    continue;
                }
                if (image[at + 33] > 1)
                    entries.Add(Encoding.ASCII.GetString(image, at + 33, image[at + 32]), (I32(image, at + 2), I32(image, at + 10)));
                at += image[at];
            }
            return entries;
        }
    }
}
