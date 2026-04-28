using Avalonia.Headless.XUnit;
using TubeBurn.App.ViewModels;
using TubeBurn.Domain;

namespace TubeBurn.Tests;

public sealed class BuildProjectGroupingTests
{
    [AvaloniaFact]
    public void Playlist_items_group_into_single_channel_with_playlist_metadata()
    {
        var vm = new MainWindowViewModel();
        vm.Queue.Clear();
        vm.ChannelOverrides.Clear();

        const string playlistUrl = "https://www.youtube.com/playlist?list=PLtest";
        const string playlistTitle = "Cooking Basics";
        const string playlistThumb = "/tmp/playlist-thumb.jpg";

        // Three videos from the same playlist (their native channels differ).
        for (var i = 1; i <= 3; i++)
        {
            vm.Queue.Add(new QueuedVideoItem
            {
                Url = $"https://www.youtube.com/watch?v=p{i}",
                Title = $"Playlist Video {i}",
                Channel = $"Native Channel {i}",
                ChannelUrl = $"https://www.youtube.com/@native{i}",
                PlaylistUrl = playlistUrl,
                PlaylistTitle = playlistTitle,
                PlaylistThumbnailPath = playlistThumb,
                SourcePath = $"/tmp/p{i}.mp4",
                TranscodedPath = $"/tmp/p{i}.mpg",
            });
        }

        // Two standalone videos from the same native channel.
        for (var i = 1; i <= 2; i++)
        {
            vm.Queue.Add(new QueuedVideoItem
            {
                Url = $"https://www.youtube.com/watch?v=s{i}",
                Title = $"Standalone Video {i}",
                Channel = "Solo Channel",
                ChannelUrl = "https://www.youtube.com/@solo",
                SourcePath = $"/tmp/s{i}.mp4",
                TranscodedPath = $"/tmp/s{i}.mpg",
            });
        }

        // One standalone video from a different channel.
        vm.Queue.Add(new QueuedVideoItem
        {
            Url = "https://www.youtube.com/watch?v=other",
            Title = "Loner",
            Channel = "Lonely Channel",
            ChannelUrl = "https://www.youtube.com/@lonely",
            SourcePath = "/tmp/other.mp4",
            TranscodedPath = "/tmp/other.mpg",
        });

        var project = vm.BuildProject();

        Assert.Equal(3, project.Channels.Count);

        var playlistChannel = Assert.Single(project.Channels, c => c.ChannelUrl == playlistUrl);
        Assert.Equal(playlistTitle, playlistChannel.Name);
        Assert.Equal(playlistThumb, playlistChannel.AvatarImagePath);
        Assert.Equal(playlistThumb, playlistChannel.BannerImagePath);
        Assert.Equal(3, playlistChannel.Videos.Count);

        var soloChannel = Assert.Single(project.Channels, c => c.ChannelUrl == "https://www.youtube.com/@solo");
        Assert.Equal("Solo Channel", soloChannel.Name);
        Assert.Equal(2, soloChannel.Videos.Count);

        var lonelyChannel = Assert.Single(project.Channels, c => c.ChannelUrl == "https://www.youtube.com/@lonely");
        Assert.Equal("Lonely Channel", lonelyChannel.Name);
        Assert.Single(lonelyChannel.Videos);
    }

    [AvaloniaFact]
    public void Without_playlist_tag_videos_group_by_native_channel()
    {
        var vm = new MainWindowViewModel();
        vm.Queue.Clear();
        vm.ChannelOverrides.Clear();

        // Simulate the Expand mode: videos were originally from a playlist but
        // are NOT tagged with PlaylistUrl — they scatter across their native channels.
        vm.Queue.Add(new QueuedVideoItem
        {
            Url = "https://www.youtube.com/watch?v=a1",
            Title = "A1",
            Channel = "ChanA",
            ChannelUrl = "https://www.youtube.com/@A",
            SourcePath = "/tmp/a1.mp4",
            TranscodedPath = "/tmp/a1.mpg",
        });
        vm.Queue.Add(new QueuedVideoItem
        {
            Url = "https://www.youtube.com/watch?v=b1",
            Title = "B1",
            Channel = "ChanB",
            ChannelUrl = "https://www.youtube.com/@B",
            SourcePath = "/tmp/b1.mp4",
            TranscodedPath = "/tmp/b1.mpg",
        });

        var project = vm.BuildProject();

        Assert.Equal(2, project.Channels.Count);
        Assert.Contains(project.Channels, c => c.Name == "ChanA");
        Assert.Contains(project.Channels, c => c.Name == "ChanB");
    }

    [AvaloniaFact]
    public void GroupPlaylistsAsChannels_toggle_persists_to_ProjectSettings()
    {
        var vm = new MainWindowViewModel();

        vm.GroupPlaylistsAsChannels = true;
        var project = vm.BuildProject();
        Assert.Equal(PlaylistHandling.GroupAsChannel, project.Settings.PlaylistHandling);

        vm.GroupPlaylistsAsChannels = false;
        project = vm.BuildProject();
        Assert.Equal(PlaylistHandling.Expand, project.Settings.PlaylistHandling);
    }
}
