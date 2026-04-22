using TubeBurn.Domain;

namespace TubeBurn.DvdAuthoring;

public sealed class MenuHighlightPlanner
{
    // DVD safe area: minimal margins to maximize usable width on 720-wide frame.
    private const int SafeLeft = 20;
    private const int SafeRight = 700;
    private const int SafeTop = 70;   // below title header
    private const int ButtonWidth = SafeRight - SafeLeft; // 680px
    private const int ButtonHeight = 46;
    private const int RowSpacing = 52;
    private const int NavButtonWidth = 140;
    private const int NavButtonHeight = 40;
    private const int MaxVideoRowsNtsc = 6;
    private const int MaxVideoRowsPal = 8;

    // Legacy constants for BuildLayouts backward compat
    private const int LegacyColumns = 2;
    private const int LegacyButtonWidth = 240;
    private const int LegacyButtonHeight = 120;
    private const int LegacyXSpacing = 280;
    private const int LegacyYSpacing = 140;

    public IReadOnlyList<ChannelMenuLayout> BuildLayouts(TubeBurnProject project, int buttonsPerPage = 4)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(buttonsPerPage);

        var layouts = new List<ChannelMenuLayout>();

        foreach (var channel in project.Channels)
        {
            var page = 1;

            foreach (var batch in channel.Videos.Chunk(buttonsPerPage))
            {
                var buttons = batch.Select((video, index) =>
                {
                    var row = index / LegacyColumns;
                    var column = index % LegacyColumns;

                    return new MenuButtonLayout(
                        $"btn-{page}-{index + 1}",
                        SafeLeft + (column * LegacyXSpacing),
                        SafeTop + (row * LegacyYSpacing),
                        LegacyButtonWidth,
                        LegacyButtonHeight,
                        video.Title);
                }).ToList();

                layouts.Add(new ChannelMenuLayout(channel.DisplayName, page++, buttons, channel.BannerImagePath));
            }
        }

        return layouts;
    }

    /// <summary>
    /// Builds video-select menu pages for a channel with full navigation and commands.
    /// Delegates to the source-neutral overload; kept for existing callers bound to ChannelProject.
    /// </summary>
    public List<MenuPage> BuildVideoSelectPages(
        ChannelProject channel, int vtsNumber, int videosPerPage = 0, bool isMultiChannel = false,
        bool useChapterNavigation = false)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return BuildVideoSelectPages(
            channel.Videos, channel.DisplayName,
            channel.BannerImagePath, channel.AvatarImagePath,
            vtsNumber, videosPerPage, isMultiChannel, useChapterNavigation);
    }

    /// <summary>
    /// Builds video-select menu pages from a raw video list. Source-neutral overload that
    /// accepts any grouping of videos — decouples menu composition from ChannelProject so
    /// custom cross-channel playlists can reuse the same layout/navigation/command logic.
    /// Layout: full-width rows stacked vertically, one row per video.
    /// </summary>
    public List<MenuPage> BuildVideoSelectPages(
        IReadOnlyList<VideoSource> videos,
        string displayName,
        string bannerImagePath,
        string avatarImagePath,
        int vtsNumber,
        int videosPerPage = 0,
        bool isMultiChannel = false,
        bool useChapterNavigation = false)
    {
        ArgumentNullException.ThrowIfNull(videos);

        // Default videos per page based on safe area
        if (videosPerPage <= 0)
            videosPerPage = MaxVideoRowsNtsc; // conservative default; PAL could fit more

        var pages = new List<MenuPage>();
        var batches = videos.Chunk(videosPerPage).ToList();

        for (var pageIndex = 0; pageIndex < batches.Count; pageIndex++)
        {
            var batch = batches[pageIndex];
            var buttons = new List<MenuButton>();
            var pageNumber = pageIndex + 1;

            // Video buttons: full-width rows stacked vertically
            for (var i = 0; i < batch.Length; i++)
            {
                var video = batch[i];
                var titleIndex = pageIndex * videosPerPage + i + 1; // 1-based title number
                var y = SafeTop + i * RowSpacing;

                // Multi-chapter mode: JumpVtsPtt(title 1, part N) — chapters within single title.
                // Multi-title mode: JumpVtsTt(title N) — separate titles.
                var buttonCmd = useChapterNavigation
                    ? new DvdButtonCommand(DvdButtonCommandKind.JumpVtsPtt, titleIndex)
                    : new DvdButtonCommand(DvdButtonCommandKind.JumpVtsTt, titleIndex);

                buttons.Add(new MenuButton(
                    $"video-{pageNumber}-{i + 1}",
                    SafeLeft, y, ButtonWidth, ButtonHeight,
                    video.Title,
                    default!, // navigation set below
                    buttonCmd,
                    ThumbnailPath: video.ThumbnailPath));
            }

            // Navigation buttons at bottom
            var navY = SafeTop + batch.Length * RowSpacing + 10;
            var hasMultiplePages = batches.Count > 1;
            var hasPrev = pageIndex > 0;
            var hasNext = pageIndex < batches.Count - 1;

            // Position nav buttons: spread across bottom row
            var navButtons = new List<(string id, string label, DvdButtonCommand cmd)>();

            if (hasPrev)
                navButtons.Add(($"prev-{pageNumber}", "< Prev",
                    new DvdButtonCommand(DvdButtonCommandKind.LinkPgcn, pageNumber - 1)));

            // Multi-channel: Back returns to VMGM channel-select menu.
            // JumpSS VMGM — valid from any domain (VTSM, VTSTitle, etc.)
            // Single-channel: no Back button (no parent menu)
            if (isMultiChannel)
            {
                navButtons.Add(($"back-{pageNumber}", "Back",
                    new DvdButtonCommand(DvdButtonCommandKind.JumpSsVmgm, 0)));
            }

            if (hasNext)
                navButtons.Add(($"next-{pageNumber}", "Next >",
                    new DvdButtonCommand(DvdButtonCommandKind.LinkPgcn, pageIndex + 2)));

            var navSpacing = ButtonWidth / Math.Max(navButtons.Count, 1);
            for (var n = 0; n < navButtons.Count; n++)
            {
                var (id, label, cmd) = navButtons[n];
                buttons.Add(new MenuButton(
                    id,
                    SafeLeft + n * navSpacing, navY, NavButtonWidth, NavButtonHeight,
                    label, default!, cmd));
            }

            buttons = AssignNavigation(buttons);

            pages.Add(new MenuPage(
                displayName, pageNumber, buttons,
                bannerImagePath, MenuPageType.VideoSelect,
                AvatarImagePath: avatarImagePath));
        }

        return pages;
    }

    /// <summary>
    /// Builds channel-select menu pages for multi-channel projects.
    /// Layout: full-width rows stacked vertically, one row per channel.
    /// Paginates when channel count exceeds the safe-area row limit.
    /// </summary>
    public List<MenuPage> BuildChannelSelectPages(IReadOnlyList<ChannelProject> channels, string? menuTitle = null,
        int channelsPerPage = 0)
    {
        ArgumentNullException.ThrowIfNull(channels);

        var title = string.IsNullOrWhiteSpace(menuTitle) ? "Select Channel" : menuTitle;

        if (channelsPerPage <= 0)
            channelsPerPage = MaxVideoRowsNtsc; // same safe-area limit as video pages

        var pages = new List<MenuPage>();
        var batches = channels.Chunk(channelsPerPage).ToList();

        for (var pageIndex = 0; pageIndex < batches.Count; pageIndex++)
        {
            var batch = batches[pageIndex];
            var buttons = new List<MenuButton>();
            var pageNumber = pageIndex + 1;

            // Fill available vertical space with rows — buttons expand to fill, small gap between
            const int gap = 6;
            var availableHeight = 400 - SafeTop; // NTSC safe bottom ~400
            var rowHeight = (availableHeight - (batch.Length - 1) * gap) / Math.Max(batch.Length, 1);
            rowHeight = Math.Clamp(rowHeight, ButtonHeight, 90);
            var rowSpacing = rowHeight + gap;

            for (var i = 0; i < batch.Length; i++)
            {
                var globalIndex = pageIndex * channelsPerPage + i;
                var y = SafeTop + i * rowSpacing;
                var vtsNumber = globalIndex + 1;

                buttons.Add(new MenuButton(
                    $"channel-{vtsNumber}",
                    SafeLeft, y, ButtonWidth, rowHeight,
                    batch[i].DisplayName,
                    default!,
                    new DvdButtonCommand(DvdButtonCommandKind.JumpSsVtsm, vtsNumber),
                    ThumbnailPath: batch[i].AvatarImagePath,
                    BannerImagePath: batch[i].BannerImagePath));
            }

            // Navigation buttons at bottom
            var navY = SafeTop + batch.Length * rowSpacing + 10;
            var hasPrev = pageIndex > 0;
            var hasNext = pageIndex < batches.Count - 1;

            var navButtons = new List<(string id, string label, DvdButtonCommand cmd)>();

            if (hasPrev)
                navButtons.Add(($"prev-{pageNumber}", "< Prev",
                    new DvdButtonCommand(DvdButtonCommandKind.LinkPgcn, pageNumber - 1)));

            if (hasNext)
                navButtons.Add(($"next-{pageNumber}", "Next >",
                    new DvdButtonCommand(DvdButtonCommandKind.LinkPgcn, pageIndex + 2)));

            var navSpacing = ButtonWidth / Math.Max(navButtons.Count, 1);
            for (var n = 0; n < navButtons.Count; n++)
            {
                var (id, label, cmd) = navButtons[n];
                buttons.Add(new MenuButton(
                    id,
                    SafeLeft + n * navSpacing, navY, NavButtonWidth, NavButtonHeight,
                    label, default!, cmd));
            }

            buttons = AssignNavigation(buttons);

            pages.Add(new MenuPage(
                title, pageNumber, buttons,
                "", MenuPageType.ChannelSelect));
        }

        return pages;
    }

    /// <summary>
    /// Assigns D-pad navigation to all buttons.
    /// Single-column layout: up/down moves between rows, left/right wraps to self.
    /// </summary>
    private static List<MenuButton> AssignNavigation(List<MenuButton> buttons)
    {
        var result = new List<MenuButton>();

        for (var i = 0; i < buttons.Count; i++)
        {
            var btn = buttons[i];
            var btnNum = i + 1; // 1-based

            var up = FindNearest(buttons, i, 0, -1);
            var down = FindNearest(buttons, i, 0, 1);
            var left = FindNearest(buttons, i, -1, 0);
            var right = FindNearest(buttons, i, 1, 0);

            var nav = new ButtonNavigation(
                up >= 0 ? up + 1 : btnNum,
                down >= 0 ? down + 1 : btnNum,
                left >= 0 ? left + 1 : btnNum,
                right >= 0 ? right + 1 : btnNum);

            result.Add(btn with { Navigation = nav });
        }

        return result;
    }

    private static int FindNearest(List<MenuButton> buttons, int fromIndex, int dx, int dy)
    {
        var from = buttons[fromIndex];
        var fromCx = from.X + from.Width / 2;
        var fromCy = from.Y + from.Height / 2;

        var bestIndex = -1;
        var bestDist = int.MaxValue;

        for (var i = 0; i < buttons.Count; i++)
        {
            if (i == fromIndex) continue;

            var to = buttons[i];
            var toCx = to.X + to.Width / 2;
            var toCy = to.Y + to.Height / 2;

            var ddx = toCx - fromCx;
            var ddy = toCy - fromCy;

            if (dx < 0 && ddx >= 0) continue;
            if (dx > 0 && ddx <= 0) continue;
            if (dy < 0 && ddy >= 0) continue;
            if (dy > 0 && ddy <= 0) continue;

            var dist = ddx * ddx + ddy * ddy;
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIndex = i;
            }
        }

        return bestIndex;
    }
}
