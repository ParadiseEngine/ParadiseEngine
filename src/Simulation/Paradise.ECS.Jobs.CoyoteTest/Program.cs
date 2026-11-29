using Microsoft.Coyote;
using Microsoft.Coyote.SystematicTesting;

namespace Paradise.ECS.Jobs.CoyoteTest;

/// <summary>Runs rewritten Jobs interleavings with deadlock detection enabled.</summary>
public static class Program
{
    public static int Main(string[] args)
    {
        int iterations = args.Length > 0 && int.TryParse(args[0], out int parsed) ? parsed : 200;
        var tests = new (string Name, Func<Task> Action)[]
        {
            (nameof(JobWorkerPoolTests.DelayedClaim_CannotCrossWaveBoundary), JobWorkerPoolTests.DelayedClaim_CannotCrossWaveBoundary),
            (nameof(JobWorkerPoolTests.UnequalWavesAndExceptions_CompleteExactlyOnce), JobWorkerPoolTests.UnequalWavesAndExceptions_CompleteExactlyOnce),
            (nameof(JobWorkerPoolTests.Dispose_RacingCallback_WaitsForCompletion), JobWorkerPoolTests.Dispose_RacingCallback_WaitsForCompletion),
            (nameof(JobWorkerPoolTests.ConcurrentDispose_WaitsForJoinedWorkers), JobWorkerPoolTests.ConcurrentDispose_WaitsForJoinedWorkers),
            (nameof(JobWorkerPoolTests.BatchClaimHookExceptions_CompleteExactlyOnceAndReuse), JobWorkerPoolTests.BatchClaimHookExceptions_CompleteExactlyOnceAndReuse),
            (nameof(JobWorkerPoolTests.Dispose_FromCallbacks_IsRejected), JobWorkerPoolTests.Dispose_FromCallbacks_IsRejected),
        };

        // Optional second argument selects one exact method name for focused mutation checks.
        string? testName = args.Length > 1 ? args[1] : null;
        if (testName is not null && !Array.Exists(tests, test => test.Name == testName))
        {
            Console.Error.WriteLine($"Unknown test: {testName}");
            return 1;
        }

        int failed = 0;
        foreach (var (name, action) in tests)
        {
            if (testName is not null && name != testName)
                continue;

            // Uncontrolled concurrency is a failure, not something to poll for: a pool worker Coyote
            // lost track of (a renamed thread) or a wait it does not intercept (Task.WhenAll(a, b)
            // binds to the params ReadOnlySpan<Task> overload Coyote 1.7 does not rewrite) leaves
            // that interleaving unexplored and makes each iteration spin while it waits.
            var configuration = Configuration.Create().WithTestingIterations((uint)iterations)
                .WithPartiallyControlledConcurrencyAllowed(false);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            using var engine = TestingEngine.Create(configuration, action);
            engine.Run();
            if (engine.TestReport.NumOfFoundBugs == 0)
            {
                Console.WriteLine($"passed  {name}  ({iterations} iterations explored, {stopwatch.Elapsed.TotalSeconds:F1}s)");
                continue;
            }

            failed++;
            Console.WriteLine($"FAILED  {name}");
            foreach (string bug in engine.TestReport.BugReports)
                Console.WriteLine($"        {bug}");
        }

        return failed == 0 ? 0 : 1;
    }
}
