using System.Numerics;
using System.Runtime.CompilerServices;

namespace Paradise.Rendering.Pbr;

/// <summary>The rule a view culls small objects by: the CPU reference of gpuDriven.slang's <c>gpuTooSmall</c>.</summary>
/// <param name="Minimum">The projected diameter below which an object is culled, in the view's pixels or texels; zero culls none.</param>
/// <param name="Hysteresis">The fraction of <paramref name="Minimum"/> by which the diameter must pass it to change the last decision.</param>
internal readonly record struct SizeCulling(float Minimum, float Hysteresis)
{
    public bool Active => Minimum > 0f;

    /// <summary>The rule for a scene's settings; the default, which culls none, for a minimum that is not positive and finite.</summary>
    public static SizeCulling Of(float minimum, PbrLod lod) =>
        minimum > 0f && float.IsFinite(minimum) ? new(minimum, Math.Clamp(LodSelection.Finite(lod.Hysteresis), 0f, 0.9f)) : default;

    /// <param name="wasCulled">The last decision, or null where there is none to keep.</param>
    public bool Culls(float diameter, bool? wasCulled) =>
        diameter < Minimum * (wasCulled is not { } culled ? 1f : culled ? 1f + Hysteresis : 1f - Hysteresis);
}

/// <summary>The world sphere an object's size is measured by.</summary>
/// <param name="Camera">Whether it holds what the camera's passes draw of the object, and the object may be culled by size.</param>
/// <param name="Shadow">The same for shadow casters, which the stock vertices of a custom program cast.</param>
internal readonly record struct SizeSphere(Vector3 Center, float Radius, bool Camera, bool Shadow)
{
    /// <summary>The projected diameter in a view's pixels; infinite where the center is not in front of the view.</summary>
    /// <param name="pixelScale"><see cref="LodSelection.PixelScale"/> of the view.</param>
    public float Diameter(in Matrix4x4 viewProjection, float pixelScale)
    {
        var w = Vector4.Transform(new Vector4(Center, 1f), viewProjection).W;
        return w > 1e-6f ? 2f * Radius * pixelScale / w : float.PositiveInfinity;
    }
}

/// <summary>Each CPU-path object's size and what the camera decided by it, with the last frame's decisions.</summary>
/// <remarks>An object is a frame's index into <see cref="PbrFrameData.Objects"/>. Last frame's index is found by position while
/// the scene lists its instances alike, and by identity after a change.</remarks>
internal sealed class ObjectSizes
{
    private readonly Dictionary<PbrInstance, int> _previousIndex = new(ReferenceEqualityComparer.Instance);
    private PbrInstance[] _instances = [];
    private PbrInstance[] _previousInstances = [];
    private bool[] _small = [];
    private bool[] _previousSmall = [];
    private SizeSphere[] _spheres = [];
    private int[] _previous = [];
    private int _count;
    private int _previousCount;
    private bool _indexed;
    // Whether the last frame's camera culled by size, so that there is a decision of its to keep.
    private bool _cameraDecided;
    private PbrScene? _scene;

    public SizeCulling Camera { get; private set; }

    /// <summary>Whether either rule measures the frame's objects.</summary>
    public bool Active { get; private set; }

    /// <summary>Whether some object has another index than in the last frame, or none there.</summary>
    public bool Shifted { get; private set; }

    public int Count => _count;

    public void Begin(PbrScene scene, SizeCulling camera, SizeCulling shadow)
    {
        _cameraDecided = Camera.Active;
        Camera = camera;
        Active = camera.Active || shadow.Active;
        if (!ReferenceEquals(scene, _scene) || !Active) Forget();
        _scene = scene;
        (_instances, _previousInstances) = (_previousInstances, _instances);
        (_small, _previousSmall) = (_previousSmall, _small);
        _previousCount = _count;
        _count = 0;
        _indexed = false;
        _previousIndex.Clear();
        Shifted = false;
    }

    private void Forget()
    {
        if (_count == 0 && _previousCount == 0) return;
        Array.Clear(_instances);
        Array.Clear(_previousInstances);
        _count = _previousCount = 0;
    }

    /// <summary>Adds the frame's next object and decides whether the camera culls it.</summary>
    public void Add(PbrInstance instance, in SizeSphere sphere, in Matrix4x4 viewProjection, float pixelScale)
    {
        var index = _count++;
        if (_spheres.Length < _count)
        {
            var capacity = DrawBufferCapacity.Grow(_spheres.Length, _count);
            Array.Resize(ref _spheres, capacity);
            Array.Resize(ref _previous, capacity);
        }
        if (_instances.Length < _count) Array.Resize(ref _instances, _spheres.Length);
        if (_small.Length < _count) Array.Resize(ref _small, _spheres.Length);
        var previous = PreviousOf(instance, index);
        if (previous != index) Shifted = true;
        _instances[index] = instance;
        _spheres[index] = sphere;
        _previous[index] = previous;
        _small[index] = sphere.Camera && Camera.Active
            && Camera.Culls(sphere.Diameter(viewProjection, pixelScale), _cameraDecided && previous >= 0 ? _previousSmall[previous] : null);
    }

    /// <summary>Ends the frame's objects and lets go of instances that left.</summary>
    public void End()
    {
        if (_previousCount != _count) Shifted = true;
        Array.Clear(_previousInstances, 0, Math.Min(_previousCount, _previousInstances.Length));
    }

    /// <summary>Whether the camera culls object <paramref name="index"/> for its size.</summary>
    public bool Small(int index) => _small[index];

    public ref readonly SizeSphere Sphere(int index) => ref _spheres[index];

    /// <summary>The object's index in the last frame, or -1.</summary>
    public int Previous(int index) => _previous[index];

    private int PreviousOf(PbrInstance instance, int index)
    {
        if (index < _previousCount && ReferenceEquals(_previousInstances[index], instance)) return index;
        if (_previousCount == 0) return -1;
        if (!_indexed)
        {
            _indexed = true;
            for (var i = 0; i < _previousCount; i++) _previousIndex.TryAdd(_previousInstances[i], i);
        }
        return _previousIndex.TryGetValue(instance, out var previous) ? previous : -1;
    }
}

/// <summary>What each shadow view culled for its size when it was last drawn: one bit an object on the CPU path, and the row
/// of bits the GPU-driven casters keep a view's slots in.</summary>
/// <remarks>A view keeps its row, by light and face, for as long as frames plan it, whatever its place among the frame's views and
/// its light's among the scene's, and while its light is dark and keeps its place in the atlas. An object outside a view keeps the bit it had, or a clear one, as if it had been drawn.</remarks>
internal sealed class ShadowSizeMemory
{
    private readonly record struct ViewKey(PbrLight Light, int Face)
    {
        public bool Equals(ViewKey other) => ReferenceEquals(Light, other.Light) && Face == other.Face;
        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Light), Face);
    }

    private readonly record struct ViewPlace(int Light, int Face);

    private struct Row
    {
        public PbrLight? Light;
        public bool Live;
        public bool Planned;
        // Whether a submitted frame planned it, so that its bits say what was drawn.
        public bool Drawn;
        public ulong[] Bits;
    }

    // The last planned views' rows, by the light and by its index.
    private readonly Dictionary<ViewKey, int> _byLight = [];
    private readonly Dictionary<ViewPlace, int> _byPlace = [];
    private readonly Stack<int> _free = new();
    private Row[] _rows = [];
    private int[] _viewRows = [];
    private bool[] _viewNew = [];
    private ulong[] _drawing = [];
    private int _rowCount;
    private int[] _heldRows = [];
    private int _heldCount;

    /// <summary>The rows the last plan kept for views that are not among the frame's.</summary>
    public ReadOnlySpan<int> HeldRows => _heldRows.AsSpan(0, _heldCount);

    /// <summary>Rows in use, freed ones below the highest included.</summary>
    public int RowCount => _rowCount;

    public int RowOf(int view) => _viewRows[view];

    /// <summary>Whether the view was given its row by this frame.</summary>
    public bool IsNew(int view) => _viewNew[view];

    public void Clear()
    {
        _heldCount = 0;
        if (_rowCount == 0) return;
        _byLight.Clear();
        _byPlace.Clear();
        _free.Clear();
        for (var r = 0; r < _rowCount; r++) _rows[r].Light = null;
        _rowCount = 0;
    }

    /// <summary>Gives each of the frame's views its row, frees the rows of views no longer planned, and moves every
    /// row's bits to the frame's object indices.</summary>
    /// <remarks>A host may move a light in the scene's list, and may replace its object every frame. So a view looks for its row
    /// by the light in its place, then by the light wherever it was, and then takes the one its place had.</remarks>
    /// <param name="held">Views the frame does not draw and whose rows, where they have any, it keeps.</param>
    public void Plan(List<ShadowView> views, List<PbrLight> lights, ObjectSizes objects, List<ShadowView>? held = null)
    {
        var count = views.Count + (held?.Count ?? 0);
        ShadowView View(int v) => v < views.Count ? views[v] : held![v - views.Count];
        for (var r = 0; r < _rowCount; r++) _rows[r].Planned = false;
        if (_viewRows.Length < count)
        {
            _viewRows = new int[DrawBufferCapacity.Grow(_viewRows.Length, count)];
            _viewNew = new bool[_viewRows.Length];
        }
        for (var v = 0; v < count; v++)
        {
            var place = new ViewPlace(View(v).LightIndex, View(v).Face);
            _viewRows[v] = _byPlace.TryGetValue(place, out var row) && ReferenceEquals(_rows[row].Light, lights[place.Light]) ? Claim(row) : -1;
        }
        for (var v = 0; v < count; v++)
            if (_viewRows[v] < 0 && _byLight.TryGetValue(new ViewKey(lights[View(v).LightIndex], View(v).Face), out var row)) _viewRows[v] = Claim(row);
        for (var v = 0; v < count; v++)
            if (_viewRows[v] < 0 && _byPlace.TryGetValue(new ViewPlace(View(v).LightIndex, View(v).Face), out var row)) _viewRows[v] = Claim(row);
        for (var r = 0; r < _rowCount; r++)
        {
            if (!_rows[r].Live || _rows[r].Planned) continue;
            _rows[r].Live = false;
            _rows[r].Light = null;
            _free.Push(r);
        }
        _byPlace.Clear();
        _byLight.Clear();
        if (_heldRows.Length < count - views.Count) _heldRows = new int[DrawBufferCapacity.Grow(_heldRows.Length, count - views.Count)];
        _heldCount = 0;
        for (var v = 0; v < count; v++)
        {
            _viewNew[v] = _viewRows[v] < 0;
            if (v >= views.Count)
            {
                if (_viewNew[v]) continue;
                _heldRows[_heldCount++] = _viewRows[v];
            }
            if (_viewNew[v]) _viewRows[v] = AddRow();
            var light = lights[View(v).LightIndex];
            _rows[_viewRows[v]].Light = light;
            _byPlace[new ViewPlace(View(v).LightIndex, View(v).Face)] = _viewRows[v];
            _byLight[new ViewKey(light, View(v).Face)] = _viewRows[v];
        }
        var words = (objects.Count + 63) / 64;
        if (_drawing.Length < words) _drawing = new ulong[DrawBufferCapacity.Grow(_drawing.Length, words)];
        for (var r = 0; r < _rowCount; r++)
        {
            ref var row = ref _rows[r];
            if (!row.Live) continue;
            if (objects.Shifted) Move(ref row, objects, words);
            else if (row.Bits.Length < words) Array.Resize(ref row.Bits, _drawing.Length);
        }
    }

    /// <returns>The row, or -1 where another of the frame's views has it: a light listed twice.</returns>
    private int Claim(int row)
    {
        if (_rows[row].Planned) return -1;
        _rows[row].Planned = true;
        return row;
    }

    private int AddRow()
    {
        var index = _free.Count > 0 ? _free.Pop() : _rowCount++;
        if (_rows.Length < _rowCount) Array.Resize(ref _rows, DrawBufferCapacity.Grow(_rows.Length, _rowCount));
        ref var row = ref _rows[index];
        row.Live = row.Planned = true;
        row.Drawn = false;
        row.Bits ??= [];
        Array.Clear(row.Bits);
        return index;
    }

    private void Move(ref Row row, ObjectSizes objects, int words)
    {
        Array.Clear(_drawing, 0, words);
        for (var i = 0; i < objects.Count; i++)
        {
            var previous = objects.Previous(i);
            if (previous >= 0 && previous / 64 < row.Bits.Length && (row.Bits[previous / 64] >> (previous % 64) & 1) != 0)
                _drawing[i / 64] |= 1UL << (i % 64);
        }
        if (row.Bits.Length < words) row.Bits = new ulong[_drawing.Length];
        else Array.Clear(row.Bits);
        Array.Copy(_drawing, row.Bits, words);
    }

    /// <summary>Starts drawing a view's casters: what <see cref="Set"/> decides replaces their bits at <see cref="EndView"/>.</summary>
    public void BeginView(int view, int objects) => Array.Copy(_rows[_viewRows[view]].Bits, _drawing, (objects + 63) / 64);

    /// <summary>What the view decided of an object when it was last drawn; null before a submitted frame drew it.</summary>
    public bool? Was(int view, int index)
    {
        ref readonly var row = ref _rows[_viewRows[view]];
        return row.Drawn ? (row.Bits[index / 64] >> (index % 64) & 1) != 0 : null;
    }

    public void Set(int index, bool small)
    {
        var bit = 1UL << (index % 64);
        if (small) _drawing[index / 64] |= bit;
        else _drawing[index / 64] &= ~bit;
    }

    public void EndView(int view, int objects) => Array.Copy(_drawing, _rows[_viewRows[view]].Bits, (objects + 63) / 64);

    public void EndFrame(bool submitted)
    {
        if (!submitted) return;
        for (var r = 0; r < _rowCount; r++) _rows[r].Drawn |= _rows[r].Live && _rows[r].Planned;
    }
}
