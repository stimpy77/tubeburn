using TubeBurn.Domain;

namespace TubeBurn.WebExport;

/// <summary>
/// Translates <see cref="DvdButtonCommand"/> instances (DVD opcodes) into
/// self-describing JSON-friendly web actions. This is the single place that
/// understands DVD-side semantics — app.js works only with the emitted WebAction,
/// which keeps the frontend free of DVD opcode knowledge.
/// </summary>
internal static class WebCommandMapper
{
    /// <summary>
    /// Map a DvdButtonCommand to a WebAction. <paramref name="currentSectionIndex"/>
    /// is required for <c>LinkPgcn</c> (intra-section pagination) which references
    /// the page within the current section.
    /// </summary>
    public static WebAction Map(DvdButtonCommand cmd, int currentSectionIndex) => cmd.Kind switch
    {
        // L1 → L2: Target is 1-based VTS number, which maps 1:1 to section index + 1.
        DvdButtonCommandKind.JumpSsVtsm => new WebAction(
            Kind: "navSection", Section: cmd.Target - 1, Page: 0, VideoIndex: null),

        // L2 → L1 (multi-channel Back button).
        DvdButtonCommandKind.JumpSsVmgm => new WebAction(
            Kind: "navTop", Section: null, Page: null, VideoIndex: null),

        // Intra-section pagination: Target is the 1-based PGC number, which
        // equals page number in our menu authoring convention.
        // When currentSectionIndex == -1 we are paginating within the L1
        // channel-select menu, so emit navTopPage instead of navSection.
        DvdButtonCommandKind.LinkPgcn when currentSectionIndex == -1 => new WebAction(
            Kind: "navTopPage", Section: null, Page: cmd.Target - 1, VideoIndex: null),

        DvdButtonCommandKind.LinkPgcn => new WebAction(
            Kind: "navSection", Section: currentSectionIndex, Page: cmd.Target - 1, VideoIndex: null),

        // Play video. DVD target is 1-based title-or-chapter index.
        DvdButtonCommandKind.JumpVtsTt or DvdButtonCommandKind.JumpVtsPtt => new WebAction(
            Kind: "playVideo", Section: null, Page: null, VideoIndex: cmd.Target - 1),

        // Exit: DVD leaves playback. Web: return to top menu.
        DvdButtonCommandKind.Exit => new WebAction(
            Kind: "navTop", Section: null, Page: null, VideoIndex: null),

        _ => throw new NotSupportedException($"Unmapped DvdButtonCommandKind: {cmd.Kind}"),
    };
}

internal sealed record WebAction(string Kind, int? Section, int? Page, int? VideoIndex);
