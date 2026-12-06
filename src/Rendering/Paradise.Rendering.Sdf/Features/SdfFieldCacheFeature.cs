using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>The field cache: a volume over a grid scene's grid holding the field at each texel's
/// centre, rebuilt when the scene changes, which the far part of shadow rays samples instead of
/// folding the grid's lists.</summary>
public sealed class SdfFieldCacheFeature : IRenderFeature
{
    private readonly SdfContext _ctx;
    private readonly ComputePipelineHandle[] _pipelines = new ComputePipelineHandle[3];
    private readonly BindGroupLayoutDesc[] _layouts = new BindGroupLayoutDesc[3];
    private readonly GraphBinding[] _bindings = new GraphBinding[16];
    private int _variant;
    private int _builtVersion = -1;
    private (int X, int Y, int Z) _dims;
    private SdfFieldCacheUniformsGpu _uniforms;

    internal SdfFieldCacheFeature(SdfContext ctx)
    {
        _ctx = ctx;
        for (var variant = 1; variant < 3; variant++)
        {
            var program = SdfContext.LoadProgram("Shaders.sdfFieldCache" + SdfSceneData.ProgramSuffix(variant));
            SdfUniformLayout.ValidateShapes(program);
            SdfUniformLayout.ValidateFieldCache(program);
            _layouts[variant] = SdfContext.FindGroup(program, 0);
            _pipelines[variant] = ctx.Renderer.CreateComputePipeline(program, "cacheMain");
        }
    }

    public FeatureDefinition Definition => SdfFeatures.FieldCache;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether the last frame this feature ran in offered the cache: a grid scene's.</summary>
    public bool Ran { get; private set; }

    /// <summary>Whether the last frame this feature ran in built the cache again.</summary>
    public bool Built { get; private set; }

    public void Resize(uint width, uint height)
    {
    }

    public void OnEnabledChanged(bool enabled)
    {
        Ran = false;
        _builtVersion = -1;
    }

    private static float Setting(string name, float fallback) =>
        float.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;

    public void Setup(in FrameContext frame)
    {
        Ran = false;
        Built = false;
        var data = _ctx.SceneData;
        data.Upload(_ctx);
        if (!data.UsesGrid) return;
        var grid = data.Grid;
        if (grid.Dims.X == 0) return;
        data.DeclareGridBuild(frame.Graph);
        _variant = data.ProgramVariant;

        var extent = new Vector3(grid.Dims.X, grid.Dims.Y, grid.Dims.Z) * grid.Cell;
        var maxTexels = Setting("PARADISE_SDF_CACHE_MAX", 16f * 1024 * 1024);
        var texel = MathF.Max(grid.Cell * Setting("PARADISE_SDF_CACHE_TEXEL", 0.5f), MathF.Cbrt(extent.X * extent.Y * extent.Z / maxTexels));
        var dims = ((int)MathF.Ceiling(extent.X / texel), (int)MathF.Ceiling(extent.Y / texel), (int)MathF.Ceiling(extent.Z / texel));
        var covered = new Vector3(dims.Item1, dims.Item2, dims.Item3) * texel;
        _uniforms = new SdfFieldCacheUniformsGpu
        {
            Origin = new Vector4(grid.Origin, texel),
            Scale = new Vector4(Vector3.One / covered, Setting("PARADISE_SDF_CACHE_NEAR", 0.5f)),
            Dims = new Vector4(dims.Item1, dims.Item2, dims.Item3, Setting("PARADISE_SDF_CACHE_TRACE", 1e9f) * texel),
            Tuning = new Vector4(Setting("PARADISE_SDF_CACHE_NEAR", 0.5f), Setting("PARADISE_SDF_CACHE_MARGIN", 1f) * texel,
                Setting("PARADISE_SDF_CACHE_MODE", 0f), Setting("PARADISE_SDF_CACHE_STEP", 0f)),
        };
        _ctx.Renderer.UpdateBuffer<SdfFieldCacheUniformsGpu>(_ctx.FieldCacheUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref _uniforms, 1));
        var recreated = _ctx.Targets.Ensure(SdfTargets.FieldCache, new TextureDesc(
            null, (uint)dims.Item1, (uint)dims.Item2, (uint)dims.Item3, 1, 1, TextureDimension.D3, SdfTargets.FieldCacheFormat,
            TextureUsage.StorageBinding | TextureUsage.TextureBinding));
        recreated |= _ctx.Targets.Ensure(SdfTargets.FieldCacheParity, new TextureDesc(
            null, (uint)dims.Item1, (uint)dims.Item2, (uint)dims.Item3, 1, 1, TextureDimension.D3, SdfTargets.FieldCacheFormat,
            TextureUsage.StorageBinding | TextureUsage.TextureBinding));
        var volume = frame.Graph.Texture(SdfTargets.FieldCache);
        var parity = frame.Graph.Texture(SdfTargets.FieldCacheParity);
        if (recreated || dims != _dims || data.FieldVersion != _builtVersion)
        {
            if (dims != _dims) Console.Error.WriteLine($"field cache {dims} texel {texel:F3} cell {grid.Cell:F3} grid {grid.Dims} {dims.Item1 * dims.Item2 * dims.Item3 * 8 / 1048576} MiB");
            _dims = dims;
            _builtVersion = data.FieldVersion;
            var layout = _layouts[_variant];
            frame.Graph.AddComputePass("Sdf.FieldCache", RenderPassEvent.BeforeShadows, offset: 1)
                .NeverCull()
                .BindGroup(0, "SdfFieldCache", layout, SdfContext.Declared(layout,
                [
                    GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes),
                    GraphBinding.Buffer(1, data.ShapeBuffer, 0, data.ShapeBytes),
                    GraphBinding.Buffer(7, data.LightBuffer, 0, data.LightBytes),
                    GraphBinding.Buffer(9, data.GridBuffer, 0, data.GridBytes),
                    GraphBinding.Buffer(11, data.InstanceBuffer, 0, data.InstanceBytes),
                    GraphBinding.Buffer(12, data.GroupShapeBuffer, 0, data.GroupShapeBytes),
                    GraphBinding.StorageTexture(18, volume),
                    GraphBinding.StorageTexture(21, parity),
                    GraphBinding.Buffer(20, _ctx.FieldCacheUniforms, 0, SdfContext.FieldCacheBytes),
                ], _bindings))
                .Record(this, Record);
            Built = true;
            frame.Blackboard.Publish(SdfResults.FieldCache, volume);
            frame.Blackboard.Publish(SdfResults.FieldCacheParity, parity);
        }
        else
        {
            frame.Blackboard.Publish(SdfResults.FieldCacheHeld, volume);
            frame.Blackboard.Publish(SdfResults.FieldCacheParityHeld, parity);
        }
        Ran = true;
    }

    private static void Record(SdfFieldCacheFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetComputePipeline(self._pipelines[self._variant]);
        pass.SetBindGroup(0);
        var (x, y, z) = self._dims;
        pass.Encoder.Dispatch(new DispatchCommand((uint)(x + 3) / 4, (uint)(y + 3) / 4, (uint)(z + 3) / 4));
    }

    public void Dispose()
    {
        for (var variant = 1; variant < 3; variant++) _ctx.Renderer.DestroyComputePipeline(_pipelines[variant]);
    }
}
