using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>The eye rays' cone prepass: before the scene pass of a grid scene (more than
/// <see cref="SdfGrid.MinShapes"/> shapes, or instances), one beam for each 8x8 tile of pixels
/// marches the field and writes how far along their rays the tile's pixels may start
/// (<see cref="SdfTargets.ConeStarts"/>), which the scene pass reads.</summary>
/// <remarks>
/// <para>A beam holds every eye ray of its tile, padded by a pixel and moved with the frame's
/// jitter, and steps only as far as it stays a hit threshold clear of every surface: no ray starts
/// past a surface it would have hit. Rays that look far, along a street or into the sky, then
/// take a few samples where they took dozens; a tile whose beam reaches the far end is sky
/// without a sample.</para>
/// <para>What changes in the image: a ray that starts near a surface converges to a hit point
/// elsewhere within the hit threshold than one that marched from the eye, which shifts the
/// shading of a few silhouette and edge pixels; and a ray that ran out of its
/// <see cref="SdfTracing.MaxSteps"/> before reaching a distant surface may now reach it. Turn the
/// feature (<see cref="SdfFeatures.Cone"/>) off for the frames of the march from the eye.</para>
/// <para>It runs only for grid scenes: smaller scenes select each ray's shapes along the ray,
/// which a beam has no counterpart for, and take few samples a ray anyway. The scene pass runs
/// programs of their own in the frames it runs (the <c>*Cone</c> entry files), so a frame
/// without it runs exactly the programs it always did.</para>
/// </remarks>
public sealed class SdfConeFeature : IRenderFeature
{
    /// <summary>The side of a tile, in pixels: one beam and one start for each.</summary>
    public const int TileSize = 8;

    private readonly SdfContext _ctx;
    // For the grid ([1]) and for the grid with instances ([2]), as SdfSceneData.ProgramVariant picks.
    private readonly ComputePipelineHandle[] _pipelines = new ComputePipelineHandle[3];
    private readonly BindGroupLayoutDesc[] _layouts = new BindGroupLayoutDesc[3];
    private readonly GraphBinding[] _bindings = new GraphBinding[16];
    private uint _tilesX;
    private uint _tilesY;
    private int _variant;

    internal SdfConeFeature(SdfContext ctx)
    {
        _ctx = ctx;
        for (var variant = 1; variant < 3; variant++)
        {
            var program = SdfContext.LoadProgram("Shaders.sdfCone" + SdfSceneData.ProgramSuffix(variant));
            SdfUniformLayout.ValidateShapes(program);
            SdfUniformLayout.ValidateCone(program);
            _layouts[variant] = SdfContext.FindGroup(program, 0);
            _pipelines[variant] = ctx.Renderer.CreateComputePipeline(program, "coneMain");
        }
        EnsureTarget();
    }

    public FeatureDefinition Definition => SdfFeatures.Cone;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether the last frame this feature ran in marched the beams: a grid scene's.</summary>
    public bool Ran { get; private set; }

    public void Resize(uint width, uint height) => EnsureTarget();

    public void OnEnabledChanged(bool enabled) => Ran = false;

    private void EnsureTarget()
    {
        _tilesX = (_ctx.Width + TileSize - 1) / TileSize;
        _tilesY = (_ctx.Height + TileSize - 1) / TileSize;
        _ctx.Targets.Ensure(SdfTargets.ConeStarts, new TextureDesc(
            null, _tilesX, _tilesY, 1, 1, 1, TextureDimension.D2, SdfTargets.ConeFormat,
            TextureUsage.StorageBinding | TextureUsage.TextureBinding));
    }

    public void Setup(in FrameContext frame)
    {
        Ran = false;
        var data = _ctx.SceneData;
        data.Upload(_ctx);
        if (!data.UsesGrid) return;
        // The beams fold the grid, so they come after its build.
        data.DeclareGridBuild(frame.Graph);
        _variant = data.ProgramVariant;

        var uniforms = new SdfConeUniformsGpu { Width = _ctx.Width, Height = _ctx.Height, TilesX = _tilesX, TilesY = _tilesY };
        _ctx.Renderer.UpdateBuffer<SdfConeUniformsGpu>(_ctx.ConeUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var starts = frame.Graph.Texture(SdfTargets.ConeStarts);
        var layout = _layouts[_variant];
        frame.Graph.AddComputePass("Sdf.Cone", RenderPassEvent.BeforeShadows, offset: 1)
            .BindGroup(0, "SdfCone", layout, SdfContext.Declared(layout,
            [
                GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes),
                GraphBinding.Buffer(1, data.ShapeBuffer, 0, data.ShapeBytes),
                // Never read, but the program's layout declares it with the field it includes, and
                // WebGPU binds every entry of a layout.
                GraphBinding.Buffer(7, data.LightBuffer, 0, data.LightBytes),
                GraphBinding.Buffer(9, data.GridBuffer, 0, data.GridBytes),
                GraphBinding.Buffer(11, data.InstanceBuffer, 0, data.InstanceBytes),
                GraphBinding.Buffer(12, data.GroupShapeBuffer, 0, data.GroupShapeBytes),
                GraphBinding.StorageTexture(13, starts),
                GraphBinding.Buffer(14, _ctx.ConeUniforms, 0, SdfContext.ConeBytes),
            ], _bindings))
            .Record(this, Record);
        frame.Blackboard.Publish(SdfResults.ConeStarts, starts);
        Ran = true;
    }

    private static void Record(SdfConeFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetComputePipeline(self._pipelines[self._variant]);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand((self._tilesX + 7) / 8, (self._tilesY + 7) / 8, 1));
    }

    public void Dispose()
    {
        for (var variant = 1; variant < 3; variant++) _ctx.Renderer.DestroyComputePipeline(_pipelines[variant]);
    }
}
