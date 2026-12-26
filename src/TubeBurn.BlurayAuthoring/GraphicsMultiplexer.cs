using System.Buffers.Binary;

namespace TubeBurn.BlurayAuthoring;

/// <summary>
/// Adds a menu graphics stream to a finished Blu-ray clip (192-byte packets: arrival time + transport
/// packet). Existing packets keep their order. Those that arrive too soon after another one wait briefly,
/// which makes room for the graphics and keeps the stream within the data rate that players can read.
/// </summary>
internal static class GraphicsMultiplexer
{
    private const int PacketSize = 192;
    private const int UnitPackets = 32;         // stream files consist of 6144-byte units
    private const int BufferPackets = 16384;    // 3 MB
    private const int ProgramMapPid = 0x100;
    private const int ArrivalMask = 0x3FFFFFFF;
    private const int GraphicsSpacing = 2700;   // 27 MHz ticks: at most 16 Mbit/s for graphics
    private const int MinimumSpacing = 846;     // and at most 48 Mbit/s for the whole stream
    private const int ArrivalMargin = 90;       // 1 ms between the last byte of a segment and its decoding
    private const int PixelsPerSecond = 16_000_000;    // decoder speed that players guarantee
    private const int TransferPerSecond = 32_000_000;  // drawing speed, likewise

    /// <summary>Writes the clip with its graphics to <paramref name="output"/> and returns its new description.</summary>
    public static ClipInfo Add(
        Stream input, Stream output, ClipInfo info, IReadOnlyList<GraphicsSegment> segments, CancellationToken cancellationToken)
    {
        var packetCount = checked((int)(input.Length / PacketSize));
        var end = ReadPackets(input, Math.Max(0, packetCount - BufferPackets), packetCount);
        for (var i = end.Length / PacketSize - 1; i >= 0 && Pid(end, i) == 0x1FFF; i--)
            packetCount--; // padding is added again below

        // The graphics belong to the first picture, so there must be room for them near the start.
        var head = ReadPackets(input, 0, Math.Min(packetCount, BufferPackets));
        var headCount = head.Length / PacketSize;
        long clock = 0;
        var clockPacket = Enumerable.Range(0, headCount).First(i => TryReadClock(head, i, out clock));

        // Reserve a slot for every graphics packet, then derive each segment's times from its arrival.
        var lengths = segments.Select(segment => (PesHeaderLength(segment) + segment.Data.Length + 183) / 184).ToList();
        var slots = FindSlots(head, clockPacket, headCount, lengths.Sum());
        var graphics = Packetize(segments, lengths, slots, clock, (long)info.StartTime * 2);

        var added = 0;
        var pacer = new Pacer(Arrival(head, 0));
        for (var start = 0; start < packetCount; start += BufferPackets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var packets = ReadPackets(input, start, Math.Min(packetCount, start + BufferPackets));
            for (var i = 0; i < packets.Length / PacketSize; i++)
            {
                var packet = packets.AsSpan(i * PacketSize, PacketSize);
                if (Pid(packets, i) == ProgramMapPid)
                    AnnounceGraphics(packet[4..]);
                Delay(packet, pacer.Next(Arrival(packets, i)));
                output.Write(packet);
                for (; added < graphics.Count && slots[added].After == start + i; added++)
                {
                    pacer.Insert(slots[added].Time);
                    BinaryPrimitives.WriteUInt32BigEndian(graphics[added], (uint)(slots[added].Time & ArrivalMask));
                    output.Write(graphics[added]);
                }
            }
        }

        var total = packetCount + graphics.Count;
        for (; total % UnitPackets != 0; total++)
        {
            var padding = new byte[PacketSize];
            padding.AsSpan().Fill(0xFF);
            pacer.Insert(pacer.Time + GraphicsSpacing);
            BinaryPrimitives.WriteUInt32BigEndian(padding, (uint)(pacer.Time & ArrivalMask));
            ((ReadOnlySpan<byte>)[0x47, 0x1F, 0xFF, 0x10]).CopyTo(padding.AsSpan(4));
            output.Write(padding);
        }

        return info.WithGraphics(total, old => old + slots.Count(slot => slot.After < old));
    }

    private static byte[] ReadPackets(Stream input, int from, int to)
    {
        var packets = new byte[(to - from) * PacketSize];
        input.Position = (long)from * PacketSize;
        input.ReadExactly(packets);
        return packets;
    }

    /// <summary>
    /// Times packets so that none follows another too closely. Arrival times wrap around every 40 seconds
    /// in the file, but not here.
    /// </summary>
    private sealed class Pacer(int firstArrival)
    {
        private long _original = firstArrival;

        public long Time { get; private set; } = firstArrival - MinimumSpacing;

        /// <summary>Schedules the next packet of the clip and returns by how much it is late.</summary>
        public long Next(int arrival)
        {
            _original = PeekOriginal(arrival);
            Time = Math.Max(_original, Time + MinimumSpacing);
            return Time - _original;
        }

        public long PeekOriginal(int arrival) => _original + ((arrival - _original) & ArrivalMask);

        public void Insert(long time) => Time = time;
    }

    /// <summary>Moves a packet's arrival time, and the clock value it may carry, by some 27 MHz ticks.</summary>
    private static void Delay(Span<byte> packet, long ticks)
    {
        if (ticks == 0)
            return;
        var header = BinaryPrimitives.ReadUInt32BigEndian(packet);
        BinaryPrimitives.WriteUInt32BigEndian(packet, header & ~(uint)ArrivalMask | (uint)((header + ticks) & ArrivalMask));

        var transport = packet[4..];
        if ((transport[3] & 0x20) == 0 || transport[4] < 7 || (transport[5] & 0x10) == 0)
            return;
        var baseClock = (long)BinaryPrimitives.ReadUInt32BigEndian(transport[6..]) << 1 | (uint)transport[10] >> 7;
        var clock = baseClock * 300 + ((transport[10] & 1) << 8 | transport[11]) + ticks;
        baseClock = clock / 300 & 0x1FFFFFFFF;
        var extension = (int)(clock % 300);
        BinaryPrimitives.WriteUInt32BigEndian(transport[6..], (uint)(baseClock >> 1));
        transport[10] = (byte)((baseClock & 1) << 7 | 0x7E | (uint)extension >> 8);
        transport[11] = (byte)extension;
    }

    /// <summary>
    /// Chooses after which packet each graphics packet goes, and when it arrives. Clip times start at
    /// <paramref name="firstPacket"/>, the first one that carries the clock.
    /// </summary>
    private static List<(int After, long Time, long SinceClock)> FindSlots(byte[] stream, int firstPacket, int packetCount, int needed)
    {
        var slots = new List<(int, long, long)>(needed);
        var pacer = new Pacer(Arrival(stream, 0));
        var clockTime = 0L;
        var nextGraphics = 0L;
        for (var i = 0; i + 1 < packetCount && slots.Count < needed; i++)
        {
            pacer.Next(Arrival(stream, i));
            if (i < firstPacket)
                continue;
            if (i == firstPacket)
                clockTime = nextGraphics = pacer.Time;

            var following = pacer.PeekOriginal(Arrival(stream, i + 1));
            while (slots.Count < needed)
            {
                // Use the gap before the next packet, or if it is graphics' turn already, delay that packet.
                var time = Math.Max(pacer.Time + MinimumSpacing, nextGraphics);
                if (time > pacer.Time + MinimumSpacing && time + MinimumSpacing > following)
                    break;
                pacer.Insert(time);
                nextGraphics = time + GraphicsSpacing;
                slots.Add((i, time, time - clockTime));
            }
        }
        return slots.Count == needed ? slots : throw TooLarge();
    }

    private static List<byte[]> Packetize(
        IReadOnlyList<GraphicsSegment> segments, List<int> lengths, List<(int After, long Time, long SinceClock)> slots,
        long clock, long showTime)
    {
        var packets = new List<byte[]>(slots.Count);
        var counter = 0;
        long decoderFree = 0;
        for (var s = 0; s < segments.Count; s++)
        {
            var segment = segments[s];
            var complete = clock + slots[packets.Count + lengths[s] - 1].SinceClock / 300 + ArrivalMargin;

            // Decoding starts once the segment is there and the previous one is done.
            var decode = Math.Max(complete, decoderFree);
            var done = decode + CeilDiv(segment.DecodedPixels * 90_000L, PixelsPerSecond);
            decoderFree = done;
            var isComposition = segment.Type == InteractiveGraphics.CompositionSegment;
            var pes = BuildPes(segment, isComposition ? showTime : done, decode);

            for (var offset = 0; offset < pes.Length; offset += 184)
            {
                var payload = pes.AsSpan(offset, Math.Min(184, pes.Length - offset));
                packets.Add(BuildPacket(payload, offset == 0, counter++ & 15));
            }
        }

        const long drawing = InteractiveGraphics.FrameWidth * InteractiveGraphics.FrameHeight * 90_000L / TransferPerSecond;
        return decoderFree + drawing <= showTime ? packets : throw TooLarge();
    }

    private static byte[] BuildPacket(ReadOnlySpan<byte> payload, bool isStart, int counter)
    {
        var packet = new byte[PacketSize];
        packet[4] = 0x47;
        packet[5] = (byte)((isStart ? 0x40 : 0) | ClipInfo.GraphicsPid >> 8);
        packet[6] = ClipInfo.GraphicsPid & 0xFF;
        var stuffing = 184 - payload.Length;
        packet[7] = (byte)((stuffing > 0 ? 0x30 : 0x10) | counter);
        if (stuffing > 0)
        {
            packet[8] = (byte)(stuffing - 1);
            if (stuffing > 1)
                packet.AsSpan(10, stuffing - 2).Fill(0xFF);
        }
        payload.CopyTo(packet.AsSpan(8 + stuffing));
        return packet;
    }

    private static bool HasDecodeTime(GraphicsSegment segment) =>
        segment.Type is InteractiveGraphics.CompositionSegment or InteractiveGraphics.ObjectSegment;

    private static int PesHeaderLength(GraphicsSegment segment) => HasDecodeTime(segment) ? 19 : 14;

    private static byte[] BuildPes(GraphicsSegment segment, long presentation, long decode)
    {
        var hasDecode = HasDecodeTime(segment);
        var timeLength = hasDecode ? 10 : 5;
        var pes = new ByteWriter().U24(1).U8(0xBD).U16(3 + timeLength + segment.Data.Length)
            .U8(0x81).U8(hasDecode ? 0xC0 : 0x80).U8(timeLength);
        WriteTime(pes, hasDecode ? 3 : 2, presentation);
        if (hasDecode)
            WriteTime(pes, 1, decode);
        return pes.Bytes(segment.Data).ToArray();
    }

    private static void WriteTime(ByteWriter writer, int prefix, long time) => writer
        .U8(prefix << 4 | (int)(time >> 30 & 7) << 1 | 1)
        .U16((int)(time >> 15 & 0x7FFF) << 1 | 1)
        .U16((int)(time & 0x7FFF) << 1 | 1);

    /// <summary>Lists the graphics stream in a program map packet.</summary>
    private static void AnnounceGraphics(Span<byte> packet)
    {
        var section = packet[5..]; // 4-byte header, pointer field 0
        if ((packet[3] & 0x30) != 0x10 || packet[4] != 0 || section[0] != 2)
            throw new InvalidDataException("Unexpected program map layout.");
        var length = (section[1] & 0x0F) << 8 | section[2];
        ((ReadOnlySpan<byte>)[0x91, 0xE0 | ClipInfo.GraphicsPid >> 8, ClipInfo.GraphicsPid & 0xFF, 0xF0, 0x00])
            .CopyTo(section[(length - 1)..]); // over the old checksum
        length += 5;
        section[1] = (byte)(section[1] & 0xF0 | length >> 8);
        section[2] = (byte)length;
        BinaryPrimitives.WriteUInt32BigEndian(section[(length - 1)..], Crc32(section[..(length - 1)]));
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x80000000) != 0 ? crc << 1 ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }

    private static bool TryReadClock(byte[] stream, int packet, out long clock)
    {
        var data = stream.AsSpan(packet * PacketSize + 4, 188);
        clock = 0;
        if ((data[3] & 0x20) == 0 || data[4] < 7 || (data[5] & 0x10) == 0)
            return false;
        clock = (long)BinaryPrimitives.ReadUInt32BigEndian(data[6..]) << 1 | (uint)data[10] >> 7;
        return true;
    }

    private static int Arrival(byte[] stream, int packet) =>
        (int)(BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(packet * PacketSize)) & ArrivalMask);

    private static int Pid(byte[] stream, int packet) =>
        (stream[packet * PacketSize + 5] & 0x1F) << 8 | stream[packet * PacketSize + 6];

    private static long CeilDiv(long value, long divisor) => (value + divisor - 1) / divisor;

    private static InvalidOperationException TooLarge() =>
        new("The menu graphics do not fit before the menu appears.");
}
