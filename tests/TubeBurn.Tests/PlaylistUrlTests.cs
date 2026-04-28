using TubeBurn.Infrastructure;

namespace TubeBurn.Tests;

public sealed class PlaylistUrlTests
{
    [Theory]
    [InlineData("https://www.youtube.com/playlist?list=PLxxxxxxxxxxxxxxxx")]
    [InlineData("https://youtube.com/playlist?list=PLabc123")]
    [InlineData("https://m.youtube.com/playlist?list=PLabc123")]
    [InlineData("https://www.youtube.com/watch?v=abc123&list=PLdef456")]
    [InlineData("https://www.youtube.com/watch?list=PLdef456&v=abc123")]
    public void Recognizes_pure_playlist_urls(string url)
    {
        Assert.True(MediaPipelineService.IsPureYouTubePlaylistUrl(url));
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc123")]
    [InlineData("https://youtu.be/abc123")]
    [InlineData("https://www.youtube.com/shorts/abc123")]
    [InlineData("https://www.vimeo.com/playlist?list=PLabc123")]
    [InlineData("https://example.com/playlist?list=PLabc123")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url at all")]
    public void Rejects_non_playlist_urls(string url)
    {
        Assert.False(MediaPipelineService.IsPureYouTubePlaylistUrl(url));
    }

    [Theory]
    [InlineData("https://www.youtube.com/playlist?list=WL")]
    [InlineData("https://www.youtube.com/playlist?list=LL")]
    [InlineData("https://www.youtube.com/playlist?list=WLxyz")]
    public void Rejects_auth_required_system_playlists(string url)
    {
        Assert.False(MediaPipelineService.IsPureYouTubePlaylistUrl(url));
    }
}
