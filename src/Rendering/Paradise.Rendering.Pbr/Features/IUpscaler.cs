using System.Numerics;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>What a frame has for rebuilding the output from its render-size scene.</summary>
/// <param name="Color">Linear HDR, before exposure, at <paramref name="RenderSize"/>; already resolved where temporal antialiasing ran.</param>
/// <param name="Depth">The scene's reversed device depth at <paramref name="RenderSize"/>.</param>
/// <param name="Motion"><see cref="PbrResults.MotionVectors"/> at <paramref name="RenderSize"/>; not valid in a frame that produced none.</param>
/// <param name="JitterPixels">The camera's offset this frame in render pixels, from the top left.</param>
internal readonly record struct UpscalingInputs(GraphTexture Color, GraphTexture Depth, GraphTexture Motion, Vector2 JitterPixels,
    FrameSize RenderSize, FrameSize OutputSize);

/// <summary>Rebuilds the scene's color at the output size: what <see cref="UpscalingFeature"/> runs between the two sizes.</summary>
internal interface IUpscaler : IEngineProgramUser, IDisposable
{
    /// <summary>Declares the frame's passes and returns their output-size color.</summary>
    GraphTexture AddPasses(in FrameContext frame, in UpscalingInputs inputs);

    /// <summary>Lets go of the targets and whatever earlier frames left, for a frame that needs no upscaling.</summary>
    void Release();
}
