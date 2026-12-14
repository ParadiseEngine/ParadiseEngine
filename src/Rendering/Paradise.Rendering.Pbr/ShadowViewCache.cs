using System.Numerics;
using System.Runtime.CompilerServices;

namespace Paradise.Rendering.Pbr;

/// <summary>What the shadow atlas kept and redrew in the last frame (#523).</summary>
/// <remarks>Each redrawn view counts once, under the first of its causes in the order of the fields below
/// <see cref="RedrawnTexels"/>.</remarks>
public record struct ShadowCacheStatistics
{
    /// <summary>Local views whose tile kept its depth from an earlier frame: neither culled, recorded nor drawn.</summary>
    public int KeptViews;

    /// <summary>Views cleared and drawn this frame, directional cascades included.</summary>
    public int RedrawnViews;

    /// <summary>Texels of the tiles <see cref="RedrawnViews"/> cleared and drew, their one-texel guards included.</summary>
    public long RedrawnTexels;

    /// <summary>Directional cascades, which move with the camera and are drawn every frame.</summary>
    public int Cascades;

    /// <summary>Views drawn because <see cref="ShadowFeature.ForceRedraw"/> is set.</summary>
    public int Forced;

    /// <summary>Views with no tile to keep: their first frame, a light newly admitted or given back its
    /// shadow, a frame that drew the view but was not submitted, the atlas recreated or the feature switched on.</summary>
    public int Unkept;

    /// <summary>Views whose tile moved or changed size: an atlas repack, or a local light's resolution changing.</summary>
    public int Tile;

    /// <summary>Views whose projection changed: the light moved, turned, or changed its cone or range.</summary>
    public int Light;

    /// <summary>Views that GPU-driven casters reach now or reached when they were last drawn; the CPU cannot see
    /// those casters' levels of detail change, so such views are drawn every frame.</summary>
    public int GpuDriven;

    /// <summary>Views drawn because a caster without a trustworthy box (skinned, dynamic geometry, unknown or
    /// non-affine bounds) is in the frame or left it: it may reach any view, so every local view is drawn.</summary>
    public int Deforming;

    /// <summary>Views a changed caster reaches, where it is now or where it was: one that moved, appeared, left,
    /// changed its geometry, level of detail, material or <see cref="FrameDraw.CastsShadow"/>.</summary>
    public int Casters;
}

/// <summary>Decides which local shadow views keep their atlas tile from the last frame they were drawn, and
/// remembers what each kept tile holds (#523).</summary>
/// <remarks>
/// <para>Each local view (a spot light, or one face of a point light) owns a slot by light index and face. A
/// valid slot remembers the tile and projection it was last drawn with; its tile holds exactly what drawing the
/// view would give with the casters of the last submitted frame (the baseline). A view is a candidate to keep
/// when its slot is valid, its tile and projection are unchanged, no GPU-driven caster can reach it and no caster
/// lacks a box; it is kept when no caster that moved, appeared, left or changed its primitive since the baseline
/// reaches its frustum, where it was or where it is: then every caster that can leave a fragment in the tile is
/// the one that drew it, unchanged.</para>
/// <para>The comparison costs once a frame, whatever the number of views (#533). Each caster is compared with the
/// baseline's caster at the same position as it is added, while the lists line up, and only the positions that
/// changed are listed; the rest of a shifted list is matched by identity. The changed casters' boxes are then
/// tested against the candidates alone, and the walk stops as soon as every candidate is reached: when most
/// casters move, every view is redrawn after a few of them, and a frame with no candidate compares nothing. A view
/// is kept only when the walk went through every change.</para>
/// <para>A view counts as drawn only once its frame was submitted with the atlas pass recorded; a slot whose view
/// is redrawn, or not planned, is invalidated at once. Every submitted frame's casters become the baseline, whether
/// or not they were compared, since every view it drew holds them and every view it kept was compared.</para>
/// </remarks>
internal sealed class ShadowViewCache
{
    private const int FacesPerLight = ShadowAtlasAllocator.MaxViewsPerLight;
    private const int Slots = FrameUniformsGpu.MaxSceneLights * FacesPerLight;

    private struct Entry
    {
        public bool Valid;
        // Drawn while GPU-driven casters reached it: its content can change without the CPU seeing it.
        public bool Volatile;
        public ShadowAtlasTile Tile;
        public Matrix4x4 Vp;
    }

    private struct Pending
    {
        public int Slot;
        public Entry Entry;
    }

    private struct CasterState
    {
        public PbrInstance Instance;
        public PbrPrimitive Primitive;
        public Matrix4x4 Model;
        public Vector3 Min;
        public Vector3 Max;
    }

    // A view that passed every test but the casters': kept unless a changed caster reaches it.
    private struct Candidate
    {
        public int View;
        public int Slot;
        public ShadowAtlasTile Tile;
        public Matrix4x4 Vp;
        public bool Reached;
    }

    // Consecutive candidates of one light, with the world box their frusta lie in.
    private struct Group
    {
        public int Light;
        public int First;
        public int Count;
        public int Remaining;
        public Vector3 Low;
        public Vector3 High;
    }

    private readonly record struct CasterKey(PbrInstance Instance, PbrPrimitive Primitive);

    private sealed class CasterKeyComparer : IEqualityComparer<CasterKey>
    {
        public static readonly CasterKeyComparer Instance = new();

        public bool Equals(CasterKey x, CasterKey y) =>
            ReferenceEquals(x.Instance, y.Instance) && ReferenceEquals(x.Primitive, y.Primitive);

        public int GetHashCode(CasterKey key) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(key.Instance), RuntimeHelpers.GetHashCode(key.Primitive));
    }

    private readonly Entry[] _entries = new Entry[Slots];
    private readonly bool[] _planned = new bool[Slots];
    private readonly Pending[] _pending = new Pending[FrameUniformsGpu.MaxShadowViews];
    private int _pendingCount;
    private bool _frameOpen;

    private readonly Candidate[] _candidates = new Candidate[FrameUniformsGpu.MaxShadowViews];
    private readonly Group[] _groups = new Group[FrameUniformsGpu.MaxShadowViews];
    private int _candidateCount;
    private int _groupCount;
    private int _remaining;

    private CasterState[] _current = [];
    private CasterState[] _committed = [];
    private int _currentCount;
    private int _committedCount;
    // Entries at or past the count that may still hold references, cleared so retired instances are not kept alive.
    private int _currentHigh;
    private int _committedHigh;
    private bool _committedValid;
    private bool _tracking;
    // Whether a caster without a box to trust is in this frame's list, or was in the baseline's.
    private bool _currentUnbounded;
    private bool _committedUnbounded;

    // Positions below the shift whose caster is the baseline's at the same position with another model.
    private int[] _changed = [];
    private int _changedCount;
    // The first position where the lists stop lining up, or -1 where they line up throughout.
    private int _shiftStart = -1;
    private readonly Dictionary<CasterKey, int> _committedIndex = new(CasterKeyComparer.Instance);
    private bool[] _matched = [];
    private int _comparedBoxes;

    /// <summary>Boxes of changed casters this frame's candidates were tested against: where changed casters are
    /// and were, up to the one that left no candidate to reach.</summary>
    public int ComparedBoxes => _comparedBoxes;

    /// <summary>Views <see cref="ResolveCasters"/> decides, in the order <see cref="Plan"/> deferred them.</summary>
    public int CandidateCount => _candidateCount;

    private bool Unbounded => _currentUnbounded || (_committedValid && _committedUnbounded);

    /// <summary>Forgets every kept tile and the caster baseline, as when the atlas is cleared whole or recreated.</summary>
    public void Invalidate()
    {
        for (var slot = 0; slot < Slots; slot++) _entries[slot].Valid = false;
        _pendingCount = 0;
        _committedValid = false;
        _tracking = false;
        Array.Clear(_current, 0, _currentHigh);
        Array.Clear(_committed, 0, _committedHigh);
        _currentCount = _committedCount = _currentHigh = _committedHigh = 0;
        _currentUnbounded = _committedUnbounded = false;
        _changedCount = 0;
        _shiftStart = -1;
        _candidateCount = _groupCount = _remaining = 0;
        _comparedBoxes = 0;
    }

    /// <summary>Starts a frame's plan; every slot the frame does not plan is invalidated by <see cref="EndPlan"/>.</summary>
    public void BeginPlan()
    {
        Array.Clear(_planned);
        _pendingCount = 0;
        _frameOpen = true;
        _candidateCount = _groupCount = _remaining = 0;
        _comparedBoxes = 0;
    }

    /// <summary>Starts this frame's caster list, compared with the baseline as <see cref="AddCaster"/> fills it.</summary>
    public void BeginCasters(int capacity)
    {
        if (_current.Length < capacity)
        {
            var grown = new CasterState[DrawBufferCapacity.Grow(_current.Length, capacity)];
            Array.Copy(_current, grown, _currentHigh);
            _current = grown;
        }
        _currentCount = 0;
        _changedCount = 0;
        _shiftStart = -1;
        _currentUnbounded = false;
        _tracking = true;
    }

    /// <summary>Adds a caster that draws into shadow views this frame, with its world box, NaN when it has none to
    /// trust, and compares it with the baseline's caster at the same position while the two lists line up.</summary>
    public void AddCaster(PbrInstance instance, PbrPrimitive primitive, in Matrix4x4 model, Vector3 min, Vector3 max)
    {
        var position = _currentCount++;
        ref var state = ref _current[position];
        state.Instance = instance;
        state.Primitive = primitive;
        state.Model = model;
        state.Min = min;
        state.Max = max;
        if (float.IsNaN(min.X)) _currentUnbounded = true;
        // Without a baseline nothing is kept, so there is nothing to compare.
        if (_shiftStart >= 0 || !_committedValid) return;
        if (position >= _committedCount)
        {
            _shiftStart = position;
            return;
        }
        ref readonly var then = ref _committed[position];
        if (!ReferenceEquals(instance, then.Instance) || !ReferenceEquals(primitive, then.Primitive))
        {
            _shiftStart = position;
            return;
        }
        if (model == then.Model) return;
        if (_changed.Length == _changedCount) Array.Resize(ref _changed, DrawBufferCapacity.Grow(_changed.Length, _changedCount + 1));
        _changed[_changedCount++] = position;
    }

    /// <summary>Ends this frame's caster list.</summary>
    public void EndCasters()
    {
        if (_currentHigh > _currentCount) Array.Clear(_current, _currentCount, _currentHigh - _currentCount);
        _currentHigh = _currentCount;
        // Casters past the end of a shorter list left.
        if (_committedValid && _shiftStart < 0 && _currentCount < _committedCount) _shiftStart = _currentCount;
    }

    /// <summary>Why <paramref name="view"/> is drawn this frame, or null when only the casters can decide: then it is
    /// a candidate, which <see cref="ResolveCasters"/> keeps or redraws.</summary>
    /// <param name="index">The view's index in the frame's views, handed back by <see cref="Keeps"/>.</param>
    /// <param name="gpuReaches">Whether GPU-driven casters may reach the view this frame.</param>
    /// <remarks>A drawn view's slot is invalidated until the frame is submitted.</remarks>
    public ShadowRedrawCause? Plan(in ShadowView view, int index, bool gpuReaches)
    {
        var slot = view.LightIndex * FacesPerLight + view.Face;
        _planned[slot] = true;
        ref readonly var entry = ref _entries[slot];
        ShadowRedrawCause? cause =
            !entry.Valid || !_committedValid ? ShadowRedrawCause.Unkept
            : entry.Tile != view.Tile ? ShadowRedrawCause.Tile
            : entry.Vp != view.Vp ? ShadowRedrawCause.Light
            : entry.Volatile || gpuReaches ? ShadowRedrawCause.GpuDriven
            : Unbounded ? ShadowRedrawCause.Deforming
            : null;
        if (cause is null) AddCandidate(in view, index, slot);
        else Drawn(slot, view.Tile, view.Vp, gpuReaches);
        return cause;
    }

    /// <summary>Candidate <paramref name="k"/>: whether it keeps its tile, and its index in the frame's views.</summary>
    public bool Keeps(int k, out int view)
    {
        ref readonly var candidate = ref _candidates[k];
        view = candidate.View;
        return !candidate.Reached;
    }

    /// <summary>Walks the casters that changed since the baseline, testing the boxes they had and have against the
    /// candidates, until none is left to reach; the candidates reached are drawn, the others kept.</summary>
    public void ResolveCasters()
    {
        if (_remaining == 0) return;
        for (var g = 0; g < _groupCount; g++) Pad(ref _groups[g]);
        for (var k = 0; k < _changedCount; k++)
        {
            ref readonly var then = ref _committed[_changed[k]];
            ref readonly var now = ref _current[_changed[k]];
            if (Reaches(then.Min, then.Max) || Reaches(now.Min, now.Max)) return;
        }
        if (_shiftStart >= 0) MatchShifted(_shiftStart);
    }

    /// <summary>Invalidates every slot this frame did not plan: another view may draw over its old tile.</summary>
    public void EndPlan()
    {
        for (var slot = 0; slot < Slots; slot++)
            if (!_planned[slot]) _entries[slot].Valid = false;
    }

    /// <summary>Commits the frame: the views it drew count as drawn when it was submitted with the atlas pass
    /// recorded, and its casters become the baseline when it was submitted.</summary>
    public void EndFrame(bool submitted, bool recorded)
    {
        if (!_frameOpen) return;
        _frameOpen = false;
        if (submitted && recorded)
            for (var i = 0; i < _pendingCount; i++) _entries[_pending[i].Slot] = _pending[i].Entry;
        _pendingCount = 0;
        if (!_tracking) return;
        _tracking = false;
        if (!submitted) return;
        (_current, _committed) = (_committed, _current);
        (_currentHigh, _committedHigh) = (_committedHigh, _currentHigh);
        _committedCount = _currentCount;
        _committedUnbounded = _currentUnbounded;
        _currentCount = 0;
        _committedValid = true;
    }

    private void Drawn(int slot, ShadowAtlasTile tile, in Matrix4x4 vp, bool gpuReaches)
    {
        _entries[slot].Valid = false;
        _pending[_pendingCount++] = new Pending
        {
            Slot = slot,
            Entry = new Entry { Valid = true, Volatile = gpuReaches, Tile = tile, Vp = vp },
        };
    }

    private void AddCandidate(in ShadowView view, int index, int slot)
    {
        if (_groupCount == 0 || _groups[_groupCount - 1].Light != view.LightIndex)
        {
            _groups[_groupCount++] = new Group
            {
                Light = view.LightIndex,
                First = _candidateCount,
                Low = new Vector3(float.PositiveInfinity),
                High = new Vector3(float.NegativeInfinity),
            };
        }
        ref var group = ref _groups[_groupCount - 1];
        group.Count++;
        group.Remaining++;
        Extend(ref group, view.Vp);
        _candidates[_candidateCount++] = new Candidate { View = index, Slot = slot, Tile = view.Tile, Vp = view.Vp };
        _remaining++;
    }

    // Grows the group's box over the corners of a frustum; a frustum that does not invert reaches everywhere.
    private static void Extend(ref Group group, in Matrix4x4 vp)
    {
        if (!Matrix4x4.Invert(vp, out var inverse))
        {
            group.Low = new Vector3(float.NegativeInfinity);
            group.High = new Vector3(float.PositiveInfinity);
            return;
        }
        for (var c = 0; c < 8; c++)
        {
            var corner = Vector4.Transform(new Vector4((c & 1) == 0 ? -1f : 1f, (c & 2) == 0 ? -1f : 1f, (c & 4) == 0 ? 0f : 1f, 1f), inverse);
            var point = new Vector3(corner.X, corner.Y, corner.Z) / corner.W;
            group.Low = Vector3.Min(group.Low, point);
            group.High = Vector3.Max(group.High, point);
        }
    }

    // Generous for the rounding of the inverse; the frustum test that follows is the exact one.
    private static void Pad(ref Group group)
    {
        var pad = (group.High - group.Low) * 1e-3f + new Vector3(1e-3f);
        if (!float.IsFinite(pad.X + pad.Y + pad.Z))
        {
            group.Low = new Vector3(float.NegativeInfinity);
            group.High = new Vector3(float.PositiveInfinity);
            return;
        }
        group.Low -= pad;
        group.High += pad;
    }

    // Draws every candidate the box reaches; true once no candidate is left.
    private bool Reaches(Vector3 min, Vector3 max)
    {
        _comparedBoxes++;
        for (var g = 0; g < _groupCount; g++)
        {
            ref var group = ref _groups[g];
            if (group.Remaining == 0) continue;
            if (max.X < group.Low.X || max.Y < group.Low.Y || max.Z < group.Low.Z
                || min.X > group.High.X || min.Y > group.High.Y || min.Z > group.High.Z) continue;
            for (var k = group.First; k < group.First + group.Count; k++)
            {
                ref var candidate = ref _candidates[k];
                if (candidate.Reached || !Visibility.IntersectsFrustum(min, max, candidate.Vp)) continue;
                candidate.Reached = true;
                group.Remaining--;
                _remaining--;
                Drawn(candidate.Slot, candidate.Tile, in candidate.Vp, gpuReaches: false);
            }
        }
        return _remaining == 0;
    }

    // Casters added, removed or reordered: match the rest by identity rather than by position.
    private void MatchShifted(int start)
    {
        if (_matched.Length < _committedCount) _matched = new bool[DrawBufferCapacity.Grow(_matched.Length, _committedCount)];
        Array.Clear(_matched, start, _committedCount - start);
        for (var i = start; i < _committedCount; i++)
            _committedIndex.TryAdd(new CasterKey(_committed[i].Instance, _committed[i].Primitive), i);
        var done = false;
        for (var i = start; i < _currentCount && !done; i++)
        {
            ref readonly var now = ref _current[i];
            if (_committedIndex.TryGetValue(new CasterKey(now.Instance, now.Primitive), out var then) && !_matched[then])
            {
                _matched[then] = true;
                if (now.Model != _committed[then].Model)
                    done = Reaches(_committed[then].Min, _committed[then].Max) || Reaches(now.Min, now.Max);
            }
            else
            {
                done = Reaches(now.Min, now.Max);
            }
        }
        for (var i = start; i < _committedCount && !done; i++)
            if (!_matched[i]) done = Reaches(_committed[i].Min, _committed[i].Max);
        _committedIndex.Clear();
    }
}

/// <summary>Why a shadow view was drawn instead of keeping its tile; see <see cref="ShadowCacheStatistics"/>.</summary>
internal enum ShadowRedrawCause : byte
{
    Cascade,
    Forced,
    Unkept,
    Tile,
    Light,
    GpuDriven,
    Deforming,
    Casters,
}
