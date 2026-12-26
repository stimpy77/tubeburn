using System.Buffers.Binary;
using TubeBurn.Domain;

namespace TubeBurn.DvdAuthoring;

/// <summary>
/// Builds a complete DVD menu VOB from a background MPEG-2 PS, subpicture SPU packet,
/// and button definitions. Menu VOBs are simpler than title VOBs — typically 1 VOBU
/// with a still frame and button highlight data in the PCI.
/// </summary>
public static class MenuVobBuilder
{
    private const int SectorSize = 2048;
    private const byte MPID_PACK = 0xBA;
    private const byte MPID_SYSTEM = 0xBB;
    private const byte MPID_PRIVATE1 = 0xBD;
    private const byte MPID_PRIVATE2 = 0xBF;

    /// <summary>
    /// Builds a menu VOB from background video and subpicture data.
    /// </summary>
    /// <param name="backgroundMpegPath">Path to ffmpeg-generated background MPEG-PS.</param>
    /// <param name="spuPacket">Encoded SPU subpicture packet.</param>
    /// <param name="buttons">Button definitions with coordinates, navigation, and commands.</param>
    /// <param name="standard">Video standard (NTSC/PAL).</param>
    /// <param name="outputVobPath">Output VOB file path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Total file size in bytes.</returns>
    public static async Task<long> BuildAsync(
        string backgroundMpegPath,
        byte[] spuPacket,
        IReadOnlyList<MenuButton> buttons,
        VideoStandard standard,
        string outputVobPath,
        CancellationToken cancellationToken,
        int navPackLbn = 0,
        int cellId = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backgroundMpegPath);
        ArgumentNullException.ThrowIfNull(spuPacket);
        ArgumentNullException.ThrowIfNull(buttons);

        var codec = new DvdCommandCodec();

        // Read background MPEG-PS, extract video data (skip source NAV packs).
        var videoData = await ExtractVideoDataAsync(backgroundMpegPath, cancellationToken);

        // The SPU and NAV timestamps must match the video's first frame.
        var pictures = ReadPictures(videoData);
        var videoPts = pictures.FirstPts ?? 0;
        var videoEndPts = videoPts + (long)Math.Max(pictures.PictureCount, 1) * DvdTime.TicksPerFrame(standard);

        // Build output
        await using var output = new FileStream(outputVobPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        long totalWritten = 0;

        // The subpicture goes ahead of the video so it has arrived by the time it is shown.
        var videoSectors = CeilDiv(videoData.Length, SectorSize);
        var spuPacks = BuildSubpicturePacks(spuPacket, videoPts);
        var spuSectors = spuPacks.Length / SectorSize;

        var vobu = new byte[(1 + spuSectors + videoSectors) * SectorSize];
        BuildMenuNavPack(vobu.AsSpan(0, SectorSize), buttons, standard, spuSectors + videoSectors, codec,
            navPackLbn, (uint)videoPts, (uint)videoEndPts, cellId,
            pictures.ReferenceEnds.Select(sector => sector + 1 + spuSectors).ToList());
        spuPacks.CopyTo(vobu, SectorSize);
        videoData.CopyTo(vobu, (1 + spuSectors) * SectorSize);
        MakeClockIncrease(vobu);

        await output.WriteAsync(vobu, cancellationToken);
        totalWritten += vobu.Length;

        return totalWritten;
    }

    /// <summary>
    /// Extracts video elementary stream data from an MPEG-PS file,
    /// skipping any existing NAV packs.
    /// </summary>
    private static async Task<byte[]> ExtractVideoDataAsync(string mpegPath, CancellationToken cancellationToken)
    {
        var source = await File.ReadAllBytesAsync(mpegPath, cancellationToken);
        using var result = new MemoryStream();

        var offset = 0;
        while (offset + SectorSize <= source.Length)
        {
            // Check if this sector is a NAV pack
            if (IsNavPack(source, offset))
            {
                offset += SectorSize;
                continue;
            }

            // Copy non-NAV sectors
            result.Write(source, offset, Math.Min(SectorSize, source.Length - offset));
            offset += SectorSize;
        }

        // Copy any remaining bytes
        if (offset < source.Length)
            result.Write(source, offset, source.Length - offset);

        return result.ToArray();
    }

    private static bool IsNavPack(byte[] buf, int offset)
    {
        if (offset + SectorSize > buf.Length)
            return false;

        return buf[offset] == 0x00 && buf[offset + 1] == 0x00 &&
               buf[offset + 2] == 0x01 && buf[offset + 3] == MPID_PACK &&
               offset + 17 < buf.Length &&
               buf[offset + 14] == 0x00 && buf[offset + 15] == 0x00 &&
               buf[offset + 16] == 0x01 && buf[offset + 17] == MPID_SYSTEM &&
               offset + 41 < buf.Length &&
               buf[offset + 38] == 0x00 && buf[offset + 39] == 0x00 &&
               buf[offset + 40] == 0x01 && buf[offset + 41] == MPID_PRIVATE2 &&
               offset + 1027 < buf.Length &&
               buf[offset + 1024] == 0x00 && buf[offset + 1025] == 0x00 &&
               buf[offset + 1026] == 0x01 && buf[offset + 1027] == MPID_PRIVATE2;
    }

    private static PictureTracker ReadPictures(byte[] videoData)
    {
        var pictures = new PictureTracker();
        for (var sector = 0; (sector + 1) * SectorSize <= videoData.Length; sector++)
        {
            var pack = videoData.AsSpan(sector * SectorSize, SectorSize);
            if (!MpegPack.IsPack(pack))
                continue;

            var position = MpegPack.FirstPes(pack);
            while (MpegPack.TryReadPes(pack, ref position, out var pes))
            {
                if (pes.StreamId == MpegPack.Video)
                    pictures.Add(pack[pes.PayloadStart..pes.PayloadEnd], pes.Pts, sector);
            }
        }
        pictures.Finish();
        return pictures;
    }

    /// <summary>
    /// Delays pack clock values where needed so they always increase, leaving time for the
    /// NAV and subpicture packs placed ahead of the video.
    /// </summary>
    private static void MakeClockIncrease(Span<byte> vobu)
    {
        const long packDuration = 147; // one 2048-byte pack at 10.08 Mbps, in 90 kHz ticks
        long next = 0;
        for (var offset = 0; offset < vobu.Length; offset += SectorSize)
        {
            var pack = vobu.Slice(offset, SectorSize);
            if (!MpegPack.IsPack(pack))
                continue;
            var scr = MpegPack.ReadScr(pack[4..]);
            if (scr < next)
            {
                scr = next;
                MpegPack.WriteScr(pack[4..], scr);
            }
            next = scr + packDuration;
        }
    }

    private static void BuildMenuNavPack(
        Span<byte> buf, IReadOnlyList<MenuButton> buttons,
        VideoStandard standard, int totalDataSectors,
        DvdCommandCodec codec, int navPackLbn, uint videoPts, uint videoEndPts, int cellId,
        IReadOnlyList<int> referenceEnds)
    {
        buf.Clear();

        DvdVobMuxer.WriteNavHeaders(buf, 0);

        // PCI packet (at 0x26)
        buf[0x26] = 0x00; buf[0x27] = 0x00; buf[0x28] = 0x01; buf[0x29] = MPID_PRIVATE2;
        Write16(buf, 0x2A, 0x03D4);
        buf[0x2C] = 0x00; // substream_id = 0 (PCI)

        // PCI_GI
        Write32(buf, 0x2D, (uint)navPackLbn); // nv_pck_lbn = absolute disc sector
        Write32(buf, 0x39, videoPts); // vobu_s_ptm
        Write32(buf, 0x3D, videoEndPts); // vobu_e_ptm
        DvdTime.WriteBcd(buf[0x45..], 0, standard); // e_eltm

        // HLI (Highlight Information)
        // PCI data starts at 0x2D. HLI_GI starts at PCI + 0x60 = 0x8D.
        buf[0x8D] = 0x00; // hli_ss high byte
        buf[0x8E] = 0x01; // hli_ss low byte: 01 = button info present

        Write32(buf, 0x8F, videoPts); // hli_s_ptm: highlights start with the picture

        // HLI end times: 0xFFFFFFFF = no end (infinite still menu)
        Write32(buf, 0x93, 0xFFFFFFFF); // hli_e_ptm
        Write32(buf, 0x97, 0xFFFFFFFF); // btn_sl_e_ptm

        // HL_GI: button group and count fields.
        // Layout matches dvdauthor dvdvob.c — raw byte values, not bit-packed.
        // 0x9B-0x9C: btngr_ns + display type (write2 in dvdauthor)
        // 0x9E: btn_ns (number of buttons, raw byte)
        // 0x9F: nsl_btn_ns (number of numerically-selectable buttons, raw byte)
        var btnCount = Math.Min(buttons.Count, 36);
        // One button group, used for all three ways a player shows 16:9 menus:
        // widescreen (1), letterbox (2) and pan-scan (4).
        buf[0x9B] = 0x17;
        buf[0x9C] = 0x00;                                      // btngr1_dsp_ty (dvdauthor adds per subpicture stream)
        buf[0x9E] = (byte)btnCount;                             // btn_ns
        buf[0x9F] = (byte)btnCount;                             // nsl_btn_ns

        // BTN_COLI: button color info at 0xA3 (24 bytes = 3 groups × 8 bytes)
        // Each group: [SL_COLI:4][AC_COLI:4] (selection + action palette)
        // Each uint32 format: [color3:4][color2:4][color1:4][color0:4][alpha3:4][alpha2:4][alpha1:4][alpha0:4]
        // SPU pixel values: 0 = background (inside button), 1 = border outline
        // CLUT entries: 0 = black, 1 = white
        // Normal display: all transparent (SPU alpha = [0,0,0,0])
        // Selected: pixel 0 = transparent, pixel 1 = white border (no fill)
        // Action: pixel 0 = transparent, pixel 1 = white border
        var coliBase = 0xA3;
        // Group 0 (btn_coln=1): selection — white border + subtle white fill highlight
        // color0=1 (white fill), color1=1 (white border), alpha0=2 (~15% fill), alpha1=F (opaque border)
        Write32(buf, coliBase, 0x001100F2);      // SL: white border + ~15% white fill
        Write32(buf, coliBase + 4, 0x001100F3);   // AC: white border + ~20% white fill (press flash)
        // Groups 1-2 (unused but fill with same values for safety)
        Write32(buf, coliBase + 8, 0x001100F2);
        Write32(buf, coliBase + 12, 0x001100F3);
        Write32(buf, coliBase + 16, 0x001100F2);
        Write32(buf, coliBase + 20, 0x001100F3);

        // BTNI entries at 0xBB (18 bytes each)
        // Layout per dvdauthor dvdvob.c (confirmed against DVD spec):
        // [0]:    btn_coln(2 bits) | x1_hi(6 bits)
        // [1]:    x1_lo(4 bits) | x2_hi(4 bits)
        // [2]:    x2_lo(8 bits)
        // [3]:    auto_action(2 bits) | y1_hi(6 bits)
        // [4]:    y1_lo(4 bits) | y2_hi(4 bits)
        // [5]:    y2_lo(8 bits)
        // [6]:    up button number (8 bits, 1-based)
        // [7]:    down button number (8 bits, 1-based)
        // [8]:    left button number (8 bits, 1-based)
        // [9]:    right button number (8 bits, 1-based)
        // [10-17]: 8-byte VM command
        var btniBase = 0xBB;
        for (var i = 0; i < buttons.Count && i < 36; i++)
        {
            var button = buttons[i];
            var entry = buf.Slice(btniBase + i * 18, 18);

            // Apply PAR compensation to match SkiaMenuRenderer's pre-squeezed visual layout.
            var parScale = MenuButtonHighlightRenderer.HorizontalScale(standard);
            var parOffset = 720f * (1f - parScale) / 2f;

            var x1 = Math.Max(0, (int)(parOffset + button.X * parScale));
            var x2 = Math.Min(719, (int)(parOffset + (button.X + button.Width) * parScale) - 1);
            var y1 = Math.Max(0, button.Y);
            var y2 = Math.Min(standard == VideoStandard.Ntsc ? 479 : 575, button.Y + button.Height - 1);

            // btn_coln = 1 (use color entry 1), packed with x1 high bits
            entry[0] = (byte)((1 * 64) | (x1 >> 4));
            entry[1] = (byte)((x1 << 4) | (x2 >> 8));
            entry[2] = (byte)(x2 & 0xFF);
            // auto_action = 0, packed with y1 high bits
            entry[3] = (byte)(y1 >> 4);
            entry[4] = (byte)((y1 << 4) | (y2 >> 8));
            entry[5] = (byte)(y2 & 0xFF);

            // Navigation: up/down/left/right button numbers (1-based, raw bytes).
            // Matches dvdauthor dvdvob.c: boffs[6..9] = findbutton() return value.
            var nav = button.Navigation;
            entry[6] = (byte)nav.Up;
            entry[7] = (byte)nav.Down;
            entry[8] = (byte)nav.Left;
            entry[9] = (byte)nav.Right;

            // 8-byte VM command
            var cmd = MapButtonCommand(button.ActivateCommand, codec);
            cmd.AsSpan().CopyTo(entry[10..]);
        }

        // DSI packet (at 0x400)
        buf[0x400] = 0x00; buf[0x401] = 0x00; buf[0x402] = 0x01; buf[0x403] = MPID_PRIVATE2;
        Write16(buf, 0x404, 0x03FA);
        buf[0x406] = 0x01; // substream_id = 1 (DSI)

        Write32(buf, 0x407, 0); // dsi_s_scr
        Write32(buf, 0x40B, (uint)navPackLbn); // dsi_lbn = same as nv_pck_lbn

        Write32(buf, 0x40F, (uint)totalDataSectors); // vobu_ea
        for (var r = 0; r < 3; r++) // where the first three reference frames end
        {
            var end = referenceEnds.Count > 0 ? referenceEnds[Math.Min(r, referenceEnds.Count - 1)] : totalDataSectors;
            Write32(buf, 0x413 + r * 4, (uint)end);
        }

        Write16(buf, 0x41F, 1); // vobu_vob_idn
        buf[0x422] = (byte)cellId; // vobu_c_idn

        DvdTime.WriteBcd(buf[0x423..], 0, standard); // c_eltm
        Write32(buf, 0x433, videoPts); // vob_v_s_ptm
        Write32(buf, 0x437, videoEndPts); // vob_v_e_ptm

        // Single-VOBU cell: nothing to skip to in either direction.
        for (var offset = 0x4F1; offset <= 0x595; offset += 4)
            Write32(buf, offset, 0x3FFFFFFF);
        Write32(buf, 0x4F1, 0xBFFFFFFF); // next VOBU with video
        Write32(buf, 0x595, 0xBFFFFFFF); // previous VOBU with video

        Write16(buf, 0x599, 0x3FFF); // no audio
        Write32(buf, 0x5A9, 0x7FFFFFFF); // subpicture is in this VOBU
    }

    private static byte[] MapButtonCommand(DvdButtonCommand command, DvdCommandCodec codec)
    {
        DvdCommand dvdCmd = command.Kind switch
        {
            DvdButtonCommandKind.JumpVtsTt => new JumpVtsTtCommand((byte)command.Target),
            DvdButtonCommandKind.JumpVtsPtt => new JumpVtsPttCommand(1, (ushort)command.Target),
            DvdButtonCommandKind.JumpSsVtsm => new JumpSsVtsmCommand((byte)command.Target),
            DvdButtonCommandKind.JumpSsVmgm => new JumpSsVmgmCommand(),
            DvdButtonCommandKind.CallSsVmgm => new CallSsVmgmCommand((byte)command.Target),
            DvdButtonCommandKind.LinkPgcn => new LinkPgcnCommand((ushort)command.Target),
            _ => new ExitCommand(),
        };
        return codec.Encode(dvdCmd);
    }

    /// <summary>
    /// Splits the subpicture data into 2048-byte packs. A DVD reads whole sectors, so each one must
    /// be a complete pack. Only the first carries a PTS; the last is filled up with padding.
    /// </summary>
    internal static byte[] BuildSubpicturePacks(byte[] spuPacket, long pts = 0)
    {
        const int fixedSize = 14 + 9 + 1; // pack header, PES header, substream ID
        const int ptsSize = 5;
        const int packetHeader = 6; // start code and length; also the smallest padding packet

        var output = new MemoryStream();
        var position = 0;
        while (position == 0 || position < spuPacket.Length)
        {
            var pack = new byte[SectorSize];
            var headerData = position == 0 ? ptsSize : 0;
            var room = SectorSize - fixedSize - headerData;
            var count = Math.Min(room, spuPacket.Length - position);
            var unused = room - count;

            // Too small a gap for a padding packet: use stuffing bytes in the PES header.
            var stuffing = unused <= packetHeader ? unused : 0;
            var padding = unused - stuffing;

            pack[2] = 0x01; pack[3] = MPID_PACK;
            MpegPack.WriteScr(pack.AsSpan(4), 0); // corrected by MakeClockIncrease
            pack[10] = 0x01; pack[11] = 0x89; pack[12] = 0xC3;
            pack[13] = 0xF8;

            // PES header for private_stream_1
            var pes = pack.AsSpan(14);
            pes[2] = 0x01; pes[3] = MPID_PRIVATE1;
            Write16(pes, 4, (ushort)(3 + headerData + stuffing + 1 + count));
            pes[6] = 0x81; // MPEG-2 PES, original
            pes[7] = position == 0 ? (byte)0x80 : (byte)0x00; // PTS present
            pes[8] = (byte)(headerData + stuffing);
            if (position == 0)
            {
                // Format: '0010' PTS[32:30] '1' PTS[29:15] '1' PTS[14:0] '1'
                pes[9] = (byte)(0x21 | ((pts >> 29) & 0x0E));
                pes[10] = (byte)(pts >> 22);
                pes[11] = (byte)(0x01 | ((pts >> 14) & 0xFE));
                pes[12] = (byte)(pts >> 7);
                pes[13] = (byte)(0x01 | ((pts << 1) & 0xFE));
            }
            pes.Slice(9 + headerData, stuffing).Fill(0xFF);

            var payload = 9 + headerData + stuffing;
            pes[payload] = 0x20; // substream ID: first subpicture stream
            spuPacket.AsSpan(position, count).CopyTo(pes[(payload + 1)..]);

            if (padding > 0)
            {
                var pad = pack.AsSpan(SectorSize - padding);
                pad[0] = 0x00; pad[1] = 0x00; pad[2] = 0x01; pad[3] = 0xBE; // padding_stream
                Write16(pad, 4, (ushort)(padding - packetHeader));
                pad[packetHeader..].Fill(0xFF);
            }

            output.Write(pack);
            position += count;
            if (count == 0)
                break;
        }

        return output.ToArray();
    }

    private static void Write16(Span<byte> buf, int off, ushort val)
        => BinaryPrimitives.WriteUInt16BigEndian(buf[off..], val);

    private static void Write32(Span<byte> buf, int off, uint val)
        => BinaryPrimitives.WriteUInt32BigEndian(buf[off..], val);

    private static int CeilDiv(long a, long b) => (int)((a + b - 1) / b);
}
