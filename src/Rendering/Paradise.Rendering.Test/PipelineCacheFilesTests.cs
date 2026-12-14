using Paradise.Rendering.Internal;

namespace Paradise.Rendering.Test;

public class PipelineCacheFilesTests
{
    private static readonly byte[] s_tag = [1, 2, 3, 4];

    [Test]
    public async Task a_written_file_reads_back_its_payload_under_the_same_tag()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "cache.bin");
        byte[] payload = [9, 8, 7, 6, 5];

        await Assert.That(PipelineCacheFiles.Write(path, s_tag, payload)).IsTrue();

        await Assert.That(PipelineCacheFiles.Read(path, s_tag)).IsEquivalentTo(payload);
        await Assert.That(Directory.GetFiles(directory.Path).Length).IsEqualTo(1);
    }

    [Test]
    public async Task a_missing_damaged_short_or_otherwise_tagged_file_reads_as_a_miss()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "cache.bin");
        byte[] payload = [9, 8, 7, 6, 5];
        await Assert.That(PipelineCacheFiles.Read(path, s_tag)).IsNull();

        PipelineCacheFiles.Write(path, s_tag, payload);
        var file = File.ReadAllBytes(path);
        await Assert.That(PipelineCacheFiles.Read(path, [1, 2, 3, 5])).IsNull();
        await Assert.That(PipelineCacheFiles.Read(path, [])).IsNull();

        var flipped = (byte[])file.Clone();
        flipped[^1] ^= 0xFF;
        await Assert.That(PipelineCacheFiles.Unpack(flipped, s_tag)).IsNull();
        await Assert.That(PipelineCacheFiles.Unpack(file.AsSpan(0, file.Length - 1), s_tag)).IsNull();
        await Assert.That(PipelineCacheFiles.Unpack(file.AsSpan(0, 10), s_tag)).IsNull();
        await Assert.That(PipelineCacheFiles.Unpack([.. file, 0], s_tag)).IsNull();
    }

    [Test]
    public async Task a_write_replaces_the_file_whole()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "nested", "cache.bin");
        PipelineCacheFiles.Write(path, s_tag, [1, 1, 1, 1, 1, 1, 1, 1]);
        PipelineCacheFiles.Write(path, s_tag, [2, 2]);

        await Assert.That(PipelineCacheFiles.Read(path, s_tag)).IsEquivalentTo(new byte[] { 2, 2 });
        await Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!).Length).IsEqualTo(1);
    }

    [Test]
    public async Task trim_deletes_the_least_recently_written_files_and_stale_temporaries()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(directory.Path);
        var oldest = Path.Combine(directory.Path, "a");
        var middle = Path.Combine(directory.Path, "b");
        var newest = Path.Combine(directory.Path, "c");
        var staleTemporary = Path.Combine(directory.Path, "c.0123.tmp");
        var now = DateTime.UtcNow;
        foreach (var (path, age) in new[] { (oldest, 3), (middle, 2), (newest, 1), (staleTemporary, 2) })
        {
            File.WriteAllBytes(path, new byte[100]);
            File.SetLastWriteTimeUtc(path, now - TimeSpan.FromHours(age));
        }

        PipelineCacheFiles.Trim(directory.Path, maxBytes: 250);

        await Assert.That(File.Exists(oldest)).IsFalse();
        await Assert.That(File.Exists(middle)).IsTrue();
        await Assert.That(File.Exists(newest)).IsTrue();
        await Assert.That(File.Exists(staleTemporary)).IsFalse();
    }

    [Test]
    public async Task the_environment_variable_moves_the_caches_turns_them_off_or_if_invalid_turns_them_off()
    {
        var root = Path.Combine(Path.GetTempPath(), "elsewhere");
        await Assert.That(PipelineCacheFiles.DefaultDirectory(root, "dawn")).IsEqualTo(Path.Combine(root, "dawn"));
        await Assert.That(PipelineCacheFiles.DefaultDirectory("off", "dawn")).IsNull();
        await Assert.That(PipelineCacheFiles.DefaultDirectory("0", "dawn")).IsNull();
        await Assert.That(PipelineCacheFiles.DefaultDirectory("a\0b", "dawn")).IsNull();
        await Assert.That(PipelineCacheFiles.DefaultDirectory(null, "vulkan")).EndsWith(Path.Combine("Paradise", "PipelineCache", "vulkan"));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "paradise-cache-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
