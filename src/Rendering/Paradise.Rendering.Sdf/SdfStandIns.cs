using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Sdf;

/// <summary>Chooses the group each instance is drawn as: its own, or where it looks small its
/// group's stand-in (<see cref="SdfShapeGroup.StandIn"/>).</summary>
/// <remarks>Any change of choice rebuilds the scene's grid, so the choice is kept while the eye moves
/// less than <see cref="Settle"/> of the distance at which the nearest instance would change: no
/// instance's size on screen has then changed by more than about that share. A camera that only
/// turns never changes it.</remarks>
internal sealed class SdfStandIns
{
    /// <summary>How far the eye may move before the choice is made again, as a share of the nearest
    /// distance at which an instance changes group.</summary>
    /// <remarks>Chosen again every frame, a camera circling 65,536 crowd instances at eye height
    /// rebuilt the grid every frame, 5 ms of GPU time each (#493).</remarks>
    internal const float Settle = 0.1f;

    /// <summary>Instances from which the choice is split across threads.</summary>
    private const int ParallelChoosing = 8192;

    // The groups alone, packed for the spheres their instances are measured by.
    private readonly SdfField _groups = new();
    private Vector4[] _reach = [];
    private SdfStandIn?[] _standIns = [];
    private SdfInstance[] _drawn = [];

    // What the last choice was made from, and the nearest distance at which it would change.
    private SdfInstance[] _chosenFrom = [];
    private int _chosenCount = -1;
    private Vector3 _eye;
    private (float PixelsPerRadius, float PerDistance, float Constant) _view;
    private float _nearest;
    private float[] _partNearest = [];

    /// <summary>How many instances the last choice draws as a stand-in.</summary>
    public int Count { get; private set; }

    /// <summary>The instances as the frame draws them, each placing the group it is drawn as:
    /// <paramref name="scene"/>'s own list where no group has a stand-in.</summary>
    /// <param name="eye">Where the camera is, in the world.</param>
    /// <param name="projection">The camera's projection: its vertical scale turns a size at a
    /// distance into a share of the frame's height.</param>
    /// <param name="height">The frame's height in pixels.</param>
    /// <exception cref="ArgumentException">A group's stand-in is not another group of the scene, or a
    /// group is one the scene rejects.</exception>
    public ReadOnlySpan<SdfInstance> Choose(SdfScene scene, Vector3 eye, in Matrix4x4 projection, uint height)
    {
        var instances = CollectionsMarshal.AsSpan(scene.Instances);
        var groups = scene.Groups;
        var any = false;
        foreach (var group in groups) any |= group.StandIn is not null;
        if (!any || instances.Length == 0)
        {
            (Count, _chosenCount) = (0, -1);
            return instances;
        }

        var same = _chosenCount == instances.Length;
        if (!_groups.Holds([], groups, []))
        {
            _groups.Set([], groups, []);
            same = false;
        }
        if (_reach.Length < groups.Count)
        {
            _reach = new Vector4[Math.Max(groups.Count, _reach.Length * 2)];
            _standIns = new SdfStandIn?[_reach.Length];
        }
        for (var g = 0; g < groups.Count; g++)
        {
            if (groups[g].StandIn is { } standIn) SdfField.RefuseStandInSize(g, standIn);
            same &= _standIns[g] == groups[g].StandIn;
            (_reach[g], _standIns[g]) = (_groups.GroupReach(g), groups[g].StandIn);
        }

        // A sphere of radius r at distance d spans r * M22 * height / d pixels across, through a
        // perspective projection (|M34| = 1, M44 = 0), and r * M22 * height through an orthographic
        // one (M34 = 0, M44 = 1), wherever it lies.
        var view = (MathF.Abs(projection.M22) * height, MathF.Abs(projection.M34), projection.M44);
        if (same && view == _view && Vector3.Distance(eye, _eye) < Settle * _nearest
            && MemoryMarshal.AsBytes(instances).SequenceEqual(MemoryMarshal.AsBytes(_chosenFrom.AsSpan(0, instances.Length))))
            return _drawn.AsSpan(0, instances.Length);

        var count = instances.Length;
        if (_drawn.Length < count)
        {
            _drawn = new SdfInstance[Math.Max(count, _drawn.Length * 2)];
            _chosenFrom = new SdfInstance[_drawn.Length];
        }
        instances.CopyTo(_chosenFrom);
        var parts = count < ParallelChoosing ? 1 : Math.Min(Environment.ProcessorCount * 2, count / 1024);
        if (_partNearest.Length < parts) _partNearest = new float[parts];
        var (pixelsPerRadius, perDistance, constant) = view;
        var (reach, standIns, drawn, chosenFrom, partNearest, groupCount) = (_reach, _standIns, _drawn, _chosenFrom, _partNearest, groups.Count);
        var swapped = 0;
        void Choose(int part)
        {
            var (mine, nearest) = (0, float.PositiveInfinity);
            for (int k = part * count / parts, end = (part + 1) * count / parts; k < end; k++)
            {
                var instance = chosenFrom[k];
                var group = instance.Group;
                drawn[k] = instance;
                // An instance of no group is left for the field to refuse.
                if ((uint)group >= (uint)groupCount || standIns[group] is not { } first) continue;
                var transform = instance.Transform;
                var sphere = reach[group];
                var center = Vector3.Transform(new Vector3(sphere.X, sphere.Y, sphere.Z), transform);
                var radius = sphere.W * new Vector3(transform.M11, transform.M12, transform.M13).Length();
                // Where it would change: the distance at which it spans its group's threshold.
                if (perDistance > 0f) nearest = MathF.Min(nearest, (radius * pixelsPerRadius / first.Pixels - constant) / perDistance);
                var depth = perDistance * Vector3.Distance(center, eye) + constant;
                var pixels = depth > 0f ? radius * pixelsPerRadius / depth : float.PositiveInfinity;
                if (!(pixels < first.Pixels)) continue;
                // Stand-ins chain until one is large enough; the field refuses chains that loop.
                while (standIns[group] is { } standIn && pixels < standIn.Pixels) group = standIn.Group;
                drawn[k] = instance with { Group = group };
                mine++;
            }
            partNearest[part] = nearest;
            Interlocked.Add(ref swapped, mine);
        }
        if (parts == 1) Choose(0);
        else Parallel.For(0, parts, Choose);

        _nearest = float.PositiveInfinity;
        for (var part = 0; part < parts; part++) _nearest = MathF.Min(_nearest, partNearest[part]);
        (Count, _chosenCount, _eye, _view) = (swapped, count, eye, view);
        return _drawn.AsSpan(0, count);
    }
}
