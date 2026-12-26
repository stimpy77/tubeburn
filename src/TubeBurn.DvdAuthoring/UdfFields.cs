using System.Buffers.Binary;
using System.Text;

namespace TubeBurn.DvdAuthoring;

/// <summary>Field encodings shared by the UDF disc image writers. UDF is little-endian.</summary>
internal static class UdfFields
{
    public const int Sector = 2048;

    public static int RoundUp(int value, int multiple) => (value + multiple - 1) / multiple * multiple;
    public static int SectorsFor(long bytes) => checked((int)((bytes + Sector - 1) / Sector));

    public static void WriteAt(Stream output, int sector, byte[] data)
    {
        output.Position = (long)sector * Sector;
        output.Write(data);
    }

    public static void U16(byte[] data, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), value);
    public static void U32(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
    public static void U64(byte[] data, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset), value);

    /// <summary>UDF text field: encoding byte, characters, and the used length in the last byte.</summary>
    public static void DString(byte[] data, int offset, int length, string text)
    {
        data[offset] = 8;
        Encoding.ASCII.GetBytes(text).CopyTo(data, offset + 1);
        data[offset + length - 1] = (byte)(text.Length + 1);
    }

    public static void CharSpec(byte[] data, int offset) =>
        Encoding.ASCII.GetBytes("OSTA Compressed Unicode").CopyTo(data, offset + 1);

    public static void EntityId(byte[] data, int offset, string id, params ReadOnlySpan<byte> suffix)
    {
        Encoding.ASCII.GetBytes(id).CopyTo(data, offset + 1);
        suffix.CopyTo(data.AsSpan(offset + 24));
    }

    public static void ImplementationId(byte[] data, int offset) => EntityId(data, offset, "*TubeBurn");

    public static void LongExtent(byte[] data, int offset, uint length, int block, ushort partition = 0)
    {
        U32(data, offset, length);
        U32(data, offset + 4, (uint)block);
        U16(data, offset + 8, partition);
    }

    public static void Timestamp(byte[] data, int offset, DateTime utc)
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
    public static void Tag(byte[] descriptor, ushort id, uint location, ushort version = 2)
    {
        U16(descriptor, 0, id);
        U16(descriptor, 2, version); // 2 up to UDF 1.50, 3 after
        U16(descriptor, 8, Crc16(descriptor.AsSpan(16)));
        U16(descriptor, 10, (ushort)(descriptor.Length - 16));
        U32(descriptor, 12, location);
        byte sum = 0;
        for (var i = 0; i < 16; i++)
            sum += descriptor[i];
        descriptor[4] = sum;
    }

    public static ushort Crc16(ReadOnlySpan<byte> data)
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
