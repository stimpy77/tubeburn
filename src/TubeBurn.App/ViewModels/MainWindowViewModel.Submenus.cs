using System.Text.Json;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Media;
using TubeBurn.Domain;
using TubeBurn.Infrastructure;

namespace TubeBurn.App.ViewModels;

/// <summary>The disc's submenus, where its videos come from, and how much room they take.</summary>
public sealed partial class MainWindowViewModel
{
    internal const string ImportedVideos = "Imported Videos";
    private const string UntitledProject = "Untitled disc";
    private const string LegacyProjectName = "TubeBurn Project";
    private const string MainMenuKey = "main menu";
    private const string CustomKeyPrefix = "submenu:";

    private static readonly IBrush[] SubmenuTints =
        new[] { "#FF6A3D", "#FFB13D", "#5FB7A6", "#7FA7E8", "#C98BD9", "#D6D07A", "#E88FA0", "#8FC97A" }
            .Select(static color => (IBrush)new SolidColorBrush(Color.Parse(color))).ToArray();

    // What a saved project holds, besides its videos and submenus.
    internal static readonly HashSet<string> SavedProperties =
    [
        nameof(ProjectName), nameof(OutputFolder), nameof(SelectedVideoStandard), nameof(SelectedDiscType), nameof(SelectedVideoBitrate),
        nameof(SelectedWriteSpeed), nameof(SelectedAuthorBackend), nameof(SelectedBurnBackend), nameof(SelectedBurnDrive), nameof(MenuTitle),
        nameof(EndOfVideoGoToMenu), nameof(NormalizeResolution), nameof(NormalizeVignette), nameof(ForceWidescreen),
        nameof(SelectedFontFamily), nameof(SelectedFontSize), nameof(GroupPlaylistsAsChannels),
        nameof(BurnEnabled), nameof(EjectAfterBurn),
        nameof(YtDlpToolPath), nameof(FfmpegToolPath), nameof(DvdauthorToolPath), nameof(MkisofsToolPath), nameof(GrowisofsToolPath),
        nameof(ImgBurnToolPath), nameof(VlcToolPath), nameof(TsMuxerToolPath),
    ];

    private static readonly HashSet<string> MenuPictureProperties =
    [
        nameof(MenuTitle), nameof(SelectedFontFamily), nameof(SelectedFontSize), nameof(SelectedDiscType), nameof(SelectedVideoStandard),
    ];

    private readonly HashSet<QueuedVideoItem> _watchedItems = [];
    private string _projectName = UntitledProject;
    private bool _isEdited;
    private string? _savedState;
    private bool _isAdvanced = true;
    private int _batchDepth;
    private bool? _batchMarksEdited;
    private bool _isTidyingQueue;
    private SubmenuChoice _addTo = SubmenuChoice.Automatic;
    private IReadOnlyList<SpaceSegment> _spaceSegments = [];
    private string _spaceText = string.Empty;
    private string _totalLength = string.Empty;
    private bool _isOverCapacity;
    private string? _projectPath;

    /// <summary>Raised when the disc's menus would look different.</summary>
    public event Action? MenusChanged;

    /// <summary>The disc's submenus in the order they appear on it.</summary>
    public ObservableCollection<SubmenuGroup> Submenus { get; } = [];

    /// <summary>Where newly added videos go.</summary>
    public ObservableCollection<SubmenuChoice> AddToChoices { get; } = [SubmenuChoice.Automatic];

    public SubmenuChoice AddTo
    {
        get => _addTo;
        set => SetProperty(ref _addTo, value ?? SubmenuChoice.Automatic);
    }

    private string AddToSubmenuId => AddTo.Key;

    public string ProjectName
    {
        get => _projectName;
        set => SetProperty(ref _projectName, string.IsNullOrWhiteSpace(value) ? UntitledProject : value);
    }

    public bool HasDefaultName => ProjectName == UntitledProject;

    /// <summary>True when there are changes that have not been saved.</summary>
    public bool IsEdited
    {
        get => _isEdited;
        private set
        {
            if (value)
                EditCount++;
            else
                _savedState = CurrentState();
            SetProperty(ref _isEdited, value);
        }
    }

    /// <summary>What a project file would hold now.</summary>
    private string CurrentState() => JsonSerializer.Serialize(BuildProject(forSaving: true));

    /// <summary>Whether saving would make a difference. Changes that were undone don't count.</summary>
    public bool CheckForChanges()
    {
        if (IsEdited && CurrentState() == _savedState)
            IsEdited = false;
        return IsEdited;
    }

    /// <summary>For updates that TubeBurn makes by itself, such as listing the drives. They are no reason to save.</summary>
    private void UpdateWithoutEditing(Action update)
    {
        var wasEdited = IsEdited;
        update();
        if (!wasEdited)
            IsEdited = false;
    }

    /// <summary>Goes up with every change, to tell whether anything changed while saving.</summary>
    public int EditCount { get; private set; }

    public void MarkSaved() => IsEdited = false;

    /// <param name="project">What was written.</param>
    /// <param name="editCount">The <see cref="EditCount"/> of that moment.</param>
    public void MarkSaved(TubeBurnProject project, int editCount)
    {
        if (EditCount == editCount)
        {
            MarkSaved();
            return;
        }
        // Something changed while the file was being written, perhaps back to what was saved before.
        _savedState = JsonSerializer.Serialize(project);
        IsEdited = true;
        CheckForChanges();
    }

    /// <summary>The file this project was opened from or saved to, which Save writes to again.</summary>
    public string? ProjectPath
    {
        get => _projectPath;
        set
        {
            if (!SetProperty(ref _projectPath, value))
                return;
            OnPropertyChanged(nameof(HasProjectFile));
            OnPropertyChanged(nameof(SaveTip));
        }
    }

    /// <summary>Changes when another project is opened or started.</summary>
    public int ProjectNumber { get; private set; }

    public bool HasProjectFile => ProjectPath is not null;

    public string SaveTip => ProjectPath is null ? "Save this project to a file" : $"Save to {ProjectPath}";

    public bool IsAdvanced
    {
        get => _isAdvanced;
        set
        {
            if (SetProperty(ref _isAdvanced, value))
                OnPropertyChanged(nameof(IsBasic));
        }
    }

    public bool IsBasic
    {
        get => !IsAdvanced;
        set => IsAdvanced = IsAdvanced && !value; // a button that goes off follows the other one, it decides nothing
    }

    /// <summary>For the button of the Advanced view.</summary>
    public bool IsAdvancedChosen
    {
        get => IsAdvanced;
        set => IsAdvanced = IsAdvanced || value;
    }

    public bool HasVideos => Queue.Count > 0;

    public bool IsListEmpty => Submenus.Count == 0;

    public string ListSummary => Queue.Count == 0
        ? string.Empty
        : $"{CountOf(Queue.Count, "video")} in {CountOf(Submenus.Count(static menu => !menu.IsEmpty), "submenu")}";

    // ---- choices shown differently than they are stored ----

    public bool EndOfVideoPlayNext
    {
        get => !EndOfVideoGoToMenu;
        set => EndOfVideoGoToMenu = !value;
    }

    public int EndOfVideoIndex
    {
        get => EndOfVideoGoToMenu ? 1 : 0;
        set { if (value >= 0) EndOfVideoGoToMenu = value == 1; }
    }

    public bool ShowBasicProgress => IsBusy && IsBasic;

    public string ProgressOrLength => IsBusy ? $"{OverallProgress:0}% done" : TotalLength;

    public bool IsDvd5
    {
        get => ParseMediaKind(SelectedDiscType) == DiscMediaKind.Dvd5;
        set { if (value) SelectedDiscType = DiscMediaKind.Dvd5.DisplayName; }
    }

    public bool IsDvd9
    {
        get => ParseMediaKind(SelectedDiscType) == DiscMediaKind.Dvd9;
        set { if (value) SelectedDiscType = DiscMediaKind.Dvd9.DisplayName; }
    }

    public bool IsBluray
    {
        get => ParseMediaKind(SelectedDiscType).IsBluray;
        set { if (value) SelectedDiscType = DiscMediaKind.Bd25.DisplayName; }
    }

    /// <summary>Position on a slider from smallest files to best picture.</summary>
    public double QualityLevel
    {
        get => VideoBitrates.Count - 1 - Math.Max(0, VideoBitrates.IndexOf(SelectedVideoBitrate));
        set => SelectedVideoBitrate = VideoBitrates[Math.Clamp(VideoBitrates.Count - 1 - (int)Math.Round(value), 0, VideoBitrates.Count - 1)];
    }

    public IReadOnlyList<string> NarrowVideoChoices { get; } = ["Black bars", "Blurred sides if mixed", "Blurred sides always"];

    /// <summary>What fills the screen beside 4:3 and upright videos.</summary>
    public string NarrowVideoChoice
    {
        get => NarrowVideoChoices[ForceWidescreen ? 2 : NormalizeResolution ? 1 : 0];
        set
        {
            if (value is null)
                return;
            ForceWidescreen = value == NarrowVideoChoices[2];
            NormalizeResolution = value != NarrowVideoChoices[0];
        }
    }

    public bool CanDarkenSides => ForceWidescreen || NormalizeResolution;

    public bool HasAddToChoices => AddToChoices.Count > 1;

    private IEnumerable<string> MissingTools => ToolStatuses
        .Where(tool => !tool.IsAvailable && (tool.Name is "yt-dlp" or "ffmpeg" || tool.Name is "tsMuxeR" && IsBluray))
        .Select(static tool => tool.Name);

    public bool HasMissingTools => MissingTools.Any();

    /// <summary>The missing tools that TubeBurn can install here. A tool with a path of the user's own is left to the user.</summary>
    public IEnumerable<string> InstallableTools => MissingTools.Where(tool =>
        ToolInstaller.CanInstall(tool) &&
        string.IsNullOrWhiteSpace(tool switch { "yt-dlp" => YtDlpToolPath, "ffmpeg" => FfmpegToolPath, _ => TsMuxerToolPath }));

    public bool CanInstallTools => InstallableTools.Any();

    public string MissingToolsText => $"{string.Join(" and ", MissingTools)} not found. " +
        "TubeBurn needs yt-dlp for online videos, ffmpeg for every disc and tsMuxeR for Blu-ray.";

    // ---- space on the disc ----

    public IReadOnlyList<SpaceSegment> SpaceSegments
    {
        get => _spaceSegments;
        private set => SetProperty(ref _spaceSegments, value);
    }

    public string SpaceText
    {
        get => _spaceText;
        private set => SetProperty(ref _spaceText, value);
    }

    public string TotalLength
    {
        get => _totalLength;
        private set => SetProperty(ref _totalLength, value);
    }

    public bool IsOverCapacity
    {
        get => _isOverCapacity;
        private set => SetProperty(ref _isOverCapacity, value);
    }

    private void RefreshSpace()
    {
        var capacity = ParseMediaKind(SelectedDiscType).CapacityBytes;
        var used = Queue.Sum(static item => item.EstimatedSizeBytes);
        var isEstimate = Queue.Any(static item => !File.Exists(item.TranscodedPath));
        var room = Math.Abs(capacity - used);
        IsOverCapacity = used > capacity;
        SpaceText = Queue.Count == 0
            ? $"{FormatSize(capacity)} free"
            : Queue.Any(static item => item.IsEstimating)
                ? $"Reading {CountOf(Queue.Count(static item => item.IsEstimating), "video")}..."
                : IsOverCapacity
                    ? $"{FormatSize(used)}, which is {FormatSize(room)} too much. Lower the picture quality or remove videos."
                    : $"{FormatSize(used)} of {FormatSize(capacity)}, {FormatSize(room)} left{(isEstimate ? " (estimate)" : "")}";
        TotalLength = Queue.Count == 0 ? string.Empty : FormatLength(LengthOf(Queue));

        for (var i = 0; i < Submenus.Count; i++)
        {
            var menu = Submenus[i];
            menu.Tint = SubmenuTints[i % SubmenuTints.Length];
            menu.Summary = menu.IsEmpty
                ? "No videos yet"
                : $"{CountOf(menu.Videos.Count, "video")}, {FormatLength(LengthOf(menu.Videos))}, {FormatSize(menu.Videos.Sum(static item => item.EstimatedSizeBytes))}";
        }

        var whole = (double)Math.Max(capacity, used);
        SpaceSegments = Submenus
            .Select(menu => new SpaceSegment(menu.Tint, menu.Videos.Sum(static item => item.EstimatedSizeBytes) / whole))
            .Where(static segment => segment.Share > 0)
            .ToList();
    }

    private static TimeSpan LengthOf(IEnumerable<QueuedVideoItem> items) =>
        items.Aggregate(TimeSpan.Zero, static (sum, item) => sum + ParseDuration(item.Duration));

    internal static string CountOf(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    internal static string FormatLength(TimeSpan length) => length <= TimeSpan.Zero
        ? "–"
        : length.TotalHours >= 1 ? $"{(int)length.TotalHours}:{length:mm\\:ss}" : $"{length.Minutes}:{length.Seconds:00}";

    internal static string FormatSize(long bytes) => bytes >= 1_000_000_000
        ? $"{bytes / 1e9:0.0#} GB"
        : $"{bytes / 1e6:0} MB";

    // ---- links and files ----

    /// <summary>Reads a line as a web link, adding a missing "https://". Null if it isn't one.</summary>
    internal static string? AsWebUrl(string? line)
    {
        line = line?.Trim() ?? string.Empty;
        if (line.Length == 0 || line.Any(char.IsWhiteSpace))
            return null;
        if (!line.Contains("://", StringComparison.Ordinal))
        {
            var host = line.Split('/', '?')[0].Split(':')[0];
            if (!host.Contains('.') || Uri.CheckHostName(host) != UriHostNameType.Dns)
                return null;
            line = "https://" + line;
        }
        if (!Uri.TryCreate(line, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return null;
        // Capitals matter in a link, except in the site's name.
        var start = line.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = line.IndexOfAny(['/', '?', '#'], start);
        end = end < 0 ? line.Length : end;
        return line[start..end].Contains('@') ? line : line[..end].ToLowerInvariant() + line[end..];
    }

    /// <summary>Reads a line as a file on this computer. Null if there is no such file.</summary>
    internal static string? AsLocalPath(string line)
    {
        var path = line.Trim().Trim('"', '\'');
        if (LocalVideo.IsLocalUrl(path) && Uri.TryCreate(path, UriKind.Absolute, out var uri))
            path = uri.LocalPath;
        else if (path.StartsWith("~/", StringComparison.Ordinal))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        return Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
    }

    /// <summary>The site a link leads to, by name where it is well known.</summary>
    internal static string SiteName(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return string.Empty;
        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        return host switch
        {
            "youtube.com" or "m.youtube.com" or "music.youtube.com" or "youtu.be" => "YouTube",
            "vimeo.com" or "player.vimeo.com" => "Vimeo",
            _ => host,
        };
    }

    /// <summary>Adds videos from this computer and returns how many were new. The files stay where they are.</summary>
    public int AddLocalFiles(IEnumerable<string> paths, string menuId = "")
    {
        var existing = new HashSet<string>(Queue.Select(static item => item.Url), StringComparer.Ordinal);
        var usedNames = UsedFileNames();
        var added = 0;
        foreach (var path in paths)
        {
            var url = LocalVideo.UrlFor(path);
            if (!existing.Add(url))
                continue;
            var baseName = EnsureUniqueSlug(CreateLocalBaseName(path, url), usedNames);
            usedNames.Add(baseName);
            Queue.Add(new QueuedVideoItem
            {
                Url = url,
                Title = Path.GetFileNameWithoutExtension(path),
                OriginalTitle = Path.GetFileNameWithoutExtension(path),
                Status = "Reading file",
                SourcePath = path,
                TranscodedPath = Path.Combine(OutputFolder, "transcoded", $"{baseName}{TranscodedExtension}"),
                MenuId = menuId,
                IsEstimating = true,
            });
            added++;
        }
        RefreshMetrics();
        return added;
    }

    /// <summary>A plain name for files made from a local video. Some tools stumble over quotes and symbols.</summary>
    private static string CreateLocalBaseName(string path, string url)
    {
        var stem = new string(Path.GetFileNameWithoutExtension(path).ToLowerInvariant()
            .Select(static ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').Take(40).ToArray());
        stem = string.Join('-', stem.Split('-', StringSplitOptions.RemoveEmptyEntries));
        return $"local-{(stem.Length > 0 ? stem + "-" : "")}{ComputeShortHash(url)}";
    }

    /// <summary>Fills in what a link's site or a file says about a video.</summary>
    public void ApplyMetadata(QueuedVideoItem item, YtDlpMetadata metadata, string? thumbnailPath)
    {
        if (!Queue.Contains(item))
            return; // removed, or another project was opened, while this was being looked up
        using var batch = BatchMenuChanges(markEdited: null);
        // A video that is already in a channel's submenu stays there.
        if (item.ChannelUrl.Length == 0 && AsWebUrl(metadata.ChannelUrl) is { } channelUrl)
        {
            var name = item.PlaylistUrl.Length == 0 ? item.AutomaticMenuKey : ImportedVideos;
            item.ChannelUrl = channelUrl;
            if (!IsKey(name, ImportedVideos))
                IdentifyChannel(name, channelUrl);
        }
        ApplyResolvedMetadata(item, metadata.Title, metadata.Channel, metadata.DurationSeconds, metadata.AspectRatio);
        if (thumbnailPath is not null)
            item.ThumbnailPath = thumbnailPath;
        if (item.IsEstimating)
            UseDefaultEstimate(item, "The site doesn't say how long this video is.");
    }

    /// <summary>Counts a video of unknown length as ten minutes.</summary>
    public void UseDefaultEstimate(QueuedVideoItem item, string detail, bool isProblem = false)
    {
        item.EstimatedSizeBytes = EstimateSizeFromBitrate(ParseVideoBitrate(SelectedVideoBitrate));
        item.IsEstimating = false;
        item.Status = isProblem ? "Can't read" : "Ready";
        item.Detail = detail;
        RefreshMetrics();
    }

    /// <summary>Puts a playlist's videos in place of the link that led to them, and returns how many were new.</summary>
    public int ReplaceWithPlaylist(QueuedVideoItem item, PlaylistResolution playlist)
    {
        var index = Queue.IndexOf(item);
        if (index < 0)
            return 0;
        using var batch = BatchMenuChanges();
        // In a submenu of the user's own, the videos take the link's place among the others.
        var menuVideos = item.MenuId.Length > 0 ? MenuOf(item)?.Videos : null;
        var place = menuVideos?.IndexOf(item) ?? -1;
        menuVideos?.Remove(item);
        Queue.RemoveAt(index);
        var existing = new HashSet<string>(Queue.Select(static queued => queued.Url), StringComparer.Ordinal);
        var usedNames = UsedFileNames();
        var added = 0;
        foreach (var url in playlist.VideoUrls.Where(existing.Add))
        {
            var video = CreateOnlineItem(url, usedNames, item.PlaylistDepth + 1);
            video.MenuId = item.MenuId;
            if (GroupPlaylistsAsChannels)
            {
                video.PlaylistUrl = item.IsFromPlaylist ? item.PlaylistUrl : playlist.PlaylistUrl;
                video.PlaylistTitle = item.IsFromPlaylist ? item.PlaylistTitle : playlist.Title;
                video.PlaylistThumbnailPath = item.IsFromPlaylist ? item.PlaylistThumbnailPath : playlist.ThumbnailPath;
            }
            if (place >= 0)
                menuVideos!.Insert(place + added, video);
            Queue.Insert(index + added++, video);
        }
        return added;
    }

    /// <summary>Redraws the preview after a change, without a message when there is nothing to show.</summary>
    public void RefreshMenuPreview()
    {
        if (Queue.Count > 0 || HasPreviewPages)
        {
            var status = BuildStatus;
            GenerateMenuPreview();
            BuildStatus = status;
        }
    }

    // ---- submenus ----

    internal static string MenuKeyOf(ChannelProject channel) =>
        !string.IsNullOrWhiteSpace(channel.ChannelUrl) ? channel.ChannelUrl : channel.Name;

    public SubmenuGroup AddSubmenu(string name = "New submenu")
    {
        var taken = Submenus.Select(static menu => menu.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unique = name;
        for (var number = 2; taken.Contains(unique); number++)
            unique = $"{name} {number}";
        var key = $"{CustomKeyPrefix}{Guid.NewGuid():N}";
        var menu = new SubmenuGroup(key, SubmenuKind.Custom, NameEntryFor(key, unique));
        Submenus.Add(menu);
        SyncSubmenus();
        IsEdited = true;
        return menu;
    }

    /// <summary>Removes a submenu. Its videos go back to the submenus they came from, or leave the disc too.</summary>
    public void RemoveSubmenu(SubmenuGroup menu, bool withVideos)
    {
        using var batch = BatchMenuChanges();
        foreach (var item in menu.Videos.ToList())
        {
            if (withVideos)
                Queue.Remove(item);
            else
                item.MenuId = string.Empty;
        }
        Submenus.Remove(menu);
        menu.Detach();
        if (AddTo.Key == menu.Key)
            AddTo = SubmenuChoice.Automatic;
    }

    public void MoveSubmenu(SubmenuGroup menu, int direction)
    {
        var index = Submenus.IndexOf(menu);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= Submenus.Count)
            return;
        Submenus.Move(index, target);
        SyncSubmenus();
        IsEdited = true;
    }

    /// <summary>Puts a video in another submenu. An empty key returns it to its channel's or playlist's own.</summary>
    public void MoveToSubmenu(QueuedVideoItem item, string menuKey) =>
        item.MenuId = string.Equals(menuKey, item.AutomaticMenuKey, StringComparison.OrdinalIgnoreCase) ? string.Empty : menuKey;

    /// <summary>Moves a video up or down within its submenu.</summary>
    public void MoveQueueItem(QueuedVideoItem item, int direction)
    {
        var menu = MenuOf(item);
        var target = (menu?.Videos.IndexOf(item) ?? -1) + direction;
        if (menu is null || target < 0 || target >= menu.Videos.Count)
            return;
        Queue.Move(Queue.IndexOf(item), Queue.IndexOf(menu.Videos[target]));
    }

    /// <summary>Moves a video to where another one is, or to the end of a submenu.</summary>
    public void DropVideo(QueuedVideoItem item, SubmenuGroup menu, QueuedVideoItem? onto)
    {
        if (ReferenceEquals(item, onto))
            return;
        if (MenuOf(item) != menu)
            MoveToSubmenu(item, menu.Key); // to its end
        Queue.Move(Queue.IndexOf(item), Queue.IndexOf(onto ?? menu.Videos[^1]));
    }

    public SubmenuGroup? MenuOf(QueuedVideoItem item) => Submenus.FirstOrDefault(menu => menu.Videos.Contains(item));

    /// <summary>
    /// Older projects know some channels only by name. Once the address of one is known, its submenu keeps
    /// its videos, name, picture and place.
    /// </summary>
    private void IdentifyChannel(string name, string channelUrl)
    {
        foreach (var item in Queue)
        {
            if (item.ChannelUrl.Length == 0 && item.PlaylistUrl.Length == 0 && IsKey(item.AutomaticMenuKey, name))
                item.ChannelUrl = channelUrl;
            if (IsKey(item.MenuId, name))
                item.MenuId = IsKey(item.AutomaticMenuKey, channelUrl) ? string.Empty : channelUrl;
        }

        if (Submenus.FirstOrDefault(menu => IsKey(menu.Key, name)) is not { } old)
            return;
        var entry = NameEntryFor(channelUrl, old.OriginalName);
        if (old.NameOverride is { } renamed)
        {
            if (!entry.IsOverridden)
                entry.DisplayName = renamed;
        }
        if (Submenus.FirstOrDefault(menu => IsKey(menu.Key, channelUrl)) is { } existing)
        {
            existing.PictureOverride ??= old.PictureOverride;
            return; // the old one goes once it is empty
        }
        old.Detach();
        Submenus[Submenus.IndexOf(old)] = new SubmenuGroup(channelUrl, old.Kind, entry) { PictureOverride = old.PictureOverride };
    }

    private void RestoreSubmenus(IReadOnlyList<ChannelProject> channels)
    {
        foreach (var channel in channels.Where(static channel => !string.IsNullOrWhiteSpace(channel.Name)))
        {
            var key = MenuKeyOf(channel);
            var name = NameEntryFor(key, channel.Name);
            if (channel.ChannelNameOverride is not null)
                name.DisplayName = channel.ChannelNameOverride;
            if (channel.Kind == SubmenuKind.Custom || Queue.Any(item => IsKey(item.MenuKey, key)))
                Submenus.Add(new SubmenuGroup(key, KindOf(key, channel.Kind), name) { PictureOverride = channel.PictureOverride });
        }
    }

    private SubmenuKind KindOf(string key, SubmenuKind known = SubmenuKind.Channel) =>
        known != SubmenuKind.Channel ? known
        : key.StartsWith(CustomKeyPrefix, StringComparison.Ordinal) ? SubmenuKind.Custom
        : Queue.Any(item => IsKey(item.PlaylistUrl, key)) || IsYouTubePlaylistUrl(key) ? SubmenuKind.Playlist
        : SubmenuKind.Channel;

    private ChannelOverrideEntry NameEntryFor(string key, string name)
    {
        var entry = ChannelOverrides.FirstOrDefault(candidate => IsKey(candidate.ChannelUrl, key));
        if (entry is null)
            ChannelOverrides.Add(entry = new ChannelOverrideEntry(key, name));
        return entry;
    }

    private static bool IsKey(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The name of the channel or playlist behind a submenu. Null while still unknown.</summary>
    private static string? OriginalNameOf(string key, IEnumerable<QueuedVideoItem> items)
    {
        var native = items.Where(item => IsKey(item.AutomaticMenuKey, key)).ToList();
        if (native.Count == 0)
            return null;
        if (IsKey(native[0].PlaylistUrl, key))
            return native.Select(static item => item.PlaylistTitle).FirstOrDefault(static title => !string.IsNullOrWhiteSpace(title)) ?? "Playlist";
        return native.Select(static item => item.Channel?.Trim())
            .FirstOrDefault(static name => !string.IsNullOrWhiteSpace(name) && !IsHostnameLikeChannel(name));
    }

    private IReadOnlyList<ChannelProject> BuildChannels(bool forSaving) => Submenus
        .Where(menu => forSaving && menu.IsCustom || !menu.IsEmpty)
        .Select(menu =>
        {
            var native = menu.Videos.Where(item => IsKey(item.AutomaticMenuKey, menu.Key)).ToList();
            var firstThumbnail = First(menu.Videos, static item => item.ThumbnailPath) ?? string.Empty;
            var isPlaylist = menu.Kind == SubmenuKind.Playlist;
            var banner = First(native, item => isPlaylist ? item.PlaylistThumbnailPath : item.ChannelBannerPath) ?? firstThumbnail;
            var avatar = First(native, item => isPlaylist ? item.PlaylistThumbnailPath : item.ChannelAvatarPath) ?? firstThumbnail;
            if (!forSaving && File.Exists(menu.PictureOverride))
                banner = avatar = menu.PictureOverride;

            return new ChannelProject(
                menu.IsCustom ? menu.Name : menu.OriginalName,
                banner,
                avatar,
                menu.Videos.Select(ToVideoSource).ToList(),
                menu.Key,
                menu.IsCustom ? null : menu.NameOverride,
                menu.Kind,
                menu.PictureOverride);
        })
        .ToList();

    private static string? First(IEnumerable<QueuedVideoItem> items, Func<QueuedVideoItem, string> pathOf) =>
        items.Select(pathOf).FirstOrDefault(static path => !string.IsNullOrWhiteSpace(path));

    // ---- keeping the submenus in step with the videos ----

    private void OnQueueChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isTidyingQueue)
            return;
        SyncSubmenus();
        IsEdited = true;
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(QueuedVideoItem.MenuId):
                IsEdited = true;
                SyncSubmenus();
                break;
            case nameof(QueuedVideoItem.Channel) or nameof(QueuedVideoItem.ChannelUrl)
                or nameof(QueuedVideoItem.PlaylistUrl) or nameof(QueuedVideoItem.PlaylistTitle):
                SyncSubmenus();
                break;
            case nameof(QueuedVideoItem.Title):
                if (sender is QueuedVideoItem { IsTitleEdited: true })
                    IsEdited = true;
                NotifyMenusChanged();
                break;
            case nameof(QueuedVideoItem.ThumbnailPath) or nameof(QueuedVideoItem.ChannelBannerPath)
                or nameof(QueuedVideoItem.ChannelAvatarPath) or nameof(QueuedVideoItem.PlaylistThumbnailPath):
                NotifyMenusChanged();
                break;
        }
    }

    private void OnSubmenuChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SubmenuGroup.Name) or nameof(SubmenuGroup.PictureOverride))
        {
            IsEdited = true;
            RefreshAddToChoices();
            NotifyMenusChanged();
        }
    }

    private void OnOwnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null)
            return;
        if (SavedProperties.Contains(e.PropertyName))
        {
            IsEdited = true;
            if (_batchDepth == 0)
                CheckForChanges();
        }
        if (MenuPictureProperties.Contains(e.PropertyName))
            NotifyMenusChanged();
        string[] dependents = e.PropertyName switch
        {
            nameof(EndOfVideoGoToMenu) => [nameof(EndOfVideoPlayNext), nameof(EndOfVideoIndex)],
            nameof(IsBusy) => [nameof(ShowBasicProgress), nameof(ProgressOrLength)],
            nameof(IsAdvanced) => [nameof(ShowBasicProgress), nameof(IsAdvancedChosen)],
            nameof(OverallProgress) or nameof(TotalLength) => [nameof(ProgressOrLength)],
            nameof(SelectedDiscType) => [nameof(IsDvd5), nameof(IsDvd9), nameof(IsBluray), nameof(QualityLevel), nameof(MissingToolsText), nameof(HasMissingTools), nameof(CanInstallTools)],
            nameof(SelectedVideoBitrate) => [nameof(QualityLevel)],
            nameof(ForceWidescreen) or nameof(NormalizeResolution) => [nameof(NarrowVideoChoice), nameof(CanDarkenSides)],
            _ => [],
        };
        foreach (var name in dependents)
            OnPropertyChanged(name);
    }

    private void NotifyMenusChanged()
    {
        if (_batchDepth == 0)
            MenusChanged?.Invoke();
    }

    /// <summary>Holds off updating the submenus until disposed.</summary>
    /// <param name="markEdited">Whether the project then has unsaved changes; null leaves that as it was.</param>
    private MenuBatch BatchMenuChanges(bool? markEdited = true)
    {
        _batchDepth++;
        _batchMarksEdited ??= markEdited;
        return new MenuBatch(this);
    }

    private sealed class MenuBatch(MainWindowViewModel owner) : IDisposable
    {
        public void Dispose()
        {
            if (--owner._batchDepth > 0)
                return;
            owner.SyncSubmenus();
            owner.RefreshMetrics();
            owner.IsEdited = owner._batchMarksEdited ?? owner.IsEdited;
            owner._batchMarksEdited = null;
        }
    }

    private void SyncSubmenus()
    {
        if (_batchDepth > 0)
            return;

        foreach (var gone in _watchedItems.Except(Queue).ToList())
        {
            gone.PropertyChanged -= OnItemChanged;
            _watchedItems.Remove(gone);
        }
        foreach (var item in Queue.Where(_watchedItems.Add))
            item.PropertyChanged += OnItemChanged;

        var videosByKey = Queue
            .GroupBy(static item => item.MenuKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.ToList(), StringComparer.OrdinalIgnoreCase);

        for (var i = Submenus.Count - 1; i >= 0; i--)
        {
            if (Submenus[i].IsCustom || videosByKey.ContainsKey(Submenus[i].Key))
                continue;
            Submenus[i].Detach();
            Submenus.RemoveAt(i);
        }

        foreach (var (key, videos) in videosByKey)
        {
            var originalName = OriginalNameOf(key, videos);
            var menu = Submenus.FirstOrDefault(candidate => IsKey(candidate.Key, key));
            if (menu is null)
            {
                menu = new SubmenuGroup(key, KindOf(key), NameEntryFor(key, originalName ?? ImportedVideos));
                // A new submenu goes before the first one whose videos come later.
                var firstVideo = Queue.IndexOf(videos[0]);
                var position = Submenus.ToList().FindIndex(other =>
                    videosByKey.TryGetValue(other.Key, out var others) && Queue.IndexOf(others[0]) > firstVideo);
                Submenus.Insert(position < 0 ? Submenus.Count : position, menu);
            }
            if (originalName is not null)
                menu.SetOriginalName(originalName);
        }

        foreach (var menu in Submenus)
        {
            menu.PropertyChanged -= OnSubmenuChanged;
            menu.PropertyChanged += OnSubmenuChanged;
            // Videos that just arrived go after the ones already there.
            var videos = (videosByKey.GetValueOrDefault(menu.Key) ?? []).OrderBy(item => menu.Videos.Contains(item) ? 0 : 1).ToList();
            if (!menu.Videos.SequenceEqual(videos))
                Rearrange(menu.Videos, videos);
            menu.NotifyVideosChanged();
        }

        // Keep the flat list in the order of the disc.
        _isTidyingQueue = true;
        Rearrange(Queue, Submenus.SelectMany(static menu => menu.Videos).ToList());
        _isTidyingQueue = false;

        RefreshAddToChoices();
        RefreshSpace();
        OnPropertyChanged(nameof(HasVideos));
        OnPropertyChanged(nameof(IsListEmpty));
        OnPropertyChanged(nameof(ListSummary));
        NotifyMenusChanged();
    }

    /// <summary>Makes a list equal to another with as few changes as practical, so the rows on screen survive.</summary>
    private static void Rearrange(ObservableCollection<QueuedVideoItem> list, IReadOnlyList<QueuedVideoItem> wanted)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(list[i]))
                list.RemoveAt(i);
        }
        for (var i = 0; i < wanted.Count; i++)
        {
            var current = list.IndexOf(wanted[i]);
            if (current < 0)
                list.Insert(i, wanted[i]);
            else if (current != i)
                list.Move(current, i);
        }
    }

    private void RefreshAddToChoices()
    {
        var menus = Submenus.Where(static menu => menu.IsCustom).ToList();
        for (var i = AddToChoices.Count - 1; i > 0; i--)
        {
            if (menus.All(menu => menu.Key != AddToChoices[i].Key))
                AddToChoices.RemoveAt(i);
        }
        foreach (var menu in menus)
        {
            var choice = AddToChoices.FirstOrDefault(known => known.Key == menu.Key);
            if (choice is null)
                AddToChoices.Add(choice = new SubmenuChoice(menu.Key));
            choice.Name = menu.Name;
        }
        if (!AddToChoices.Contains(AddTo))
            AddTo = SubmenuChoice.Automatic;
        OnPropertyChanged(nameof(HasAddToChoices));
    }

    // ---- never deleting the user's own files ----

    /// <summary>Files on this computer that the project uses but TubeBurn did not make.</summary>
    private HashSet<string> OriginalFiles() => Queue
        .Where(static item => item.IsLocalFile)
        .Select(static item => item.SourcePath)
        .Concat(Submenus.Select(static menu => menu.PictureOverride ?? string.Empty))
        .Where(static path => path.Length > 0)
        .Select(MadeFiles.RealPath)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Clears the output folder after a disc is burned: only files that TubeBurn made, since the folder is
    /// chosen by the user and may hold other things. The finished disc in ".tubeburn" stays for burning again.
    /// </summary>
    public void ClearBuildFiles(string outputFolder)
    {
        var madeFiles = new MadeFiles(outputFolder);
        foreach (var name in new[] { "downloads", "transcoded", "thumbnails", "channels", "playlist-thumbnails" })
            madeFiles.Delete(name, OriginalFiles());
    }
}

/// <summary>A place to put videos: a custom submenu, or wherever they belong by themselves.</summary>
public sealed class SubmenuChoice(string key, string name = "") : ObservableObject
{
    public static readonly SubmenuChoice Automatic = new(string.Empty, "Automatic");

    private string _name = name;

    public string Key { get; } = key;

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public override string ToString() => Name;
}

/// <summary>A part of the space gauge.</summary>
public sealed record SpaceSegment(IBrush Brush, double Share);
