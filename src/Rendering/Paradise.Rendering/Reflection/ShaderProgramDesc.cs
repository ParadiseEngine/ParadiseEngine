namespace Paradise.Rendering;

// Descriptor arrays are shared with pipeline/cache keys; callers must not mutate them after use.

/// <summary>One shader module within a <see cref="ShaderProgramDesc"/>: WGSL source plus stage + entry point.</summary>
public sealed record ShaderModuleDesc(
    string Wgsl,
    string EntryPoint,
    ShaderStage Stage)
{
    /// <summary>The program's SPIR-V module, which holds every entry point under its own name; null when
    /// the program was compiled for WGSL only.</summary>
    public ShaderBinary? Spirv { get; init; }
}

/// <summary>A compiled shader binary, read on first use and shared by every module of a program.</summary>
public sealed class ShaderBinary
{
    private readonly Lazy<byte[]> _bytes;

    public ShaderBinary(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        _bytes = new Lazy<byte[]>(bytes);
    }

    /// <summary>A binary produced by <paramref name="load"/> when it is first asked for.</summary>
    public ShaderBinary(Func<byte[]> load)
    {
        ArgumentNullException.ThrowIfNull(load);
        _bytes = new Lazy<byte[]>(load);
    }

    public ReadOnlyMemory<byte> Bytes => _bytes.Value;
}

/// <summary>Describes a binding slot's resource type, visibility and layout requirements.</summary>
/// <remarks>Dynamic offsets are layout properties and require layout rebuilding when enabled.
/// Storage textures require a defined format and access mode. <paramref name="Count"/> above one is an
/// array of resources; zero is an unbounded, partially bound array (a bindless table), which only a
/// backend whose <see cref="IRenderer.SupportsBindless"/> is true accepts.</remarks>
public sealed record BindGroupLayoutEntryDesc(
    uint Binding,
    ShaderStage Visibility,
    BindingResourceType Type,
    ulong MinBufferSize = 0,
    bool HasDynamicOffset = false,
    TextureFormat StorageFormat = TextureFormat.Undefined,
    StorageTextureAccess Access = StorageTextureAccess.WriteOnly,
    uint Count = 1);

/// <summary>One bind group layout (group index + ordered binding entries).</summary>
public sealed record BindGroupLayoutDesc(
    uint GroupIndex,
    BindGroupLayoutEntryDesc[] Entries);

/// <summary>Push constant range visible to a set of stages.</summary>
public sealed record PushConstantRangeDesc(
    ShaderStage Visibility,
    uint Offset,
    uint Size);

/// <summary>Pipeline layout: ordered bind groups and push constant ranges.</summary>
public sealed record PipelineLayoutDesc(
    BindGroupLayoutDesc[] Groups,
    PushConstantRangeDesc[] PushConstants);

/// <summary>One vertex attribute within a buffer layout: shader location, format, byte offset.</summary>
public sealed record VertexAttributeDesc(
    uint ShaderLocation,
    VertexFormat Format,
    ulong Offset);

/// <summary>One vertex buffer layout: stride, step mode, and the attributes it carries.</summary>
public sealed record VertexBufferLayoutDesc(
    ulong Stride,
    VertexStepMode StepMode,
    VertexAttributeDesc[] Attributes);

/// <summary>One field inside a reflected uniform block: name plus byte offset/size in the GPU
/// layout. Array fields appear once with Size = elementStride × count.</summary>
public sealed record UniformFieldDesc(
    string Name,
    uint Offset,
    uint Size);

/// <summary>One reflected constant buffer: its bind point plus the GPU byte layout of its fields.
/// Consumers validate their CPU mirror structs against this (never hand-trusted offsets).</summary>
public sealed record UniformBlockDesc(
    string Name,
    uint Group,
    uint Binding,
    uint SizeBytes,
    UniformFieldDesc[] Fields);

/// <summary>One reflected structured buffer whose element is a struct: its bind point, the
/// element's stride and the GPU byte layout of its fields.</summary>
/// <remarks>Buffers of scalars, vectors or matrices have no entry: their stride is the type's own.
/// A struct whose layout the loader cannot derive has no entry either; its buffer loads and binds like any other.</remarks>
public sealed record StorageBlockDesc(
    string Name,
    uint Group,
    uint Binding,
    uint ElementStride,
    UniformFieldDesc[] Fields)
{
    /// <summary>The fields of each of <see cref="Fields"/> that is itself a struct, by its name, at their offsets from its
    /// start.</summary>
    /// <remarks>What checks a struct an element embeds against the layout it has elsewhere, in a constant buffer say.</remarks>
    public IReadOnlyDictionary<string, UniformFieldDesc[]> StructFields { get; init; } =
        new Dictionary<string, UniformFieldDesc[]>(StringComparer.Ordinal);
}

/// <summary>Slang-reflection-shaped shader program: modules, pipeline layout, vertex inputs, and
/// the uniform-block byte layouts backing the pipeline layout's buffer entries.</summary>
public sealed record ShaderProgramDesc(
    ShaderModuleDesc[] Modules,
    PipelineLayoutDesc Layout,
    VertexBufferLayoutDesc[] VertexBuffers)
{
    /// <summary>The name it was loaded by (<see cref="ShaderProgramLoader.Load"/>'s prefix, or the name given to
    /// <see cref="ShaderProgramLoader.FromCompiled"/>), which reports of the pipelines built from it carry; null for a
    /// program built by hand.</summary>
    public string? Name { get; init; }

    /// <summary>Reflected constant-buffer layouts, one per uniform-buffer binding in
    /// <see cref="Layout"/>. Empty for programs without uniforms.</summary>
    public UniformBlockDesc[] UniformBlocks { get; init; } = [];

    /// <summary>Reflected element layouts, one per storage-buffer binding in <see cref="Layout"/>
    /// whose element is a struct.</summary>
    public StorageBlockDesc[] StorageBlocks { get; init; } = [];

    /// <summary>Maps vertex entry points to their reflected layouts.</summary>
    /// <remarks>VertexBuffers remains the first entry's layout. Selecting another vertex entry must
    /// select its layout too, or mismatched strides can silently drop geometry.</remarks>
    public IReadOnlyDictionary<string, VertexBufferLayoutDesc[]> VertexBuffersByEntryPoint { get; init; } =
        new Dictionary<string, VertexBufferLayoutDesc[]>(StringComparer.Ordinal);

    /// <summary>The version of each shader API the program was compiled against, by API name.</summary>
    /// <remarks>A header declares its version with a <c>[ShaderApi("name", version)]</c> attribute on one of its
    /// parameters, which Slang reflects; the PBR headers' is <c>Paradise.Rendering.Pbr</c>. Empty for a program
    /// built by hand or compiled against headers that declare none.</remarks>
    public IReadOnlyDictionary<string, int> ShaderApis { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);
}
