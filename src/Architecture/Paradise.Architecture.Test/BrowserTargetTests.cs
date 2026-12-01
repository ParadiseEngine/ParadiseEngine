namespace Paradise.Architecture.Test;

/// <summary>
/// Which packages a browser build can use. NativeAOT-LLVM, the only NativeAOT compiler for
/// browser-wasm until .NET 12, ships for .NET 10 only, so a browser app is a net10.0 app and every
/// package it references needs a net10.0 build. Each package therefore either targets
/// <c>$(ParadiseBrowserTargetFrameworks)</c> (net10.0 and net11.0) or is listed here as desktop or
/// tooling only.
/// </summary>
public class BrowserTargetTests
{
    private const string BrowserTargets = "$(ParadiseBrowserTargetFrameworks)";

    /// <summary>Packages no browser build uses: native desktop backends and build-time tooling.</summary>
    private static readonly string[] s_desktopOnly =
    [
        // Native desktop backends: Dawn, SDL, Noesis's desktop runtime, the Wwise SDK shim.
        "Paradise.Rendering.WebGPU", "Paradise.Windowing.Sdl", "Paradise.Hosting.Desktop", "Paradise.Ui.Noesis", "Paradise.Audio.Wwise",
        // Build-time tooling a shipped game never needs (see ProjectGraphTests).
        "Paradise.Assets.Pipeline", "Paradise.Assets.Project", "Paradise.Assets.Documents", "Paradise.Export",
        "Paradise.Cli", "Paradise.Cli.Host", "Paradise.Cli.Extensibility",
    ];

    [Test]
    public async Task every_package_is_browser_capable_or_listed_as_desktop_only()
    {
        var undecided = Packages()
            .Where(project => !s_desktopOnly.Contains(project.Name) && project.Property("TargetFrameworks") != BrowserTargets)
            .Select(project => $"{project.Name}: TargetFrameworks must be {BrowserTargets}, or list it in s_desktopOnly")
            .ToArray();
        await Assert.That(undecided).IsEmpty();
    }

    [Test]
    public async Task desktop_only_packages_exist_and_target_net11_only()
    {
        var packages = Packages().ToDictionary(project => project.Name, StringComparer.Ordinal);
        var stale = s_desktopOnly
            .Where(name => !packages.TryGetValue(name, out var project) || project.Property("TargetFrameworks") is not null)
            .ToArray();
        await Assert.That(stale).IsEmpty();
    }

    /// <summary>The net10.0 build would fail anyway; this names the reference that breaks it.</summary>
    [Test]
    public async Task browser_packages_reach_no_desktop_only_package()
    {
        var offenders = Packages()
            .Where(project => project.Property("TargetFrameworks") == BrowserTargets)
            .SelectMany(project => Repository.Closure(project.Name)
                .Where(reached => s_desktopOnly.Contains(reached))
                .Select(reached => $"{project.Name} -> {reached}"))
            .ToArray();
        await Assert.That(offenders).IsEmpty();
    }

    private static IEnumerable<ProjectFile> Packages() => Repository.Projects.Values.Where(project => project.IsPackable);
}
