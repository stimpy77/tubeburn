namespace TubeBurn.BlurayAuthoring;

/// <summary>A playlist entry: one clip, optionally holding its last picture until the viewer acts.</summary>
internal sealed record PlayItem(string ClipName, ClipInfo Clip, bool HoldAtEnd = false);

/// <summary>Writes the files that tie clips together: playlists, movie objects and the disc index.</summary>
internal static class DiscIndexWriter
{
    private const int HeaderSize = 40;

    /// <summary>Writes a playlist (.mpls). Each index in <paramref name="chapterItems"/> starts a chapter.</summary>
    public static byte[] WritePlaylist(IReadOnlyList<PlayItem> items, IReadOnlyList<int> chapterItems)
    {
        var playlist = new ByteWriter().U16(0).U16(items.Count).U16(0);
        foreach (var item in items)
            playlist.Sized16(WritePlayItem(item));

        var marks = new ByteWriter().U16(chapterItems.Count);
        foreach (var index in chapterItems)
            marks.U8(0).U8(1).U16(index).U32(items[index].Clip.StartTime).U16(0xFFFF).U32(0);

        var result = new ByteWriter().Ascii("MPLS0200").Zeros(HeaderSize - 8)
            .Sized32(new ByteWriter().U8(0).U8(1).U16(0).Zeros(8).U16(0x4000)); // plays in order
        result.PatchU32(8, (uint)result.Length).Sized32(playlist);
        result.PatchU32(12, (uint)result.Length).Sized32(marks);
        return result.ToArray();
    }

    private static ByteWriter WritePlayItem(PlayItem item)
    {
        var clip = item.Clip;
        var video = clip.Streams.Where(stream => stream.CodingType is 0x02 or 0x1B or 0xEA).ToList();
        var audio = clip.Streams.Where(stream => stream.CodingType is >= 0x80 and <= 0x86).ToList();
        var graphics = clip.Streams.Where(stream => stream.CodingType == 0x91).ToList();

        var streams = new ByteWriter().U16(0)
            .U8(video.Count).U8(audio.Count).U8(0).U8(graphics.Count).Zeros(8);
        foreach (var stream in video)
            WriteStream(streams, stream, new ByteWriter().Bytes(stream.Attributes.AsSpan(0, 2)).Zeros(3));
        foreach (var stream in audio)
            WriteStream(streams, stream, new ByteWriter().Bytes(stream.Attributes.AsSpan(0, 5)));
        foreach (var stream in graphics)
            WriteStream(streams, stream, new ByteWriter().Bytes(stream.Attributes.AsSpan(0, 4)).U8(0));

        return new ByteWriter()
            .Ascii(item.ClipName).Ascii("M2TS")
            .U16(1).U8(0)                          // not joined seamlessly to the previous item
            .U32(clip.StartTime).U32(clip.EndTime)
            .Zeros(8).U8(0)                        // all user operations allowed
            .U8(item.HoldAtEnd ? 2 : 0).U16(0)
            .Sized16(streams);
    }

    private static void WriteStream(ByteWriter writer, ClipStream stream, ByteWriter attributes) =>
        writer.Sized8(new ByteWriter().U8(1).U16(stream.Pid).Zeros(6)).Sized8(attributes);

    public static byte[] WriteMovieObjects(IReadOnlyList<IReadOnlyList<HdmvCommand>> objects)
    {
        var content = new ByteWriter().U32(0).U16(objects.Count);
        foreach (var commands in objects)
        {
            content.U16(0x8000).U16(commands.Count);
            foreach (var command in commands)
                command.WriteTo(content);
        }
        return new ByteWriter().Ascii("MOBJ0200").Zeros(HeaderSize - 8).Sized32(content).ToArray();
    }

    /// <summary>Writes index.bdmv, which says what runs when the disc starts, on Top Menu, and per title.</summary>
    public static byte[] WriteIndex(int firstPlayObject, int topMenuObject, IReadOnlyList<int> titleObjects)
    {
        var index = new ByteWriter();
        WriteEntry(firstPlayObject, 0x4000);
        WriteEntry(topMenuObject, 0x4000);
        index.U16(titleObjects.Count);
        foreach (var title in titleObjects)
            WriteEntry(title, 0);

        var result = new ByteWriter().Ascii("INDX0200").Zeros(HeaderSize - 8).Sized32(new ByteWriter().Zeros(34));
        return result.PatchU32(8, (uint)result.Length).Sized32(index).ToArray();

        // Playback type 1 marks an interactive (menu) title, 0 a movie.
        void WriteEntry(int movieObject, int playbackType) =>
            index.U32(0x40000000).U16(playbackType).U16(movieObject).U32(0);
    }
}
