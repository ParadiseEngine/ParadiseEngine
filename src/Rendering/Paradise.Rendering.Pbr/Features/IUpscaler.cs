using System.Numerics;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>What a frame has for rebuilding the output from its render-size scene.</summary>
/// <param name="Color">Linear HDR, before exposure, at <paramref name="RenderSize"/>; already resolved where temporal antialiasing ran.</param>
/// <param name="Depth">The opaque scene's reversed device depth at <paramref name="RenderSize"/>.</param>
/// <param name="Motion"><see cref="PbrResults.MotionVectors"/> at <paramref name="RenderSize"/>; not valid in a frame that produced none.</param>
/// <param name="MotionDepth">The depth of what wrote <paramref name="Motion"/>, blended surfaces included; valid with it.</param>
/// <param name="JitterPixels">The camera's offset this frame in render pixels, from the top left.</param>
/// <param name="HistoryValid">Whether the frame before this one left a history that may be read.</param>
/// <param name="Surfaces">What materials say of their past, this frame and the one before (<see cref="PbrHistory"/>); null in a frame where none does.</param>
internal readonly record struct UpscalingInputs(GraphTexture Color, GraphTexture Depth, GraphTexture Motion, GraphTexture MotionDepth,
    Vector2 JitterPixels, bool HistoryValid, FrameSize RenderSize, FrameSize OutputSize, SurfaceHistoryFrameData? Surfaces = null);

/// <summary>Rebuilds the scene's color at the output size: what <see cref="UpscalingFeature"/> runs between the two sizes.</summary>
internal interface IUpscaler : IEngineProgramUser, IDisposable
{
    /// <summary>Declares the frame's passes and returns their output-size color.</summary>
    GraphTexture AddPasses(in FrameContext frame, in UpscalingInputs inputs);

    /// <summary>A frame with this upscaler's passes was submitted: what it wrote is the next frame's history.</summary>
    void FrameSubmitted() { }

    /// <summary>Lets go of the targets and whatever earlier frames left, for a frame that runs another upscaler or none.</summary>
    void Release();
}
