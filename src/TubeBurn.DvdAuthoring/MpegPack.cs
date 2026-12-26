namespace TubeBurn.DvdAuthoring;

/// <summary>Helpers for reading 2048-byte MPEG program stream packs.</summary>
internal static class MpegPack
{
    public const int Size = 2048;
    public const byte PrivateStream1 = 0xBD;
    public const byte PrivateStream2 = 0xBF;
    public const byte Video = 0xE0;

    public readonly record struct Pes(byte StreamId, int IdOffset, long? Pts, int PayloadStart, int PayloadEnd);

    public static bool IsPack(ReadOnlySpan<byte> pack) =>
        pack.Length >= 14 && pack[0] == 0 && pack[1] == 0 && pack[2] == 1 && pack[3] == 0xBA;

    /// <summary>
    /// Reads the PES packet at <paramref name="position"/> and advances past it. Only packet headers are
    /// examined, so byte patterns inside audio or video payloads are never mistaken for headers.
    /// </summary>
    public static bool TryReadPes(ReadOnlySpan<byte> pack, ref int position, out Pes pes)
    {
        pes = default;
        if (position + 6 > pack.Length || pack[position] != 0 || pack[position + 1] != 0 || pack[position + 2] != 1)
            return false;

        var id = pack[position + 3];
        if (id < 0xBB) // program end code or an elementary stream code: no PES length follows
            return false;

        var start = position;
        var end = Math.Min(start + 6 + ((pack[start + 4] << 8) | pack[start + 5]), pack.Length);
        position = end;

        var payload = start + 6;
        long? pts = null;
        if (id is PrivateStream1 or (>= 0xC0 and <= 0xEF) && start + 9 <= end)
        {
            payload = Math.Min(start + 9 + pack[start + 8], end);
            if ((pack[start + 7] & 0x80) != 0 && start + 14 <= end)
                pts = ReadPts(pack[(start + 9)..]);
        }

        pes = new Pes(id, start + 3, pts, payload, end);
        return true;
    }

    public static int FirstPes(ReadOnlySpan<byte> pack) => 14 + (pack[13] & 7);

    private static long ReadPts(ReadOnlySpan<byte> b) =>
        ((long)(b[0] >> 1 & 7) << 30) | ((long)b[1] << 22) | ((long)(b[2] >> 1) << 15) | ((long)b[3] << 7) | (long)(b[4] >> 1);

    /// <summary>Reads the 33-bit SCR base (90 kHz) from the 5 bytes after the pack start code.</summary>
    public static long ReadScr(ReadOnlySpan<byte> b) =>
        ((long)(b[0] & 0x38) << 27) | ((long)(b[0] & 0x03) << 28) | ((long)b[1] << 20)
        | ((long)(b[2] & 0xF8) << 12) | ((long)(b[2] & 0x03) << 13) | ((long)b[3] << 5) | ((long)(b[4] & 0xF8) >> 3);

    /// <summary>Writes the 33-bit SCR base, with a zero 27 MHz extension, as the 6-byte pack header field.</summary>
    public static void WriteScr(Span<byte> b, long scr)
    {
        b[0] = (byte)(((scr >> 27) & 0x38) | ((scr >> 28) & 0x03) | 0x44);
        b[1] = (byte)(scr >> 20);
        b[2] = (byte)(((scr >> 12) & 0xF8) | ((scr >> 13) & 0x03) | 0x04);
        b[3] = (byte)(scr >> 5);
        b[4] = (byte)(((scr << 3) & 0xF8) | 0x04);
        b[5] = 0x01;
    }
}

/// <summary>
/// Follows the MPEG-2 pictures in one VOBU: how many there are, when the first is shown, and the
/// sectors in which its first three reference (I/P) pictures end.
/// </summary>
internal sealed class PictureTracker
{
    private static ReadOnlySpan<byte> PictureStart => [0, 0, 1, 0];

    private readonly byte[] _scratch = new byte[MpegPack.Size + 5];
    private int _carry;
    private int _lastVideoSector;
    private bool _referenceOpen;

    public long? FirstPts { get; private set; }
    public int PictureCount { get; private set; }
    public List<int> ReferenceEnds { get; } = [];

    public void Add(ReadOnlySpan<byte> payload, long? pts, int sector)
    {
        if (pts is { } value && (FirstPts is null || value < FirstPts))
            FirstPts = value;

        // Keep the last 5 bytes so a picture header split across two packs is still found.
        payload.CopyTo(_scratch.AsSpan(_carry));
        var length = _carry + payload.Length;
        var offset = 0;
        while (offset + 6 <= length)
        {
            var hit = _scratch.AsSpan(offset, length - 2 - offset).IndexOf(PictureStart);
            if (hit < 0)
                break;

            offset += hit;
            PictureCount++;
            Close(offset > _carry ? sector : _lastVideoSector);
            _referenceOpen = (_scratch[offset + 5] >> 3 & 7) is 1 or 2;
            offset += 4;
        }

        var keep = Math.Min(length, 5);
        _scratch.AsSpan(length - keep, keep).CopyTo(_scratch);
        _carry = keep;
        _lastVideoSector = sector;
    }

    public void Finish() => Close(_lastVideoSector);

    private void Close(int endSector)
    {
        if (_referenceOpen && ReferenceEnds.Count < 3)
            ReferenceEnds.Add(endSector);
        _referenceOpen = false;
    }
}
