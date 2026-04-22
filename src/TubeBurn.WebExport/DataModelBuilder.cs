using System.Text.RegularExpressions;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;

namespace TubeBurn.WebExport;

/// <summary>
/// Converts a TubeBurn project + the planner's computed MenuPages into a
/// JSON-friendly shape that app.js consumes. Handles Skia→CSS coordinate
/// scaling (720×480 → 1280×720) and DVD→web command mapping.
/// </summary>
internal sealed class DataModelBuilder
{
    // DVD authentic anamorphic 16:9 output: 720×480 source pixels stretched
    // horizontally by 32/27 → 854×480 display pixels. Matches what a hardware
    // DVD player emits to a widescreen TV. Modern displays upscale via CSS.
    private const int SkiaWidth = 720;
    private const int SkiaHeight = 480;
    private const int CssWidth = 854;      // 720 * 32/27 = 853.33, rounded up
    private const int CssHeight = 480;

    private readonly MenuHighlightPlanner _planner = new();
    private readonly AssetBundler _bundler;

    public DataModelBuilder(AssetBundler bundler)
    {
        _bundler = bundler;
    }

    public WebDataModel Build(TubeBurnProject project)
    {
        var sections = project.Channels.Select(MenuSection.FromChannel).ToList();
        var isMultiChannel = sections.Count > 1;
        var useChapterNavigation = project.Settings.NextChapterAction == TitleEndBehavior.PlayNextVideo;

        var sectionDtos = new List<WebSectionDto>(sections.Count);
        for (var sectionIndex = 0; sectionIndex < sections.Count; sectionIndex++)
        {
            var section = sections[sectionIndex];
            var pages = _planner.BuildVideoSelectPages(
                section.Videos, section.DisplayName,
                section.BannerImagePath, section.AvatarImagePath,
                vtsNumber: sectionIndex + 1,
                isMultiChannel: isMultiChannel,
                useChapterNavigation: useChapterNavigation);

            var pageDtos = pages.Select(p => BuildPageDto(p, sectionIndex)).ToList();

            var videoDtos = section.Videos.Select(v => new WebVideoDto(
                VideoId: ExtractYouTubeId(v.Url),
                Url: v.Url,
                Title: v.Title,
                ThumbPath: _bundler.Bundle(v.ThumbnailPath),
                DurationSec: (int)Math.Round(v.Duration.TotalSeconds))).ToList();

            sectionDtos.Add(new WebSectionDto(
                Slug: Slugify(section.DisplayName, sectionIndex),
                DisplayName: section.DisplayName,
                BannerPath: _bundler.Bundle(section.BannerImagePath),
                AvatarPath: _bundler.Bundle(section.AvatarImagePath),
                Videos: videoDtos,
                Pages: pageDtos));
        }

        var channelSelectPages = _planner.BuildChannelSelectPages(project.Channels, project.Settings.MenuTitle);
        var channelSelectDtos = isMultiChannel
            ? channelSelectPages.Select(p => BuildPageDto(p, sectionIndex: -1)).ToList()
            : null;

        return new WebDataModel(
            ProjectName: project.Name,
            MenuTitle: project.Settings.MenuTitle,
            EndOfVideoAction: project.Settings.EndOfVideoAction.ToString(),
            NextChapterAction: project.Settings.NextChapterAction.ToString(),
            IsMultiChannel: isMultiChannel,
            VideoStandard: project.Settings.Standard.ToString(),
            CanvasWidth: CssWidth,
            CanvasHeight: CssHeight,
            Sections: sectionDtos,
            ChannelSelectPages: channelSelectDtos);
    }

    private WebPageDto BuildPageDto(MenuPage page, int sectionIndex)
    {
        var buttons = page.Buttons.Select((b, i) =>
        {
            var action = WebCommandMapper.Map(b.ActivateCommand, sectionIndex);
            return new WebButtonDto(
                Id: b.Id,
                X: ScaleX(b.X),
                Y: ScaleY(b.Y),
                W: ScaleX(b.Width),
                H: ScaleY(b.Height),
                Label: b.Label,
                ThumbPath: _bundler.Bundle(b.ThumbnailPath),
                BannerPath: _bundler.Bundle(b.BannerImagePath),
                Action: action,
                Nav: new WebNavDto(
                    Up: b.Navigation.Up - 1,
                    Down: b.Navigation.Down - 1,
                    Left: b.Navigation.Left - 1,
                    Right: b.Navigation.Right - 1));
        }).ToList();

        return new WebPageDto(
            PageNumber: page.PageNumber,
            Type: CamelCase(page.Type.ToString()),
            Buttons: buttons);
    }

    private static string CamelCase(string pascal) =>
        string.IsNullOrEmpty(pascal) ? pascal : char.ToLowerInvariant(pascal[0]) + pascal[1..];

    // X stretched by anamorphic ratio (32/27 ≈ 1.186). Y is 1:1 (DVD height unchanged).
    private static int ScaleX(int skiaX) => (int)Math.Round(skiaX * (double)CssWidth / SkiaWidth);
    private static int ScaleY(int skiaY) => skiaY;

    /// <summary>
    /// Parses a YouTube video ID from common URL forms: watch?v=ID, youtu.be/ID,
    /// embed/ID, shorts/ID. Returns empty string if no ID can be extracted.
    /// </summary>
    internal static string ExtractYouTubeId(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return string.Empty;

        // watch?v=ID
        if (uri.Host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
        {
            // Parse query without depending on System.Web.HttpUtility (not in
            // .NET SDK console-app framework by default).
            var v = GetQueryParam(uri.Query, "v");
            if (!string.IsNullOrEmpty(v)) return v;

            // /embed/ID  or  /shorts/ID
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2 && (segments[0] is "embed" or "shorts" or "v"))
                return segments[1];
        }

        // youtu.be/ID
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            var seg = uri.AbsolutePath.Trim('/');
            if (!string.IsNullOrEmpty(seg)) return seg;
        }

        return string.Empty;
    }

    private static string? GetQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        var q = query.TrimStart('?');
        foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var k = eq < 0 ? pair : pair[..eq];
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                var raw = eq < 0 ? string.Empty : pair[(eq + 1)..];
                return Uri.UnescapeDataString(raw);
            }
        }
        return null;
    }

    internal static string Slugify(string name, int fallbackIndex)
    {
        if (string.IsNullOrWhiteSpace(name)) return $"section-{fallbackIndex + 1}";
        var lowered = name.ToLowerInvariant();
        var collapsed = Regex.Replace(lowered, @"[^a-z0-9]+", "-").Trim('-');
        return string.IsNullOrEmpty(collapsed) ? $"section-{fallbackIndex + 1}" : collapsed;
    }
}

// DTOs serialized into the inlined JSON. Field names match app.js consumption.
internal sealed record WebDataModel(
    string ProjectName, string MenuTitle, string EndOfVideoAction, string NextChapterAction,
    bool IsMultiChannel, string VideoStandard, int CanvasWidth, int CanvasHeight,
    IReadOnlyList<WebSectionDto> Sections, IReadOnlyList<WebPageDto>? ChannelSelectPages);

internal sealed record WebSectionDto(
    string Slug, string DisplayName, string BannerPath, string AvatarPath,
    IReadOnlyList<WebVideoDto> Videos, IReadOnlyList<WebPageDto> Pages);

internal sealed record WebVideoDto(string VideoId, string Url, string Title, string ThumbPath, int DurationSec);

internal sealed record WebPageDto(int PageNumber, string Type, IReadOnlyList<WebButtonDto> Buttons);

internal sealed record WebButtonDto(
    string Id, int X, int Y, int W, int H, string Label, string ThumbPath, string BannerPath,
    WebAction Action, WebNavDto Nav);

internal sealed record WebNavDto(int Up, int Down, int Left, int Right);
