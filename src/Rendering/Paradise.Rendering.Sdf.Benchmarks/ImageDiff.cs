using System.Buffers.Binary;
using System.Globalization;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Sdf.Benchmarks;

/// <summary>Saves frames as raw pixels and compares two directories of them.</summary>
internal static class ImageDiff
{
    public static void WriteRaw(string path, byte[] pixels, uint width, uint height)
    {
        using var file = File.Create(path);
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(header, width);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], height);
        file.Write(header);
        file.Write(pixels, 0, checked((int)(width * height * 4)));
    }

    private static (byte[] Pixels, uint Width, uint Height) ReadRaw(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var width = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var height = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        return (bytes[8..], width, height);
    }

    /// <summary>For each frame both directories hold: how many pixels differ by more than a few
    /// levels, and the largest difference. Writes the difference, amplified, beside the second.</summary>
    public static int Run(string before, string after)
    {
        Console.WriteLine("| Scene | Pixels > 2/255 | > 8/255 | > 32/255 | Max |");
        Console.WriteLine("|---|---:|---:|---:|---:|");
        foreach (var path in Directory.GetFiles(before, "*.raw").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var other = Path.Combine(after, name + ".raw");
            if (!File.Exists(other)) continue;
            var (a, width, height) = ReadRaw(path);
            var (b, otherWidth, otherHeight) = ReadRaw(other);
            if (width != otherWidth || height != otherHeight)
            {
                Console.WriteLine($"| {name} | size differs | | | |");
                continue;
            }
            int over2 = 0, over8 = 0, over32 = 0, max = 0;
            var diff = new byte[a.Length];
            for (var i = 0; i < a.Length; i += 4)
            {
                var d = 0;
                for (var c = 0; c < 3; c++) d = Math.Max(d, Math.Abs(a[i + c] - b[i + c]));
                if (d > 2) over2++;
                if (d > 8) over8++;
                if (d > 32) over32++;
                max = Math.Max(max, d);
                var shown = (byte)Math.Min(255, d * 8);
                diff[i] = shown;
                diff[i + 1] = shown;
                diff[i + 2] = shown;
                diff[i + 3] = 255;
            }
            var total = (double)(width * height);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {name} | {over2} ({over2 / total:P2}) | {over8} ({over8 / total:P2}) | {over32} ({over32 / total:P2}) | {max} |"));
            using var png = File.Create(Path.Combine(after, name + ".diff.png"));
            PngWriter.WriteRgba(png, diff, width, height);
        }
        return 0;
    }
}
