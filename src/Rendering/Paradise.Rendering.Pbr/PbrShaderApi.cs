namespace Paradise.Rendering.Pbr;

/// <summary>The version of the PBR shader API, the names of <c>Shaders/Common</c> a game shader may rely on.</summary>
/// <remarks><see cref="Version"/> is the C# twin of <c>PARADISE_PBR_SHADER_API</c> in <c>Common/shaderApi.slang</c>;
/// <c>Shaders/SHADER_API.md</c> (packed as <c>shaders/SHADER_API.md</c>) lists the API and what each version
/// changed. A program compiled against the headers records their version in its reflection
/// (<see cref="ShaderProgramDesc.ShaderApis"/>), and <see cref="PbrRenderer.RegisterMaterialProgram(ShaderProgramDesc, string, string)"/>
/// refuses one of another version: its layout may still match while what the engine writes into it means something else.</remarks>
public static class PbrShaderApi
{
    /// <summary>The name the headers record their version under in <see cref="ShaderProgramDesc.ShaderApis"/>.</summary>
    public const string Name = "Paradise.Rendering.Pbr";

    /// <summary>The shader API version of this engine's headers.</summary>
    public const int Version = 5;

    /// <summary>The version <paramref name="program"/> was compiled against, or null when it records none.</summary>
    public static int? VersionOf(ShaderProgramDesc program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return program.ShaderApis.TryGetValue(Name, out var version) ? version : null;
    }

    /// <summary>Throws unless <paramref name="program"/> was compiled against this engine's shader API.</summary>
    internal static void EnsureCompatible(ShaderProgramDesc program)
    {
        var version = VersionOf(program);
        if (version == Version) return;
        var compiledAgainst = version is { } number
            ? $"PBR shader API {number}"
            : "no PBR shader API version (headers older than API 2, or none at all)";
        throw new InvalidOperationException(
            $"Custom material program{(program.Name is null ? "" : $" '{program.Name}'")} was compiled against " +
            $"{compiledAgainst}, but this renderer is PBR shader API {Version}. Rebuild the shader against this " +
            "Paradise.Rendering.Pbr package's headers (#include \"Common/pbrCore.slang\"); shaders/SHADER_API.md in the " +
            "package lists what changed between the versions.");
    }
}
