using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Culls camera draws outside the frustum, and those of instances too small on screen
/// (<see cref="PbrVisibility.MinScreenPixels"/>), while preserving the complete shadow-caster and GI instance sets.</summary>
public sealed class FrustumCullingFeature : IRenderFeature
{
    private readonly PbrContext _ctx;
    private bool[] _opaque = [];
    private bool[] _blend = [];
    private bool _active;
    private bool _frustum;

    internal FrustumCullingFeature(PbrContext ctx) => _ctx = ctx;
    public FeatureDefinition Definition => PbrFeatures.FrustumCulling;
    public FrameRequirements Requires => FrameRequirements.None;
    /// <summary>CPU-path draws outside the frustum.</summary>
    public int CulledDrawCount { get; private set; }

    /// <summary>CPU-path draws inside the frustum whose instance was too small on screen.</summary>
    public int SmallDrawCount { get; private set; }

    public void Setup(in FrameContext frame)
    {
        _frustum = _ctx.Scene.Visibility.FrustumEnabled;
        var size = SizeCulling.Of(_ctx.Scene.Visibility.MinScreenPixels, _ctx.Scene.Lod);
        _active = _frustum || size.Active;
        CulledDrawCount = SmallDrawCount = 0;
        if (!_active) return;
        if (_opaque.Length < _ctx.Opaque.Count) _opaque = new bool[DrawBufferCapacity.Grow(_opaque.Length, _ctx.Opaque.Count)];
        if (_blend.Length < _ctx.Blend.Count) _blend = new bool[DrawBufferCapacity.Grow(_blend.Length, _ctx.Blend.Count)];
        Fill(_ctx.Opaque, _opaque, size.Active);
        Fill(_ctx.Blend, _blend, size.Active);
        frame.Blackboard.Publish(VisibilityFrameData.Key,
            new VisibilityFrameData(_opaque.AsMemory(0, _ctx.Opaque.Count), _blend.AsMemory(0, _ctx.Blend.Count))
            {
                FrustumSkipped = !_frustum,
                Size = size,
            });
    }

    private void Fill(List<FrameDraw> bucket, bool[] visible, bool sizes)
    {
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        for (var i = 0; i < bucket.Count; i++)
        {
            var draw = bucket[i];
            ref readonly var data = ref objects[draw.ObjectIndex];
            visible[i] = !_frustum || !DrawVisibility.TryCameraBounds(_ctx.Frame, _ctx.Materials, in draw, out var min, out var max)
                || Visibility.IntersectsFrustum(min, max, data.Mvp);
            if (!visible[i]) CulledDrawCount++;
            else if (sizes && _ctx.Frame.Sizes.Small(draw.ObjectIndex))
            {
                visible[i] = false;
                SmallDrawCount++;
            }
        }
    }

    public void OnEnabledChanged(bool enabled)
    {
        _active = false;
        CulledDrawCount = SmallDrawCount = 0;
    }

    public void Resize(uint width, uint height) { }
    public void Dispose() { }
}
