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

    /// <summary>The program compiled once more with <c>PARADISE_PBR_BINDLESS_MATERIAL</c> defined, SPIR-V alone, which reads
    /// a material from its record: the GPU-driven path draws the program's materials through it where the backend has
    /// bindless tables, so that one multi-draw spans them (#604).</summary>
    /// <remarks>The source reads the material through the accessors of Common/material.slang (<c>materialUniforms()</c>,
    /// <c>materialTexture(name)</c>) and declares bindings of its own with <c>materialParameterBlock</c> and
    /// <c>materialParameterTexture</c>, reading its block through <c>materialParameters(name)</c>. Its vertex entry takes the
    /// record's index at <c>MaterialRecordLocation</c> and returns <c>pbrTransformVertexRecord</c>'s result; its fragment entry
    /// takes <c>RecordFragmentInput</c> and calls <c>selectMaterialRecord</c> before it reads the material. Needs
    /// <see cref="InstancedVertexEntryPoint"/> and <see cref="PreservesMeshBounds"/>, without which the path does not draw the
    /// program. Ignored on a backend without the tables. A program whose own bindings a record does not hold keeps bind
    /// groups, as one registered without this does.</remarks>
    public ShaderProgramDesc? RecordProgram { get; init; }

    /// <summary><see cref="RecordProgram"/>'s vertex entry; <c>vertexMain</c> when null.</summary>
    public string? RecordVertexEntryPoint { get; init; }

    /// <summary><see cref="RecordProgram"/>'s fragment entry; <c>fragmentMain</c> when null.</summary>
    public string? RecordFragmentEntryPoint { get; init; }
}
