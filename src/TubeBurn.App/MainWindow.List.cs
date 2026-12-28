using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TubeBurn.App.ViewModels;
using TubeBurn.Infrastructure;

namespace TubeBurn.App;

/// <summary>Working with the list of submenus and videos, and the live menu preview.</summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private QueuedVideoItem? _pressedVideo;
    private QueuedVideoItem? _draggedVideo;
    private Point _pressedAt;
    private IPointer? _dragPointer;

    // ---- preview ----

    private void SchedulePreview()
    {
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    private void OnPreviewTimerTick(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        ViewModel.RefreshMenuPreview();
    }

    private void OnSubmenuPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: SubmenuGroup menu })
            ViewModel.ShowPreviewOf(menu.Key);
    }

    private void OnSubmenuNameFocused(object? sender, GotFocusEventArgs e)
    {
        if (sender is Control { DataContext: SubmenuGroup menu })
            ViewModel.ShowPreviewOf(menu.Key);
    }

    // ---- views ----

    private void OnViewSwitched(object? sender, RoutedEventArgs e) =>
        new AppPreferences(ViewModel.IsAdvanced).Save();

    private async void OnInstallToolsClick(object? sender, RoutedEventArgs e)
    {
        var tools = ViewModel.InstallableTools.ToList();
        if (tools.Count == 0)
            return;
        await new InstallToolsWindow(tools).ShowDialog(this);
        ViewModel.SetToolStatuses(_toolDiscoveryService.Discover(ViewModel.BuildProject().Settings));
        LookUpWithNewTools();
    }

    private void OnShowToolsClick(object? sender, RoutedEventArgs e) => ViewModel.IsAdvanced = true;

    // ---- names ----

    private void OnRenameSubmenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SubmenuGroup menu })
            StartRename(menu);
    }

    private void OnResetSubmenuNameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SubmenuGroup menu })
            menu.ResetName();
    }

    private void OnSubmenuNameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SubmenuGroup menu })
            menu.FinishRename();
    }

    private void OnVideoTitleFocused(object? sender, GotFocusEventArgs e)
    {
        if (sender is Control { DataContext: QueuedVideoItem item })
            item.StartRenaming();
    }

    private void OnVideoTitleLostFocus(object? sender, RoutedEventArgs e)
    {
        // After the box has handed over what was typed.
        if (sender is Control { DataContext: QueuedVideoItem item })
            Dispatcher.UIThread.Post(item.FinishRenaming);
    }

    /// <summary>Return and Escape finish typing in a name.</summary>
    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
            return;
        FocusManager?.ClearFocus();
        e.Handled = true;
    }

    private void StartRename(object subject) => Dispatcher.UIThread.Post(() =>
    {
        var box = this.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(candidate => ReferenceEquals(candidate.DataContext, subject) && candidate.IsEffectivelyVisible);
        box?.BringIntoView();
        box?.Focus();
        box?.SelectAll();
    }, DispatcherPriority.Background);

    private void OnOutputFolderLostFocus(object? sender, RoutedEventArgs e)
    {
        var folder = OutputFolderTextBox.Text?.Trim() ?? string.Empty;
        if (folder.StartsWith("~/", StringComparison.Ordinal))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), folder[2..]);
        if (folder == ViewModel.OutputFolder)
            return;
        if (!ViewModel.IsBusy && Path.IsPathFullyQualified(folder))
            ViewModel.SetOutputFolder(folder);
        else
            OutputFolderTextBox.Text = ViewModel.OutputFolder;
    }

    // ---- adding ----

    private void OnLinksKeyDown(object? sender, KeyEventArgs e)
    {
        // With Command (Control on Windows and Linux) or Shift, the box starts a new line itself.
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None)
            return;
        e.Handled = true;
        AddPendingLinks();
    }

    private static KeyModifiers CommandKey => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    private void OnOpenBrowserClick(object? sender, RoutedEventArgs e) => _ = OpenInBrowserAsync("https://www.youtube.com/");

    private async Task OpenInBrowserAsync(string url)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                // By its full path: some terminals put an "open" of their own first.
                using var process = Process.Start("/usr/bin/open", [url]);
                await process.WaitForExitAsync();
                if (process.ExitCode == 0)
                    return;
            }
            else if (await Launcher.LaunchUriAsync(new Uri(url)))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Opening the browser failed: {ex.Message}");
        }
        ViewModel.Notify("The browser couldn't be opened.");
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _draggedVideo is not null)
        {
            StopDragging();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.S && e.KeyModifiers == (CommandKey | KeyModifiers.Shift))
        {
            OnSaveProjectAsClick(sender, e);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers != CommandKey)
            return;
        if (e.Key == Key.S)
            OnSaveProjectClick(sender, e);
        else if (e.Key == Key.N && !ViewModel.IsBusy)
            OnNewProjectClick(sender, e);
        else if (e.Key == Key.O && !ViewModel.IsBusy)
            OnLoadProjectClick(sender, e);
        else
            return;
        e.Handled = true;
    }

    private async void OnChooseVideosClick(object? sender, RoutedEventArgs e) => await ChooseVideosAsync(ViewModel.AddTo.Key);

    private async Task ChooseVideosAsync(string menuKey)
    {
        if (!StorageProvider.CanOpen)
        {
            ViewModel.Notify("Open file dialog is not available on this platform.");
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose videos",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Videos")
                {
                    Patterns = LocalVideoProbe.Extensions.Select(static extension => $"*{extension}").ToList(),
                    AppleUniformTypeIdentifiers = ["public.movie"],
                },
                FilePickerFileTypes.All,
            ],
        });
        AddFiles(files.Select(static file => file.TryGetLocalPath()), menuKey);
    }

    /// <summary>A disc is made from the list as it was at the start, so it can't change until that's done.</summary>
    private bool IsLockedByBuild()
    {
        if (ViewModel.IsBusy)
            ViewModel.AddRecentActivity("The list can't change while a disc is being made.");
        return ViewModel.IsBusy;
    }

    private void AddFiles(IEnumerable<string?> paths, string menuKey)
    {
        var known = paths.OfType<string>().ToList();
        if (known.Count == 0 || IsLockedByBuild())
            return;
        var added = ViewModel.AddLocalFiles(known, menuKey);
        ViewModel.Notify(added > 0 ? $"Added {MainWindowViewModel.CountOf(added, "video")}." : "Those videos are already in the list.");
        StartLookups();
    }

    private void OnNewSubmenuClick(object? sender, RoutedEventArgs e) => StartRename(ViewModel.AddSubmenu());

    // ---- dropping files on the window ----

    private void OnFilesDragOver(object? sender, DragEventArgs e)
    {
        var accepts = !ViewModel.IsBusy && e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        if (accepts)
            ShowDropTarget(e.Source as Visual);
        e.Handled = true;
    }

    private void OnFilesDragLeave(object? sender, DragEventArgs e) => ShowDropTarget(null);

    private void OnFilesDropped(object? sender, DragEventArgs e)
    {
        var menu = TargetAt(e.Source as Visual).Menu;
        ShowDropTarget(null);
        if (ViewModel.IsBusy)
            return;
        var paths = (e.DataTransfer.TryGetFiles() ?? [])
            .Select(static file => file.TryGetLocalPath())
            .OfType<string>()
            .SelectMany(static path => Directory.Exists(path) ? FilesIn(path) : [path])
            .Where(LocalVideoProbe.IsVideoFile)
            .ToList();
        if (paths.Count == 0)
            ViewModel.Notify("No videos in what was dropped.");
        else
            AddFiles(paths, menu?.Key ?? ViewModel.AddTo.Key);
        e.Handled = true;
    }

    private static IReadOnlyList<string> FilesIn(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Couldn't read the dropped folder {folder}: {ex.Message}");
            return [];
        }
    }

    // ---- dragging a video to another place ----

    // A row can be taken anywhere, also by its title. These see the pointer before the controls in the row do.

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_draggedVideo is not null)
            return; // another finger or button
        _pressedVideo = null;
        if (ViewModel.IsBusy || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source)
            return;
        var path = source.GetSelfAndVisualAncestors().OfType<Control>().ToList();
        var row = path.FindIndex(static control => control.Classes.Contains("video"));
        // In a title that is being edited, dragging selects text.
        if (row >= 0 && path[row].DataContext is QueuedVideoItem item && !path.Take(row).Any(static part => part is Button or TextBox { IsFocused: true }))
            (_pressedVideo, _pressedAt, _dragPointer) = (item, e.GetPosition(this), e.Pointer);
    }

    private void OnRowMoved(object? sender, PointerEventArgs e)
    {
        if (_pressedVideo is null || e.Pointer != _dragPointer)
            return;
        var position = e.GetPosition(this);
        if (_draggedVideo is null)
        {
            if (Math.Abs(position.X - _pressedAt.X) < 6 && Math.Abs(position.Y - _pressedAt.Y) < 6)
                return;
            _draggedVideo = _pressedVideo;
            _draggedVideo.IsDragged = true;
            FocusManager?.ClearFocus(); // the press may have started editing the title
            e.Pointer.Capture(this);
            Cursor = new Cursor(StandardCursorType.DragMove);
        }
        ScrollNearEdge(position);
        ShowDropTarget(this.InputHitTest(position) as Visual);
        e.Handled = true;
    }

    private void OnRowReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _dragPointer)
            return;
        var item = _draggedVideo;
        StopDragging();
        if (item is null)
            return;
        e.Handled = true;
        var (menu, onto) = TargetAt(this.InputHitTest(e.GetPosition(this)) as Visual);
        if (menu is not null && !ViewModel.IsBusy && ViewModel.Queue.Contains(item))
            ViewModel.DropVideo(item, menu, onto);
    }

    private void StopDragging()
    {
        _pressedVideo = null;
        if (_draggedVideo is not { } item)
            return;
        _draggedVideo = null;
        item.IsDragged = false;
        ShowDropTarget(null);
        Cursor = null;
        _dragPointer?.Capture(null);
        _dragPointer = null;
    }

    /// <summary>Brings the rest of a long list into view while dragging near its top or bottom.</summary>
    private void ScrollNearEdge(Point position)
    {
        var list = ViewModel.IsAdvanced ? AdvancedList : BasicList;
        if (this.TranslatePoint(position, list) is not { } inList)
            return;
        if (inList.Y < 36)
            list.Offset = list.Offset.WithY(Math.Max(0, list.Offset.Y - 14));
        else if (inList.Y > list.Bounds.Height - 36)
            list.Offset = list.Offset.WithY(Math.Min(Math.Max(0, list.Extent.Height - list.Viewport.Height), list.Offset.Y + 14));
    }

    private (SubmenuGroup? Menu, QueuedVideoItem? Video) TargetAt(Visual? visual)
    {
        var video = visual?.GetSelfAndVisualAncestors().OfType<Control>().Select(static control => control.DataContext).OfType<QueuedVideoItem>().FirstOrDefault();
        var menu = video is not null
            ? ViewModel.MenuOf(video)
            : visual?.GetSelfAndVisualAncestors().OfType<Control>().Select(static control => control.DataContext).OfType<SubmenuGroup>().FirstOrDefault();
        return (menu, video);
    }

    private void ShowDropTarget(Visual? visual)
    {
        var (menu, video) = TargetAt(visual);
        foreach (var candidate in ViewModel.Submenus)
            candidate.IsDropTarget = candidate == menu && video is null;
        foreach (var candidate in ViewModel.Queue)
            candidate.IsDropTarget = candidate == video && video != _draggedVideo;
    }

    // ---- "..." menus ----

    private void OnSubmenuMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: SubmenuGroup menu } button)
            return;
        var index = ViewModel.Submenus.IndexOf(menu);
        ShowMenu(button,
            Entry("Rename", () => StartRename(menu)),
            menu.IsRenamed ? Entry($"Reset name to \"{menu.OriginalName}\"", menu.ResetName) : null,
            Entry("Add videos here...", () => _ = ChooseVideosAsync(menu.Key)),
            Entry("Choose picture...", () => _ = ChoosePictureAsync(menu)),
            menu.PictureOverride is not null ? Entry("Use the original picture", () => menu.PictureOverride = null) : null,
            Entry("Show in preview", () => ViewModel.ShowPreviewOf(menu.Key), !menu.IsEmpty),
            new Separator(),
            Entry("Move up", () => ViewModel.MoveSubmenu(menu, -1), index > 0),
            Entry("Move down", () => ViewModel.MoveSubmenu(menu, 1), index < ViewModel.Submenus.Count - 1),
            new Separator(),
            menu.IsCustom
                ? Entry(menu.IsEmpty ? "Remove submenu" : "Remove submenu, keep its videos", () => ViewModel.RemoveSubmenu(menu, withVideos: false))
                : null,
            !menu.IsEmpty ? Entry("Remove submenu and its videos", () => ViewModel.RemoveSubmenu(menu, withVideos: true)) : null);
    }

    private void OnVideoMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: QueuedVideoItem item } button || ViewModel.MenuOf(item) is not { } menu)
            return;
        var index = menu.Videos.IndexOf(item);

        var destinations = new MenuItem { Header = "Move to" };
        if (item.MenuId.Length > 0)
            destinations.Items.Add(Entry("Its own channel or playlist", () => ViewModel.MoveToSubmenu(item, string.Empty)));
        foreach (var other in ViewModel.Submenus.Where(other => other != menu))
            destinations.Items.Add(Entry(other.Name, () => ViewModel.MoveToSubmenu(item, other.Key)));
        if (destinations.Items.Count > 0)
            destinations.Items.Add(new Separator());
        destinations.Items.Add(Entry("Create a new submenu", () =>
        {
            var created = ViewModel.AddSubmenu();
            ViewModel.MoveToSubmenu(item, created.Key);
            StartRename(created);
        }));

        ShowMenu(button,
            Entry("Rename", () => StartRename(item)),
            destinations,
            Entry("Move up", () => ViewModel.MoveQueueItem(item, -1), index > 0),
            Entry("Move down", () => ViewModel.MoveQueueItem(item, 1), index < menu.Videos.Count - 1),
            new Separator(),
            item.IsLocalFile
                ? Entry(OperatingSystem.IsMacOS() ? "Show in Finder" : "Show in folder", () => ShowInFolder(item.SourcePath))
                : Entry("Open web page", () => _ = OpenInBrowserAsync(item.Url)),
            item.HasProblem ? Entry("Try again", () => LookUpAgain(item)) : null,
            Entry("Remove from disc", () => ViewModel.RemoveFromQueue(item)));
    }

    private void LookUpAgain(QueuedVideoItem item)
    {
        item.Status = item.IsLocalFile ? "Reading file" : "Reading link";
        item.IsEstimating = true;
        item.IsLookedUp = false;
        item.WaitsForTool = false;
        StartLookups();
    }

    private static MenuItem Entry(string text, Action action, bool isEnabled = true)
    {
        // An underscore would otherwise turn the next letter into a shortcut.
        var entry = new MenuItem { Header = new TextBlock { Text = text }, IsEnabled = isEnabled };
        entry.Click += (_, _) => action();
        return entry;
    }

    private static void ShowMenu(Control owner, params Control?[] entries)
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var entry in entries.OfType<Control>())
        {
            if (entry is not Separator || flyout.Items.LastOrDefault() is not (null or Separator))
                flyout.Items.Add(entry);
        }
        if (flyout.Items.LastOrDefault() is Separator last)
            flyout.Items.Remove(last);
        flyout.ShowAt(owner);
    }

    private async Task ChoosePictureAsync(SubmenuGroup menu)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Choose a picture for {menu.Name}",
            FileTypeFilter = [FilePickerFileTypes.ImageAll],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path && !IsLockedByBuild())
            menu.PictureOverride = path;
    }

    private void ShowInFolder(string path)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("/usr/bin/open", ["-R", path]));
            else if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
            else
                Process.Start(new ProcessStartInfo("xdg-open", [Path.GetDirectoryName(path)!]));
        }
        catch (Exception ex)
        {
            ViewModel.Notify($"Couldn't show the file: {ex.Message}");
        }
    }
}
