using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Paradise.Rendering.Internal;

/// <summary>Files of the pipeline caches that outlive a process: where they live, and a format that is
/// written whole or not at all and read back only when it is intact and made for the same device.</summary>
/// <remarks>
/// A file is a header, then the payload: magic, format version, the length of an identity tag, the tag,
/// the payload's length and its SHA-256. A backend tags its files with what makes a payload valid
/// (the Vulkan backend: vendor, device, driver version and pipeline cache UUID), so a driver update or
/// another GPU reads as a miss instead of reaching the driver. Any file that is missing, short,
/// corrupt or tagged otherwise reads as a miss; a write that fails leaves the old file or none.
/// </remarks>
internal static class PipelineCacheFiles
{
    /// <summary>Moves the caches to the directory it names, or turns them off with <c>off</c>.</summary>
    public const string EnvironmentVariable = "PARADISE_PIPELINE_CACHE";

    private const uint Magic = 0x43504450; // "PDPC", little-endian
    private const uint FormatVersion = 1;
    private const int HashLength = 32;
    private static readonly TimeSpan s_staleTemporary = TimeSpan.FromHours(1);

    /// <summary>The directory a backend keeps its caches in by default, <paramref name="backend"/> under the
    /// per-user root; null when <see cref="EnvironmentVariable"/> turns them off or names no valid path.</summary>
    /// <remarks>Never throws: renderers are created with this default, and a bad setting must cost only the cache.</remarks>
    public static string? DefaultDirectory(string backend) =>
        DefaultDirectory(Environment.GetEnvironmentVariable(EnvironmentVariable), backend);

    /// <summary>The directory <see cref="DefaultDirectory(string)"/> chooses when <see cref="EnvironmentVariable"/> is <paramref name="configured"/>.</summary>
    public static string? DefaultDirectory(string? configured, string backend)
    {
        if (configured is { Length: > 0 })
        {
            if (configured.Equals("off", StringComparison.OrdinalIgnoreCase) || configured == "0") return null;
            try
            {
                return Path.Combine(Path.GetFullPath(configured), backend);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = string.IsNullOrEmpty(local) ? Path.GetTempPath() : local;
        return Path.Combine(root, "Paradise", "PipelineCache", backend);
    }

    /// <summary>The payload of the file at <paramref name="path"/>, or null when it is missing, damaged or tagged other than <paramref name="tag"/>.</summary>
    public static byte[]? Read(string path, ReadOnlySpan<byte> tag)
    {
        byte[] file;
        try
        {
            file = File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return Unpack(file, tag);
    }

    /// <summary>The payload of <paramref name="file"/>, or null when it is damaged or tagged other than <paramref name="tag"/>.</summary>
    public static byte[]? Unpack(ReadOnlySpan<byte> file, ReadOnlySpan<byte> tag)
    {
        var header = HeaderLength(tag.Length);
        if (file.Length < header
            || BinaryPrimitives.ReadUInt32LittleEndian(file) != Magic
            || BinaryPrimitives.ReadUInt32LittleEndian(file[4..]) != FormatVersion
            || BinaryPrimitives.ReadInt32LittleEndian(file[8..]) != tag.Length
            || !file.Slice(12, tag.Length).SequenceEqual(tag))
            return null;
        var rest = file[(12 + tag.Length)..];
        var length = BinaryPrimitives.ReadInt64LittleEndian(rest);
        var payload = file[header..];
        if (length != payload.Length) return null;
        Span<byte> hash = stackalloc byte[HashLength];
        SHA256.HashData(payload, hash);
        return hash.SequenceEqual(rest.Slice(8, HashLength)) ? payload.ToArray() : null;
    }

    /// <summary>Writes <paramref name="payload"/> to <paramref name="path"/> beside it, then moves it over the old file.</summary>
    /// <returns>False when the directory or the file could not be written; the old file, if any, is left as it was.</returns>
    public static bool Write(string path, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> payload)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Pack(tag, payload));
                file.Write(payload);
            }
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return false;
        }
    }

    /// <summary>The header of a file holding <paramref name="payload"/>.</summary>
    public static byte[] Pack(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> payload)
    {
        var header = new byte[HeaderLength(tag.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), tag.Length);
        tag.CopyTo(header.AsSpan(12));
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(12 + tag.Length), payload.Length);
        SHA256.HashData(payload, header.AsSpan(20 + tag.Length, HashLength));
        return header;
    }

    /// <summary>Deletes the least recently written files of <paramref name="directory"/> until the rest fit in
    /// <paramref name="maxBytes"/>, and temporaries an interrupted write left behind.</summary>
    /// <remarks>Never throws: a file another process holds open, or deletes first, is skipped.</remarks>
    public static void Trim(string directory, long maxBytes)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var now = DateTime.UtcNow;
            var files = new List<FileInfo>();
            long total = 0;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                if (file.Name.EndsWith(".tmp", StringComparison.Ordinal))
                {
                    if (now - file.LastWriteTimeUtc > s_staleTemporary) TryDelete(file.FullName);
                    continue;
                }
                files.Add(file);
                total += file.Length;
            }
            if (total <= maxBytes) return;
            files.Sort(static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            foreach (var file in files)
            {
                if (total <= maxBytes) break;
                if (TryDelete(file.FullName)) total -= file.Length;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A cache that cannot be trimmed only grows; it never fails a renderer.
        }
    }

    /// <summary>Marks a file used, so <see cref="Trim"/> keeps it longer; at most once a day, as it costs a write.</summary>
    public static void Touch(string path)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(1)) File.SetLastWriteTimeUtc(path, now);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Only the trim order suffers.
        }
    }

    private static int HeaderLength(int tagLength) => 12 + tagLength + 8 + HashLength;

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
