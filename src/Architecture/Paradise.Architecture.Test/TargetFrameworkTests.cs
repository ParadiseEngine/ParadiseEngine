namespace Paradise.Architecture.Test;

/// <summary>
/// Every project builds for <c>$(ParadiseTargetFrameworks)</c>, net10.0 and net11.0 (src/Directory.Build.props).
/// NativeAOT-LLVM, the only NativeAOT compiler for browser-wasm until .NET 12, ships for .NET 10 only,
/// so a browser app is a net10.0 app and can reference any package; tests run on both runtimes.
/// </summary>
public class TargetFrameworkTests
{
    private const string Frameworks = "$(ParadiseTargetFrameworks)";

    /// <summary>The compiler loads source generators, so they target netstandard2.0.</summary>
    private static bool IsSourceGenerator(ProjectFile project) => project.Name.EndsWith(".Generators", StringComparison.Ordinal);

    [Test]
    public async Task every_project_targets_the_shared_frameworks()
    {
        var offenders = Repository.Projects.Values
            .Where(project => !IsSourceGenerator(project))
            .Where(project => project.Property("TargetFrameworks") != Frameworks || project.Property("TargetFramework") is not null)
            .Select(project => $"{project.Name}: TargetFrameworks must be {Frameworks}")
            .ToArray();
        await Assert.That(offenders).IsEmpty();
    }

    [Test]
    public async Task source_generators_target_netstandard2_0()
    {
        var offenders = Repository.Projects.Values
            .Where(IsSourceGenerator)
            .Where(project => project.Property("TargetFramework") != "netstandard2.0")
            .Select(project => project.Name)
            .ToArray();
        await Assert.That(offenders).IsEmpty();
    }
}
