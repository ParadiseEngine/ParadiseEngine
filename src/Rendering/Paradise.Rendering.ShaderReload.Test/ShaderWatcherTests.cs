using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;

namespace Paradise.Rendering.ShaderReload.Test;

/// <summary>The watcher over real files: what an edit compiles again, and what it hands over.</summary>
public class ShaderWatcherTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);
    private static readonly ShaderWatcherOptions s_options = new() { Debounce = TimeSpan.FromMilliseconds(50) };

    private const string Header = "float3 sharedTint() { return float3(0.25, 0.5, 1.0); }\n";

    private static string Program(bool includesHeader, float red) =>
        (includesHeader ? "#include \"Common/shared.slang\"\n" : "float3 sharedTint() { return float3(0.0, 0.0, 0.0); }\n") +
        "[shader(\"fragment\")]\n" +
        "float4 fragmentMain() : SV_Target { return float4(sharedTint() + float3(" +
        red.ToString("F1", CultureInfo.InvariantCulture) + ", 0.0, 0.0), 1.0); }\n";

    private static SlangCompiler Compiler() => new(SlangShaderManifest.ForAssembly(typeof(ShaderWatcherTests).Assembly) with
    {
        IncludeDirectories = [],
    });

    private sealed class Sources : IDisposable
    {
        private readonly TemporaryDirectory _directory = new();

        public Sources()
        {
            Directory.CreateDirectory(Path.Combine(_directory.Path, "Common"));
            File.WriteAllText(HeaderPath, Header);
        }

        public string HeaderPath => Path.Combine(_directory.Path, "Common", "shared.slang");

        public SlangShaderSource Write(string name, string text)
        {
            var path = Path.Combine(_directory.Path, name + ".slang");
            File.WriteAllText(path, text);
            return new SlangShaderSource(name, path);
        }

        public void Dispose() => _directory.Dispose();
    }

    private static async Task Idle(ShaderWatcher watcher)
    {
        var waited = Stopwatch.StartNew();
        while (watcher.Outstanding > 0)
        {
            if (waited.Elapsed > s_timeout) throw new TimeoutException("The watcher never went idle.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    /// <summary>Takes results until <paramref name="expected"/> keys have handed one over, then until the watcher
    /// stays idle past its debounce, so a result for any other key would have arrived too.</summary>
    private static async Task<List<ShaderReloadResult>> Collect(ShaderWatcher watcher, int expected)
    {
        var results = new List<ShaderReloadResult>();
        var waited = Stopwatch.StartNew();
        while (results.Select(static result => result.Key).Distinct().Count() < expected)
        {
            if (waited.Elapsed > s_timeout) throw new TimeoutException($"{results.Count} results of {expected} arrived.");
            watcher.TakeCompiled(results);
            await Task.Delay(10).ConfigureAwait(false);
        }

        await Task.Delay(s_options.Debounce * 4).ConfigureAwait(false);
        await Idle(watcher).ConfigureAwait(false);
        watcher.TakeCompiled(results);
        return results;
    }

    [Test]
    public async Task an_edit_to_a_header_compiles_again_every_program_that_includes_it_and_only_those()
    {
        using var sources = new Sources();
        using var watcher = new ShaderWatcher(Compiler(), NullLogger.Instance, s_options);
        SlangShaderSource[] programs =
        [
            sources.Write("first", Program(includesHeader: true, 0.1f)),
            sources.Write("second", Program(includesHeader: true, 0.2f)),
            sources.Write("third", Program(includesHeader: false, 0.3f)),
        ];
        for (var key = 1; key <= programs.Length; key++) watcher.Watch(key, [programs[key - 1]]);
        await Idle(watcher).ConfigureAwait(false);
        var none = new List<ShaderReloadResult>();
        watcher.TakeCompiled(none);
        await Assert.That(none).IsEmpty();

        File.WriteAllText(sources.HeaderPath, Header.Replace("0.25", "0.75", StringComparison.Ordinal));
        var results = await Collect(watcher, expected: 2).ConfigureAwait(false);

        await Assert.That(results.Select(static result => result.Key).Order()).IsEquivalentTo([1, 2]);
        await Assert.That(results.All(static result => result.Succeeded)).IsTrue();
    }

    [Test]
    public async Task a_burst_of_writes_to_a_source_compiles_again_only_its_program_and_ends_on_the_last_write()
    {
        using var sources = new Sources();
        using var watcher = new ShaderWatcher(Compiler(), NullLogger.Instance, s_options);
        var first = sources.Write("first", Program(includesHeader: true, 0.1f));
        var second = sources.Write("second", Program(includesHeader: true, 0.2f));
        watcher.Watch(1, [first]);
        watcher.Watch(2, [second]);
        await Idle(watcher).ConfigureAwait(false);

        for (var i = 0; i < 3; i++) File.WriteAllText(first.Path, Program(includesHeader: true, 0.5f + i / 10f));
        var results = await Collect(watcher, expected: 1).ConfigureAwait(false);

        // How many compiles a burst takes depends on when the platform delivers its events (FSEvents batches them
        // late); the last one compiles the last write.
        await Assert.That(results.Select(static result => result.Key).Distinct()).IsEquivalentTo([1]);
        using var expected = new TemporaryDirectory();
        var last = Compiler().Compile(first, expected.Path);
        await Assert.That(results[^1].Compilations.Single().Program!.Modules.Single().Wgsl).IsEqualTo(last.Program!.Modules.Single().Wgsl);
    }

    [Test]
    public async Task a_failed_compile_is_handed_over_and_still_watches_the_header_it_included()
    {
        using var sources = new Sources();
        using var watcher = new ShaderWatcher(Compiler(), NullLogger.Instance, s_options);
        var first = sources.Write("first", Program(includesHeader: true, 0.1f));
        watcher.Watch(1, [first]);
        await Idle(watcher).ConfigureAwait(false);

        File.WriteAllText(sources.HeaderPath, "float3 sharedTint() { return float3(0.25, 0.5, 1.0) }\n");
        var failed = await Collect(watcher, expected: 1).ConfigureAwait(false);
        await Assert.That(failed.Single().Succeeded).IsFalse();
        await Assert.That(failed.Single().Compilations.Single().Diagnostics).Contains("shared.slang");

        File.WriteAllText(sources.HeaderPath, Header);
        var fixedResults = await Collect(watcher, expected: 1).ConfigureAwait(false);
        await Assert.That(fixedResults.Single().Succeeded).IsTrue();
    }

    [Test]
    public async Task an_unwatched_program_hands_nothing_over()
    {
        using var sources = new Sources();
        using var watcher = new ShaderWatcher(Compiler(), NullLogger.Instance, s_options);
        var first = sources.Write("first", Program(includesHeader: true, 0.1f));
        var second = sources.Write("second", Program(includesHeader: true, 0.2f));
        watcher.Watch(1, [first]);
        watcher.Watch(2, [second]);
        await Idle(watcher).ConfigureAwait(false);
        await Assert.That(watcher.Unwatch(1)).IsTrue();
        await Assert.That(watcher.Unwatch(1)).IsFalse();

        File.WriteAllText(sources.HeaderPath, Header.Replace("0.25", "0.5", StringComparison.Ordinal));
        var results = await Collect(watcher, expected: 1).ConfigureAwait(false);
        await Assert.That(results.Single().Key).IsEqualTo(2);
    }

    /// <summary>A key watched again while its first compile may be running compiles again, with nothing changed: that
    /// compile hands nothing over either.</summary>
    [Test]
    public async Task a_program_watched_again_at_once_hands_nothing_over_until_it_changes()
    {
        using var sources = new Sources();
        using var watcher = new ShaderWatcher(Compiler(), NullLogger.Instance, s_options);
        var first = sources.Write("first", Program(includesHeader: true, 0.1f));
        var copy = sources.Write("copy", Program(includesHeader: true, 0.1f));
        for (var attempt = 0; attempt < 5; attempt++)
        {
            watcher.Watch(1, [first]);
            watcher.Watch(1, [copy]);
            await Idle(watcher).ConfigureAwait(false);
            await Task.Delay(s_options.Debounce * 4).ConfigureAwait(false);
            await Idle(watcher).ConfigureAwait(false);
            var none = new List<ShaderReloadResult>();
            watcher.TakeCompiled(none);
            await Assert.That(none).IsEmpty();
        }

        File.WriteAllText(copy.Path, Program(includesHeader: true, 0.4f));
        var results = await Collect(watcher, expected: 1).ConfigureAwait(false);
        await Assert.That(results[^1].Compilations.Single().Shader.Path).IsEqualTo(copy.Path);
    }

    /// <summary>A change flushed as a compile of its key starts, before that compile reads what it was asked for,
    /// supersedes it: the queue drops its result, and the compile after it still hands the change over.</summary>
    [Test]
    public async Task a_change_flushed_as_a_compile_starts_is_handed_over_by_the_compile_after_it()
    {
        using var sources = new Sources();
        using var watcher = new ShaderWatcher(Compiler(), NullLogger.Instance, s_options);
        var first = sources.Write("first", Program(includesHeader: true, 0.1f));
        watcher.Watch(1, [first]);
        await Idle(watcher).ConfigureAwait(false);

        var raced = 0;
        watcher.CompileStartingForTest = _ =>
        {
            if (Interlocked.Exchange(ref raced, 1) != 0) return;
            File.WriteAllText(first.Path, Program(includesHeader: true, 0.7f));
            watcher.NotifyChanged(first.Path);
            watcher.Flush();
        };
        File.WriteAllText(first.Path, Program(includesHeader: true, 0.5f));
        var results = await Collect(watcher, expected: 1).ConfigureAwait(false);

        await Assert.That(raced).IsEqualTo(1);
        using var expected = new TemporaryDirectory();
        var last = Compiler().Compile(first, expected.Path);
        await Assert.That(results[^1].Compilations.Single().Program!.Modules.Single().Wgsl).IsEqualTo(last.Program!.Modules.Single().Wgsl);
    }
}
