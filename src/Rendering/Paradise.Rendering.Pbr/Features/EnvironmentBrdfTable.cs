namespace Paradise.Rendering.Pbr;

/// <summary>The environment BRDF's split sum (DFG), worked out ahead and embedded.</summary>
/// <remarks>It holds the same numbers for every scene, and working them out took a browser about a second at every start.
/// <c>Tables/environmentBrdf.rg16f</c> holds (scale, bias) as half floats, a row a roughness and a column an N·V, both at
/// texel centers; <c>EnvironmentBrdfTableTests</c> has the integral and writes the file.</remarks>
internal static class EnvironmentBrdfTable
{
    public const int Size = 128;
    public const string ResourceName = "Tables.environmentBrdf.rg16f";

    private const int StoredTexelBytes = 4;
    private const int TexelBytes = 8;

    public static TextureHandle CreateTexture(IRenderer renderer)
    {
        var texture = renderer.CreateTexture(new TextureDesc(
            "PbrDfgLut", Size, Size, 1, 1, 1, TextureDimension.D2,
            TextureFormat.Rgba16Float, TextureUsage.TextureBinding | TextureUsage.CopyDst));
        renderer.WriteTexture(texture, 0, Texels(), Size * TexelBytes, Size, Size, Size);
        return texture;
    }

    public static byte[] Read()
    {
        using var stream = typeof(EnvironmentBrdfTable).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' not found.");
        var stored = new byte[Size * Size * StoredTexelBytes];
        if (stream.Length != stored.Length)
            throw new InvalidOperationException($"Embedded resource '{ResourceName}' has {stream.Length} bytes, not {stored.Length}.");
        stream.ReadExactly(stored);
        return stored;
    }

    /// <summary>The table as Rgba16Float, blue 0 and alpha 1.</summary>
    private static byte[] Texels()
    {
        var stored = Read();
        var texels = new byte[Size * Size * TexelBytes];
        for (var texel = 0; texel < Size * Size; texel++)
        {
            var target = texels.AsSpan(texel * TexelBytes, TexelBytes);
            stored.AsSpan(texel * StoredTexelBytes, StoredTexelBytes).CopyTo(target);
            BitConverter.TryWriteBytes(target[6..], Half.One);
        }
        return texels;
    }
}
