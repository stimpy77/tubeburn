using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TubeBurn.App.ViewModels;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;
using TubeBurn.Infrastructure;

namespace TubeBurn.App;

public partial class MainWindow : Window
{
    private readonly ProjectFileService _projectFileService = new();
    private readonly ToolDiscoveryService _toolDiscoveryService = new();
    private readonly MediaPipelineService _mediaPipelineService = new();
    private readonly AuthoringBackendSelector _backendSelector = new();
    private readonly DiscBurnService _discBurnService = new();
    private string? _preparedMedia;
    private string? _preparedFiles;
    private FinishedDisc? _disc;
    private bool _burnFailed;
    private CancellationTokenSource? _buildCts;
    private string? _redoStartStage;
    internal readonly SemaphoreSlim _saving = new(1, 1);
    private bool _isAskingToSave;
    private bool _isClosing;
    private bool _mayClose;

    public MainWindow()
    {
        InitializeComponent();
        // Leave room for the window's own buttons.
        TitleBar.Margin = OperatingSystem.IsMacOS() ? new Thickness(84, 0, 16, 0) : new Thickness(16, 0, 150, 0);
        _previewTimer.Tick += OnPreviewTimerTick;
        AddHandler(PointerPressedEvent, OnRowPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnRowMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnRowReleased, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer == _dragPointer)
                StopDragging();
        };
        AddHandler(DragDrop.DragOverEvent, OnFilesDragOver);
        AddHandler(DragDrop.DropEvent, OnFilesDropped);
        AddHandler(DragDrop.DragLeaveEvent, OnFilesDragLeave);
        PendingUrlsTextBox.Watermark = "Paste links here, one per line\n" +
            (OperatingSystem.IsMacOS() ? "⌘ Return: new line\nReturn: add them" : "Ctrl+Enter: new line\nEnter: add them");
        PendingUrlsTextBox.AddHandler(KeyDownEvent, OnLinksKeyDown, RoutingStrategies.Tunnel);
        AppLog.Info("Main window initialized.");
    }

    private MainWindowViewModel ViewModel => (MainWindowViewModel)DataContext!;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _mayClose || DataContext is not MainWindowViewModel)
            return;
        FinishTypingName();
        if (!ViewModel.CheckForChanges() && _saving.CurrentCount > 0)
            return;
        e.Cancel = true; // closed again once the question is answered or the file is written
        if (!_isClosing)
            _ = CloseWhenSavedAsync();
    }

    private async Task CloseWhenSavedAsync()
    {
        _isClosing = true; // two of these would wait for each other
        try
        {
            do
            {
                // Every save that was asked for is finished first, also those that are still waiting.
                while (_saving.CurrentCount == 0)
                {
                    await _saving.WaitAsync();
                    _saving.Release();
                }
                if (!await MayLeaveProjectAsync())
                    return;
            }
            while (_saving.CurrentCount == 0);
        }
        finally
        {
            _isClosing = false;
        }
        _mayClose = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _previewTimer.Stop();
        base.OnClosed(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.IsAdvanced = AppPreferences.Load().IsAdvanced;
            viewModel.MenusChanged += SchedulePreview;
            viewModel.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(MainWindowViewModel.IsAdvanced))
                    ArrangeColumns();
            };
            ArrangeColumns();
            viewModel.SetLogFilePath(AppLog.GetCurrentLogFilePath());
            viewModel.SetAvailableBurnDrives(DiscoverBurnDriveOptions());
            viewModel.SetToolStatuses(_toolDiscoveryService.Discover(viewModel.BuildProject().Settings));
        }
    }

    private async void OnImportUrlsClick(object? sender, RoutedEventArgs e)
    {
        if (!StorageProvider.CanOpen)
        {
            ViewModel.Notify("Open file dialog is not available on this platform.");
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import a list of links",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Text Files")
                {
                    Patterns = ["*.txt", "*.md", "*.list"],
                    MimeTypes = ["text/plain"],
                },
                FilePickerFileTypes.All,
            ],
        });

        if (files.Count == 0)
        {
            return;
        }

        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        var content = await reader.ReadToEndAsync();
        if (IsLockedByBuild())
            return;
        ViewModel.ImportUrlsFromText(content);
        AddPendingLinks();
    }

    private void OnAddUrlsClick(object? sender, RoutedEventArgs e) => AddPendingLinks();

    private void AddPendingLinks()
    {
        if (IsLockedByBuild())
            return;
        ViewModel.AddPendingUrlsToQueue();
        StartLookups();
    }

    private async void OnChooseOutputFolderClick(object? sender, RoutedEventArgs e)
    {
        if (!StorageProvider.CanPickFolder)
        {
            ViewModel.Notify("Folder picker is not available on this platform.");
            return;
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose the output folder",
            AllowMultiple = false,
        });

        if (folders.Count == 0)
        {
            return;
        }

        if (folders[0].Path.LocalPath is { } path && !IsLockedByBuild())
        {
            ViewModel.SetOutputFolder(path);
        }
    }

    private void OnChangeToolClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: ToolStatusItem tool } button)
            return;
        ShowMenu(button,
            Entry($"Choose {tool.Name}...", () => _ = BrowseToolPathAsync(tool.Name)),
            Entry("Find it automatically", () => UseToolPath(tool.Name, string.Empty)));
    }

    private async Task BrowseToolPathAsync(string toolName)
    {
        if (!StorageProvider.CanOpen)
        {
            ViewModel.Notify("Open file dialog is not available on this platform.");
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Where is {toolName}?",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Executable")
                {
                    Patterns = OperatingSystem.IsWindows() ? ["*.exe"] : ["*"],
                },
                FilePickerFileTypes.All,
            ],
        });

        if (files.Count > 0 && files[0].TryGetLocalPath() is { Length: > 0 } path)
            UseToolPath(toolName, path);
    }

    private void UseToolPath(string toolName, string path)
    {
        ViewModel.SetToolPath(toolName, path);
        ViewModel.SetToolStatuses(_toolDiscoveryService.Discover(ViewModel.BuildProject().Settings));
        LookUpWithNewTools();
    }

    /// <summary>Clicking beside a name being typed finishes it.</summary>
    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && !source.GetSelfAndVisualAncestors().Any(static visual => visual is TextBox))
            FocusManager?.ClearFocus();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ArrangeColumns();
    }

    /// <summary>Gives each view its columns, tighter in a small window.</summary>
    private void ArrangeColumns()
    {
        var isAdvanced = (DataContext as MainWindowViewModel)?.IsAdvanced ?? true;
        var isNarrow = Bounds.Width < 1380;
        Classes.Set("narrow", isNarrow);
        ContentGrid.ColumnDefinitions[1].Width = new GridLength(isAdvanced ? isNarrow ? 300 : 316 : 0);
        ContentGrid.ColumnDefinitions[2].Width = new GridLength(isAdvanced ? isNarrow ? 330 : 372 : isNarrow ? 420 : 480);
    }

    private void OnWindowDragStripPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        // Don't drag when clicking on interactive controls.
        if (e.Source is Control source &&
            source.GetLogicalAncestors().Any(a => a is Button or ComboBox or TextBox or CheckBox))
            return;

        BeginMoveDrag(e);
    }

    private void OnDiscoverToolsClick(object? sender, RoutedEventArgs e)
    {
        ExternalToolPathResolver.RefreshPath();
        ViewModel.SetAvailableBurnDrives(DiscoverBurnDriveOptions());
        var tools = _toolDiscoveryService.Discover(ViewModel.BuildProject().Settings);
        ViewModel.SetToolStatuses(tools);
        ViewModel.ShowCommandPreview([]);
        LookUpWithNewTools();
        var availableCount = tools.Count(tool => tool.IsAvailable);
        AppLog.Info($"Tool discovery refreshed. Available: {availableCount}/{tools.Count}.");
    }

    /// <summary>Saves to the project's own file, and asks for one only the first time.</summary>
    private async void OnSaveProjectClick(object? sender, RoutedEventArgs e) => await SaveProjectAsync();

    /// <summary>Another project can't take this one's place while it is being written.</summary>
    private bool IsStillSaving()
    {
        if (_saving.CurrentCount > 0)
            return false;
        ViewModel.Notify("The project is still being saved. Try again in a moment.");
        return true;
    }

    private async void OnSaveProjectAsClick(object? sender, RoutedEventArgs e) => await SaveProjectAsAsync();

    private async Task SaveProjectAsAsync()
    {
        if (!StorageProvider.CanSave)
        {
            ViewModel.Notify("Save file dialog is not available on this platform.");
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save TubeBurn Project",
            SuggestedFileName = Path.GetFileName(ViewModel.ProjectPath) ?? $"{MainWindowViewModel.Slugify(ViewModel.ProjectName)}.json",
            DefaultExtension = "json",
            ShowOverwritePrompt = true,
            FileTypeChoices =
            [
                new FilePickerFileType("TubeBurn Project")
                {
                    Patterns = ["*.json"],
                },
            ],
        });

        if (file is null)
        {
            return;
        }

        var path = file.Path.LocalPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await SaveProjectAsync(path);
    }

    /// <summary>
    /// Saves the project as it is now, to <paramref name="newPath"/> or else to its own file. Saves run one at a time
    /// and in order. Which file is its own is decided when it is this one's turn, since a "Save as" may come before it.
    /// </summary>
    private async Task SaveProjectAsync(string? newPath = null)
    {
        FinishTypingName();
        if (newPath is not null && ViewModel.HasDefaultName)
            ViewModel.ProjectName = Path.GetFileNameWithoutExtension(newPath);
        var (project, edits, number) = (ViewModel.BuildProject(forSaving: true), ViewModel.EditCount, ViewModel.ProjectNumber);
        await _saving.WaitAsync();
        try
        {
            if ((newPath ?? ViewModel.ProjectPath) is { } path)
            {
                await _projectFileService.SaveAsync(project, path);
                AppLog.Info($"Project saved: {path}");
                if (ViewModel.ProjectNumber != number)
                    return; // another project was opened or started meanwhile
                ViewModel.ProjectPath = path;
                ViewModel.MarkSaved(project, edits);
                ViewModel.Notify($"Saved to {path}");
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewModel.Notify($"Couldn't save the project: {ex.Message}");
            return;
        }
        finally
        {
            _saving.Release();
        }
        await SaveProjectAsAsync(); // it has no file yet
    }

    private async void OnNewProjectClick(object? sender, RoutedEventArgs e)
    {
        if (IsStillSaving() || !await MayLeaveProjectAsync())
            return;
        if (IsLockedByBuild())
            return;
        ViewModel.StartNewProject();
        ViewModel.SetToolStatuses(_toolDiscoveryService.Discover(ViewModel.BuildProject().Settings));
        (_preparedMedia, _preparedFiles, _disc, _burnFailed) = (null, null, null, false);
    }

    /// <summary>Asks what to do with unsaved changes, if there are any. False when the project has to stay open.</summary>
    private async Task<bool> MayLeaveProjectAsync()
    {
        if (_isAskingToSave)
            return false;
        FinishTypingName();
        if (!ViewModel.CheckForChanges())
            return true;
        _isAskingToSave = true;
        try
        {
            var number = ViewModel.ProjectNumber;
            var answer = await new SaveChangesWindow(ViewModel.ProjectName).ShowDialog<SaveChangesAnswer>(this);
            if (ViewModel.ProjectNumber != number)
                return false; // the answer was about another project
            if (answer != SaveChangesAnswer.Save)
                return answer == SaveChangesAnswer.Discard;
            await SaveProjectAsync();
            FinishTypingName();
            return ViewModel.ProjectNumber == number && !ViewModel.IsEdited; // still edited when saving failed or was called off
        }
        finally
        {
            _isAskingToSave = false;
        }
    }

    /// <summary>A name that is still being typed counts too.</summary>
    private void FinishTypingName()
    {
        if (FocusManager?.GetFocusedElement() is TextBox name && name.Classes.Contains("name"))
            FocusManager.ClearFocus();
    }

    private async void OnLoadProjectClick(object? sender, RoutedEventArgs e)
    {
        if (!StorageProvider.CanOpen)
        {
            ViewModel.Notify("Open file dialog is not available on this platform.");
            return;
        }

        if (IsStillSaving() || !await MayLeaveProjectAsync())
            return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load TubeBurn Project",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("TubeBurn Project")
                {
                    Patterns = ["*.json"],
                    MimeTypes = ["application/json", "text/plain"],
                },
            ],
        });

        if (files.Count == 0)
        {
            return;
        }

        var path = files[0].Path.LocalPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        TubeBurnProject project;
        try
        {
            project = await _projectFileService.LoadAsync(path);
            if (IsStillSaving() || IsLockedByBuild())
                return;
            ViewModel.LoadProject(project);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            ViewModel.Notify($"Couldn't open {Path.GetFileName(path)}: {ex.Message}");
            return;
        }
        if (ViewModel.HasDefaultName)
            ViewModel.ProjectName = Path.GetFileNameWithoutExtension(path);
        ViewModel.ProjectPath = path;
        ViewModel.MarkSaved();
        ViewModel.SetToolStatuses(_toolDiscoveryService.Discover(ViewModel.BuildProject().Settings));
        ViewModel.RefreshEstimatedSizesFromDisk();
        (_preparedMedia, _preparedFiles, _disc, _burnFailed) = (null, null, null, false);
        AppLog.Info($"Project loaded: {path}");
        StartLookups();
    }

    private void OnStopBuildClick(object? sender, RoutedEventArgs e)
    {
        _buildCts?.Cancel();
        AppLog.Info("Build stop requested by user.");
        ViewModel.AddRecentActivity("Build stop requested.");
    }

    private async void OnBuildAndBurnClick(object? sender, RoutedEventArgs e)
    {
        ViewModel.SetAvailableBurnDrives(DiscoverBurnDriveOptions());
        AppLog.Info($"Build requested. Queue count: {ViewModel.Queue.Count}.");
        await RunBuildAsync(async cancellationToken =>
        {
            var project = ViewModel.BuildProject();
            var (estimated, capacity) = (SizeOf(project), project.Settings.MediaKind.CapacityBytes);
            if (estimated > capacity)
            {
                // Pre-build estimate may be inaccurate — warn but don't block.
                // The post-transcode check with actual file sizes is the real gate.
                AppLog.Warn($"Pre-build estimate over capacity ({estimated / 1e9:0.00} GB > {capacity / 1e9:0.00} GB). Proceeding — will re-check after transcode.");
                ViewModel.AddRecentActivity($"Estimate near/over {project.Settings.MediaKind.DisplayName} capacity — will verify after transcode.");
            }

            var tools = _toolDiscoveryService.Discover(project.Settings);
            ViewModel.SetToolStatuses(tools);

            // After a failed burn, the disc doesn't have to be made again.
            if (_burnFailed && ViewModel.BurnEnabled && FindDiscFor(project) is { } directory)
            {
                ViewModel.PrepareBurnRetry(directory);
                AppLog.Info($"Burn retry requested. Reusing authored artifacts from {directory}.");
                await ExecuteBurnStageAsync(project, directory, markBurnStageStarted: false, cancellationToken);
                return;
            }

            ViewModel.BeginBuild();
            AppLog.Info("Build started. Tool discovery completed.");
            await ExecuteFromStageAsync("Download", tools, cancellationToken);
        });
    }

    private async void OnRedoStageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PipelineStageItem stage })
            return;

        if (stage.Name == "Burn" && !ViewModel.BurnEnabled)
        {
            ViewModel.BuildStatus = "Turn on \"Burn to disc\" first.";
            return;
        }

        await RunBuildAsync(async cancellationToken =>
        {
            // Re-snapshot project with current UI settings (picks up any changes)
            var project = ViewModel.BuildProject();
            var tools = _toolDiscoveryService.Discover(project.Settings);
            ViewModel.SetToolStatuses(tools);

            // A step can only be repeated by itself if what the earlier ones made still matches the project.
            var start = stage.Name;
            if (start == "Burn" && FindDiscFor(project) is null || start == "Author" && !IsMediaReadyFor(project))
            {
                start = "Download";
                ViewModel.AddRecentActivity("The project changed since that step, so the disc is made again from the start.");
            }

            _redoStartStage = start;
            try
            {
                ViewModel.ResetStagesFrom(start);
                ViewModel.BuildStatus = $"Re-running from {start}...";
                ViewModel.AddRecentActivity($"Redo triggered from {start} stage (settings refreshed).");
                await ExecuteFromStageAsync(start, tools, cancellationToken);
            }
            finally
            {
                _redoStartStage = null;
            }
        });
    }

    /// <summary>Runs one build at a time, with Stop working from the first moment.</summary>
    private async Task RunBuildAsync(Func<CancellationToken, Task> build)
    {
        if (ViewModel.IsBusy)
            return;
        using var cancellation = new CancellationTokenSource();
        _buildCts = cancellation;
        ViewModel.IsBusy = true;
        try
        {
            LookUpWithNewTools();
            // Trouble reading a link may have been temporary.
            foreach (var item in ViewModel.Queue.Where(static item => item.Status == "Can't read" && !item.WaitsForTool).ToList())
                LookUpAgain(item);
            if (!_lookups.IsCompleted)
            {
                // A link may still turn out to be a playlist.
                ViewModel.BuildStatus = "Reading the links first.";
                await _lookups.WaitAsync(cancellation.Token);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (ViewModel.Queue.Count == 0)
            {
                ViewModel.EndBusy("Add at least one video first.");
                AppLog.Warn("Build blocked: queue is empty.");
                return;
            }
            await build(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ViewModel.EndBusy("Build stopped by user.");
            AppLog.Info("Build stopped by user.");
        }
        catch (Exception ex)
        {
            ViewModel.EndBusy($"Build failed: {ex.Message}");
            AppLog.Error("Build flow threw an exception.", ex);
        }
        finally
        {
            _buildCts = null;
            ViewModel.IsBusy = false;
        }
    }

    private static long SizeOf(TubeBurnProject project) => project.Videos.Sum(static video => video.EstimatedSizeBytes);

    private static bool IsAvailable(IReadOnlyList<ToolAvailability> tools, string name) =>
        tools.Any(tool => tool.ToolName == name && tool.IsAvailable);

    private async Task ExecuteFromStageAsync(string startStage, IReadOnlyList<ToolAvailability> tools, CancellationToken cancellationToken)
    {
        var project = ViewModel.BuildProject();
        if (startStage == "Burn")
        {
            if (FindDiscFor(project) is { } finished)
                await ExecuteBurnStageAsync(project, finished, markBurnStageStarted: true, cancellationToken);
            return;
        }

        // Before anything else, since a picture's lookup can also tell which channel a video belongs to.
        await EnsureThumbnailsDownloadedAsync(cancellationToken);
        await OpenRemainingPlaylistsAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        project = ViewModel.BuildProject();

        if (startStage == "Author" && !IsMediaReadyFor(project))
            startStage = "Download";

        var workingDirectory = NewWorkingDirectory(project);
        AppLog.Info($"Working directory prepared: {workingDirectory}");
        try
        {
            await _projectFileService.SaveAsync(project, Path.Combine(workingDirectory, "project-state.json"), cancellationToken);
            if (startStage != "Author")
            {
                if (await PrepareMediaAsync(project, startStage, workingDirectory, tools, cancellationToken) is not { } prepared)
                    return;
                project = prepared;
                await _projectFileService.SaveAsync(project, Path.Combine(workingDirectory, "project-state.json"), cancellationToken);
            }

            if (!await AuthorDiscAsync(project, workingDirectory, tools, cancellationToken))
                return;
        }
        finally
        {
            // Everything here so far is TubeBurn's, also after a failure. Later the user may add files.
            new MadeFiles(project.Settings.OutputDirectory).Record(Directory.EnumerateFiles(workingDirectory, "*", SearchOption.AllDirectories));
        }

        if (ViewModel.BurnEnabled)
        {
            await ExecuteBurnStageAsync(project, workingDirectory, markBurnStageStarted: true, cancellationToken);
        }
        else
        {
            ViewModel.EndBusy("Build completed. The disc was not burned because \"Burn to disc\" is off.");
            AppLog.Info("Build completed. Burn stage skipped by user toggle.");
        }
    }

    private static string NewWorkingDirectory(TubeBurnProject project)
    {
        var name = Path.Combine(project.Settings.OutputDirectory, ".tubeburn", $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(name);
        return name;
    }

    /// <summary>Downloads and converts the videos. Returns the project with what that found out, or null if it failed.</summary>
    private async Task<TubeBurnProject?> PrepareMediaAsync(
        TubeBurnProject project, string startStage, string workingDirectory, IReadOnlyList<ToolAvailability> tools, CancellationToken cancellationToken)
    {
        _preparedMedia = _preparedFiles = null;
        if (!IsAvailable(tools, "ffmpeg"))
        {
            ViewModel.MarkMediaPreparationFailed("Download", "ffmpeg is needed to convert the videos and make the menus.", null);
            AppLog.Warn("Build blocked: ffmpeg is unavailable.");
            return null;
        }

        if (startStage == "Transcode")
        {
            // Make every file again.
            var transcoded = Path.Combine(project.Settings.OutputDirectory, "transcoded");
            var manifest = TranscodeManifest.Load(transcoded);
            manifest.Invalidate();
            manifest.Save(transcoded);
        }

        // Without yt-dlp, videos that were downloaded before can still be used.
        var skipDownload = startStage == "Transcode" || !IsAvailable(tools, "yt-dlp") && project.Videos.Any(static video => !video.IsLocalFile);
        for (var attempt = 0; ; attempt++)
        {
            var signature = MediaSignature(project);
            AppLog.Info($"Media pipeline starting (from {startStage}, skipDownload={skipDownload}).");
            var result = await _mediaPipelineService.ExecuteAsync(
                project, workingDirectory,
                progress => Dispatcher.UIThread.Post(() => ApplyMediaProgress(progress)),
                cancellationToken, skipDownload);
            if (!result.Succeeded)
            {
                ViewModel.MarkMediaPreparationFailed(result.FailedStage ?? "Download", result.Summary, result.FailedUrl);
                AppLog.Warn($"Media pipeline failed: {result.Summary}");
                return null;
            }

            // Let the progress reports above arrive first; they carry titles and lengths.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            var updated = ViewModel.BuildProject();
            if (MediaSignature(updated) == signature)
            {
                project = updated;
                (_preparedMedia, _preparedFiles) = (signature, FileVersions(project));
                break;
            }
            if (MediaSignature(updated, withSubmenus: false) != MediaSignature(project, withSubmenus: false) || attempt == 2)
            {
                ViewModel.EndBusy("The project or one of its files changed while the disc was being made. Start again to use the changes.");
                return null;
            }
            // A video turned out to belong to another channel, whose videos may have another shape.
            project = updated;
            skipDownload = true;
        }
        AppLog.Info("Media pipeline completed.");

        // Re-check the disc's capacity with actual file sizes.
        ViewModel.RefreshEstimatedSizesFromDisk();
        project = ViewModel.BuildProject();
        var (actual, kind) = (SizeOf(project), project.Settings.MediaKind);
        if (actual > kind.CapacityBytes)
        {
            ViewModel.MarkOverCapacityBlocked(actual, kind.CapacityBytes, kind.DisplayName);
            AppLog.Warn($"Build blocked after transcode: over capacity. Actual={actual}, Capacity={kind.CapacityBytes}, Disc={kind.DisplayName}.");
            return null;
        }
        return project;
    }

    private async Task<bool> AuthorDiscAsync(
        TubeBurnProject project, string workingDirectory, IReadOnlyList<ToolAvailability> tools, CancellationToken cancellationToken)
    {
        ViewModel.MarkAuthoringStarted();
        AppLog.Info("Authoring started.");
        _disc = null;
        _burnFailed = false;
        if (project.Settings.PreferExternalAuthoring && !IsAvailable(tools, "dvdauthor"))
        {
            project = project with { Settings = project.Settings with { PreferExternalAuthoring = false } };
            AppLog.Warn("External authoring tools missing; falling back to native backend.");
        }

        var signature = _preparedMedia + MenuSignature(project); // before authoring, in case a picture is replaced meanwhile
        var pictures = PictureVersions(project);
        AuthoringResult result;
        if (!IsAvailable(tools, "ffmpeg") && (!project.Settings.PreferExternalAuthoring || project.Settings.MediaKind.IsBluray))
        {
            // Without this, the disc would come out without menus.
            result = new AuthoringResult(AuthoringBackendKind.NativePort, AuthoringResultStatus.Failed, "ffmpeg is needed to make the disc's menus.", [], []);
        }
        else
        {
            result = await _backendSelector.Select(project.Settings).AuthorAsync(new DvdBuildRequest(project, workingDirectory), cancellationToken);
        }

        ViewModel.ApplyBuildResult(result, workingDirectory);
        if (result.Status != AuthoringResultStatus.Succeeded)
        {
            AppLog.Warn($"Authoring incomplete ({result.Backend}, {result.Status}): {result.Summary}");
            return false;
        }
        AppLog.Info($"Authoring completed with status {result.Status} ({result.Backend}): {result.Summary}");
        _disc = new FinishedDisc(workingDirectory, signature, DiscVersion(workingDirectory), pictures);
        return true;
    }

    private async Task ExecuteBurnStageAsync(TubeBurnProject project, string workingDirectory, bool markBurnStageStarted, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ViewModel.BurnEnabled)
        {
            ViewModel.EndBusy("The disc was not burned because \"Burn to disc\" is off.");
            return;
        }
        if (markBurnStageStarted)
        {
            ViewModel.MarkBurnStarted();
            AppLog.Info("Burn stage started.");
        }

        var image = Path.Combine(workingDirectory, "tubeburn.iso");
        var hadImage = File.Exists(image);
        var burnResult = await _discBurnService.BurnAsync(workingDirectory, project.Settings, cancellationToken);
        if (!hadImage)
            new MadeFiles(project.Settings.OutputDirectory).Record(image); // some drives need one made first
        if (_disc?.Directory == workingDirectory)
            _disc = _disc with { Version = DiscVersion(workingDirectory) }; // burning may have made the image
        ViewModel.ApplyBurnResult(burnResult);
        AppLog.Info($"Burn stage outcome {burnResult.Outcome}: {burnResult.Summary}");
        _burnFailed = burnResult.Outcome == DiscBurnOutcome.Failed;

        if (burnResult.Outcome == DiscBurnOutcome.Succeeded)
        {
            if (ViewModel.EjectAfterBurn)
            {
                AppLog.Info("Ejecting disc after successful burn.");
                DiscBurnService.EjectDrive(project.Settings.BurnDevice);
            }
            try
            {
                ViewModel.ClearBuildFiles(project.Settings.OutputDirectory);
                AppLog.Info($"Working files removed after successful burn: {project.Settings.OutputDirectory}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"Burn succeeded but removing working files failed: {ex.Message}");
            }
        }
        else if (_burnFailed)
        {
            AppLog.Warn($"Burn failed. Retry is available without restarting earlier stages. Artifacts: {workingDirectory}");
        }
    }

    // ---- telling whether what was made before still matches the project ----

    /// <summary>The folder of the finished disc, if it holds exactly this project.</summary>
    private string? FindDiscFor(TubeBurnProject project) =>
        _disc is { } disc &&
        disc.Signature == MediaSignature(project) + MenuSignature(project) &&
        (File.Exists(Path.Combine(disc.Directory, "tubeburn.iso")) || Directory.Exists(Path.Combine(disc.Directory, "VIDEO_TS"))) &&
        disc.Version == DiscVersion(disc.Directory) &&
        // Pictures that are gone were cleaned up after a burn; the disc still has them.
        PictureVersions(project).All(picture => picture.Value is null || disc.Pictures.GetValueOrDefault(picture.Key) == picture.Value)
            ? disc.Directory
            : null;

    private bool IsMediaReadyFor(TubeBurnProject project) =>
        _preparedMedia == MediaSignature(project) && project.Videos.All(static video => File.Exists(video.TranscodedPath)) &&
        _preparedFiles == FileVersions(project);

    /// <summary>Tells whether any of the converted files was replaced.</summary>
    private static string FileVersions(TubeBurnProject project) => string.Join('|', project.Videos
        .OrderBy(static video => video.Url, StringComparer.Ordinal)
        .Select(static video => FileVersion(video.TranscodedPath) + FileVersion(Path.ChangeExtension(video.TranscodedPath, ".clpi"))));

    /// <summary>The pictures on the menus, to tell whether any was replaced.</summary>
    private static Dictionary<string, string?> PictureVersions(TubeBurnProject project) => project.Channels
        .SelectMany(static channel => channel.Videos.Select(static video => video.ThumbnailPath).Append(channel.AvatarImagePath).Append(channel.BannerImagePath))
        .Where(static path => !string.IsNullOrWhiteSpace(path))
        .Distinct(StringComparer.Ordinal)
        .ToDictionary(static path => path, FileVersion);

    /// <summary>Tells whether anything in a finished disc was replaced.</summary>
    private static string DiscVersion(string directory)
    {
        var folder = Path.Combine(directory, "VIDEO_TS");
        var files = Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal) : Enumerable.Empty<string>();
        return string.Join('|', files.Prepend(Path.Combine(directory, "tubeburn.iso")).Select(FileVersion));
    }

    /// <summary>Everything that decides what the converted videos look like.</summary>
    private static string MediaSignature(TubeBurnProject project, bool withSubmenus = true)
    {
        var settings = project.Settings;
        return JsonSerializer.Serialize(new
        {
            settings.Standard, settings.MediaKind, settings.VideoBitrateKbps, settings.OutputDirectory,
            settings.NormalizeResolution, settings.NormalizeVignette, settings.ForceWidescreen,
            IsExternal = settings.PreferExternalAuthoring && !settings.MediaKind.IsBluray,
            Videos = project.Channels
                .SelectMany(channel => channel.Videos.Select(video => new
                {
                    video.Url, video.SourcePath, video.TranscodedPath,
                    File = video.IsLocalFile ? FileVersion(video.SourcePath) : null,
                    Submenu = withSubmenus ? MainWindowViewModel.MenuKeyOf(channel) : null,
                }))
                .OrderBy(static video => video.Url, StringComparer.Ordinal),
        });
    }

    /// <summary>Everything else that ends up on the disc.</summary>
    private static string MenuSignature(TubeBurnProject project)
    {
        var settings = project.Settings;
        return JsonSerializer.Serialize(new
        {
            project.Name,
            settings.EndOfVideoAction, settings.NextChapterAction, settings.MenuTitle, settings.FontFamily, settings.FontSize,
            Channels = project.Channels.Select(static channel => new
            {
                channel.DisplayName, channel.AvatarImagePath, channel.BannerImagePath, channel.PictureOverride, Picture = FileVersion(channel.PictureOverride),
                Videos = channel.Videos.Select(static video => new { video.Url, video.Title, video.ThumbnailPath }),
            }),
        });
    }

    /// <summary>Changes when a file is replaced by another one with the same name.</summary>
    private static string? FileVersion(string? path) =>
        File.Exists(path) ? $"{new FileInfo(path).Length}-{File.GetLastWriteTimeUtc(path).Ticks}" : null;

    private sealed record FinishedDisc(string Directory, string Signature, string Version, IReadOnlyDictionary<string, string?> Pictures);

    private void OnCleanupStageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PipelineStageItem stage } && !ViewModel.IsBusy)
        {
            ViewModel.CleanupStageOutput(stage);
        }
    }

    private void OnTestOutputClick(object? sender, RoutedEventArgs e)
    {
        var workingDir = ViewModel.LastAuthoredWorkingDirectory;
        if (string.IsNullOrEmpty(workingDir))
        {
            ViewModel.Notify("No authored output available. Run a build first.");
            return;
        }

        var project = ViewModel.BuildProject();
        var toolStatuses = _toolDiscoveryService.Discover(project.Settings);
        var vlcTool = toolStatuses.FirstOrDefault(t => t.ToolName == "vlc");
        if (vlcTool is null || !vlcTool.IsAvailable || string.IsNullOrEmpty(vlcTool.ResolvedPath))
        {
            ViewModel.Notify("VLC is not available. Configure its path in Tool Paths or install VLC.");
            return;
        }

        try
        {
            // A Blu-ray exists only as an image; a DVD also as a folder.
            var isoPath = Path.Combine(workingDir, "tubeburn.iso");
            var isBluray = File.Exists(isoPath) && !Directory.Exists(Path.Combine(workingDir, "VIDEO_TS"));
            var discUri = isBluray ? "bluray" + new Uri(isoPath).AbsoluteUri["file".Length..] : $"dvd:///{workingDir.Replace('\\', '/')}";
            Process.Start(new ProcessStartInfo(vlcTool.ResolvedPath, [discUri]) { UseShellExecute = false });
            ViewModel.AddRecentActivity($"Launched VLC: {discUri}");
            AppLog.Info($"Test output launched: {vlcTool.ResolvedPath} {discUri}");
        }
        catch (Exception ex)
        {
            ViewModel.Notify($"Failed to launch VLC: {ex.Message}");
            AppLog.Error("Failed to launch VLC for test output.", ex);
        }
    }

    private async void OnPreviewMenuClick(object? sender, RoutedEventArgs e)
    {
        // Render immediately with whatever we have
        ViewModel.GenerateMenuPreview();
        if (ViewModel.Queue.Count == 0)
            return;

        // Then download missing or stale thumbnails/channel banners and re-render
        var hadMissingAssets = ViewModel.Queue.Any(static item =>
            !File.Exists(item.ThumbnailPath) || !File.Exists(item.ChannelBannerPath) && IsYouTubeChannel(item.ChannelUrl));
        if (hadMissingAssets)
        {
            ViewModel.IsPreviewBusy = true;
            try
            {
                await EnsureThumbnailsDownloadedAsync();

                ViewModel.GenerateMenuPreview();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Getting pictures for the preview failed: {ex.Message}");
                ViewModel.Notify("Some pictures for the menus couldn't be fetched.");
            }
            finally
            {
                ViewModel.IsPreviewBusy = false;
            }
        }
    }

    private void OnPreviewPrevClick(object? sender, RoutedEventArgs e) => ViewModel.PreviewPrevPage();

    private void OnPreviewNextClick(object? sender, RoutedEventArgs e) => ViewModel.PreviewNextPage();

    private void OnClearQueueClick(object? sender, RoutedEventArgs e) => ViewModel.ClearQueue();

    private void OnOpenLogsFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var logDirectory = AppLog.GetLogDirectory();
            Directory.CreateDirectory(logDirectory);

            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", logDirectory) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("/usr/bin/open", [logDirectory]));
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", logDirectory) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            ViewModel.Notify($"Unable to open logs folder: {ex.Message}");
            AppLog.Error("Failed to open logs folder.", ex);
        }
    }

    private async Task DownloadChannelBannersAsync(string workingDir, CancellationToken cancellationToken = default)
    {
        var ytDlpResolution = ExternalToolPathResolver.Resolve("yt-dlp", ViewModel.YtDlpToolPath);
        if (ytDlpResolution.ResolvedPath is not { } ytDlp)
            return;

        var channelGroups = ViewModel.Queue
            .Where(item => IsYouTubeChannel(item.ChannelUrl) &&
                (string.IsNullOrWhiteSpace(item.ChannelBannerPath) || !File.Exists(item.ChannelBannerPath)))
            .GroupBy(item => item.ChannelUrl, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (channelGroups.Count == 0)
            return;

        var channelDir = Path.Combine(workingDir, "channels");

        foreach (var group in channelGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!group.Any(ViewModel.Queue.Contains))
                continue; // removed meanwhile
            try
            {
                var channelUrl = group.Key;
                var channelSlug = MainWindowViewModel.Slugify(group.First().Channel ?? "channel");
                // Different channels can have the same name, or one without any letters that fit a file name.
                var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(channelUrl.ToLowerInvariant())))[..8];
                var bannerDir = Path.Combine(channelDir, $"{channelSlug}-{id}");
                Directory.CreateDirectory(bannerDir);

                var (bannerPath, avatarPath) = await DownloadChannelImagesViaYtDlpAsync(ytDlp, channelUrl, bannerDir, workingDir, cancellationToken);

                if (bannerPath is not null || avatarPath is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        foreach (var item in group)
                        {
                            if (bannerPath is not null)
                                item.ChannelBannerPath = bannerPath;
                            if (avatarPath is not null && string.IsNullOrWhiteSpace(item.ChannelAvatarPath))
                                item.ChannelAvatarPath = avatarPath;
                        }
                    });
                    AppLog.Info($"Channel images downloaded for {channelSlug}");
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Channel banner download failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Uses yt-dlp --write-all-thumbnails --skip-download --playlist-items 0 to download
    /// channel banner and avatar images directly.
    /// </summary>
    private static async Task<(string? BannerPath, string? AvatarPath)> DownloadChannelImagesViaYtDlpAsync(
        string ytDlpPath, string channelUrl, string outputDir, string outputFolder, CancellationToken cancellationToken)
    {
        try
        {
            using var partial = new PartialFolder(outputDir);
            var outputTemplate = Path.Combine(partial.FullName, "channel").Replace("%", "%%");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            await new ProcessExternalToolRunner(killOnCancel: true).RunAsync(
                ytDlpPath,
                ["--write-all-thumbnails", "--skip-download", "--playlist-items", "0", "-o", outputTemplate, "--", channelUrl],
                outputDir, timeout.Token);
            new MadeFiles(outputFolder).MoveIn(Directory.EnumerateFiles(partial.FullName), outputDir);

            // yt-dlp thumbnail naming varies by extractor/version. Prefer explicit names first,
            // then broader banner/avatar matches in the same output directory.
            var bannerPath = FindDownloadedChannelImage(outputDir,
                "channel.banner_uncropped.*",
                "channel.banner.*",
                "*banner_uncropped*",
                "*banner*");

            var avatarPath = FindDownloadedChannelImage(outputDir,
                "channel.avatar_uncropped.*",
                "channel.avatar.*",
                "*avatar_uncropped*",
                "*avatar*");

            return (bannerPath, avatarPath);
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? FindDownloadedChannelImage(string outputDir, params string[] patterns)
    {
        foreach (var pattern in patterns)
        {
            var match = Directory.EnumerateFiles(outputDir, pattern)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(match))
                return match;
        }

        return null;
    }

    private void ApplyMediaProgress(MediaPipelineProgress progress)
    {
        // When redoing from Transcode, don't let Download callbacks overwrite the already-Done state.
        var skipDownloadStageUpdates = string.Equals(_redoStartStage, "Transcode", StringComparison.OrdinalIgnoreCase);

        if (progress.Stage is "Download")
        {
            if (skipDownloadStageUpdates)
            {
                // Download is already Done; only apply Transcode Active when downloads finish.
                if (progress.Status is "Done" && string.IsNullOrWhiteSpace(progress.Url))
                {
                    ViewModel.SetPipelineStageState("Transcode", "Active");
                }
            }
            else if (progress.Status is "Active")
            {
                ViewModel.SetPipelineStageState("Download", "Active");
            }
            else if (progress.Status is "Done" && string.IsNullOrWhiteSpace(progress.Url))
            {
                ViewModel.SetPipelineStageState("Download", "Done");
                ViewModel.SetPipelineStageState("Transcode", "Active");
            }
        }
        else if (progress.Stage is "Transcode")
        {
            ViewModel.SetPipelineStageState("Transcode", progress.Status);
        }

        // Update queue item with resolved metadata from yt-dlp.
        if (progress.ResolvedTitle is not null || progress.ResolvedChannel is not null || progress.DurationSeconds is not null)
        {
            ViewModel.ApplyResolvedMetadata(progress.Url, progress.ResolvedTitle, progress.ResolvedChannel, progress.DurationSeconds, progress.AspectRatio);
        }

        // When a transcode completes for a specific video, update its size from the actual file.
        if (progress.Stage is "Transcode" && progress.Status is "Done" && !string.IsNullOrWhiteSpace(progress.Url))
        {
            ViewModel.RefreshItemSizeFromDisk(progress.Url);
        }

        ViewModel.UpdateQueueItemProgress(progress.Url, DescribeStatus(progress), progress.Detail, progress.ItemProgress);
        ViewModel.UpdateBuildStatus(progress.Stage, progress.Detail, progress.OverallProgress);

        // Downloading fills the first 35% of the whole, converting the rest.
        var stagePercent = progress.Stage is "Download" ? progress.OverallProgress / 35 * 100 : (progress.OverallProgress - 35) / 65 * 100;
        if (ViewModel.PipelineStages.FirstOrDefault(stage => stage.Name == progress.Stage && stage.State == "Active") is { } active)
            active.Progress = Math.Clamp(stagePercent, 0, 100);
    }

    private static string DescribeStatus(MediaPipelineProgress progress) => (progress.Stage, progress.Status) switch
    {
        ("Download", "Active") => "Downloading",
        ("Download", "Done") => "Downloaded",
        ("Transcode", "Active") => "Converting",
        ("Transcode", "Done") => "Converted",
        _ => progress.Status,
    };

    private static IReadOnlyList<string> DiscoverBurnDriveOptions()
    {
        if (OperatingSystem.IsWindows())
        {
            return DriveInfo.GetDrives()
                .Where(static drive => drive.DriveType == DriveType.CDRom)
                .Select(static drive => drive.Name)
                .ToList();
        }

        var unixCandidates = new[] { "/dev/dvd", "/dev/sr0", "/dev/cdrom" };
        return unixCandidates.Where(File.Exists).ToList();
    }
}
