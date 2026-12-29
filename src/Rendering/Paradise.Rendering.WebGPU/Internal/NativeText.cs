using System.Text;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Encodes labels for Dawn, which takes UTF-8.</summary>
internal static class NativeText
{
    /// <summary>A buffer size that holds the engine's own labels without an allocation.</summary>
    public const int LabelBytes = 128;

    /// <summary><paramref name="text"/> in <paramref name="buffer"/>, or in an array of its own when it does not fit.</summary>
    public static ReadOnlySpan<byte> Encode(string? text, Span<byte> buffer)
    {
        if (string.IsNullOrEmpty(text)) return default;
        return Encoding.UTF8.TryGetBytes(text, buffer, out var written) ? buffer[..written] : Encoding.UTF8.GetBytes(text);
    }
}
