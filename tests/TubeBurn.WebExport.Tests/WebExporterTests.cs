using System.Text.Json;
using System.Text.RegularExpressions;
using TubeBurn.Domain;
using TubeBurn.WebExport;

namespace TubeBurn.WebExport.Tests;

public sealed class WebExporterTests : IDisposable
{
    private readonly string _workDir;

    public WebExporterTests()
    {
        _workDir = Path.Combine(Path.GetTempPath(), "tubeburn-webexport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task ExportAsync_SingleChannel_ProducesFolderWithInlinedData()
    {
        var project = BuildProject(channelCount: 1, videosPerChannel: 2);
        var projectPath = WriteProjectJson(project);

        var result = await new WebExporter().ExportAsync(projectPath, _workDir);

        Assert.True(Directory.Exists(result.OutputPath));
        Assert.EndsWith("-Web", result.OutputPath);
        Assert.Equal(1, result.SectionCount);
        Assert.Equal(2, result.VideoCount);

        var indexHtml = File.ReadAllText(Path.Combine(result.OutputPath, "index.html"));
        Assert.Contains("window.__tubeburn_data = {", indexHtml);
        Assert.True(File.Exists(Path.Combine(result.OutputPath, "styles.css")));
        Assert.True(File.Exists(Path.Combine(result.OutputPath, "app.js")));

        var data = ExtractData(indexHtml);
        Assert.False(data.GetProperty("isMultiChannel").GetBoolean());
        // Single-channel: no L1 pages are emitted.
        Assert.Equal(JsonValueKind.Null, data.GetProperty("channelSelectPages").ValueKind);
    }

    [Fact]
    public async Task ExportAsync_MultiChannel_EmitsChannelSelectPageAndBackButtons()
    {
        var project = BuildProject(channelCount: 2, videosPerChannel: 7);
        var projectPath = WriteProjectJson(project);

        var result = await new WebExporter().ExportAsync(projectPath, _workDir);

        Assert.Equal(2, result.SectionCount);
        Assert.Equal(14, result.VideoCount);

        var data = ExtractData(File.ReadAllText(Path.Combine(result.OutputPath, "index.html")));
        Assert.True(data.GetProperty("isMultiChannel").GetBoolean());

        var l1Pages = data.GetProperty("channelSelectPages");
        Assert.Equal(JsonValueKind.Array, l1Pages.ValueKind);
        Assert.Equal(1, l1Pages.GetArrayLength());
        var l1 = l1Pages[0];
        Assert.Equal("channelSelect", l1.GetProperty("type").GetString());
        Assert.Equal(2, l1.GetProperty("buttons").GetArrayLength());

        // L2 page 1 for each section must contain a Back button (multi-channel)
        foreach (var section in data.GetProperty("sections").EnumerateArray())
        {
            var page0Buttons = section.GetProperty("pages")[0].GetProperty("buttons").EnumerateArray().ToList();
            Assert.Contains(page0Buttons, b => b.GetProperty("id").GetString()!.StartsWith("back-"));
        }
    }

    [Fact]
    public async Task ExportAsync_ManyChannels_EmitsMultiPageChannelSelect()
    {
        // 13 channels → 3 channel-select pages (6 + 6 + 1)
        var project = BuildProject(channelCount: 13, videosPerChannel: 1);
        var projectPath = WriteProjectJson(project);

        var result = await new WebExporter().ExportAsync(projectPath, _workDir);

        Assert.Equal(13, result.SectionCount);

        var data = ExtractData(File.ReadAllText(Path.Combine(result.OutputPath, "index.html")));
        Assert.True(data.GetProperty("isMultiChannel").GetBoolean());

        var l1Pages = data.GetProperty("channelSelectPages");
        Assert.Equal(3, l1Pages.GetArrayLength());

        // Page 1: 6 channel buttons + 1 Next nav = 7 total buttons
        var p0Btns = l1Pages[0].GetProperty("buttons");
        Assert.Equal(7, p0Btns.GetArrayLength());
        Assert.True(p0Btns.EnumerateArray().Any(b => b.GetProperty("id").GetString()!.StartsWith("next-")));
        Assert.False(p0Btns.EnumerateArray().Any(b => b.GetProperty("id").GetString()!.StartsWith("prev-")));

        // Page 2: 6 channel buttons + Prev + Next = 8 total buttons
        var p1Btns = l1Pages[1].GetProperty("buttons");
        Assert.Equal(8, p1Btns.GetArrayLength());
        Assert.True(p1Btns.EnumerateArray().Any(b => b.GetProperty("id").GetString()!.StartsWith("prev-")));
        Assert.True(p1Btns.EnumerateArray().Any(b => b.GetProperty("id").GetString()!.StartsWith("next-")));

        // Page 3: 1 channel button + 1 Prev nav = 2 total buttons
        var p2Btns = l1Pages[2].GetProperty("buttons");
        Assert.Equal(2, p2Btns.GetArrayLength());
        Assert.True(p2Btns.EnumerateArray().Any(b => b.GetProperty("id").GetString()!.StartsWith("prev-")));
        Assert.False(p2Btns.EnumerateArray().Any(b => b.GetProperty("id").GetString()!.StartsWith("next-")));

        // Nav buttons emit navTopPage actions
        var nextBtn = p0Btns.EnumerateArray().First(b => b.GetProperty("id").GetString()!.StartsWith("next-"));
        Assert.Equal("navTopPage", nextBtn.GetProperty("action").GetProperty("kind").GetString());
        Assert.Equal(1, nextBtn.GetProperty("action").GetProperty("page").GetInt32());
    }

    [Fact]
    public async Task ExportAsync_ChannelWithZeroVideos_EmitsEmptyPagesArray()
    {
        var project = BuildProject(channelCount: 2, videosPerChannel: 3);
        // Mutate one channel to have zero videos.
        var channels = project.Channels.ToList();
        channels[1] = channels[1] with { Videos = new List<VideoSource>() };
        project = project with { Channels = channels };

        var projectPath = WriteProjectJson(project);
        var result = await new WebExporter().ExportAsync(projectPath, _workDir);

        Assert.Equal(2, result.SectionCount);
        Assert.Equal(3, result.VideoCount);

        var data = ExtractData(File.ReadAllText(Path.Combine(result.OutputPath, "index.html")));
        var sections = data.GetProperty("sections");
        Assert.Equal(1, sections[0].GetProperty("pages").GetArrayLength());  // 3 videos fit in 1 page
        // Chunk(n) on an empty list produces zero batches, so zero pages.
        Assert.Equal(0, sections[1].GetProperty("pages").GetArrayLength());
        Assert.Equal(0, sections[1].GetProperty("videos").GetArrayLength());
    }

    [Fact]
    public async Task ExportAsync_ZeroChannels_ProducesEmptyModel()
    {
        var project = BuildProject(channelCount: 0, videosPerChannel: 0);
        var projectPath = WriteProjectJson(project);

        var result = await new WebExporter().ExportAsync(projectPath, _workDir);

        Assert.Equal(0, result.SectionCount);
        Assert.Equal(0, result.VideoCount);

        var data = ExtractData(File.ReadAllText(Path.Combine(result.OutputPath, "index.html")));
        Assert.Equal(0, data.GetProperty("sections").GetArrayLength());
        Assert.False(data.GetProperty("isMultiChannel").GetBoolean());
        // Zero channels treated as single-channel (no L1): BuildChannelSelectPages succeeds
        // but the pages are intentionally not emitted into the data model.
        Assert.Equal(JsonValueKind.Null, data.GetProperty("channelSelectPages").ValueKind);
    }

    [Fact]
    public async Task ExportAsync_CoordinatesScaledXAndUnchangedY()
    {
        var project = BuildProject(channelCount: 1, videosPerChannel: 1);
        var projectPath = WriteProjectJson(project);
        var result = await new WebExporter().ExportAsync(projectPath, _workDir);
        var data = ExtractData(File.ReadAllText(Path.Combine(result.OutputPath, "index.html")));

        Assert.Equal(854, data.GetProperty("canvasWidth").GetInt32());
        Assert.Equal(480, data.GetProperty("canvasHeight").GetInt32());

        var btn = data.GetProperty("sections")[0].GetProperty("pages")[0]
                      .GetProperty("buttons")[0];
        // Skia SafeLeft=20, SafeTop=70, ButtonWidth=680, ButtonHeight=46.
        // X scaled 20 * 854/720 = 23.72 → 24.  Y unchanged = 70.
        Assert.Equal(24, btn.GetProperty("x").GetInt32());
        Assert.Equal(70, btn.GetProperty("y").GetInt32());
        Assert.Equal(807, btn.GetProperty("w").GetInt32());  // 680 * 854/720 = 806.56 → 807
        Assert.Equal(46, btn.GetProperty("h").GetInt32());
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=w-v8BoXAjJY", "w-v8BoXAjJY")]
    [InlineData("https://youtu.be/QSF4u_dSfAw", "QSF4u_dSfAw")]
    [InlineData("https://www.youtube.com/embed/hdQ6-ubho44", "hdQ6-ubho44")]
    [InlineData("https://www.youtube.com/shorts/abc123XYZ__", "abc123XYZ__")]
    [InlineData("https://example.com/not-yt", "")]
    [InlineData("garbage-not-a-url", "")]
    [InlineData("", "")]
    public void ExtractYouTubeId_HandlesCommonUrlShapes(string url, string expected)
    {
        Assert.Equal(expected, DataModelBuilder.ExtractYouTubeId(url));
    }

    [Theory]
    [InlineData("Psalms Remixed (Official) ~ by Jon Davis", "psalms-remixed-official-by-jon-davis")]
    [InlineData("Michael Or — Renewal Patterns", "michael-or-renewal-patterns")]
    [InlineData("   ", "section-3")]
    [InlineData("!!!$$$", "section-3")]
    [InlineData("abc123", "abc123")]
    public void Slugify_SanitizesForUrlSafety(string input, string expected)
    {
        Assert.Equal(expected, DataModelBuilder.Slugify(input, fallbackIndex: 2));
    }

    [Theory]
    [InlineData("TubeBurn Project", "TubeBurn-Project")]
    [InlineData("Project: <name>", "Project-name")]
    [InlineData("   .  ", "TubeBurn-Project")]
    [InlineData("", "TubeBurn-Project")]
    [InlineData("a/b\\c|d?e*f", "a-b-c-d-e-f")]
    public void SanitizeFolderName_HandlesInvalidChars(string input, string expected)
    {
        Assert.Equal(expected, WebExporter.SanitizeFolderName(input));
    }

    // ---- helpers -----------------------------------------------------------

    private TubeBurnProject BuildProject(int channelCount, int videosPerChannel)
    {
        var channels = new List<ChannelProject>();
        for (var c = 0; c < channelCount; c++)
        {
            var videos = new List<VideoSource>();
            for (var v = 0; v < videosPerChannel; v++)
            {
                videos.Add(new VideoSource(
                    Url: $"https://www.youtube.com/watch?v=AAAAAAAAAAA{v}",
                    Title: $"Video {c}.{v}",
                    ThumbnailPath: Path.Combine(_workDir, $"thumb-{c}-{v}.jpg"),
                    Duration: TimeSpan.FromMinutes(3 + v),
                    SourcePath: "",
                    TranscodedPath: ""));
            }
            channels.Add(new ChannelProject(
                Name: $"Channel {c}",
                BannerImagePath: Path.Combine(_workDir, $"banner-{c}.jpg"),
                AvatarImagePath: Path.Combine(_workDir, $"avatar-{c}.jpg"),
                Videos: videos));
        }
        return new TubeBurnProject(
            Name: "Test Project",
            Settings: new ProjectSettings(
                Standard: VideoStandard.Ntsc,
                MediaKind: DiscMediaKind.Dvd5,
                WriteSpeed: 8,
                OutputDirectory: _workDir,
                MenuTitle: "My Menu Title"),
            Channels: channels);
    }

    private string WriteProjectJson(TubeBurnProject project)
    {
        var path = Path.Combine(_workDir, "test-project.json");
        var json = JsonSerializer.Serialize(project, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
        return path;
    }

    private static JsonElement ExtractData(string html)
    {
        var m = Regex.Match(html, @"window\.__tubeburn_data\s*=\s*(\{.*?\});", RegexOptions.Singleline);
        Assert.True(m.Success, "inlined data not found in index.html");
        return JsonDocument.Parse(m.Groups[1].Value).RootElement;
    }
}
