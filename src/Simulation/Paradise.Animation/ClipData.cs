using System.Text;

using Paradise.BLOB;

namespace Paradise.Animation;

/// <summary>Which local-transform component a channel drives.</summary>
public enum ChannelPath : byte
{
    Translation = 0,
    Rotation = 1,
    Scale = 2,
}

/// <summary>Stores one GLB channel's joint, path, interpolation and packed keys.</summary>
/// <remarks>Translation and scale use three floats per key; rotation uses four (XYZW).
/// Step selects STEP interpolation; otherwise LINEAR applies. Extraction rejects CUBICSPLINE.</remarks>
public readonly record struct ClipChannelData(int Joint, ChannelPath Path, bool Step, float[] Times, float[] Values)
{
    public int FloatsPerKey => Path == ChannelPath.Rotation ? 4 : 3;
}

/// <summary>Stores cooked GLB channels indexed by skeleton joint.</summary>
/// <remarks>ClipFormat packs these into a ClipBlob; ClipConverter produces a raw animation.</remarks>
public sealed record ClipData(string Name, IReadOnlyList<ClipChannelData> Channels)
{
    public float Duration
    {
        get
        {
            var end = 0f;
            foreach (var channel in Channels)
            {
                if (channel.Times.Length > 0) end = Math.Max(end, channel.Times[^1]);
            }

            return end;
        }
    }
}

/// <summary>A <see cref="ClipChannelData"/> in a blob.</summary>
public struct ClipChannelBlob
{
    public int Joint;
    public ChannelPath Path;
    public bool Step;
    public BlobArray<float> Times;
    public BlobArray<float> Values;

    public int KeyCount => Times.Length;

    public readonly int FloatsPerKey => Path == ChannelPath.Rotation ? 4 : 3;
}

/// <summary>Stores source clip keys before ozz compression.</summary>
/// <remarks>Deterministic bytes, excluding the name, let the pipeline fingerprint and find renamed clips.</remarks>
public struct ClipBlob
{
    public const uint ExpectedMagic = 0x4D4E4150;   // "PANM"

    public const uint ExpectedVersion = 2;

    public uint Magic;
    public uint Version;
    public float Duration;
    public BlobString<UTF8Encoding> Name;
    public BlobArray<ClipChannelBlob> Channels;
}

/// <summary>Builds and opens clip blobs.</summary>
public static class ClipFormat
{
    /// <exception cref="ArgumentException">A channel whose values do not match its keys.</exception>
    public static byte[] Write(ClipData clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        foreach (var channel in clip.Channels)
        {
            if (channel.Values.Length != channel.Times.Length * channel.FloatsPerKey)
            {
                throw new ArgumentException($"Channel on joint {channel.Joint} has {channel.Times.Length} keys and {channel.Values.Length} values; expected {channel.Times.Length * channel.FloatsPerKey}.", nameof(clip));
            }
        }

        var builder = new StructBuilder<ClipBlob>();
        builder.Value.Magic = ClipBlob.ExpectedMagic;
        builder.Value.Version = ClipBlob.ExpectedVersion;
        builder.Value.Duration = clip.Duration;
        builder.SetString(ref builder.Value.Name, clip.Name);
        builder.SetArray(ref builder.Value.Channels, clip.Channels.Select(Channel));
        return builder.CreateBlob();
    }

    public static bool IsClip(ReadOnlySpan<byte> bytes) => bytes.Length >= 8 && BitConverter.ToUInt32(bytes) == ClipBlob.ExpectedMagic;

    /// <exception cref="InvalidDataException">The bytes are not a clip blob this build reads.</exception>
    public static unsafe NativeBlobAssetReference<ClipBlob> Open(ReadOnlySpan<byte> bytes)
    {
        if (!IsClip(bytes)) throw new InvalidDataException("Not a Paradise clip blob (bad magic).");
        var version = BitConverter.ToUInt32(bytes[4..]);
        if (version != ClipBlob.ExpectedVersion) throw new InvalidDataException($"Clip blob version {version} is not readable by this build (supports {ClipBlob.ExpectedVersion}).");
        if (bytes.Length < sizeof(ClipBlob)) throw new InvalidDataException($"A clip blob is at least {sizeof(ClipBlob)} bytes; this one is {bytes.Length}.");
        var reference = new NativeBlobAssetReference<ClipBlob>(bytes);
        try
        {
            CheckStorage(reference);
            Check(ref reference.Value);
        }
        catch
        {
            reference.Dispose();
            throw;
        }

        return reference;
    }

    /// <summary>
    /// Refuses a blob whose name, channel array or key arrays reach outside its bytes, before
    /// anything follows their relative offsets. Each channel's key arrays are checked only once the
    /// channel array holding their headers is known to be inside.
    /// </summary>
    private static unsafe void CheckStorage(NativeBlobAssetReference<ClipBlob> reference)
    {
        var start = reference.UnsafePtr;
        long length = reference.Length;
        ref var blob = ref reference.Value;
        if (!blob.Name.IsWithin(start, length)) throw new InvalidDataException($"The clip name ({blob.Name.Length} bytes) lies outside the {length}-byte blob.");
        Within(ref blob.Channels, start, length, "channel array");
        for (var i = 0; i < blob.Channels.Length; i++)
        {
            ref var channel = ref blob.Channels[i];
            Within(ref channel.Times, start, length, $"channel {i}'s key times");
            Within(ref channel.Values, start, length, $"channel {i}'s key values");
        }
    }

    private static unsafe void Within<T>(ref BlobArray<T> array, void* start, long length, string what) where T : unmanaged
    {
        if (!array.IsWithin(start, length)) throw new InvalidDataException($"The {what} ({array.Length} elements) lie outside the {length}-byte blob.");

        // Every element type here is built from 4-byte fields, and the builder aligns them so.
        if (array.Length > 0 && (nuint)array.UnsafePtr % 4 != 0) throw new InvalidDataException($"The {what} are not 4-byte aligned.");
    }

    private static void Check(ref ClipBlob blob)
    {
        for (var i = 0; i < blob.Channels.Length; i++)
        {
            ref var channel = ref blob.Channels[i];
            if (channel.Joint < 0) throw new InvalidDataException($"Channel {i} drives joint {channel.Joint}.");
            if (channel.Path is not (ChannelPath.Translation or ChannelPath.Rotation or ChannelPath.Scale)) throw new InvalidDataException($"Channel {i} has unknown path {(byte)channel.Path}.");
            if (channel.Values.Length != (long)channel.Times.Length * channel.FloatsPerKey) throw new InvalidDataException($"Channel {i} has {channel.Times.Length} keys and {channel.Values.Length} values.");
        }
    }

    /// <summary>The blob back as managed data — for tests and tools, not the hot path.</summary>
    public static ClipData Read(ReadOnlySpan<byte> bytes)
    {
        using var reference = Open(bytes);
        ref var blob = ref reference.Value;
        var channels = new ClipChannelData[blob.Channels.Length];
        for (var i = 0; i < channels.Length; i++)
        {
            ref var channel = ref blob.Channels[i];
            channels[i] = new ClipChannelData(channel.Joint, channel.Path, channel.Step, channel.Times.ToArray(), channel.Values.ToArray());
        }

        return new ClipData(blob.Name.ToString(), channels);
    }

    private static IBuilder<ClipChannelBlob> Channel(ClipChannelData data)
    {
        var builder = new StructBuilder<ClipChannelBlob>();
        builder.Value.Joint = data.Joint;
        builder.Value.Path = data.Path;
        builder.Value.Step = data.Step;
        builder.SetArray(ref builder.Value.Times, data.Times);
        builder.SetArray(ref builder.Value.Values, data.Values);
        return builder;
    }
}
