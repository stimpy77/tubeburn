using System.Buffers.Binary;
using System.Text;

namespace TubeBurn.BlurayAuthoring;

/// <summary>Builds the big-endian structures that Blu-ray files consist of.</summary>
internal sealed class ByteWriter
{
    private readonly MemoryStream _stream = new();

    public int Length => (int)_stream.Length;

    public ByteWriter U8(int value) { _stream.WriteByte(checked((byte)value)); return this; }
    public ByteWriter U16(int value) => U8((checked((ushort)value)) >> 8).U8(value & 0xFF);
    public ByteWriter U24(int value) => U8(value >> 16).U16(value & 0xFFFF);
    public ByteWriter U32(uint value) => U16((int)(value >> 16)).U16((int)(value & 0xFFFF));
    public ByteWriter Zeros(int count) => Bytes(new byte[count]);
    public ByteWriter Ascii(string text) => Bytes(Encoding.ASCII.GetBytes(text));
    public ByteWriter Bytes(ReadOnlySpan<byte> bytes) { _stream.Write(bytes); return this; }

    /// <summary>Appends <paramref name="content"/> preceded by its length.</summary>
    public ByteWriter Sized8(ByteWriter content) => U8(content.Length).Bytes(content.ToArray());
    public ByteWriter Sized16(ByteWriter content) => U16(content.Length).Bytes(content.ToArray());
    public ByteWriter Sized32(ByteWriter content) => U32((uint)content.Length).Bytes(content.ToArray());

    /// <summary>Overwrites an address field once its value is known.</summary>
    public ByteWriter PatchU32(int offset, uint value)
    {
        BinaryPrimitives.WriteUInt32BigEndian(_stream.GetBuffer().AsSpan(offset, 4), value);
        return this;
    }

    public byte[] ToArray() => _stream.ToArray();
}
