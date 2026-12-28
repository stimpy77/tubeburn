using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using TubeBurn.Domain;

namespace TubeBurn.App.ViewModels;

/// <summary>One submenu of the disc, as shown in the list: its name and the videos in it.</summary>
public sealed class SubmenuGroup : ObservableObject
{
    private readonly ChannelOverrideEntry _name;
    private string? _pictureOverride;
    private string _summary = string.Empty;
    private IBrush _tint = Brushes.Gray;
    private bool _isPreviewed;
    private bool _isDropTarget;

    public SubmenuGroup(string key, SubmenuKind kind, ChannelOverrideEntry name)
    {
        Key = key;
        Kind = kind;
        _name = name;
        _name.PropertyChanged += OnNameChanged;
    }

    /// <summary>A channel or playlist link, or a made-up id for a custom submenu.</summary>
    public string Key { get; }

    public SubmenuKind Kind { get; }

    public bool IsCustom => Kind == SubmenuKind.Custom;

    public string KindLabel => Kind switch
    {
        SubmenuKind.Custom => "Your submenu",
        SubmenuKind.Playlist => MainWindowViewModel.IsYouTubePlaylistUrl(Key) ? "YouTube playlist" : "Playlist",
        _ when MainWindowViewModel.AsWebUrl(Key) is { } url =>
            MainWindowViewModel.SiteName(url) is "YouTube" ? "YouTube channel" : MainWindowViewModel.SiteName(url),
        _ => "Automatic",
    };

    /// <summary>The name shown on the disc. Starts as the channel or playlist name.</summary>
    public string Name
    {
        get => _name.DisplayName;
        set => _name.DisplayName = value ?? string.Empty;
    }

    public string OriginalName => _name.ResolvedName;

    /// <summary>A custom submenu has no original name to go back to.</summary>
    public bool IsRenamed => _name.IsOverridden && !IsCustom;

    public string ResetTip => $"Go back to \"{OriginalName}\"";

    public ObservableCollection<QueuedVideoItem> Videos { get; } = [];

    public bool IsEmpty => Videos.Count == 0;

    /// <summary>The picture chosen for this submenu's button, instead of the channel's.</summary>
    public string? PictureOverride
    {
        get => _pictureOverride;
        set => SetProperty(ref _pictureOverride, value);
    }

    public string Summary
    {
        get => _summary;
        set => SetProperty(ref _summary, value);
    }

    /// <summary>This submenu's color in the space gauge.</summary>
    public IBrush Tint
    {
        get => _tint;
        set => SetProperty(ref _tint, value);
    }

    public bool IsPreviewed
    {
        get => _isPreviewed;
        set => SetProperty(ref _isPreviewed, value);
    }

    public bool IsDropTarget
    {
        get => _isDropTarget;
        set => SetProperty(ref _isDropTarget, value);
    }

    public void ResetName() => _name.ResetToResolved();

    public void SetOriginalName(string name) => _name.ResolvedName = name;

    /// <summary>Puts back the original name if the box was left empty.</summary>
    public void FinishRename()
    {
        if (string.IsNullOrWhiteSpace(Name))
            ResetName();
    }

    internal string? NameOverride => _name.IsOverridden ? _name.DisplayName.Trim() : null;

    internal void Detach() => _name.PropertyChanged -= OnNameChanged;

    internal void NotifyVideosChanged() => OnPropertyChanged(nameof(IsEmpty));

    private void OnNameChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(OriginalName));
        OnPropertyChanged(nameof(IsRenamed));
        OnPropertyChanged(nameof(ResetTip));
    }
}

public sealed partial class QueuedVideoItem
{
    private string _menuId = string.Empty;
    private Bitmap? _thumbnail;
    private string? _thumbnailSource;
    private bool _isDragged;
    private bool _isDropTarget;

    /// <summary>
    /// The submenu this video was put in by hand. Empty means automatic: the submenu of its channel or playlist.
    /// </summary>
    public string MenuId
    {
        get => _menuId;
        set => SetProperty(ref _menuId, value);
    }

    public bool IsTitleEdited { get; set; }

    /// <summary>The title before the user changed it.</summary>
    public string OriginalTitle { get; set; } = string.Empty;

    public bool IsLocalFile => LocalVideo.IsLocalUrl(Url);

    /// <summary>Set once the link has been looked up, whether or not that worked.</summary>
    internal bool IsLookedUp { get; set; }

    /// <summary>True while the user types in the title, which a lookup must not replace then.</summary>
    internal bool IsBeingRenamed { get; private set; }

    internal void StartRenaming() => IsBeingRenamed = true;

    internal void FinishRenaming()
    {
        IsBeingRenamed = false;
        if (!IsTitleEdited && OriginalTitle.Length > 0)
            Title = OriginalTitle; // may have arrived meanwhile
    }

    /// <summary>Set when this turned out to be a list of videos that could not be unpacked.</summary>
    internal bool IsUnopenedPlaylist { get; set; }

    /// <summary>Why the link could not be read, so that it may still lead to a list of videos. Null once it was.</summary>
    internal string? ReadProblem { get; set; }

    /// <summary>Set when the lookup needs a tool that isn't installed yet.</summary>
    internal bool WaitsForTool { get; set; }

    /// <summary>How many playlists this video was unpacked from.</summary>
    internal int PlaylistDepth { get; init; }

    /// <summary>The submenu this video belongs to by itself.</summary>
    internal string AutomaticMenuKey
    {
        get
        {
            if (PlaylistUrl.Length > 0)
                return PlaylistUrl;
            if (!string.IsNullOrWhiteSpace(ChannelUrl))
                return ChannelUrl;
            var channel = Channel?.Trim();
            return string.IsNullOrWhiteSpace(channel) || MainWindowViewModel.IsHostnameLikeChannel(channel)
                ? MainWindowViewModel.ImportedVideos
                : channel;
        }
    }

    internal string MenuKey => MenuId.Length > 0 ? MenuId : AutomaticMenuKey;

    public string SourceLabel => IsLocalFile
        ? OperatingSystem.IsMacOS() ? "On this Mac" : "On this computer"
        : MainWindowViewModel.SiteName(Url) + (IsFromPlaylist ? " playlist" : "");

    /// <summary>The link without its scheme, or where the file is.</summary>
    public string Location
    {
        get
        {
            if (!IsLocalFile)
                return Url[(Url.IndexOf("://", StringComparison.Ordinal) + 3)..].Replace("www.", "");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return home.Length > 1 && SourcePath.StartsWith(home, StringComparison.Ordinal) ? "~" + SourcePath[home.Length..] : SourcePath;
        }
    }

    public string LengthLabel => MainWindowViewModel.FormatLength(TimeSpan.TryParse(Duration, out var length) ? length : TimeSpan.Zero);

    public string SizeLabel => IsEstimating || EstimatedSizeBytes <= 0
        ? "–"
        : (File.Exists(TranscodedPath) ? "" : "~") + MainWindowViewModel.FormatSize(EstimatedSizeBytes);

    public bool HasProblem => Status is "Failed" or "Can't read";

    public bool IsFinished => Progress >= 100;

    /// <summary>Whether this row is being dragged to another place.</summary>
    public bool IsDragged
    {
        get => _isDragged;
        set => SetProperty(ref _isDragged, value);
    }

    public bool IsDropTarget
    {
        get => _isDropTarget;
        set => SetProperty(ref _isDropTarget, value);
    }

    public Bitmap? Thumbnail
    {
        get
        {
            if (_thumbnailSource == ThumbnailPath)
                return _thumbnail;
            _thumbnailSource = ThumbnailPath;
            _thumbnail = null;
            try
            {
                if (File.Exists(ThumbnailPath))
                {
                    using var stream = File.OpenRead(ThumbnailPath);
                    _thumbnail = Bitmap.DecodeToWidth(stream, 160);
                }
            }
            catch (Exception)
            {
                // A picture that can't be read is shown as an empty frame.
            }
            return _thumbnail;
        }
    }

    protected override void OnPropertyChanged(string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        string[] dependents = propertyName switch
        {
            nameof(Title) => [nameof(EditableTitle)],
            nameof(Duration) => [nameof(LengthLabel)],
            nameof(EstimatedSizeBytes) or nameof(IsEstimating) => [nameof(SizeLabel)],
            nameof(Status) => [nameof(HasProblem), nameof(SizeLabel)],
            nameof(Progress) => [nameof(IsFinished)],
            nameof(ThumbnailPath) => [nameof(Thumbnail)],
            nameof(IsFromPlaylist) => [nameof(SourceLabel)],
            nameof(SourcePath) => [nameof(Location)],
            _ => [],
        };
        foreach (var name in dependents)
            base.OnPropertyChanged(name);
    }
}
