using System.Buffers.Binary;

namespace TubeBurn.BlurayAuthoring;

/// <summary>
/// The clip information file (.clpi) that describes one stream file: what it contains, when it plays,
/// and where its pictures start.
/// </summary>
internal sealed class ClipInfo
{
    public const int GraphicsPid = 0x1400;
    private const byte GraphicsStreamType = 0x91;
    private const int PacketCountOffset = 56;

    private readonly byte[] _data;

    private ClipInfo(byte[] data)
    {
        _data = data;
        if (data.Length < 60 || !data.AsSpan(0, 4).SequenceEqual("HDMV"u8))
            throw new InvalidDataException("This is not a Blu-ray clip information file.");

        var sequence = Address(8);
        if (data[sequence + 5] != 1 || data[sequence + 10] != 1)
            throw new InvalidDataException("Clips with more than one time sequence are not supported.");
        StartTime = ReadU32(sequence + 18);
        EndTime = ReadU32(sequence + 22);

        var program = Address(12);
        var streams = new List<ClipStream>();
        var position = program + 14;
        for (var i = 0; i < data[program + 12]; i++)
        {
            var length = data[position + 2];
            streams.Add(new ClipStream(ReadU16(position), data.AsSpan(position + 3, length).ToArray()));
            position += 3 + length;
        }
        Streams = streams;
    }

    /// <summary>Playback times in 45 kHz units, as playlists use them.</summary>
    public uint StartTime { get; }
    public uint EndTime { get; }
    public IReadOnlyList<ClipStream> Streams { get; }

    public static ClipInfo Parse(byte[] data) => new(data);

    public byte[] ToArray() => (byte[])_data.Clone();

    /// <summary>
    /// Describes the same clip after menu graphics were added to its stream.
    /// <paramref name="mapPacket"/> gives a packet's new position from its old one.
    /// </summary>
    public ClipInfo WithGraphics(int packetCount, Func<int, int> mapPacket)
    {
        var program = Address(12);
        var index = Address(16);
        var marks = Address(20);

        var programInfo = new ByteWriter()
            .Bytes(_data.AsSpan(program + 4, 8)).U8(_data[program + 12] + 1).U8(_data[program + 13])
            .Bytes(_data.AsSpan(program + 14, (int)ReadU32(program) - 10))
            .U16(GraphicsPid)
            .Sized8(new ByteWriter().U8(GraphicsStreamType).Ascii("eng").U8(0).Ascii("000000000000").Zeros(4));

        var result = new ByteWriter().Bytes(_data.AsSpan(0, program)).Sized32(programInfo);
        while (result.Length % 4 != 0)
            result.U8(0);
        result.PatchU32(PacketCountOffset, (uint)packetCount);
        result.PatchU32(16, (uint)result.Length);
        result.Sized32(RebuildPictureIndex(index, mapPacket));
        result.PatchU32(20, (uint)result.Length);
        if (Address(24) is > 0 and var extension)
            result.PatchU32(24, (uint)(result.Length + extension - marks)); // extension data follows the marks
        result.Bytes(_data.AsSpan(marks));
        return new ClipInfo(result.ToArray());
    }

    private ByteWriter RebuildPictureIndex(int index, Func<int, int> mapPacket)
    {
        // Times and positions are stored as coarse entries that each cover a run of fine entries.
        var map = index + 6;
        if (_data[map + 1] != 1)
            throw new InvalidDataException("Expected one indexed video stream.");
        var pid = ReadU16(map + 2);
        var counts = ((ulong)ReadU32(map + 4) << 16) | (uint)ReadU16(map + 8); // 10 reserved, 4 type, 16 coarse, 18 fine
        var coarseCount = (int)((counts >> 18) & 0xFFFF);
        var fineCount = (int)(counts & 0x3FFFF);
        var table = map + (int)ReadU32(map + 10);
        var fineTable = table + (int)ReadU32(table);

        var coarse = new ByteWriter();
        var fine = new ByteWriter();
        var newCoarseCount = 0;
        (uint Time, int Packets) previous = default;
        for (int i = 0, group = 0; i < fineCount; i++)
        {
            while (group + 1 < coarseCount && ReadU32(table + 4 + (group + 1) * 8) >> 14 <= i)
                group++;
            var time = ReadU32(table + 4 + group * 8) & 0x3FFF;
            var entry = ReadU32(fineTable + i * 4);
            var oldPacket = (int)((ReadU32(table + 8 + group * 8) & 0xFFFE0000) | (entry & 0x1FFFF));
            var packet = mapPacket(oldPacket);

            // The entry also says roughly how far its picture reaches, which the added packets extend.
            var reach = Math.Min((entry >> 28) & 7, 7);
            if (reach is > 0 and < 7 && packet - oldPacket < mapPacket(oldPacket + 1024) - (oldPacket + 1024))
                reach++;

            if (newCoarseCount == 0 || previous != (time, packet >> 17))
            {
                coarse.U32((uint)i << 14 | time).U32((uint)packet);
                newCoarseCount++;
                previous = (time, packet >> 17);
            }
            fine.U32((entry & 0x8FFE0000) | reach << 28 | ((uint)packet & 0x1FFFF));
        }

        var newCounts = (counts & ~(0xFFFFUL << 18)) | (ulong)newCoarseCount << 18;
        return new ByteWriter()
            .Bytes(_data.AsSpan(index + 4, 2)).U8(0).U8(1)
            .U16(pid).U32((uint)(newCounts >> 16)).U16((int)(newCounts & 0xFFFF)).U32(14)
            .U32((uint)(4 + coarse.Length)).Bytes(coarse.ToArray()).Bytes(fine.ToArray());
    }

    private int Address(int offset) => (int)ReadU32(offset);
    private uint ReadU32(int offset) => BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(offset));
    private int ReadU16(int offset) => BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(offset));
}

/// <summary>One stream of a clip; <paramref name="Attributes"/> starts with the coding type.</summary>
internal sealed record ClipStream(int Pid, byte[] Attributes)
{
    public byte CodingType => Attributes[0];
}
