using System.Collections.ObjectModel;

namespace TubeBurn.Domain;

public enum VideoStandard
{
    Ntsc,
    Pal,
}

public enum DiscMediaKind
{
    Dvd5,
    Dvd9,
    Bd25,
}

public static class DiscMedia
{
    extension(DiscMediaKind kind)
    {
        public bool IsBluray => kind == DiscMediaKind.Bd25;

        public string DisplayName => kind switch
        {
            DiscMediaKind.Dvd9 => "DVD-9",
            DiscMediaKind.Bd25 => "Blu-ray 25 GB",
            _ => "DVD-5",
        };

        /// <summary>
        /// Room for videos; menus and the disc's own files need some too. The smallest discs of each kind hold
        /// 4,700,372,992 (DVD), 8,543,666,176 (dual layer) and 25,025,314,816 bytes (Blu-ray).
        /// </summary>
        public long CapacityBytes => kind switch
        {
            DiscMediaKind.Dvd9 => 8_520_000_000,
            DiscMediaKind.Bd25 => 24_900_000_000,
            _ => 4_680_000_000,
        };
    }
}

public enum DvdAspectRatio
{
    Wide16x9,
    Standard4x3,
}

public enum TitleEndBehavior
{
    PlayNextVideo,
    GoToMenu,
}

public enum BurnBackendKind
{
    Imapi2,
    Spti,
    ImgBurn,
    Drutil,
}

/// <summary>Where a submenu on the disc comes from.</summary>
public enum SubmenuKind
{
    Channel,
    Playlist,
    Custom,
}

public enum PlaylistHandling
{
    Expand,
    GroupAsChannel,
}

public sealed record ProjectSettings(
    VideoStandard Standard,
    DiscMediaKind MediaKind,
    int WriteSpeed,
    string OutputDirectory,
    int VideoBitrateKbps = 6000,
    bool PreferExternalAuthoring = true,
    string? YtDlpToolPath = null,
    string? FfmpegToolPath = null,
    string? ExternalAuthoringToolPath = null,
    string? IsoBuilderToolPath = null,
    string? GrowisofsToolPath = null,
    string? ImgBurnToolPath = null,
    string? VlcToolPath = null,
    string? BurnDevice = null,
    string FontFamily = "Open Sans SemiCondensed",
    int FontSize = 24,
    string MenuTitle = "Select Channel",
    TitleEndBehavior EndOfVideoAction = TitleEndBehavior.PlayNextVideo,
    TitleEndBehavior NextChapterAction = TitleEndBehavior.PlayNextVideo,
    bool NormalizeResolution = false,
    bool NormalizeVignette = true,
    bool ForceWidescreen = false,
    BurnBackendKind PreferredBurnBackend = BurnBackendKind.Imapi2,
    PlaylistHandling PlaylistHandling = PlaylistHandling.GroupAsChannel,
    string? TsMuxerToolPath = null,
    bool? BurnEnabled = null, // null in projects from before these were saved
    bool? EjectAfterBurn = null);

public sealed record VideoSource(
    string Url,
    string Title,
    string ThumbnailPath,
    TimeSpan Duration,
    string SourcePath,
    string TranscodedPath,
    long EstimatedSizeBytes = 0,
    DvdAspectRatio AspectRatio = DvdAspectRatio.Wide16x9,
    bool IsTitleEdited = false,
    bool IsMoved = false,
    string OriginalTitle = "",
    VideoOrigin? Origin = null);

/// <summary>The channel or playlist of a video that was moved to another submenu, for moving it back.</summary>
public sealed record VideoOrigin(
    string Channel = "",
    string ChannelUrl = "",
    string PlaylistUrl = "",
    string PlaylistTitle = "",
    string PlaylistThumbnailPath = "");

/// <summary>
/// Videos picked from this computer. Their source path is the viewer's own file, so unlike a
/// download it must never be deleted, moved or renamed.
/// </summary>
public static class LocalVideo
{
    private const string Scheme = "file://";

    extension(VideoSource video)
    {
        public bool IsLocalFile => IsLocalUrl(video.Url);
    }

    public static bool IsLocalUrl(string? url) => url?.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Identifies a file in a project the way a link identifies an online video.</summary>
    public static string UrlFor(string path)
    {
        var escaped = string.Join('/', path.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));
        return escaped.StartsWith('/') ? Scheme + escaped : $"{Scheme}/{escaped}";
    }
}

public sealed record ChannelProject(
    string Name,
    string BannerImagePath,
    string AvatarImagePath,
    IReadOnlyList<VideoSource> Videos,
    string ChannelUrl = "",
    string? ChannelNameOverride = null,
    SubmenuKind Kind = SubmenuKind.Channel,
    string? PictureOverride = null)
{
    /// <summary>Effective name for disc menus: override if set, otherwise YouTube name.</summary>
    public string DisplayName => ChannelNameOverride ?? Name;
}

public sealed record TubeBurnProject(
    string Name,
    ProjectSettings Settings,
    IReadOnlyList<ChannelProject> Channels)
{
    public ReadOnlyCollection<VideoSource> Videos =>
        Channels.SelectMany(static channel => channel.Videos).ToList().AsReadOnly();
}

public sealed record PlaylistResolution(
    string PlaylistUrl,
    string Title,
    string? Uploader,
    string ThumbnailPath,
    IReadOnlyList<string> VideoUrls);

public sealed record DvdBuildRequest(TubeBurnProject Project, string WorkingDirectory);

public sealed record DvdToolCommand(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string Description);

public sealed record ToolAvailability(
    string ToolName,
    bool IsAvailable,
    string? ResolvedPath,
    string Message);

public sealed record MenuButtonLayout(
    string Id,
    int X,
    int Y,
    int Width,
    int Height,
    string Label);

public sealed record ChannelMenuLayout(
    string ChannelName,
    int PageNumber,
    IReadOnlyList<MenuButtonLayout> Buttons,
    string BackgroundImagePath);

public sealed record ButtonNavigation(int Up, int Down, int Left, int Right);

public sealed record MenuButton(
    string Id,
    int X,
    int Y,
    int Width,
    int Height,
    string Label,
    ButtonNavigation Navigation,
    DvdButtonCommand ActivateCommand,
    string? ThumbnailPath = null,
    string? BannerImagePath = null);

public sealed record MenuPage(
    string MenuId,
    int PageNumber,
    IReadOnlyList<MenuButton> Buttons,
    string BackgroundImagePath,
    MenuPageType Type,
    string? AvatarImagePath = null);

public enum MenuPageType
{
    ChannelSelect,
    VideoSelect,
}

/// <summary>
/// Lightweight command descriptor for menu buttons — avoids coupling Domain to DvdAuthoring.
/// The pipeline maps these to real DvdCommand instances at authoring time.
/// </summary>
public sealed record DvdButtonCommand(DvdButtonCommandKind Kind, int Target);

public enum DvdButtonCommandKind
{
    JumpVtsTt,
    JumpVtsPtt,
    JumpSsVtsm,
    JumpSsVmgm,
    CallSsVmgm,
    LinkPgcn,
    Exit,
}
