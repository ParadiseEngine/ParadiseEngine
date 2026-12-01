# Owners, borrowed views and quiescence

A decision record for #349 (Stage 2, "Define blob/chunk leases and owner quiescence"). It states
how long a span, `ref` or pointer handed out by an owner stays valid. It also says who keeps the
owner alive and when an owner may be disposed. It also records why the engine uses scoped
borrows rather than reference-counted leases.

## The problem

Owners guard their methods, not what those methods return. `NativeBlobAssetReference.Value`
checks for disposal and then returns `ref *_ptr`. `ChunkManager.GetBytes` checks the handle's
version and then returns a `Span<byte>` over native memory. Once the call returns, nothing
protects the view:

- **Disposal.** `Dispose` frees a native blob, unpins a managed one, or frees every chunk while a
  caller still reads through a view it took earlier.
- **Finalization.** An owner the caller no longer references can be collected while a pointer
  derived from it is in use. In optimized code a local is dead after its last use, not at the end
  of its scope. The native blob's finalizer then frees the memory, and the managed blob's unpins
  an array the GC may move. #426 fixed one instance in `CollisionWorld`.
- **Reuse.** A chunk returned to the pool by a despawn or a structural change is cleared and handed
  to another archetype. A span taken before that reads another entity's data. `ChunkManager.Acquire`
  /`Release` blocks `Free` while a chunk is borrowed, but `Dispose` ignores borrows, and
  `GetBytes` takes none.

## Decision: scoped borrows, not reference-counted leases

A view is a **borrow**. It is valid only inside a scope in which its owner is reachable, not disposed
and not restructured. The engine states these scopes and checks them in DEBUG builds. It does not
count references on every access.

Rejected: a lease per access (a `SafeHandle`-style add-ref and release around each read). ECS
iteration reads component segments for every chunk of every system, and behavior trees read blob
nodes on every tick. An interlocked operation per access costs more than the work it guards, and
copying out on each access costs more again.

### Blob owners

`ManagedBlobAssetReference`, `NativeBlobAssetReference` and their typed forms:

- A pointer or `ref` from `Value`, `UnsafePtr`, `GetValue` or `GetUnsafePtr` is valid while the
  owner is undisposed **and reachable**.
- Whoever holds such a pointer keeps the owner reachable until the last dereference. Within a
  scope, read through `owner.Borrow()` (a `BlobBorrow<T>`, disposed with `using`), as
  `CollisionWorld`, `RootMotionSampler` and `AnimationPlayer.Evaluate` do. A pointer stored
  beyond a scope, such as `FixedBehaviorTree`'s layout pointer, relies on a live owner elsewhere:
  the registry that holds the layout.
- Disposing an owner while a borrow is open is a caller bug. Debug builds throw and leave the blob
  intact. Release builds do not detect it.

### ECS chunks

`ChunkManager.GetBytes` and everything built on it (component segments, query rows, `WorldEntity`,
`EntitySegments`):

- A view is valid until the next structural change of the world that owns the chunk: spawn, despawn,
  add or remove a component, overwrite, `Clear`, `CopyFrom`, or the world's or chunk manager's
  disposal, whichever comes first. A view never crosses a tick.
- Inside a schedule run, structural changes are refused (`AssertStructuralChangesAllowed`, DEBUG)
  and go through an `EntityCommandBuffer`, so a system's views hold for the whole run.
- Outside a run, the caller keeps views and structural changes apart.
- `Acquire`/`Release` borrows protect a chunk from `Free` (reuse) only, not from disposal. Nothing in
  the ordinary world takes one today; code that must hold a chunk across a structural change
  takes one.

### Owner quiescence

An owner that other threads or other worlds read may be disposed only when it is **quiescent**: no
schedule run in progress, no job wave in flight, and no `Acquire` borrow outstanding. Such owners
include `ChunkManager`, `SharedArchetypeMetadata`, `SharedManagedWorld`, `JobWorkerPool`, the
behavior-tree layout registry and `AssetLoader`.

- Disposal checks its preconditions **before** it releases anything, and refuses (throws) instead of
  freeing under a reader. A refused disposal leaves the owner intact. #425 made `SharedManagedWorld`
  do this.
- The host disposes in reverse dependency order, after its last frame or tick has ended: worlds and
  snapshots, then the shared metadata and chunk manager, then the registries.
- The concurrent ECS package will follow the contract chosen for it in #349 batch C. Under a
  phase-separated contract, borrows are valid within a phase, and a structural phase requires
  quiescence.

## Follow-up work

1. **`BlobBorrow<T>`.** Done. `owner.Borrow()` returns a `ref struct` that holds the owner and the
   pointer, keeping the owner reachable until it is disposed. In DEBUG, disposing a borrowed owner
   throws. Physics queries and root-motion sampling use it, and so does the player's evaluation.
   Elsewhere, adopt it where code reads a blob through a pointer after its last use of the owner.
2. **Chunk disposal check.** In DEBUG, `ChunkManager.Dispose` asserts that no `Acquire` borrow is
   outstanding. `World` disposal refuses during a schedule run, as `SharedManagedWorld` does.
3. **XML docs.** `GetBytes`, `Value`, `UnsafePtr` and the segment types link to this page and state
   their scope in one line.
4. **Release GC stress (batch B).** A Release-configuration lane that runs the BLOB, physics and
   ECS suites with forced collections, so a missing keep-alive shows up in CI rather than in a game.
