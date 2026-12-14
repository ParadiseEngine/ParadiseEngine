using System.Collections.Concurrent;
using System.Diagnostics;

namespace Paradise.Rendering.Pbr.Test;

// TEMPORARY (#537): when each test starts and ends, so a timed-out wait can be set beside what ran with it.
public static class TestTimeline
{
    private static readonly Stopwatch s_clock = Stopwatch.StartNew();
    private static readonly ConcurrentQueue<string> s_events = new();

    public static void Note(string text) => s_events.Enqueue($"{s_clock.Elapsed.TotalSeconds,8:0.000} {text}");

    public static string Since(double seconds)
    {
        var from = s_clock.Elapsed.TotalSeconds - seconds;
        return string.Join("\n", s_events.Where(e => double.Parse(e.AsSpan(0, 8), System.Globalization.CultureInfo.InvariantCulture) >= from));
    }

    [BeforeEvery(HookType.Test)]
    public static void Started(TestContext context) => Note($"start {context.Metadata.DisplayName}");

    // Straight to the process's standard error, which the test runner does not capture.
    [After(HookType.Assembly)]
    public static void Dump()
    {
        using var stderr = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(2, ownsHandle: false), FileAccess.Write);
        using var writer = new StreamWriter(stderr);
        writer.WriteLine("#537 timeline");
        foreach (var e in s_events) writer.WriteLine($"#537 {e}");
    }

    [AfterEvery(HookType.Test)]
    public static void Ended(TestContext context) => Note($"end   {context.Metadata.DisplayName} {context.Execution.Result?.State}");
}
