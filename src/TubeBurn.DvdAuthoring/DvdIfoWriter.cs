using System.Buffers.Binary;
using System.Text;
using TubeBurn.Domain;

namespace TubeBurn.DvdAuthoring;

/// <summary>
/// Generates spec-compliant DVD-Video IFO binary data.
/// All multi-byte integers are big-endian per DVD spec.
/// Based on DVD-Video specification and dvdauthor's dvdifo.c/dvdpgc.c.
/// </summary>
public static class DvdIfoWriter
{
    private const int SectorSize = 2048;
    private const int MinIfoSectors = 16;

    /// <summary>
    /// Generates VIDEO_TS.IFO (Video Manager Information).
    /// </summary>
    /// <param name="titleCount">Total titles across all VTSes.</param>
    /// <param name="standard">Video standard.</param>
    /// <param name="vtsIfoData">First VTS IFO bytes (for attribute copying).</param>
    /// <param name="vtsCount">Number of VTSes (1 per channel).</param>
    /// <param name="titlesPerVts">Title count per VTS (for multi-VTS TT_SRPT).</param>
    /// <param name="menuPages">Channel-select menu pages (null = no VMGM menus).</param>
    /// <param name="menuVobSectors">Sector count of VIDEO_TS.VOB (VMGM menu VOB).</param>
    public static byte[] WriteVmgIfo(
        int titleCount,
        VideoStandard standard,
        IReadOnlyList<byte[]> allVtsIfoData,
        int vtsCount = 1,
        IReadOnlyList<int>? titlesPerVts = null,
        IReadOnlyList<MenuPage>? menuPages = null,
        int menuVobSectors = 0,
        bool hasVtsmMenus = false,
        IReadOnlyList<int>? chaptersPerTitle = null,
        IReadOnlyList<int>? menuPageSectorOffsets = null)
    {
        var hasVmgmMenu = menuPages is not null && menuPages.Count > 0;
        var codec = new DvdCommandCodec();

        // Layout: Sector 0 = VMG MAT (incl. FP_PGC at 0x400),
        //         Sector 1 = TT_SRPT,
        //         Sector 2+ = VMG_VTS_ATRT,
        //         [optional] VMGM_PGCI_UT, VMGM_C_ADT, VMGM_VOBU_ADMAP sectors
        //         padded to MinIfoSectors.
        const int ttSrptSectors = 1;

        // VTS_ATRT: one entry per VTS
        var vtsAtrtSize = 8 + vtsCount * 4 + vtsCount * 0x308;
        var vtsAtrtSectors = CeilDiv(vtsAtrtSize, SectorSize);
        var vtsAtrtSec = 1 + ttSrptSectors;

        // VMGM_PGCI_UT (menu PGC table) — if we have channel-select menu
        var vmgmPgciUtSec = 0;
        var vmgmPgciUtSectors = 0;
        if (hasVmgmMenu)
        {
            vmgmPgciUtSec = vtsAtrtSec + vtsAtrtSectors;
            var pgcCount = menuPages!.Count;
            var menuPgcLen = 0xEC + (8 + 2 * 8) + 2 + 24 + 4; // header + cmd_tbl(1 pre + 1 post) + map + cell_pb + cell_pos
            var srpCount = pgcCount + 1; // +1 for title menu SRP in VMGM
            var pgciUtLen = 8 + 8 + 8 + srpCount * 8 + pgcCount * menuPgcLen; // PGCI_UT hdr + LU desc + LU data hdr + SRPs + PGCs
            vmgmPgciUtSectors = CeilDiv(pgciUtLen, SectorSize);
        }

        var vmgmCAdtSec = vtsAtrtSec + vtsAtrtSectors + vmgmPgciUtSectors;
        var vmgmVobuAdSec = vmgmCAdtSec + (hasVmgmMenu ? MenuCellTableSectors(menuPages!.Count) : 0);
        var minSectors = vmgmVobuAdSec + (hasVmgmMenu ? MenuVobuMapSectors(menuPages!.Count) : 0);
        var ifoSectors = Math.Max(minSectors, MinIfoSectors);
        var buffer = new byte[ifoSectors * SectorSize];

        // ── Sector 0: VMG MAT ──────────────────────────────────────
        var mat = buffer.AsSpan(0, SectorSize);

        Encoding.ASCII.GetBytes("DVDVIDEO-VMG").CopyTo(mat);
        Write32(mat, 0x0C, (uint)(ifoSectors * 2 + menuVobSectors - 1)); // vmg_last_sector (IFO+VOB+BUP)
        Write32(mat, 0x1C, (uint)(ifoSectors - 1));        // vmgi_last_sector
        mat[0x21] = 0x11;                                   // spec version 1.1
        Write16(mat, 0x26, 1);                               // nr_of_volumes
        Write16(mat, 0x28, 1);                               // this_volume_nr
        mat[0x2A] = 1;                                       // disc_side
        mat[0x22] = 0x00;                                       // VMG category
        mat[0x23] = 0xFE;                                       // region mask: region 1 (USA)
        Write16(mat, 0x3E, (ushort)vtsCount);                // nr_of_title_sets
        Encoding.ASCII.GetBytes("TUBEBURN").CopyTo(mat[0x40..]);
        Write32(mat, 0x80, 0x7FF);                           // vmgi_last_byte
        Write32(mat, 0x84, 0x400);                           // FP_PGC byte offset
        Write32(mat, 0xC4, 1);                               // tt_srpt sector
        Write32(mat, 0xD0, (uint)vtsAtrtSec);               // vmg_vts_atrt sector

        if (hasVmgmMenu)
        {
            Write32(mat, 0xC8, (uint)vmgmPgciUtSec);       // vmgm_pgci_ut sector
            Write32(mat, 0xD8, (uint)vmgmCAdtSec);         // vmgm_c_adt sector
            Write32(mat, 0xDC, (uint)vmgmVobuAdSec);       // vmgm_vobu_admap sector

            // VMGM video attributes at 0x100
            WriteVideoAttr(mat[0x100..], standard);

            // VMGM subpicture stream count + attributes
            // 0x154: nr_of_vmgm_subp_streams (uint16 big-endian, 0 or 1)
            Write16(mat, 0x154, 0x0001);                    // 1 subpicture stream
            // 0x156-0x15B: subpicture stream attributes (6 bytes)
            mat[0x156] = 0x01;                               // coding mode + type

            // VMGM menu VOB start sector
            if (menuVobSectors > 0)
                Write32(mat, 0xC0, (uint)ifoSectors);       // vmgm_vobs start sector
        }

        // ── FP_PGC at byte 0x400 within sector 0 ──────────────────
        var fp = mat[0x400..];
        fp[0x07] = standard == VideoStandard.Ntsc ? (byte)0xC0 : (byte)0x40;
        Write16(fp, 0xE4, 0xEC);                             // cmd_tbl offset
        var cmd = fp[0xEC..];
        Write16(cmd, 0, 1);                                  // nr_of_pre
        Write16(cmd, 6, 7 + 8);                              // end_address

        if (hasVmgmMenu && vtsCount > 1)
        {
            // Multi-channel: JumpSS VMGM title menu
            // VMGM only supports title menu (type 2); root menu (type 3) is VTSM-only.
            cmd[8] = 0x30; cmd[9] = 0x06;
            cmd[13] = 0x42; // VMGM title menu = 0x40 | 2
        }
        else if (hasVmgmMenu || hasVtsmMenus)
        {
            // Single-channel with menus: JumpSS VTSM 1 ROOT
            var jumpCmd = codec.Encode(new JumpSsVtsmCommand(1));
            jumpCmd.CopyTo(cmd[8..]);
        }
        else
        {
            // No menus: JumpTT 1
            cmd[8] = 0x30; cmd[9] = 0x02; cmd[13] = 0x01;
        }

        // ── Sector 1: TT_SRPT ─────────────────────────────────────
        var tt = buffer.AsSpan(SectorSize, SectorSize);
        Write16(tt, 0, (ushort)titleCount);
        Write32(tt, 4, (uint)(8 + titleCount * 12 - 1));    // last_byte

        var titleGlobal = 0;
        // Title sets follow the video manager (IFO + menu VOB + BUP) on the disc.
        var vtsStartSector = (uint)(ifoSectors * 2 + menuVobSectors);
        for (var vts = 0; vts < vtsCount; vts++)
        {
            var titlesInVts = titlesPerVts is not null ? titlesPerVts[vts]
                : (vts == 0 ? titleCount : 0);

            for (var t = 0; t < titlesInVts; t++)
            {
                var e = tt[(8 + titleGlobal * 12)..];
                e[0] = 0x3C;                                     // title playback type
                e[1] = 1;                                         // angles
                var nrChapters = chaptersPerTitle is not null && titleGlobal < chaptersPerTitle.Count
                    ? chaptersPerTitle[titleGlobal] : 1;
                Write16(e, 2, (ushort)nrChapters);               // chapters per title
                // e[4..5] is the parental mask (not a region); 0 = no restriction.
                e[6] = (byte)(vts + 1);                          // VTS number
                e[7] = (byte)(t + 1);                             // title within VTS
                Write32(e, 8, vtsStartSector);                   // where the title set starts
                titleGlobal++;
            }

            // 0x0C of a VTS IFO is its last sector, counted from its own start.
            var ifoOfVts = vts < allVtsIfoData.Count ? allVtsIfoData[vts] : allVtsIfoData[0];
            if (ifoOfVts.Length >= 0x10)
                vtsStartSector += BinaryPrimitives.ReadUInt32BigEndian(ifoOfVts.AsSpan(0x0C)) + 1;
        }

        // ── VMG_VTS_ATRT ───────────────────────────────────────────
        var atrtBase = buffer.AsSpan(vtsAtrtSec * SectorSize);
        Write16(atrtBase, 0, (ushort)vtsCount);
        var atrtLastByte = 8 + vtsCount * 4 + vtsCount * 0x308 - 1;
        Write32(atrtBase, 4, (uint)atrtLastByte);

        for (var v = 0; v < vtsCount; v++)
        {
            Write32(atrtBase, 8 + v * 4, (uint)(8 + vtsCount * 4 + v * 0x308));

            var atrt = atrtBase[(8 + vtsCount * 4 + v * 0x308)..];
            Write32(atrt, 0, 0x307);
            // Copy attributes from the corresponding VTS IFO
            var vtsIfo = v < allVtsIfoData.Count ? allVtsIfoData[v] : allVtsIfoData[0];
            if (vtsIfo.Length >= 0x26)
                vtsIfo.AsSpan(0x22, 4).CopyTo(atrt[4..]);
            if (vtsIfo.Length >= 0x400)
                vtsIfo.AsSpan(0x100, Math.Min(0x300, vtsIfo.Length - 0x100)).CopyTo(atrt[8..]);
        }

        // ── VMGM_PGCI_UT (channel-select menu PGC) ──────────────
        if (hasVmgmMenu)
        {
            WriteMenuPgciUt(buffer.AsSpan(vmgmPgciUtSec * SectorSize),
                menuPages!, standard, menuPageSectorOffsets, menuVobSectors, isVmgm: true);
            WriteMenuAddressTables(buffer.AsSpan(vmgmCAdtSec * SectorSize), buffer.AsSpan(vmgmVobuAdSec * SectorSize),
                menuPages!.Count, menuPageSectorOffsets, menuVobSectors);
        }

        return buffer;
    }

    /// <summary>
    /// Generates VIDEO_TS.IFO — backward-compatible overload (no menus).
    /// </summary>
    public static byte[] WriteVmgIfo(
        int titleCount,
        VideoStandard standard,
        byte[] vtsIfoData)
    {
        return WriteVmgIfo(titleCount, standard, [vtsIfoData],
            vtsCount: 1, titlesPerVts: null, menuPages: null, menuVobSectors: 0);
    }

    /// <summary>
    /// Generates VTS_xx_0.IFO (Video Title Set Information).
    /// </summary>
    /// <param name="standard">Video standard.</param>
    /// <param name="vobFileSizes">Size of each title VOB.</param>
    /// <param name="vobDurationsPts">Duration of each title VOB in PTS units.</param>
    /// <param name="vobuSectorOffsets">VOBU sector offsets per title.</param>
    /// <param name="menuPages">Video-select menu pages for this VTS (null = no VTSM).</param>
    /// <param name="menuVobSizeBytes">Size of VTS_xx_0.VOB (menu VOB). Title VOB sectors offset by this.</param>
    /// <param name="endOfVideoAction">What happens when a video finishes naturally.</param>
    /// <param name="vobuStartPts">VOBU start times per title, relative to the title (for the seek time map).</param>
    /// <param name="nextChapterAction">What >>| does. PlayNextVideo = multi-chapter topology, GoToMenu = multi-title topology.</param>
    public static byte[] WriteVtsIfo(
        VideoStandard standard,
        IReadOnlyList<long> vobFileSizes,
        IReadOnlyList<long>? vobDurationsPts = null,
        IReadOnlyList<IReadOnlyList<int>>? vobuSectorOffsets = null,
        IReadOnlyList<MenuPage>? menuPages = null,
        long menuVobSizeBytes = 0,
        TitleEndBehavior endOfVideoAction = TitleEndBehavior.GoToMenu,
        TitleEndBehavior nextChapterAction = TitleEndBehavior.PlayNextVideo,
        IReadOnlyList<int>? menuPageSectorOffsets = null,
        DvdAspectRatio aspectRatio = DvdAspectRatio.Wide16x9,
        IReadOnlyList<IReadOnlyList<long>>? vobuStartPts = null,
        bool separateTitles = false)
    {
        var videoCount = vobFileSizes.Count;
        var hasMenu = menuPages is not null && menuPages.Count > 0;
        var menuVobSectors = CeilDiv(menuVobSizeBytes, SectorSize);

        // ── Authoring topology ──────────────────────────────────────
        // Multi-chapter: 1 title with N chapters/programs/cells (>>| = next chapter).
        //   Activated when nextChapterAction == PlayNextVideo AND menus are present.
        //   Cell commands handle per-video end-of-video behavior.
        // Multi-title: N titles with 1 chapter each (>>| follows the link to the next title).
        //   Used when separateTitles is set, nextChapterAction == GoToMenu, or there are no menus.
        var multiChapter = nextChapterAction == TitleEndBehavior.PlayNextVideo && hasMenu && !separateTitles;

        // Compute sector layout within concatenated title VOB data.
        // Title VOBs start AFTER menu VOB in the VTS file layout.
        var vobStart = new long[videoCount];
        var vobSectors = new long[videoCount];
        long totalTitleVobSectors = 0;
        for (var i = 0; i < videoCount; i++)
        {
            vobStart[i] = totalTitleVobSectors;
            vobSectors[i] = CeilDiv(vobFileSizes[i], SectorSize);
            totalTitleVobSectors += vobSectors[i];
        }

        // ── Calculate table sizes ──────────────────────────────────
        var pgcCount = multiChapter ? 1 : videoCount;
        var cellsPerPgc = multiChapter ? videoCount : 1;

        // Cell commands: each cell gets CallSS VTSM when endOfVideoAction == GoToMenu in multi-chapter mode.
        // With separate titles, each needs its own one if playing to the end and >>| lead to different places.
        var nCellCmds = 0;
        if (hasMenu && endOfVideoAction == TitleEndBehavior.GoToMenu && nextChapterAction == TitleEndBehavior.PlayNextVideo)
            nCellCmds = multiChapter ? videoCount : 1;
        var cmdTblLen = 8 + 8 + nCellCmds * 8;           // hdr(8) + 1 post(8) + cell cmds
        var progMapLen = multiChapter ? ((videoCount + 1) & ~1) : 2;  // round to even
        var pgcLen = 0xEC + cmdTblLen + progMapLen + cellsPerPgc * 24 + cellsPerPgc * 4;

        // PTT: multi-chapter = 1 title with N parts; multi-title = N titles with 1 part each
        var pttTitleCount = multiChapter ? 1 : videoCount;
        var totalPttEntries = videoCount; // N chapters or N titles — same count
        var pttSize = 8 + pttTitleCount * 4 + totalPttEntries * 4;
        var pttSectors = CeilDiv(pttSize, SectorSize);

        var pgcitLen = 8 + pgcCount * 8 + pgcCount * pgcLen;
        var pgcitSectors = CeilDiv(pgcitLen, SectorSize);

        var cAdtLen = 8 + videoCount * 12;
        var cAdtSectors = CeilDiv(cAdtLen, SectorSize);

        var totalVobuEntries = 0;
        if (vobuSectorOffsets is not null)
        {
            foreach (var vobOffsets in vobuSectorOffsets)
                totalVobuEntries += vobOffsets.Count;
        }
        else
        {
            totalVobuEntries = videoCount;
        }
        var vobuAdLen = 4 + totalVobuEntries * 4;
        var vobuAdSectors = CeilDiv(vobuAdLen, SectorSize);

        // VTS_TMAPT (time map: where to find each moment of a title)
        var durations = new long[videoCount];
        for (var i = 0; i < videoCount; i++)
        {
            durations[i] = vobDurationsPts is not null && i < vobDurationsPts.Count
                ? vobDurationsPts[i]
                : EstimateDurationSeconds(vobFileSizes[i]) * 90000L;
        }
        var timeMap = vobuStartPts is not null && vobuSectorOffsets is not null
            ? BuildTimeMap(standard, multiChapter, durations, vobuStartPts, vobuSectorOffsets)
            : null;

        // VTSM_PGCI_UT (menu PGC table for video-select menus)
        var vtsmPgciUtSectors = 0;
        if (hasMenu)
        {
            var menuPgcCount = menuPages!.Count;
            var menuPgcLen = 0xEC + (8 + 2 * 8) + 2 + 24 + 4; // 2 cmds (1 pre + 1 post)
            var pgciUtLen = 8 + 8 + 8 + menuPgcCount * 8 + menuPgcCount * menuPgcLen;
            vtsmPgciUtSectors = CeilDiv(pgciUtLen, SectorSize);
        }

        // Sector assignments (sector 0 = MAT)
        var sec = 1;
        var vtsmPgciUtSec = 0;
        if (hasMenu)
        {
            vtsmPgciUtSec = sec;
            sec += vtsmPgciUtSectors;
        }
        var pttSec = sec; sec += pttSectors;
        var pgcitSec = sec; sec += pgcitSectors;
        var tmaptSec = sec; sec += CeilDiv(timeMap?.Length ?? 0, SectorSize);
        var vtsmCAdtSec = sec; sec += hasMenu ? MenuCellTableSectors(menuPages!.Count) : 0;
        var vtsmVobuAdSec = sec; sec += hasMenu ? MenuVobuMapSectors(menuPages!.Count) : 0;
        var cAdtSec = sec; sec += cAdtSectors;
        var vobuAdSec = sec; sec += vobuAdSectors;

        var ifoSectors = Math.Max(sec, MinIfoSectors);
        var buffer = new byte[ifoSectors * SectorSize];

        // Total VOB sectors = menu VOB + title VOBs
        var totalVobSectors = menuVobSectors + totalTitleVobSectors;

        // ── Sector 0: VTSI MAT ────────────────────────────────────
        var mat = buffer.AsSpan(0, SectorSize);

        Encoding.ASCII.GetBytes("DVDVIDEO-VTS").CopyTo(mat);
        Write32(mat, 0x0C, (uint)(ifoSectors + totalVobSectors + ifoSectors - 1));
        Write32(mat, 0x1C, (uint)(ifoSectors - 1));
        mat[0x21] = 0x11;
        // 0x22: VTS category stays 0 (unspecified). The region mask exists only in the VMG.
        Write32(mat, 0x80, 0x7FF);

        // vtstt_vobs start: after IFO + menu VOB
        Write32(mat, 0xC4, (uint)(ifoSectors + menuVobSectors));

        Write32(mat, 0xC8, (uint)pttSec);
        Write32(mat, 0xCC, (uint)pgcitSec);
        Write32(mat, 0xE0, (uint)cAdtSec);
        Write32(mat, 0xE4, (uint)vobuAdSec);

        if (timeMap is not null)
        {
            Write32(mat, 0xD4, (uint)tmaptSec);
            timeMap.CopyTo(buffer.AsSpan(tmaptSec * SectorSize));
        }

        if (hasMenu)
        {
            Write32(mat, 0xD0, (uint)vtsmPgciUtSec);           // vtsm_pgci_ut sector
            Write32(mat, 0xD8, (uint)vtsmCAdtSec);             // vtsm_c_adt sector
            Write32(mat, 0xDC, (uint)vtsmVobuAdSec);           // vtsm_vobu_admap sector

            // VTSM_VOBS start sector (menu VOB is right after IFO)
            Write32(mat, 0xC0, (uint)ifoSectors);

            // VTSM video attributes at 0x100
            WriteVideoAttr(mat[0x100..], standard);

            // VTSM subpicture stream count + attributes at 0x154 (menu domain)
            Write16(mat, 0x154, 0x0001); // 1 subpicture stream
            mat[0x156] = 0x01;           // coding mode + type
        }

        // Title video/audio attributes at 0x200 (aspect ratio matches channel content)
        WriteVideoAttr(mat[0x200..], standard, aspectRatio);
        mat[0x203] = 1;                                       // 1 audio stream
        mat[0x204] = 0x00;                                    // AC3
        mat[0x205] = 0x01;                                    // 48 kHz, 2 ch

        // ── VTSM_PGCI_UT ────────────────────────────────────────
        if (hasMenu)
        {
            WriteMenuPgciUt(buffer.AsSpan(vtsmPgciUtSec * SectorSize),
                menuPages!, standard, menuPageSectorOffsets, (int)menuVobSectors);
            WriteMenuAddressTables(buffer.AsSpan(vtsmCAdtSec * SectorSize), buffer.AsSpan(vtsmVobuAdSec * SectorSize),
                menuPages!.Count, menuPageSectorOffsets, (int)menuVobSectors);
        }

        // ── VTS_PTT_SRPT ──────────────────────────────────────────
        var ptt = buffer.AsSpan(pttSec * SectorSize);
        Write16(ptt, 0, (ushort)pttTitleCount);
        var pttDataOff = 8 + pttTitleCount * 4;
        Write32(ptt, 4, (uint)(pttDataOff + totalPttEntries * 4 - 1));

        if (multiChapter)
        {
            // 1 title with N chapters: all point to PGC 1, programs 1..N
            Write32(ptt, 8, (uint)pttDataOff);
            for (var c = 0; c < videoCount; c++)
            {
                Write16(ptt, pttDataOff + c * 4, 1);                   // PGC 1
                Write16(ptt, pttDataOff + c * 4 + 2, (ushort)(c + 1)); // program c+1
            }
        }
        else
        {
            // N titles with 1 chapter each
            var pttEntryOff = pttDataOff;
            for (var t = 0; t < videoCount; t++)
            {
                Write32(ptt, 8 + t * 4, (uint)pttEntryOff);
                Write16(ptt, pttEntryOff, (ushort)(t + 1));     // PGC t+1
                Write16(ptt, pttEntryOff + 2, 1);               // program 1
                pttEntryOff += 4;
            }
        }

        // ── VTS_PGCIT ─────────────────────────────────────────────
        var pgcit = buffer.AsSpan(pgcitSec * SectorSize);
        Write16(pgcit, 0, (ushort)pgcCount);
        Write32(pgcit, 4, (uint)(pgcitLen - 1));

        var pgcDataOffset = 8 + pgcCount * 8;
        for (var i = 0; i < pgcCount; i++)
        {
            var srp = pgcit.Slice(8 + i * 8, 8);
            // Entry PGC (bit 7) + title number (bits 6-0), as dvdauthor does (dvdpgc.c).
            // Block mode/type live in srp[1]. Title 0 breaks time display and seeking
            // in Apple's DVD Player, which finds the PGC by title number.
            srp[0] = (byte)(0x80 | (i + 1));
            Write32(srp, 4, (uint)(pgcDataOffset + i * pgcLen));
        }

        if (multiChapter)
        {
            WriteMultiChapterPgc(pgcit.Slice(pgcDataOffset, pgcLen),
                videoCount, durations, vobStart, vobSectors,
                vobuSectorOffsets, endOfVideoAction, standard,
                cmdTblLen, progMapLen, nCellCmds);
        }
        else
        {
            WriteMultiTitlePgcs(pgcit, pgcDataOffset, pgcLen,
                videoCount, durations, vobStart, vobSectors,
                vobuSectorOffsets, endOfVideoAction, nextChapterAction, menuPages,
                standard, cmdTblLen, progMapLen, nCellCmds);
        }

        // ── VTS_C_ADT ─────────────────────────────────────────────
        var cAdt = buffer.AsSpan(cAdtSec * SectorSize);
        Write16(cAdt, 0, (ushort)videoCount);
        Write32(cAdt, 4, (uint)(8 + videoCount * 12 - 1));
        for (var i = 0; i < videoCount; i++)
        {
            var e = cAdt.Slice(8 + i * 12, 12);
            Write16(e, 0, (ushort)(i + 1));
            e[2] = 1;
            Write32(e, 4, (uint)vobStart[i]);
            Write32(e, 8, (uint)(vobStart[i] + vobSectors[i] - 1));
        }

        // ── VTS_VOBU_ADMAP ────────────────────────────────────────
        var vad = buffer.AsSpan(vobuAdSec * SectorSize);
        Write32(vad, 0, (uint)(totalVobuEntries * 4 + 3));
        var vadIdx = 0;
        if (vobuSectorOffsets is not null)
        {
            foreach (var vobOffsets in vobuSectorOffsets)
            {
                foreach (var sector in vobOffsets)
                    Write32(vad, 4 + vadIdx++ * 4, (uint)sector);
            }
        }
        else
        {
            for (var i = 0; i < videoCount; i++)
                Write32(vad, 4 + vadIdx++ * 4, (uint)vobStart[i]);
        }

        return buffer;
    }

    /// <summary>
    /// Writes a single PGC with N programs/cells (multi-chapter topology).
    /// >>| advances between chapters. Cell commands handle end-of-video behavior.
    /// </summary>
    private static void WriteMultiChapterPgc(
        Span<byte> pgc, int videoCount,
        long[] durations, long[] vobStart, long[] vobSectors,
        IReadOnlyList<IReadOnlyList<int>>? vobuSectorOffsets,
        TitleEndBehavior endOfVideoAction,
        VideoStandard standard,
        int cmdTblLen, int progMapLen, int nCellCmds)
    {
        pgc[0x02] = (byte)videoCount;                           // nr_of_programs = N
        pgc[0x03] = (byte)videoCount;                           // nr_of_cells = N

        DvdTime.WriteBcd(pgc[0x04..], durations.Sum(), standard);

        Write16(pgc, 0x0C, 0x8000);                            // audio stream 0 available

        // No next/prev PGC (single PGC in multi-chapter mode)

        var cmdOff = 0xEC;
        var mapOff = cmdOff + cmdTblLen;
        var cpbOff = mapOff + progMapLen;
        var cpsOff = cpbOff + videoCount * 24;

        Write16(pgc, 0xE4, (ushort)cmdOff);
        Write16(pgc, 0xE6, (ushort)mapOff);
        Write16(pgc, 0xE8, (ushort)cpbOff);
        Write16(pgc, 0xEA, (ushort)cpsOff);

        // Command table header
        Write16(pgc, cmdOff + 2, 1);                            // nr_of_post = 1
        if (nCellCmds > 0)
            Write16(pgc, cmdOff + 4, (ushort)nCellCmds);       // nr_of_cell
        Write16(pgc, cmdOff + 6, (ushort)(cmdTblLen - 1));     // end_address

        // Post-command: CallSS VTSM root (after last cell, or as safety net)
        var postOff = cmdOff + 8;
        pgc[postOff] = 0x30;
        pgc[postOff + 1] = 0x08;
        pgc[postOff + 4] = 0x01;                               // rsm_cell = 1
        pgc[postOff + 5] = 0x83;                               // VTSM root

        // Cell commands: CallSS VTSM for each cell (end-of-video → menu)
        for (var c = 0; c < nCellCmds; c++)
        {
            var cellCmdOff = postOff + 8 + c * 8;
            pgc[cellCmdOff] = 0x30;
            pgc[cellCmdOff + 1] = 0x08;
            pgc[cellCmdOff + 4] = (byte)(c + 1);               // rsm_cell
            pgc[cellCmdOff + 5] = 0x83;                        // VTSM root
        }

        // Program map: N entries [1, 2, 3, ..., N]
        for (var c = 0; c < videoCount; c++)
            pgc[mapOff + c] = (byte)(c + 1);

        // Cell playback: N entries (24 bytes each)
        for (var c = 0; c < videoCount; c++)
        {
            var cell = pgc.Slice(cpbOff + c * 24, 24);
            cell[0] = 0x02; // STC_discontinuity: each cell is a separately-muxed VOB with its own SCR timeline
            if (nCellCmds > 0)
                cell[3] = (byte)(c + 1); // cell_cmd_nr (1-based)

            DvdTime.WriteBcd(cell[4..], durations[c], standard);
            var lastSector = (uint)(vobStart[c] + vobSectors[c] - 1);
            Write32(cell, 8, (uint)vobStart[c]);
            Write32(cell, 12, lastSector);            // first_ilvu_end_sector (= last_sector for non-interleaved)
            var lastVobuStart = vobuSectorOffsets is not null && c < vobuSectorOffsets.Count && vobuSectorOffsets[c].Count > 0
                ? (uint)vobuSectorOffsets[c][^1]
                : (uint)vobStart[c];
            Write32(cell, 16, lastVobuStart);
            Write32(cell, 20, lastSector);
        }

        // Cell position: N entries (4 bytes each)
        for (var c = 0; c < videoCount; c++)
        {
            var pos = pgc.Slice(cpsOff + c * 4, 4);
            Write16(pos, 0, (ushort)(c + 1));                  // vob_id
            pos[3] = 1;                                         // cell_id = 1
        }
    }

    /// <summary>
    /// Writes N separate PGCs with 1 program/cell each (multi-title topology).
    /// Each PGC is its own title, so >>| leaves the title. Depending on the player, it then follows
    /// next_pgc_nr or runs the post-command, so both lead to the next video. If a video that plays
    /// to its end should return to the menu instead, a cell command does that: skipping bypasses it.
    /// </summary>
    private static void WriteMultiTitlePgcs(
        Span<byte> pgcit, int pgcDataOffset, int pgcLen,
        int videoCount,
        long[] durations, long[] vobStart, long[] vobSectors,
        IReadOnlyList<IReadOnlyList<int>>? vobuSectorOffsets,
        TitleEndBehavior endOfVideoAction, TitleEndBehavior nextChapterAction,
        IReadOnlyList<MenuPage>? menuPages,
        VideoStandard standard,
        int cmdTblLen, int progMapLen, int nCellCmds)
    {
        for (var i = 0; i < videoCount; i++)
        {
            var pgc = pgcit.Slice(pgcDataOffset + i * pgcLen, pgcLen);

            pgc[0x02] = 1;                                     // nr_of_programs = 1
            pgc[0x03] = 1;                                     // nr_of_cells = 1

            DvdTime.WriteBcd(pgc[0x04..], durations[i], standard);

            Write16(pgc, 0x0C, 0x8000);

            // next/prev PGC links — required by hardware players (Sony, etc.) for
            // sequential title playback, even when post-commands also handle chaining.
            if (endOfVideoAction == TitleEndBehavior.PlayNextVideo ||
                nextChapterAction == TitleEndBehavior.PlayNextVideo)
            {
                Write16(pgc, 0x9C, i < videoCount - 1 ? (ushort)(i + 2) : (ushort)0);
                Write16(pgc, 0x9E, i > 0 ? (ushort)i : (ushort)0);
            }

            var cmdOff = 0xEC;
            var mapOff = cmdOff + cmdTblLen;
            var cpbOff = mapOff + progMapLen;
            var cpsOff = cpbOff + 24;

            Write16(pgc, 0xE4, (ushort)cmdOff);
            Write16(pgc, 0xE6, (ushort)mapOff);
            Write16(pgc, 0xE8, (ushort)cpbOff);
            Write16(pgc, 0xEA, (ushort)cpsOff);

            // Post-command
            Write16(pgc, cmdOff + 2, 1);                       // nr_of_post = 1
            Write16(pgc, cmdOff + 6, (ushort)(cmdTblLen - 1)); // end_address

            if (i < videoCount - 1 &&
                (endOfVideoAction == TitleEndBehavior.PlayNextVideo || nCellCmds > 0 || menuPages is null))
            {
                // LinkPGCN(next) — chain to next PGC within this VTS.
                pgc[cmdOff + 8] = 0x20;
                pgc[cmdOff + 9] = 0x04;
                pgc[cmdOff + 15] = (byte)(i + 2);
            }
            else if (menuPages is not null)
            {
                // Return to VTSM root menu on end-of-playback
                pgc[cmdOff + 8] = 0x30;
                pgc[cmdOff + 9] = 0x08;
                pgc[cmdOff + 12] = 0x01;
                pgc[cmdOff + 13] = 0x83;
            }
            else
            {
                // No menus, last title: exit
                pgc[cmdOff + 8] = 0x30;
                pgc[cmdOff + 9] = 0x01;
            }

            if (nCellCmds > 0)
            {
                // Cell command: CallSS VTSM root when the video has played to its end
                Write16(pgc, cmdOff + 4, 1);                   // nr_of_cell
                pgc[cmdOff + 16] = 0x30;
                pgc[cmdOff + 17] = 0x08;
                pgc[cmdOff + 20] = 0x01;
                pgc[cmdOff + 21] = 0x83;
            }

            pgc[mapOff] = 1;

            var c = pgc.Slice(cpbOff, 24);
            c[0] = 0x02; // STC_discontinuity: each PGC plays a different VOB with its own SCR timeline
            c[3] = (byte)nCellCmds; // cell_cmd_nr (0 = none)
            DvdTime.WriteBcd(c[4..], durations[i], standard);
            var lastSector = (uint)(vobStart[i] + vobSectors[i] - 1);
            Write32(c, 8, (uint)vobStart[i]);
            Write32(c, 12, lastSector);              // first_ilvu_end_sector (= last_sector for non-interleaved)
            var lastVobuStart = vobuSectorOffsets is not null && i < vobuSectorOffsets.Count && vobuSectorOffsets[i].Count > 0
                ? (uint)vobuSectorOffsets[i][^1]
                : (uint)vobStart[i];
            Write32(c, 16, lastVobuStart);
            Write32(c, 20, lastSector);

            var p = pgc.Slice(cpsOff, 4);
            Write16(p, 0, (ushort)(i + 1));
            p[3] = 1;
        }
    }

    /// <summary>
    /// Writes a PGCI_UT (PGC Information Table for menus) into the given span.
    /// Used for both VMGM_PGCI_UT (channel-select) and VTSM_PGCI_UT (video-select).
    /// When isVmgm=true, adds both title menu (type 2) and root menu (type 3) SRP entries
    /// so that VLC's dvdnav_menu_call(DVD_MENU_Title) finds the channel-select menu
    /// immediately without falling through to VTSM.
    /// </summary>
    private static void WriteMenuPgciUt(
        Span<byte> dest, IReadOnlyList<MenuPage> menuPages,
        VideoStandard standard,
        IReadOnlyList<int>? pageSectorOffsets,
        int totalMenuVobSectors = 0,
        bool isVmgm = false)
    {
        var oneSecond = DvdTime.TicksPerSecond(standard);
        var pgcCount = menuPages.Count;

        // One SRP per PGC. The first PGC carries the entry-PGC flag: title menu (0x82)
        // for VMGM, root menu (0x83) for VTSM. Adding a separate SRP for the title
        // entry would shift all subsequent PGC numbers by 1 and break LinkPgcn targets.
        var srpCount = pgcCount;

        // Menu PGC structure: still_time=0xFF, pre-cmd=SetHL_BTNN(1), post-cmd=self-loop
        const int menuCmdTblLen = 8 + 1 * 8 + 1 * 8; // 8-byte hdr + 1 pre + 1 post = 24
        const int menuProgMapLen = 2;
        const int menuPgcLen = 0xEC + menuCmdTblLen + menuProgMapLen + 24 + 4;

        var luDataLen = 8 + srpCount * 8 + pgcCount * menuPgcLen;
        var totalLen = 8 + 8 + luDataLen;

        // PGCI_UT header
        Write16(dest, 0, 1);                                   // nr_of_lus = 1
        Write32(dest, 4, (uint)(totalLen - 1));                // last_byte

        // Language Unit descriptor (8 bytes)
        dest[8] = 0x65; dest[9] = 0x6E;                       // "en"
        dest[10] = 0x00;                                        // reserved
        // LU attributes: VMGM advertises title menu (0x80); VTSM advertises root menu (0x40).
        // (dvdauthor computes this from all entry types present in PGCs.)
        dest[11] = isVmgm ? (byte)0x80 : (byte)0x40;
        Write32(dest, 12, 16);                                  // offset to LU data (from PGCI_UT start)

        // LU data starts at offset 16
        var lu = dest[16..];
        Write16(lu, 0, (ushort)srpCount);                      // nr of PGCs (SRP entries) in this LU
        Write32(lu, 4, (uint)(luDataLen - 1));                 // last_byte of LU

        // SRPs (8 bytes each) — one per PGC, in order.
        var pgcDataOff = 8 + srpCount * 8;

        for (var i = 0; i < pgcCount; i++)
        {
            var srp = lu.Slice(8 + i * 8, 8);
            // entry_id: bit 7 = entry PGC, bits 3-0 = menu_type.
            // First PGC in VMGM is title-menu entry (0x82); in VTSM it is root-menu entry (0x83).
            // Subsequent PGCs are non-entry pagination pages (0x00).
            srp[0] = i == 0 ? (isVmgm ? (byte)0x82 : (byte)0x83) : (byte)0x00;
            Write32(srp, 4, (uint)(pgcDataOff + i * menuPgcLen));
        }

        // Menu PGCs
        for (var i = 0; i < pgcCount; i++)
        {
            var pgc = lu.Slice(pgcDataOff + i * menuPgcLen, menuPgcLen);

            pgc[0x02] = 1;                                      // nr_of_programs = 1
            pgc[0x03] = 1;                                      // nr_of_cells = 1

            // PGC playback time: 1 second nominal duration
            DvdTime.WriteBcd(pgc[0x04..], oneSecond, standard);

            // Subpicture stream 0 present: PGC_SPST_CTL starts at 0x1C, after 8 audio entries at 0x0C.
            // Players need this to show the button highlights.
            Write32(pgc, 0x1C, 0x80000000);

            // PGC subpicture CLUT (16 entries × 4 bytes at offset 0xA4)
            // Format per entry: 0x00_YY_CR_CB (YCbCr color space)
            // Entry 0: black (Y=16, neutral chroma)
            Write32(pgc, 0xA4 + 0 * 4, 0x00108080);
            // Entry 1: white (Y=235, neutral chroma) — used for button border outlines
            Write32(pgc, 0xA4 + 1 * 4, 0x00EB8080);
            // Entry 2: light blue (Y=120, Cb=160, Cr=90) — used for button selection highlight
            Write32(pgc, 0xA4 + 2 * 4, 0x00785AA0);

            // PGC still_time at 0xA3 (0xA2 is the playback mode, where 0 = sequential)
            pgc[0xA3] = 0xFF;                                   // infinite still

            // Navigation: next/prev for pagination
            if (i < pgcCount - 1)
                Write16(pgc, 0x9C, (ushort)(i + 2));           // next_pgc_nr
            if (i > 0)
                Write16(pgc, 0x9E, (ushort)i);                 // prev_pgc_nr

            var cmdOff = 0xEC;
            var mapOff = cmdOff + menuCmdTblLen;
            var cpbOff = mapOff + menuProgMapLen;
            var cpsOff = cpbOff + 24;

            Write16(pgc, 0xE4, (ushort)cmdOff);
            Write16(pgc, 0xE6, (ushort)mapOff);
            Write16(pgc, 0xE8, (ushort)cpbOff);
            Write16(pgc, 0xEA, (ushort)cpsOff);

            // Command table: 1 pre-command (SetHL_BTNN 1) + 1 post-command (self-loop LinkPGCN)
            var cmdTbl = pgc[cmdOff..];
            Write16(cmdTbl, 0, 1);                              // nr_of_pre = 1
            Write16(cmdTbl, 2, 1);                              // nr_of_post = 1
            Write16(cmdTbl, 6, (ushort)(7 + 2 * 8));           // end_address = 23

            // Pre-command: SetSTN highlight button 1
            // 56 00 00 00 04 00 00 00 (button 1 << 10 = 0x0400)
            cmdTbl[8] = 0x56;
            Write16(cmdTbl, 12, 0x0400);                        // button 1 << 10

            // Post-command: LinkPGCN self (loop back to this menu)
            cmdTbl[16] = 0x20;
            cmdTbl[17] = 0x04;
            cmdTbl[23] = (byte)(i + 1);                         // self PGCN

            // Program map
            pgc[mapOff] = 1;

            // Cell playback (24 bytes) — references menu VOB
            var c = pgc.Slice(cpbOff, 24);
            c[0] = 0x02; // STC_discontinuity: each page has its own clock
            // c[1] = 0 byte 1: playback_mode=0, restricted=0, cell_type=0
            c[2] = 0xFF; // cell still_time = infinite (hold frame for button interaction)
            DvdTime.WriteBcd(c[4..], oneSecond, standard); // 1 second nominal duration

            // Cell sectors — point to this page's VOBU within menu VOB
            var (pageSector, lastSector) = MenuPageSectors(pageSectorOffsets, i, totalMenuVobSectors);
            Write32(c, 8, pageSector);                          // first_sector
            Write32(c, 12, lastSector);                         // first_ilvu_end_sector (= last_sector for non-interleaved)
            Write32(c, 16, pageSector);                         // last_vobu_start
            Write32(c, 20, lastSector);                         // last_sector

            // Cell position
            var p = pgc.Slice(cpsOff, 4);
            Write16(p, 0, 1);                                    // vob_id (all pages share one VOB)
            p[3] = (byte)(i + 1);                               // cell_id (increments per page)
        }
    }

    private static (uint First, uint Last) MenuPageSectors(IReadOnlyList<int>? pageSectorOffsets, int page, int totalSectors)
    {
        var first = pageSectorOffsets is not null && page < pageSectorOffsets.Count ? (uint)pageSectorOffsets[page] : 0u;
        // Last sector: next page start - 1, or total VOB end for last page
        if (pageSectorOffsets is not null && page + 1 < pageSectorOffsets.Count)
            return (first, (uint)(pageSectorOffsets[page + 1] - 1));
        return (first, totalSectors > 0 ? (uint)(totalSectors - 1) : first);
    }

    private static int MenuCellTableSectors(int pageCount) => CeilDiv(8 + pageCount * 12, SectorSize);

    private static int MenuVobuMapSectors(int pageCount) => CeilDiv(4 + pageCount * 4, SectorSize);

    /// <summary>
    /// Writes the menu C_ADT (cell addresses) and VOBU_ADMAP. The menu VOB is one VOB with one
    /// cell, holding one VOBU, per page.
    /// </summary>
    private static void WriteMenuAddressTables(
        Span<byte> cellTable, Span<byte> vobuMap, int pageCount,
        IReadOnlyList<int>? pageSectorOffsets, int totalSectors)
    {
        Write16(cellTable, 0, 1);                               // number of VOBs
        Write32(cellTable, 4, (uint)(8 + pageCount * 12 - 1));
        Write32(vobuMap, 0, (uint)(4 + pageCount * 4 - 1));

        for (var i = 0; i < pageCount; i++)
        {
            var (first, last) = MenuPageSectors(pageSectorOffsets, i, totalSectors);
            var entry = cellTable.Slice(8 + i * 12, 12);
            Write16(entry, 0, 1);                               // vob_id
            entry[2] = (byte)(i + 1);                           // cell_id
            Write32(entry, 4, first);
            Write32(entry, 8, last);
            Write32(vobuMap, 4 + i * 4, first);
        }
    }

    /// <summary>
    /// Builds VTS_TMAPT: for each PGC, the VOBU playing at every N seconds. Players use it for
    /// time search. Follows dvdauthor's CreateTMAPT.
    /// </summary>
    private static byte[] BuildTimeMap(
        VideoStandard standard, bool singlePgc, long[] durations,
        IReadOnlyList<IReadOnlyList<long>> vobuStartPts, IReadOnlyList<IReadOnlyList<int>> vobuSectors)
    {
        const int maxEntries = 2040; // the format allows 2048
        var ticksPerSecond = DvdTime.TicksPerSecond(standard);
        var maps = new List<byte[]>();

        for (var pgc = 0; pgc < (singlePgc ? 1 : durations.Length); pgc++)
        {
            var firstCell = singlePgc ? 0 : pgc;
            var lastCell = singlePgc ? durations.Length - 1 : pgc;

            long total = 0;
            for (var c = firstCell; c <= lastCell; c++)
                total += durations[c];

            var seconds = (int)(Math.Max(total - 1, 0) / ticksPerSecond);
            var unit = Math.Max(CeilDiv(seconds, maxEntries), 1);
            var count = seconds / unit;
            var map = new byte[4 + count * 4];
            map[0] = (byte)unit;
            Write16(map, 2, (ushort)count);

            var cell = firstCell;
            var vobu = 0;
            long cellStart = 0;
            for (var j = 0; j < count; j++)
            {
                MoveTo((long)(j + 1) * unit * ticksPerSecond);
                var sector = (uint)vobuSectors[cell][vobu];
                var entryCell = cell;

                // Bit 31: the next entry is in another cell, or past the end.
                var next = (long)(j + 2) * unit * ticksPerSecond;
                if (next >= total)
                    sector |= 0x80000000;
                else
                {
                    MoveTo(next);
                    if (cell != entryCell)
                        sector |= 0x80000000;
                }
                Write32(map, 4 + j * 4, sector);
            }
            maps.Add(map);

            // Times only increase, so continue from the previous position.
            void MoveTo(long time)
            {
                while (cell < lastCell && time >= cellStart + durations[cell])
                {
                    cellStart += durations[cell++];
                    vobu = 0;
                }
                var starts = vobuStartPts[cell];
                while (vobu + 1 < starts.Count && starts[vobu + 1] <= time - cellStart)
                    vobu++;
            }
        }

        var table = new byte[8 + maps.Count * 4 + maps.Sum(m => m.Length)];
        Write16(table, 0, (ushort)maps.Count);
        Write32(table, 4, (uint)(table.Length - 1));
        var offset = 8 + maps.Count * 4;
        for (var i = 0; i < maps.Count; i++)
        {
            Write32(table, 8 + i * 4, (uint)offset);
            maps[i].CopyTo(table, offset);
            offset += maps[i].Length;
        }
        return table;
    }

    private static void WriteVideoAttr(Span<byte> dest, VideoStandard standard, DvdAspectRatio aspectRatio = DvdAspectRatio.Wide16x9)
    {
        // bits 15-14: 01 = MPEG-2; 13-12: 00 = NTSC, 01 = PAL; 11-10: aspect, 00 = 4:3, 11 = 16:9;
        // 9-8: how a 4:3 TV may show 16:9 (00 = pan-scan or letterbox, 11 = neither, for 4:3 video).
        ushort v = 0x4000;
        if (standard == VideoStandard.Pal)
            v |= 0x1000;
        v |= aspectRatio == DvdAspectRatio.Standard4x3 ? (ushort)0x0300 : (ushort)0x0C00;
        Write16(dest, 0, v);
    }

    private static void Write16(Span<byte> buf, int off, ushort val)
        => BinaryPrimitives.WriteUInt16BigEndian(buf[off..], val);

    private static void Write32(Span<byte> buf, int off, uint val)
        => BinaryPrimitives.WriteUInt32BigEndian(buf[off..], val);

    private static int CeilDiv(long a, int b) => (int)((a + b - 1) / b);

    private static int CeilDiv(long a, long b) => (int)((a + b - 1) / b);

    /// <summary>
    /// Estimate playback duration from VOB file size.
    /// </summary>
    private static int EstimateDurationSeconds(long vobBytes)
    {
        const long bytesPerSecond = 775_000;
        var seconds = (int)(vobBytes / bytesPerSecond);
        return Math.Max(seconds, 1);
    }
}
