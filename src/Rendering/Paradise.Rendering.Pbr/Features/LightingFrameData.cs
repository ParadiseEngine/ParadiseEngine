using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>The current frame's shadow atlas and admitted light views.</summary>
/// <remarks>View and lookup storage belongs to this frame and must not be retained across renders. The lookups go by the
/// light's index in <see cref="PbrScene.Lights"/>, as <see cref="ShadowView.LightIndex"/> does, not by its slot in the shaders.</remarks>
public readonly record struct ShadowFrameData(
    GraphTexture Atlas,
    SamplerHandle Sampler,
    uint AtlasSize,
    float BlurTexels,
    float CascadeBlend,
    IReadOnlyList<ShadowView> Views,
    ReadOnlyMemory<int> FirstViews,
    ReadOnlyMemory<int> ViewCounts,
    ReadOnlyMemory<float> TexelWorlds)
{
    public static FrameDataKey<ShadowFrameData> Key { get; } = new("Pbr.Shadows");

    public int FirstView(int light) => (uint)light < (uint)FirstViews.Length ? FirstViews.Span[light] : -1;
    public int ViewCount(int light) => (uint)light < (uint)ViewCounts.Length ? ViewCounts.Span[light] : 0;
    public float TexelWorld(int light) => (uint)light < (uint)TexelWorlds.Length ? TexelWorlds.Span[light] : 0f;
}

/// <summary>The current frame's Forward+ froxel light sets (<c>froxelLights</c>) and projection range.</summary>
/// <param name="HasLists">Whether a froxel's set may hold a list as well as its masks: the frame has lights past
/// binning's mask limit.</param>
/// <param name="Decals">The decals' sets, a froxel's each, in the same buffer.</param>
/// <param name="FogVolumes">The fog volumes' sets in the same buffer: a froxel's each, or a screen tile's in a frame
/// whose fog is marched.</param>
public readonly record struct LightGridFrameData(
    GraphBuffer Lists,
    ulong BufferBytes,
    int TilesX,
    int TilesY,
    int ZSlices,
    float Near,
    float Far,
    bool HasLists = false,
    FroxelSetTable Decals = default,
    FroxelSetTable FogVolumes = default)
{
    public static FrameDataKey<LightGridFrameData> Key { get; } = new("Pbr.LightGrid");
}

/// <summary>Where one kind's sets lie in the frame's <c>froxelLights</c>: the decals' or the fog volumes' (#621).</summary>
/// <param name="FirstRecord">The record of the first set; zero where the frame binned none of the kind, and its
/// readers walk every one.</param>
/// <param name="HasLists">Whether a set may hold a list as well as its masks.</param>
public readonly record struct FroxelSetTable(int FirstRecord, bool HasLists);
