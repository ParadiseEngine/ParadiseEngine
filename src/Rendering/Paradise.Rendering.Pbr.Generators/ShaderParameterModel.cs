namespace Paradise.Rendering.Pbr.Generators;

internal enum ShaderTypeKind
{
    Scalar,
    Vector,
    Matrix,
    Struct,
    Array,
}

/// <summary>A field type the generator can mirror: float, int and uint scalars, float vectors, float4x4,
/// structs of these and arrays of any of them.</summary>
internal sealed class ShaderType
{
    public ShaderTypeKind Kind;
    /// <summary>Slang's scalar spelling: float32, int32 or uint32.</summary>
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

/// <summary>What the marked reflection belongs to, which decides how the generated type loads it.</summary>
internal enum ProgramKind
{
    /// <summary>A whole material program: the type's <c>LoadProgram()</c> loads it for <c>RegisterMaterialProgram</c>.</summary>
    Program,

    /// <summary>A surface shader's main program: the type's <c>LoadSurfaceShader()</c> loads the surface's programs for
    /// <c>RegisterSurfaceShader</c>, and a surface without bindings of its own gets no type.</summary>
    Surface,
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

    /// <summary>Whether the program has no binding of its own to mirror, nor one it could not.</summary>
    public bool IsEmpty => Blocks.Count == 0 && Textures.Count == 0 && Samplers.Count == 0 && Problems.Count == 0;
}
