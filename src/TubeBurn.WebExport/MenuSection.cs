using TubeBurn.Domain;

namespace TubeBurn.WebExport;

/// <summary>
/// Source-neutral grouping of videos that drives one L2 menu. Today built from a
/// <see cref="ChannelProject"/>; later may come from custom cross-channel playlists.
/// Keeping this abstraction inside the exporter means the data-model + JSON output
/// never speak in terms of "channels" — they speak in terms of sections.
/// </summary>
internal sealed record MenuSection(
    string DisplayName,
    string BannerImagePath,
    string AvatarImagePath,
    IReadOnlyList<VideoSource> Videos)
{
    public static MenuSection FromChannel(ChannelProject channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return new MenuSection(
            channel.DisplayName,
            channel.BannerImagePath,
            channel.AvatarImagePath,
            channel.Videos);
    }
}
