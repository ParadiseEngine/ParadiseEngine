using System.Security.Cryptography;
using Paradise.Assets.Textures;
using Paradise.Rendering;

using var stream = typeof(Program).Assembly.GetManifestResourceStream("color.ktx2")!;
var ktx2 = new byte[stream.Length];
stream.ReadExactly(ktx2);

// The hashes of every mip level as the osx-arm64 libktx, the same KTX-Software release, transcodes them.
return Check(TextureCompressionFormats.None, TextureFormat.Rgba8UnormSrgb, "88F0474FA98F4B3E0B4DB1B9D445620CBFC16ABFFE4F65C3BBDF310D4A797FD0")
    & Check(TextureCompressionFormats.Bc, TextureFormat.Bc7RgbaUnormSrgb, "32D11FA51C6491C3344159813D8514EA3957B48E40D90F2AC7348FD184A62994")
    ? Pass() : 1;

bool Check(TextureCompressionFormats supported, TextureFormat format, string expected)
{
    var texture = Ktx2Transcoder.Transcode(ktx2, CompressedTextureUsage.ColorSrgb, supported);
    var actual = Convert.ToHexString(SHA256.HashData(texture.Data));
    Console.WriteLine($"{texture.Format} {texture.Width}x{texture.Height}, {texture.MipLevels.Length} levels, SHA-256 {actual}");
    if (texture.Format == format && actual == expected)
        return true;
    Console.WriteLine($"Expected {format}, SHA-256 {expected}");
    return false;
}

static int Pass()
{
    Console.WriteLine("KTX-BROWSER-OK");
    return 0;
}
