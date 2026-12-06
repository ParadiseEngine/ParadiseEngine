using System.Numerics;
using System.Runtime.CompilerServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>Holds renderer resources and frame data shared by SDF features.</summary>
internal sealed class SdfContext : IDisposable
{
    public SdfContext(IRenderer renderer, uint width, uint height)
    {
        Renderer = renderer;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        Targets = new GraphTextureRegistry(renderer);
        BindGroups = new BindGroupCache(renderer);
        LinearClampSampler = renderer.CreateSampler(new SamplerDesc(
            "SdfCompositeSampler",
            SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
            SamplerFilterMode.Linear, SamplerFilterMode.Linear, SamplerFilterMode.Nearest));
        SceneData = new SdfSceneData(renderer);
        GiUniforms = renderer.CreateBuffer(new BufferDesc("SdfGiUniforms", GiBytes, BufferUsage.Uniform | BufferUsage.CopyDst));
        ConeUniforms = renderer.CreateBuffer(new BufferDesc("SdfConeUniforms", ConeBytes, BufferUsage.Uniform | BufferUsage.CopyDst));
        FieldCacheUniforms = renderer.CreateBuffer(new BufferDesc("SdfFieldCacheUniforms", FieldCacheBytes, BufferUsage.Uniform | BufferUsage.CopyDst));
    }

    public static ulong FieldCacheBytes => (ulong)Unsafe.SizeOf<SdfFieldCacheUniformsGpu>();

    /// <summary>Where the field cache's volume lies, written by the field cache in the frames it runs,
    /// which its build and the programs that read it share.</summary>
    public BufferHandle FieldCacheUniforms { get; }

    public static ulong GiBytes => (ulong)Unsafe.SizeOf<SdfGiUniformsGpu>();

    public static ulong ConeBytes => (ulong)Unsafe.SizeOf<SdfConeUniformsGpu>();

    /// <summary>The cone uniforms the cone feature writes in the frames it runs, which the scene
    /// pass's cone programs read with its starts.</summary>
    public BufferHandle ConeUniforms { get; }

    public IRenderer Renderer { get; }
    public GraphTextureRegistry Targets { get; }
    public BindGroupCache BindGroups { get; }
    public SamplerHandle LinearClampSampler { get; }

    /// <summary>The frame uniforms and shapes every field pass binds.</summary>
    public SdfSceneData SceneData { get; }

    /// <summary>The probe uniforms the GI feature writes in the frames it runs.</summary>
    public BufferHandle GiUniforms { get; }

    public uint Width { get; private set; }
    public uint Height { get; private set; }

    // Frame-local: set by RenderFrame before any feature runs.
    public SdfScene Scene { get; private set; } = null!;
    public Matrix4x4 ViewProjection { get; private set; }
    public Matrix4x4 InverseViewProjection { get; private set; }
    public Vector3 CameraPosition { get; private set; }

    /// <summary>The camera's view-projection without this frame's jitter, for reprojection.</summary>
    public Matrix4x4 UnjitteredViewProjection { get; private set; }

    /// <summary>The inverse of <see cref="UnjitteredViewProjection"/>.</summary>
    public Matrix4x4 UnjitteredInverseViewProjection { get; private set; }

    /// <summary>Moves this frame's camera by a fraction of a pixel (x right, y down) before any pass
    /// uploads it: every pass that unprojects through <see cref="ViewProjection"/> sees the same
    /// jittered rays and writes matching depths, with no code of its own.</summary>
    public void Jitter(Vector2 pixels)
    {
        var offset = Matrix4x4.Identity;
        offset.M41 = 2f * pixels.X / Width;
        offset.M42 = -2f * pixels.Y / Height;
        var jittered = UnjitteredViewProjection * offset;
        if (!Matrix4x4.Invert(jittered, out var inverse) || !SdfMath.IsFinite(inverse)) return;
        ViewProjection = jittered;
        InverseViewProjection = inverse;
    }

    public void BeginFrame(SdfScene scene)
    {
        var viewProjection = scene.Camera.View * scene.Camera.Projection;
        // The eye ray is unprojected per pixel, so a camera that cannot be inverted has no rays.
        if (!Matrix4x4.Invert(viewProjection, out var inverse) || !SdfMath.IsFinite(inverse))
            throw new ArgumentException("The SDF camera's view-projection must be finite and invertible.", nameof(scene));
        // The view maps the camera to the origin, so its inverse carries the origin to the camera.
        Matrix4x4.Invert(scene.Camera.View, out var cameraToWorld);
        Scene = scene;
        CameraPosition = cameraToWorld.Translation;
        ViewProjection = viewProjection;
        InverseViewProjection = inverse;
        UnjitteredViewProjection = viewProjection;
        UnjitteredInverseViewProjection = inverse;
        SceneData.BeginFrame();
    }

    public void Resize(uint width, uint height)
    {
        Width = width;
        Height = height;
    }

    public TextureDesc FrameTarget(TextureFormat format) => Target(Width, Height, format);

    public static TextureDesc Target(uint width, uint height, TextureFormat format) => new(
        null, width, height, 1, 1, 1, TextureDimension.D2, format,
        TextureUsage.RenderAttachment | TextureUsage.TextureBinding);

    /// <summary>Records a fullscreen triangle with the pass's group 0.</summary>
    public static void DrawFullscreen(ref PassRecording pass, PipelineHandle pipeline)
    {
        pass.Encoder.SetPipeline(pipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Draw(new DrawCommand(3, 1, 0, 0));
    }

    public static ShaderProgramDesc LoadProgram(string name) =>
        ShaderProgramLoader.Load(typeof(SdfRenderer).Assembly, name);

    /// <summary>The bindings of <paramref name="offered"/> that <paramref name="layout"/> declares, in
    /// <paramref name="scratch"/>. Field programs share their bindings, and one that does not use a
    /// buffer (an unlit pass, say) leaves it out of its layout, where binding it would be an error.</summary>
    public static ReadOnlySpan<GraphBinding> Declared(BindGroupLayoutDesc layout, ReadOnlySpan<GraphBinding> offered, GraphBinding[] scratch)
    {
        var count = 0;
        foreach (var binding in offered)
        {
            foreach (var entry in layout.Entries)
            {
                if (entry.Binding != binding.Binding) continue;
                scratch[count++] = binding;
                break;
            }
        }
        return scratch.AsSpan(0, count);
    }

    public static BindGroupLayoutDesc FindGroup(ShaderProgramDesc program, uint groupIndex)
    {
        foreach (var group in program.Layout.Groups)
            if (group.GroupIndex == groupIndex) return group;
        throw new InvalidOperationException($"Program reflects no bind group {groupIndex}.");
    }

    public void Dispose()
    {
        Renderer.DestroyBuffer(GiUniforms);
        Renderer.DestroyBuffer(ConeUniforms);
        Renderer.DestroyBuffer(FieldCacheUniforms);
        SceneData.Dispose();
        Renderer.DestroySampler(LinearClampSampler);
        BindGroups.Dispose();
        Targets.Dispose();
    }
}
