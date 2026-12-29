using Paradise.WebGPU;
using WgComputePipeline = Paradise.WebGPU.ComputePipeline;
using WgRenderPipeline = Paradise.WebGPU.RenderPipeline;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>A native pipeline the backend was asked for: waiting in <see cref="PipelineBuilder"/>'s queue, being built
/// by Dawn, or built.</summary>
/// <remarks>Used from the thread that owns the device only. Dawn completes a request inside a wait made on that thread,
/// never on its own, and <see cref="TryComplete"/> then takes the answer.</remarks>
internal abstract class DeferredPipeline : IDisposable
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

    /// <summary>The future of its last request.</summary>
    public Future Future { get; private set; }

    public Description? Report { get; set; }

    /// <summary>The queue it waits in, if a <see cref="PipelineBuilder"/> builds it.</summary>
    public PipelineBuilder? Queue { get; set; }

    /// <summary>The time the thread that owns the device spent on it: creating it, waiting for it and building it.</summary>
    public TimeSpan Spent { get; set; }

    /// <summary>What Dawn said when its asynchronous creation failed.</summary>
    public string? FailureMessage { get; protected set; }

    /// <summary>Hands the pipeline to Dawn's asynchronous creation.</summary>
    public void Request()
    {
        Future = RequestNative();
        State = Stage.Building;
    }

    /// <summary>Builds the pipeline on this thread, synchronously.</summary>
    public abstract void Build();

    /// <summary>Takes Dawn's answer to <see cref="Request"/> if a wait has completed it; false while Dawn still builds.</summary>
    public abstract bool TryComplete();

    /// <summary>Drops what the pipeline still needs to be built.</summary>
    public void Abandon()
    {
        if (State is Stage.Built or Stage.Abandoned) return;
        if (State == Stage.Queued) Queue?.Drop(this);
        State = Stage.Abandoned;
        DropRecipe();
    }

    /// <summary>Abandons the pipeline, or releases it once built.</summary>
    public void Dispose()
    {
        Abandon();
        ReleaseNative();
    }

    protected abstract Future RequestNative();

    protected abstract void ReleaseNative();

    protected abstract void DropRecipe();
}

/// <inheritdoc/>
internal abstract class DeferredPipeline<T> : DeferredPipeline where T : struct, IDisposable
{
    /// <summary>The native pipeline once <see cref="DeferredPipeline.Stage.Built"/>; null before, and once released.</summary>
    public T? Native { get; private set; }

    protected static InvalidOperationException Destroyed() => new("The pipeline was destroyed before it was built.");

    protected void Adopt(T native)
    {
        Native = native;
        State = Stage.Built;
        DropRecipe();
    }

    /// <summary>Takes the pipeline Dawn answered with, or releases it when nobody waits for it any more.</summary>
    protected void Complete(CreatePipelineAsyncStatus status, T native, string message)
    {
        if (State == Stage.Building && status == CreatePipelineAsyncStatus.Success)
        {
            Adopt(native);
            return;
        }
        native.Dispose();
        if (State != Stage.Building) return;
        FailureMessage = message;
        State = Stage.Failed;
    }

    protected override void ReleaseNative()
    {
        Native?.Dispose();
        Native = null;
    }
}

/// <summary>A render or depth-only pipeline, with what it is built from.</summary>
internal sealed class DeferredRenderPipeline(RenderPipelineRecipe recipe) : DeferredPipeline<WgRenderPipeline>
{
    private RenderPipelineRecipe? _recipe = recipe;
    private Task<CreateRenderPipelineResult>? _request;

    public override void Build() => Adopt((_recipe ?? throw Destroyed()).CreateNow());

    public override bool TryComplete()
    {
        if (_request is not { } request) return true;
        if (!request.IsCompleted) return false;
        _request = null;
        var (status, pipeline, message) = request.GetAwaiter().GetResult();
        Complete(status, pipeline, message);
        return true;
    }

    protected override Future RequestNative()
    {
        _request = (_recipe ?? throw Destroyed()).Request(out var future);
        return future;
    }

    protected override void DropRecipe() => _recipe = null;
}

/// <summary>A compute pipeline, with what it is built from.</summary>
internal sealed class DeferredComputePipeline(ComputePipelineRecipe recipe) : DeferredPipeline<WgComputePipeline>
{
    private ComputePipelineRecipe? _recipe = recipe;
    private Task<CreateComputePipelineResult>? _request;

    public override void Build() => Adopt((_recipe ?? throw Destroyed()).CreateNow());

    public override bool TryComplete()
    {
        if (_request is not { } request) return true;
        if (!request.IsCompleted) return false;
        _request = null;
        var (status, pipeline, message) = request.GetAwaiter().GetResult();
        Complete(status, pipeline, message);
        return true;
    }

    protected override Future RequestNative()
    {
        _request = (_recipe ?? throw Destroyed()).Request(out var future);
        return future;
    }

    protected override void DropRecipe() => _recipe = null;
}
