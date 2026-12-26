using System.Text;
using static TubeBurn.DvdAuthoring.UdfFields;

namespace TubeBurn.BlurayAuthoring;

/// <summary>
/// Writes a Blu-ray disc image: UDF 2.50, which BD-ROM players require. Unlike on DVDs, the file
/// system's own structures live in a "metadata partition" that is stored twice, at the start and the
/// end of the disc.
/// </summary>
public static class BlurayImageWriter
{
    /// <summary>What a single-layer disc holds.</summary>
    private const long DiscBytes = 25_025_314_816;

    // Everything is aligned to the 64 KB blocks that Blu-ray discs are written in.
    private const int Cluster = 32;
    private const int MainVolumeDescriptors = 32;
    private const int IntegritySector = 64;
    private const int AnchorSector = 256; // imposed by UDF, as is the copy 256 sectors before the end
    private const int PartitionStart = 288;
    private const int VolumeDescriptorSectors = 16;

    private const int MetadataEntry = 0;       // blocks of the main partition
    private const int MetadataStart = Cluster;
    private const ushort MetadataPartition = 1;
    private const ushort TagVersion = 3;
    private const uint MaxExtent = (1u << 30) - Sector;
    private const int FirstUniqueId = 16;
    private const string MappingName = "*UDF Unique ID Mapping Data";

    private enum NodeType : byte { Directory = 4, File = 5, StreamDirectory = 13, RealTimeFile = 249, Metadata = 250, MetadataMirror = 251 }

    private sealed class Node(string name, NodeType type, Node? parent, string? sourcePath = null)
    {
        public string Name { get; } = name;
        public NodeType Type { get; } = type;
        public Node Parent => parent ?? this;
        public string? SourcePath { get; } = sourcePath;
        public List<Node> Children { get; } = [];
        public bool IsDirectory => Type is NodeType.Directory or NodeType.StreamDirectory;
        public long Length { get; set; }
        public int Entry { get; set; }    // block of its file entry, in the metadata partition
        public int Data { get; set; }     // block of its contents; directories: metadata partition, files: main partition
        public int UniqueId { get; set; }

        public IEnumerable<Node> WithDescendants() => Children.SelectMany(child => child.WithDescendants()).Prepend(this);
    }

    /// <summary>Builds the image from the BDMV and CERTIFICATE folders in <paramref name="discRoot"/>.</summary>
    /// <param name="consumeFiles">Deletes each file once it is in the image, to save disk space.</param>
    public static void Write(
        string discRoot, string imagePath, string volumeName, CancellationToken cancellationToken, bool consumeFiles = false)
    {
        var name = new string(volumeName.Where(c => c is >= ' ' and <= '~').Take(30).ToArray()).Trim();
        new Writer(discRoot, name.Length > 0 ? name : "Blu-ray").Write(imagePath, consumeFiles, cancellationToken);
    }

    private sealed class Writer
    {
        private readonly string _volumeName;
        private readonly DateTime _now = DateTime.UtcNow;
        private readonly Node _root = new("", NodeType.Directory, null);
        private readonly Node _streams = new("", NodeType.StreamDirectory, null);
        private readonly List<Node> _nodes;  // files and directories other than the root
        private readonly List<Node> _files;  // in disc order
        private readonly int _metadataBlocks;
        private readonly int _mirrorEntry;
        private readonly int _partitionBlocks;

        public Writer(string discRoot, string volumeName)
        {
            _volumeName = volumeName;
            foreach (var folder in new[] { "BDMV", "CERTIFICATE" })
                AddDirectory(_root, new DirectoryInfo(Path.Combine(discRoot, folder)));
            _nodes = _root.WithDescendants().Skip(1).ToList();
            for (var i = 0; i < _nodes.Count; i++)
                _nodes[i].UniqueId = FirstUniqueId + i;
            var mapping = new Node(MappingName, NodeType.File, _streams) { Length = 48 + 16L * _nodes.Count };
            _streams.Children.Add(mapping);

            // Metadata: file set descriptor, its terminator, then every entry followed by its directory data.
            var block = 2;
            foreach (var node in _root.WithDescendants().Concat(_streams.WithDescendants()))
            {
                node.Entry = block++;
                if (!node.IsDirectory)
                    continue;
                node.Length = 40 + node.Children.Sum(child => (long)EntryLength(child.Name));
                node.Data = block;
                block += SectorsFor(node.Length);
            }
            _metadataBlocks = RoundUp(block, Cluster);

            // Small files first, so that players find the menus and playlists quickly.
            _files = [mapping, .. _nodes.Where(node => !node.IsDirectory).OrderBy(node => node.Type == NodeType.RealTimeFile)];
            block = MetadataStart + _metadataBlocks;
            foreach (var file in _files)
            {
                if (file.Type == NodeType.RealTimeFile)
                    block = RoundUp(block, Cluster);
                file.Data = block;
                block = checked(block + SectorsFor(file.Length));
            }
            _mirrorEntry = RoundUp(block, Cluster);
            _partitionBlocks = _mirrorEntry + Cluster + _metadataBlocks;
        }

        private static void AddDirectory(Node parent, DirectoryInfo directory)
        {
            var node = new Node(directory.Name, NodeType.Directory, parent);
            parent.Children.Add(node);
            foreach (var file in directory.GetFiles().Where(file => !file.Name.StartsWith('.')).OrderBy(file => file.Name, StringComparer.Ordinal))
            {
                var type = file.Extension.Equals(".m2ts", StringComparison.OrdinalIgnoreCase) ? NodeType.RealTimeFile : NodeType.File;
                node.Children.Add(new Node(file.Name, type, node, file.FullName) { Length = file.Length });
            }
            foreach (var child in directory.GetDirectories().OrderBy(child => child.Name, StringComparer.Ordinal))
                AddDirectory(node, child);
        }

        public void Write(string imagePath, bool consumeFiles, CancellationToken cancellationToken)
        {
            // After the partition: spare block, second set of volume descriptors, and two anchors 256 apart.
            var reserveDescriptors = PartitionStart + _partitionBlocks + Cluster;
            var totalSectors = reserveDescriptors + 256;
            var totalBytes = (long)totalSectors * Sector;
            if (totalBytes > DiscBytes)
            {
                throw new InvalidDataException(
                    $"With its menus, this disc needs {totalBytes / 1e9:0.00} GB, but a Blu-ray holds {DiscBytes / 1e9:0.00} GB. " +
                    "Remove a video or lower the bitrate.");
            }

            var temporaryPath = imagePath + ".tmp";
            try
            {
                using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                {
                    output.SetLength(totalBytes); // unwritten sectors read as zero
                    WriteVolume(output, reserveDescriptors, totalSectors);
                    WriteFileEntry(output, PartitionStart, MetadataEntry, NodeType.Metadata, MetadataLength, MetadataStart, 0, 0);
                    WriteFileEntry(output, PartitionStart, _mirrorEntry, NodeType.MetadataMirror, MetadataLength, _mirrorEntry + Cluster, 0, 0);
                    WriteMetadata(output, PartitionStart + MetadataStart);
                    WriteMetadata(output, PartitionStart + _mirrorEntry + Cluster);
                    WriteAt(output, PartitionStart + _files[0].Data, UniqueIdMapping());
                    foreach (var file in _files.Skip(1))
                    {
                        CopyFile(output, file, cancellationToken);
                        if (consumeFiles)
                            File.Delete(file.SourcePath!);
                    }
                }

                File.Move(temporaryPath, imagePath, overwrite: true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        private long MetadataLength => (long)_metadataBlocks * Sector;

        private static void CopyFile(Stream output, Node file, CancellationToken cancellationToken)
        {
            using var input = File.OpenRead(file.SourcePath!);
            output.Position = (long)(PartitionStart + file.Data) * Sector;
            var buffer = new byte[1 << 20];
            for (var remaining = file.Length; remaining > 0;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0)
                    throw new EndOfStreamException($"{file.Name} became shorter while the image was written.");
                output.Write(buffer, 0, read);
                remaining -= read;
            }
        }

        // ── Volume structures (ECMA-167 part 3) ──────────────────────

        private void WriteVolume(Stream output, int reserveDescriptors, int totalSectors)
        {
            foreach (var (id, index) in new[] { "BEA01", "NSR03", "TEA01" }.Select((id, index) => (id, index)))
            {
                var structure = new byte[Sector];
                Encoding.ASCII.GetBytes(id).CopyTo(structure, 1);
                structure[6] = 1;
                WriteAt(output, 16 + index, structure);
            }

            foreach (var start in new[] { MainVolumeDescriptors, reserveDescriptors })
            {
                var primary = new byte[512];
                DString(primary, 24, 32, _volumeName);
                U16(primary, 56, 1);
                U16(primary, 58, 1);
                U16(primary, 60, 2);
                U16(primary, 62, 2);
                U32(primary, 64, 1);
                U32(primary, 68, 1);
                // Starts with the time, so that it differs between discs.
                DString(primary, 72, 128, $"{(uint)new DateTimeOffset(_now).ToUnixTimeSeconds():X8}        {_volumeName}");
                CharSpec(primary, 200);
                CharSpec(primary, 264);
                Timestamp(primary, 376, _now);
                ImplementationId(primary, 388);
                U16(primary, 488, 1);
                WriteDescriptor(primary, start, 1);

                var info = new byte[512];
                U32(info, 16, 1);
                EntityId(info, 20, "*UDF LV Info", 0x50, 0x02);
                CharSpec(info, 52);
                DString(info, 116, 128, _volumeName);
                ImplementationId(info, 352);
                WriteDescriptor(info, start + 1, 4);

                var partition = new byte[512];
                U32(partition, 16, 2);
                U16(partition, 20, 1); // space allocated
                EntityId(partition, 24, "+NSR03");
                U32(partition, 184, 1); // read-only
                U32(partition, 188, PartitionStart);
                U32(partition, 192, (uint)_partitionBlocks);
                ImplementationId(partition, 196);
                WriteDescriptor(partition, start + 2, 5);

                var logical = new byte[510];
                U32(logical, 16, 3);
                CharSpec(logical, 20);
                DString(logical, 84, 128, _volumeName);
                U32(logical, 212, Sector);
                EntityId(logical, 216, "*OSTA UDF Compliant", 0x50, 0x02, 0x03); // UDF 2.50, write-protected
                LongExtent(logical, 248, 2 * Sector, 0, MetadataPartition);      // the file set descriptor
                U32(logical, 264, 70);                                           // two partition maps
                U32(logical, 268, 2);
                ImplementationId(logical, 272);
                U32(logical, 432, VolumeDescriptorSectors * Sector);
                U32(logical, 436, IntegritySector);
                logical[440] = 1;
                logical[441] = 6;
                U16(logical, 442, 1);
                logical[446] = 2;
                logical[447] = 64;
                EntityId(logical, 450, "*UDF Metadata Partition", 0x50, 0x02);
                U16(logical, 482, 1);
                U32(logical, 486, MetadataEntry);
                U32(logical, 490, (uint)_mirrorEntry);
                U32(logical, 494, uint.MaxValue); // no bitmap: the disc is read-only
                U32(logical, 498, Cluster);
                U16(logical, 502, Cluster);
                logical[504] = 1;                 // the mirror is a full copy
                WriteDescriptor(logical, start + 3, 6);

                var unallocated = new byte[24];
                U32(unallocated, 16, 4);
                WriteDescriptor(unallocated, start + 4, 7);
                WriteDescriptor(new byte[512], start + 5, 8);
            }

            var integrity = new byte[142];
            Timestamp(integrity, 16, _now);
            U32(integrity, 28, 1); // closed
            U64(integrity, 40, (ulong)(FirstUniqueId + _nodes.Count));
            U32(integrity, 72, 2);
            U32(integrity, 76, 46);
            U32(integrity, 88, (uint)_partitionBlocks);
            U32(integrity, 92, (uint)_metadataBlocks);
            ImplementationId(integrity, 96);
            U32(integrity, 128, (uint)_nodes.Count(node => !node.IsDirectory));
            U32(integrity, 132, (uint)_nodes.Count(node => node.IsDirectory) + 1);
            U16(integrity, 136, 0x0250);
            U16(integrity, 138, 0x0250);
            U16(integrity, 140, 0x0250);
            WriteDescriptor(integrity, IntegritySector, 9);
            WriteDescriptor(new byte[512], IntegritySector + 1, 8);

            foreach (var sector in new[] { AnchorSector, totalSectors - 257, totalSectors - 1 })
            {
                var anchor = new byte[512];
                U32(anchor, 16, VolumeDescriptorSectors * Sector);
                U32(anchor, 20, MainVolumeDescriptors);
                U32(anchor, 24, VolumeDescriptorSectors * Sector);
                U32(anchor, 28, (uint)reserveDescriptors);
                WriteDescriptor(anchor, sector, 2);
            }

            void WriteDescriptor(byte[] descriptor, int sector, ushort tag)
            {
                Tag(descriptor, tag, (uint)sector, TagVersion);
                WriteAt(output, sector, descriptor);
            }
        }

        // ── Files and directories (ECMA-167 part 4) ──────────────────

        /// <summary>Writes one copy of the metadata partition, which starts at <paramref name="firstSector"/>.</summary>
        private void WriteMetadata(Stream output, int firstSector)
        {
            var fileSet = new byte[512];
            Timestamp(fileSet, 16, _now);
            U16(fileSet, 28, 3);
            U16(fileSet, 30, 3);
            U32(fileSet, 32, 1);
            U32(fileSet, 36, 1);
            CharSpec(fileSet, 48);
            DString(fileSet, 112, 128, _volumeName);
            CharSpec(fileSet, 240);
            DString(fileSet, 304, 32, _volumeName);
            LongExtent(fileSet, 400, Sector, _root.Entry, MetadataPartition);
            EntityId(fileSet, 416, "*OSTA UDF Compliant", 0x50, 0x02, 0x03);
            LongExtent(fileSet, 464, Sector, _streams.Entry, MetadataPartition);
            Tag(fileSet, 256, 0, TagVersion);
            WriteAt(output, firstSector, fileSet);
            var terminator = new byte[512];
            Tag(terminator, 8, 1, TagVersion);
            WriteAt(output, firstSector + 1, terminator);

            foreach (var node in _root.WithDescendants().Concat(_streams.WithDescendants()))
            {
                var links = node.IsDirectory ? 1 + node.Children.Count(child => child.IsDirectory) : 1;
                WriteFileEntry(output, firstSector, node.Entry, node.Type, node.Length, node.Data, node.UniqueId, links, node.Parent == _streams && !node.IsDirectory);
                if (node.IsDirectory)
                    WriteAt(output, firstSector + node.Data, DirectoryData(node));
            }
        }

        private static byte[] DirectoryData(Node directory)
        {
            var data = new List<byte>();
            Add("", directory.Parent, 0x0A);
            foreach (var child in directory.Children)
                Add(child.Name, child, child.IsDirectory ? 0x02 : directory.Type == NodeType.StreamDirectory ? 0x10 : 0);
            return [.. data];

            void Add(string name, Node target, int characteristics)
            {
                var descriptor = new byte[EntryLength(name)];
                U16(descriptor, 16, 1);
                descriptor[18] = (byte)characteristics;
                LongExtent(descriptor, 20, Sector, target.Entry, MetadataPartition);
                U32(descriptor, 32, (uint)target.UniqueId);
                if (name.Length > 0)
                {
                    descriptor[19] = (byte)(name.Length + 1);
                    descriptor[38] = 8; // 8 bits per character
                    Encoding.ASCII.GetBytes(name).CopyTo(descriptor, 39);
                }
                Tag(descriptor, 257, (uint)(directory.Data + data.Count / Sector), TagVersion);
                data.AddRange(descriptor);
            }
        }

        private static int EntryLength(string name) => RoundUp(38 + (name.Length == 0 ? 0 : name.Length + 1), 4);

        private void WriteFileEntry(
            Stream output, int partitionSector, int block, NodeType type, long length, int dataBlock, int uniqueId, int links, bool isNamedStream = false)
        {
            // Files live in the main partition, but their entries in the metadata partition, so files need
            // "long" extents that name the partition. An extent holds at most 1 GB.
            var usesLongExtents = type is NodeType.File or NodeType.RealTimeFile;
            var extents = new List<byte>();
            for (long done = 0; done < length;)
            {
                var part = (uint)Math.Min(MaxExtent, length - done);
                var extent = new byte[usesLongExtents ? 16 : 8];
                U32(extent, 0, part);
                U32(extent, 4, (uint)(dataBlock + done / Sector));
                extents.AddRange(extent);
                done += part;
            }

            var entry = new byte[216 + extents.Count];
            if (entry.Length > Sector)
                throw new InvalidDataException("A video is too large for a Blu-ray disc.");
            U16(entry, 20, 4); // strategy
            U16(entry, 24, 1);
            entry[27] = (byte)type;
            U16(entry, 34, (ushort)(0x20 | (usesLongExtents ? 1 : 0) | (isNamedStream ? 0x2000 : 0))); // archive
            U32(entry, 36, uint.MaxValue); // no owner
            U32(entry, 40, uint.MaxValue); // no group
            U32(entry, 44, type switch
            {
                NodeType.Metadata or NodeType.MetadataMirror => 0u,
                NodeType.File or NodeType.RealTimeFile => 0x1084u, // everyone may read
                _ => 0x14A5u,                                      // and open directories
            });
            U16(entry, 48, (ushort)links);
            U64(entry, 56, (ulong)length);
            U64(entry, 64, (ulong)length);
            U64(entry, 72, (ulong)SectorsFor(length));
            foreach (var offset in new[] { 80, 92, 104, 116 })
                Timestamp(entry, offset, _now);
            U32(entry, 128, 1);
            ImplementationId(entry, 168);
            U64(entry, 200, (ulong)uniqueId);
            U32(entry, 212, (uint)extents.Count);
            extents.CopyTo(entry, 216);
            Tag(entry, 266, (uint)block, TagVersion);
            WriteAt(output, partitionSector + block, entry);
        }

        /// <summary>A table UDF 2.50 keeps for finding a file by its number.</summary>
        private byte[] UniqueIdMapping()
        {
            var data = new byte[48 + 16 * _nodes.Count];
            ImplementationId(data, 0);
            U32(data, 36, (uint)_nodes.Count);
            for (var i = 0; i < _nodes.Count; i++)
            {
                U32(data, 48 + i * 16, (uint)_nodes[i].UniqueId);
                U32(data, 52 + i * 16, (uint)_nodes[i].Parent.Entry);
                U32(data, 56 + i * 16, (uint)_nodes[i].Entry);
                U16(data, 60 + i * 16, MetadataPartition);
                U16(data, 62 + i * 16, MetadataPartition);
            }
            return data;
        }
    }
}
