namespace Paradise.Rendering.Pbr;

/// <summary>Validates the PBR program's reflected draw, frame and material blocks and its frame lights against their CPU mirrors.</summary>
/// <remarks>Offsets and sizes are measured on the mirror structs (<see cref="ShaderMirror"/>), so a
/// field that moves in <c>PbrUniforms</c> without moving in the shader fails here.</remarks>
public static class UniformLayoutValidator
{
    /// <summary>Validate the three uniform blocks and the frame lights every PBR material program declares.
    /// Call once per program; throws <see cref="InvalidOperationException"/> naming the first divergence.</summary>
    public static void Validate(ShaderProgramDesc program)
    {
        ValidateDraw(program);
        ValidateFrame(program);

        var material = default(MaterialUniformsGpu);
        ShaderMirror.Uniform(program, "material", ref material)
            .Field("baseColorFactor", ref material.BaseColorFactor)
            .Field("metallicFactor", ref material.MetallicFactor)
            .Field("roughnessFactor", ref material.RoughnessFactor)
            .Field("normalScale", ref material.NormalScale)
            .Field("occlusionStrength", ref material.OcclusionStrength)
            .Field("emissiveFactor", ref material.EmissiveFactor)
            .Field("transmissionFactor", ref material.TransmissionFactor)
            .Field("alphaCutoff", ref material.AlphaCutoff)
            .Field("alphaMasked", ref material.AlphaMasked)
            .Field("extensions", ref material.Extensions)
            .Field("ior", ref material.Ior)
            .Field("baseColorUv", ref material.BaseColorUv)
            .Field("metallicRoughnessUv", ref material.MetallicRoughnessUv)
            .Field("normalUv", ref material.NormalUv)
            .Field("occlusionUv", ref material.OcclusionUv)
            .Field("emissiveUv", ref material.EmissiveUv)
            .Field("procColorA", ref material.ProcColorA)
            .Field("procColorB", ref material.ProcColorB)
            .Field("procParams", ref material.ProcParams)
            .Field("sheenColorFactor", ref material.SheenColorFactor)
            .Field("sheenRoughnessFactor", ref material.SheenRoughnessFactor)
            .Field("specularColorFactor", ref material.SpecularColorFactor)
            .Field("specularFactor", ref material.SpecularFactor)
            .Field("clearcoatFactor", ref material.ClearcoatFactor)
            .Field("clearcoatRoughnessFactor", ref material.ClearcoatRoughnessFactor)
            .Field("clearcoatNormalScale", ref material.ClearcoatNormalScale)
            .Field("anisotropyStrength", ref material.AnisotropyStrength)
            .Field("anisotropyRotation", ref material.AnisotropyRotation)
            .Field("iridescenceFactor", ref material.IridescenceFactor)
            .Field("iridescenceIor", ref material.IridescenceIor)
            .Field("iridescenceThicknessMinimum", ref material.IridescenceThicknessMinimum)
            .Field("iridescenceThicknessMaximum", ref material.IridescenceThicknessMaximum)
            .End();
    }

    /// <summary>Validates the frame uniforms and the frame lights of a program that includes <c>Common/lighting.slang</c>.</summary>
    internal static void ValidateFrame(ShaderProgramDesc program)
    {
        var frame = default(FrameUniformsGpu);
        ShaderMirror.Uniform(program, "frame", ref frame)
            .Field("cameraPos", ref frame.CameraPos)
            .Field("ambient", ref frame.Ambient)
            .Field("ambientEquator", ref frame.AmbientEquator)
            .Field("ambientGround", ref frame.AmbientGround)
            .Field("aaSettings", ref frame.AaSettings)
            .Field("ambientSh", ref frame.AmbientSh)
            .Field("cameraForward", ref frame.CameraForward)
            .Field("clusterParams", ref frame.ClusterParams)
            .Field("shadowSettings", ref frame.ShadowSettings)
            .Field("time", ref frame.Time)
            .Field("shadowFilter", ref frame.ShadowFilter)
            .Field("invViewProj", ref frame.InvViewProj)
            .Field("viewProj", ref frame.ViewProj)
            .Field("contactShadowSettings", ref frame.ContactShadowSettings)
            .Field("lightMasks", ref frame.LightMasks)
            .End();

        var light = default(FrameLightGpu);
        // The shader reads an element as seven words, a light's or a view's: the view spans all of them.
        ShaderMirror.Storage(program, "frameLights", ref light)
            .Field("words", ref light.View)
            .End();
    }

    /// <summary>Validates the <c>draw</c> block of a program that draws scene geometry.</summary>
    internal static void ValidateDraw(ShaderProgramDesc program)
    {
        var draw = default(DrawUniformsGpu);
        DrawFields(ShaderMirror.Uniform(program, "draw", ref draw), ref draw);
    }

    /// <summary>Validates a storage buffer of per-instance draw records.</summary>
    internal static void ValidateInstanceDraws(ShaderProgramDesc program, string bufferName)
    {
        var draw = default(DrawUniformsGpu);
        DrawFields(ShaderMirror.Storage(program, bufferName, ref draw), ref draw);
    }

    private static void DrawFields(ShaderMirror<DrawUniformsGpu> mirror, ref DrawUniformsGpu draw) => mirror
        .Field("mvp", ref draw.Mvp)
        .Field("model", ref draw.Model)
        .Field("normalMatrix", ref draw.NormalMatrix)
        .Field("highlight", ref draw.Highlight)
        .End();
}
