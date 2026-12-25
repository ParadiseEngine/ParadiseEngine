using System.Collections.Concurrent;
using Paradise.Rendering;

namespace Paradise.Testing;

/// <summary>What <c>PARADISE_REQUIRE_GPU</c> asks of a test run.</summary>
internal enum GpuRequirementLevel
{
    /// <summary>Unset, empty, <c>0</c> or <c>false</c>: a GPU test without a device skips.</summary>
    None,

    /// <summary><c>1</c> or <c>true</c>: a GPU test without a device fails; any adapter will do, a software one included.</summary>
    Any,

    /// <summary><c>hardware</c>: as <see cref="Any"/>, and a GPU test on a software adapter (WARP, lavapipe, SwiftShader)
    /// fails, as does one on an adapter the backend could not identify.</summary>
    Hardware,
}

/// <summary>Skips a GPU test when no device is available, unless the run requires one, and holds a run that requires
/// hardware to it.</summary>
/// <remarks>Linked into each GPU test project. CI sets <c>PARADISE_REQUIRE_GPU=1</c> on the lane that
/// installs a (software) Vulkan driver, so a missing Dawn dependency or adapter fails that lane instead
/// of turning the GPU suite into skips, and <c>PARADISE_REQUIRE_GPU=hardware</c> on the lane that runs on a
/// GPU, as a verification run on a developer's GPU does: there a software adapter fails the tests that got it
/// (#595). Local runs without a GPU keep skipping. Every renderer or device a GPU test creates goes through
/// <see cref="Accept{T}(T)"/>, which also reports the adapter, once a process.</remarks>
internal static class GpuRequirement
{
    public const string EnvironmentVariable = "PARADISE_REQUIRE_GPU";

    /// <summary>A file each adapter line is appended to, which <c>run-tests.sh</c> prints at the end of the GPU phase:
    /// a passing test's output is not shown.</summary>
    public const string ReportVariable = "PARADISE_GPU_REPORT";

    private static readonly ConcurrentDictionary<string, bool> s_reported = new(StringComparer.Ordinal);

    /// <summary>What this run asks.</summary>
    /// <exception cref="InvalidOperationException">The variable holds a value <see cref="Parse"/> does not know.</exception>
    public static GpuRequirementLevel Level => Parse(Environment.GetEnvironmentVariable(EnvironmentVariable));

    public static bool Required => Level != GpuRequirementLevel.None;

    /// <summary>Reads the variable's value, whatever its case and with spaces around it ignored.</summary>
    /// <exception cref="InvalidOperationException">A value that is none of the known ones: a misspelt requirement must
    /// not read as no requirement.</exception>
    public static GpuRequirementLevel Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "0" or "false" => GpuRequirementLevel.None,
        "1" or "true" => GpuRequirementLevel.Any,
        "hardware" => GpuRequirementLevel.Hardware,
        _ => throw new InvalidOperationException(
            $"{EnvironmentVariable} is '{value}'; it is 1 (a GPU test without a device fails), hardware (so does one on a software adapter) or unset."),
    };

    public static void Skip(string reason)
    {
        if (Required)
        {
            throw new InvalidOperationException($"{EnvironmentVariable} is set, but the GPU test could not run: {reason}");
        }

        global::TUnit.Core.Skip.Test(reason);
    }

    /// <summary>Why <paramref name="level"/> refuses <paramref name="adapter"/>, or null where it does not.</summary>
    public static string? Refusal(GpuAdapterInfo? adapter, GpuRequirementLevel level)
    {
        if (level != GpuRequirementLevel.Hardware) return null;
        if (adapter is null)
            return $"{EnvironmentVariable}=hardware, but the backend does not say which adapter it runs on.";
        // Neither a type nor a name: nothing says it is a GPU, which is what the run was to show.
        if (!adapter.IsIdentified)
            return $"{EnvironmentVariable}=hardware, but the backend reported neither a type nor a name for its adapter: {adapter}.";
        return adapter.IsSoftware
            ? $"{EnvironmentVariable}=hardware, but the GPU test got a software adapter: {adapter}. "
                + $"Fix the GPU or its driver, or run with {EnvironmentVariable}=1 to accept a software adapter."
            : null;
    }

    /// <summary>Reports the renderer's adapter and returns the renderer, or disposes it and fails the test where the run
    /// requires hardware and the adapter is a software one.</summary>
    public static T Accept<T>(T renderer) where T : IRenderer => Accept(renderer, renderer.Adapter);

    /// <summary><see cref="Accept{T}(T)"/> for a device that is not an <see cref="IRenderer"/>, with its adapter.</summary>
    public static T Accept<T>(T device, GpuAdapterInfo? adapter)
    {
        string? refusal;
        try
        {
            refusal = Refusal(adapter, Level);
            Report(adapter);
        }
        catch
        {
            (device as IDisposable)?.Dispose();
            throw;
        }
        if (refusal is null) return device;
        (device as IDisposable)?.Dispose();
        throw new InvalidOperationException(refusal);
    }

    /// <summary>Writes the adapter where a person or CI reads it, the first time this process sees it.</summary>
    private static void Report(GpuAdapterInfo? adapter)
    {
        var line = $"GPU adapter: {adapter?.ToString() ?? "not reported by the backend"}";
        if (!s_reported.TryAdd(line, true)) return;
        // In the output of the test that came first, and on the process's own error stream, which the test platform
        // does not capture into a test.
        Console.WriteLine(line);
        try
        {
            using var error = new StreamWriter(Console.OpenStandardError());
            error.WriteLine(line);
            if (Environment.GetEnvironmentVariable(ReportVariable) is { Length: > 0 } file)
                File.AppendAllText(file, line + "\n");
        }
        catch (IOException)
        {
            // A report that cannot be written fails no test.
        }
    }
}
