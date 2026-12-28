using WebGpuSharp;
using WebGpuSharp.FFI;
using WgComputePipeline = WebGpuSharp.ComputePipeline;
using WgComputePipelineHandle = WebGpuSharp.FFI.ComputePipelineHandle;
using WgRenderPipeline = WebGpuSharp.RenderPipeline;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>A native pipeline the backend was asked for: waiting in <see cref="PipelineBuilder"/>'s queue, being built
/// by Dawn, or built.</summary>
/// <remarks>Everything but <see cref="Complete"/>'s bookkeeping runs on the thread that owns the device. Dawn calls
/// <see cref="Complete"/> inside a wait made on that thread (its requests are <c>WaitAnyOnly</c>), never on its own.</remarks>
internal abstract class DeferredPipeline
{
    internal enum Stage : byte
    {
        /// <summary>In the queue: no stream has bound it, or no lane has taken it yet.</summary>
        Queued,

        /// <summary>Dawn is building it.</summary>
        Building,

        /// <summary>Dawn's asynchronous creation reported an error; it is created again synchronously where it is bound,
        /// so its error reaches the device as before.</summary>
        Failed,

        Built,

        /// <summary>Destroyed before it was built; a build still running is dropped when Dawn ends it.</summary>
        Abandoned,
    }

    /// <summary>What the pipeline report says of it, once built.</summary>
    internal readonly record struct Description(PipelineKind Kind, string? Program, string? EntryPoint, string? FragmentEntryPoint);

    public Stage State { get; protected set; }

    /// <summary>A submitted stream binds it.</summary>
    public bool Needed { get; set; }

    /// <summary>Dawn holds a request for it whose callback has not run yet.</summary>
    public bool InFlight { get; private set; }

    /// <summary>The future of its request while <see cref="InFlight"/>.</summary>
    public Future Future { get; private set; }

    public Description? Report { get; set; }

    /// <summary>The queue it waits in, if a <see cref="PipelineBuilder"/> builds it.</summary>
    public PipelineBuilder? Queue { get; set; }

    /// <summary>The time the thread that owns the device spent on it: creating it, waiting for it and building it.</summary>
    public TimeSpan Spent { get; set; }

    /// <summary>Hands the pipeline to Dawn's asynchronous creation.</summary>
    public void Request()
    {
        Future = RequestNative();
        InFlight = true;
        State = Stage.Building;
    }

    /// <summary>Builds the pipeline on this thread, synchronously.</summary>
    public abstract void Build();

    /// <summary>Drops what the pipeline still needs to be built.</summary>
    public void Abandon()
    {
        if (State is Stage.Built or Stage.Abandoned) return;
        if (State == Stage.Queued) Queue?.Drop(this);
        State = Stage.Abandoned;
        DropRecipe();
    }

    /// <summary>Dawn's answer to <see cref="Request"/>; takes the native pipeline it carries, or releases it.</summary>
    internal void Complete(CreatePipelineAsyncStatus status, nuint native, string? message)
    {
        InFlight = false;
        if (State != Stage.Building)
        {
            ReleaseNative(native);
            return;
        }
        if (status == CreatePipelineAsyncStatus.Success && native != 0)
        {
            Adopt(native);
            State = Stage.Built;
            DropRecipe();
            return;
        }
        ReleaseNative(native);
        FailureMessage = message;
        State = Stage.Failed;
    }

    /// <summary>What Dawn said when its asynchronous creation failed.</summary>
    public string? FailureMessage { get; private set; }

    protected abstract Future RequestNative();

    protected abstract void Adopt(nuint native);

    protected abstract void ReleaseNative(nuint native);

    protected abstract void DropRecipe();

    protected void MarkBuilt()
    {
        State = Stage.Built;
        DropRecipe();
    }
}

/// <inheritdoc/>
internal abstract class DeferredPipeline<T> : DeferredPipeline where T : class
{
    /// <summary>The native pipeline once <see cref="DeferredPipeline.Stage.Built"/>; null before.</summary>
    public T? Native { get; protected set; }
}

/// <summary>A render or depth-only pipeline, with the descriptor it is built from.</summary>
internal sealed class DeferredRenderPipeline(RenderPipelineRecipe recipe, NativeReferences references) : DeferredPipeline<WgRenderPipeline>
{
    private RenderPipelineRecipe? _recipe = recipe;

    public override void Build()
    {
        var recipe = _recipe ?? throw new InvalidOperationException("The pipeline was destroyed before it was built.");
        Native = recipe.CreateNow();
        references.Hold(Native);
        MarkBuilt();
    }

    protected override Future RequestNative() =>
        (_recipe ?? throw new InvalidOperationException("The pipeline was destroyed before it was built.")).Request(this);

    protected override void Adopt(nuint native)
    {
        Native = new RenderPipelineHandle(native).ToSafeHandle();
        references.Hold(Native);
    }

    protected override void ReleaseNative(nuint native)
    {
        if (native != 0) new RenderPipelineHandle(native).Release();
    }

    protected override void DropRecipe() => _recipe = null;
}

/// <summary>A compute pipeline, with what it is built from.</summary>
internal sealed class DeferredComputePipeline(ComputePipelineRecipe recipe, NativeReferences references) : DeferredPipeline<WgComputePipeline>
{
    private ComputePipelineRecipe? _recipe = recipe;

    public override void Build()
    {
        var recipe = _recipe ?? throw new InvalidOperationException("The pipeline was destroyed before it was built.");
        Native = recipe.CreateNow();
        references.Hold(Native);
        MarkBuilt();
    }

    protected override Future RequestNative() =>
        (_recipe ?? throw new InvalidOperationException("The pipeline was destroyed before it was built.")).Request(this);

    protected override void Adopt(nuint native)
    {
        Native = new WgComputePipelineHandle(native).ToSafeHandle();
        references.Hold(Native);
    }

    protected override void ReleaseNative(nuint native)
    {
        if (native != 0) new WgComputePipelineHandle(native).Release();
    }

    protected override void DropRecipe() => _recipe = null;
}
