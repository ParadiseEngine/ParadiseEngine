using System.Buffers.Binary;
using System.Text;

namespace Paradise.Animation;

/// <summary>Sequential little-endian reads over an ozz archive, after <see cref="Open"/> checked the tag and version.</summary>
internal ref struct OzzReader
{
    private const byte LittleEndian = 1;

    private readonly ReadOnlySpan<byte> _bytes;
    private int _at;

    private OzzReader(ReadOnlySpan<byte> bytes)
    {
        _bytes = bytes;
        _at = 0;
    }

    /// <summary>Opens the archive and checks the tag and version; the returned reader sits at the payload.</summary>
    /// <exception cref="InvalidDataException">Not an ozz archive of that tag, big-endian, or another version.</exception>
    public static OzzReader Open(ReadOnlySpan<byte> bytes, string tag, uint version)
    {
        var reader = new OzzReader(bytes);
        var tagBytes = Encoding.ASCII.GetBytes(tag + '\0');
        if (bytes.Length < 1 + tagBytes.Length + 4 || !bytes.Slice(1, tagBytes.Length).SequenceEqual(tagBytes))
        {
            throw new InvalidDataException($"Not an ozz '{tag}' archive.");
        }

        if (bytes[0] != LittleEndian) throw new InvalidDataException($"The ozz '{tag}' archive is big-endian; only little-endian archives are read.");
        reader._at = 1 + tagBytes.Length;
        var found = reader.ReadUInt32();
        if (found != version) throw new InvalidDataException($"The ozz '{tag}' archive is version {found}; this build reads version {version}.");
        return reader;
    }

    /// <summary>Whether the bytes begin as an archive of that tag, without reading further.</summary>
    public static bool HasTag(ReadOnlySpan<byte> bytes, string tag)
    {
        var tagBytes = Encoding.ASCII.GetBytes(tag + '\0');
        return bytes.Length >= 1 + tagBytes.Length && bytes.Slice(1, tagBytes.Length).SequenceEqual(tagBytes);
    }

    public readonly int Remaining => _bytes.Length - _at;

    /// <summary>Reads the tag and version of a further object of the archive, which ozz writes without a second endianness byte.</summary>
    /// <exception cref="InvalidDataException">The bytes here are not an object of that tag, or of another version.</exception>
    public void ExpectObject(string tag, uint version)
    {
        var tagBytes = Encoding.ASCII.GetBytes(tag + '\0');
        if (Remaining < tagBytes.Length + 4 || !_bytes.Slice(_at, tagBytes.Length).SequenceEqual(tagBytes))
        {
            throw new InvalidDataException($"The ozz archive holds {Remaining} bytes past its payload that are not a '{tag}' object.");
        }

        _at += tagBytes.Length;
        var found = ReadUInt32();
        if (found != version) throw new InvalidDataException($"The ozz archive's '{tag}' object is version {found}; this build reads version {version}.");
    }

    public float ReadSingle() => BitConverter.Int32BitsToSingle((int)ReadUInt32());

    public int ReadInt32() => (int)ReadUInt32();

    public uint ReadUInt32()
    {
        var value = BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        return value;
    }

    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public short ReadInt16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));

    public ReadOnlySpan<byte> ReadBytes(long count) => Take(count);

    public float[] ReadSingles(long count)
    {
        Require(count, sizeof(float));
        var values = new float[count];
        for (var i = 0; i < values.Length; i++) values[i] = ReadSingle();
        return values;
    }

    public ushort[] ReadUInt16s(long count)
    {
        Require(count, sizeof(ushort));
        var values = new ushort[count];
        for (var i = 0; i < values.Length; i++) values[i] = ReadUInt16();
        return values;
    }

    public uint[] ReadUInt32s(long count)
    {
        Require(count, sizeof(uint));
        var values = new uint[count];
        for (var i = 0; i < values.Length; i++) values[i] = ReadUInt32();
        return values;
    }

    public void ExpectEnd(string what)
    {
        if (Remaining != 0) throw new InvalidDataException($"The ozz {what} archive has {Remaining} bytes past its payload.");
    }

    /// <summary>Refuses a field the archive is too short to hold, before anything is allocated for it.</summary>
    /// <remarks>Counts come from the archive itself, so a corrupt one could otherwise ask for
    /// gigabytes, or overflow the arithmetic, before the read noticed the bytes were not there.</remarks>
    private readonly void Require(long count, int elementSize)
    {
        if (count < 0 || count > Remaining / elementSize) throw new InvalidDataException("The ozz archive ends inside a field.");
    }

    private ReadOnlySpan<byte> Take(long count)
    {
        Require(count, 1);
        var slice = _bytes.Slice(_at, (int)count);
        _at += (int)count;
        return slice;
    }
}

/// <summary>Writes the archive layout <see cref="OzzReader"/> reads; little-endian.</summary>
internal sealed class OzzWriter
{
    private const byte LittleEndian = 1;

    private readonly MemoryStream _stream = new();

    public OzzWriter(string tag, uint version)
    {
        _stream.WriteByte(LittleEndian);
        WriteObject(tag, version);
    }

    /// <summary>Starts a further object of the archive: its tag and version, as ozz's archive writes every object after the first.</summary>
    public void WriteObject(string tag, uint version)
    {
        _stream.Write(Encoding.ASCII.GetBytes(tag + '\0'));
        Write(version);
    }

    public void Write(uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        _stream.Write(buffer);
    }

    public void Write(int value) => Write((uint)value);

    public void Write(float value) => Write((uint)BitConverter.SingleToInt32Bits(value));

    public void Write(ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
        _stream.Write(buffer);
    }

    public void Write(short value) => Write((ushort)value);

    public void Write(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);

    public void Write(ReadOnlySpan<float> values)
    {
        foreach (var value in values) Write(value);
    }

    public void Write(ReadOnlySpan<ushort> values)
    {
        foreach (var value in values) Write(value);
    }

    public void Write(ReadOnlySpan<short> values)
    {
        foreach (var value in values) Write(value);
    }

    public void Write(ReadOnlySpan<uint> values)
    {
        foreach (var value in values) Write(value);
    }

    public byte[] ToArray() => _stream.ToArray();
}

/// <summary>ozz's group-varint coding of uint32 quadruples (<c>ozz/base/encode/group_varint.h</c>): one prefix byte holding four 2-bit lengths, then 1–4 bytes per value.</summary>
internal static class GroupVarint
{
    public static int WorstEncodedSize(int count) => count * 4 + count / 4;

    /// <summary>Encodes a stream whose length is a multiple of four; returns the bytes actually used.</summary>
    public static byte[] Encode(ReadOnlySpan<uint> values)
    {
        if (values.Length % 4 != 0) throw new ArgumentException("A group-varint stream holds a multiple of four values.", nameof(values));
        var buffer = new byte[WorstEncodedSize(values.Length)];
        var at = 0;
        for (var i = 0; i < values.Length; i += 4)
        {
            var tags = new byte[4];
            for (var k = 0; k < 4; k++) tags[k] = Tag(values[i + k]);
            buffer[at++] = (byte)((tags[3] << 6) | (tags[2] << 4) | (tags[1] << 2) | tags[0]);
            for (var k = 0; k < 4; k++)
            {
                var value = values[i + k];
                for (var b = 0; b <= tags[k]; b++) buffer[at++] = (byte)(value >> (8 * b));
            }
        }

        return buffer[..at];
    }

    /// <summary>Decodes <paramref name="output"/>.Length values (a multiple of four) starting at <paramref name="offset"/>.</summary>
    public static void Decode(ReadOnlySpan<byte> encoded, int offset, Span<uint> output)
    {
        if (output.Length % 4 != 0) throw new ArgumentException("A group-varint stream holds a multiple of four values.", nameof(output));
        var at = offset;
        for (var i = 0; i < output.Length; i += 4)
        {
            if (at >= encoded.Length) throw new InvalidDataException("The group-varint stream ends inside a group.");
            var prefix = encoded[at++];
            for (var k = 0; k < 4; k++)
            {
                var length = ((prefix >> (2 * k)) & 0x3) + 1;
                if (at + length > encoded.Length) throw new InvalidDataException("The group-varint stream ends inside a value.");
                uint value = 0;
                for (var b = 0; b < length; b++) value |= (uint)encoded[at + b] << (8 * b);
                output[i + k] = value;
                at += length;
            }
        }
    }

    private static byte Tag(uint value) => (byte)((value >= 1u << 24 ? 1 : 0) + (value >= 1u << 16 ? 1 : 0) + (value >= 1u << 8 ? 1 : 0));
}

/// <summary>
/// ozz's float↔half conversion, bit for bit (<c>simd_math_ref-inl.h</c>): it rounds half-way cases
/// up, where <see cref="System.Half"/> rounds them to even, and a cooked key must hold the bytes
/// ozz's own builder would write.
/// </summary>
internal static class HalfFloat
{
    public static ushort FromSingle(float value)
    {
        const uint f32Infinity = 255u << 23;
        const uint f16Infinity = 31u << 23;
        const uint magic = 15u << 23;
        const uint signMask = 0x80000000u;
        const uint roundMask = ~0x00000fffu;

        var bits = (uint)BitConverter.SingleToInt32Bits(value);
        var sign = bits & signMask;
        var unsigned = bits & ~signMask;
        if (unsigned >= f32Infinity)
        {
            return (ushort)((unsigned > f32Infinity ? 0x7e00u : 0x7c00u) | (sign >> 16));
        }

        var rounded = BitConverter.UInt32BitsToSingle(unsigned & roundMask);
        var scaled = (uint)BitConverter.SingleToInt32Bits(rounded * BitConverter.UInt32BitsToSingle(magic));
        var reRounded = scaled - roundMask;
        return (ushort)(((reRounded > f16Infinity ? f16Infinity : reRounded) >> 13) | (sign >> 16));
    }

    /// <summary>Every half is exactly representable as a float, so the framework conversion is the same bits ozz's is.</summary>
    public static float ToSingle(ushort half) => (float)BitConverter.UInt16BitsToHalf(half);
}
