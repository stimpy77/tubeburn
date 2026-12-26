using System.Buffers.Binary;
using TubeBurn.Domain;

namespace TubeBurn.DvdAuthoring;

/// <summary>
/// Result of muxing a transcoded MPEG-PS file into a DVD-Video VOB with NAV packs.
/// </summary>
public sealed record VobMuxResult(
    long FileSizeBytes,
    int VobuCount,
    IReadOnlyList<int> VobuSectorOffsets,
    long DurationPts)
{
    /// <summary>Presentation time of each VOBU relative to the first (90 kHz), for the seek time map.</summary>
    public IReadOnlyList<long> VobuStartPts { get; init; } = [];
}

/// <summary>
/// Muxes transcoded MPEG-PS files into DVD-Video VOBs by injecting NAV packs
/// (PCI/DSI) at VOBU boundaries. Based on dvdauthor's dvdvob.c.
/// Uses a two-pass streaming approach to handle multi-GB files without
/// loading them entirely into memory.
/// </summary>
public static class DvdVobMuxer
{
    private const int SectorSize = 2048;

    // MPEG stream IDs
    private const byte MPID_PACK = 0xBA;
    private const byte MPID_SYSTEM = 0xBB;
    private const byte MPID_PRIVATE2 = 0xBF;

    // Pack header + system header at the front of a NAV pack.
    private const int NavHeaderSize = 0x26;

    // Forward/backward skip timeline in half-seconds (dvdauthor convention).
    private static readonly int[] Timeline =
        [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 20, 60, 120, 240];

    /// <summary>
    /// Reads an MPEG-PS file (from ffmpeg -target dvd), injects NAV packs,
    /// and writes a proper DVD-Video VOB file.
    /// Pass 1: stream-scan for VOBU boundaries.
    /// Pass 2: stream-write output with NAV packs injected.
    /// </summary>
    /// <param name="startSector">
    /// Sector offset of this VOB within the concatenated VTS VOB space.
    /// VTS_01_1.VOB starts at 0; VTS_01_2.VOB starts at (size of VOB 1) / 2048, etc.
    /// NAV pack LBN fields must reflect the global position, not per-file.
    /// </param>
    public static async Task<VobMuxResult> MuxAsync(
        string sourceMpegPath,
        string outputVobPath,
        int vobId,
        int cellId,
        VideoStandard standard,
        CancellationToken cancellationToken,
        int startSector = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceMpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputVobPath);

        // Pass 1: Scan for VOBU boundaries by detecting source NAV packs.
        var (vobus, audio) = await ScanVobusAsync(sourceMpegPath, standard, cancellationToken);
        if (vobus.Count == 0)
        {
            // Fallback: treat entire file as one VOBU (non-DVD source).
            var fileLength = new FileInfo(sourceMpegPath).Length;
            var scr = await ReadScrFromFileAsync(sourceMpegPath, 4, cancellationToken);
            vobus.Add(new VobuScan(0, fileLength, scr, scr, scr + DvdTime.TicksPerFrame(standard), true));
        }

        // Calculate output sector layout.  Offsets are global (startSector-based)
        // so that NAV pack LBN fields are correct in the concatenated VOB space.
        var vobuSectorOffsets = new List<int>();
        var outputSector = startSector;
        for (var i = 0; i < vobus.Count; i++)
        {
            vobuSectorOffsets.Add(outputSector);
            var dataBytes = vobus[i].EndOffset - vobus[i].StartOffset;
            var dataSectors = CeilDiv(dataBytes, SectorSize);
            outputSector += 1 + dataSectors; // 1 NAV sector + data sectors
        }

        // Pass 2: Stream-write the output VOB.
        long totalBytesWritten = 0;

        await using var sourceStream = new FileStream(sourceMpegPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var outputStream = new FileStream(outputVobPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var navBuf = new byte[SectorSize];
        var copyBuf = new byte[81920];

        for (var i = 0; i < vobus.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var vobu = vobus[i];
            var dataBytes = vobu.EndOffset - vobu.StartOffset;

            // Build and write NAV pack.
            Array.Clear(navBuf);
            if (vobu.HasSourceNav)
            {
                // Keep the source's own pack and system headers (dvdauthor: FixVobus).
                sourceStream.Position = vobu.StartOffset - SectorSize;
                await sourceStream.ReadExactlyAsync(navBuf.AsMemory(0, NavHeaderSize), cancellationToken);
            }
            BuildNavPack(navBuf, vobu, vobus, i, vobuSectorOffsets, audio, vobId, cellId, standard);
            await outputStream.WriteAsync(navBuf, cancellationToken);
            totalBytesWritten += SectorSize;

            // Copy source data for this VOBU from source stream.
            // Read whole sectors so each one can be checked for stray source NAV packets.
            sourceStream.Position = vobu.StartOffset;
            var remaining = dataBytes;
            const int sectorAlignedChunk = SectorSize * 40; // 80KB, sector-aligned
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(remaining, sectorAlignedChunk);
                var bytesRead = await sourceStream.ReadAtLeastAsync(
                    copyBuf.AsMemory(0, toRead), toRead, throwOnEndOfStream: false, cancellationToken);
                if (bytesRead == 0) break;
                NeutralizePrivateStream2(copyBuf.AsSpan(0, bytesRead));
                await outputStream.WriteAsync(copyBuf.AsMemory(0, bytesRead), cancellationToken);
                remaining -= bytesRead;
                totalBytesWritten += bytesRead;
            }

            // Pad final sector to sector boundary.
            var dataSectors = CeilDiv(dataBytes, SectorSize);
            var paddingBytes = (long)dataSectors * SectorSize - dataBytes;
            if (paddingBytes > 0)
            {
                Array.Clear(copyBuf, 0, (int)paddingBytes);
                await outputStream.WriteAsync(copyBuf.AsMemory(0, (int)paddingBytes), cancellationToken);
                totalBytesWritten += paddingBytes;
            }
        }

        // Total duration from actual PTS range.
        var durationPts = vobus[^1].EndPts - vobus[0].StartPts;

        return new VobMuxResult(
            totalBytesWritten,
            vobus.Count,
            vobuSectorOffsets,
            durationPts)
        {
            VobuStartPts = vobus.Select(v => v.StartPts - vobus[0].StartPts).ToList(),
        };
    }

    /// <summary>
    /// Scans an MPEG-PS file for VOBU boundaries by detecting source NAV packs,
    /// matching dvdauthor's approach (dvdvob.c:1451-1468).  ffmpeg -target dvd
    /// emits a NAV pack (pack header + system header + two private_stream_2 PES
    /// packets) at every GOP boundary, so these positions are the correct VOBU
    /// boundaries.  The source NAV pack sector is excluded from each VOBU's data
    /// range and replaced by our own NAV pack in the output pass.
    /// </summary>
    private static async Task<(List<VobuScan> Vobus, List<AudioPack> Audio)> ScanVobusAsync(
        string path, VideoStandard standard, CancellationToken cancellationToken)
    {
        var vobus = new List<VobuScan>();
        var audio = new List<AudioPack>();
        PictureTracker? pictures = null;
        long lastAudioEnd = 0;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var fileLength = stream.Length;

        // Read in 1 MB chunks, process in 2048-byte sectors.
        // ffmpeg -target dvd produces sector-aligned 2048-byte packs.
        const int chunkSectors = 512; // 512 × 2048 = 1 MB
        var buf = new byte[chunkSectors * SectorSize];
        long fileOffset = 0;

        while (fileOffset < fileLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytesRead = await stream.ReadAtLeastAsync(buf, buf.Length, throwOnEndOfStream: false, cancellationToken);
            var sectorsInChunk = bytesRead / SectorSize;
            if (sectorsInChunk == 0) break;

            for (var s = 0; s < sectorsInChunk; s++)
            {
                var off = s * SectorSize;
                var absolute = fileOffset + off;

                if (IsNavPack(buf, off))
                {
                    CloseVobu(absolute);
                    pictures = new PictureTracker();
                    var scr = MpegPack.ReadScr(buf.AsSpan(off + 4, 5));

                    // Source data starts after the NAV pack sector.
                    vobus.Add(new VobuScan(absolute + SectorSize, fileLength, scr, scr, scr, false) { HasSourceNav = true });
                }
                else if (pictures is not null)
                {
                    // Sector within the output VOBU; 0 is the NAV pack.
                    var sector = (int)((absolute - vobus[^1].StartOffset) / SectorSize) + 1;
                    ScanPack(buf.AsSpan(off, SectorSize), sector);
                }
            }

            fileOffset += (long)sectorsInChunk * SectorSize;
        }

        CloseVobu(fileLength);

        // A VOBU is presented until the next one starts. The last lasts as long as its pictures.
        for (var i = 0; i < vobus.Count - 1; i++)
        {
            if (vobus[i + 1].StartPts > vobus[i].StartPts)
                vobus[i] = vobus[i] with { EndPts = vobus[i + 1].StartPts };
        }

        // Sound may run on slightly after the last picture.
        if (vobus.Count > 0 && lastAudioEnd > vobus[^1].EndPts)
            vobus[^1] = vobus[^1] with { EndPts = lastAudioEnd };

        return (vobus, audio);

        void ScanPack(ReadOnlySpan<byte> pack, int sector)
        {
            if (!MpegPack.IsPack(pack))
                return;

            var position = MpegPack.FirstPes(pack);
            while (MpegPack.TryReadPes(pack, ref position, out var pes))
            {
                if (pes.StreamId == MpegPack.Video)
                    pictures!.Add(pack[pes.PayloadStart..pes.PayloadEnd], pes.Pts, sector);
                else if (pes.StreamId == MpegPack.PrivateStream1 && pes.Pts is { } pts &&
                         pes.PayloadStart + 1 < pes.PayloadEnd && pack[pes.PayloadStart] == 0x80) // first AC-3 stream
                {
                    audio.Add(new AudioPack(pts, vobus.Count - 1, sector));

                    // The byte after the substream ID counts the 32 ms frames that start in this pack.
                    lastAudioEnd = Math.Max(lastAudioEnd, pts + pack[pes.PayloadStart + 1] * 2880L);
                }
            }
        }

        void CloseVobu(long endOffset)
        {
            if (pictures is null)
                return;

            pictures.Finish();
            var start = pictures.FirstPts ?? vobus[^1].Scr;
            vobus[^1] = vobus[^1] with
            {
                EndOffset = endOffset,
                StartPts = start,
                EndPts = start + (long)Math.Max(pictures.PictureCount, 1) * DvdTime.TicksPerFrame(standard),
                HasVideo = pictures.PictureCount > 0,
                ReferenceEnds = pictures.ReferenceEnds,
            };
        }
    }

    /// <summary>
    /// Detects a NAV pack at the given offset within buf, matching dvdauthor's
    /// detection pattern: pack header + system header + two private_stream_2 PES
    /// packets at fixed offsets within a 2048-byte sector.
    /// </summary>
    private static bool IsNavPack(byte[] buf, int offset)
    {
        if (offset + SectorSize > buf.Length)
            return false;

        // Pack header: 00 00 01 BA
        if (buf[offset] != 0x00 || buf[offset + 1] != 0x00 ||
            buf[offset + 2] != 0x01 || buf[offset + 3] != MPID_PACK)
            return false;

        // System header: 00 00 01 BB at byte 14
        if (buf[offset + 14] != 0x00 || buf[offset + 15] != 0x00 ||
            buf[offset + 16] != 0x01 || buf[offset + 17] != MPID_SYSTEM)
            return false;

        // First private_stream_2 (PCI): 00 00 01 BF at byte 38
        if (buf[offset + 38] != 0x00 || buf[offset + 39] != 0x00 ||
            buf[offset + 40] != 0x01 || buf[offset + 41] != MPID_PRIVATE2)
            return false;

        // Second private_stream_2 (DSI): 00 00 01 BF at byte 1024
        if (buf[offset + 1024] != 0x00 || buf[offset + 1025] != 0x00 ||
            buf[offset + 1026] != 0x01 || buf[offset + 1027] != MPID_PRIVATE2)
            return false;

        return true;
    }

    private static async Task<long> ReadScrFromFileAsync(string path, long offset, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var buf = new byte[5];
        stream.Position = offset;
        var bytesRead = await stream.ReadAsync(buf, cancellationToken);
        return bytesRead >= 5 ? MpegPack.ReadScr(buf) : 0;
    }


    /// <summary>
    /// Builds a 2048-byte NAV pack with PCI and DSI packets.
    /// All offsets are absolute within the 2048-byte sector to match dvdauthor's
    /// FixVobus (dvdvob.c:2259) and avoid off-by-one errors from relative addressing.
    /// </summary>
    private static void BuildNavPack(
        Span<byte> buf,
        VobuScan vobu,
        List<VobuScan> allVobus,
        int vobuIndex,
        List<int> sectorOffsets,
        List<AudioPack> audio,
        int vobId,
        int cellId,
        VideoStandard standard)
    {
        var cellElapsedPts = vobu.StartPts - allVobus[0].StartPts;
        var thisSector = sectorOffsets[vobuIndex];

        if (!vobu.HasSourceNav)
            WriteNavHeaders(buf, vobu.Scr);

        // ── PCI packet (at 0x26) ─────────────────────────────────────
        buf[0x26] = 0x00; buf[0x27] = 0x00; buf[0x28] = 0x01; buf[0x29] = MPID_PRIVATE2;
        Write16(buf, 0x2A, 0x03D4);
        buf[0x2C] = 0x00; // substream_id = 0 (PCI)

        // PCI_GI fields (absolute offsets per DVD spec / dvdauthor FixVobus)
        Write32(buf, 0x2D, (uint)thisSector);            // nv_pck_lbn
        Write32(buf, 0x39, (uint)vobu.StartPts);         // vobu_s_ptm
        Write32(buf, 0x3D, (uint)vobu.EndPts);           // vobu_e_ptm
        DvdTime.WriteBcd(buf[0x45..], cellElapsedPts, standard); // e_eltm (cell elapsed)

        // ── DSI packet (at 0x400) ────────────────────────────────────
        buf[0x400] = 0x00; buf[0x401] = 0x00; buf[0x402] = 0x01; buf[0x403] = MPID_PRIVATE2;
        Write16(buf, 0x404, 0x03FA);
        buf[0x406] = 0x01; // substream_id = 1 (DSI)

        // DSI_GI fields (absolute offsets matching dvdauthor)
        Write32(buf, 0x407, (uint)vobu.Scr);             // dsi_s_scr (SCR base, 90kHz)
        Write32(buf, 0x40B, (uint)thisSector);            // dsi_lbn

        // VOBU end address (relative sector offset from NAV to last sector of this VOBU)
        var dataBytes = vobu.EndOffset - vobu.StartOffset;
        var dataSectors = CeilDiv(dataBytes, SectorSize);
        Write32(buf, 0x40F, (uint)dataSectors);           // vobu_ea

        // End of the first three reference frames, used for fast forward. With fewer than
        // three, the last is repeated; with none, use the whole VOBU.
        for (var r = 0; r < 3; r++)
        {
            var end = vobu.ReferenceEnds.Count > 0
                ? vobu.ReferenceEnds[Math.Min(r, vobu.ReferenceEnds.Count - 1)]
                : dataSectors;
            Write32(buf, 0x413 + r * 4, (uint)end);
        }

        // VOB/Cell IDs
        Write16(buf, 0x41F, (ushort)vobId);               // vobu_vob_idn
        buf[0x422] = (byte)cellId;                         // vobu_c_idn

        // Cell elapsed time (same value as PCI e_eltm)
        DvdTime.WriteBcd(buf[0x423..], cellElapsedPts, standard); // c_eltm

        // VOB-level start/end PTS (first VOBU's start, last VOBU's end)
        Write32(buf, 0x433, (uint)allVobus[0].StartPts);                // vob_v_s_ptm
        Write32(buf, 0x437, (uint)allVobus[^1].EndPts);                 // vob_v_e_ptm

        // ── VOBU_SRI: next/prev VOBU pointers ───────────────────────
        const uint SRI_NONE = 0x3FFFFFFF;
        const uint SRI_NONE_VIDEO = 0xBFFFFFFF;

        // Next VOBU with video (0x4F1)
        var nextVideoIdx = FindNextVideoVobu(allVobus, vobuIndex, forward: true);
        if (nextVideoIdx >= 0)
            Write32(buf, 0x4F1, MakeVobuOffset(sectorOffsets, vobuIndex, nextVideoIdx, allVobus));
        else
            Write32(buf, 0x4F1, SRI_NONE_VIDEO);

        // Next VOBU any (0x541)
        if (vobuIndex < allVobus.Count - 1)
            Write32(buf, 0x541, MakeVobuOffset(sectorOffsets, vobuIndex, vobuIndex + 1, allVobus));
        else
            Write32(buf, 0x541, SRI_NONE);

        // Prev VOBU with video (0x595)
        var prevVideoIdx = FindNextVideoVobu(allVobus, vobuIndex, forward: false);
        if (prevVideoIdx >= 0)
            Write32(buf, 0x595, MakeVobuOffset(sectorOffsets, vobuIndex, prevVideoIdx, allVobus));
        else
            Write32(buf, 0x595, SRI_NONE_VIDEO);

        // Prev VOBU any (0x545)
        if (vobuIndex > 0)
            Write32(buf, 0x545, MakeVobuOffset(sectorOffsets, vobuIndex, vobuIndex - 1, allVobus));
        else
            Write32(buf, 0x545, SRI_NONE);

        // First audio pack to decode with this VOBU, so sound resumes in sync after a jump (0x599).
        Write16(buf, 0x599, FindAudioOffset(audio, vobu, vobuIndex, sectorOffsets));

        // ── Forward/backward skip tables ─────────────────────────────
        FillSkipTables(buf, allVobus, vobuIndex, sectorOffsets);
    }

    /// <summary>
    /// Fills the 19-entry forward and backward time-based skip tables in the DSI.
    /// Times before the first VOBU or after the last have no target.
    /// </summary>
    private static void FillSkipTables(
        Span<byte> buf,
        List<VobuScan> vobus,
        int vobuIndex,
        List<int> sectorOffsets)
    {
        var start = vobus[vobuIndex].StartPts;
        var lastForward = vobuIndex;
        var lastBackward = vobuIndex;

        for (var j = 0; j < Timeline.Length; j++)
        {
            var forward = FindVobuByPts(vobus, start + Timeline[j] * 45000L);
            Write32(buf, 0x53D - j * 4, SkipEntry(forward, j >= 15 && forward > lastForward + 1));
            lastForward = forward;

            var backward = FindVobuByPts(vobus, start - Timeline[j] * 45000L);
            Write32(buf, 0x549 + j * 4, SkipEntry(backward, j >= 15 && backward < lastBackward - 1));
            lastBackward = backward;
        }

        uint SkipEntry(int target, bool skipsVobus) => target >= 0 && target < vobus.Count
            ? MakeVobuOffset(sectorOffsets, vobuIndex, target, vobus, skipsVobus)
            : 0x3FFFFFFF | (skipsVobus ? 0x40000000u : 0u);
    }

    /// <summary>
    /// Signed offset, in sectors, from this NAV pack to the audio pack playing when the VOBU starts
    /// (dvdauthor: findaudsect). Bit 15 means backwards; 0x3FFF means there is no audio.
    /// </summary>
    private static ushort FindAudioOffset(
        List<AudioPack> audio, VobuScan vobu, int vobuIndex, List<int> sectorOffsets)
    {
        const ushort none = 0x3FFF;
        if (audio.Count == 0)
            return none;

        int low = 0, high = audio.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (vobu.StartPts < audio[middle].Pts)
                high = middle - 1;
            else
                low = middle;
        }

        var pack = audio[low];
        if (pack.Pts > vobu.EndPts)
            return none;

        var offset = sectorOffsets[pack.VobuIndex] + pack.Sector - sectorOffsets[vobuIndex];
        if (Math.Abs(offset) > 0x1FFF)
            return 0; // too far to express
        return (ushort)(offset < 0 ? -offset | 0x8000 : offset);
    }

    /// <summary>
    /// Encodes a VOBU sector offset with flag bits matching dvdauthor's getsect().
    /// Bit 31 (0x80000000) = target VOBU has video.
    /// Bit 30 (0x40000000) = skip (caller-specified, used only for time-table entries).
    /// Bits 29-0 = absolute sector delta.
    /// </summary>
    private static uint MakeVobuOffset(
        List<int> sectorOffsets, int fromIndex, int toIndex, List<VobuScan> vobus,
        bool skip = false)
    {
        var delta = (uint)Math.Abs(sectorOffsets[toIndex] - sectorOffsets[fromIndex]);
        if (vobus[toIndex].HasVideo)
            delta |= 0x80000000;
        if (skip)
            delta |= 0x40000000;
        return delta;
    }

    private static int FindNextVideoVobu(List<VobuScan> vobus, int currentIndex, bool forward)
    {
        if (forward)
        {
            for (var i = currentIndex + 1; i < vobus.Count; i++)
                if (vobus[i].HasVideo) return i;
        }
        else
        {
            for (var i = currentIndex - 1; i >= 0; i--)
                if (vobus[i].HasVideo) return i;
        }
        return -1;
    }

    /// <summary>
    /// Finds the VOBU showing at <paramref name="pts"/> (dvdauthor: findvobu).
    /// Returns -1 before the first VOBU and Count at or after the end of the last.
    /// </summary>
    private static int FindVobuByPts(List<VobuScan> vobus, long pts)
    {
        if (pts < vobus[0].StartPts)
            return -1;
        if (pts >= vobus[^1].EndPts)
            return vobus.Count;

        int low = 0, high = vobus.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (pts < vobus[middle].StartPts)
                high = middle - 1;
            else
                low = middle;
        }
        return low;
    }

    /// <summary>Writes the pack header and DVD system header that start every NAV pack.</summary>
    internal static void WriteNavHeaders(Span<byte> buf, long scr)
    {
        buf[0] = 0x00; buf[1] = 0x00; buf[2] = 0x01; buf[3] = MPID_PACK;
        MpegPack.WriteScr(buf[4..], scr);
        buf[10] = 0x01; buf[11] = 0x89; buf[12] = 0xC3; // mux rate 10.08 Mbps
        buf[13] = 0xF8; // no pack stuffing

        ReadOnlySpan<byte> systemHeader =
        [
            0x00, 0x00, 0x01, MPID_SYSTEM, 0x00, 0x12,
            0x80, 0xC4, 0xE1, 0x04, 0xE1, 0x7F, // rate, audio and video bounds
            0xB9, 0xE0, 0xE8, // all video streams
            0xB8, 0xC0, 0x20, // all audio streams
            0xBD, 0xE0, 0x3A, // private stream 1
            0xBF, 0xE0, 0x02, // private stream 2
        ];
        systemHeader.CopyTo(buf[14..]);
    }

    /// <summary>
    /// Turns leftover private_stream_2 packets (source NAV data) into padding so players don't read
    /// them as navigation. Only packet headers are changed: AC-3 audio often contains the same bytes.
    /// </summary>
    private static void NeutralizePrivateStream2(Span<byte> buf)
    {
        for (var offset = 0; offset + SectorSize <= buf.Length; offset += SectorSize)
        {
            var pack = buf.Slice(offset, SectorSize);
            if (!MpegPack.IsPack(pack))
                continue;

            var position = MpegPack.FirstPes(pack);
            while (MpegPack.TryReadPes(pack, ref position, out var pes))
            {
                if (pes.StreamId == MpegPack.PrivateStream2)
                    pack[pes.IdOffset] = 0xBE; // padding_stream
            }
        }
    }

    private static void Write16(Span<byte> buf, int off, ushort val)
        => BinaryPrimitives.WriteUInt16BigEndian(buf[off..], val);

    private static void Write32(Span<byte> buf, int off, uint val)
        => BinaryPrimitives.WriteUInt32BigEndian(buf[off..], val);

    private static int CeilDiv(long a, long b) => (int)((a + b - 1) / b);

    /// <summary>An audio pack with a timestamp, located by VOBU and sector within that VOBU.</summary>
    private readonly record struct AudioPack(long Pts, int VobuIndex, int Sector);

    private sealed record VobuScan(
        long StartOffset,
        long EndOffset,
        long Scr,
        long StartPts,
        long EndPts,
        bool HasVideo)
    {
        /// <summary>True when a source NAV pack sits in the sector before <see cref="StartOffset"/>.</summary>
        public bool HasSourceNav { get; init; }

        /// <summary>Sectors, relative to the NAV pack, where the first three I/P frames end.</summary>
        public IReadOnlyList<int> ReferenceEnds { get; init; } = [];
    }
}
