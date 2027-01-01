# Motion vectors

`MotionVectorsFeature` produces motion from the previous rendered frame to the current frame.
It tracks camera transforms, each `PbrInstance`'s model transform, and the previous and current
GPU skin palettes. Palette slots can move between frames: history retains the old offset and
matrix data independently of the current palette.

The engine switch is `rendering.motionVectors` (enabled by default). The pass and its GPU
resources are created only when the scene opts in or an enabled feature requests motion:

```csharp
scene.MotionVectors = new PbrMotionVectors { Enabled = true };
var motion = renderer.Pipeline.Find<MotionVectorsFeature>()!;
```

A temporal feature requests `FrameRequirements.MotionVectors` from its `Requires` property,
sets up after `PbrFeatureOrder.MotionVectors`, and reads `PbrResults.MotionVectors` from the
frame blackboard. The switch can still disable the producer; a missing result requires the
consumer to use its current frame without temporal history. `motion.View` exposes the same
target for external consumers and becomes invalid when the producer is inactive or resized.
The result is exported, so its pass and stored pixels survive graph culling even without a
consumer in the graph. The pass appears as `MotionVectors.Geometry` in `LastPassNames`.

## Texture contract

`PbrTargets.MotionVectors` is an `Rgba16Float` texture of the [render size](RENDER_SCALE.md):

| Channel | Meaning |
| --- | --- |
| XY | `currentUv - previousUv`, in normalized UV units, with the origin at the top left |
| Z | Previous device depth of this surface point, reversed Z: 1 at the near plane, 0 at the far plane |
| W | `1` when previous geometry is available; `0` when history must be rejected |

The projection matrices used to render each frame also produce its motion. Projection jitter
is included: sample saved color at `currentUv - motion.xy` without subtracting jitter again.
Compare saved depth at that UV with `motion.z` to detect disocclusion; also reject UVs outside
the history image. `motion.w` alone does not prove that this point was visible last frame.
Clip positions are interpolated before perspective division, so this convention also holds
on slanted triangles and during perspective camera or object motion.

The motion pass depth-tests the built-in geometry independently of the lighting prepass.
Opaque geometry writes motion; background pixels remain zero. Visible blended or transmissive
triangles overwrite motion with zero to reject history, including where an opaque object lies
behind them. This is conservative across the entire triangle and does not sample material
alpha. Transparent geometry behind opaque surfaces leaves the opaque motion intact.

## Batching

The pass draws the opaque CPU-path draws, then the GPU-driven groups, then the blended draws.
With instancing on (`PbrInstancing.Enabled` and `rendering.instancing`), it draws each CPU-path
bucket in instanced batches, as the depth/normal prepass does (`DepthBatching`): a batch shares
one geometry, vertex stream (rigid or skinned) and facing, and each of its instances reads its
own record from a storage buffer (`motionVectorsInstanced.slang`): the current and previous
model-view-projection, the current and previous joint offsets, and the validity. The records
hold the values the per-draw path puts in its uniform slot, computed by the same code, and the
shaders do the same arithmetic, so both paths write the same texels. With instancing off, the
pass issues one draw per item from the uniform ring as before. `DrawCalls` and
`SavedDrawCalls` count the CPU-path draws and what batching saved; the GPU-driven groups are
not counted.

The two buckets batch differently because of what the depth test keeps:

- Opaque draws keep their order and batch only while consecutive draws share a batch's key.
  Two opaque draws can meet at equal depth, and the first one drawn wins there, so drawing a
  later draw earlier could change which motion a texel gets. Opaque draws therefore batch as
  well as the scene's order lets them. `PbrInstancing.PackAndRegroup` reorders the frame's
  opaque draws by primitive, where their materials allow it, before any pass draws them, so
  with it on the motion pass batches what the main pass does. `PbrInstancing.OrderByProgram`, on by
  default, orders them by main-pass pipeline at the same point, and the motion pass draws that order.
- Blended draws regroup by geometry across the whole bucket. Each of them writes zero motion
  wherever it passes the depth test, so a texel ends up zero if any blended fragment there is
  nearer than the opaque depth, and keeps the opaque motion otherwise; the depth left is the
  nearest of them. Neither depends on the order the blended draws come in.

The pass's depth is its own; it is not shared with the prepass or the depth prime, whose depth
is biased on purpose (`depthPrime.slang`).

## Culling

The pass draws only the CPU-path draws the camera's frustum keeps (#544): it reads the frame's
`VisibilityFrameData`, as the prepass does, and leaves out the opaque and blended draws
`FrustumCullingFeature` rejected, per draw and in batches alike. A culled draw is left out
before batching, so a run of one geometry goes on past it. The GPU-driven groups already draw
the frustum's visible list. What the camera leaves out [for its size](README.md#culling-by-size) is left out here too, and its
history goes on, so it returns with valid motion.

Nothing a consumer reads changes:

- A draw the frustum rejects has every corner of its box (`DrawVisibility.TryCameraBounds`, posed
  for skinned draws) outside one clip plane, under the same model-view-projection the pass draws
  it with, so it would rasterize no fragment: it wrote no texel and no depth when it was drawn.
  Draws with no known box are never culled.
- History does not depend on drawing. `MotionHistory.Capture` keeps the model and joint offset of
  every opaque draw of the frame, culled or not, so a draw that enters the view, by its own motion
  or the camera's, reprojects as it would had it been drawn the frame before.

Occlusion culling is left out, as in the prepass. Its verdict exists only on the GPU, as the
main pass's indirect records; using it here would make every draw and batch of this pass
indirect, with a compaction of its own. In a frame that runs the GPU-driven path, CPU-path
draws are not occlusion-culled at all.

`MotionVectorsCullingTests` draws the same frames with frustum culling on and off and compares
every texel of the two targets bit for bit, per draw and batched, with and without GPU-driven
instances: through a camera move, a draw entering the view and one leaving it, a skinned
character entering it, a pan onto a culled draw, a cut, spawns and removals in and out of view,
mirroring, and the camera returning to draws the cut left out; at each entry it checks that the
entering draw has history. It also checks that a culled draw inside a run does not end it.

## Resetting history

History starts invalid and resets automatically after a resolution change, a different
`PbrScene` object, an inactive frame, or a switch transition. Keep each `PbrInstance` object
alive across frames: history uses its reference identity, so sorting the list does not change
its history, while replacing or removing an instance invalidates its old state. A newly
added instance begins without history even if it shares another instance's mesh.

For a camera cut, teleport, or discontinuous geometry edit, increment the scene's
`TemporalHistoryVersion` before rendering:

```csharp
scene.Camera = nextCamera;
scene.TemporalHistoryVersion++;
```

`motion.ResetHistory()` also resets this producer on its next frame. Call it on the render
thread between frames. `motion.HistoryReady` reports whether the current frame has a preceding
rendered frame to reference; individual pixels still require their W validity check. Consumers
with their own saved color/depth should discard those histories on the same cuts and resets.

GPU skinning is covered, including unchanged poses and palette updates made while the motion
feature was inactive. CPU deformation through `UpdatePrimitiveVertices` and custom vertex
displacement are not covered: the built-in pass only has the current uploaded vertex stream,
plus the built-in GPU skinning data. Those surfaces need a matching motion pass with their
previous deformation, or temporal history must be rejected for them. A global reset is
suitable for a discontinuous edit, but would prevent accumulation if repeated every frame.

`MotionVectorsTests` reads the actual GPU result through a diagnostic render pass and checks
object/camera motion, jitter, perspective reprojection, previous depth, skin deformation and
palette relocation, identity/visibility changes, transparent rejection, and reset paths.
`MotionVectorsBatchingTests` draws the same frames with batches and without, on the CPU path
alone and beside GPU-driven instances, and compares every texel of the two targets bit for bit
through a camera move, a cut, a spawn, a removal, mirroring, a level-of-detail change, skinning
that stops and restarts, and blended draws over opaque ones, with two opaque draws at equal
depth whose winner shows whether the order held. Its two renderers share one device (#537): on the
hosted Metal runner a device's first frame takes seconds to land, a second renderer's a tenth of one.
