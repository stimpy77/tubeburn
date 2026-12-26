using System.Buffers.Binary;
using System.Text;

namespace TubeBurn.DvdAuthoring;

/// <summary>
/// Writes a DVD-Video disc image: UDF 1.02 bridged with ISO 9660, as the DVD-Video format requires.
/// General-purpose image builders may reorder files, but the IFOs hold sector addresses that assume
/// each title set is stored as IFO, menu VOB, title VOBs, BUP without gaps. This writer guarantees that.
/// The file system fields follow ECMA TR/71, which narrows UDF and ISO 9660 for DVD-Video.
/// </summary>
public static class DvdImageWriter
{
    private const int Sector = 2048;
    private const string VolumeName = "DVD_VIDEO";
    private const string VolumeSetName = "TUBEBURN" + VolumeName;

    // Fixed positions. Only the anchor's position (256) is imposed by UDF.
    private const int MainVolumeDescriptors = 32;
    private const int ReserveVolumeDescriptors = 48;
    private const int VolumeDescriptorSectors = 16;
    private const int IntegritySector = 64;
    private const int IsoTables = 66;
    private const int AnchorSector = 256;
    private const int PartitionStart = 257; // UDF block numbers count from here
    private const int TrailingPadding = 150; // lets drives read ahead past the last file

    private const long MaxFileSize = (1L << 30) - 1; // DVD-Video files are stored as one extent
    private const int PaddedSetSize = 32; // dvdauthor reserves this many sectors for a set that needs fewer

    private sealed record DiscFile(string Name, string Path, long Length, int Start)
    {
        public int Sectors => SectorsFor(Length);
    }

    /// <summary>Builds the image from the VIDEO_TS directory inside <paramref name="dvdRoot"/>.</summary>
    /// <exception cref="InvalidDataException">The files do not match the addresses in their IFOs.</exception>
    public static void Write(string dvdRoot, string imagePath, CancellationToken cancellationToken)
    {
        var videoTs = Path.Combine(dvdRoot, "VIDEO_TS");

        // File positions depend on the directory size, which depends only on the number of files.
        var fileCount = LayOutFiles(videoTs, 0).Count;
        var udf = new UdfLayout(fileCount);
        var files = LayOutFiles(videoTs, PartitionStart + udf.BlockCount);

        var dataEnd = files[^1].Start + files[^1].Sectors;
        var totalSectors = RoundUp(dataEnd + TrailingPadding + 1, 16); // DVDs are written in 16-sector blocks
        var now = DateTime.UtcNow;

        var temporaryPath = imagePath + ".tmp";
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                output.SetLength((long)totalSectors * Sector); // unwritten sectors read as zero
                WriteIso9660(output, files, totalSectors, now);
                WriteUdfVolume(output, totalSectors, fileCount, now);
                WriteUdfFiles(output, udf, files, now);
                CopyFiles(output, files, cancellationToken);
            }

            File.Move(temporaryPath, imagePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    // ── File placement ───────────────────────────────────────────────

    private static List<DiscFile> LayOutFiles(string videoTs, int firstSector)
    {
        var files = new List<DiscFile>();
        var next = firstSector;

        var titleSets = BinaryPrimitives.ReadUInt16BigEndian(ReadIfoHeader("VIDEO_TS").AsSpan(0x3E));
        if (titleSets is 0 or > 99)
            throw new InvalidDataException($"VIDEO_TS.IFO lists {titleSets} title sets; 1 to 99 are possible.");

        AddSet("VIDEO_TS", ["VIDEO_TS.VOB"]);
        for (var set = 1; set <= titleSets; set++)
            AddSet($"VTS_{set:00}_0", Enumerable.Range(0, 10).Select(part => $"VTS_{set:00}_{part}.VOB"));
        return files;

        void AddSet(string indexName, IEnumerable<string> vobs)
        {
            var start = next;
            Add($"{indexName}.IFO");
            foreach (var vob in vobs.Where(name => File.Exists(Path.Combine(videoTs, name))))
                Add(vob);

            // The IFO states where its set ends, and the BUP must end there too.
            var described = BinaryPrimitives.ReadUInt32BigEndian(ReadIfoHeader(indexName).AsSpan(0x0C)) + 1L;
            var backupStart = start + described - SectorsFor(new FileInfo(Path.Combine(videoTs, $"{indexName}.BUP")).Length);
            if (backupStart != next && (backupStart < next || described != PaddedSetSize))
                throw new InvalidDataException(
                    $"{indexName}.IFO describes {described} sectors, which does not match the files of its set.");
            next = (int)backupStart;
            Add($"{indexName}.BUP");
        }

        byte[] ReadIfoHeader(string indexName)
        {
            var header = new byte[0x40];
            using var stream = File.OpenRead(Path.Combine(videoTs, $"{indexName}.IFO"));
            stream.ReadExactly(header);
            return header;
        }

        void Add(string name)
        {
            var path = Path.Combine(videoTs, name);
            var file = new DiscFile(name, path, new FileInfo(path).Length, next);
            if (file.Length > MaxFileSize)
                throw new InvalidDataException($"{name} is 1 GiB or larger, which DVD-Video does not allow.");
            files.Add(file);
            next = checked(next + file.Sectors);
        }
    }

    private static void CopyFiles(Stream output, List<DiscFile> files, CancellationToken cancellationToken)
    {
        var buffer = new byte[1 << 20];
        foreach (var file in files)
        {
            using var input = File.OpenRead(file.Path);
            output.Position = (long)file.Start * Sector;
            var remaining = file.Length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0)
                    throw new EndOfStreamException($"{file.Name} became shorter while the image was written.");
                output.Write(buffer, 0, read);
                remaining -= read;
            }
        }
    }

    // ── ISO 9660 ─────────────────────────────────────────────────────

    private static void WriteIso9660(Stream output, List<DiscFile> files, int totalSectors, DateTime now)
    {
        const int pathTableL = IsoTables, pathTableM = IsoTables + 1;
        const int rootDir = IsoTables + 2, audioDir = IsoTables + 3, videoDir = IsoTables + 4;

        // Directories are listed alphabetically.
        var video = IsoDirectory(videoDir, rootDir, files.OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => (f.Name + ";1", f.Start, f.Length, false)), now);
        if (videoDir + video.Length / Sector > AnchorSector)
            throw new InvalidDataException("Too many files for the ISO 9660 directory area.");
        var audio = IsoDirectory(audioDir, rootDir, [], now);
        var root = IsoDirectory(rootDir, rootDir,
            [("AUDIO_TS", audioDir, audio.Length, true), ("VIDEO_TS", videoDir, video.Length, true)], now);

        var tableL = IsoPathTable(littleEndian: true);
        var tableM = IsoPathTable(littleEndian: false);

        var pvd = new byte[Sector];
        pvd[0] = 1;
        Ascii(pvd, 1, 5, "CD001");
        pvd[6] = 1;
        Ascii(pvd, 8, 32, "");
        Ascii(pvd, 40, 32, VolumeName);
        Both32(pvd, 80, (uint)totalSectors);
        Both16(pvd, 120, 1);
        Both16(pvd, 124, 1);
        Both16(pvd, 128, Sector);
        Both32(pvd, 132, (uint)tableL.Length);
        U32(pvd, 140, pathTableL);
        BinaryPrimitives.WriteUInt32BigEndian(pvd.AsSpan(148), pathTableM);
        IsoRecord("\0", rootDir, root.Length, true, now)[..34].CopyTo(pvd, 156); // without the system use bytes
        pvd[156] = 34;
        Ascii(pvd, 190, 128, VolumeSetName);
        Ascii(pvd, 318, 128, "");
        Ascii(pvd, 446, 128, "");
        Ascii(pvd, 574, 128, "TUBEBURN");
        Ascii(pvd, 702, 111, "");
        Ascii(pvd, 813, 17, now.ToString("yyyyMMddHHmmss") + "00"); // created
        Ascii(pvd, 830, 17, now.ToString("yyyyMMddHHmmss") + "00"); // modified
        Ascii(pvd, 847, 17, "0000000000000000"); // no expiry date
        Ascii(pvd, 864, 17, "0000000000000000"); // no effective date
        pvd[829] = pvd[846] = pvd[863] = pvd[880] = 0; // UTC
        pvd[881] = 1;
        WriteAt(output, 16, pvd);

        WriteAt(output, 17, VolumeStructure(0xFF, "CD001"));
        WriteAt(output, 18, VolumeStructure(0, "BEA01"));
        WriteAt(output, 19, VolumeStructure(0, "NSR02"));
        WriteAt(output, 20, VolumeStructure(0, "TEA01"));

        WriteAt(output, pathTableL, tableL);
        WriteAt(output, pathTableM, tableM);
        WriteAt(output, rootDir, root);
        WriteAt(output, audioDir, audio);
        WriteAt(output, videoDir, video);

        static byte[] VolumeStructure(byte type, string id)
        {
            var data = new byte[Sector];
            data[0] = type;
            Ascii(data, 1, 5, id);
            data[6] = 1;
            return data;
        }

        static byte[] IsoPathTable(bool littleEndian)
        {
            var table = new List<byte>();
            Add("\0", rootDir);
            Add("AUDIO_TS", audioDir);
            Add("VIDEO_TS", videoDir);
            return [.. table];

            void Add(string name, int sector)
            {
                var entry = new byte[8 + RoundUp(name.Length, 2)];
                entry[0] = (byte)name.Length;
                if (littleEndian)
                {
                    U32(entry, 2, (uint)sector);
                    U16(entry, 6, 1);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(2), (uint)sector);
                    BinaryPrimitives.WriteUInt16BigEndian(entry.AsSpan(6), 1);
                }
                Encoding.ASCII.GetBytes(name).CopyTo(entry, 8);
                table.AddRange(entry);
            }
        }
    }

    private static byte[] IsoDirectory(int self, int parent,
        IEnumerable<(string Name, int Start, long Length, bool IsDirectory)> entries, DateTime now)
    {
        var data = new List<byte>();
        foreach (var (name, start, length, isDirectory) in entries)
        {
            var record = IsoRecord(name, start, length, isDirectory, now);
            var used = (data.Count + HeaderLength) % Sector;
            if (used + record.Length > Sector) // records may not cross sectors
                data.AddRange(new byte[Sector - used]);
            data.AddRange(record);
        }

        var size = RoundUp(data.Count + HeaderLength, Sector);
        var result = new byte[size];
        IsoRecord("\0", self, size, true, now).CopyTo(result, 0);
        IsoRecord("\x01", parent, Sector, true, now).CopyTo(result, HeaderLength / 2); // the root takes one sector
        data.CopyTo(result, HeaderLength);
        return result;
    }

    private const int HeaderLength = 80; // the "." and ".." records

    private static byte[] IsoRecord(string name, int start, long length, bool isDirectory, DateTime now)
    {
        // The last 6 bytes hold copy protection details; all zero means unprotected.
        var record = new byte[RoundUp(33 + name.Length, 2) + 6];
        record[0] = (byte)record.Length;
        Both32(record, 2, (uint)start);
        Both32(record, 10, checked((uint)length));
        record[18] = (byte)(now.Year - 1900);
        record[19] = (byte)now.Month;
        record[20] = (byte)now.Day;
        record[21] = (byte)now.Hour;
        record[22] = (byte)now.Minute;
        record[23] = (byte)now.Second;
        record[25] = (byte)(isDirectory ? 2 : 0);
        Both16(record, 28, 1);
        record[32] = (byte)name.Length;
        Encoding.ASCII.GetBytes(name).CopyTo(record, 33);
        return record;
    }

    // ── UDF volume structures (ECMA-167 part 3) ──────────────────────

    private static void WriteUdfVolume(Stream output, int totalSectors, int fileCount, DateTime now)
    {
        var partitionLength = totalSectors - PartitionStart - 1; // the last sector holds the second anchor

        foreach (var start in new[] { MainVolumeDescriptors, ReserveVolumeDescriptors })
        {
            var primary = new byte[512];
            U32(primary, 16, 1);
            DString(primary, 24, 32, VolumeName);
            U16(primary, 56, 1);
            U16(primary, 58, 1);
            U16(primary, 60, 2);
            U16(primary, 62, 2);
            U32(primary, 64, 1);
            U32(primary, 68, 1);
            // Starts with the time in a packed form, so that it differs between discs.
            var time = (uint)((now.Year - 1980) << 25 | now.Month << 21 | now.Day << 16 | now.Hour << 11 | now.Minute << 5 | now.Second / 2);
            DString(primary, 72, 128, $"{time:X8}{VolumeSetName}");
            CharSpec(primary, 200);
            CharSpec(primary, 264);
            Timestamp(primary, 376, now);
            ImplementationId(primary, 388);
            Write(primary, start, 1);

            var info = new byte[512];
            U32(info, 16, 2);
            EntityId(info, 20, "*UDF LV Info", 0x02, 0x01);
            CharSpec(info, 52);
            DString(info, 116, 128, VolumeName);
            ImplementationId(info, 352);
            Write(info, start + 1, 4);

            var partition = new byte[512];
            U32(partition, 16, 3);
            U16(partition, 20, 1); // space allocated
            partition[24] = 2; // protected: the contents identifier must not be changed
            EntityId(partition, 24, "+NSR02");
            U32(partition, 184, 1); // read-only
            U32(partition, 188, PartitionStart);
            U32(partition, 192, (uint)partitionLength);
            ImplementationId(partition, 196);
            Write(partition, start + 2, 5);

            var logical = new byte[446];
            U32(logical, 16, 4);
            CharSpec(logical, 20);
            DString(logical, 84, 128, VolumeName);
            U32(logical, 212, Sector);
            EntityId(logical, 216, "*OSTA UDF Compliant", 0x02, 0x01, 0x03); // UDF 1.02, write-protected
            LongExtent(logical, 248, 2 * Sector, UdfLayout.FileSet);
            U32(logical, 264, 6); // one 6-byte partition map
            U32(logical, 268, 1);
            ImplementationId(logical, 272);
            U32(logical, 432, 2 * Sector);
            U32(logical, 436, IntegritySector);
            logical[440] = 1;
            logical[441] = 6;
            U16(logical, 442, 1);
            Write(logical, start + 3, 6);

            var unallocated = new byte[24];
            U32(unallocated, 16, 5);
            Write(unallocated, start + 4, 7);

            Write(new byte[512], start + 5, 8);
        }

        var integrity = new byte[134];
        Timestamp(integrity, 16, now);
        U32(integrity, 28, 1); // closed
        U64(integrity, 40, (ulong)(UdfLayout.FirstUniqueId + fileCount + 2)); // next free unique ID
        U32(integrity, 72, 1);
        U32(integrity, 76, 46);
        U32(integrity, 84, (uint)partitionLength);
        ImplementationId(integrity, 88);
        U32(integrity, 120, (uint)fileCount);
        U32(integrity, 124, 3); // directories
        U16(integrity, 128, 0x0102);
        U16(integrity, 130, 0x0102);
        U16(integrity, 132, 0x0102);
        Write(integrity, IntegritySector, 9);
        Write(new byte[512], IntegritySector + 1, 8);

        foreach (var sector in new[] { AnchorSector, totalSectors - 1 })
        {
            var anchor = new byte[512];
            U32(anchor, 16, VolumeDescriptorSectors * Sector);
            U32(anchor, 20, MainVolumeDescriptors);
            U32(anchor, 24, VolumeDescriptorSectors * Sector);
            U32(anchor, 28, ReserveVolumeDescriptors);
            Write(anchor, sector, 2);
        }

        void Write(byte[] descriptor, int sector, ushort tag)
        {
            Tag(descriptor, tag, (uint)sector);
            WriteAt(output, sector, descriptor);
        }
    }

    // ── UDF files and directories (ECMA-167 part 4) ──────────────────

    /// <summary>Block numbers of the file system structures, counted from the partition start.</summary>
    private sealed class UdfLayout(int fileCount)
    {
        public const int FileSet = 0; // followed by a terminator
        public const int RootEntry = 2;
        public const int RootDirectory = 3;
        public const int AudioEntry = 4;
        public const int AudioDirectory = 5;
        public const int VideoEntry = 6;
        public const int VideoDirectory = 7;
        public const int FirstUniqueId = 16; // lower values are reserved

        // 40 bytes for the parent, then 52 for each 12-character name.
        public int VideoDirectorySectors { get; } = SectorsFor(40 + 52L * fileCount);
        public int FirstFileEntry => VideoDirectory + VideoDirectorySectors;
        public int BlockCount => FirstFileEntry + fileCount;
    }

    private static void WriteUdfFiles(Stream output, UdfLayout layout, List<DiscFile> files, DateTime now)
    {
        var fileSet = new byte[512];
        Timestamp(fileSet, 16, now);
        U16(fileSet, 28, 3);
        U16(fileSet, 30, 3);
        U32(fileSet, 32, 1);
        U32(fileSet, 36, 1);
        CharSpec(fileSet, 48);
        DString(fileSet, 112, 128, VolumeName);
        CharSpec(fileSet, 240);
        DString(fileSet, 304, 32, VolumeName);
        LongExtent(fileSet, 400, Sector, UdfLayout.RootEntry);
        EntityId(fileSet, 416, "*OSTA UDF Compliant", 0x02, 0x01, 0x03);
        WriteBlock(fileSet, UdfLayout.FileSet, 256);
        WriteBlock(new byte[512], UdfLayout.FileSet + 1, 8);

        const int audioId = UdfLayout.FirstUniqueId, videoId = audioId + 1, firstFileId = audioId + 2;

        WriteDirectory(UdfLayout.RootEntry, UdfLayout.RootDirectory, UdfLayout.RootEntry, uniqueId: 0, links: 3,
        [
            ("AUDIO_TS", UdfLayout.AudioEntry, audioId, true),
            ("VIDEO_TS", UdfLayout.VideoEntry, videoId, true),
        ]);
        WriteDirectory(UdfLayout.AudioEntry, UdfLayout.AudioDirectory, UdfLayout.RootEntry, audioId, links: 1, []);
        WriteDirectory(UdfLayout.VideoEntry, UdfLayout.VideoDirectory, UdfLayout.RootEntry, videoId, links: 1,
            files.Select((file, i) => (file.Name, layout.FirstFileEntry + i, firstFileId + i, false))
                .OrderBy(entry => entry.Name, StringComparer.Ordinal));

        for (var i = 0; i < files.Count; i++)
            WriteFileEntry(layout.FirstFileEntry + i, isDirectory: false, files[i].Length,
                files[i].Start - PartitionStart, firstFileId + i, links: 1);

        void WriteDirectory(int entryBlock, int dataBlock, int parentEntry, int uniqueId, ushort links,
            IEnumerable<(string Name, int Entry, int UniqueId, bool IsDirectory)> entries)
        {
            var data = new List<byte>();
            Add("", parentEntry, 0, 0x0A); // parent directory
            foreach (var entry in entries)
                Add(entry.Name, entry.Entry, entry.UniqueId, (byte)(entry.IsDirectory ? 0x02 : 0));

            WriteAt(output, PartitionStart + dataBlock, [.. data]);
            WriteFileEntry(entryBlock, isDirectory: true, data.Count, dataBlock, uniqueId, links);

            void Add(string name, int target, int id, byte characteristics)
            {
                var nameLength = name.Length == 0 ? 0 : name.Length + 1;
                var descriptor = new byte[RoundUp(38 + nameLength, 4)];
                U16(descriptor, 16, 1);
                descriptor[18] = characteristics;
                descriptor[19] = (byte)nameLength;
                LongExtent(descriptor, 20, Sector, target);
                U32(descriptor, 32, (uint)id);
                if (nameLength > 0)
                {
                    descriptor[38] = 8; // 8 bits per character
                    Encoding.ASCII.GetBytes(name).CopyTo(descriptor, 39);
                }
                Tag(descriptor, 257, (uint)(dataBlock + data.Count / Sector));
                data.AddRange(descriptor);
            }
        }

        void WriteFileEntry(int block, bool isDirectory, long length, int dataBlock, int uniqueId, ushort links)
        {
            var attributes = ExtendedAttributes(block);
            var entry = new byte[176 + attributes.Length + 8];
            U16(entry, 20, 4); // strategy
            U16(entry, 24, 1);
            entry[27] = (byte)(isDirectory ? 4 : 5);
            U16(entry, 34, 0x0230); // contiguous, archive, not relocatable
            U32(entry, 36, uint.MaxValue); // no owner
            U32(entry, 40, uint.MaxValue); // no group
            U32(entry, 44, 0x14A5); // everyone may read
            U16(entry, 48, links);
            U64(entry, 56, (ulong)length);
            U64(entry, 64, (ulong)SectorsFor(length));
            Timestamp(entry, 72, now);
            Timestamp(entry, 84, now);
            Timestamp(entry, 96, now);
            U32(entry, 108, 1);
            ImplementationId(entry, 128);
            U64(entry, 160, (ulong)uniqueId);
            U32(entry, 168, (uint)attributes.Length);
            U32(entry, 172, 8); // one allocation descriptor
            attributes.CopyTo(entry, 176);
            U32(entry, 176 + attributes.Length, (uint)length);
            U32(entry, 180 + attributes.Length, (uint)dataBlock);
            WriteBlock(entry, block, 261);
        }

        void WriteBlock(byte[] descriptor, int block, ushort tag)
        {
            Tag(descriptor, tag, (uint)block);
            WriteAt(output, PartitionStart + block, descriptor);
        }
    }

    /// <summary>
    /// The two attributes DVD-Video requires on every file: free space (none) and copy protection
    /// details (none). Each holds a checksum of its own header.
    /// </summary>
    private static byte[] ExtendedAttributes(int block)
    {
        const int freeSpace = 24, copyProtection = freeSpace + 52, end = copyProtection + 56;
        var data = new byte[end];
        Attribute(freeSpace, "*UDF FreeEASpace", 4);
        Attribute(copyProtection, "*UDF DVD CGMS Info", 8);

        var header = new byte[24];
        U32(header, 16, freeSpace); // where these attributes start
        U32(header, 20, end); // application attributes would start here
        Tag(header, 262, (uint)block);
        header.CopyTo(data, 0);
        return data;

        void Attribute(int offset, string id, int useLength)
        {
            U32(data, offset, 2048); // implementation use
            data[offset + 4] = 1;
            U32(data, offset + 8, (uint)(48 + useLength));
            U32(data, offset + 12, (uint)useLength);
            EntityId(data, offset + 16, id, 0x02, 0x01);
            ushort checksum = 0;
            foreach (var value in data.AsSpan(offset, 48))
                checksum += value;
            U16(data, offset + 48, checksum);
        }
    }

    // ── Field helpers (little-endian unless noted) ───────────────────

    private static int RoundUp(int value, int multiple) => (value + multiple - 1) / multiple * multiple;
    private static int SectorsFor(long bytes) => checked((int)((bytes + Sector - 1) / Sector));

    private static void WriteAt(Stream output, int sector, byte[] data)
    {
        output.Position = (long)sector * Sector;
        output.Write(data);
    }

    private static void U16(byte[] data, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), value);
    private static void U32(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
    private static void U64(byte[] data, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset), value);

    /// <summary>ISO 9660 stores numbers little-endian and then big-endian.</summary>
    private static void Both16(byte[] data, int offset, ushort value)
    {
        U16(data, offset, value);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset + 2), value);
    }

    private static void Both32(byte[] data, int offset, uint value)
    {
        U32(data, offset, value);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset + 4), value);
    }

    /// <summary>Space-padded text.</summary>
    private static void Ascii(byte[] data, int offset, int length, string text)
    {
        data.AsSpan(offset, length).Fill((byte)' ');
        Encoding.ASCII.GetBytes(text).CopyTo(data, offset);
    }

    /// <summary>UDF text field: encoding byte, characters, and the used length in the last byte.</summary>
    private static void DString(byte[] data, int offset, int length, string text)
    {
        data[offset] = 8;
        Encoding.ASCII.GetBytes(text).CopyTo(data, offset + 1);
        data[offset + length - 1] = (byte)(text.Length + 1);
    }

    private static void CharSpec(byte[] data, int offset) =>
        Encoding.ASCII.GetBytes("OSTA Compressed Unicode").CopyTo(data, offset + 1);

    private static void EntityId(byte[] data, int offset, string id, params ReadOnlySpan<byte> suffix)
    {
        Encoding.ASCII.GetBytes(id).CopyTo(data, offset + 1);
        suffix.CopyTo(data.AsSpan(offset + 24));
    }

    private static void ImplementationId(byte[] data, int offset) => EntityId(data, offset, "*TubeBurn");

    private static void LongExtent(byte[] data, int offset, int length, int block)
    {
        U32(data, offset, (uint)length);
        U32(data, offset + 4, (uint)block);
    }

    private static void Timestamp(byte[] data, int offset, DateTime utc)
    {
        U16(data, offset, 0x1000); // local time with a zero offset from UTC
        U16(data, offset + 2, (ushort)utc.Year);
        data[offset + 4] = (byte)utc.Month;
        data[offset + 5] = (byte)utc.Day;
        data[offset + 6] = (byte)utc.Hour;
        data[offset + 7] = (byte)utc.Minute;
        data[offset + 8] = (byte)utc.Second;
    }

    /// <summary>Fills in the 16-byte tag that starts every UDF descriptor. Call it last: it holds a CRC.</summary>
    private static void Tag(byte[] descriptor, ushort id, uint location)
    {
        U16(descriptor, 0, id);
        U16(descriptor, 2, 2);
        U16(descriptor, 8, Crc16(descriptor.AsSpan(16)));
        U16(descriptor, 10, (ushort)(descriptor.Length - 16));
        U32(descriptor, 12, location);
        byte sum = 0;
        for (var i = 0; i < 16; i++)
            sum += descriptor[i];
        descriptor[4] = sum;
    }

    private static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var value in data)
        {
            crc ^= (ushort)(value << 8);
            for (var bit = 0; bit < 8; bit++)
                crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1);
        }
        return crc;
    }
}
