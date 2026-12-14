using Paradise.Rendering.Benchmarking;

namespace Paradise.Rendering.Test;

/// <summary>The frames and warm-up the benchmarks' continuous mode uses where the command line gives none (#526).</summary>
public class ContinuousDefaultsTests
{
    [Test]
    public async Task without_frames_or_warmup_the_mode_s_defaults_apply()
    {
        var (frames, warmup) = ContinuousDefaults.Apply(["--mode", "continuous", "--instances", "50000"], frames: 60, warmup: 10);
        await Assert.That(frames).IsEqualTo(600);
        // Enough warm-up that the JIT's first frames are not read as stalls.
        await Assert.That(warmup).IsEqualTo(60);
    }

    [Test]
    public async Task frames_and_warmup_given_on_the_command_line_are_kept()
    {
        var (frames, warmup) = ContinuousDefaults.Apply(["--mode", "continuous", "--warmup", "5", "--frames", "40"], frames: 40, warmup: 5);
        await Assert.That(frames).IsEqualTo(40);
        await Assert.That(warmup).IsEqualTo(5);
    }

    [Test]
    public async Task each_option_is_kept_or_defaulted_on_its_own()
    {
        await Assert.That(ContinuousDefaults.Apply(["--warmup", "0"], frames: 60, warmup: 0)).IsEqualTo((600, 0));
        await Assert.That(ContinuousDefaults.Apply(["--frames", "100"], frames: 100, warmup: 10)).IsEqualTo((100, 60));
    }

    [Test]
    public async Task an_option_s_value_is_not_read_as_an_option()
    {
        // "--warmup" here is --only's value, not an option of its own.
        await Assert.That(ContinuousDefaults.Apply(["--only", "--warmup"], frames: 60, warmup: 10)).IsEqualTo((600, 60));
    }
}
