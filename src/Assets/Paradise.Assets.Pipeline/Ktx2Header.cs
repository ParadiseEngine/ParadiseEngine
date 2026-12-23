using System.Buffers.Binary;

namespace Paradise.Assets.Pipeline;

/// <summary>The few bytes of a KTX2 container the pipeline reads or pokes: identifier, dimensions, level count, the section ranges, and the colour-space tags.</summary>
public static class Ktx2Header
{
    public static ReadOnlySpan<byte> Identifier => [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    private const int VkFormatOffset = 12;
    private const int PixelWidthOffset = 20;
    private const int PixelHeightOffset = 24;
    private const int LevelCountOffset = 40;
    private const int DfdByteOffsetField = 48;
    private const int DfdByteLengthField = 52;
    private const int KvdByteOffsetField = 56;
    private const int KvdByteLengthField = 60;
    private const int SgdByteOffsetField = 64;
    private const int SgdByteLengthField = 72;
    private const int HeaderLength = 80;
    private const int LevelIndexEntryLength = 24;

    private const uint VkFormatR8G8B8A8Unorm = 37;
    private const int SupercompressionOffset = 44;

    private const byte TransferLinear = 1;
    private const byte TransferSrgb = 2;

    public static bool IsKtx2(ReadOnlySpan<byte> bytes)
        => bytes.Length >= Identifier.Length && bytes[..Identifier.Length].SequenceEqual(Identifier);

    public static bool IsValid(byte[] bytes, out string error)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        error = "";
        if (bytes.Length < HeaderLength)
        {
            error = $"file is too small ({bytes.Length} bytes).";
            return false;
        }

        if (!IsKtx2(bytes))
        {
            error = "missing KTX2 identifier.";
            return false;
        }

        var pixelWidth = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(PixelWidthOffset));
        var pixelHeight = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(PixelHeightOffset));
        var levelCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(LevelCountOffset));
        if (pixelWidth == 0 || pixelHeight == 0)
        {
            error = $"invalid dimensions {pixelWidth}x{pixelHeight}.";
            return false;
        }

        if (levelCount == 0)
        {
            error = "missing mip levels.";
            return false;
        }

        return SectionsFit(bytes, levelCount, out error);
    }

    /// <summary>Whether the level index, every level, and the DFD, KVD and SGD sections lie inside the file.</summary>
    /// <remarks>The header alone survives a truncated write, a cut-off download or a damaged cache entry; the ranges it records are what show the rest is missing.</remarks>
    private static bool SectionsFit(byte[] bytes, uint levelCount, out string error)
    {
        error = "";
        long length = bytes.Length;
        if (levelCount > (length - HeaderLength) / LevelIndexEntryLength)
        {
            error = $"the index of {levelCount} levels runs past the end of the {length}-byte file.";
            return false;
        }

        for (var level = 0; level < levelCount; level++)
        {
            var entry = bytes.AsSpan(HeaderLength + (level * LevelIndexEntryLength));
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(entry);
            var size = BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]);
            if (size == 0 || !Fits(offset, size, length))
            {
                error = $"level {level} ({size} bytes at {offset}) does not lie inside the {length}-byte file.";
                return false;
            }
        }

        var dfdOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(DfdByteOffsetField));
        var dfdLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(DfdByteLengthField));
        if (dfdLength == 0 || !Fits(dfdOffset, dfdLength, length))
        {
            error = $"the data format descriptor ({dfdLength} bytes at {dfdOffset}) does not lie inside the {length}-byte file.";
            return false;
        }

        var kvdOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(KvdByteOffsetField));
        var kvdLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(KvdByteLengthField));
        var sgdOffset = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(SgdByteOffsetField));
        var sgdLength = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(SgdByteLengthField));
        if ((kvdLength > 0 && !Fits(kvdOffset, kvdLength, length)) || (sgdLength > 0 && !Fits(sgdOffset, sgdLength, length)))
        {
            error = $"the key/value or supercompression data does not lie inside the {length}-byte file.";
            return false;
        }

        return true;
    }

    /// <summary>The first level of an uncompressed <c>R8G8B8A8_UNORM</c> container.</summary>
    internal static bool TryReadRgba8(byte[] ktx2, out DecodedImage image)
    {
        image = default;
        if (!IsValid(ktx2, out _)
            || BinaryPrimitives.ReadUInt32LittleEndian(ktx2.AsSpan(VkFormatOffset)) != VkFormatR8G8B8A8Unorm
            || BinaryPrimitives.ReadUInt32LittleEndian(ktx2.AsSpan(SupercompressionOffset)) != 0) return false;

        var width = BinaryPrimitives.ReadUInt32LittleEndian(ktx2.AsSpan(PixelWidthOffset));
        var height = BinaryPrimitives.ReadUInt32LittleEndian(ktx2.AsSpan(PixelHeightOffset));
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(ktx2.AsSpan(HeaderLength));
        var size = BinaryPrimitives.ReadUInt64LittleEndian(ktx2.AsSpan(HeaderLength + 8));
        if (size != (ulong)width * height * 4) return false;
        image = new DecodedImage((int)width, (int)height, ktx2.AsSpan((int)offset, (int)size).ToArray());
        return true;
    }

    private static bool Fits(ulong offset, ulong size, long length) => offset <= (ulong)length && size <= (ulong)length - offset;

    /// <summary>
    /// Retags an sRGB container as linear, in place: the DFD transfer function and, for the
    /// pre-compressed block formats a DCC may hand over, the matching <c>vkFormat</c> — the
    /// two say the same thing twice, and a reader that trusts <c>vkFormat</c> (Vulkan, wgpu)
    /// would otherwise still decode sRGB (issue #212). The reason the project tags colour as
    /// linear at all is in <see cref="TextureEncodePolicy.CreateArguments"/>. No-op when the
    /// header is too short or already linear.
    /// </summary>
    public static void ForceLinearTransfer(byte[] ktx2)
    {
        ArgumentNullException.ThrowIfNull(ktx2);
        if (ktx2.Length < DfdByteOffsetField + 4) return;

        var dfdOffset = BinaryPrimitives.ReadInt32LittleEndian(ktx2.AsSpan(DfdByteOffsetField));
        // Basic DFD block: 4B totalSize, then vendor/type (4B), version/blockSize (4B),
        // colorModel (1B), colorPrimaries (1B), transferFunction (1B).
        var transferOffset = dfdOffset + 4 + 8 + 2;
        if (dfdOffset <= 0 || transferOffset >= ktx2.Length) return;

        if (ktx2[transferOffset] == TransferSrgb) ktx2[transferOffset] = TransferLinear;

        var vkFormat = BinaryPrimitives.ReadUInt32LittleEndian(ktx2.AsSpan(VkFormatOffset));
        if (LinearCounterpart(vkFormat) is { } linear)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(ktx2.AsSpan(VkFormatOffset), linear);
        }
    }

    /// <summary>The <c>_UNORM</c> twin of an <c>_SRGB</c> Vulkan format, for the families the pipeline meets; <see langword="null"/> when no mapped sRGB counterpart exists (UASTC/Basis supercompressed output is <c>VK_FORMAT_UNDEFINED</c>).</summary>
    internal static uint? LinearCounterpart(uint vkFormat) => vkFormat switch
    {
        43 => 37,     // R8G8B8A8_SRGB → R8G8B8A8_UNORM
        29 => 23,     // R8G8B8_SRGB → R8G8B8_UNORM
        50 => 44,     // B8G8R8A8_SRGB → B8G8R8A8_UNORM
        132 => 131,   // BC1_RGB_SRGB_BLOCK → UNORM
        134 => 133,   // BC1_RGBA
        136 => 135,   // BC2
        138 => 137,   // BC3
        146 => 145,   // BC7
        148 => 147,   // ETC2_R8G8B8
        150 => 149,   // ETC2_R8G8B8A1
        152 => 151,   // ETC2_R8G8B8A8
        // ASTC: fourteen block sizes, UNORM then SRGB, from 157 to 184.
        >= 157 and <= 184 when (vkFormat - 157) % 2 == 1 => vkFormat - 1,
        _ => null,
    };
}
