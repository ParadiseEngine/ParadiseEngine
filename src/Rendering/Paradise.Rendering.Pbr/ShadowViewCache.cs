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
/// view would give with the casters of the last submitted frame (the baseline). Each frame the casters are
/// compared with the baseline once: every caster that moved, appeared, left or changed its primitive adds the box
/// it had and the box it has to a list of dirty boxes. A view is kept when its slot is valid, its tile and
/// projection are unchanged, no GPU-driven caster can reach it, no caster lacks a box, and no dirty box meets its
/// frustum: then every caster that can leave a fragment in the tile is the one that drew it, unchanged.</para>
/// <para>A view counts as drawn only once its frame was submitted with the atlas pass recorded; a slot whose view
/// is redrawn, or not planned, is invalidated at once, and the baseline advances only on submitted frames.</para>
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

    private CasterState[] _current = [];
    private CasterState[] _committed = [];
    private int _currentCount;
    private int _committedCount;
    // Entries at or past the count that may still hold references, cleared so retired instances are not kept alive.
    private int _currentHigh;
    private int _committedHigh;
    private bool _committedValid;
    private bool _tracking;
    private bool _unbounded;

    private Vector3[] _dirtyMin = [];
    private Vector3[] _dirtyMax = [];
    private int _dirtyCount;
    private readonly Dictionary<CasterKey, int> _committedIndex = new(CasterKeyComparer.Instance);
    private bool[] _matched = [];

    // The dirty boxes that meet the region of the light last asked about: its views test only these.
    private int[] _near = [];
    private int _nearCount;
    private int _nearLight = -1;

    /// <summary>Dirty boxes this frame: where changed casters are and were.</summary>
    public int DirtyBoxes => _dirtyCount;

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
        _dirtyCount = 0;
        _nearLight = -1;
    }

    /// <summary>Starts a frame's plan; every slot the frame does not plan is invalidated by <see cref="EndPlan"/>.</summary>
    public void BeginPlan()
    {
        Array.Clear(_planned);
        _pendingCount = 0;
        _frameOpen = true;
        _nearLight = -1;
    }

    /// <summary>Starts this frame's caster list, compared with the baseline by <see cref="CompareCasters"/>.</summary>
    public void BeginCasters(int capacity)
    {
        if (_current.Length < capacity)
        {
            var grown = new CasterState[DrawBufferCapacity.Grow(_current.Length, capacity)];
            Array.Copy(_current, grown, _currentHigh);
            _current = grown;
        }
        _currentCount = 0;
        _tracking = true;
    }

    /// <summary>Adds a caster that draws into shadow views this frame, with its world box, NaN when it has none to trust.</summary>
    public void AddCaster(PbrInstance instance, PbrPrimitive primitive, in Matrix4x4 model, Vector3 min, Vector3 max)
    {
        ref var state = ref _current[_currentCount++];
        state.Instance = instance;
        state.Primitive = primitive;
        state.Model = model;
        state.Min = min;
        state.Max = max;
    }

    /// <summary>Lists where the casters changed since the baseline: the boxes every changed caster had and has.</summary>
    public void CompareCasters()
    {
        if (_currentHigh > _currentCount) Array.Clear(_current, _currentCount, _currentHigh - _currentCount);
        _currentHigh = _currentCount;
        _dirtyCount = 0;
        _unbounded = false;
        for (var i = 0; i < _currentCount && !_unbounded; i++)
            if (float.IsNaN(_current[i].Min.X)) _unbounded = true;
        // Without a baseline no slot is valid, so every view is drawn whatever this finds.
        if (!_committedValid || _unbounded) return;
        var aligned = Math.Min(_currentCount, _committedCount);
        var start = 0;
        for (; start < aligned; start++)
        {
            ref readonly var now = ref _current[start];
            ref readonly var then = ref _committed[start];
            if (!ReferenceEquals(now.Instance, then.Instance) || !ReferenceEquals(now.Primitive, then.Primitive)) break;
            if (now.Model != then.Model) Changed(in then, in now);
        }
        if (start < _currentCount || start < _committedCount) MatchShifted(start);
    }

    // Casters added, removed or reordered: match the rest by identity rather than by position.
    private void MatchShifted(int start)
    {
        if (_matched.Length < _committedCount) _matched = new bool[DrawBufferCapacity.Grow(_matched.Length, _committedCount)];
        Array.Clear(_matched, start, _committedCount - start);
        for (var i = start; i < _committedCount; i++)
            _committedIndex.TryAdd(new CasterKey(_committed[i].Instance, _committed[i].Primitive), i);
        for (var i = start; i < _currentCount; i++)
        {
            ref readonly var now = ref _current[i];
            if (_committedIndex.TryGetValue(new CasterKey(now.Instance, now.Primitive), out var then) && !_matched[then])
            {
                _matched[then] = true;
                if (now.Model != _committed[then].Model) Changed(in _committed[then], in now);
            }
            else
            {
                AddDirty(now.Min, now.Max);
            }
        }
        for (var i = start; i < _committedCount; i++)
            if (!_matched[i]) AddDirty(_committed[i].Min, _committed[i].Max);
        _committedIndex.Clear();
    }

    private void Changed(in CasterState then, in CasterState now)
    {
        AddDirty(then.Min, then.Max);
        AddDirty(now.Min, now.Max);
    }

    private void AddDirty(Vector3 min, Vector3 max)
    {
        if (float.IsNaN(min.X))
        {
            _unbounded = true;
            return;
        }
        if (_dirtyMin.Length == _dirtyCount)
        {
            var capacity = DrawBufferCapacity.Grow(_dirtyMin.Length, _dirtyCount + 1);
            Array.Resize(ref _dirtyMin, capacity);
            Array.Resize(ref _dirtyMax, capacity);
        }
        _dirtyMin[_dirtyCount] = min;
        _dirtyMax[_dirtyCount] = max;
        _dirtyCount++;
    }

    /// <summary>Whether <paramref name="view"/> keeps its tile this frame, and if not, why it is drawn.</summary>
    /// <param name="lightViews">Every view of the view's light this frame, whose frusta bound where its dirty boxes are looked for.</param>
    /// <param name="gpuReaches">Whether GPU-driven casters may reach the view this frame.</param>
    /// <returns>Null when the view keeps its tile; otherwise the cause, and the slot is invalidated until the frame is submitted.</returns>
    public ShadowRedrawCause? Plan(in ShadowView view, ReadOnlySpan<ShadowView> lightViews, bool gpuReaches)
    {
        var slot = view.LightIndex * FacesPerLight + view.Face;
        _planned[slot] = true;
        ref var entry = ref _entries[slot];
        ShadowRedrawCause? cause =
            !entry.Valid ? ShadowRedrawCause.Unkept
            : entry.Tile != view.Tile ? ShadowRedrawCause.Tile
            : entry.Vp != view.Vp ? ShadowRedrawCause.Light
            : entry.Volatile || gpuReaches ? ShadowRedrawCause.GpuDriven
            : _unbounded ? ShadowRedrawCause.Deforming
            : DirtyReaches(view, lightViews) ? ShadowRedrawCause.Casters
            : null;
        if (cause is null) return null;
        entry.Valid = false;
        _pending[_pendingCount++] = new Pending
        {
            Slot = slot,
            Entry = new Entry { Valid = true, Volatile = gpuReaches, Tile = view.Tile, Vp = view.Vp },
        };
        return cause;
    }

    /// <summary>Invalidates every slot this frame did not plan: another view may draw over its old tile.</summary>
    public void EndPlan()
    {
        for (var slot = 0; slot < Slots; slot++)
            if (!_planned[slot]) _entries[slot].Valid = false;
    }

    private bool DirtyReaches(in ShadowView view, ReadOnlySpan<ShadowView> lightViews)
    {
        if (_dirtyCount == 0) return false;
        if (_nearLight != view.LightIndex) CollectNear(view.LightIndex, lightViews);
        for (var n = 0; n < _nearCount; n++)
        {
            var i = _near[n];
            if (Visibility.IntersectsFrustum(_dirtyMin[i], _dirtyMax[i], view.Vp)) return true;
        }
        return false;
    }

    // The dirty boxes that meet the world box of the light's frusta, so each of its views tests only those.
    private void CollectNear(int light, ReadOnlySpan<ShadowView> lightViews)
    {
        _nearLight = light;
        _nearCount = 0;
        var low = new Vector3(float.PositiveInfinity);
        var high = new Vector3(float.NegativeInfinity);
        foreach (var view in lightViews)
        {
            if (!Matrix4x4.Invert(view.Vp, out var inverse))
            {
                low = new Vector3(float.NegativeInfinity);
                high = new Vector3(float.PositiveInfinity);
                break;
            }
            for (var c = 0; c < 8; c++)
            {
                var corner = Vector4.Transform(new Vector4((c & 1) == 0 ? -1f : 1f, (c & 2) == 0 ? -1f : 1f, (c & 4) == 0 ? 0f : 1f, 1f), inverse);
                var point = new Vector3(corner.X, corner.Y, corner.Z) / corner.W;
                low = Vector3.Min(low, point);
                high = Vector3.Max(high, point);
            }
        }
        // Generous for the rounding of the inverse; the frustum test that follows is the exact one.
        var pad = (high - low) * 1e-3f + new Vector3(1e-3f);
        if (!float.IsFinite(pad.X + pad.Y + pad.Z))
        {
            low = new Vector3(float.NegativeInfinity);
            high = new Vector3(float.PositiveInfinity);
        }
        low -= pad;
        high += pad;
        if (_near.Length < _dirtyCount) _near = new int[DrawBufferCapacity.Grow(_near.Length, _dirtyCount)];
        for (var i = 0; i < _dirtyCount; i++)
        {
            var min = _dirtyMin[i];
            var max = _dirtyMax[i];
            if (max.X >= low.X && max.Y >= low.Y && max.Z >= low.Z && min.X <= high.X && min.Y <= high.Y && min.Z <= high.Z)
                _near[_nearCount++] = i;
        }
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
        _currentCount = 0;
        _committedValid = true;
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
