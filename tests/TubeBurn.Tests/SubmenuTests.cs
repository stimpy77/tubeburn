using Avalonia.Threading;
using Avalonia;
using Avalonia.Input;
using Avalonia.Headless;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using TubeBurn.App;
using TubeBurn.App.ViewModels;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;
using TubeBurn.Infrastructure;

namespace TubeBurn.Tests;

/// <summary>Submenus of the user's own, and videos from other sites and from this computer.</summary>
public sealed class SubmenuTests
{
    private const string Channel = "https://www.youtube.com/@alpha";

    [AvaloniaFact]
    public void Submenu_is_named_after_the_channel_until_renamed_and_can_be_reset()
    {
        var model = ModelWith("a1", "a2");
        var menu = Assert.Single(model.Submenus);
        Assert.Equal(("Alpha", false), (menu.Name, menu.IsRenamed));

        menu.Name = "Sunday";
        var channel = Assert.Single(model.BuildProject().Channels);
        Assert.Equal(("Alpha", "Sunday", "Sunday"), (channel.Name, channel.ChannelNameOverride, channel.DisplayName));

        var reopened = Reopen(model);
        Assert.Equal(("Sunday", "Alpha", true), (reopened.Submenus[0].Name, reopened.Submenus[0].OriginalName, reopened.Submenus[0].IsRenamed));
        reopened.Submenus[0].ResetName();
        Assert.Equal("Alpha", reopened.BuildProject().Channels[0].DisplayName);

        reopened.Submenus[0].Name = "  ";
        Assert.Null(reopened.BuildProject().Channels[0].ChannelNameOverride);
        reopened.Submenus[0].FinishRename();
        Assert.Equal("Alpha", reopened.Submenus[0].Name);
    }

    [AvaloniaFact]
    public void Custom_submenu_holds_any_video_and_survives_saving()
    {
        var model = ModelWith("a1", "a2");
        var mine = model.AddSubmenu("Testimonies");
        var empty = model.AddSubmenu("Later");
        model.MoveToSubmenu(model.Queue[1], mine.Key);
        mine.PictureOverride = "/pictures/mine.jpg";

        Assert.Equal(["Alpha", "Testimonies"], model.BuildProject().Channels.Select(channel => channel.DisplayName));

        var reopened = Reopen(model);
        Assert.Equal(["Alpha", "Testimonies", "Later"], reopened.Submenus.Select(menu => menu.Name));
        Assert.Equal([1, 1, 0], reopened.Submenus.Select(menu => menu.Videos.Count));
        Assert.Equal("/pictures/mine.jpg", reopened.Submenus[1].PictureOverride);

        // Learning its channel again doesn't move the video, and it knows where it came from.
        var moved = reopened.Submenus[1].Videos[0];
        reopened.ApplyMetadata(moved, new YtDlpMetadata("A2", "Alpha", 60, null, Channel), null);
        Assert.Same(moved, reopened.Submenus[1].Videos[0]);
        reopened.RemoveSubmenu(reopened.Submenus[1], withVideos: false);
        Assert.Equal(2, reopened.Submenus[0].Videos.Count);
    }

    [AvaloniaFact]
    public void Video_can_move_into_another_channels_submenu()
    {
        var model = ModelWith("a1");
        AddOnline(model, "b1", "Beta", "https://www.youtube.com/@beta");
        model.MoveToSubmenu(model.Queue[1], Channel);

        var reopened = Reopen(model);
        var menu = Assert.Single(reopened.Submenus);
        Assert.Equal(("Alpha", 2), (menu.Name, menu.Videos.Count));
        reopened.ApplyMetadata(menu.Videos[1], new YtDlpMetadata("B1", "Beta", 60, null, "https://www.youtube.com/@beta"), null);
        Assert.Equal("Alpha", Assert.Single(reopened.Submenus).Name);
        reopened.MoveToSubmenu(menu.Videos[1], string.Empty);
        Assert.Equal(["Alpha", "Beta"], reopened.Submenus.Select(other => other.Name));
    }

    [AvaloniaFact]
    public void Submenus_and_videos_can_be_reordered()
    {
        var model = ModelWith("a1", "a2", "a3");
        AddOnline(model, "b1", "Beta", "https://www.youtube.com/@beta");
        model.MoveQueueItem(model.Queue[0], 1);
        Assert.Equal("a2,a1,a3|b1", Order(model));
        model.MoveSubmenu(model.Submenus[1], -1);
        Assert.Equal("b1|a2,a1,a3", Order(model));
        model.DropVideo(model.Submenus[1].Videos[2], model.Submenus[0], model.Submenus[0].Videos[0]);
        Assert.Equal("a3,b1|a2,a1", Order(model));
        model.DropVideo(model.Submenus[0].Videos[0], model.Submenus[0], null);
        Assert.Equal("b1,a3|a2,a1", Order(model));
        Assert.Equal(Order(model), Order(Reopen(model)));

        static string Order(MainWindowViewModel model)
        {
            var shown = string.Join('|', model.Submenus.Select(menu => string.Join(',', menu.Videos.Select(video => video.Title))));
            Assert.Equal(shown, string.Join('|', model.BuildProject().Channels.Select(channel => string.Join(',', channel.Videos.Select(video => video.Title)))));
            Assert.Equal(shown.Replace('|', ','), string.Join(',', model.Queue.Select(video => video.Title)));
            return shown;
        }
    }

    [AvaloniaFact]
    public void Edited_title_is_kept_when_the_site_is_asked_again()
    {
        var model = ModelWith("a1");
        model.Queue[0].EditableTitle = "My title";
        var reopened = Reopen(model);
        reopened.ApplyMetadata(reopened.Queue[0], new YtDlpMetadata("Site title", "Alpha", 60, null, Channel), null);
        Assert.Equal("My title", reopened.Queue[0].Title);
    }

    [AvaloniaFact]
    public void Clearing_a_changed_title_restores_the_original()
    {
        var model = ModelWith("a1");
        model.Queue[0].EditableTitle = "Mine";
        var reopened = Reopen(model);
        reopened.Queue[0].EditableTitle = " ";
        Assert.Equal(("a1", false), (reopened.Queue[0].Title, reopened.Queue[0].IsTitleEdited));
    }

    [AvaloniaFact]
    public void Channel_known_by_name_keeps_its_submenu_when_its_address_is_found()
    {
        var model = new MainWindowViewModel();
        VideoSource Old(string id) => new($"https://youtu.be/{id}", id, "", TimeSpan.FromSeconds(60), "", "");
        model.LoadProject(new TubeBurnProject("Old", new ProjectSettings(VideoStandard.Ntsc, DiscMediaKind.Dvd5, 8, Path.GetTempPath()),
        [
            new ChannelProject("Alpha", "", "", [Old("aaaaaaaaaa1"), Old("aaaaaaaaaa2")], "", "My name", PictureOverride: "/pictures/mine.jpg"),
            new ChannelProject("Beta", "", "", [Old("bbbbbbbbbb1")]),
        ]));
        Assert.Equal(["My name", "Beta"], model.Submenus.Select(menu => menu.Name));

        model.ApplyMetadata(model.Queue[1], new YtDlpMetadata("Two", "Alpha", 60, null, Channel), null);

        Assert.Equal(["My name", "Beta"], model.Submenus.Select(menu => menu.Name));
        Assert.Equal((Channel, "/pictures/mine.jpg", 2), (model.Submenus[0].Key, model.Submenus[0].PictureOverride, model.Submenus[0].Videos.Count));
    }

    private static TubeBurnProject TwoChannels()
    {
        static VideoSource Of(string id) => new($"https://youtu.be/{id}", id, "", TimeSpan.FromSeconds(60), "", "");
        return new TubeBurnProject("Two", new ProjectSettings(VideoStandard.Ntsc, DiscMediaKind.Dvd5, 8, Path.GetTempPath()),
            [new ChannelProject("Alpha", "", "", [Of("a1"), Of("a2")]), new ChannelProject("Beta", "", "", [Of("b1")])]);
    }

    [AvaloniaTheory]
    [InlineData(false, "title")]
    [InlineData(false, "grip")]
    [InlineData(true, "title")]
    [InlineData(true, "grip")]
    public void Video_row_can_be_dragged_to_another_submenu(bool isAdvanced, string part)
    {
        var model = new MainWindowViewModel { IsAdvanced = isAdvanced };
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 900 };
        window.Show();
        model.LoadProject(TwoChannels());
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        Control Row(string title) => window.GetVisualDescendants().OfType<Border>()
            .Single(border => border.Classes.Contains("video") && border.IsEffectivelyVisible && ((QueuedVideoItem)border.DataContext!).Title == title);
        Point Middle(Visual visual) => visual.TranslatePoint(new Point(visual.Bounds.Width / 2, visual.Bounds.Height / 2), window)!.Value;
        var title = Row("a1").GetVisualDescendants().OfType<TextBox>().First();
        var from = Middle(part == "title" ? title : Row("a1").GetVisualDescendants().OfType<TextBlock>().First(text => text.Classes.Contains("grip")));
        var to = Middle(Row("b1"));

        // Escape gives up.
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + new Point(0, 12));
        Assert.True(model.Queue[0].IsDragged);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        window.MouseUp(to, MouseButton.Left);
        Assert.Equal(["a1", "a2"], model.Submenus[0].Videos.Select(video => video.Title));

        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + new Point(0, 12));
        window.MouseMove(to);
        Assert.True(model.Submenus[1].Videos[0].IsDropTarget);
        window.MouseUp(to, MouseButton.Left);
        Assert.Equal(["a2"], model.Submenus[0].Videos.Select(video => video.Title));
        Assert.Equal(["a1", "b1"], model.Submenus[1].Videos.Select(video => video.Title));
        Assert.DoesNotContain(model.Queue, video => video.IsDragged || video.IsDropTarget);

        // A plain click still edits the title.
        window.UpdateLayout();
        title = Row("a2").GetVisualDescendants().OfType<TextBox>().First();
        window.MouseDown(Middle(title), MouseButton.Left);
        window.MouseUp(Middle(title), MouseButton.Left);
        Assert.True(title.IsFocused);
        CloseWithoutSaving(window);
    }

    [AvaloniaFact]
    public async Task Every_setting_is_saved_and_a_new_project_resets_it()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tubeburn-{Guid.NewGuid():N}.json");
        var model = new MainWindowViewModel
        {
            ProjectName = "All", OutputFolder = Path.GetTempPath(), SelectedVideoStandard = "PAL", SelectedDiscType = "DVD-9",
            SelectedWriteSpeed = "2x", MenuTitle = "Pick one", EndOfVideoGoToMenu = true, NormalizeResolution = true,
            NormalizeVignette = false, ForceWidescreen = true, SelectedFontSize = 30, GroupPlaylistsAsChannels = false,
            BurnEnabled = false, EjectAfterBurn = false, SelectedBurnDrive = "/dev/other",
            YtDlpToolPath = "/t/1", FfmpegToolPath = "/t/2", DvdauthorToolPath = "/t/3", MkisofsToolPath = "/t/4",
            GrowisofsToolPath = "/t/5", ImgBurnToolPath = "/t/6", VlcToolPath = "/t/7", TsMuxerToolPath = "/t/8",
        };
        model.SelectedVideoBitrate = model.VideoBitrates[1];
        model.SelectedFontFamily = model.FontFamilies.First(font => font != model.SelectedFontFamily);
        foreach (var backend in model.AuthorBackends.Concat(model.BurnBackends))
            backend.IsEnabled = true;
        model.SelectedAuthorBackend = model.AuthorBackends[1];
        model.SelectedBurnBackend = model.BurnBackends[^1];

        string?[] Values(MainWindowViewModel of) => MainWindowViewModel.SavedProperties.Order(StringComparer.Ordinal).Select(name =>
            name + "=" + (typeof(MainWindowViewModel).GetProperty(name)!.GetValue(of) is var value && value is BackendOption option ? option.Value : value)).ToArray();

        var fresh = Values(new MainWindowViewModel());
        // This test changes every one of them, except where there is only one way to burn.
        Assert.Empty(Values(model).Intersect(fresh).Where(value => model.BurnBackends.Count > 1 || !value!.StartsWith("SelectedBurnBackend=", StringComparison.Ordinal)));
        try
        {
            var files = new ProjectFileService();
            await files.SaveAsync(model.BuildProject(forSaving: true), path);
            var opened = new MainWindowViewModel();
            opened.LoadProject(await files.LoadAsync(path));
            Assert.Equal(Values(model), Values(opened));

            // A project from before the burn switches were saved must not turn burning on.
            opened.LoadProject(TwoChannels());
            Assert.Equal((false, false), (opened.BurnEnabled, opened.EjectAfterBurn));
        }
        finally
        {
            File.Delete(path);
        }

        model.StartNewProject();
        Assert.Equal(fresh, Values(model));
        Assert.False(model.IsEdited);
    }

    private static void CloseWithoutSaving(Window window)
    {
        ((MainWindowViewModel)window.DataContext!).MarkSaved();
        window.Close();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public void Only_real_changes_count_as_unsaved()
    {
        var model = new MainWindowViewModel();
        var window = new MainWindow { DataContext = model };
        window.Show();
        Assert.False(model.IsEdited);

        // Checking the tools and drives again changes nothing.
        window.FindControl<Button>("DiscoverToolsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        model.SetAvailableBurnDrives(["D:", "E:"]);
        model.SetAvailableBurnDrives(["E:"]);
        Assert.False(model.IsEdited);

        // Neither do changes that were undone.
        model.SelectedDiscType = "DVD-9";
        Assert.True(model.IsEdited);
        model.SelectedDiscType = "DVD-5";
        Assert.False(model.IsEdited);
        var submenu = model.AddSubmenu();
        Assert.True(model.CheckForChanges());
        model.RemoveSubmenu(submenu, withVideos: true);
        Assert.False(model.CheckForChanges());

        // Checking again doesn't hide a real change.
        model.SelectedBurnDrive = "E:";
        model.SetAvailableBurnDrives(["E:", "F:"]);
        Assert.True(model.CheckForChanges());
        Assert.Equal("E:", model.SelectedBurnDrive);
        model.MarkSaved();

        // A title that is looked up isn't an edit, also when there are others.
        model.LoadProject(TwoChannels());
        model.MenuTitle = "Edited";
        var before = model.EditCount;
        model.Queue[0].Title = "Looked up";
        Assert.Equal(before, model.EditCount);
        model.StartNewProject();

        // Undone while the change was being written: the file now differs from the screen.
        model.MenuTitle = "Written";
        var (written, edits) = (model.BuildProject(forSaving: true), model.EditCount);
        model.MenuTitle = "Select Channel";
        model.MarkSaved(written, edits);
        Assert.True(model.IsEdited);
        model.MarkSaved();
        window.Close();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task Closing_and_opening_ask_about_unsaved_changes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tubeburn-{Guid.NewGuid():N}.json");
        try
        {
            var (window, model) = Show();
            CloseWithoutSaving(window); // nothing to lose, so nothing to ask

            (window, model) = Show();
            model.ProjectName = "Changed";
            window.Close();
            window.Close(); // asks once
            await AnswerAsync(window, "CancelButton");
            Assert.True(window.IsVisible && model.IsEdited);

            // An answer about a project that was replaced meanwhile does nothing.
            window.Close();
            model.LoadProject(TwoChannels());
            model.ProjectName = "Another";
            await AnswerAsync(window, "SaveButton");
            Assert.True(window.IsVisible && model.IsEdited && !File.Exists(path));
            model.ProjectName = "Changed";

            window.Close();
            await AnswerAsync(window, "SaveButton");
            for (var i = 0; i < 100 && window.IsVisible; i++)
                await Task.Delay(20);
            Assert.False(window.IsVisible);
            Assert.Equal("Changed", (await new ProjectFileService().LoadAsync(path)).Name);

            (window, model) = Show();
            model.ProjectName = "Unwanted";
            window.Close();
            await AnswerAsync(window, "DiscardButton");
            Assert.False(window.IsVisible);
            Assert.Equal("Changed", (await new ProjectFileService().LoadAsync(path)).Name);

            // Without a file to write to, the window has to stay open.
            (window, model) = Show();
            model.ProjectPath = Path.Combine(path, "not-a-folder", "x.json");
            model.ProjectName = "Can't be saved";
            window.Close();
            await AnswerAsync(window, "SaveButton");
            for (var i = 0; i < 100 && window._saving.CurrentCount == 0; i++)
                await Task.Delay(20);
            await Task.Delay(50);
            Assert.True(window.IsVisible && model.IsEdited);
            CloseWithoutSaving(window);

            // Saves that are running or waiting are finished first.
            (window, model) = Show();
            await window._saving.WaitAsync();
            window.Close();
            window.Close();
            Assert.True(window.IsVisible);
            model.ProjectName = "Last";
            window.FindControl<Button>("SaveProjectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window._saving.Release();
            for (var i = 0; i < 100 && window.IsVisible; i++)
                await Task.Delay(20);
            if (window.IsVisible)
            {
                // The close was asked for before that save, so it may ask as well.
                await AnswerAsync(window, "SaveButton");
                for (var i = 0; i < 100 && window.IsVisible; i++)
                    await Task.Delay(20);
            }
            Assert.False(window.IsVisible);
            Assert.Equal("Last", (await new ProjectFileService().LoadAsync(path)).Name);
        }
        finally
        {
            File.Delete(path);
        }

        (MainWindow, MainWindowViewModel) Show()
        {
            var model = new MainWindowViewModel();
            model.LoadProject(TwoChannels());
            model.ProjectPath = path;
            model.MarkSaved();
            var window = new MainWindow { DataContext = model };
            window.Show();
            return (window, model);
        }

        static async Task AnswerAsync(MainWindow window, string button)
        {
            await Task.Yield();
            Assert.Single(window.OwnedWindows).FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(20);
            Assert.Empty(window.OwnedWindows);
        }
    }

    [AvaloniaFact]
    public async Task Save_writes_to_the_projects_own_file_until_a_new_one_is_started()
    {
        var directory = Directory.CreateTempSubdirectory("tubeburn-save-").FullName;
        try
        {
            var path = Path.Combine(directory, "mine.json");
            var model = new MainWindowViewModel();
            var window = new MainWindow { DataContext = model };
            window.Show();
            model.LoadProject(TwoChannels());
            Assert.False(window.FindControl<Button>("SaveProjectAsButton")!.IsVisible);
            model.ProjectPath = path;
            Assert.True(window.FindControl<Button>("SaveProjectAsButton")!.IsVisible);

            // A name still being typed is saved too.
            var name = window.FindControl<TextBox>("ProjectNameTextBox")!;
            name.Focus();
            name.Text = "Renamed";
            window.KeyPressQwerty(PhysicalKey.S, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
            for (var i = 0; i < 100 && model.IsEdited; i++)
                await Task.Delay(20);
            Assert.False(model.IsEdited);
            Assert.Equal("Renamed", (await new ProjectFileService().LoadAsync(path)).Name);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                await new ProjectFileService().SaveAsync(model.BuildProject(forSaving: true), path);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }
            Assert.Equal([path], Directory.EnumerateFileSystemEntries(directory));

            // A Save that has to wait for a "Save as" goes to the new file, with what was there when it was asked for.
            var copy = path + ".copy.json";
            try
            {
                await window._saving.WaitAsync();
                model.ProjectName = "Asked for";
                window.FindControl<Button>("SaveProjectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                model.ProjectName = "Later";
                model.ProjectPath = copy;
                window._saving.Release();
                for (var i = 0; i < 100 && (!File.Exists(copy) || window._saving.CurrentCount == 0); i++)
                    await Task.Delay(20);
                Assert.Equal("Asked for", (await new ProjectFileService().LoadAsync(copy)).Name);
                Assert.NotEqual("Asked for", (await new ProjectFileService().LoadAsync(path)).Name);
                Assert.True(model.IsEdited);
            }
            finally
            {
                File.Delete(copy);
            }
            model.ProjectPath = path;

            // Clearing the list is a change to this project like any other.
            model.ClearQueue();
            Assert.Equal((path, true), (model.ProjectPath, model.IsEdited));
            model.LoadProject(TwoChannels());
            model.ProjectPath = path;
            model.MarkSaved();
            model.MenuTitle = "Changed";
            model.SelectedDiscType = "DVD-9";

            await AnswerAsync("CancelButton");
            Assert.Equal((path, 3), (model.ProjectPath, model.Queue.Count));

            await AnswerAsync("SaveButton");
            for (var i = 0; i < 100 && model.HasProjectFile; i++)
                await Task.Delay(20);
            Assert.Equal("Changed", (await new ProjectFileService().LoadAsync(path)).Settings.MenuTitle);
            AssertNew();

            model.LoadProject(TwoChannels());
            model.AddSubmenu();
            await AnswerAsync("DiscardButton");
            AssertNew();

            // Nothing to lose, so nothing to ask.
            model.LoadProject(TwoChannels());
            model.MarkSaved();
            ClickNew();
            Assert.Empty(window.OwnedWindows);
            AssertNew();
            CloseWithoutSaving(window);

            void ClickNew() => window.FindControl<Button>("NewProjectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            async Task AnswerAsync(string button)
            {
                ClickNew();
                Assert.Single(window.OwnedWindows).FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Empty(window.OwnedWindows);
                await Task.Yield();
            }

            void AssertNew()
            {
                Assert.Equal((null, "Untitled disc", "Select Channel", "DVD-5", false), (model.ProjectPath, model.ProjectName, model.MenuTitle, model.SelectedDiscType, model.IsEdited));
                Assert.Empty(model.Submenus);
                Assert.Empty(model.Queue);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Unread_link_stops_the_build_and_a_removed_one_does_not()
    {
        if (OperatingSystem.IsWindows())
            return;
        var directory = Directory.CreateTempSubdirectory("tubeburn-unread-").FullName;
        try
        {
            var tool = Path.Combine(directory, "yt-dlp");
            File.WriteAllText(tool, "#!/bin/sh\ncase \"$*\" in *slow*) exec sleep 60;; esac\necho 'ERROR: down' >&2\nexit 1\n");
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var model = new MainWindowViewModel { YtDlpToolPath = tool, BurnEnabled = false };
            var window = new MainWindow { DataContext = model };
            model.SetOutputFolder(directory);

            // A lookup that hangs ends when its link is removed.
            model.PendingUrls = "https://example.com/slow";
            Click("AddUrlsButton");
            Assert.True(model.IsMetadataBusy);
            model.Queue.Clear();
            await Until(() => !model.IsMetadataBusy);

            model.PendingUrls = "https://example.com/list";
            Click("AddUrlsButton");
            await Until(() => !model.IsMetadataBusy);
            Click("BuildAndBurnButton");
            await Until(() => !model.IsBusy);
            Assert.Contains("can't be read: down", model.BuildStatus);

            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 400 && !condition(); i++)
                await Task.Delay(25);
            Assert.True(condition());
        }
    }

    [AvaloniaFact]
    public void Cleaning_the_disc_folder_keeps_files_the_user_put_there()
    {
        var output = Directory.CreateTempSubdirectory("tubeburn-author-").FullName;
        try
        {
            var model = new MainWindowViewModel();
            model.SetOutputFolder(output);
            var disc = Directory.CreateDirectory(Path.Combine(output, ".tubeburn", "1", "VIDEO_TS")).FullName;
            Directory.CreateDirectory(Path.Combine(output, ".tubeburn", "1", "AUDIO_TS"));
            Directory.CreateDirectory(Path.Combine(output, ".tubeburn", "2", "VIDEO_TS"));
            string[] made = [Path.Combine(disc, "VIDEO_TS.IFO"), Path.Combine(output, ".tubeburn", "2", "VIDEO_TS", "a.VOB")];
            foreach (var file in made)
                File.WriteAllText(file, "made");
            new MadeFiles(output).Record(made);
            var mine = Path.Combine(output, ".tubeburn", "1", "my project.json");
            File.WriteAllText(mine, "mine");

            // An archive that a link leads to is left alone.
            if (!OperatingSystem.IsWindows())
            {
                var archive = Path.Combine(output, "archive");
                Directory.Move(Path.Combine(output, ".tubeburn", "2"), archive);
                Directory.CreateSymbolicLink(Path.Combine(output, ".tubeburn", "2"), archive);
                model.CleanupStageOutput(model.PipelineStages[2]);
                Assert.True(File.Exists(Path.Combine(archive, "VIDEO_TS", "a.VOB")));
                Directory.Delete(Path.Combine(output, ".tubeburn", "2"));
                Directory.Move(archive, Path.Combine(output, ".tubeburn", "2"));
            }
            model.SetPipelineStageState("Author", "Done");
            model.SetPipelineStageState("Burn", "Ready");
            model.CleanupStageOutput(model.PipelineStages[2]);
            Assert.Equal(["Pending", "Pending"], model.PipelineStages.Skip(2).Select(stage => stage.State));
            Assert.Equal([mine], Directory.EnumerateFiles(Path.Combine(output, ".tubeburn"), "*", SearchOption.AllDirectories));
            Assert.Equal([Path.Combine(output, ".tubeburn", "1")], Directory.EnumerateDirectories(Path.Combine(output, ".tubeburn"), "*", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [Fact]
    public void Pictures_the_user_changed_are_not_replaced()
    {
        var output = Directory.CreateTempSubdirectory("tubeburn-pictures-").FullName;
        try
        {
            var channel = Directory.CreateDirectory(Path.Combine(output, "channels", "a")).FullName;
            var incoming = Directory.CreateDirectory(Path.Combine(output, "new")).FullName;
            foreach (var name in new[] { "mine.jpg", "made.jpg" })
            {
                File.WriteAllText(Path.Combine(channel, name), "old");
                File.WriteAllText(Path.Combine(incoming, name), "newer");
            }
            var madeFiles = new MadeFiles(output);
            madeFiles.Record(Path.Combine(channel, "made.jpg"));
            Assert.Equal([Path.Combine(channel, "made.jpg")], madeFiles.MoveIn(Directory.GetFiles(incoming), channel));
            Assert.Equal("old", File.ReadAllText(Path.Combine(channel, "mine.jpg")));
            Assert.Equal("newer", File.ReadAllText(Path.Combine(channel, "made.jpg")));
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [Fact]
    public void Files_listed_by_an_older_version_are_not_taken_for_unchanged()
    {
        var directory = Directory.CreateTempSubdirectory("tubeburn-old-").FullName;
        try
        {
            var file = Path.Combine(directory, "a.mpg");
            File.WriteAllText(file, "1234");
            File.WriteAllText(Path.Combine(directory, "manifest.json"), """{ "Entries": { "a.mpg": { "Url": "u", "BitrateKbps": 1, "FileSizeBytes": 4 } } }""");
            var manifest = TranscodeManifest.Load(directory);
            Assert.True(manifest.Entries.ContainsKey("a.mpg"));
            Assert.False(manifest.IsOwn(file));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaFact]
    public void Return_adds_the_links_and_with_command_it_starts_a_new_line()
    {
        var model = new MainWindowViewModel { YtDlpToolPath = "/nonexistent/yt-dlp" };
        var window = new MainWindow { DataContext = model };
        model.SetOutputFolder(Path.GetTempPath());
        window.Show();
        var box = window.FindControl<TextBox>("PendingUrlsTextBox")!;
        box.Text = "https://vimeo.com/1";
        box.CaretIndex = box.Text.Length;
        box.Focus();

        window.KeyPressQwerty(PhysicalKey.Enter, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
        Assert.Empty(model.Queue);
        window.KeyTextInput("https://vimeo.com/2");
        Assert.Equal(["https://vimeo.com/1", "https://vimeo.com/2"], box.Text!.Split('\n', StringSplitOptions.TrimEntries));

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal(["https://vimeo.com/1", "https://vimeo.com/2"], model.Queue.Select(item => item.Url));
        Assert.True(string.IsNullOrEmpty(box.Text));
        CloseWithoutSaving(window);
    }

    [AvaloniaFact]
    public void Windows_with_different_views_do_not_disturb_each_other()
    {
        var models = new[] { true, false, true }.Select(isAdvanced =>
        {
            var model = new MainWindowViewModel();
            var window = new MainWindow { DataContext = model };
            model.IsAdvanced = isAdvanced;
            GC.KeepAlive(window);
            return (model, window, isAdvanced);
        }).ToList();
        Assert.All(models, entry =>
        {
            Assert.Equal(entry.isAdvanced, entry.model.IsAdvanced);
            Assert.Equal(entry.isAdvanced, entry.window.FindControl<RadioButton>("AdvancedViewButton")!.IsChecked);
            Assert.Equal(!entry.isAdvanced, entry.window.FindControl<RadioButton>("BasicViewButton")!.IsChecked);
        });
    }

    [AvaloniaFact]
    public void Lookup_does_not_replace_a_title_being_typed()
    {
        var model = ModelWith("a1");
        var item = model.Queue[0];
        item.StartRenaming();
        model.ApplyMetadata(item, new YtDlpMetadata("From the site", "Alpha", 60, null, Channel), null);
        Assert.Equal("a1", item.Title);
        item.FinishRenaming(); // nothing was typed after all
        Assert.Equal("From the site", item.Title);
    }

    [AvaloniaFact]
    public void Moved_playlist_video_can_go_back_after_reopening()
    {
        var model = new MainWindowViewModel { PendingUrls = "https://vimeo.com/showcase/1" };
        model.AddPendingUrlsToQueue();
        model.ReplaceWithPlaylist(model.Queue[0], new PlaylistResolution(model.Queue[0].Url, "Showcase", "", "Someone", ["https://vimeo.com/1", "https://vimeo.com/2"]));
        model.MoveToSubmenu(model.Queue[1], model.AddSubmenu("Mine").Key);

        var reopened = Reopen(model);
        reopened.MoveToSubmenu(reopened.Submenus.Single(menu => menu.IsCustom).Videos[0], string.Empty);
        Assert.Equal(2, reopened.Submenus.Single(menu => menu.Name == "Showcase").Videos.Count);
    }

    [AvaloniaFact]
    public void Playlist_keeps_its_place_among_other_videos()
    {
        var model = ModelWith("a1", "b1");
        var mine = model.AddSubmenu("Mine");
        model.PendingUrls = "https://vimeo.com/showcase/1";
        model.AddPendingUrlsToQueue();
        var (a, b, link) = (model.Queue[0], model.Queue[1], model.Queue[2]);
        foreach (var item in new[] { a, link, b })
            model.MoveToSubmenu(item, mine.Key);
        model.ReplaceWithPlaylist(link, new PlaylistResolution(link.Url, "S", "", "", ["https://vimeo.com/1", "https://vimeo.com/2"]));
        Assert.Equal([a.Url, "https://vimeo.com/1", "https://vimeo.com/2", b.Url], mine.Videos.Select(video => video.Url));
        Assert.Equal(mine.Videos, model.Queue);
    }

    [AvaloniaFact]
    public void Links_that_differ_only_in_capitals_are_different_videos()
    {
        var model = new MainWindowViewModel { PendingUrls = "https://youtu.be/abcdefghijk\nhttps://youtu.be/ABCDEFGHIJK\nHTTPS://YouTu.be/abcdefghijk" };
        model.AddPendingUrlsToQueue();
        Assert.Equal(["https://youtu.be/abcdefghijk", "https://youtu.be/ABCDEFGHIJK"], model.Queue.Select(video => video.Url));
        Assert.Equal(2, model.Queue.Select(video => video.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [AvaloniaFact]
    public void Damaged_project_leaves_the_open_one_alone()
    {
        var model = ModelWith("a1");
        var damaged = System.Text.Json.JsonSerializer.Deserialize<TubeBurnProject>("""{ "Name": "x", "Settings": null, "Channels": [] }""")!;
        Assert.Throws<InvalidOperationException>(() => model.LoadProject(damaged));
        Assert.Single(model.Queue);
    }

    [AvaloniaFact]
    public void Late_lookup_does_not_change_another_project()
    {
        var model = ModelWith("a1");
        var old = model.Queue[0];
        model.LoadProject(model.BuildProject(forSaving: true));
        model.ApplyMetadata(old, new YtDlpMetadata("Wrong", "Wrong", 5, null, null), null);
        Assert.Equal("a1", model.Queue[0].Title);
    }

    [AvaloniaFact]
    public async Task Stop_works_while_links_are_being_read()
    {
        if (OperatingSystem.IsWindows())
            return;
        var directory = Directory.CreateTempSubdirectory("tubeburn-stop-").FullName;
        try
        {
            var slow = Path.Combine(directory, "yt-dlp");
            File.WriteAllText(slow, "#!/bin/sh\nexec sleep 4\n");
            File.SetUnixFileMode(slow, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var model = new MainWindowViewModel { YtDlpToolPath = slow, BurnEnabled = false };
            var window = new MainWindow { DataContext = model };
            model.SetOutputFolder(directory);
            model.PendingUrls = "https://example.com/slow";
            Click("AddUrlsButton");
            Click("BuildAndBurnButton");
            Assert.Contains("Reading the links", model.BuildStatus);
            Click("StopBuildButton");
            for (var i = 0; i < 40 && model.IsBusy; i++)
                await Task.Delay(25);
            Assert.False(model.IsBusy);
            Assert.Contains("stopped", model.BuildStatus);
            for (var i = 0; i < 300 && model.IsMetadataBusy; i++)
                await Task.Delay(25);
            Assert.False(Directory.Exists(Path.Combine(directory, ".tubeburn")));

            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(DiscMediaKind.Dvd5, 4_700_372_992)]
    [InlineData(DiscMediaKind.Dvd9, 8_543_666_176)]
    [InlineData(DiscMediaKind.Bd25, 25_025_314_816)]
    public void A_disc_full_of_videos_still_has_room_for_its_menus(DiscMediaKind kind, long discBytes) =>
        Assert.InRange(discBytes - kind.CapacityBytes, 20_000_000, 150_000_000);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Users_own_file_is_never_replaced(bool isInQueue)
    {
        var directory = Directory.CreateTempSubdirectory("tubeburn-mine-").FullName;
        try
        {
            var tools = new[] { "yt-dlp", "ffmpeg" }.Select(name => Path.Combine(directory, name)).ToArray();
            foreach (var tool in tools)
                File.WriteAllText(tool, "");
            var mine = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "transcoded")).FullName, "yt-abc.mpg");
            File.WriteAllText(mine, "holiday");
            var otherManifest = Path.Combine(directory, "transcoded", "manifest.json");
            File.WriteAllText(otherManifest, "[1]");
            List<VideoSource> videos = [Video("https://youtu.be/abc", Path.Combine(directory, "downloads", "yt-abc.mp4"), mine)];
            if (isInQueue)
                videos.Add(Video(LocalVideo.UrlFor(mine), mine, Path.Combine(directory, "transcoded", "local-1.mpg")));
            var project = new TubeBurnProject("T", new ProjectSettings(VideoStandard.Ntsc, DiscMediaKind.Dvd5, 4, directory,
                YtDlpToolPath: tools[0], FfmpegToolPath: tools[1], ForceWidescreen: true), [new ChannelProject("C", "", "", videos)]);

            // Not made by this version, so it may be cut short: it is downloaded again and kept.
            if (!isInQueue)
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "downloads")).FullName, "yt-abc.webm"), "half");
            var result = await new MediaPipelineService(new FakeTools()).ExecuteAsync(project, Path.Combine(directory, "work"), null, CancellationToken.None);
            Assert.Equal(!isInQueue, result.Succeeded);
            Assert.Equal("holiday", File.ReadAllText(isInQueue ? mine : Path.Combine(directory, "transcoded", "yt-abc (kept 1).mpg")));
            if (isInQueue)
                return;

            // What TubeBurn made itself is found again and may be cleaned up; an unfinished download is not kept.
            Assert.Equal("made", File.ReadAllText(mine));
            Assert.Equal(["yt-abc (kept 1).webm", "yt-abc.webm"], Directory.EnumerateFileSystemEntries(Path.Combine(directory, "downloads")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.Equal("half", File.ReadAllText(Path.Combine(directory, "downloads", "yt-abc (kept 1).webm")));
            Assert.Equal("video", File.ReadAllText(Path.Combine(directory, "downloads", "yt-abc.webm")));
            Assert.Equal("[1]", File.ReadAllText(otherManifest));

            // A file of the same size put in its place is neither used nor deleted.
            File.WriteAllText(mine, "swap");
            File.SetLastWriteTimeUtc(mine, DateTime.UtcNow.AddMinutes(-5));
            Assert.True((await new MediaPipelineService(new FakeTools()).ExecuteAsync(project, Path.Combine(directory, "work"), null, CancellationToken.None)).Succeeded);
            Assert.Equal("made", File.ReadAllText(mine));
            Assert.Equal("swap", File.ReadAllText(Path.Combine(directory, "transcoded", "yt-abc (kept 2).mpg")));

            var madeFiles = new MadeFiles(directory);
            Assert.Equal(1, madeFiles.Delete("downloads", new HashSet<string>()));
            Assert.Equal(2, madeFiles.Delete("transcoded", new HashSet<string>())); // with the manifest
            result = await new MediaPipelineService(new FakeTools(failDownload: true)).ExecuteAsync(project, Path.Combine(directory, "work"), null, CancellationToken.None);
            Assert.False(result.Succeeded);
            Assert.Single(Directory.EnumerateFileSystemEntries(Path.Combine(directory, "downloads"))); // the kept one
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static VideoSource Video(string url, string source, string transcoded) =>
            new(url, "V", "", TimeSpan.FromSeconds(5), source, transcoded, AspectRatio: DvdAspectRatio.Standard4x3);
    }

    private sealed class FakeTools(bool failDownload = false) : IExternalToolRunner
    {
        public Task<ExternalToolRunResult> RunAsync(string executablePath, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken)
        {
            var output = arguments.ToList().IndexOf("--output");
            if (output >= 0)
                File.WriteAllText(arguments[output + 1].Replace("%(ext)s", failDownload ? "webm.part" : "webm").Replace("%%", "%"), "video");
            else if (arguments.Contains("-filter_complex"))
                File.WriteAllText(arguments[^1], "made");
            return Task.FromResult(new ExternalToolRunResult(failDownload && output >= 0 ? 1 : 0, "", ""));
        }
    }

    [AvaloniaTheory]
    [InlineData("vimeo.com/123", "https://vimeo.com/123")]
    [InlineData("  https://example.com/a?b=c ", "https://example.com/a?b=c")]
    [InlineData("hello there", null)]
    [InlineData("hello", null)]
    [InlineData("file:///etc/hosts", null)]
    [InlineData("--exec=rm", null)]
    public void Lines_are_read_as_links(string line, string? expected) => Assert.Equal(expected, MainWindowViewModel.AsWebUrl(line));

    [AvaloniaFact]
    public void Playlist_from_any_site_takes_the_place_of_its_link()
    {
        var model = ModelWith("a1");
        model.PendingUrls = "https://vimeo.com/showcase/1";
        model.AddPendingUrlsToQueue();
        var link = model.Queue[1];
        model.ReplaceWithPlaylist(link, new PlaylistResolution(link.Url, "Showcase", "", "Someone", ["https://vimeo.com/1", "https://vimeo.com/2"]));
        Assert.Equal(["Alpha", "Showcase"], model.Submenus.Select(menu => menu.Name));
        Assert.Equal(["https://vimeo.com/1", "https://vimeo.com/2"], model.Submenus[1].Videos.Select(video => video.Url));

        var reopened = Reopen(model);
        Assert.Equal((SubmenuKind.Playlist, "Showcase"), (reopened.Submenus[1].Kind, reopened.Submenus[1].Name));
    }

    [Theory]
    [InlineData("Reason: ERROR: [youtube] abc-_1: This video is unavailable", "This video is unavailable")]
    [InlineData("ERROR: [vimeo] 1: The web client only works when logged-in. Use --cookies", "This site only gives this video to people who are signed in.")]
    [InlineData(null, "yt-dlp can't read this link.")]
    public void Reason_a_link_fails_is_short(string? error, string expected) => Assert.Equal(expected, MainWindow.Explain(error));

    [AvaloniaFact]
    public void Email_address_is_not_used_as_a_submenu_name()
    {
        var model = new MainWindowViewModel();
        AddOnline(model, "a1", "someone@example.com", "");
        Assert.Equal("Imported Videos", model.BuildProject().Channels[0].DisplayName);
    }

    [Fact]
    public void Playlist_entries_are_web_pages_only()
    {
        const string json = """
            { "title": "T", "entries": [
              { "_type": "url", "url": "https://a.example/1" }, { "_type": "url", "url": "file:///etc/passwd" }, { "_type": "url", "url": "--exec=x" },
              { "webpage_url": "https://a.example/2", "url": "https://cdn.example/expires.mp4" }, { "_type": "url", "url": "https://a.example/1" } ] }
            """;
        var playlist = MediaPipelineService.ParsePlaylistResolution("https://a.example/list", json);
        Assert.Equal(["https://a.example/1", "https://a.example/2"], playlist!.VideoUrls);
    }

    [Theory]
    [InlineData("  Stream #0:0: Video: h264 (High), yuv420p, 1920x1080 [SAR 1:1 DAR 16:9], 30 fps", 16 / 9d)]
    [InlineData("  Stream #0:0: Video: hevc (hvc1 / 0x31637668), yuv420p, 1920x1080, 30 fps\n    Side data:\n      displaymatrix: rotation of -90.00 degrees", 9 / 16d)]
    [InlineData("  Stream #0:0: Video: mpeg2video, yuv420p(tv), 720x480 [SAR 8:9 DAR 4:3], 29.97 fps", 4 / 3d)]
    public void Shape_of_a_file_is_read_as_it_is_shown(string stream, double shape)
    {
        var info = LocalVideoProbe.Parse($"  Duration: 00:01:02.50, start: 0.0\n{stream}\n  Stream #0:1: Audio: aac");
        Assert.Equal((TimeSpan.FromSeconds(62.5), shape), (info!.Duration, Math.Round(info.AspectRatio, 9) == Math.Round(shape, 9) ? shape : info.AspectRatio));
        Assert.Null(LocalVideoProbe.Parse("  Duration: 00:01:02.50\n  Stream #0:0: Audio: mp3"));
    }

    [AvaloniaFact]
    public void Local_originals_are_never_moved_or_deleted()
    {
        var output = Directory.CreateTempSubdirectory("tubeburn-originals-").FullName;
        try
        {
            string File_(params string[] parts)
            {
                var path = Path.Combine([output, .. parts]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "x");
                return path;
            }

            var model = new MainWindowViewModel();
            model.SetOutputFolder(output);
            // In a home folder, "downloads" may be the user's own Downloads: only files TubeBurn made may go.
            string[] kept = [File_("holiday 'one'.mov"), File_("downloads", "mine", "two.mp4"), File_("notes.txt"), File_("channels", "picture.jpg"),
                File_("downloads", "family.mov"), File_("downloads", "mine", "three.mp4"), File_("transcoded", "replaced.mpg")];
            string[] made = [File_("downloads", "yt-1.mp4"), File_("transcoded", "a.mpg"), File_("thumbnails", "a.jpg"), File_("channels", "alpha", "channel.jpg")];
            new MadeFiles(output).Record([.. made, kept[1], kept[6]]);
            File.WriteAllText(kept[6], "the user's own by now");
            Assert.Equal(2, model.AddLocalFiles(kept.Take(2)));
            Assert.Equal(0, model.AddLocalFiles(kept.Take(2)));
            model.Submenus[0].PictureOverride = kept[3];
            Assert.Matches("^local-[a-z0-9-]+$", Path.GetFileNameWithoutExtension(model.Queue[0].TranscodedPath));

            model.CleanupStageOutput(model.PipelineStages[0]);
            Assert.All(kept, path => Assert.True(File.Exists(path), path));
            Assert.False(File.Exists(made[0]));
            model.ClearBuildFiles(output);
            Assert.All(kept, path => Assert.True(File.Exists(path), path));
            Assert.All(made, path => Assert.False(File.Exists(path), path));
            Assert.False(Directory.Exists(Path.Combine(output, "channels", "alpha")));

            if (!OperatingSystem.IsWindows())
            {
                // Cleaning the working folder doesn't follow links out of it.
                Directory.CreateSymbolicLink(Path.Combine(output, ".tubeburn"), Path.Combine(output, "downloads"));
                model.CleanupStageOutput(model.PipelineStages[2]);
                Assert.All(kept, path => Assert.True(File.Exists(path), path));
                Directory.Delete(Path.Combine(output, ".tubeburn"));
            }

            var reopened = Reopen(model);
            reopened.SetOutputFolder(Path.Combine(output, "elsewhere"));
            Assert.Equal(kept.Take(2), reopened.Queue.Select(video => video.SourcePath));
            Assert.All(reopened.Queue, video => Assert.StartsWith(Path.Combine(output, "elsewhere", "transcoded"), video.TranscodedPath));
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [AvaloniaFact]
    public void Unsaved_changes_are_noticed()
    {
        var model = new MainWindowViewModel();
        Assert.False(model.IsEdited);
        model.LoadProject(ModelWith("a1").BuildProject(forSaving: true));
        Assert.False(model.IsEdited);
        model.ProjectName = "Sunday Disc";
        Assert.True(model.IsEdited);
        Assert.Equal("Sunday Disc", model.BuildProject().Name);
        model.MarkSaved();
        model.Submenus[0].Name = "Other";
        Assert.True(model.IsEdited);
    }

    [AvaloniaFact]
    public void Both_views_can_rename_and_new_submenus_can_be_made()
    {
        var window = new MainWindow { DataContext = ModelWith("a1") };
        var model = (MainWindowViewModel)window.DataContext!;
        window.Show();
        window.FindControl<Button>("NewSubmenuButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(model.Submenus[1].IsCustom);

        foreach (var (button, list, isAdvanced) in new[] { ("BasicViewButton", "BasicList", false), ("AdvancedViewButton", "AdvancedList", true) })
        {
            window.FindControl<RadioButton>(button)!.IsChecked = true;
            Assert.Equal(isAdvanced, model.IsAdvanced);
            Assert.True(window.FindControl<ScrollViewer>(list)!.IsVisible);
            window.UpdateLayout();
            var name = window.FindControl<ScrollViewer>(list)!.GetVisualDescendants().OfType<TextBox>().First(box => ReferenceEquals(box.DataContext, model.Submenus[0]));
            name.Text = $"Renamed in {list}";
            Assert.Equal($"Renamed in {list}", model.BuildProject().Channels[0].DisplayName);
            model.IsBusy = true;
            Assert.True(name.IsReadOnly);
            model.IsBusy = false;
        }

        model.NarrowVideoChoice = model.NarrowVideoChoices[2];
        Assert.True(model.BuildProject().Settings is { ForceWidescreen: true, NormalizeResolution: true });
        model.NarrowVideoChoice = model.NarrowVideoChoices[1];
        Assert.True(model.BuildProject().Settings is { ForceWidescreen: false, NormalizeResolution: true });
        CloseWithoutSaving(window);
    }

    /// <summary>Upright, silent and wide files from this computer, without yt-dlp. Needs ffmpeg; passes trivially without.</summary>
    [AvaloniaTheory]
    [InlineData(DiscMediaKind.Dvd5, false)]
    [InlineData(DiscMediaKind.Dvd5, true)]
    [InlineData(DiscMediaKind.Bd25, true)]
    public async Task Local_videos_become_a_disc(DiscMediaKind kind, bool blurredSides)
    {
        var ffmpeg = ExternalToolPathResolver.Resolve("ffmpeg", null).ResolvedPath;
        if (ffmpeg is null || kind.IsBluray && !ExternalToolPathResolver.Resolve("tsMuxeR", null).IsAvailable)
            return;

        var directory = Directory.CreateTempSubdirectory("tubeburn-local ").FullName;
        try
        {
            var files = new[] { ("it's 50% #1", "720x1280", true), ("wide", "1280x534", false), ("plain", "1280x720", true) };
            await Task.WhenAll(files.Select(async file =>
            {
                List<string> arguments = ["-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=s={file.Item2}:r=30:d=2"];
                if (file.Item3)
                    arguments.AddRange(["-f", "lavfi", "-i", "sine=440:d=2"]);
                arguments.AddRange(["-pix_fmt", "yuv420p", Path.Combine(directory, $"{file.Item1}.mp4")]);
                using var process = Process.Start(ffmpeg, arguments);
                await process.WaitForExitAsync();
                Assert.Equal(0, process.ExitCode);
            }));

            var model = new MainWindowViewModel();
            model.SetOutputFolder(Path.Combine(directory, "output"));
            model.SelectedDiscType = kind.DisplayName;
            model.NarrowVideoChoice = model.NarrowVideoChoices[blurredSides ? 2 : 0];
            model.YtDlpToolPath = "/nonexistent/yt-dlp";
            var mine = model.AddSubmenu("My videos");
            model.AddLocalFiles(files.Take(2).Select(file => Path.Combine(directory, $"{file.Item1}.mp4")), mine.Key);
            model.AddLocalFiles([Path.Combine(directory, "plain.mp4")]);
            var runner = new ProcessExternalToolRunner();
            foreach (var item in model.Queue)
            {
                var info = await LocalVideoProbe.ProbeAsync(ffmpeg, item.SourcePath, runner);
                var picture = await LocalVideoProbe.SaveThumbnailAsync(ffmpeg, item.SourcePath, info!.Duration, Path.Combine(directory, "output", "thumbnails", "t.jpg"), runner);
                Assert.NotNull(picture);
                model.ApplyMetadata(item, new YtDlpMetadata(null, null, 2, null, null, info.AspectRatio), picture);
            }

            var project = model.BuildProject();
            Assert.Equal(["My videos", "Imported Videos"], project.Channels.Select(channel => channel.DisplayName));
            var working = Path.Combine(directory, "output", ".tubeburn", "disc");
            var media = await new MediaPipelineService().ExecuteAsync(project, working, null, CancellationToken.None);
            Assert.True(media.Succeeded, media.Summary);
            foreach (var video in project.Videos.Where(_ => !kind.IsBluray))
            {
                var made = await runner.RunAsync(ffmpeg, ["-hide_banner", "-i", video.TranscodedPath], directory, CancellationToken.None);
                Assert.Contains(" Audio: ac3", made.StandardError);
                Assert.Contains("DAR 16:9", made.StandardError); // one shape for all videos in a submenu
            }

            var result = await new AuthoringBackendSelector().Select(project.Settings)
                .AuthorAsync(new DvdBuildRequest(project, working), CancellationToken.None);
            Assert.True(result.Status == AuthoringResultStatus.Succeeded, result.Summary);
            Assert.True(File.Exists(Path.Combine(working, "tubeburn.iso")));

            // A changed file is converted again; a missing one is reported by name.
            var before = File.GetLastWriteTimeUtc(project.Videos[2].TranscodedPath);
            File.SetLastWriteTimeUtc(project.Videos[2].SourcePath, DateTime.UtcNow.AddMinutes(5));
            await new MediaPipelineService().ExecuteAsync(project, working, null, CancellationToken.None);
            Assert.NotEqual(before, File.GetLastWriteTimeUtc(project.Videos[2].TranscodedPath));
            if (!kind.IsBluray)
            {
                // Files for one TV standard are not reused for the other.
                var pal = project with { Settings = project.Settings with { Standard = VideoStandard.Pal } };
                Assert.True((await new MediaPipelineService().ExecuteAsync(pal, working, null, CancellationToken.None)).Succeeded);
                var made = await runner.RunAsync(ffmpeg, ["-hide_banner", "-i", project.Videos[0].TranscodedPath], directory, CancellationToken.None);
                Assert.Contains("720x576", made.StandardError);
            }
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(directory, "output", "transcoded")));
            File.Delete(project.Videos[1].SourcePath);
            media = await new MediaPipelineService().ExecuteAsync(project, working, null, CancellationToken.None);
            Assert.False(media.Succeeded);
            Assert.Contains("'wide' is no longer at", media.Summary);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static MainWindowViewModel ModelWith(params string[] titles)
    {
        var model = new MainWindowViewModel();
        foreach (var title in titles)
            AddOnline(model, title, "Alpha", Channel);
        return model;
    }

    private static void AddOnline(MainWindowViewModel model, string title, string channel, string channelUrl)
    {
        model.PendingUrls = $"https://www.youtube.com/watch?v={title}";
        model.AddPendingUrlsToQueue();
        model.ApplyMetadata(model.Queue.Single(video => video.Url.EndsWith(title)), new YtDlpMetadata(title, channel, 60, null, channelUrl), null);
    }

    private static MainWindowViewModel Reopen(MainWindowViewModel model)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(model.BuildProject(forSaving: true));
        var reopened = new MainWindowViewModel();
        reopened.LoadProject(System.Text.Json.JsonSerializer.Deserialize<TubeBurnProject>(json)!);
        return reopened;
    }
}
