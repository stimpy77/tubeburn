using TubeBurn.Domain;

namespace TubeBurn.BlurayAuthoring;

/// <summary>A clip made by tsMuxeR: its stream file and clip information file.</summary>
public sealed record BlurayClipFiles(string StreamPath, string InfoPath)
{
    public BlurayPictureFormat ReadPictureFormat()
    {
        var video = ClipInfo.Parse(File.ReadAllBytes(InfoPath)).Streams.FirstOrDefault(stream => stream.CodingType == 0x1B);
        var format = (BlurayPictureFormat)(video?.Attributes[1] ?? 0);
        return Enum.IsDefined(format)
            ? format
            : throw new InvalidDataException($"{Path.GetFileName(StreamPath)} is not in a supported Blu-ray picture format.");
    }
}

/// <summary>
/// The picture formats TubeBurn makes, all 1920x1080, with the codes the disc uses for them.
/// A disc uses one format throughout, because a TV goes dark for a moment when the format changes.
/// </summary>
public enum BlurayPictureFormat
{
    Progressive24 = 0x61,
    Interlaced60 = 0x44,
    Interlaced50 = 0x43,
}

/// <summary>One menu: its pages, and a short video clip showing each page's picture.</summary>
public sealed record BlurayMenu(IReadOnlyList<MenuPage> Pages, IReadOnlyList<BlurayClipFiles> PageClips);

public sealed record BlurayChannel(IReadOnlyList<BlurayClipFiles> Videos, BlurayMenu Menu);

/// <summary>
/// Builds the BDMV folder of a disc with channel and video menus.
/// <para>
/// A channel is one title and one playlist, with a chapter at the start of every video, so the next
/// and previous buttons always move between videos. To return to the menu, playback reaches a "gate":
/// a black clip whose invisible button presses itself. With <see cref="TitleEndBehavior.GoToMenu"/>
/// there is a gate after every video. The next button jumps over it to the next chapter, so only a
/// video that plays to its end returns to the menu.
/// </para>
/// </summary>
public static class BlurayDiscBuilder
{
    // Menu pages are laid out for DVDs, 720 wide and 480 high in square pixels, centred on the screen.
    public const float LayoutScale = InteractiveGraphics.FrameHeight / 480f;
    public const float LayoutOffsetX = (InteractiveGraphics.FrameWidth - 720 * LayoutScale) / 2;

    // What the disc remembers while playing.
    private static readonly uint StartChapter = HdmvCommand.Gpr(0);
    private static readonly uint ReturnObject = HdmvCommand.Gpr(1);
    private static readonly uint ReachedItem = HdmvCommand.Gpr(2);
    private static readonly uint Scratch = HdmvCommand.Gpr(3);
    private static readonly uint CurrentPlayItem = HdmvCommand.Psr(7);

    /// <param name="outputDirectory">Where BDMV and CERTIFICATE are created. Must not hold a disc already.</param>
    /// <param name="channelMenu">The first-level menu; null if the disc has one channel.</param>
    /// <param name="gateClip">A short black clip.</param>
    public static void Build(
        string outputDirectory, IReadOnlyList<BlurayChannel> channels, BlurayMenu? channelMenu,
        BlurayClipFiles gateClip, TitleEndBehavior endOfVideoAction, CancellationToken cancellationToken = default)
    {
        Validate(channels, channelMenu);
        var format = ReadCommonFormat(channels, channelMenu, gateClip);
        var disc = new DiscFolder(outputDirectory, cancellationToken);

        // Movie objects: start, one per menu page, then two per channel (play, and return to its menu).
        var menus = channelMenu is null ? channels.Select(channel => channel.Menu).ToList() : [channelMenu, .. channels.Select(channel => channel.Menu)];
        var firstPage = new int[menus.Count];
        var nextObject = 1;
        for (var i = 0; i < menus.Count; i++)
        {
            firstPage[i] = nextObject;
            nextObject += menus[i].Pages.Count;
        }
        var channelMenus = channelMenu is null ? 0 : 1;
        int FirstPageOf(int channel) => firstPage[channelMenus + channel];
        int PlayObject(int channel) => nextObject + channel * 2;
        int ReturnObjectOf(int channel) => nextObject + channel * 2 + 1;

        var objects = new List<IReadOnlyList<HdmvCommand>> { new[] { HdmvCommand.JumpTitle(0) } };
        for (var m = 0; m < menus.Count; m++)
        {
            for (var p = 0; p < menus[m].Pages.Count; p++)
            {
                var self = objects.Count;
                var buttons = menus[m].Pages[p].Buttons
                    .Select(button => ToBluray(button, CommandsFor(button.ActivateCommand, m)))
                    .ToList();
                var item = disc.AddGraphicsClip(menus[m].PageClips[p], InteractiveGraphics.BuildMenu(buttons, format));
                var playlist = disc.AddPlaylist([item with { HoldAtEnd = true }], [0]);
                objects.Add([HdmvCommand.PlayPlaylist(playlist), HdmvCommand.JumpObject(self)]);
            }
        }

        // Videos carry the same button as the gate, but for the pop-up menu key. Some players, VLC among
        // them, only notice the gate's graphics if the playlist had such a stream from its start.
        HdmvCommand[] returnToMenu = [HdmvCommand.Copy(ReachedItem, CurrentPlayItem), HdmvCommand.JumpObjectIn(ReturnObject)];
        var popupKey = InteractiveGraphics.BuildAutomaticAction(returnToMenu, format, onPopupKey: true);
        var gate = disc.AddGraphicsClip(gateClip, InteractiveGraphics.BuildAutomaticAction(returnToMenu, format, onPopupKey: false)) with { HoldAtEnd = true };

        for (var c = 0; c < channels.Count; c++)
        {
            var items = new List<PlayItem>();
            var chapters = new List<int>();
            foreach (var video in channels[c].Videos)
            {
                chapters.Add(items.Count);
                items.Add(disc.AddGraphicsClip(video, popupKey));
                if (endOfVideoAction == TitleEndBehavior.GoToMenu)
                    items.Add(gate);
            }
            if (endOfVideoAction == TitleEndBehavior.PlayNextVideo)
                items.Add(gate);
            chapters.Add(items.Count - 1); // next during the last video leads to the menu

            var playlist = disc.AddPlaylist(items, chapters);
            objects.Add([
                HdmvCommand.Set(ReturnObject, (uint)ReturnObjectOf(c)),
                HdmvCommand.Copy(Scratch, StartChapter),
                HdmvCommand.Set(StartChapter, 0), // in case the title is next started without the menu
                HdmvCommand.PlayPlaylistAtMarkIn(playlist, Scratch),
                HdmvCommand.JumpObject(FirstPageOf(c)),
            ]);

            // Return to the menu page that lists the video.
            var goBack = new List<HdmvCommand>();
            var pages = channels[c].Menu.Pages;
            for (var p = pages.Count - 1; p > 0; p--)
            {
                var firstVideo = pages[p].Buttons.First(button => button.ActivateCommand.Kind == DvdButtonCommandKind.JumpVtsTt);
                goBack.Add(HdmvCommand.IfAtLeast(ReachedItem, (uint)chapters[firstVideo.ActivateCommand.Target - 1]));
                goBack.Add(HdmvCommand.JumpObject(FirstPageOf(c) + p));
            }
            goBack.Add(HdmvCommand.JumpObject(FirstPageOf(c)));
            objects.Add(goBack);
        }

        disc.WriteIndex(
            DiscIndexWriter.WriteIndex(0, firstPage[0], Enumerable.Range(0, channels.Count).Select(PlayObject).ToList()),
            DiscIndexWriter.WriteMovieObjects(objects));

        List<HdmvCommand> CommandsFor(DvdButtonCommand command, int menu) => command.Kind switch
        {
            DvdButtonCommandKind.JumpVtsTt =>
                [HdmvCommand.Set(StartChapter, (uint)(command.Target - 1)), HdmvCommand.JumpTitle(menu - channelMenus + 1)],
            DvdButtonCommandKind.JumpSsVtsm => [HdmvCommand.JumpObject(FirstPageOf(command.Target - 1))],
            DvdButtonCommandKind.JumpSsVmgm => [HdmvCommand.JumpObject(firstPage[0])],
            DvdButtonCommandKind.LinkPgcn => [HdmvCommand.JumpObject(firstPage[menu] + command.Target - 1)],
            _ => throw new NotSupportedException($"Menu command {command.Kind} has no Blu-ray equivalent."),
        };
    }

    private static BlurayMenuButton ToBluray(MenuButton button, IReadOnlyList<HdmvCommand> commands) => new(
        (int)Math.Round(LayoutOffsetX + button.X * LayoutScale), (int)Math.Round(button.Y * LayoutScale),
        (int)Math.Round(button.Width * LayoutScale), (int)Math.Round(button.Height * LayoutScale),
        button.Navigation, commands);

    private static void Validate(IReadOnlyList<BlurayChannel> channels, BlurayMenu? channelMenu)
    {
        if (channels.Count == 0 || channels.Any(channel => channel.Videos.Count == 0 || channel.Menu.Pages.Count == 0))
            throw new ArgumentException("Every channel needs videos and a menu.", nameof(channels));
        if (channelMenu is null && channels.Count > 1)
            throw new ArgumentException("A disc with several channels needs a channel menu.", nameof(channelMenu));
        if (channels.Select(channel => channel.Menu).Append(channelMenu).Any(menu => menu is not null && menu.Pages.Count != menu.PageClips.Count))
            throw new ArgumentException("Every menu page needs a clip.", nameof(channels));
    }

    private static BlurayPictureFormat ReadCommonFormat(
        IReadOnlyList<BlurayChannel> channels, BlurayMenu? channelMenu, BlurayClipFiles gateClip)
    {
        var formats = channels.SelectMany(channel => channel.Videos.Concat(channel.Menu.PageClips))
            .Concat(channelMenu?.PageClips ?? []).Append(gateClip)
            .Select(clip => clip.ReadPictureFormat()).Distinct().ToList();
        return formats.Count == 1
            ? formats[0]
            : throw new ArgumentException("All videos and menus on a disc must have the same picture format.", nameof(channels));
    }

    /// <summary>Adds numbered files to the disc's folders, with the backup copies the format requires.</summary>
    private sealed class DiscFolder
    {
        private readonly string _bdmv;
        private int _clips;
        private int _playlists;

        private readonly CancellationToken _cancellationToken;

        public DiscFolder(string root, CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            _bdmv = Path.Combine(root, "BDMV");
            if (Directory.Exists(_bdmv))
                throw new IOException($"{root} already holds a Blu-ray disc folder.");
            foreach (var folder in new[] { "STREAM", "CLIPINF", "PLAYLIST", "AUXDATA", "META", "BDJO", "JAR", "BACKUP/CLIPINF", "BACKUP/PLAYLIST", "BACKUP/BDJO", "BACKUP/JAR" })
                Directory.CreateDirectory(Path.Combine(_bdmv, folder));
            Directory.CreateDirectory(Path.Combine(root, "CERTIFICATE", "BACKUP"));
        }

        public PlayItem AddGraphicsClip(BlurayClipFiles files, IReadOnlyList<GraphicsSegment> graphics)
        {
            var name = $"{_clips++:00000}";
            using var input = File.OpenRead(files.StreamPath);
            using var output = new FileStream(Path.Combine(_bdmv, "STREAM", $"{name}.m2ts"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
            var info = GraphicsMultiplexer.Add(
                input, output, ClipInfo.Parse(File.ReadAllBytes(files.InfoPath)), graphics, _cancellationToken);
            WriteWithBackup($"CLIPINF/{name}.clpi", info.ToArray());
            return new PlayItem(name, info);
        }

        public int AddPlaylist(IReadOnlyList<PlayItem> items, IReadOnlyList<int> chapterItems)
        {
            var number = _playlists++;
            WriteWithBackup($"PLAYLIST/{number:00000}.mpls", DiscIndexWriter.WritePlaylist(items, chapterItems));
            return number;
        }

        public void WriteIndex(byte[] index, byte[] movieObjects)
        {
            WriteWithBackup("index.bdmv", index);
            WriteWithBackup("MovieObject.bdmv", movieObjects);
        }

        private void WriteWithBackup(string path, byte[] data)
        {
            File.WriteAllBytes(Path.Combine(_bdmv, path), data);
            File.WriteAllBytes(Path.Combine(_bdmv, "BACKUP", path), data);
        }
    }
}
