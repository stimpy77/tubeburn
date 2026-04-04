using TubeBurn.Domain;
using TubeBurn.WebExport;

namespace TubeBurn.WebExport.Tests;

public sealed class CommandMapperTests
{
    [Fact]
    public void JumpSsVtsm_MapsToNavSection_Target0Based()
    {
        var result = WebCommandMapper.Map(
            new DvdButtonCommand(DvdButtonCommandKind.JumpSsVtsm, 3), currentSectionIndex: -1);
        Assert.Equal("navSection", result.Kind);
        Assert.Equal(2, result.Section);   // 1-based VTS 3 → 0-based section 2
        Assert.Equal(0, result.Page);
        Assert.Null(result.VideoIndex);
    }

    [Fact]
    public void JumpSsVmgm_MapsToNavTop()
    {
        var result = WebCommandMapper.Map(
            new DvdButtonCommand(DvdButtonCommandKind.JumpSsVmgm, 0), currentSectionIndex: 2);
        Assert.Equal("navTop", result.Kind);
        Assert.Null(result.Section);
        Assert.Null(result.Page);
        Assert.Null(result.VideoIndex);
    }

    [Fact]
    public void LinkPgcn_MapsToNavSection_WithCurrentSection()
    {
        var result = WebCommandMapper.Map(
            new DvdButtonCommand(DvdButtonCommandKind.LinkPgcn, 5), currentSectionIndex: 1);
        Assert.Equal("navSection", result.Kind);
        Assert.Equal(1, result.Section);   // stays in current section
        Assert.Equal(4, result.Page);      // 1-based PGCN 5 → 0-based page 4
    }

    [Theory]
    [InlineData(DvdButtonCommandKind.JumpVtsTt)]
    [InlineData(DvdButtonCommandKind.JumpVtsPtt)]
    public void JumpVtsTtOrPtt_MapsToPlayVideo(DvdButtonCommandKind kind)
    {
        var result = WebCommandMapper.Map(
            new DvdButtonCommand(kind, 7), currentSectionIndex: 0);
        Assert.Equal("playVideo", result.Kind);
        Assert.Equal(6, result.VideoIndex);  // 1-based title 7 → 0-based video 6
    }

    [Fact]
    public void Exit_MapsToNavTop()
    {
        var result = WebCommandMapper.Map(
            new DvdButtonCommand(DvdButtonCommandKind.Exit, 0), currentSectionIndex: 0);
        Assert.Equal("navTop", result.Kind);
    }
}
