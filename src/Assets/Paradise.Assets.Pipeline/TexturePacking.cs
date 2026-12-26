using System.Buffers.Binary;
using System.IO.Compression;

using Paradise.Assets.Documents;
using Paradise.Assets.Project;
using Paradise.Authoring;

using Zio;

namespace Paradise.Assets.Pipeline;

/// <summary>Packs the pairs of textures glTF's material extensions lay out for one image into the one the renderer binds:
/// clearcoat with its roughness, sheen, specular and diffuse transmission colour with their factor, iridescence with its
/// thickness.</summary>
/// <remarks>
/// A pair that already names one image is that image. Any other is packed into a companion of the built material, a
/// lone half too: glTF reads only its half's channels, so what the image holds in the others is not the missing factor.
/// The absent half is white, which leaves its factor as it is.
/// </remarks>
internal static class TexturePacking
{
    private const string CacheKind = "ktx2-packed";

    /// <summary>Changes when the same two images would pack to other pixels.</summary>
    private const string Recipe = "pack 1";

    /// <param name="First">The document key whose texture the built document names, with the red, or red to blue, channels.</param>
    /// <param name="Second">The document key of the texture packed beside it, in <paramref name="SecondChannel"/>.</param>
    /// <param name="Color">Whether the first is an sRGB-encoded colour with the second in its alpha.</param>
    private sealed record Pair(string First, string Second, int SecondChannel, bool Color, string Suffix)
    {
        public TexturePreset Preset => Color ? TexturePreset.Color : TexturePreset.Data;
        public bool FromFirst(int channel) => channel < (Color ? 3 : 1);
    }

    private static readonly Pair[] s_pairs =
    [
        new("ClearcoatTexture", "ClearcoatRoughnessTexture", 1, Color: false, "clearcoat"),
        new("SheenColorTexture", "SheenRoughnessTexture", 3, Color: true, "sheen"),
        new("SpecularColorTexture", "SpecularTexture", 3, Color: true, "specular"),
        new("IridescenceTexture", "IridescenceThicknessTexture", 1, Color: false, "iridescence"),
        new("DiffuseTransmissionColorTexture", "DiffuseTransmissionTexture", 3, Color: true, "diffusetransmission"),
    ];

    /// <summary>The document with each pair's second texture folded away, and the built paths of the packed ones under their
    /// first's key; those keys are left out of the document. Errors are reported against the material.</summary>
    public static CanonicalTomlTable Apply(ImportContext context, CanonicalTomlTable material, Dictionary<string, string> packed, List<string> errors)
    {
        var references = MaterialDocument.References(material).ToDictionary(static found => found.Key, static found => found.Reference);
        var folded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in s_pairs)
        {
            var first = references.GetValueOrDefault(pair.First);
            var second = references.GetValueOrDefault(pair.Second);
            folded.Add(pair.Second);
            if (first is null && second is null) continue;
            if (first is not null && second is not null && first.Guid == second.Guid) continue;
            folded.Add(pair.First);
            if (Pack(context, pair, first, second, errors) is { } path) packed.Add(pair.First, path);
        }

        var remaining = new CanonicalTomlTable();
        foreach (var (key, value) in material)
            if (!folded.Contains(key)) remaining.Add(key, value);
        return remaining;
    }

    private static string? Pack(ImportContext context, Pair pair, AssetReference? first, AssetReference? second, List<string> errors)
    {
        if (context.Encoder is not { } encoder)
        {
            errors.Add(TextureStep.NoEncoder(context));
            return null;
        }
        if (!TryRead(context, pair.First, first, errors, out var firstImage) || !TryRead(context, pair.Second, second, errors, out var secondImage)) return null;

        // Marked as packed: an authored 'wood.specular.png' beside 'wood.material' builds to 'wood.specular.ktx2'.
        var built = $"{Path.ChangeExtension(context.Source, null)}.{pair.Suffix}.packed.ktx2";
        UPath destination = "/" + built;
        var quality = context.Profile.TextureQuality;
        var key = ArtifactDigest.Compute(Recipe, pair.Suffix, firstImage.Bytes, firstImage.Extension, secondImage.Bytes, secondImage.Extension,
            encoder.CacheKey([], ".png", pair.Preset, quality));
        if (!context.Cache.TryFetch(CacheKind, key, context.Output, destination, encoder.Problem))
        {
            if (!TryDecode(context, encoder, firstImage, errors, out var a) || !TryDecode(context, encoder, secondImage, errors, out var b)) return null;
            var png = PngImage.Write(Combine(pair, a, b));
            if (!encoder.TryEncode(png, ".png", pair.Preset, quality, out var ktx2, out var error))
            {
                errors.Add($"{context.Source}: packing {pair.First} and {pair.Second} failed: {error}");
                return null;
            }

            context.Output.WriteAllBytes(destination, ktx2);
            context.Cache.Store(CacheKind, key, context.Output, destination);
        }

        context.RequireRuntimeAsset(built);
        return built;
    }

    private readonly record struct Source(string Path, byte[] Bytes, string Extension);

    /// <summary>The referenced image's file, read through the observed filesystem, so an edit to it packs again.</summary>
    private static bool TryRead(ImportContext context, string key, AssetReference? reference, List<string> errors, out Source source)
    {
        source = new Source("", [], "");
        if (reference is null) return true;
        var resolution = context.Resolve(reference);
        if (!resolution.Found)
        {
            errors.Add($"{context.Source}: {key} references '{reference.Path}' (guid {DocumentGuid.Format(reference.Guid)}), which no asset under assets/ carries");
            return false;
        }

        var extension = resolution.Asset.GetExtensionWithDot()?.ToLowerInvariant() ?? "";
        if (extension is not (".png" or ".jpg" or ".jpeg"))
        {
            errors.Add($"{context.Source}: {key} references '{resolution.Path}', which is no PNG or JPEG to pack with its other half");
            return false;
        }

        source = new Source(resolution.Path, context.FileSystem.ReadAllBytes(resolution.Asset), extension);
        return true;
    }

    private static bool TryDecode(ImportContext context, ITextureEncoder encoder, Source source, List<string> errors, out DecodedImage? image)
    {
        image = null;
        if (source.Bytes.Length == 0) return true;
        if (encoder.TryDecode(source.Bytes, source.Extension, out var decoded, out var error))
        {
            image = decoded;
            return true;
        }

        errors.Add($"{context.Source}: '{source.Path}' could not be read to pack it: {error}");
        return false;
    }

    /// <summary>The two images in their channels, at the larger size of each axis; a smaller one is filtered up, wrapping as
    /// the material's sampler does.</summary>
    private static DecodedImage Combine(Pair pair, DecodedImage? first, DecodedImage? second)
    {
        var width = Math.Max(first?.Width ?? 1, second?.Width ?? 1);
        var height = Math.Max(first?.Height ?? 1, second?.Height ?? 1);
        var rgba = new byte[checked(width * height * 4)];
        Array.Fill(rgba, byte.MaxValue);
        for (var channel = 0; channel < 4; channel++)
        {
            var source = pair.FromFirst(channel) ? first : channel == pair.SecondChannel ? second : null;
            if (source is { } image) CopyChannel(image, channel, rgba, width, height, srgb: pair.Color && channel < 3);
        }

        return new DecodedImage(width, height, rgba);
    }

    private static void CopyChannel(DecodedImage source, int channel, byte[] destination, int width, int height, bool srgb)
    {
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                destination[(y * width + x) * 4 + channel] = source.Width == width && source.Height == height
                    ? source.Rgba[(y * width + x) * 4 + channel]
                    : Filtered(source, channel, (x + 0.5f) / width * source.Width - 0.5f, (y + 0.5f) / height * source.Height - 0.5f, srgb);
    }

    private static byte Filtered(DecodedImage image, int channel, float x, float y, bool srgb)
    {
        float Texel(int column, int row)
        {
            var value = image.Rgba[(Wrap(row, image.Height) * image.Width + Wrap(column, image.Width)) * 4 + channel] / 255f;
            return srgb ? ToLinear(value) : value;
        }

        var left = (int)MathF.Floor(x);
        var top = (int)MathF.Floor(y);
        var across = x - left;
        var down = y - top;
        var filtered = float.Lerp(
            float.Lerp(Texel(left, top), Texel(left + 1, top), across),
            float.Lerp(Texel(left, top + 1), Texel(left + 1, top + 1), across), down);
        return (byte)MathF.Round(Math.Clamp(srgb ? ToSrgb(filtered) : filtered, 0f, 1f) * 255f);
    }

    private static int Wrap(int index, int size) => ((index % size) + size) % size;

    private static float ToLinear(float value) => value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);

    private static float ToSrgb(float value) => value <= 0.0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;
}

/// <summary>Writes the RGBA8 PNG a packed texture is handed to the encoder as.</summary>
internal static class PngImage
{
    public static byte[] Write(DecodedImage image)
    {
        var stride = image.Width * 4;
        using var pixels = new MemoryStream();
        using (var deflate = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var row = 0; row < image.Height; row++)
            {
                deflate.WriteByte(0); // no filter
                deflate.Write(image.Rgba, row * stride, stride);
            }
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, image.Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), image.Height);
        header[8] = 8; // bits a channel
        header[9] = 6; // RGBA
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(png, "IHDR"u8, header);
        Chunk(png, "IDAT"u8, pixels.ToArray());
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void Chunk(MemoryStream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        png.Write(word);
        png.Write(type);
        png.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~Crc(Crc(uint.MaxValue, type), data));
        png.Write(word);
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes) crc = s_crc[(byte)(crc ^ value)] ^ (crc >> 8);
        return crc;
    }

    private static readonly uint[] s_crc = [.. Enumerable.Range(0, 256).Select(static index =>
    {
        var value = (uint)index;
        for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
        return value;
    })];
}
