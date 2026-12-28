namespace Paradise.Rendering.Pbr;

/// <summary>Explicit guarantees and optional entry points for a custom material program.</summary>
public readonly record struct MaterialProgramOptions
{
    /// <summary>The vertex shader stays inside the primitive's uploaded local bounds.</summary>
    public bool PreservesMeshBounds { get; init; }

    /// <summary>Opaque draws may be ordered by program among other opted-in draws, which scenes do by default, and regroup
    /// with them when the scene asks (<see cref="PbrInstancing.OrderByProgram"/>, <see cref="PbrInstancing.PackAndRegroup"/>).</summary>
    public bool AllowsOpaqueReordering { get; init; }

    /// <summary>The shader covers the stock rigid geometry without displacement or fragment discard.</summary>
    /// <remarks>This permits the stock depth path to treat the material as a solid occluder;
    /// reliable bounds and instancing alone do not imply solid coverage.</remarks>
    public bool OpaqueCoverage { get; init; }

    /// <summary>An alpha-masked material's fragments are discarded exactly where the stock material's are.</summary>
    /// <remarks>The fragment entry applies Common/material.slang's
    /// <c>materialCovers(materialCoverageAlpha(texcoord))</c> to the stock texture coordinates, as
    /// <c>resolvePbrSurface</c> does, and to nothing else. The depth + normal prepass and the shadow
    /// casters then cut the material out with the stock shaders, as they do a stock alpha-masked
    /// material, where otherwise they draw its whole triangles. They place the stock vertices:
    /// a displacement in the vertex entry is not followed there.</remarks>
    public bool StockAlphaCutout { get; init; }

    /// <summary>An optional rigid vertex entry that reads per-instance draws through Common/pbrInstancing.slang.</summary>
    public string? InstancedVertexEntryPoint { get; init; }

    /// <summary>An optional fragment entry taking InstancedFragmentInput and reading pbrInstanceDraw(input.instanceDrawIndex).</summary>
    /// <remarks>When omitted, instanced draws use the ordinary fragment entry. That entry must
    /// not read the single-draw uniform; varyings already carry the instance highlight flags.</remarks>
    public string? InstancedFragmentEntryPoint { get; init; }
}
