using System.Numerics;

namespace Paradise.Rendering.Pbr.Test;

/// <summary><c>Common/materialSampling.slang</c>'s mapping in C#: change the two together.</summary>
internal static class MaterialMapping
{
    /// <summary><c>parallaxTexcoord</c>: where the view ray that enters the surface at <paramref name="uv"/> meets the map.</summary>
    /// <param name="v">Unit, toward the camera.</param>
    /// <param name="b">The bitangent, which v runs against.</param>
    public static Vector2 Parallax(Vector2 uv, Vector3 v, Vector3 t, Vector3 b, Vector3 n, float scale, int steps, Func<Vector2, float> height)
    {
        var reach = new Vector2(-Vector3.Dot(v, t), Vector3.Dot(v, b)) / MathF.Max(MathF.Abs(Vector3.Dot(v, n)), 0.1f) * scale;
        var step = 1f / steps;
        var above = 0f;
        for (var i = 0; i <= steps; i++)
        {
            var depth = i * step;
            var gap = 1f - height(uv + reach * depth) - depth;
            if (gap <= 0f) return uv + reach * (i == 0 ? 0f : depth - step * (gap / (gap - above)));
            above = gap;
        }
        return uv + reach;
    }

    public static Vector3 Side(Vector3 normal) => new(normal.X >= 0 ? 1 : -1, normal.Y >= 0 ? 1 : -1, normal.Z >= 0 ? 1 : -1);

    public static Vector3 Weights(Vector3 normal, float sharpness)
    {
        var a = Vector3.Abs(normal);
        a /= MathF.Max(a.X, MathF.Max(a.Y, a.Z));
        var w = new Vector3(MathF.Pow(MathF.Max(a.X, 1e-4f), sharpness), MathF.Pow(MathF.Max(a.Y, 1e-4f), sharpness), MathF.Pow(MathF.Max(a.Z, 1e-4f), sharpness));
        w /= w.X + w.Y + w.Z;
        w = new Vector3(w.X < 0.002f ? 0 : w.X, w.Y < 0.002f ? 0 : w.Y, w.Z < 0.002f ? 0 : w.Z);
        return w / (w.X + w.Y + w.Z);
    }

    public static Vector2 Planar(Vector3 position, Vector3 side, int axis) => axis switch
    {
        0 => new Vector2(-position.Z * side.X, -position.Y),
        1 => new Vector2(position.X, position.Z * side.Y),
        _ => new Vector2(position.X * side.Z, -position.Y),
    };

    /// <summary>A triplanar material's texture at a world position, blended as <c>sampleMaterialColor</c> blends it.</summary>
    public static Vector4 Triplanar(Vector3 world, Vector3 normal, PbrTriplanar triplanar, Func<Vector2, Vector4> texture)
    {
        var weights = Weights(normal, triplanar.Sharpness);
        var side = Side(normal);
        var sum = Vector4.Zero;
        for (var axis = 0; axis < 3; axis++) sum += weights[axis] * texture(Planar(world * triplanar.Scale, side, axis));
        return sum;
    }
}

/// <summary>A linear RGBA8 texture of one mip, for the renderer and, filtered bilinearly with repeat, for the CPU.</summary>
internal sealed class TestImage(int width, int height, byte[] texels)
{
    public static TestImage Of(int width, int height, Func<float, float, Vector4> color)
    {
        var texels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var value = Vector4.Clamp(color((x + 0.5f) / width, (y + 0.5f) / height), Vector4.Zero, Vector4.One);
                for (var c = 0; c < 4; c++) texels[(y * width + x) * 4 + c] = (byte)MathF.Round(value[c] * 255f);
            }
        return new TestImage(width, height, texels);
    }

    public CompressedTextureData Data => new(texels, width, height, TextureFormat.Rgba8Unorm, 1, 1, 4,
        [new CompressedTextureMipLevel(width, height, 0, texels.Length, width * 4, height, width, height)]);

    private Vector4 Texel(int x, int y)
    {
        var at = (((y % height) + height) % height * width + ((x % width) + width) % width) * 4;
        return new Vector4(texels[at], texels[at + 1], texels[at + 2], texels[at + 3]) / 255f;
    }

    public Vector4 Sample(Vector2 uv)
    {
        var x = uv.X * width - 0.5f;
        var y = uv.Y * height - 0.5f;
        var (x0, y0) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
        var (fx, fy) = (x - x0, y - y0);
        return Vector4.Lerp(Vector4.Lerp(Texel(x0, y0), Texel(x0 + 1, y0), fx), Vector4.Lerp(Texel(x0, y0 + 1), Texel(x0 + 1, y0 + 1), fx), fy);
    }
}
