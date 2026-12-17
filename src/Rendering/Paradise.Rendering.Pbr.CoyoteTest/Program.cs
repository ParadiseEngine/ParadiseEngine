using Microsoft.Coyote.SystematicTesting;

namespace Paradise.Rendering.Pbr.CoyoteTest;

/// <summary>
/// Entry point for the PBR renderer's Coyote tests: <c>dotnet run -c Release -- [iterations]</c>.
///
/// Not a <c>dotnet test</c> project on purpose. For real systematic exploration build Release first so the
/// <c>coyote rewrite</c> target runs; without rewriting these still execute, but as ordinary concurrent code
/// rather than scheduled interleavings.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        var iterations = args.Length > 0 && int.TryParse(args[0], out var parsed) ? parsed : 200;

        Console.WriteLine($"Running Coyote PBR renderer tests with {iterations} iterations...");
        Console.WriteLine();

        var tests = new (string Name, Func<Task> Action)[]
        {
            ("EnqueueRacingWorkersRunningOut_StrandsNoBuild", TraceMeshBuildsTests.EnqueueRacingWorkersRunningOut_StrandsNoBuild),
            ("TakeRacingPublish_SeesWholeResultsOnce", TraceMeshBuildsTests.TakeRacingPublish_SeesWholeResultsOnce),
            ("CancelRacingRun_HandsOverAWholeBuildOrNone", TraceMeshBuildsTests.CancelRacingRun_HandsOverAWholeBuildOrNone),
            ("CloseRacingWorkersAndTake_HandsOverNothingAfterAndLeavesNoWorker", TraceMeshBuildsTests.CloseRacingWorkersAndTake_HandsOverNothingAfterAndLeavesNoWorker),
            ("RunToCompletionBesideWorkers_ReturnsWithEveryBuildHandedOver", TraceMeshBuildsTests.RunToCompletionBesideWorkers_ReturnsWithEveryBuildHandedOver),
            ("TakeRacingPublish_SeesWholeHierarchiesOnce", TraceHierarchyBuildsTests.TakeRacingPublish_SeesWholeHierarchiesOnce),
            ("CancelRacingRun_HandsOverAWholeHierarchyOrNone", TraceHierarchyBuildsTests.CancelRacingRun_HandsOverAWholeHierarchyOrNone),
        };

        var failed = 0;
        foreach (var (name, action) in tests)
        {
            // Hang detection stays on: the tests await their tasks, and a worker left waiting is a finding.
            var configuration = Microsoft.Coyote.Configuration.Create().WithTestingIterations((uint)iterations);
            var engine = TestingEngine.Create(configuration, action);
            engine.Run();

            var report = engine.TestReport;
            if (report.NumOfFoundBugs > 0)
            {
                failed++;
                Console.WriteLine($"FAILED  {name}");
                foreach (var bug in report.BugReports) Console.WriteLine($"        {bug}");
            }
            else
            {
                Console.WriteLine($"passed  {name}  ({iterations} iterations explored)");
            }
        }

        Console.WriteLine();
        Console.WriteLine(failed == 0 ? "All Coyote tests passed." : $"{failed} Coyote test(s) FAILED.");
        return failed == 0 ? 0 : 1;
    }
}
