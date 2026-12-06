using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Sdf;

// CPU layouts match the shaders' (Common/sdfField.slang for the scene's), checked against Slang reflection at renderer initialization.
// Matrix4x4 bytes are uploaded unchanged: row-major numerics data read column-major supplies the
// transpose that the shader's mul(M, v) needs.

/// <summary>Mirror of sdfShapes.slang <c>SdfShape</c> (160 B, storage-buffer stride 160).</summary>
/// <remarks><see cref="SdfField.Shapes"/> packs these; a game shader that includes
/// <c>Common/sdfShapes.slang</c> reads them as its <c>sdfShapes</c> buffer.</remarks>
[StructLayout(LayoutKind.Sequential, Size = 160)]
public struct SdfShapeGpu
{
    public Matrix4x4 WorldToLocal;
    public Vector4 Size;             // kind-specific local dimensions
    public Vector4 Params;           // x kind, y operation, z smoothness, w uniform scale
    public Vector4 Bounds;           // xyz world center, w conservative world radius
    public Vector4 AlbedoRoughness;  // rgb linear albedo, a roughness
    public Vector4 EmissiveMetallic; // rgb linear emission, a metallic
    public Vector4 Cull;             // x ray-selection margin past the bounds, y 1 = always selected
}

/// <summary>Mirror of sdfGridBuild.slang <c>SdfGridItem</c> (32 B, storage-buffer stride 32): one
/// bounded item the GPU bins into the grid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
internal struct SdfGridItemGpu
{
    public Vector4 Sphere; // xyz center, w grown radius
    public uint Entry;     // its list entry
    public uint Blends;    // 1 where planes blend toward it
    public uint Pad0;
    public uint Pad1;
}

/// <summary>Mirror of sdfGridBuild.slang <c>SdfGridBuildParams</c> (144 B uniform block).</summary>
[StructLayout(LayoutKind.Sequential, Size = 144)]
internal struct SdfGridBuildParamsGpu
{
    public uint DimsX, DimsY, DimsZ, Cells;
    public Vector4 Origin; // xyz corner, w cell size
    public Vector4 Sizes;  // x guard
    public uint Items, Kept, KeptStart, PoolStart;
    public uint Instances, SceneItems, FirstsAt, Pad;
    public uint KeepsLists, Slack, ArenaStart, ArenaEnd;
    public uint Moves, MovesAt, ReachBound, Stamp;
    public uint StampsAt, SceneShapes, ReachedAt, StagedAt;
    public uint StageBound, Pad1, Pad2, Pad3;
}

/// <summary>Mirror of sdfField.slang <c>SdfInstance</c> (96 B, storage-buffer stride 96).</summary>
[StructLayout(LayoutKind.Sequential, Size = 96)]
internal struct SdfInstanceGpu
{
    public Matrix4x4 WorldToLocal; // world -> the group's space, scale included
    public Vector4 Bounds;         // xyz world center, w world radius past which no shape or blend of the group reaches
    public Vector4 Group;          // x first shape in the group shapes, y their count, z uniform scale
}

/// <summary>Mirror of sdfField.slang <c>SdfLight</c> (64 B, storage-buffer stride 64).</summary>
[StructLayout(LayoutKind.Sequential, Size = 64)]
public struct SdfLightGpu
{
    public Vector4 PositionType;   // xyz position, w: 0 directional / 1 point / 2 spot
    public Vector4 DirectionRange; // xyz surface-to-light, a spot's reversed axis, w range (0 = unbounded)
    public Vector4 ColorShadow;    // rgb linear color × intensity, w: 1 casts shadows
    public Vector4 Spot;           // x cosine of the outer cone angle, y of the inner
}

/// <summary>Mirror of sdfField.slang <c>SdfFrameUniforms</c> (288 B).</summary>
/// <remarks>The lights are not part of it: they are the <c>sdfLights</c> storage buffer.</remarks>
[StructLayout(LayoutKind.Sequential)]
public struct SdfFrameUniformsGpu
{
    public Matrix4x4 InvViewProj; // NDC → world, for the eye ray
    public Matrix4x4 ViewProj;    // world → clip, for the hit's device depth
    public Vector4 Counts;        // x shapes, y lights, z max steps, w max distance
    public Vector4 Trace;         // x surface epsilon, y shadow sharpness (0 = off), z AO strength, w ambient intensity
    public Vector4 SkyZenith;
    public Vector4 SkyHorizon;
    public Vector4 SkyGround;
    public Vector4 FogColor;      // rgb linear color, a density (0 = no fog)
    public Vector4 FogShape;      // x height falloff (0 = uniform), y base height, z start distance, w max opacity
    public Vector4 Reflections;   // x roughest surface that traces its reflection (negative = none), y steps, z longest ray, w 1 = shadowed
    public Vector4 CameraPosition; // xyz the eye, or a point on an orthographic camera's plane
    public Vector4 Occlusion;     // x how far ambient occlusion reaches from a surface, 0 where it does not run
}

/// <summary>Mirror of sdfGi.slang <c>SdfGiUniforms</c> (128 B).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct SdfGiUniformsGpu
{
    public Vector4 Origin;        // xyz world position of probe (0, 0, 0), w spacing
    public Vector4 Counts;        // xyz probes along each axis, w probes per atlas row
    public Vector4 Params;        // x intensity (0 = no probes), y 1 = weigh probes by their stored distances, z normal bias, w rays per probe
    public Vector4 Update;        // x blend weight of this frame's rays, y longest ray, z clearance at which a probe is fully valid, w bounce gain
    public Matrix4x4 RayRotation; // this frame's rotation of the ray set
}

/// <summary>Mirror of sdfCone.slang <c>SdfConeUniforms</c> (16 B): the frame and its tiles, for the
/// cone prepass and the scene programs that read its starts.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct SdfConeUniformsGpu
{
    public uint Width;
    public uint Height;
    public uint TilesX;
    public uint TilesY;
}

/// <summary>Mirror of sdfField.slang <c>SdfFieldCacheUniforms</c> (48 B): where the field cache's
/// volume lies, for its build and the programs that read it.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct SdfFieldCacheUniformsGpu
{
    public Vector4 Origin; // xyz the volume's low corner, w texels a metre
    public Vector4 Dims;   // xyz texels along each axis, w a texel's side
    public Vector4 Bricks; // xyz bricks of 8^3 texels along each axis, w how many the build's list holds, 0 for every brick
}

/// <summary>Mirror of sdfBloom.slang <c>SdfBloomUniforms</c> (16 B).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct SdfBloomUniformsGpu
{
    public Vector4 Threshold; // x threshold, y knee
}

/// <summary>Mirror of sdfTemporal.slang <c>SdfTemporalUniforms</c> (160 B).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct SdfTemporalUniformsGpu
{
    public Vector4 Screen;                     // xy texel size, zw resolution
    public Vector4 Parameters;                 // x history weight, y variance gamma, z 1 = history valid
    public Matrix4x4 InverseViewProjection;    // this frame's camera without its jitter: NDC -> world
    public Matrix4x4 PreviousViewProjection;   // the last submitted frame's camera without its jitter
}

/// <summary>Mirror of sdfFxaa.slang <c>SdfFxaaUniforms</c> (32 B).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct SdfFxaaUniformsGpu
{
    public Vector4 Screen;     // xy texel size, zw resolution
    public Vector4 Parameters; // x relative threshold, y minimum threshold, z subpixel quality
}

/// <summary>Mirror of sdfComposite.slang <c>SdfCompositeUniforms</c> (16 B).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct SdfCompositeUniformsGpu
{
    public Vector4 Tone; // x tonemap mode, y exposure, z bloom intensity
}

/// <summary>Validates reflected SDF buffers against the CPU mirrors above.</summary>
/// <remarks>Offsets and sizes are measured on the mirror structs (<see cref="ShaderMirror"/>), so a
/// field that moves in one without moving in the shader fails here.</remarks>
public static class SdfUniformLayout
{
    /// <summary>Checks a program that reads the field: a scene pass or the probe trace.</summary>
    /// <param name="program">The reflected program.</param>
    /// <param name="probes">Whether the program lights from the probes, and so declares their uniforms.</param>
    /// <exception cref="InvalidOperationException">Names the first divergence.</exception>
    public static void ValidateScene(ShaderProgramDesc program, bool probes)
    {
        var frame = default(SdfFrameUniformsGpu);
        ShaderMirror.Uniform(program, "sdfFrame", ref frame)
            .Field("invViewProj", ref frame.InvViewProj)
            .Field("viewProj", ref frame.ViewProj)
            .Field("counts", ref frame.Counts)
            .Field("trace", ref frame.Trace)
            .Field("skyZenith", ref frame.SkyZenith)
            .Field("skyHorizon", ref frame.SkyHorizon)
            .Field("skyGround", ref frame.SkyGround)
            .Field("fogColor", ref frame.FogColor)
            .Field("fogShape", ref frame.FogShape)
            .Field("reflections", ref frame.Reflections)
            .Field("cameraPosition", ref frame.CameraPosition)
            .Field("occlusion", ref frame.Occlusion)
            .End();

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
        var node = default(SdfBvhNodeGpu);
        ShaderMirror.Storage(program, "sdfBvh", ref node)
            .Field("sphere", ref node.Sphere)
            .Field("link", ref node.Link)
            .End();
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
        var light = default(SdfLightGpu);
        ShaderMirror.Storage(program, "sdfLights", ref light)
            .Field("positionType", ref light.PositionType)
            .Field("directionRange", ref light.DirectionRange)
            .Field("colorShadow", ref light.ColorShadow)
            .Field("spot", ref light.Spot)
            .End();
    }

    /// <summary>Checks the <c>sdfShapes</c> buffer of a program that includes <c>Common/sdfShapes.slang</c>.</summary>
    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateShapes(ShaderProgramDesc program)
    {
        var shape = default(SdfShapeGpu);
        ShaderMirror.Storage(program, "sdfShapes", ref shape)
            .Field("worldToLocal", ref shape.WorldToLocal)
            .Field("size", ref shape.Size)
            .Field("params", ref shape.Params)
            .Field("bounds", ref shape.Bounds)
            .Field("albedoRoughness", ref shape.AlbedoRoughness)
            .Field("emissiveMetallic", ref shape.EmissiveMetallic)
            .Field("cull", ref shape.Cull)
            .End();
    }

    /// <summary>Checks the grid build's parameters and items (sdfGridBuild.slang).</summary>
    /// <inheritdoc cref="ValidateScene"/>
    internal static void ValidateGridBuild(ShaderProgramDesc program)
    {
        var build = default(SdfGridBuildParamsGpu);
        ShaderMirror.Uniform(program, "gridBuild", ref build)
            .Field("dims", ref Unsafe.As<uint, UInt4>(ref build.DimsX))
            .Field("origin", ref build.Origin)
            .Field("sizes", ref build.Sizes)
            .Field("counts", ref Unsafe.As<uint, UInt4>(ref build.Items))
            .Field("placing", ref Unsafe.As<uint, UInt4>(ref build.Instances))
            .Field("lists", ref Unsafe.As<uint, UInt4>(ref build.KeepsLists))
            .Field("patch", ref Unsafe.As<uint, UInt4>(ref build.Moves))
            .Field("patchAt", ref Unsafe.As<uint, UInt4>(ref build.StampsAt))
            .Field("room", ref Unsafe.As<uint, UInt4>(ref build.StageBound))
            .End();
        var item = default(SdfGridItemGpu);
        ShaderMirror.Storage(program, "gridItems", ref item)
            .Field("sphere", ref item.Sphere)
            .Field("entry", ref item.Entry)
            .Field("blends", ref item.Blends)
            .Field("pad0", ref item.Pad0)
            .Field("pad1", ref item.Pad1)
            .End();
    }

    /// <summary>Four uints, as a shader's <c>uint4</c>, over four of a mirror's.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct UInt4
    {
        public uint X, Y, Z, W;
    }

    /// <summary>Checks the probe uniforms of a program that reads only them.</summary>
    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateGi(ShaderProgramDesc program)
    {
        var gi = default(SdfGiUniformsGpu);
        ShaderMirror.Uniform(program, "sdfGi", ref gi)
            .Field("origin", ref gi.Origin)
            .Field("counts", ref gi.Counts)
            .Field("params", ref gi.Params)
            .Field("update", ref gi.Update)
            .Field("rayRotation", ref gi.RayRotation)
            .End();
    }

    /// <summary>Checks the cone uniforms of the cone prepass and of a scene program that reads its starts.</summary>
    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateCone(ShaderProgramDesc program)
    {
        var cone = default(SdfConeUniformsGpu);
        ShaderMirror.Uniform(program, "sdfCone", ref cone)
            .Field("width", ref cone.Width)
            .Field("height", ref cone.Height)
            .Field("tilesX", ref cone.TilesX)
            .Field("tilesY", ref cone.TilesY)
            .End();
    }

    /// <summary>Checks the field cache's uniforms of its build and of a program that reads it.</summary>
    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateFieldCache(ShaderProgramDesc program)
    {
        var cache = default(SdfFieldCacheUniformsGpu);
        ShaderMirror.Uniform(program, "sdfFieldCache", ref cache)
            .Field("origin", ref cache.Origin)
            .Field("dims", ref cache.Dims)
            .Field("bricks", ref cache.Bricks)
            .End();
    }

    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateBloom(ShaderProgramDesc program)
    {
        var bloom = default(SdfBloomUniformsGpu);
        ShaderMirror.Uniform(program, "sdfBloom", ref bloom).Field("threshold", ref bloom.Threshold).End();
    }

    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateTemporal(ShaderProgramDesc program)
    {
        var temporal = default(SdfTemporalUniformsGpu);
        ShaderMirror.Uniform(program, "sdfTemporal", ref temporal)
            .Field("screen", ref temporal.Screen)
            .Field("parameters", ref temporal.Parameters)
            .Field("inverseViewProjection", ref temporal.InverseViewProjection)
            .Field("previousViewProjection", ref temporal.PreviousViewProjection)
            .End();
    }

    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateFxaa(ShaderProgramDesc program)
    {
        var fxaa = default(SdfFxaaUniformsGpu);
        ShaderMirror.Uniform(program, "sdfFxaa", ref fxaa)
            .Field("screen", ref fxaa.Screen)
            .Field("parameters", ref fxaa.Parameters)
            .End();
    }

    /// <inheritdoc cref="ValidateScene"/>
    public static void ValidateComposite(ShaderProgramDesc program)
    {
        var composite = default(SdfCompositeUniformsGpu);
        ShaderMirror.Uniform(program, "sdfComposite", ref composite).Field("tone", ref composite.Tone).End();
    }
}
