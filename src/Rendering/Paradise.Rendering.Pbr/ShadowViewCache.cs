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

    /// <summary>Tiles kept for lights that are dark this frame: <see cref="ShadowFeature"/> has no view for them, and needs to
    /// draw none of them when the light comes back. Not counted in <see cref="KeptViews"/>.</summary>
    public int HeldViews;

    /// <summary>Views cleared and drawn this frame, directional cascades included.</summary>
    public int RedrawnViews;

    /// <summary>Texels of the tiles <see cref="RedrawnViews"/> cleared and drew, their one-texel guards included.</summary>
    public long RedrawnTexels;

    /// <summary>Directional cascades, which move with the camera and are drawn every frame.</summary>
    public int Cascades;

    /// <summary>Views drawn because <see cref="ShadowFeature.ForceRedraw"/> is set.</summary>
    public int Forced;

    /// <summary>Views with no tile to keep: their first frame, a light newly admitted or given back its
    /// shadow, a frame that drew the view but was not submitted, the atlas recreated, the feature switched on, or another
    /// <see cref="PbrVisibility.MinShadowTexels"/>.</summary>
    public int Unkept;

    /// <summary>Views whose tile moved or changed size: an atlas repack, or a local light's resolution changing.</summary>
    public int Tile;

    /// <summary>Views whose projection changed: the light moved, turned, or changed its cone or range.</summary>
    public int Light;

    /// <summary>Views that GPU-driven casters reach now or reached when they were last drawn; the CPU cannot see
    /// those casters' levels of detail change, so such views are drawn every frame.</summary>
    public int GpuDriven;

    /// <summary>Views drawn without the casters being compared, in a churn (#533): recent frames redrew nearly every
    /// local view, and a sample of this frame's casters changed, so comparing them all would redraw these anyway.</summary>
    public int Churn;

    /// <summary>Views drawn because a caster without a trustworthy box (skinned, dynamic geometry, unknown or
    /// non-affine bounds) is in the frame or left it: it may reach any view, so every local view is drawn.</summary>
    public int Deforming;


    /// <summary>Views a changed caster reaches, where it is now or where it was: one that moved, appeared, left,
    /// changed its geometry, level of detail, material or <see cref="FrameDraw.CastsShadow"/>, or is cut out under
    /// parallax in a frame whose camera moved.</summary>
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
/// tested against the candidates alone, and the walk stops as soon as every candidate is reached. A view is kept
/// only when the walk went through every change.</para>
/// <para>Churn: after a compared frame where at least an eighth of the casters moved and no more than an eighth of
/// the candidates were kept, comparing would cost more than it saves. A churning frame then looks at a sample of
/// its casters alone, as many as <see cref="Samples"/>, and draws every view, as a forced redraw does; it leaves no
/// baseline. The first frame whose sample did not change since the last, or the first one 2, 4, … 32 frames on,
/// takes every caster again as the next frame's baseline and still draws every view; the frame after it compares
/// in full, and keeps views or churns again.</para>
/// <para>A view counts as drawn only once its frame was submitted with the atlas pass recorded; a slot whose view
/// is redrawn, or not planned, is invalidated at once. Every submitted frame's casters become the baseline, since
/// every view it drew holds them and every view it kept was compared; a submitted frame that took only a sample
/// leaves none.</para>
/// <para>A light that is dark has no view to plan. While the atlas still keeps its place its slots are held
/// (<see cref="Hold"/>): compared with the changed casters as a kept view is, and never drawn. So the slot is as good when
/// the light comes back as if it had stayed on.</para>
/// </remarks>
internal sealed class ShadowViewCache
{
    private const int FacesPerLight = ShadowAtlasAllocator.MaxViewsPerLight;
    private const int InitialSlots = 64 * FacesPerLight;
    private const int InitialViews = 64;
    /// <summary>Casters a churning frame looks at, at most.</summary>
    internal const int Samples = 32;
    private const int LongestProbeInterval = 32;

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
        // Covers other texels than in the frame before, where it stands.
        public bool Recut;
        // Drawn whatever its size, while the views cull small casters.
        public bool AnySize;
    }

    // A view that passed every test but the casters': kept unless a changed caster reaches it.
    private struct Candidate
    {
        // The frame's view, or -1 for a slot held without one.
        public int View;
        public int Slot;
        public ShadowAtlasTile Tile;
        public Matrix4x4 Vp;
        // The world box its frustum lies in.
        public Vector3 Low;
        public Vector3 High;
        public bool Reached;
    }

    // Consecutive candidates of one light, with the world box of those not reached yet.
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

    // By the light's index in the scene and face, and as long as the highest light that ever had a local view needs.
    private Entry[] _entries = new Entry[InitialSlots];
    private bool[] _planned = new bool[InitialSlots];
    // By view, and as long as the most views a frame has planned needs: a view is drawn or a candidate, once.
    private Pending[] _pending = new Pending[InitialViews];
    private int _pendingCount;
    private bool _frameOpen;

    private Candidate[] _candidates = new Candidate[InitialViews];
    private Group[] _groups = new Group[InitialViews];
    private int _candidateCount;
    private int _groupCount;
    private int _remaining;
    // The world box of every candidate not reached yet.
    private Vector3 _low;
    private Vector3 _high;

    private CasterState[] _current = [];
    private CasterState[] _committed = [];
    private int _currentCount;
    private int _committedCount;
    // Entries at or past the count that may still hold references, cleared so retired instances are not kept alive.
    private int _currentHigh;
    private int _committedHigh;
    private bool _committedValid;
    private bool _tracking;
    // Whether a caster without a box to trust is in this frame's list, or in the baseline's.
    private bool _currentUnbounded;
    private bool _committedUnbounded;

    // Positions below the shift whose caster is the baseline's at the same position with another model or cutout.
    private int[] _changed = [];
    private int _changedCount;
    // The first position where the lists stop lining up, or -1 where they line up throughout.
    private int _shiftStart = -1;
    private readonly Dictionary<CasterKey, int> _committedIndex = new(CasterKeyComparer.Instance);
    private bool[] _matched = [];
    private int _comparedBoxes;

    private bool _churn;
    // This frame looked at a sample of its casters alone, and leaves no baseline.
    private bool _sampled;
    // This frame takes every caster again after a churn, and compares none of them.
    private bool _resuming;
    private readonly CasterState[] _sample = new CasterState[Samples];
    private int _sampleCount;
    private int _sampleCapacity;
    private bool _sampleValid;
    private bool _sampleSame;
    private int _probeInterval;
    private int _framesToProbe;

    /// <summary>Boxes of changed casters this frame's candidates were tested against: where changed casters are
    /// and were, up to the one that left no candidate to reach.</summary>
    public int ComparedBoxes => _comparedBoxes;

    /// <summary>Views <see cref="ResolveCasters"/> decides, in the order <see cref="Plan"/> deferred them.</summary>
    public int CandidateCount => _candidateCount;

    /// <summary>Whether recent frames changed so much that the next one looks at a sample of its casters alone,
    /// through <see cref="BeginSample"/>, before it takes them all.</summary>
    public bool Churning => _churn;

    /// <summary>Forgets every kept tile and the caster baseline, as when the atlas is cleared whole or recreated.</summary>
    public void Invalidate()
    {
        for (var slot = 0; slot < _entries.Length; slot++) _entries[slot].Valid = false;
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
        EndChurn();
        _sampled = _resuming = false;
        _probeInterval = 0;
    }

    /// <summary>Starts a frame's plan; every slot the frame does not plan is invalidated by <see cref="EndPlan"/>.</summary>
    public void BeginPlan()
    {
        Array.Clear(_planned);
        _pendingCount = 0;
        _frameOpen = true;
        _candidateCount = _groupCount = _remaining = 0;
        _comparedBoxes = 0;
        _sampled = _resuming = false;
    }

    /// <summary>Starts a churning frame's sample of its casters.</summary>
    /// <returns>The step between the casters to hand to <see cref="Sample"/>, from the first.</returns>
    public int BeginSample(int capacity)
    {
        _sampleSame = _sampleValid && capacity == _sampleCapacity;
        _sampleCapacity = capacity;
        _sampleCount = 0;
        _sampled = true;
        return Math.Max(1, (capacity + Samples - 1) / Samples);
    }

    /// <summary>Adds a caster of the sample, and compares it with the last frame's at the same place.</summary>
    public void Sample(PbrInstance instance, PbrPrimitive primitive, in Matrix4x4 model)
    {
        ref var state = ref _sample[_sampleCount++];
        if (_sampleSame && !(ReferenceEquals(state.Instance, instance) && ReferenceEquals(state.Primitive, primitive) && state.Model == model))
            _sampleSame = false;
        state.Instance = instance;
        state.Primitive = primitive;
        state.Model = model;
    }

    /// <summary>Ends the sample: true where the frame takes every caster again, as the next frame's baseline,
    /// because its sample did not change or it is time to look again; false where the sample is all it takes.</summary>
    public bool EndSample()
    {
        _sampleValid = true;
        if (_framesToProbe > 0) _framesToProbe--;
        if (!_sampleSame && _framesToProbe > 0) return false;
        EndChurn();
        _sampled = false;
        _resuming = true;
        return true;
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

    /// <summary>Adds a caster that draws into shadow views this frame, and compares it with the baseline's caster at
    /// the same position while the two lists line up. Its world box is worked out only if it changed.</summary>
    /// <param name="displaced">Whether its material's surface shader places its vertices, which then move under the
    /// same model, as a skinned caster's do.</param>
    /// <param name="recut">Whether its material cuts it out elsewhere than in the last submitted frame: the views it reaches are
    /// drawn, as if it had moved.</param>
    /// <param name="anySize">Whether it is exempt from the views' culling by size; a change counts as a move.</param>
    public void AddCaster(PbrInstance instance, PbrPrimitive primitive, in Matrix4x4 model, bool displaced = false, bool recut = false,
        bool anySize = false)
    {
        var position = _currentCount++;
        ref var state = ref _current[position];
        state.Instance = instance;
        state.Primitive = primitive;
        state.Model = model;
        state.Recut = recut;
        state.AnySize = anySize;
        if (displaced || !HasBox(primitive, in model)) _currentUnbounded = true;
        Compare(position);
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
        if (slot >= _entries.Length)
        {
            var capacity = _entries.Length;
            while (capacity <= slot) capacity *= 2;
            Array.Resize(ref _entries, capacity);
            Array.Resize(ref _planned, capacity);
        }
        _planned[slot] = true;
        ref readonly var entry = ref _entries[slot];
        ShadowRedrawCause? cause =
            !entry.Valid ? ShadowRedrawCause.Unkept
            : entry.Tile != view.Tile ? ShadowRedrawCause.Tile
            : entry.Vp != view.Vp ? ShadowRedrawCause.Light
            : entry.Volatile || gpuReaches ? ShadowRedrawCause.GpuDriven
            : _sampled || _resuming ? ShadowRedrawCause.Churn
            : !_committedValid ? ShadowRedrawCause.Unkept
            : _currentUnbounded || _committedUnbounded ? ShadowRedrawCause.Deforming
            : null;
        if (cause is null) AddCandidate(in view, index, slot);
        else Drawn(slot, view.Tile, view.Vp, gpuReaches);
        return cause;
    }

    /// <summary>Whether a dark light's view still has in its tile what it was last drawn with, as far as this frame's view list
    /// and caster list say, and the projection it was drawn with.</summary>
    public bool CanHold(in ShadowView view, out Matrix4x4 vp)
    {
        vp = default;
        var slot = view.LightIndex * FacesPerLight + view.Face;
        if (slot >= _entries.Length) return false;
        ref readonly var entry = ref _entries[slot];
        vp = entry.Vp;
        return entry.Valid && !entry.Volatile && entry.Tile == view.Tile && !_sampled && !_resuming
            && _committedValid && !_currentUnbounded && !_committedUnbounded;
    }

    /// <summary>Holds the tile of a dark light's view that <see cref="CanHold"/>: a candidate that <see cref="ResolveCasters"/>
    /// invalidates where a changed caster reaches it.</summary>
    public void Hold(in ShadowView view)
    {
        var slot = view.LightIndex * FacesPerLight + view.Face;
        _planned[slot] = true;
        AddCandidate(view with { Vp = _entries[slot].Vp }, -1, slot);
    }

    /// <summary>Candidate <paramref name="k"/>: whether it keeps its tile, and its index in the frame's views, or -1 for a
    /// tile held for a dark light.</summary>
    public bool Keeps(int k, out int view)
    {
        ref readonly var candidate = ref _candidates[k];
        view = candidate.View;
        return !candidate.Reached;
    }

    /// <summary>Walks the casters that changed since the baseline, testing the boxes they had and have against the
    /// candidates, until none is left to reach; the candidates reached are drawn, the others kept. Then starts,
    /// eases or ends a churn by how many casters changed and how many views the frame keeps.</summary>
    public void ResolveCasters()
    {
        if (_candidateCount == 0) return;
        Walk();
        if (_remaining * 8 > _candidateCount || _changedCount * 8 < _currentCount)
        {
            _probeInterval = 0;
            return;
        }
        // Each churn found again in a row waits twice as long before it looks again.
        _probeInterval = _probeInterval == 0 ? 2 : Math.Min(_probeInterval * 2, LongestProbeInterval);
        _framesToProbe = _probeInterval;
        _sampleValid = false;
        _churn = true;
    }

    /// <summary>Invalidates every slot this frame did not plan: another view may draw over its old tile.</summary>
    public void EndPlan()
    {
        for (var slot = 0; slot < _entries.Length; slot++)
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
        if (_sampled && submitted)
        {
            // The views it drew hold casters no list remembers.
            _committedValid = false;
            _committedUnbounded = false;
            Array.Clear(_committed, 0, _committedHigh);
            _committedCount = _committedHigh = 0;
        }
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

    /// <summary>Whether a caster's world box bounds every fragment it can leave: false for a skinned or dynamic
    /// primitive, whose vertices move under the same model, and for unknown bounds or a model that is not affine.</summary>
    internal static bool HasBox(PbrPrimitive primitive, in Matrix4x4 model)
    {
        var localMin = primitive.LocalMin;
        var localMax = primitive.LocalMax;
        return !(primitive.Skinned || primitive.Dynamic || (localMin == default && localMax == default)
            || !(localMin.X <= localMax.X && localMin.Y <= localMax.Y && localMin.Z <= localMax.Z)
            || model.M14 != 0f || model.M24 != 0f || model.M34 != 0f || model.M44 != 1f);
    }

    /// <summary>A caster's world box, from its object box and model; false, with NaN corners, where
    /// <see cref="HasBox"/> is false or the box is not finite (a degenerate model).</summary>
    internal static bool TryWorldBox(PbrPrimitive primitive, in Matrix4x4 model, out Vector3 min, out Vector3 max)
    {
        if (HasBox(primitive, in model)) return TryWorldBox(primitive.LocalMin, primitive.LocalMax, in model, out min, out max);
        min = max = new Vector3(float.NaN);
        return false;
    }

    /// <summary>The world box of an object box under <paramref name="model"/>; false, with NaN corners, for an empty box,
    /// a model that is not affine, or a box that is not finite.</summary>
    internal static bool TryWorldBox(Vector3 localMin, Vector3 localMax, in Matrix4x4 model, out Vector3 min, out Vector3 max)
    {
        if (!(localMin.X <= localMax.X && localMin.Y <= localMax.Y && localMin.Z <= localMax.Z)
            || model.M14 != 0f || model.M24 != 0f || model.M34 != 0f || model.M44 != 1f)
        {
            min = max = new Vector3(float.NaN);
            return false;
        }
        var center = Vector3.Transform((localMin + localMax) * 0.5f, model);
        var half = (localMax - localMin) * 0.5f;
        var extent = new Vector3(
            MathF.Abs(model.M11) * half.X + MathF.Abs(model.M21) * half.Y + MathF.Abs(model.M31) * half.Z,
            MathF.Abs(model.M12) * half.X + MathF.Abs(model.M22) * half.Y + MathF.Abs(model.M32) * half.Z,
            MathF.Abs(model.M13) * half.X + MathF.Abs(model.M23) * half.Y + MathF.Abs(model.M33) * half.Z);
        min = center - extent;
        max = center + extent;
        if (float.IsFinite(min.X + min.Y + min.Z + max.X + max.Y + max.Z)) return true;
        min = max = new Vector3(float.NaN);
        return false;
    }

    // Compares the caster at a position with the baseline's at the same one, while the lists line up.
    private void Compare(int position)
    {
        if (_shiftStart >= 0 || !_committedValid) return;
        if (position >= _committedCount)
        {
            _shiftStart = position;
            return;
        }
        ref readonly var now = ref _current[position];
        ref readonly var then = ref _committed[position];
        if (!ReferenceEquals(now.Instance, then.Instance) || !ReferenceEquals(now.Primitive, then.Primitive))
        {
            _shiftStart = position;
            return;
        }
        if (now.Model == then.Model && !now.Recut && now.AnySize == then.AnySize) return;
        if (_changed.Length == _changedCount) Array.Resize(ref _changed, DrawBufferCapacity.Grow(_changed.Length, _changedCount + 1));
        _changed[_changedCount++] = position;
    }

    // Ends a churn, and lets go of the sample's casters.
    private void EndChurn()
    {
        _churn = false;
        _sampleValid = false;
        _framesToProbe = 0;
        Array.Clear(_sample);
        _sampleCount = 0;
    }

    private void Walk()
    {
        _low = new Vector3(float.PositiveInfinity);
        _high = new Vector3(float.NegativeInfinity);
        for (var g = 0; g < _groupCount; g++) Bound(ref _groups[g]);
        for (var k = 0; k < _changedCount; k++)
            if (Reaches(in _committed[_changed[k]]) || Reaches(in _current[_changed[k]])) return;
        if (_shiftStart >= 0) MatchShifted(_shiftStart);
    }

    private void Drawn(int slot, ShadowAtlasTile tile, Matrix4x4 vp, bool gpuReaches)
    {
        _entries[slot].Valid = false;
        if (_pendingCount == _pending.Length) Array.Resize(ref _pending, _pending.Length * 2);
        _pending[_pendingCount++] = new Pending
        {
            Slot = slot,
            Entry = new Entry { Valid = true, Volatile = gpuReaches, Tile = tile, Vp = vp },
        };
    }

    private void AddCandidate(in ShadowView view, int index, int slot)
    {
        if (_candidateCount == _candidates.Length)
        {
            Array.Resize(ref _candidates, _candidates.Length * 2);
            Array.Resize(ref _groups, _groups.Length * 2);
        }
        if (_groupCount == 0 || _groups[_groupCount - 1].Light != view.LightIndex)
            _groups[_groupCount++] = new Group { Light = view.LightIndex, First = _candidateCount };
        ref var group = ref _groups[_groupCount - 1];
        group.Count++;
        group.Remaining++;
        ref var candidate = ref _candidates[_candidateCount++];
        candidate = new Candidate { View = index, Slot = slot, Tile = view.Tile, Vp = view.Vp };
        FrustumBox(view.Vp, out candidate.Low, out candidate.High);
        _remaining++;
    }

    // The world box a frustum lies in, padded for the rounding of the inverse: the frustum test that follows is the
    // exact one. A frustum that does not invert reaches everywhere.
    private static void FrustumBox(in Matrix4x4 vp, out Vector3 low, out Vector3 high)
    {
        low = new Vector3(float.NegativeInfinity);
        high = new Vector3(float.PositiveInfinity);
        if (!Matrix4x4.Invert(vp, out var inverse)) return;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (var c = 0; c < 8; c++)
        {
            var corner = Vector4.Transform(new Vector4((c & 1) == 0 ? -1f : 1f, (c & 2) == 0 ? -1f : 1f, (c & 4) == 0 ? 0f : 1f, 1f), inverse);
            var point = new Vector3(corner.X, corner.Y, corner.Z) / corner.W;
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }
        var pad = (max - min) * 1e-3f + new Vector3(1e-3f);
        if (!float.IsFinite(pad.X + pad.Y + pad.Z)) return;
        low = min - pad;
        high = max + pad;
    }

    // The group's box over its candidates not reached yet, and the frame's over every group's.
    private void Bound(ref Group group)
    {
        group.Low = new Vector3(float.PositiveInfinity);
        group.High = new Vector3(float.NegativeInfinity);
        for (var k = group.First; k < group.First + group.Count; k++)
        {
            ref readonly var candidate = ref _candidates[k];
            if (candidate.Reached) continue;
            group.Low = Vector3.Min(group.Low, candidate.Low);
            group.High = Vector3.Max(group.High, candidate.High);
        }
        _low = Vector3.Min(_low, group.Low);
        _high = Vector3.Max(_high, group.High);
    }

    // NaN corners pass: every comparison with them is false.
    private static bool Disjoint(Vector3 min, Vector3 max, Vector3 low, Vector3 high) =>
        max.X < low.X || max.Y < low.Y || max.Z < low.Z || min.X > high.X || min.Y > high.Y || min.Z > high.Z;

    // A changed caster's box, where it was or where it is. A box that is not finite reaches every candidate: the
    // box tests let NaN through, and the frustum test keeps what it cannot place.
    private bool Reaches(in CasterState caster)
    {
        TryWorldBox(caster.Primitive, in caster.Model, out var min, out var max);
        return Reaches(min, max);
    }

    // Draws every candidate the box reaches; true once no candidate is left.
    private bool Reaches(Vector3 min, Vector3 max)
    {
        _comparedBoxes++;
        if (Disjoint(min, max, _low, _high)) return false;
        var reached = false;
        for (var g = 0; g < _groupCount; g++)
        {
            ref var group = ref _groups[g];
            if (group.Remaining == 0 || Disjoint(min, max, group.Low, group.High)) continue;
            var before = group.Remaining;
            for (var k = group.First; k < group.First + group.Count; k++)
            {
                ref var candidate = ref _candidates[k];
                if (candidate.Reached || Disjoint(min, max, candidate.Low, candidate.High)
                    || !Visibility.IntersectsFrustum(min, max, candidate.Vp)) continue;
                candidate.Reached = true;
                group.Remaining--;
                _remaining--;
                if (candidate.View < 0) _entries[candidate.Slot].Valid = false;
                else Drawn(candidate.Slot, candidate.Tile, candidate.Vp, gpuReaches: false);
            }
            reached |= group.Remaining != before;
        }
        if (!reached) return false;
        if (_remaining == 0) return true;
        _low = new Vector3(float.PositiveInfinity);
        _high = new Vector3(float.NegativeInfinity);
        for (var g = 0; g < _groupCount; g++) Bound(ref _groups[g]);
        return false;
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
                if (now.Model != _committed[then].Model || now.Recut || now.AnySize != _committed[then].AnySize) done = Reaches(in _committed[then]) || Reaches(in now);
            }
            else
            {
                done = Reaches(in now);
            }
        }
        for (var i = start; i < _committedCount && !done; i++)
            if (!_matched[i]) done = Reaches(in _committed[i]);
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
    Churn,
    Deforming,
    Casters,
}
