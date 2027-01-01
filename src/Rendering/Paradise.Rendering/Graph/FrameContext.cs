namespace Paradise.Rendering.Graph;

/// <summary>Everything a feature is given for one frame's <see cref="IRenderFeature.Setup"/>.
/// A struct handed by reference: it carries no state of its own beyond the frame's sizes and
/// requirements, and the objects it points at outlive the frame.</summary>
public readonly struct FrameContext
{
    /// <summary>The context of a frame drawn at the size it is shown at.</summary>
    public FrameContext(FrameGraph graph, uint width, uint height, FrameRequirements requirements, FrameBlackboard blackboard)
        : this(graph, new FrameSize(width, height), new FrameSize(width, height), new FrameSize(width, height), requirements, blackboard)
    {
    }

    /// <param name="size">The one of the two sizes the feature works at, as <see cref="Width"/> and <see cref="Height"/>.</param>
    internal FrameContext(FrameGraph graph, FrameSize size, FrameSize renderSize, FrameSize outputSize,
        FrameRequirements requirements, FrameBlackboard blackboard)
    {
        Graph = graph;
        Width = size.Width;
        Height = size.Height;
        RenderSize = renderSize;
        OutputSize = outputSize;
        Requirements = requirements;
        Blackboard = blackboard;
    }

    public FrameGraph Graph { get; }

    /// <summary>The width of the scene's color at this feature's place in the setup order, as <see cref="IRenderFeature.Resize"/>
    /// was told it: <see cref="RenderSize"/>'s before <see cref="RenderPipeline.OutputSizeOrder"/>, <see cref="OutputSize"/>'s from there on.</summary>
    /// <remarks>A feature whose passes run on the other side of the stretch from where it sets up names the size it means instead.</remarks>
    public uint Width { get; }

    /// <summary>The height, as <see cref="Width"/>.</summary>
    public uint Height { get; }

    /// <summary>The size the scene is drawn at, and that of its depth, normals and motion.</summary>
    public FrameSize RenderSize { get; }

    /// <summary>The size of the finished frame and of the backbuffer.</summary>
    public FrameSize OutputSize { get; }

    /// <summary>The union of every enabled feature's <see cref="IRenderFeature.Requires"/>.</summary>
    public FrameRequirements Requirements { get; }

    public FrameBlackboard Blackboard { get; }

    /// <summary>The registry behind the graph. Every target a feature declares lives here.</summary>
    public GraphTextureRegistry Textures =>
        Graph.Textures ?? throw new System.InvalidOperationException("The graph owns no textures.");

    /// <summary>The 1×1 black fallback, for a binding this frame does not use.</summary>
    public GraphTexture Black => Graph.Texture(Textures.Black);
}
