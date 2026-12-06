using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>Lets the scene's blend margins be found on several threads (<see cref="SdfField.ParallelMargins"/>):
/// the switch <see cref="SdfFeatures.ParallelMargins"/>, off by default. It adds no pass.</summary>
/// <remarks>The margins come out the same to the bit either way, so the switch may be flipped
/// between any two frames; the frame after it packs with the new choice.</remarks>
public sealed class SdfParallelMarginsFeature : IRenderFeature
{
    private readonly SdfContext _ctx;

    internal SdfParallelMarginsFeature(SdfContext ctx) => _ctx = ctx;

    public FeatureDefinition Definition => SdfFeatures.ParallelMargins;
    public FrameRequirements Requires => FrameRequirements.None;

    public void Resize(uint width, uint height)
    {
    }

    public void Setup(in FrameContext frame)
    {
    }

    public void OnEnabledChanged(bool enabled) => _ctx.SceneData.ParallelMargins = enabled;

    public void Dispose()
    {
    }
}
