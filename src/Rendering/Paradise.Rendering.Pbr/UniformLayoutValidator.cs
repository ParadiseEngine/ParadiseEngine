namespace Paradise.Rendering.Pbr;

/// <summary>Validates a program's reflected draw, frame and material blocks and its frame lights against the structs the engine writes them with.</summary>
/// <remarks>The structs are generated from the engine's own shaders, so this refuses a game's program compiled against others.</remarks>
public static class UniformLayoutValidator
{
    /// <summary>Validate the three uniform blocks and the frame lights every PBR material program declares.
    /// Call once per program; throws <see cref="InvalidOperationException"/> naming the first divergence.</summary>
    public static void Validate(ShaderProgramDesc program)
    {
        ValidateDraw(program);
        ValidateFrame(program);

        ShaderStruct.VerifyUniform<MaterialUniformsGpu>(program, "material");
    }

    /// <summary>Validates the second material block an extended variant declares.</summary>
    internal static void ValidateExtended(ShaderProgramDesc program) =>
        ShaderStruct.VerifyUniform<ExtendedMaterialUniformsGpu>(program, "materialExtended");

    /// <summary>Validates the block a translucent variant declares.</summary>
    internal static void ValidateDiffuseTransmission(ShaderProgramDesc program) =>
        ShaderStruct.VerifyUniform<DiffuseTransmissionUniformsGpu>(program, "materialDiffuseTransmission");

    /// <summary>Validates the frame uniforms and the frame lights of a program that includes <c>Common/lighting.slang</c>.</summary>
    internal static void ValidateFrame(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<FrameUniformsGpu>(program, "frame");

        var light = default(FrameLightGpu);
        // The shader reads an element as seven words, a light's or a view's: the view spans all of them.
        ShaderMirror.Storage(program, "frameLights", ref light)
            .Field("words", ref light.View)
            .End();
    }

    /// <summary>Validates the <c>draw</c> block of a program that draws scene geometry.</summary>
    internal static void ValidateDraw(ShaderProgramDesc program) =>
        ShaderStruct.VerifyUniform<DrawUniformsGpu>(program, "draw");

    /// <summary>Validates a storage buffer of per-instance draw records.</summary>
    internal static void ValidateInstanceDraws(ShaderProgramDesc program, string bufferName) =>
        ShaderStruct.VerifyStorage<DrawUniformsGpu>(program, bufferName);
}
