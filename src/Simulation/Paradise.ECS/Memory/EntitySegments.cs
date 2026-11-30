using System.Runtime.CompilerServices;

namespace Paradise.ECS;

/// <summary>The entity of each row across all chunks matched by a query, for world systems.</summary>
/// <remarks>Index-correlated with the <see cref="ComponentSegments{T,TMask,TConfig}"/> built from the
/// same table: index i is the same row everywhere. Built over the WRITE table, so it names entities of
/// the world the system writes; each access reads the row's id from its chunk and the version from
/// the entity manager, so the view stays valid only for the run that built it.</remarks>
public readonly ref struct EntitySegments<TMask, TConfig>
    where TMask : unmanaged, IBitSet<TMask>
    where TConfig : IConfig, new()
{
    private readonly ChunkManager _chunkManager;
    private readonly IEntityManager _entityManager;
    private readonly ReadOnlySpan<ComponentSegment> _segments;

    /// <summary>Total entity count across all segments.</summary>
    public int Length { get; }

    public EntitySegments(ChunkManager chunkManager, IEntityManager entityManager, ReadOnlySpan<ComponentSegment> segments)
    {
        _chunkManager = chunkManager;
        _entityManager = entityManager;
        _segments = segments;
        Length = segments.Length == 0 ? 0 : segments[^1].Start + segments[^1].Count;
    }

    /// <summary>Number of contiguous segments (chunks).</summary>
    public int SegmentCount => _segments.Length;

    public Entity this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            int i = SegmentSearch.Find(_segments, index);
            if (i < 0) throw new ArgumentOutOfRangeException(nameof(index));
            ref readonly ComponentSegment segment = ref _segments[i];
            return At(segment, index - segment.Start);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Entity At(in ComponentSegment segment, int local)
    {
        int id = ImmutableArchetypeLayout<TMask, TConfig>.ReadEntityId(_chunkManager.GetBytes(segment.Chunk), local);
        return new Entity(id, _entityManager.GetLocation(id).Version);
    }

    public Enumerator GetEnumerator() => new(this);

    /// <summary>Flat enumerator across segment boundaries.</summary>
    public ref struct Enumerator
    {
        private readonly EntitySegments<TMask, TConfig> _owner;
        private int _segmentIndex;
        private int _localIndex;

        internal Enumerator(EntitySegments<TMask, TConfig> owner)
        {
            _owner = owner;
            _segmentIndex = 0;
            _localIndex = -1;
        }

        public readonly Entity Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _owner.At(_owner._segments[_segmentIndex], _localIndex);
        }

        public bool MoveNext()
        {
            _localIndex++;
            while (_segmentIndex < _owner._segments.Length && _localIndex >= _owner._segments[_segmentIndex].Count)
            {
                _segmentIndex++;
                _localIndex = 0;
            }
            return _segmentIndex < _owner._segments.Length;
        }
    }
}
