namespace Paradise.Rendering.Pbr.Generators;

internal enum ShaderTypeKind
{
    Scalar,
    Vector,
    Matrix,
    Struct,
    Array,
}

/// <summary>A field type the generator can mirror: float, int, uint and bool scalars, float vectors, float4x4,
/// structs of these and arrays of any of them.</summary>
internal sealed class ShaderType
{
    public ShaderTypeKind Kind;
    /// <summary>Slang's scalar spelling: float32, int32, uint32 or bool.</summary>
    public string Scalar = "";
    public int Components = 1;
    public string StructName = "";
    public uint StructSize;
    public List<ShaderField> Fields = [];
    public ShaderType? Element;
    public int Count;
    public uint Stride;
}

internal sealed class ShaderField
{
    public string Name = "";
    public uint Offset;
    public uint Size;
    public ShaderType Type = new();
    public double? Minimum;
    public double? Maximum;
    public double[]? Default;
}

/// <summary>A constant buffer of the program in group 2 at binding 7 or above.</summary>
internal sealed class ShaderBlock
{
    public string Name = "";
    public uint Binding;
    /// <summary>The block's struct, whose size is the buffer's.</summary>
    public ShaderType Type = new();
}

/// <summary>A sampled texture or a sampler of the program in group 2 at binding 7 or above.</summary>
internal sealed class ShaderResource
{
    public string Name = "";
    public uint Binding;
    /// <summary>The engine's BindingResourceType member it binds as.</summary>
    public string Type = "";
}

internal sealed class ShaderParameters
{
    public List<ShaderBlock> Blocks = [];
    public List<ShaderResource> Textures = [];
    public List<ShaderResource> Samplers = [];
    /// <summary>Every struct the blocks use, their own first, each once.</summary>
    public List<ShaderType> Structs = [];
    /// <summary>Why a binding or field could not be mirrored, each naming it.</summary>
    public List<string> Problems = [];
}
