using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Hostlight.Storage.ClickHouse;

/// <summary>
/// Writes ClickHouse RowBinary values. LowCardinality(String) is encoded like String;
/// DateTime64(3) is Int64 milliseconds; Map is a varint count of key/value pairs.
/// </summary>
public sealed class RowBinaryWriter
{
    private readonly ArrayBufferWriter<byte> _buffer = new(4096);

    public int Length => _buffer.WrittenCount;

    public void WriteString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarUInt((ulong)bytes.Length);
        _buffer.Write(bytes);
    }

    public void WriteUInt64(ulong value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, value);
        _buffer.Write((ReadOnlySpan<byte>)b);
    }

    public void WriteInt64(long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, value);
        _buffer.Write((ReadOnlySpan<byte>)b);
    }

    public void WriteFloat64(double value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(b, value);
        _buffer.Write((ReadOnlySpan<byte>)b);
    }

    public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public void WriteDateTime64Millis(DateTimeOffset value) => WriteInt64(value.ToUnixTimeMilliseconds());

    /// <summary>DateTime64(9): Int64 nanoseconds since the Unix epoch.</summary>
    public void WriteDateTime64Nanos(long unixNanos) => WriteInt64(unixNanos);

    public void WriteUInt8(byte value) => WriteByte(value);

    public void WriteMap(IReadOnlyList<KeyValuePair<string, string>> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        WriteVarUInt((ulong)map.Count);
        foreach (var (k, v) in map)
        {
            WriteString(k);
            WriteString(v);
        }
    }

    public void WriteVarUInt(ulong value)
    {
        while (value >= 0x80)
        {
            WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        WriteByte((byte)value);
    }

    public byte[] ToArray() => _buffer.WrittenSpan.ToArray();

    private void WriteByte(byte b)
    {
        _buffer.GetSpan(1)[0] = b;
        _buffer.Advance(1);
    }
}
