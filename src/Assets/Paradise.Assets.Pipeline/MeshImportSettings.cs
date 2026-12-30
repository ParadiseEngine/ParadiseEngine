using Paradise.Assets.Documents;

namespace Paradise.Assets.Pipeline;

/// <summary>The lossless steps a mesh is optimized with, each on its own; see <see cref="MeshOptimization"/>.</summary>
/// <param name="Deduplicate">Merge vertices whose every attribute is bitwise equal.</param>
/// <param name="VertexCache">Reorder triangles to reuse transformed vertices.</param>
/// <param name="VertexFetch">Order vertices by first use.</param>
/// <param name="Overdraw">Also reorder runs of triangles to shade fewer hidden pixels, using the vertex cache at most this many times worse; null does not.</param>
public readonly record struct MeshOptimizationSettings(bool Deduplicate, bool VertexCache, bool VertexFetch, float? Overdraw);

/// <summary>The <c>[mesh]</c> domain, in the sidecar of a <c>.mesh</c> or <c>.skinnedmesh</c> document: whether the build optimizes the cooked mesh, and with which steps.</summary>
/// <remarks>
/// Off unless <c>optimize = true</c>. Which draws can take a new triangle order is the author's to say, per asset: the
/// model's alpha mode does not prove it, as a material can be replaced after the cook. <c>vertex_cache = false</c> keeps
/// the order, since only the vertex cache and overdraw steps move triangles.
/// </remarks>
public sealed class MeshImportSettings : IImportSettingsDomain
{
    public const string Domain = "mesh";

    /// <summary><c>optimize = true</c>: merge equal vertices, then order triangles for the vertex cache and vertices for fetching. The keys below adjust it.</summary>
    public const string OptimizeKey = "optimize";

    public const string DeduplicateKey = "deduplicate";

    public const string VertexCacheKey = "vertex_cache";

    public const string VertexFetchKey = "vertex_fetch";

    /// <summary><c>overdraw = 1.05</c>: the overdraw step, and the vertex cache efficiency it may give up (5%).</summary>
    public const string OverdrawKey = "overdraw";

    /// <summary>No order uses the vertex cache three times worse than an optimized one on purpose; a percentage typed as the ratio does.</summary>
    private const float MaxOverdraw = 3f;

    public static MeshImportSettings Instance { get; } = new();

    private MeshImportSettings()
    {
    }

    /// <inheritdoc />
    public string Name => Domain;

    /// <inheritdoc />
    public string? Problem(CanonicalTomlTable settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        foreach (var (key, value) in settings)
        {
            switch (key)
            {
                case OptimizeKey or DeduplicateKey or VertexCacheKey or VertexFetchKey:
                    if (value is not bool) return $"sets {key} = {value} in [{Domain}]; expected true or false";
                    break;

                case OverdrawKey:
                    if (Ratio(value) is null) return $"sets {key} = {value} in [{Domain}]; expected how much worse the vertex cache may be used, from 1.0 to {MaxOverdraw:0.0} (1.05 is 5%)";
                    break;

                default:
                    return $"holds '{key}' in [{Domain}], which is not a mesh setting";
            }
        }

        // A step without the switch, or no step with it, would read as an optimized mesh and build a plain one.
        if (settings.Value(OptimizeKey) is not true)
        {
            var step = settings.Select(pair => pair.Key).FirstOrDefault(key => key != OptimizeKey);
            return step is null ? null : $"sets {step} in [{Domain}] without {OptimizeKey} = true, so nothing reads it";
        }

        var steps = Read(settings);
        if (steps is { Overdraw: not null, VertexCache: false })
        {
            return $"sets {OverdrawKey} with {VertexCacheKey} = false in [{Domain}]; it moves triangles too, and starts from the order {VertexCacheKey} makes";
        }

        return steps is { Deduplicate: false, VertexCache: false, VertexFetch: false }
            ? $"sets {OptimizeKey} = true in [{Domain}] and turns every step off"
            : null;
    }

    /// <summary>The steps a table without a <see cref="Problem"/> asks for; null when it, or its absence, asks for none.</summary>
    public MeshOptimizationSettings? Optimization(CanonicalTomlTable? settings)
        => settings?.Value(OptimizeKey) is true ? Read(settings) : null;

    private static MeshOptimizationSettings Read(CanonicalTomlTable settings) => new(
        settings.Value(DeduplicateKey) is not false,
        settings.Value(VertexCacheKey) is not false,
        settings.Value(VertexFetchKey) is not false,
        Ratio(settings.Value(OverdrawKey)));

    private static float? Ratio(object? value)
    {
        float? ratio = value switch
        {
            double number => (float)number,
            float number => number,
            long number => number,
            int number => number,
            _ => null,
        };
        return ratio is >= 1f and <= MaxOverdraw ? ratio : null;
    }
}
