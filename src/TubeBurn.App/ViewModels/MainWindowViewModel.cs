using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;
using TubeBurn.Infrastructure;

namespace TubeBurn.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly SolidColorBrush _doneBrush = new(Color.Parse("#5FB7A6"));
    private readonly SolidColorBrush _activeBrush = new(Color.Parse("#FF6A3D"));
    private readonly SolidColorBrush _pendingBrush = new(Color.Parse("#6E675F"));
    private readonly SolidColorBrush _missingBrush = new(Color.Parse("#FF6B6B"));
    private readonly SolidColorBrush _availableBrush = new(Color.Parse("#5FB7A6"));

    private string _pendingUrls = string.Empty;
    private string _outputFolder = string.Empty;
    private string _selectedVideoStandard = "NTSC";
    private string _selectedDiscType = "DVD-5";
    private string _selectedWriteSpeed = "8x";
    private static readonly ReadOnlyCollection<string> DvdBitrates = new(["Max (~6 Mbps)", "~5 Mbps", "~4 Mbps", "~3 Mbps", "~2 Mbps"]);
    private static readonly ReadOnlyCollection<string> BlurayBitrates = new(["Max (~24 Mbps)", "~16 Mbps", "~12 Mbps", "~8 Mbps", "~5 Mbps"]);
    private const string DefaultBlurayBitrate = "~12 Mbps"; // about 4.5 hours on a disc
    private string _selectedVideoBitrate = "Max (~6 Mbps)";
    private int _baselineBitrateKbps = 6000;
    private string _buildStatus = "Ready";
    private string _currentStage = "Idle";
    private BackendOption? _selectedAuthorBackend;
    private BackendOption? _selectedBurnBackend;
    private string _ytDlpToolPath = string.Empty;
    private string _ffmpegToolPath = string.Empty;
    private string _dvdauthorToolPath = string.Empty;
    private string _mkisofsToolPath = string.Empty;
    private string _growisofsToolPath = string.Empty;
    private string _imgBurnToolPath = string.Empty;
    private string _vlcToolPath = string.Empty;
    private string _tsMuxerToolPath = string.Empty;
    private string _selectedBurnDrive = AutoBurnDriveLabel;
    private bool _burnEnabled = true;
    private bool _ejectAfterBurn = true;
    private bool _endOfVideoGoToMenu = false;   // default: end of video → play next video
    private bool _nextChapterPlayNext = true;   // default: >>| → play next video
    private string _lastAuthoredWorkingDirectory = string.Empty;
    private string _lastFailureDetail = string.Empty;
    private string _logFilePath = string.Empty;
    private double _overallProgress;
    private bool _isBusy;
    private Bitmap? _menuPreviewImage;
    private string _menuPreviewLabel = string.Empty;
    private List<(MenuPage Page, string MenuKey)> _previewPages = new();
    private int _previewPageIndex;
    private bool _isPreviewBusy;
    private bool _isMetadataBusy;
    private string _menuTitle = "Select Channel";
    private bool _normalizeResolution;
    private bool _normalizeVignette = true;
    private bool _forceWidescreen;
    private string _selectedFontFamily = "Open Sans SemiCondensed";
    private int _selectedFontSize = 24;
    private bool _groupPlaylistsAsChannels = true;

    public MainWindowViewModel()
    {
        Title = "TubeBurn";
        Subtitle = "Queue URLs, inspect tool readiness, save or load project state, and build DVDs and Blu-ray discs from one place.";

        VideoStandards = new ReadOnlyCollection<string>(new List<string> { "NTSC", "PAL" });
        DiscTypes = new ReadOnlyCollection<string>(Enum.GetValues<DiscMediaKind>().Select(kind => kind.DisplayName).ToList());
        WriteSpeeds = new ReadOnlyCollection<string>(new List<string> { "1x", "2x", "3x", "4x", "8x", "12x", "16x" });
        AuthorBackends = new ObservableCollection<BackendOption>
        {
            new() { Label = "Native", Value = "NativePort", IsEnabled = true },
            new() { Label = "dvdauthor (no menus)", Value = "ExternalBridge", IsEnabled = false },
        };
        BurnBackends = OperatingSystem.IsMacOS()
            ? new ObservableCollection<BackendOption>
            {
                new() { Label = "Native (drutil)", Value = "Drutil", IsEnabled = false },
            }
            : new ObservableCollection<BackendOption>
            {
                new() { Label = "Native (IMAPI2)", Value = "Imapi2", IsEnabled = true },
                new() { Label = "Native (SPTI)", Value = "Spti", IsEnabled = false },
                new() { Label = "External (ImgBurn)", Value = "ImgBurn", IsEnabled = false },
            };
        _selectedAuthorBackend = AuthorBackends[0];
        _selectedBurnBackend = BurnBackends[0];
        FontFamilies = new ReadOnlyCollection<string>(SkiaMenuRenderer.GetAvailableFontFamilies().ToList());
        FontSizes = new ReadOnlyCollection<int>([16, 18, 20, 22, 24, 26, 28, 30, 32, 36]);

        Metrics = new ObservableCollection<MetricTile>();
        Queue = new ObservableCollection<QueuedVideoItem>();
        ChannelOverrides = new ObservableCollection<ChannelOverrideEntry>();
        PipelineStages = new ObservableCollection<PipelineStageItem>();
        ToolStatuses = new ObservableCollection<ToolStatusItem>();
        RecentActivity = new ObservableCollection<string>();
        CommandPreview = new ObservableCollection<string>();
        AvailableBurnDrives = new ObservableCollection<string> { AutoBurnDriveLabel };

        Queue.CollectionChanged += OnQueueChanged;
        PropertyChanged += OnOwnPropertyChanged;
        ResetPipelineStages();
        LoadProject(CreateDefaultProject());
        RecentActivity.Clear();
        BuildStatus = "Ready";
        IsEdited = false;
    }

    public string Title { get; }

    public string Subtitle { get; }

    public string PendingUrls
    {
        get => _pendingUrls;
        set => SetProperty(ref _pendingUrls, value);
    }

    public string OutputFolder
    {
        get => _outputFolder;
        set
        {
            if (SetProperty(ref _outputFolder, value))
            {
                OnPropertyChanged(nameof(ProjectSummary));
            }
        }
    }

    public string SelectedVideoStandard
    {
        get => _selectedVideoStandard;
        set
        {
            if (SetProperty(ref _selectedVideoStandard, value))
            {
                OnPropertyChanged(nameof(ProjectSummary));
            }
        }
    }

    public string SelectedDiscType
    {
        get => _selectedDiscType;
        set
        {
            var wasBluray = ParseMediaKind(_selectedDiscType).IsBluray;
            if (value is not null && SetProperty(ref _selectedDiscType, value))
            {
                if (ParseMediaKind(value).IsBluray != wasBluray)
                    SwitchMediaFormat();
                OnPropertyChanged(nameof(ProjectSummary));
                RefreshMetrics();
            }
        }
    }

    /// <summary>DVDs and Blu-rays need differently encoded files and offer different bitrates.</summary>
    private void SwitchMediaFormat()
    {
        var isBluray = ParseMediaKind(SelectedDiscType).IsBluray;
        foreach (var item in Queue)
            item.TranscodedPath = Path.ChangeExtension(item.TranscodedPath, TranscodedExtension);

        VideoBitrates = isBluray ? BlurayBitrates : DvdBitrates;
        OnPropertyChanged(nameof(VideoBitrates));
        _selectedVideoBitrate = isBluray ? DefaultBlurayBitrate : DvdBitrates[0];
        _baselineBitrateKbps = ParseVideoBitrate(_selectedVideoBitrate);
        OnPropertyChanged(nameof(SelectedVideoBitrate));
        RecalculateEstimatedSizes();
    }

    private string TranscodedExtension => ParseMediaKind(SelectedDiscType).IsBluray ? ".m2ts" : ".mpg";

    public string SelectedWriteSpeed
    {
        get => _selectedWriteSpeed;
        set => SetProperty(ref _selectedWriteSpeed, value);
    }

    public string SelectedVideoBitrate
    {
        get => _selectedVideoBitrate;
        set
        {
            // The list clears its selection while its choices are replaced.
            if (value is not null && SetProperty(ref _selectedVideoBitrate, value))
            {
                RecalculateEstimatedSizes();
                RefreshMetrics();
            }
        }
    }

    public string BuildStatus
    {
        get => _buildStatus;
        set => SetProperty(ref _buildStatus, value);
    }

    public string CurrentStage
    {
        get => _currentStage;
        set => SetProperty(ref _currentStage, value);
    }

    public BackendOption? SelectedAuthorBackend
    {
        get => _selectedAuthorBackend;
        set
        {
            if (value is not null && !value.IsEnabled)
                return;
            if (SetProperty(ref _selectedAuthorBackend, value))
            {
                OnPropertyChanged(nameof(BackendSummary));
                RefreshMetrics();
            }
        }
    }

    public BackendOption? SelectedBurnBackend
    {
        get => _selectedBurnBackend;
        set
        {
            if (value is not null && !value.IsEnabled)
                return;
            if (SetProperty(ref _selectedBurnBackend, value))
            {
                OnPropertyChanged(nameof(BackendSummary));
                RefreshMetrics();
            }
        }
    }

    public string BackendSummary =>
        $"{SelectedAuthorBackend?.Label ?? "Native"} / {SelectedBurnBackend?.Label ?? "Native (IMAPI2)"}";

    public double OverallProgress
    {
        get => _overallProgress;
        set => SetProperty(ref _overallProgress, value);
    }

    public string YtDlpToolPath
    {
        get => _ytDlpToolPath;
        set => SetProperty(ref _ytDlpToolPath, value);
    }

    public string FfmpegToolPath
    {
        get => _ffmpegToolPath;
        set => SetProperty(ref _ffmpegToolPath, value);
    }

    public string DvdauthorToolPath
    {
        get => _dvdauthorToolPath;
        set => SetProperty(ref _dvdauthorToolPath, value);
    }

    public string MkisofsToolPath
    {
        get => _mkisofsToolPath;
        set => SetProperty(ref _mkisofsToolPath, value);
    }

    public string GrowisofsToolPath
    {
        get => _growisofsToolPath;
        set => SetProperty(ref _growisofsToolPath, value);
    }

    public string ImgBurnToolPath
    {
        get => _imgBurnToolPath;
        set => SetProperty(ref _imgBurnToolPath, value);
    }

    public string TsMuxerToolPath
    {
        get => _tsMuxerToolPath;
        set => SetProperty(ref _tsMuxerToolPath, value);
    }

    public string VlcToolPath
    {
        get => _vlcToolPath;
        set => SetProperty(ref _vlcToolPath, value);
    }

    public bool BurnEnabled
    {
        get => _burnEnabled;
        set
        {
            if (SetProperty(ref _burnEnabled, value))
            {
                RefreshRerunStates();
            }
        }
    }

    public bool EjectAfterBurn
    {
        get => _ejectAfterBurn;
        set => SetProperty(ref _ejectAfterBurn, value);
    }

    public bool EndOfVideoGoToMenu
    {
        get => _endOfVideoGoToMenu;
        set => SetProperty(ref _endOfVideoGoToMenu, value);
    }

    public bool NextChapterPlayNext
    {
        get => _nextChapterPlayNext;
        set => SetProperty(ref _nextChapterPlayNext, value);
    }

    public string LastAuthoredWorkingDirectory
    {
        get => _lastAuthoredWorkingDirectory;
        set
        {
            if (SetProperty(ref _lastAuthoredWorkingDirectory, value))
            {
                OnPropertyChanged(nameof(IsTestOutputAvailable));
            }
        }
    }

    public bool IsTestOutputAvailable => !string.IsNullOrEmpty(LastAuthoredWorkingDirectory);

    public string SelectedBurnDrive
    {
        get => _selectedBurnDrive;
        set => SetProperty(ref _selectedBurnDrive, value);
    }

    public string LastFailureDetail
    {
        get => _lastFailureDetail;
        set
        {
            if (SetProperty(ref _lastFailureDetail, value))
            {
                OnPropertyChanged(nameof(FailurePanelText));
                OnPropertyChanged(nameof(HasFailure));
            }
        }
    }

    public string LogFilePath
    {
        get => _logFilePath;
        set => SetProperty(ref _logFilePath, value);
    }

    public bool HasFailure => !string.IsNullOrWhiteSpace(LastFailureDetail);

    public string FailurePanelText =>
        string.IsNullOrWhiteSpace(LastFailureDetail) ? "No failures in current run." : LastFailureDetail;

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshRerunStates();
            }
        }
    }

    public ReadOnlyCollection<string> VideoStandards { get; }

    public ReadOnlyCollection<string> DiscTypes { get; }

    public ReadOnlyCollection<string> WriteSpeeds { get; }

    public ObservableCollection<BackendOption> AuthorBackends { get; }

    public ObservableCollection<BackendOption> BurnBackends { get; }

    public ReadOnlyCollection<string> VideoBitrates { get; private set; } = DvdBitrates;

    public ReadOnlyCollection<string> FontFamilies { get; }

    public ReadOnlyCollection<int> FontSizes { get; }

    public ObservableCollection<MetricTile> Metrics { get; }

    public ObservableCollection<QueuedVideoItem> Queue { get; }

    public ObservableCollection<ChannelOverrideEntry> ChannelOverrides { get; }

    public ObservableCollection<PipelineStageItem> PipelineStages { get; }

    public ObservableCollection<ToolStatusItem> ToolStatuses { get; }

    public ObservableCollection<string> RecentActivity { get; }

    public ObservableCollection<string> CommandPreview { get; }

    public ObservableCollection<string> AvailableBurnDrives { get; }

    public Bitmap? MenuPreviewImage
    {
        get => _menuPreviewImage;
        private set => SetProperty(ref _menuPreviewImage, value);
    }

    public string MenuPreviewLabel
    {
        get => _menuPreviewLabel;
        private set => SetProperty(ref _menuPreviewLabel, value);
    }

    public bool HasPreviewPages => _previewPages.Count > 0;
    public bool CanPreviewPrev => _previewPageIndex > 0;
    public bool CanPreviewNext => _previewPageIndex < _previewPages.Count - 1;

    public bool IsPreviewBusy
    {
        get => _isPreviewBusy;
        set => SetProperty(ref _isPreviewBusy, value);
    }

    public bool IsMetadataBusy
    {
        get => _isMetadataBusy;
        set => SetProperty(ref _isMetadataBusy, value);
    }

    public string MenuTitle
    {
        get => _menuTitle;
        set => SetProperty(ref _menuTitle, value);
    }

    public bool NormalizeResolution
    {
        get => _normalizeResolution;
        set => SetProperty(ref _normalizeResolution, value);
    }

    public bool NormalizeVignette
    {
        get => _normalizeVignette;
        set => SetProperty(ref _normalizeVignette, value);
    }

    public bool ForceWidescreen
    {
        get => _forceWidescreen;
        set => SetProperty(ref _forceWidescreen, value);
    }

    public string SelectedFontFamily
    {
        get => _selectedFontFamily;
        set
        {
            // The list has no selection when the project's font isn't on this computer; keep the font's name.
            if (value is not null)
                SetProperty(ref _selectedFontFamily, value);
        }
    }

    public bool GroupPlaylistsAsChannels
    {
        get => _groupPlaylistsAsChannels;
        set => SetProperty(ref _groupPlaylistsAsChannels, value);
    }

    public int SelectedFontSize
    {
        get => _selectedFontSize;
        set => SetProperty(ref _selectedFontSize, value);
    }

    public string ProjectSummary =>
        $"{Queue.Count} videos queued, {SelectedVideoStandard}, {SelectedDiscType}, output {OutputFolder}";

    public void AddPendingUrlsToQueue()
    {
        var rawUrls = PendingUrls
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (rawUrls.Count == 0)
        {
            BuildStatus = "Paste at least one link first.";
            return;
        }

        var existing = new HashSet<string>(Queue.Select(static item => item.Url), StringComparer.Ordinal);
        var usedNames = UsedFileNames();
        var added = 0;
        var unreadable = 0;
        var files = new List<string>();

        foreach (var line in rawUrls)
        {
            if (AsLocalPath(line) is { } path)
            {
                files.Add(path);
                continue;
            }

            if (AsWebUrl(line) is not { } url)
            {
                unreadable++;
                continue;
            }

            if (!existing.Add(url))
            {
                continue;
            }

            var item = CreateOnlineItem(url, usedNames);
            item.MenuId = AddToSubmenuId;
            Queue.Add(item);

            added++;
        }

        PendingUrls = string.Empty;
        added += files.Count > 0 ? AddLocalFiles(files, AddToSubmenuId) : 0;
        BuildStatus = added > 0 ? $"Added {CountOf(added, "video")}." : "Nothing new to add.";
        if (unreadable > 0)
            BuildStatus += $" {CountOf(unreadable, "line")} didn't look like a link.";
        AddRecentActivity(BuildStatus);
        RefreshMetrics();
    }

    private HashSet<string> UsedFileNames() => new(
        Queue.Select(item => Path.GetFileNameWithoutExtension(item.TranscodedPath) ?? string.Empty)
            .Where(static name => !string.IsNullOrWhiteSpace(name)),
        StringComparer.OrdinalIgnoreCase);

    private QueuedVideoItem CreateOnlineItem(string url, HashSet<string> usedNames, int playlistDepth = 0)
    {
        var uri = new Uri(url);
        var mediaBaseName = EnsureUniqueSlug(CreateMediaBaseName(uri, url), usedNames);
        usedNames.Add(mediaBaseName);
        return new QueuedVideoItem
        {
            Url = url,
            PlaylistDepth = playlistDepth,
            Title = HumanizeSlug(mediaBaseName),
            OriginalTitle = HumanizeSlug(mediaBaseName),
            Status = "Reading link",
            Detail = "Fetching metadata...",
            SourcePath = Path.Combine(OutputFolder, "downloads", $"{mediaBaseName}.mp4"),
            TranscodedPath = Path.Combine(OutputFolder, "transcoded", $"{mediaBaseName}{TranscodedExtension}"),
            IsEstimating = true,
        };
    }

    public void ImportUrlsFromText(string content)
    {
        PendingUrls = string.IsNullOrWhiteSpace(PendingUrls)
            ? content.Trim()
            : $"{PendingUrls}{Environment.NewLine}{content.Trim()}";
    }

    internal static bool IsYouTubePlaylistUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!uri.Host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
            return false;

        var hasList = !string.IsNullOrWhiteSpace(GetQueryValue(uri.Query, "list"));
        var hasVideo = !string.IsNullOrWhiteSpace(GetQueryValue(uri.Query, "v"));

        // Pure playlist URL: has list= but no v= (e.g. /playlist?list=PLxxx)
        return hasList && !hasVideo;
    }

    public void LoadProject(TubeBurnProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Settings?.OutputDirectory is null || project.Channels is null ||
            project.Channels.Any(static channel => channel?.Name is null || channel.Videos is null ||
                channel.Videos.Any(static video => video?.Url is null || video.Title is null || LocalVideo.IsLocalUrl(video.Url) && string.IsNullOrWhiteSpace(video.SourcePath))))
        {
            // Checked before anything on screen is replaced.
            throw new InvalidOperationException("This isn't a complete TubeBurn project.");
        }

        ProjectNumber++;
        using var batch = BatchMenuChanges(markEdited: false);
        Submenus.Clear();
        Queue.Clear();
        ChannelOverrides.Clear();
        ProjectName = string.IsNullOrWhiteSpace(project.Name) || project.Name == LegacyProjectName ? UntitledProject : project.Name;

        OutputFolder = project.Settings.OutputDirectory;
        SelectedVideoStandard = project.Settings.Standard == VideoStandard.Ntsc ? "NTSC" : "PAL";
        SelectedDiscType = project.Settings.MediaKind.DisplayName;
        SelectedWriteSpeed = $"{project.Settings.WriteSpeed}x";
        _baselineBitrateKbps = project.Settings.VideoBitrateKbps;
        SelectedVideoBitrate = FormatVideoBitrate(project.Settings.VideoBitrateKbps);
        // Bypass the setter guard (which rejects disabled items) so we can
        // restore the persisted selection. SetToolStatuses runs immediately after
        // LoadProject and will correct IsEnabled + fall back if needed.
        _selectedAuthorBackend = AuthorBackends.FirstOrDefault(b =>
            b.Value == (project.Settings.PreferExternalAuthoring ? "ExternalBridge" : "NativePort"))
            ?? AuthorBackends[0];
        OnPropertyChanged(nameof(SelectedAuthorBackend));
        _selectedBurnBackend = BurnBackends.FirstOrDefault(b =>
            b.Value == project.Settings.PreferredBurnBackend.ToString())
            ?? BurnBackends[0];
        OnPropertyChanged(nameof(SelectedBurnBackend));
        OnPropertyChanged(nameof(BackendSummary));
        YtDlpToolPath = project.Settings.YtDlpToolPath ?? string.Empty;
        FfmpegToolPath = project.Settings.FfmpegToolPath ?? string.Empty;
        DvdauthorToolPath = project.Settings.ExternalAuthoringToolPath ?? string.Empty;
        MkisofsToolPath = project.Settings.IsoBuilderToolPath ?? string.Empty;
        GrowisofsToolPath = project.Settings.GrowisofsToolPath ?? string.Empty;
        ImgBurnToolPath = project.Settings.ImgBurnToolPath ?? string.Empty;
        VlcToolPath = project.Settings.VlcToolPath ?? string.Empty;
        TsMuxerToolPath = project.Settings.TsMuxerToolPath ?? string.Empty;
        SelectedBurnDrive = string.IsNullOrWhiteSpace(project.Settings.BurnDevice)
            ? AutoBurnDriveLabel
            : project.Settings.BurnDevice;
        MenuTitle = string.IsNullOrWhiteSpace(project.Settings.MenuTitle) ? "Select Channel" : project.Settings.MenuTitle;
        EndOfVideoGoToMenu = project.Settings.EndOfVideoAction == TitleEndBehavior.GoToMenu;
        NextChapterPlayNext = project.Settings.NextChapterAction == TitleEndBehavior.PlayNextVideo;
        NormalizeResolution = project.Settings.NormalizeResolution;
        NormalizeVignette = project.Settings.NormalizeVignette;
        ForceWidescreen = project.Settings.ForceWidescreen;
        SelectedFontFamily = string.IsNullOrWhiteSpace(project.Settings.FontFamily)
            ? "Open Sans SemiCondensed"
            : project.Settings.FontFamily;
        SelectedFontSize = project.Settings.FontSize > 0 ? project.Settings.FontSize : 24;
        GroupPlaylistsAsChannels = project.Settings.PlaylistHandling == PlaylistHandling.GroupAsChannel;
        BurnEnabled = project.Settings.BurnEnabled ?? BurnEnabled;
        EjectAfterBurn = project.Settings.EjectAfterBurn ?? EjectAfterBurn;
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var channel in project.Channels)
        {
            var kind = channel.Kind == SubmenuKind.Channel && MediaPipelineService.IsPureYouTubePlaylistUrl(channel.ChannelUrl)
                ? SubmenuKind.Playlist
                : channel.Kind;
            var isPlaylistGroup = kind == SubmenuKind.Playlist;
            var isCustomGroup = kind == SubmenuKind.Custom;
            var isWebChannel = !isPlaylistGroup && !isCustomGroup && AsWebUrl(channel.ChannelUrl) is not null;

            foreach (var video in channel.Videos)
            {
                var uri = Uri.TryCreate(video.Url, UriKind.Absolute, out var parsed)
                    ? parsed
                    : new Uri("https://invalid.local/placeholder");
                var isLocal = LocalVideo.IsLocalUrl(video.Url);
                var belongsElsewhere = isCustomGroup || video.IsMoved;
                var mediaBaseName = EnsureUniqueSlug(
                    isLocal ? CreateLocalBaseName(video.SourcePath, video.Url) : CreateMediaBaseName(uri, video.Url), usedNames);
                usedNames.Add(mediaBaseName);

                var transcodedPath = Path.Combine(OutputFolder, "transcoded", $"{mediaBaseName}{TranscodedExtension}");
                var hasTranscoded = File.Exists(transcodedPath);
                var hasDuration = video.Duration > TimeSpan.Zero;

                var item = new QueuedVideoItem
                {
                    Url = video.Url,
                    Title = video.Title,
                    IsTitleEdited = video.IsTitleEdited,
                    OriginalTitle = string.IsNullOrEmpty(video.OriginalTitle) ? video.Title : video.OriginalTitle,
                    MenuId = belongsElsewhere ? MenuKeyOf(channel) : string.Empty,
                    Channel = belongsElsewhere || IsHostnameLikeChannel(channel.Name) ? string.Empty : channel.Name,
                    ChannelUrl = isWebChannel && !belongsElsewhere ? channel.ChannelUrl : string.Empty,
                    Duration = video.Duration == TimeSpan.Zero ? "--:--" : video.Duration.ToString(@"hh\:mm\:ss"),
                    Status = "Queued",
                    Detail = hasTranscoded ? "Loaded from project file." : (hasDuration ? "Loaded from project file." : "Fetching metadata..."),
                    Progress = 0,
                    SourcePath = isLocal ? video.SourcePath : Path.Combine(OutputFolder, "downloads", $"{mediaBaseName}.mp4"),
                    TranscodedPath = transcodedPath,
                    ThumbnailPath = video.ThumbnailPath,
                    AspectRatio = video.AspectRatio,
                    ChannelBannerPath = isPlaylistGroup || belongsElsewhere ? string.Empty : channel.BannerImagePath,
                    ChannelAvatarPath = isPlaylistGroup || belongsElsewhere ? string.Empty : channel.AvatarImagePath,
                    EstimatedSizeBytes = hasTranscoded
                        ? new FileInfo(transcodedPath).Length
                        : (hasDuration ? video.EstimatedSizeBytes : 0),
                    IsEstimating = !hasTranscoded && !hasDuration,
                };

                if (isPlaylistGroup && !belongsElsewhere)
                {
                    item.PlaylistUrl = channel.ChannelUrl;
                    item.PlaylistTitle = channel.Name;
                    item.PlaylistThumbnailPath = channel.AvatarImagePath;
                }

                if (belongsElsewhere && video.Origin is { } origin)
                {
                    item.Channel = origin.Channel ?? string.Empty;
                    item.ChannelUrl = AsWebUrl(origin.ChannelUrl) ?? string.Empty;
                    item.PlaylistUrl = origin.PlaylistUrl ?? string.Empty;
                    item.PlaylistTitle = origin.PlaylistTitle ?? string.Empty;
                    item.PlaylistThumbnailPath = origin.PlaylistThumbnailPath ?? string.Empty;
                }

                Queue.Add(item);
            }
        }

        RestoreSubmenus(project.Channels);
        PendingUrls = string.Empty;
        BuildStatus = $"Loaded '{ProjectName}'.";
        CurrentStage = "Idle";
        OverallProgress = 0;
        CommandPreview.Clear();
        ResetPipelineStages();
        AddRecentActivity(BuildStatus);
        RefreshMetrics();
        OnPropertyChanged(nameof(ProjectSummary));
    }

    /// <param name="forSaving">Also includes submenus without videos, which are never put on a disc.</param>
    public TubeBurnProject BuildProject(bool forSaving = false)
    {
        var settings = new ProjectSettings(
            ParseStandard(SelectedVideoStandard),
            ParseMediaKind(SelectedDiscType),
            ParseWriteSpeed(SelectedWriteSpeed),
            OutputFolder,
            VideoBitrateKbps: ParseVideoBitrate(SelectedVideoBitrate),
            PreferExternalAuthoring: SelectedAuthorBackend?.Value == "ExternalBridge",
            PreferredBurnBackend: Enum.TryParse<BurnBackendKind>(SelectedBurnBackend?.Value, out var burnKind) ? burnKind : BurnBackendKind.Imapi2,
            YtDlpToolPath: NormalizeToolPath(YtDlpToolPath),
            FfmpegToolPath: NormalizeToolPath(FfmpegToolPath),
            ExternalAuthoringToolPath: NormalizeToolPath(DvdauthorToolPath),
            IsoBuilderToolPath: NormalizeToolPath(MkisofsToolPath),
            GrowisofsToolPath: NormalizeToolPath(GrowisofsToolPath),
            ImgBurnToolPath: NormalizeToolPath(ImgBurnToolPath),
            VlcToolPath: NormalizeToolPath(VlcToolPath),
            TsMuxerToolPath: NormalizeToolPath(TsMuxerToolPath),
            BurnDevice: NormalizeBurnDevice(SelectedBurnDrive),
            MenuTitle: MenuTitle,
            EndOfVideoAction: EndOfVideoGoToMenu ? TitleEndBehavior.GoToMenu : TitleEndBehavior.PlayNextVideo,
            NextChapterAction: NextChapterPlayNext ? TitleEndBehavior.PlayNextVideo : TitleEndBehavior.GoToMenu,
            NormalizeResolution: NormalizeResolution,
            NormalizeVignette: NormalizeVignette,
            ForceWidescreen: ForceWidescreen,
            FontFamily: SelectedFontFamily,
            FontSize: SelectedFontSize,
            PlaylistHandling: GroupPlaylistsAsChannels ? PlaylistHandling.GroupAsChannel : PlaylistHandling.Expand,
            BurnEnabled: BurnEnabled,
            EjectAfterBurn: EjectAfterBurn);

        return new TubeBurnProject(ProjectName, settings, BuildChannels(forSaving));
    }

    public void SetToolStatuses(IEnumerable<ToolAvailability> tools) => UpdateWithoutEditing(() => ShowToolStatuses(tools));

    private void ShowToolStatuses(IEnumerable<ToolAvailability> tools)
    {
        ToolStatuses.Clear();
        var toolList = tools.ToList();

        foreach (var tool in toolList)
        {
            ToolStatuses.Add(
                new ToolStatusItem(
                    tool.ToolName,
                    tool.IsAvailable ? "Available" : "Missing",
                    tool.ResolvedPath ?? tool.Message,
                    tool.IsAvailable ? _availableBrush : tool.ToolName is "ImgBurn" && !OperatingSystem.IsWindows() ? _pendingBrush : _missingBrush));
        }

        // Update backend option availability based on tool discovery.
        var dvdauthorAvailable = toolList.Any(t =>
            string.Equals(t.ToolName, "dvdauthor", StringComparison.OrdinalIgnoreCase) && t.IsAvailable);
        var imgBurnAvailable = toolList.Any(t =>
            string.Equals(t.ToolName, "ImgBurn", StringComparison.OrdinalIgnoreCase) && t.IsAvailable);
        var drutilAvailable = toolList.Any(t =>
            string.Equals(t.ToolName, "drutil", StringComparison.OrdinalIgnoreCase) && t.IsAvailable);

        foreach (var opt in AuthorBackends)
        {
            opt.IsEnabled = opt.Value switch
            {
                "NativePort" => true,
                "ExternalBridge" => dvdauthorAvailable,
                _ => false,
            };
        }

        foreach (var opt in BurnBackends)
        {
            opt.IsEnabled = opt.Value switch
            {
                "Imapi2" => true,
                "Spti" => false,
                "ImgBurn" => imgBurnAvailable,
                "Drutil" => drutilAvailable,
                _ => false,
            };
        }

        // If the current selection was just disabled, fall back to the first enabled option.
        if (_selectedAuthorBackend?.IsEnabled == false)
            SelectedAuthorBackend = AuthorBackends.FirstOrDefault(b => b.IsEnabled) ?? AuthorBackends[0];
        if (_selectedBurnBackend?.IsEnabled == false)
            SelectedBurnBackend = BurnBackends.FirstOrDefault(b => b.IsEnabled) ?? BurnBackends[0];

        OnPropertyChanged(nameof(MissingToolsText));
        OnPropertyChanged(nameof(HasMissingTools));
        OnPropertyChanged(nameof(CanInstallTools));
    }

    public void ShowCommandPreview(IEnumerable<DvdToolCommand> commands)
    {
        CommandPreview.Clear();

        foreach (var command in commands)
        {
            CommandPreview.Add($"{Path.GetFileName(command.ExecutablePath)} {string.Join(' ', command.Arguments)}");
        }
    }

    public void BeginBuild()
    {
        IsBusy = true;
        LastFailureDetail = string.Empty;
        BuildStatus = "Starting.";
        CurrentStage = "Download";
        OverallProgress = 5;
        ResetPipelineStages();
        SetStage("Download", "Active");
        SetStage("Transcode", "Pending");
        SetStage("Author", "Pending");
        SetStage("Burn", "Pending");

        foreach (var item in Queue)
        {
            item.Status = "Queued";
            item.Detail = "Waiting for its turn.";
            item.Progress = 0;
        }
    }

    public void SetPipelineStageState(string stageName, string state) => SetStage(stageName, state);

    public void ApplyResolvedMetadata(string url, string? title, string? channel, int? durationSeconds, double? aspectRatio = null)
    {
        if (Queue.FirstOrDefault(candidate => string.Equals(candidate.Url, url, StringComparison.Ordinal)) is { } item)
            ApplyResolvedMetadata(item, title, channel, durationSeconds, aspectRatio);
    }

    private void ApplyResolvedMetadata(QueuedVideoItem item, string? title, string? channel, int? durationSeconds, double? aspectRatio)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            item.OriginalTitle = title;
            if (!item.IsTitleEdited && !item.IsBeingRenamed)
                item.Title = title;
        }
        if (!string.IsNullOrWhiteSpace(channel))
            item.Channel = channel;
        if (durationSeconds is > 0)
        {
            item.Duration = TimeSpan.FromSeconds(durationSeconds.Value).ToString(@"hh\:mm\:ss");

            // Only recalculate if the item was still estimating (no actual file on disk).
            // Items with transcoded files already have accurate sizes.
            if (item.IsEstimating)
            {
                item.EstimatedSizeBytes = EstimateSizeFromBitrate(ParseVideoBitrate(SelectedVideoBitrate), durationSeconds.Value);
                item.IsEstimating = false;
                item.Detail = "Metadata resolved.";
                item.Status = "Ready";
            }
        }

        if (aspectRatio is not null)
            item.AspectRatio = aspectRatio.Value < 1.5 ? DvdAspectRatio.Standard4x3 : DvdAspectRatio.Wide16x9;

        RefreshMetrics();
    }

    public void UpdateQueueItemProgress(string url, string status, string detail, double progress)
    {
        var item = Queue.FirstOrDefault(candidate => string.Equals(candidate.Url, url, StringComparison.Ordinal));
        if (item is null)
        {
            return;
        }

        item.Status = status;
        item.Detail = detail;
        item.Progress = progress;
    }

    public void UpdateBuildStatus(string stage, string statusMessage, double overallProgress)
    {
        CurrentStage = stage;
        BuildStatus = statusMessage;
        OverallProgress = Math.Clamp(overallProgress, 0, 100);
    }

    /// <summary>
    /// Updates each queue item's EstimatedSizeBytes from the actual transcoded file on disk.
    /// </summary>
    private void RecalculateEstimatedSizes()
    {
        var newBitrateKbps = ParseVideoBitrate(SelectedVideoBitrate);

        foreach (var item in Queue)
        {
            // Don't touch items still waiting for metadata — they'll get sized when metadata arrives.
            if (item.IsEstimating)
                continue;

            if (newBitrateKbps == _baselineBitrateKbps && File.Exists(item.TranscodedPath))
            {
                // Bitrate matches what produced the on-disk files — use actual size.
                item.EstimatedSizeBytes = new FileInfo(item.TranscodedPath).Length;
            }
            else if (_baselineBitrateKbps > 0 && File.Exists(item.TranscodedPath))
            {
                // Scale proportionally from the actual file size at the baseline bitrate.
                var actualSize = new FileInfo(item.TranscodedPath).Length;
                var ratio = (double)(newBitrateKbps + 250) / (_baselineBitrateKbps + 250);
                item.EstimatedSizeBytes = (long)(actualSize * ratio);
            }
            else
            {
                // No transcoded file — estimate from bitrate + duration.
                var durationSeconds = ParseDuration(item.Duration) is { TotalSeconds: > 0 } d
                    ? (int)d.TotalSeconds
                    : 600;
                item.EstimatedSizeBytes = EstimateSizeFromBitrate(newBitrateKbps, durationSeconds);
            }
        }
    }

    public void RefreshItemSizeFromDisk(string url)
    {
        var item = Queue.FirstOrDefault(candidate => string.Equals(candidate.Url, url, StringComparison.Ordinal));
        if (item is not null && File.Exists(item.TranscodedPath))
        {
            item.EstimatedSizeBytes = new FileInfo(item.TranscodedPath).Length;
            RefreshMetrics();
        }
    }

    public void RefreshEstimatedSizesFromDisk()
    {
        _baselineBitrateKbps = ParseVideoBitrate(SelectedVideoBitrate);
        foreach (var item in Queue)
        {
            if (File.Exists(item.TranscodedPath))
            {
                item.EstimatedSizeBytes = new FileInfo(item.TranscodedPath).Length;
            }
        }

        RefreshMetrics();
    }

    public void MarkMediaPreparationFailed(string failedStage, string reason, string? failedUrl)
    {
        BuildStatus = reason;
        CurrentStage = $"{failedStage} failed";
        OverallProgress = 20;
        if (string.Equals(failedStage, "Transcode", StringComparison.OrdinalIgnoreCase))
        {
            SetStage("Download", "Done");
            SetStage("Transcode", "Needs attention");
        }
        else
        {
            SetStage("Download", "Needs attention");
            SetStage("Transcode", "Blocked");
        }

        SetStage("Author", "Blocked");
        SetStage("Burn", "Blocked");

        foreach (var item in Queue)
        {
            var isFailedItem = !string.IsNullOrWhiteSpace(failedUrl)
                && string.Equals(item.Url, failedUrl, StringComparison.Ordinal);

            if (isFailedItem)
            {
                item.Status = "Failed";
                item.Detail = reason;
            }
            else if (item.Status is not ("Done" or "Converted"))
            {
                item.Status = "Waiting";
                item.Detail = "The build stopped at another video.";
            }
        }

        LastFailureDetail = reason;
        IsBusy = false;
        AddRecentActivity(reason);
    }

    public void MarkAuthoringStarted()
    {
        CurrentStage = "Author";
        BuildStatus = "Making the menus and the disc image.";
        OverallProgress = Math.Max(OverallProgress, 70);
        SetStage("Download", "Done");
        SetStage("Transcode", "Done");
        SetStage("Author", "Active");
        SetStage("Burn", "Pending");
    }

    public void ApplyBuildResult(AuthoringResult result, string workingDirectory)
    {
        _selectedAuthorBackend = AuthorBackends.FirstOrDefault(b => b.Value == result.Backend.ToString())
            ?? AuthorBackends[0];
        OnPropertyChanged(nameof(SelectedAuthorBackend));
        OnPropertyChanged(nameof(BackendSummary));
        ShowCommandPreview(result.Commands);
        AddRecentActivity($"Working directory: {workingDirectory}");

        if (result.Status == AuthoringResultStatus.Succeeded)
        {
            LastAuthoredWorkingDirectory = workingDirectory;
            BuildStatus = "Authoring completed. Preparing burn stage.";
            CurrentStage = "Author";
            OverallProgress = 90;
            SetStage("Author", "Done");
            SetStage("Burn", "Ready");
            LastFailureDetail = string.Empty;

            foreach (var item in Queue)
            {
                item.Status = "Ready to burn";
                item.Detail = "Included on the authored disc.";
                item.Progress = 100;
            }
        }
        else
        {
            BuildStatus = result.Summary;
            CurrentStage = "Needs attention";
            OverallProgress = 62;
            SetStage("Author", "Needs attention");
            SetStage("Burn", "Blocked");
            LastFailureDetail = result.Summary;

            foreach (var item in Queue)
            {
                item.Status = "Ready";
                item.Detail = "Converted. The disc could not be made.";
                item.Progress = 35;
            }

            IsBusy = false;
        }
        AddRecentActivity(BuildStatus);
        RefreshMetrics();
    }

    public void MarkBurnStarted()
    {
        CurrentStage = "Burn";
        BuildStatus = "Burning disc image.";
        OverallProgress = Math.Max(OverallProgress, 94);
        SetStage("Burn", "Active");
    }

    public void PrepareBurnRetry(string workingDirectory)
    {
        IsBusy = true;
        LastFailureDetail = string.Empty;
        CurrentStage = "Burn";
        BuildStatus = $"Retrying burn from previously authored output ({workingDirectory}).";
        OverallProgress = 94;
        ResetPipelineStages();
        SetStage("Download", "Done");
        SetStage("Transcode", "Done");
        SetStage("Author", "Done");
        SetStage("Burn", "Active");

        foreach (var item in Queue)
        {
            item.Status = "Ready to burn";
            item.Detail = "Reusing the previously authored disc.";
            item.Progress = 100;
        }

        AddRecentActivity(BuildStatus);
    }

    public void ApplyBurnResult(DiscBurnResult result)
    {
        switch (result.Outcome)
        {
            case DiscBurnOutcome.Succeeded:
                BuildStatus = result.Summary;
                CurrentStage = "Completed";
                OverallProgress = 100;
                SetStage("Burn", "Done");

                foreach (var item in Queue)
                {
                    item.Status = "Burned";
                    item.Detail = "Disc write completed.";
                    item.Progress = 100;
                }

                break;
            case DiscBurnOutcome.Failed:
                BuildStatus = result.Summary;
                CurrentStage = "Needs attention";
                OverallProgress = 96;
                SetStage("Burn", "Needs attention");
                SetStageRetryAvailable("Burn", true);
                LastFailureDetail = result.Summary;
                break;
            default:
                BuildStatus = result.Summary;
                CurrentStage = "Needs attention";
                OverallProgress = 96;
                SetStage("Burn", "Blocked");
                LastFailureDetail = result.Summary;
                break;
        }

        if (!string.IsNullOrWhiteSpace(result.CommandPreview))
        {
            CommandPreview.Add(result.CommandPreview);
        }

        IsBusy = false;
        AddRecentActivity(BuildStatus);
        RefreshMetrics();
    }

    /// <summary>Tells the user something without affecting a build that may be running.</summary>
    public void Notify(string message)
    {
        BuildStatus = message;
        AddRecentActivity(message);
    }

    public void EndBusy(string statusMessage)
    {
        IsBusy = false;
        BuildStatus = statusMessage;
        AddRecentActivity(statusMessage);
        RefreshMetrics();
    }

    public void MarkOverCapacityBlocked(long estimatedBytes, long capacityBytes, string discLabel)
    {
        BuildStatus = $"Estimated size {estimatedBytes / 1_000_000_000d:0.00} GB exceeds {discLabel} capacity ({capacityBytes / 1_000_000_000d:0.00} GB).";
        CurrentStage = "Needs attention";
        OverallProgress = 0;
        SetStage("Download", "Blocked");
        SetStage("Transcode", "Blocked");
        SetStage("Author", "Blocked");
        SetStage("Burn", "Blocked");
        IsBusy = false;
        AddRecentActivity(BuildStatus);
    }

    public void SetOutputFolder(string folderPath)
    {
        OutputFolder = folderPath;
        if (!IsBusy)
            ResetPipelineStages();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in Queue)
        {
            var existingBase = Path.GetFileNameWithoutExtension(item.IsLocalFile ? item.TranscodedPath : item.SourcePath);
            if (string.IsNullOrWhiteSpace(existingBase))
            {
                if (Uri.TryCreate(item.Url, UriKind.Absolute, out var uri))
                {
                    existingBase = CreateMediaBaseName(uri, item.Url);
                }
                else
                {
                    existingBase = Slugify(item.Title);
                }
            }

            var uniqueBase = EnsureUniqueSlug(existingBase, usedNames);
            usedNames.Add(uniqueBase);

            if (!item.IsLocalFile)
                item.SourcePath = Path.Combine(OutputFolder, "downloads", $"{uniqueBase}.mp4");
            item.TranscodedPath = Path.Combine(OutputFolder, "transcoded", $"{uniqueBase}{TranscodedExtension}");
        }

        RefreshMetrics();
    }

    public void SetToolPath(string toolName, string path)
    {
        switch (toolName)
        {
            case "yt-dlp":
                YtDlpToolPath = path;
                break;
            case "ffmpeg":
                FfmpegToolPath = path;
                break;
            case "dvdauthor":
                DvdauthorToolPath = path;
                break;
            case "mkisofs":
                MkisofsToolPath = path;
                break;
            case "growisofs":
                GrowisofsToolPath = path;
                break;
            case "ImgBurn":
                ImgBurnToolPath = path;
                break;
            case "vlc":
                VlcToolPath = path;
                break;
            case "tsMuxeR":
                TsMuxerToolPath = path;
                break;
            default:
                return;
        }

        AddRecentActivity($"Set {toolName} path.");
    }

    public void SetLogFilePath(string path)
    {
        LogFilePath = path;
    }

    public void SetAvailableBurnDrives(IEnumerable<string> drives)
    {
        ArgumentNullException.ThrowIfNull(drives);
        UpdateWithoutEditing(() => ShowBurnDrives(drives));
    }

    private void ShowBurnDrives(IEnumerable<string> drives)
    {

        var normalized = drives
            .Where(static drive => !string.IsNullOrWhiteSpace(drive))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static drive => drive, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var previousSelection = SelectedBurnDrive;
        AvailableBurnDrives.Clear();
        AvailableBurnDrives.Add(AutoBurnDriveLabel);

        foreach (var drive in normalized)
        {
            AvailableBurnDrives.Add(drive);
        }

        if (!AvailableBurnDrives.Contains(previousSelection, StringComparer.OrdinalIgnoreCase))
        {
            SelectedBurnDrive = AutoBurnDriveLabel;
            return;
        }

        SelectedBurnDrive = AvailableBurnDrives
            .First(drive => string.Equals(drive, previousSelection, StringComparison.OrdinalIgnoreCase));
    }

    public void GenerateMenuPreview()
    {
        var project = BuildProject();
        if (project.Channels.Count == 0 || project.Videos.Count == 0)
        {
            BuildStatus = "Add videos to preview menus.";
            _previewPages = [];
            MenuPreviewImage = null;
            OnPropertyChanged(nameof(HasPreviewPages));
            return;
        }

        var planner = new MenuHighlightPlanner();
        var pages = new List<(MenuPage Page, string MenuKey)>();
        var isMultiChannel = project.Channels.Count > 1;

        if (isMultiChannel)
        {
            pages.AddRange(planner.BuildChannelSelectPages(project.Channels, project.Settings.MenuTitle).Select(page => (page, MainMenuKey)));
        }

        for (var i = 0; i < project.Channels.Count; i++)
        {
            pages.AddRange(planner.BuildVideoSelectPages(
                project.Channels[i], i + 1, isMultiChannel: isMultiChannel).Select(page => (page, MenuKeyOf(project.Channels[i]))));
        }

        // Stay on the menu being looked at while the disc changes.
        var (shownKey, shownPage) = _previewPageIndex < _previewPages.Count
            ? (_previewPages[_previewPageIndex].MenuKey, _previewPages[_previewPageIndex].Page.PageNumber)
            : (MainMenuKey, 1);
        _previewPages = pages;
        ShowPreviewOf(shownKey, shownPage);
    }

    /// <summary>Shows a menu in the preview, or the first menu if that one does not exist.</summary>
    public void ShowPreviewOf(string menuKey, int pageNumber = 1)
    {
        var index = _previewPages.FindLastIndex(entry =>
            string.Equals(entry.MenuKey, menuKey, StringComparison.OrdinalIgnoreCase) && entry.Page.PageNumber <= pageNumber);
        _previewPageIndex = Math.Max(0, index);
        RenderCurrentPreviewPage(ParseStandard(SelectedVideoStandard));
    }

    public void PreviewPrevPage()
    {
        if (_previewPageIndex <= 0) return;
        _previewPageIndex--;
        RenderCurrentPreviewPage(ParseStandard(SelectedVideoStandard));
    }

    public void PreviewNextPage()
    {
        if (_previewPageIndex >= _previewPages.Count - 1) return;
        _previewPageIndex++;
        RenderCurrentPreviewPage(ParseStandard(SelectedVideoStandard));
    }

    private void RenderCurrentPreviewPage(VideoStandard standard)
    {
        if (_previewPages.Count == 0) return;

        var (page, menuKey) = _previewPages[_previewPageIndex];
        var pngBytes = ParseMediaKind(SelectedDiscType).IsBluray
            ? SkiaMenuRenderer.RenderHdPng(page, SelectedFontFamily, SelectedFontSize)
            : SkiaMenuRenderer.RenderPreview(page, standard, SelectedFontFamily, SelectedFontSize);

        using var stream = new MemoryStream(pngBytes);
        MenuPreviewImage = new Bitmap(stream);
        var pageCount = _previewPages.Count(entry => entry.MenuKey == menuKey);
        MenuPreviewLabel = (menuKey == MainMenuKey ? "Main menu" : page.MenuId)
            + (pageCount > 1 ? $", page {page.PageNumber} of {pageCount}" : "");
        foreach (var submenu in Submenus)
            submenu.IsPreviewed = string.Equals(submenu.Key, menuKey, StringComparison.OrdinalIgnoreCase);

        OnPropertyChanged(nameof(HasPreviewPages));
        OnPropertyChanged(nameof(CanPreviewPrev));
        OnPropertyChanged(nameof(CanPreviewNext));
    }

    public void RemoveFromQueue(QueuedVideoItem item)
    {
        Queue.Remove(item);
        RefreshMetrics();
    }

    public void ClearQueue()
    {
        using (BatchMenuChanges())
        {
            Submenus.Clear();
            Queue.Clear();
            ChannelOverrides.Clear();
        }
        PendingUrls = string.Empty;
        BuildStatus = "List cleared.";
        ResetPipelineStages();
        CommandPreview.Clear();
        RefreshMetrics();
        AddRecentActivity(BuildStatus);
    }

    /// <summary>An empty disc without a file, and every setting as in a newly started app.</summary>
    public void StartNewProject()
    {
        ClearQueue();
        LoadProject(CreateDefaultProject());
        ProjectPath = null; // so that it isn't saved over the old one
        BuildStatus = "New disc.";
        MarkSaved();
    }

    private void ResetPipelineStages()
    {
        PipelineStages.Clear();
        PipelineStages.Add(new PipelineStageItem("Download", "Fetch online videos", "Pending", _pendingBrush,
            cleanupFolder: Path.Combine(OutputFolder, "downloads")));
        PipelineStages.Add(new PipelineStageItem("Transcode", "Make the files the disc needs", "Pending", _pendingBrush,
            cleanupFolder: Path.Combine(OutputFolder, "transcoded")));
        PipelineStages.Add(new PipelineStageItem("Author", "Menus and disc image", "Pending", _pendingBrush,
            cleanupFolder: Path.Combine(OutputFolder, ".tubeburn")));
        PipelineStages.Add(new PipelineStageItem("Burn", "Write the disc", "Pending", _pendingBrush));
        RefreshCleanupStates();
    }

    private void SetStage(string stageName, string state)
    {
        var stage = PipelineStages.FirstOrDefault(item => item.Name == stageName);
        if (stage is null)
        {
            return;
        }

        stage.State = state;
        if (state == "Needs attention")
            stage.Detail = "Stopped here. The reason is above.";
        stage.AccentBrush = state switch
        {
            "Done" => _doneBrush,
            "Active" => _activeBrush,
            "Ready" => _availableBrush,
            "Needs attention" => _missingBrush,
            "Blocked" => _missingBrush,
            "Skipped" => _missingBrush,
            _ => _pendingBrush,
        };

        if (state != "Needs attention")
        {
            stage.IsRetryAvailable = false;
        }

        RefreshRerunStates();
        RefreshCleanupStates();
    }

    /// <summary>
    /// Recalculates IsCleanupEnabled for each pipeline stage.
    /// A cleanup button is disabled when this stage or the stage below it is in progress.
    /// </summary>
    public void RefreshCleanupStates()
    {
        for (var i = 0; i < PipelineStages.Count; i++)
        {
            var stage = PipelineStages[i];
            if (stage.CleanupFolder is null || !Directory.Exists(stage.CleanupFolder))
            {
                stage.IsCleanupEnabled = false;
                continue;
            }

            // Disabled if this stage or any subsequent stage is active/in-progress.
            var blocked = false;
            for (var j = i; j < PipelineStages.Count; j++)
            {
                if (PipelineStages[j].State is "Active")
                {
                    blocked = true;
                    break;
                }
            }

            stage.IsCleanupEnabled = !blocked;
        }
    }

    public void CleanupStageOutput(PipelineStageItem stage)
    {
        if (stage.CleanupFolder is null || !Directory.Exists(stage.CleanupFolder))
        {
            AddRecentActivity($"{stage.Label}: nothing to clean up.");
            return;
        }

        try
        {
            var deleted = new MadeFiles(Path.GetDirectoryName(stage.CleanupFolder)!).Delete(Path.GetFileName(stage.CleanupFolder), OriginalFiles());
            AddRecentActivity(deleted > 0
                ? $"{stage.Label}: cleaned up {CountOf(deleted, "file")} in {stage.CleanupFolder}"
                : $"Nothing deleted. TubeBurn has no record of making the files in {stage.CleanupFolder}");

            // If we cleaned authored output, clear the last working directory reference.
            if (string.Equals(stage.Name, "Author", StringComparison.OrdinalIgnoreCase))
            {
                LastAuthoredWorkingDirectory = string.Empty;
                if (deleted > 0)
                    ForgetFinishedDisc();
            }
        }
        catch (Exception ex)
        {
            // Some of the disc may be gone already.
            if (stage.Name == "Author")
            {
                LastAuthoredWorkingDirectory = string.Empty;
                ForgetFinishedDisc();
            }
            AddRecentActivity($"Cleanup failed for {stage.Label}: {ex.Message}");
        }

        RefreshCleanupStates();
    }

    /// <summary>The disc's files are gone, so nothing may still say it is ready to burn.</summary>
    private void ForgetFinishedDisc()
    {
        foreach (var stage in PipelineStages.Where(static stage => stage is { Name: "Author", State: "Done" } or { Name: "Burn", State: "Ready" }))
            SetStage(stage.Name, "Pending");
        foreach (var item in Queue.Where(static item => item.Status == "Ready to burn"))
            item.Status = "Converted";
    }

    /// <summary>
    /// Recalculates IsRedoable for each pipeline stage.
    /// A stage is redoable when it is Done and all preceding stages are also Done.
    /// A stage is retryable when it is in an error state and all preceding stages are Done.
    /// Neither applies when any stage is Active (build in progress).
    /// </summary>
    private void RefreshRerunStates()
    {
        var anyActive = PipelineStages.Any(s => s.State == "Active");
        var allPriorDone = true;

        for (var i = 0; i < PipelineStages.Count; i++)
        {
            var stage = PipelineStages[i];

            if (anyActive || IsBusy)
            {
                stage.IsRedoable = false;
                // Keep existing IsRetryAvailable only for the burn retry during active build
            }
            else
            {
                var canRerun = allPriorDone && stage.State is "Done" or "Ready";
                // Burn stage requires BurnEnabled toggle
                if (stage.Name == "Burn" && !BurnEnabled)
                    canRerun = false;

                stage.IsRedoable = canRerun;

                var isError = stage.State is "Needs attention" or "Blocked" or "Failed";
                if (isError && allPriorDone && !(stage.Name == "Burn" && !BurnEnabled))
                {
                    stage.IsRetryAvailable = true;
                }
            }

            if (stage.State is not "Done" and not "Ready")
            {
                allPriorDone = false;
            }
        }
    }

    /// <summary>
    /// Resets this stage and all subsequent stages to Pending.
    /// Called when the user triggers a redo/retry from a specific stage.
    /// </summary>
    public void ResetStagesFrom(string stageName)
    {
        var found = false;
        foreach (var stage in PipelineStages)
        {
            if (string.Equals(stage.Name, stageName, StringComparison.OrdinalIgnoreCase))
            {
                found = true;
            }

            if (found)
            {
                SetStage(stage.Name, "Pending");
                stage.IsRedoable = false;
                stage.IsRetryAvailable = false;
            }
        }
    }

    private void SetStageRetryAvailable(string stageName, bool available)
    {
        var stage = PipelineStages.FirstOrDefault(item => item.Name == stageName);
        if (stage is not null)
        {
            stage.IsRetryAvailable = available;
        }
    }

    private static readonly SolidColorBrush WarningBrush = new(Color.Parse("#F59E0B"));
    private static readonly SolidColorBrush DangerBrush = new(Color.Parse("#EF4444"));

    private const string DiscUsageTooltip =
        "Disc Usage estimates total size based on video bitrate and duration.\n\n" +
        "To reduce size:\n" +
        "  - Lower the Video Bitrate in Project Settings (trades quality for space)\n" +
        "  - Remove videos from the queue\n" +
        "  - Switch to DVD-9 (dual layer, 7.95 GB) or Blu-ray (25 GB)\n\n" +
        "On DVD, lower bitrates (3-4 Mbps) are still DVD-quality for most content.\n" +
        "Below 2 Mbps, compression artifacts become noticeable.";

    public void RefreshMetricsPublic() => RefreshMetrics();

    private void RefreshMetrics()
    {
        RefreshSpace();
        var anyEstimating = Queue.Any(item => item.IsEstimating);
        var totalBytes = Queue.Sum(item => item.EstimatedSizeBytes);
        var discCapacity = (double)ParseMediaKind(SelectedDiscType).CapacityBytes;
        var usageRatio = discCapacity == 0 ? 0 : totalBytes / discCapacity;
        // Only count channels from resolved items to avoid flicker during metadata fetch.
        var resolvedItems = anyEstimating
            ? Queue.Where(item => !item.IsEstimating)
            : Queue;
        var channels = resolvedItems.Select(item => item.Channel).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        string discValue;
        string discDetail;
        string? discWarning = null;
        IBrush? discValueBrush = null;

        if (anyEstimating)
        {
            var resolved = Queue.Count(item => !item.IsEstimating);
            discValue = "Estimating...";
            discDetail = $"{resolved}/{Queue.Count} videos resolved";
            discValueBrush = _pendingBrush;
        }
        else
        {
            var hasActualFiles = Queue.Any(item => File.Exists(item.TranscodedPath));
            discValue = hasActualFiles
                ? $"{totalBytes / 1_000_000_000d:0.00} GB"
                : $"~{totalBytes / 1_000_000_000d:0.0} GB";
            discDetail = hasActualFiles
                ? $"{usageRatio:P0} of {SelectedDiscType} target"
                : $"~{usageRatio:P0} of {SelectedDiscType} (estimate)";
            if (usageRatio > 1.0)
            {
                discWarning = "Over capacity. Remove items or lower bitrate.";
                discValueBrush = DangerBrush;
            }
            else if (usageRatio > 0.9)
            {
                discWarning = "Near capacity. Consider lowering bitrate.";
                discValueBrush = WarningBrush;
            }
        }

        if (Metrics.Count == 4)
        {
            // Update existing tiles in-place to avoid UI flicker from Clear+Add.
            Metrics[0].Value = Queue.Count.ToString();
            Metrics[0].Detail = Queue.Count == 0 ? "Add URLs to begin" : "Ready for workflow";
            Metrics[1].Value = channels.ToString();
            Metrics[2].Value = discValue;
            Metrics[2].Detail = discDetail;
            Metrics[2].Warning = discWarning;
            Metrics[2].ValueBrush = discValueBrush;
            Metrics[2].IsEstimating = anyEstimating;
            Metrics[3].Value = BackendSummary;
        }
        else
        {
            Metrics.Clear();
            Metrics.Add(new MetricTile("Queued Videos", Queue.Count.ToString(), Queue.Count == 0 ? "Add URLs to begin" : "Ready for workflow"));
            Metrics.Add(new MetricTile("Channels", channels.ToString(), "Menu grouping source"));
            var discTile = new MetricTile("Disc Usage", discValue, discDetail,
                warning: discWarning, valueBrush: discValueBrush, tooltip: DiscUsageTooltip);
            discTile.IsEstimating = anyEstimating;
            Metrics.Add(discTile);
            Metrics.Add(new MetricTile("Backend", BackendSummary, "Author / burn"));
        }

        OnPropertyChanged(nameof(ProjectSummary));
    }

    public void AddRecentActivity(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        RecentActivity.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");

        while (RecentActivity.Count > 100)
        {
            RecentActivity.RemoveAt(RecentActivity.Count - 1);
        }
    }

    private static TubeBurnProject CreateDefaultProject()
    {
        var settings = new ProjectSettings(
            VideoStandard.Ntsc,
            DiscMediaKind.Dvd5,
            8,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "TubeBurn",
                "Output"),
            PreferExternalAuthoring: false,
            BurnEnabled: true,
            EjectAfterBurn: true);

        return new TubeBurnProject(
            "TubeBurn Project",
            settings,
            []);
    }

    private static VideoStandard ParseStandard(string value) =>
        string.Equals(value, "PAL", StringComparison.OrdinalIgnoreCase) ? VideoStandard.Pal : VideoStandard.Ntsc;

    private static DiscMediaKind ParseMediaKind(string? value) =>
        Enum.GetValues<DiscMediaKind>().FirstOrDefault(kind => kind.DisplayName == value);

    private static int ParseWriteSpeed(string value) =>
        int.TryParse(value.TrimEnd('x', 'X'), out var speed) ? speed : 8;

    internal static int ParseVideoBitrate(string? value) =>
        int.TryParse(string.Concat((value ?? "").Where(char.IsAsciiDigit)), out var mbps) ? mbps * 1000 : 6000;

    private string FormatVideoBitrate(int kbps) =>
        VideoBitrates.FirstOrDefault(option => ParseVideoBitrate(option) == kbps)
        ?? (ParseMediaKind(SelectedDiscType).IsBluray ? DefaultBlurayBitrate : DvdBitrates[0]);

    /// <summary>
    /// Estimate transcoded file size from target bitrate and duration.
    /// DVD MPEG-2 with capped maxrate typically averages ~85% of target due to
    /// VBR efficiency on low-complexity frames. Audio is 192 kbps AC3 + overhead.
    /// </summary>
    internal static long EstimateSizeFromBitrate(int videoBitrateKbps, int durationSeconds = 600)
    {
        const double vbrEfficiency = 0.85;
        var videoBytesPerSec = (long)(videoBitrateKbps * 1000 / 8 * vbrEfficiency);
        var overheadBytesPerSec = 250L * 1000 / 8;
        return (videoBytesPerSec + overheadBytesPerSec) * durationSeconds;
    }

    private static VideoSource ToVideoSource(QueuedVideoItem item) =>
        new(item.Url, item.Title, item.ThumbnailPath, ParseDuration(item.Duration),
            item.SourcePath, item.TranscodedPath, item.EstimatedSizeBytes, item.AspectRatio,
            item.IsTitleEdited, item.MenuId.Length > 0, item.OriginalTitle,
            item.MenuId.Length > 0
                ? new VideoOrigin(item.Channel, item.ChannelUrl, item.PlaylistUrl, item.PlaylistTitle, item.PlaylistThumbnailPath)
                : null);

    private static TimeSpan ParseDuration(string duration) =>
        TimeSpan.TryParse(duration, out var parsed) ? parsed : TimeSpan.Zero;

    internal static bool IsHostnameLikeChannel(string channel) =>
        string.IsNullOrWhiteSpace(channel) ||
        channel.Contains('@') && channel.Contains('.') && !channel.Contains(' ') || // some sites give the uploader's email address
        channel.Contains('.') && Uri.CheckHostName(channel.Replace("www.", "")) != UriHostNameType.Unknown;

    private static string CreateMediaBaseName(Uri uri, string originalUrl)
    {
        if (uri.Host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
        {
            var id = GetQueryValue(uri.Query, "v");
            if (!string.IsNullOrWhiteSpace(id))
            {
                return Slugify($"yt-{id}");
            }

            // youtube.com/shorts/ID
            if (uri.AbsolutePath.StartsWith("/shorts/", StringComparison.OrdinalIgnoreCase))
            {
                var shortsId = uri.AbsolutePath["/shorts/".Length..].Trim('/');
                if (!string.IsNullOrWhiteSpace(shortsId))
                {
                    return Slugify($"yt-{shortsId}");
                }
            }
        }

        if (uri.Host.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            var id = uri.AbsolutePath.Trim('/');
            if (!string.IsNullOrWhiteSpace(id))
            {
                return Slugify($"yt-{id}");
            }
        }

        var stem = Slugify(Path.GetFileNameWithoutExtension(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = "video";
        }

        return $"{stem}-{ComputeShortHash(originalUrl)}";
    }

    private static string GetQueryValue(string query, string key)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        var trimmed = query.TrimStart('?');
        foreach (var segment in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kvp = segment.Split('=', 2);
            if (kvp.Length == 2 && string.Equals(kvp[0], key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(kvp[1]);
            }
        }

        return string.Empty;
    }

    private static string ComputeShortHash(string input)
    {
        using var sha = SHA1.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes.AsSpan(0, 4)).ToLowerInvariant();
    }

    public static string Slugify(string value)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var cleaned = new string(value
            .ToLowerInvariant()
            .Select(ch => invalidChars.Contains(ch) || char.IsWhiteSpace(ch) ? '-' : ch)
            .ToArray());

        return cleaned.Trim('-');
    }

    private static string HumanizeSlug(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Queued Video";
        }

        return string.Join(
            ' ',
            value.Split('-', StringSplitOptions.RemoveEmptyEntries)
                .Select(segment => char.ToUpperInvariant(segment[0]) + segment[1..]));
    }

    private static string? NormalizeToolPath(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeBurnDevice(string value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value, AutoBurnDriveLabel, StringComparison.OrdinalIgnoreCase)
            ? null
            : value.Trim();

    private static string EnsureUniqueSlug(string baseSlug, HashSet<string> usedSlugs)
    {
        if (!usedSlugs.Contains(baseSlug))
        {
            return baseSlug;
        }

        var suffix = 2;
        while (usedSlugs.Contains($"{baseSlug}-{suffix}"))
        {
            suffix++;
        }

        return $"{baseSlug}-{suffix}";
    }

    private const string AutoBurnDriveLabel = "Auto-detect";
}

public sealed class MetricTile : ObservableObject
{
    private string _label = string.Empty;
    private string _value = string.Empty;
    private string _detail = string.Empty;
    private string? _warning;
    private IBrush? _valueBrush;
    private string? _tooltip;
    private bool _isEstimating;

    public MetricTile(string label, string value, string detail, string? warning = null, IBrush? valueBrush = null, string? tooltip = null)
    {
        _label = label;
        _value = value;
        _detail = detail;
        _warning = warning;
        _valueBrush = valueBrush;
        _tooltip = tooltip;
    }

    public string Label
    {
        get => _label;
        set => SetProperty(ref _label, value);
    }

    public string Value
    {
        get => _value;
        set => SetProperty(ref _value, value);
    }

    public string Detail
    {
        get => _detail;
        set => SetProperty(ref _detail, value);
    }

    public string? Warning
    {
        get => _warning;
        set
        {
            if (SetProperty(ref _warning, value))
                OnPropertyChanged(nameof(HasWarning));
        }
    }

    public bool HasWarning => Warning is not null;

    public IBrush? ValueBrush
    {
        get => _valueBrush;
        set => SetProperty(ref _valueBrush, value);
    }

    public string? Tooltip
    {
        get => _tooltip;
        set
        {
            if (SetProperty(ref _tooltip, value))
                OnPropertyChanged(nameof(HasTooltip));
        }
    }

    public bool HasTooltip => Tooltip is not null;

    public bool IsEstimating
    {
        get => _isEstimating;
        set => SetProperty(ref _isEstimating, value);
    }
}

public sealed partial class QueuedVideoItem : ObservableObject
{
    private string _title = string.Empty;
    private string _channel = string.Empty;
    private string _duration = "--:--";
    private string _status = "Queued";
    private string _detail = string.Empty;
    private double _progress;
    private string _sourcePath = string.Empty;
    private string _transcodedPath = string.Empty;
    private string _thumbnailPath = string.Empty;
    private string _channelUrl = string.Empty;
    private string _channelBannerPath = string.Empty;
    private string _channelAvatarPath = string.Empty;
    private string _playlistUrl = string.Empty;
    private string _playlistTitle = string.Empty;
    private string _playlistThumbnailPath = string.Empty;
    private bool _isEstimating;
    private long _estimatedSizeBytes;

    public string Url { get; init; } = string.Empty;

    public bool IsEstimating
    {
        get => _isEstimating;
        set => SetProperty(ref _isEstimating, value);
    }

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    /// <summary>The title as typed by the user, which metadata must not replace. Blank restores the original.</summary>
    public string EditableTitle
    {
        get => Title;
        set
        {
            var title = value?.Trim() ?? string.Empty;
            if (title.Length == 0 && IsTitleEdited && OriginalTitle.Length > 0)
            {
                Title = OriginalTitle;
                IsTitleEdited = false;
                return;
            }
            if (title.Length == 0 || title == Title)
            {
                OnPropertyChanged();
                return;
            }
            IsTitleEdited = true;
            Title = title;
        }
    }

    public string Channel
    {
        get => _channel;
        set => SetProperty(ref _channel, value);
    }

    public string Duration
    {
        get => _duration;
        set => SetProperty(ref _duration, value);
    }

    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public string Detail
    {
        get => _detail;
        set => SetProperty(ref _detail, value);
    }

    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    public string SourcePath
    {
        get => _sourcePath;
        set => SetProperty(ref _sourcePath, value);
    }

    public string TranscodedPath
    {
        get => _transcodedPath;
        set => SetProperty(ref _transcodedPath, value);
    }

    public string ThumbnailPath
    {
        get => _thumbnailPath;
        set => SetProperty(ref _thumbnailPath, value);
    }

    public string ChannelUrl
    {
        get => _channelUrl;
        set => SetProperty(ref _channelUrl, value);
    }

    public string ChannelBannerPath
    {
        get => _channelBannerPath;
        set => SetProperty(ref _channelBannerPath, value);
    }

    public string ChannelAvatarPath
    {
        get => _channelAvatarPath;
        set => SetProperty(ref _channelAvatarPath, value);
    }

    public string PlaylistUrl
    {
        get => _playlistUrl;
        set
        {
            if (SetProperty(ref _playlistUrl, value))
                OnPropertyChanged(nameof(IsFromPlaylist));
        }
    }

    public string PlaylistTitle
    {
        get => _playlistTitle;
        set
        {
            if (SetProperty(ref _playlistTitle, value))
                OnPropertyChanged(nameof(IsFromPlaylist));
        }
    }

    public string PlaylistThumbnailPath
    {
        get => _playlistThumbnailPath;
        set => SetProperty(ref _playlistThumbnailPath, value);
    }

    public bool IsFromPlaylist => !string.IsNullOrWhiteSpace(_playlistUrl);

    public DvdAspectRatio AspectRatio { get; set; } = DvdAspectRatio.Wide16x9;

    public long EstimatedSizeBytes
    {
        get => _estimatedSizeBytes;
        set => SetProperty(ref _estimatedSizeBytes, value);
    }
}

public sealed class ChannelOverrideEntry : ObservableObject
{
    private string _resolvedName = string.Empty;
    private string _displayName = string.Empty;
    private bool _isOverridden;

    public ChannelOverrideEntry(string channelUrl, string resolvedName)
    {
        ChannelUrl = channelUrl;
        _resolvedName = resolvedName;
        _displayName = resolvedName;
    }

    public string ChannelUrl { get; }

    public string ResolvedName
    {
        get => _resolvedName;
        set
        {
            if (SetProperty(ref _resolvedName, value))
            {
                if (!_isOverridden)
                    DisplayName = value;
            }
        }
    }

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (SetProperty(ref _displayName, value))
                IsOverridden = !string.IsNullOrWhiteSpace(_displayName) && !string.Equals(_displayName, _resolvedName, StringComparison.Ordinal);
        }
    }

    public bool IsOverridden
    {
        get => _isOverridden;
        private set => SetProperty(ref _isOverridden, value);
    }

    public void ResetToResolved()
    {
        DisplayName = _resolvedName;
    }
}

public sealed class PipelineStageItem : ObservableObject
{
    private string _state;
    private IBrush _accentBrush;
    private bool _isRetryAvailable;
    private bool _isCleanupEnabled;
    private bool _isRedoable;
    private string _stageDetail;
    private double _stageProgress;

    public PipelineStageItem(string name, string detail, string state, IBrush accentBrush, string? cleanupFolder = null)
    {
        Name = name;
        _stageDetail = detail;
        _state = state;
        _accentBrush = accentBrush;
        CleanupFolder = cleanupFolder;
    }

    public string Name { get; }

    public string Detail
    {
        get => _stageDetail;
        set => SetProperty(ref _stageDetail, value);
    }

    /// <summary>What the step is called on screen.</summary>
    public string Label => Name switch { "Transcode" => "Convert", "Author" => "Make menus", _ => Name };

    /// <summary>How far an active step has come, when known.</summary>
    public double Progress
    {
        get => _stageProgress;
        set
        {
            if (SetProperty(ref _stageProgress, value))
                NotifyProgress();
        }
    }

    public double BarValue => State is "Done" ? 100 : State is "Pending" or "Ready" or "Blocked" ? 0 : Progress;

    public bool IsWorkingBlind => State == "Active" && (Name is "Author" or "Burn");

    public string StateLabel => State switch
    {
        "Active" => IsWorkingBlind || Progress <= 0 ? "Working" : $"{Progress:0}%",
        "Pending" => "Waiting",
        "Needs attention" => "Failed",
        "Blocked" => "Not started",
        _ => State,
    };

    public bool IsFailed => State == "Needs attention";

    private void NotifyProgress()
    {
        OnPropertyChanged(nameof(BarValue));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(IsWorkingBlind));
        OnPropertyChanged(nameof(IsFailed));
    }

    /// <summary>
    /// The folder path this stage's cleanup button deletes, or null if cleanup is not applicable.
    /// </summary>
    public string? CleanupFolder { get; }

    public bool HasCleanupFolder => CleanupFolder is not null;

    public string State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                if (value is "Pending" or "Active")
                    _stageProgress = 0;
                NotifyProgress();
                OnPropertyChanged(nameof(IsStateVisible));
                OnPropertyChanged(nameof(RerunLabel));
            }
        }
    }

    public IBrush AccentBrush
    {
        get => _accentBrush;
        set => SetProperty(ref _accentBrush, value);
    }

    /// <summary>
    /// True when the stage completed successfully and all prior stages are also Done.
    /// The UI shows a "Redo" button on hover when this is true.
    /// </summary>
    public bool IsRedoable
    {
        get => _isRedoable;
        set
        {
            if (SetProperty(ref _isRedoable, value))
                OnPropertyChanged(nameof(CanRerun));
        }
    }

    public bool CanRerun => IsRedoable || IsRetryAvailable;

    public bool IsAuthoring => Name == "Author";

    /// <summary>
    /// True when the stage failed and all prior stages are Done.
    /// The UI shows a "Retry" button (always visible, not just on hover).
    /// </summary>
    public bool IsRetryAvailable
    {
        get => _isRetryAvailable;
        set
        {
            if (SetProperty(ref _isRetryAvailable, value))
            {
                OnPropertyChanged(nameof(CanRerun));
                OnPropertyChanged(nameof(IsStateVisible));
                OnPropertyChanged(nameof(RerunLabel));
            }
        }
    }

    public string RerunLabel => IsRetryAvailable ? "Retry" : State == "Ready" ? "Go" : "Redo";

    public bool IsCleanupEnabled
    {
        get => _isCleanupEnabled;
        set => SetProperty(ref _isCleanupEnabled, value);
    }

    public bool IsStateVisible => !IsRetryAvailable;
}

public sealed class ToolStatusItem : ObservableObject
{
    public bool IsAvailable => Status == "Available";

    public string ShortDetail
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return !IsForThisSystem ? "Windows only" : !IsAvailable ? "Not found" : home.Length > 1 && Detail.StartsWith(home, StringComparison.Ordinal) ? "~" + Detail[home.Length..] : Detail;
        }
    }

    /// <summary>Tools that come with the system have no path to change.</summary>
    public bool CanChange => Name is not "drutil" && IsForThisSystem;

    private bool IsForThisSystem => Name is not "ImgBurn" || OperatingSystem.IsWindows();

    public ToolStatusItem(string name, string status, string detail, IBrush accentBrush)
    {
        Name = name;
        Status = status;
        Detail = detail;
        AccentBrush = accentBrush;
    }

    public string Name { get; }

    public string Status { get; }

    public string Detail { get; }

    public IBrush AccentBrush { get; }
}

public sealed class BurnButtonLabelConverter : Avalonia.Data.Converters.IValueConverter
{
    public static readonly BurnButtonLabelConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => value is true ? "Burn disc" : "Build only";

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BoolToOpacityConverter : Avalonia.Data.Converters.IValueConverter
{
    public static readonly BoolToOpacityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => value is true ? 1.0 : 0.35;

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BackendOption : System.ComponentModel.INotifyPropertyChanged
{
    public string Label { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;

    private bool _isEnabled = true;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled != value)
            {
                _isEnabled = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsEnabled)));
            }
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => Label;
}
