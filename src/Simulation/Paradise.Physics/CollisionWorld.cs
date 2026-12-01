using System.Numerics;
using Paradise.BLOB;

namespace Paradise.Physics;

/// <summary>Owns an immutable static-collider set with allocation-free, concurrent closest-hit queries.</summary>
/// <remarks>Rebuild when bodies change. Equal distances/fractions select the lowest body index.
/// One native blob stores colliders, transforms, AABBs and a deterministic median-split BVH.
/// Dispose releases that allocation; the blob owner's finalizer is a fallback. Finish all queries before disposing it.
/// Its own members keep the world reachable until they finish reading the blob; a <see cref="Handle"/> does not.</remarks>
public sealed class CollisionWorld : IDisposable
{
    /// <summary>BVH node: internal nodes bound their subtree, leaves reference one body.</summary>
    internal struct BvhNode
    {
        public Aabb Bounds;
        public int BodyIndex; // -1 for internal nodes
    }

    internal struct WorldData
    {
        public BlobArray<Collider> Colliders;
        public BlobArray<RigidTransform> Transforms;
        public BlobArray<Aabb> Aabbs;
        public BlobTree<BvhNode> Bvh;
    }

    private readonly NativeBlobAssetReference<WorldData> _blob;

    private CollisionWorld(NativeBlobAssetReference<WorldData> blob) => _blob = blob;

    public int NumBodies
    {
        get
        {
            using var blob = _blob.Borrow();
            return blob.Value.Colliders.Length;
        }
    }

    public Collider GetCollider(int bodyIndex)
    {
        using var blob = _blob.Borrow();
        return blob.Value.Colliders[bodyIndex];
    }

    public RigidTransform GetTransform(int bodyIndex)
    {
        using var blob = _blob.Borrow();
        return blob.Value.Transforms[bodyIndex];
    }

    /// <summary>Frees the blob.</summary>
    /// <exception cref="InvalidOperationException">Debug builds only: a query is still running; the world is left intact.</exception>
    public void Dispose() => _blob.Dispose();

    /// <summary>Builds a world from parallel spans of colliders and poses. Inputs are copied
    /// into one contiguous blob; a BVH is built over the body AABBs.</summary>
    public static CollisionWorld Build(ReadOnlySpan<Collider> colliders, ReadOnlySpan<RigidTransform> transforms)
    {
        if (colliders.Length != transforms.Length)
            throw new ArgumentException($"Collider count ({colliders.Length}) must match transform count ({transforms.Length}).");

        var colliderArray = colliders.ToArray();
        var transformArray = transforms.ToArray();
        var aabbs = new Aabb[colliderArray.Length];
        for (int i = 0; i < colliderArray.Length; i++)
            aabbs[i] = colliderArray[i].CalculateAabb(transformArray[i]);

        var builder = new StructBuilder<WorldData>();
        builder.SetArray(ref builder.Value.Colliders, colliderArray);
        builder.SetArray(ref builder.Value.Transforms, transformArray);
        builder.SetArray(ref builder.Value.Aabbs, aabbs);
        if (aabbs.Length > 0)
        {
            int[] indices = new int[aabbs.Length];
            for (int i = 0; i < indices.Length; i++) indices[i] = i;
            builder.SetTree(ref builder.Value.Bvh, BuildBvhNode(aabbs, indices.AsMemory()));
        }
        else
        {
            builder.SetBuilder(ref builder.Value.Bvh, new TreeBuilder<BvhNode>());
        }

        return new CollisionWorld(builder.CreateNativeBlobAssetReference());
    }

    /// <summary>Unmanaged handle for use inside ECS components/systems; <c>default(CollisionWorldHandle)</c> = no world.</summary>
    /// <remarks>Borrowed: a raw pointer into the blob that neither keeps this world reachable nor sees its
    /// disposal. Valid only while the caller keeps this world reachable and undisposed; afterwards its
    /// queries read freed memory.</remarks>
    /// <exception cref="ObjectDisposedException">The world has been disposed.</exception>
    public unsafe CollisionWorldHandle Handle => new((nint)_blob.UnsafePtr);

    // Each query reads the blob through a raw pointer after its last use of this world, so it borrows the
    // blob for the query: otherwise the owner's finalizer can free the blob mid-query.

    private static unsafe CollisionWorldHandle Borrowed(in BlobBorrow<WorldData> blob) => new((nint)blob.UnsafePtr);

    /// <summary>Closest hit of the segment Start → End against all filtered bodies.</summary>
    public bool CastRay(in RaycastInput input, out RaycastHit closestHit)
    {
        using var blob = _blob.Borrow();
        return Borrowed(blob).CastRay(input, out closestHit);
    }

    /// <summary>Closest hit of the swept collider against all filtered bodies.
    /// Filtering matches the cast collider's own <see cref="Collider.Filter"/> against each body.</summary>
    public bool CastCollider(in ColliderCastInput input, out ColliderCastHit closestHit)
    {
        using var blob = _blob.Borrow();
        return Borrowed(blob).CastCollider(input, out closestHit);
    }

    /// <summary>Smallest surface separation between the query collider and all filtered bodies
    /// within <see cref="ColliderDistanceInput.MaxDistance"/> (negative = penetration).</summary>
    public bool CalculateDistance(in ColliderDistanceInput input, out DistanceHit closestHit)
    {
        using var blob = _blob.Borrow();
        return Borrowed(blob).CalculateDistance(input, out closestHit);
    }

    // BVH construction (deterministic median split)

    private sealed class BuildNode : ITreeNode<BvhNode>
    {
        public required IBuilder<BvhNode> ValueBuilder { get; init; }
        public required IReadOnlyList<ITreeNode<BvhNode>> Children { get; init; }
    }

    private static BuildNode BuildBvhNode(Aabb[] aabbs, Memory<int> indices)
    {
        Span<int> span = indices.Span;
        Aabb bounds = aabbs[span[0]];
        for (int i = 1; i < span.Length; i++) bounds.Include(aabbs[span[i]]);

        if (span.Length == 1)
        {
            return new BuildNode
            {
                ValueBuilder = new ValueBuilder<BvhNode>(new BvhNode { Bounds = bounds, BodyIndex = span[0] }),
                Children = [],
            };
        }

        // Split on the longest bounds axis; body indices break centroid ties deterministically.
        Vector3 extent = bounds.Max - bounds.Min;
        int axis = extent.X >= extent.Y
            ? (extent.X >= extent.Z ? 0 : 2)
            : (extent.Y >= extent.Z ? 1 : 2);
        span.Sort((a, b) =>
        {
            float ca = Centroid(aabbs[a], axis);
            float cb = Centroid(aabbs[b], axis);
            int compare = ca.CompareTo(cb);
            return compare != 0 ? compare : a.CompareTo(b);
        });

        int mid = span.Length / 2;
        return new BuildNode
        {
            ValueBuilder = new ValueBuilder<BvhNode>(new BvhNode { Bounds = bounds, BodyIndex = -1 }),
            Children = [BuildBvhNode(aabbs, indices[..mid]), BuildBvhNode(aabbs, indices[mid..])],
        };

        static float Centroid(in Aabb aabb, int axis) => axis switch
        {
            0 => aabb.Min.X + aabb.Max.X,
            1 => aabb.Min.Y + aabb.Max.Y,
            _ => aabb.Min.Z + aabb.Max.Z,
        };
    }
}
