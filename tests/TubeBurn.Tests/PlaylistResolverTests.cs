using TubeBurn.Infrastructure;

namespace TubeBurn.Tests;

public sealed class PlaylistResolverTests
{
    [Fact]
    public void Parses_playlist_with_entries_and_picks_largest_thumbnail()
    {
        const string json = """
        {
          "title": "My Awesome Playlist",
          "uploader": "Some Channel",
          "thumbnails": [
            { "url": "https://example.com/thumb-small.jpg", "width": 120, "height": 90 },
            { "url": "https://example.com/thumb-large.jpg", "width": 1280, "height": 720 },
            { "url": "https://example.com/thumb-medium.jpg", "width": 480, "height": 360 }
          ],
          "entries": [
            { "id": "vid1", "url": "https://www.youtube.com/watch?v=vid1" },
            { "id": "vid2" },
            { "id": "vid3", "url": "https://www.youtube.com/watch?v=vid3" }
          ]
        }
        """;

        var result = MediaPipelineService.ParsePlaylistResolution("https://www.youtube.com/playlist?list=PL123", json);

        Assert.NotNull(result);
        Assert.Equal("https://www.youtube.com/playlist?list=PL123", result!.PlaylistUrl);
        Assert.Equal("My Awesome Playlist", result.Title);
        Assert.Equal("Some Channel", result.Uploader);
        Assert.Equal("https://example.com/thumb-large.jpg", result.ThumbnailPath);
        Assert.Equal(3, result.VideoUrls.Count);
        Assert.Equal("https://www.youtube.com/watch?v=vid1", result.VideoUrls[0]);
        Assert.Equal("https://www.youtube.com/watch?v=vid2", result.VideoUrls[1]);
        Assert.Equal("https://www.youtube.com/watch?v=vid3", result.VideoUrls[2]);
    }

    [Fact]
    public void Falls_back_to_single_thumbnail_field_when_no_thumbnails_array()
    {
        const string json = """
        {
          "title": "Playlist Title",
          "thumbnail": "https://example.com/single.jpg",
          "entries": [{ "id": "v1" }]
        }
        """;

        var result = MediaPipelineService.ParsePlaylistResolution("https://www.youtube.com/playlist?list=P", json);
        Assert.NotNull(result);
        Assert.Equal("https://example.com/single.jpg", result!.ThumbnailPath);
    }

    [Fact]
    public void Uses_channel_field_when_uploader_missing()
    {
        const string json = """
        {
          "title": "X",
          "channel": "Fallback Channel",
          "entries": [{ "id": "v1" }]
        }
        """;

        var result = MediaPipelineService.ParsePlaylistResolution("https://www.youtube.com/playlist?list=P", json);
        Assert.NotNull(result);
        Assert.Equal("Fallback Channel", result!.Uploader);
    }

    [Fact]
    public void Returns_null_when_no_entries()
    {
        const string json = """{ "title": "Empty", "entries": [] }""";
        var result = MediaPipelineService.ParsePlaylistResolution("https://www.youtube.com/playlist?list=P", json);
        Assert.Null(result);
    }

    [Fact]
    public void Returns_null_on_malformed_json()
    {
        var result = MediaPipelineService.ParsePlaylistResolution("u", "not json{{{");
        Assert.Null(result);
    }

    [Fact]
    public void Caps_at_200_videos()
    {
        var entries = string.Join(",", Enumerable.Range(1, 500).Select(i => $"{{\"id\":\"v{i}\"}}"));
        var json = $$"""{ "title": "Big", "entries": [{{entries}}] }""";

        var result = MediaPipelineService.ParsePlaylistResolution("https://www.youtube.com/playlist?list=P", json);
        Assert.NotNull(result);
        Assert.Equal(200, result!.VideoUrls.Count);
    }

    [Fact]
    public async Task Resolves_playlist_when_output_folder_does_not_exist_yet()
    {
        var outputFolder = Path.Combine(Path.GetTempPath(), $"tubeburn-playlist-{Guid.NewGuid():N}");
        try
        {
            var runner = new CapturingToolRunner("""
                { "title": "New Project Playlist", "entries": [{ "id": "video1" }] }
                """);
            var service = new MediaPipelineService(runner);

            var result = await service.ResolvePlaylistAsync(
                "https://www.youtube.com/playlist?list=PL123",
                "/opt/homebrew/bin/yt-dlp",
                outputFolder);

            Assert.True(Directory.Exists(outputFolder));
            Assert.NotNull(result);
            Assert.Equal("https://www.youtube.com/watch?v=video1", Assert.Single(result!.VideoUrls));
            Assert.Equal(outputFolder, runner.WorkingDirectory);
        }
        finally
        {
            if (Directory.Exists(outputFolder))
                Directory.Delete(outputFolder, recursive: true);
        }
    }

    private sealed class CapturingToolRunner(string output) : IExternalToolRunner
    {
        public string? WorkingDirectory { get; private set; }

        public Task<ExternalToolRunResult> RunAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken cancellationToken)
        {
            WorkingDirectory = workingDirectory;
            return Task.FromResult(new ExternalToolRunResult(0, output, string.Empty));
        }
    }
}
