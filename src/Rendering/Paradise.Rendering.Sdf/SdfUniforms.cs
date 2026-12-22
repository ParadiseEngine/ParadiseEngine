namespace Paradise.Rendering.Sdf;

// The build generates a struct for each one the shaders lay out in a buffer (ShaderStructsGenerator), named after it with
// Gpu appended and documented in the shader.
// Matrix4x4 bytes are uploaded unchanged: row-major numerics data read column-major supplies the
// transpose that the shader's mul(M, v) needs.

/// <summary>sdfShapes.slang's <c>SdfShape</c>.</summary>
/// <remarks><see cref="SdfField.Shapes"/> packs these; a game shader that includes
/// <c>Common/sdfShapes.slang</c> reads them as its <c>sdfShapes</c> buffer.</remarks>
public partial struct SdfShapeGpu;

/// <summary>Validates that a program's SDF buffers hold the structs the renderer writes them with.</summary>
/// <remarks>The structs are generated from the package's own shaders, so this refuses a game's program compiled against others.</remarks>
public static class SdfUniformLayout
{
    /// <summary>Checks a program that reads the field: a scene pass or the probe trace.</summary>
    /// <param name="program">The reflected program.</param>
    /// <param name="probes">Whether the program lights from the probes, and so declares their uniforms.</param>
    /// <exception cref="InvalidOperationException">Names the first divergence.</exception>
    public static void ValidateScene(ShaderProgramDesc program, bool probes)
    {
        ShaderStruct.VerifyUniform<SdfFrameUniformsGpu>(program, "sdfFrame");

        ValidateShapes(program);
        if (DeclaresLights(program)) ValidateLights(program);
        if (DeclaresHierarchy(program)) ValidateHierarchy(program);
        if (probes) ValidateGi(program);
    }

    /// <summary>Whether a program walks the shapes' bounding hierarchy (<c>sdfBvh</c>), which every
    /// program that selects shapes for its rays does.</summary>
    public static bool DeclaresHierarchy(ShaderProgramDesc program) => Declares(program, "sdfBvh");

    /// <summary>Checks the <c>sdfBvh</c> buffer of a program that selects shapes for its rays.</summary>
    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateHierarchy(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyStorage<SdfBvhNodeGpu>(program, "sdfBvh");
    }

    private static bool Declares(ShaderProgramDesc program, string buffer)
    {
        foreach (var block in program.StorageBlocks)
            if (block.Name == buffer) return true;
        return false;
    }

    /// <summary>Whether a program reads the <c>sdfLights</c> buffer. Programs that light no surface
    /// leave it out of their layout, and the passes that run them bind no lights.</summary>
    public static bool DeclaresLights(ShaderProgramDesc program) => Declares(program, "sdfLights");

    /// <summary>Checks the <c>sdfLights</c> buffer of a program that lights surfaces.</summary>
    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateLights(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyStorage<SdfLightGpu>(program, "sdfLights");
    }

    /// <summary>Checks the <c>sdfShapes</c> buffer of a program that includes <c>Common/sdfShapes.slang</c>.</summary>
    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateShapes(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyStorage<SdfShapeGpu>(program, "sdfShapes");
    }

    /// <summary>Checks the grid build's parameters and items (sdfGridBuild.slang).</summary>
    /// <inheritdoc cref="ValidateScene"/>
    internal static void ValidateGridBuild(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<SdfGridBuildParamsGpu>(program, "gridBuild");
        ShaderStruct.VerifyStorage<SdfGridItemGpu>(program, "gridItems");
    }

    /// <summary>Checks the probe uniforms of a program that reads only them.</summary>
    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateGi(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<SdfGiUniformsGpu>(program, "sdfGi");
    }

    /// <summary>Checks the cone uniforms of the cone prepass and of a scene program that reads its starts.</summary>
    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateCone(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<SdfConeUniformsGpu>(program, "sdfCone");
    }

    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateBloom(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<SdfBloomUniformsGpu>(program, "sdfBloom");
    }

    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateTemporal(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<SdfTemporalUniformsGpu>(program, "sdfTemporal");
    }

    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateFxaa(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<SdfFxaaUniformsGpu>(program, "sdfFxaa");
    }

    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateComposite(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<SdfCompositeUniformsGpu>(program, "sdfComposite");
    }
}
