# Rendering

Runtime renderers consume cooked geometry spans, engine-owned material descriptions and
upload-ready textures; source-container import stays in build tooling and KTX2 decoding in the loader. See [runtime render assets](runtime-render-assets.md)
for the API migration, ownership boundary and cooked upload examples.

### Resource ownership

Resource release runs on the render thread between frames, after all recorded users have been
submitted or discarded. Public handles become stale immediately; WebGPU keeps submitted work safe
without a presenting-frame delay. PBR geometry, materials and custom programs have separate
lifetimes: retire instances before geometry/materials, then materials before their programs and
caller-owned extra bindings. See the [PBR lifetime contract](../../src/Rendering/Paradise.Rendering.Pbr/README.md#resource-lifetime)
for `ReleasePrimitive`, `ReleaseMaterial` and `ReleaseMaterialProgram` ownership and sharing rules.
Storing an `IDisposable` object as an ECS managed component does not make ECS removal dispose it;
the owning subsystem must release native resources explicitly before removing their references.

The WebGPU backend's native handles (Paradise.WebGPU's) are plain values that no finalizer releases, so each native
reference has one owner that releases it: a slot of `WebGpuDevice`, a cache entry, a `NativeResource` or the device
itself. **A native object nobody releases keeps the renderer's whole Dawn device, adapter and instance**, with the
Direct3D 11 and Vulkan devices Dawn made beside the one in use: about 140 MB, 48 threads and 2,300 handles for each
renderer created and disposed on an RX 6900 XT (#612). `RendererReleaseTests` and `DeviceReleaseTests` fail on Dawn's
D3D12 backend where one is missed. From that follow:

- Release on the render thread. The release that frees an object runs Dawn's destructor there, and Dawn's device is not
  thread-safe. Dawn keeps what recorded and submitted work still uses, so nothing waits for the GPU first.
- `WebGpuRenderer.NativeDevice` and `NativeInstance` are borrowed: the renderer releases them when it is disposed. What
  a host creates on the device is the host's to release (`Dispose` on the handle), passes, encoders and command buffers
  included, and a host that keeps the device past the renderer takes a reference of its own (`AddRef`).
- `ImGuiWebGpuRenderer`, `NoesisRenderDevice` and `NoesisOverlayRenderer` keep such a reference: dispose them, or the
  device stays (#634). Noesis drops its textures from finalizers, so `NativeImages` hands them to the render thread,
  which releases them at the next frame.
- A pipeline holds its shader modules, cached or not, since it may be built after its shader was destroyed
  (`WebGpuDevice.RetainShader`).
- On Apple's platforms a surface presents inside an autorelease pool (`Internal/AutoreleasePool.cs`). Dawn autoreleases
  a few objects for each presented frame, one of which holds the device, and a .NET thread drains no pool by itself.

On macOS, `DawnObjects.AssertNoneLeft` (`src/Shared`) counts Dawn's live objects, so a test there fails for any one that is
left; give a new native object's path one (`DeviceReleaseTests`, `SurfaceGpuTests` and the UI suites have them).

Native and browser backends share the internal `RefCountedCache<TKey, TValue>` in
`Paradise.Rendering`. Leases keep entries alive until the final release; `Clear` invalidates all
current leases but permits new acquisitions, while `Dispose` permanently closes the cache.
Bulk cleanup retires all entries before callbacks, attempts every release, and aggregates failures.
The browser shader adapter owns WGSL keys and JS slot recycling; only successfully released slots
return to its free list. Cache and lease operations stay on the owning render thread.

### Depth convention

The PBR camera draws with reversed Z to prevent z-fighting on distant surfaces. Cameras are
authored with ordinary [0, 1] projections (`PbrMath.Perspective`, near at 0), and
`PbrContext.SetProjection` derives `DeviceProjection = PbrMath.ReverseDepth(Projection)`, which
maps clip z to w − z. A perspective divide crowds a [0, 1] buffer's values toward 1, where
float32 is coarsest; reversed, they crowd toward 0, where floats are densest, so precision
stays nearly constant with distance. At 400 m behind a 5 cm near plane, surfaces 5 cm apart
round to the same [0, 1] depth but differ by thousands of ulps reversed (`ReversedDepthTests`).

Preserve these contracts:

- Camera depth targets (`PbrTargets.Depth`, the prepass, motion and occluder depth) clear to
  `PbrTargets.FarDepth` (0) and test with `PbrTargets.NearerDepth` (`Greater`), or
  `NearerOrEqualDepth` for overlays. A feature that draws into them must do the same.
- `PbrContext.ViewProjection`, `invViewProj` and every inverse projection a pass uploads use
  `DeviceProjection`, so unprojecting a stored depth needs no flip. Background is `depth <= 0`,
  the far plane is NDC z 0 and the near plane z 1. `ViewDepthMapping`, light culling, cascade
  fitting and TAA jitter use the [0, 1] `Projection`.
- Nearer means greater: occlusion tiles reduce to their minimum, a bounds' nearest depth is its
  maximum, and the depth prime pushes depth down. The scene-color capture's alpha and the motion
  vectors' z carry reversed device depth.
- Shadow maps keep [0, 1] depth with `Less` and comparison samplers; the SDF renderer is unchanged.

### Two sizes

A PBR frame has a render size and an output size ([render scale](../../src/Rendering/Paradise.Rendering.Pbr/RENDER_SCALE.md)).
They are equal unless `scene.Upscaling.Scale` says otherwise, so a mix-up does not show at native scale. Preserve these
contracts:

- Code names the size it means, `RenderSize` or `OutputSize`. `PbrContext` has no plain width. A built-in feature does
  not use `FrameContext.Width` or `Resize`'s arguments, which follow the feature's place and exist for games.
- Passes and targets before `PbrFeatureOrder.Upscaling` have the render size, those from it on the output size. Only depth and motion are
  read across, by UV.
- A length in pixels is an output pixel where it says what the player sees, and a render pixel where it is about the samples
  drawn. RENDER_SCALE.md lists each.
- At a scale that keeps the size, the frame adds no pass and no target.
- One feature a frame jitters the camera. `PbrContext.TemporalUpscaling` is decided before any feature prepares: with it TAA stands back, and `UpscalingFeature` jitters, over
  positions that follow the true ratio of the sizes.
- The upscaler's color history has the output size and no jitter. Motion vectors hold the jitter's change, so it is taken out of them before they reach that history.
  TAA's history is in the jittered frame, and its motion is not corrected.
- A history in half floats that gains a few percent a frame must be rounded without a bias before it is stored: what a store cuts off adds up.
- Reflection takes a texture's sample type from known names. A depth texture a shader loads needs one of them (`ShaderProgramLoader`, and the
  table of `ShaderParameterReader`), `motionDepthTexture` for what the motion pass draws into; otherwise Dawn refuses the frame, and the last one stays in view.
- `RenderScaleTests` lists every target and every uniform buffer with a size in it. Put a new one on the list of the size it has.

### Feature data

PBR features exchange frame results through `FrameBlackboard`, without references or callbacks
to sibling features. Texture results use named `GraphTexture` entries; typed data uses shared
`FrameDataKey<T>` keys. Publish once per frame and read with `TryGet` or `GetOrDefault`. Keys use
instance identity and should be declared once. Clearing the board removes result presence and
releases reference values while retaining typed storage, so struct publications do not box.
The board borrows GPU handles and frame data; it does not own or dispose their resources.

Missing required inputs skip their consuming passes. Optional shadows, light grids, decals and
probe lighting use neutral resources owned by the renderer, independently of their optional
producers. Consumers must not retain results across frames or use a previous producer's data
when its feature is disabled.

`FrameLightingFeature` prepares and uploads shared lighting uniforms once, after light culling
and before probe GI, and publishes `FrameLightingData`. Scene, GI and fog consume that result;
they skip dependent work when it is absent. Lighting no longer depends on the scene pass running.
Light culling runs at `PbrFeatureOrder.LightCulling` (450), frame lighting at
`PbrFeatureOrder.FrameLighting` (475), and probe GI at `PbrFeatureOrder.GlobalIllumination` (500).

Publish graph resources as graph handles and bind them with tracked reads. In particular,
light-grid consumers use `GraphBinding.TrackedBuffer`, keeping `LightCull.Bin` alive through its
actual consumers rather than `NeverCull`. Publishing a handle does not itself create an edge.
Probe GI updates persistent history, so its required history work remains live independently
of whether a current scene pass samples the result.

Keep per-frame setup and submission allocation-free. `PassBuilder.BindGroup` copies the entries it
is given, so a helper that builds a group's entries fills a buffer its feature keeps and returns a
span (`ProbeBindings.Write`, `TraceScene.Bindings`). The WebGPU backend describes a pass's color
attachment on the stack, shadow planning keeps its request list and atlas state, and pass names are
built once. `PbrScene.Lights` and the lighting and post settings hosts change every frame
(`PbrAmbient`, `PbrTonemap`, `PbrBloom`, `PbrColorGrading`) are read each frame and never retained,
so hosts can update the instances they own in place instead of replacing them.

### Frame extraction and instancing

`PbrRenderer.RenderFrame` captures instance transforms, rendering flags and `scene.Instancing`
after feature `PrepareFrame` callbacks, before `Setup`. Finish instance and joint-palette changes
before that boundary. Feature switches are snapshotted earlier, at `BeginFrame`. Changes during
`Setup` take effect in a subsequent frame. All raster passes consume the captured values,
including motion history. A `SetJointPalette` call after the capture is held and applied when the
frame ends, so the frame uploads the palette its skinned draws' boxes were posed under.

Skinned draws are culled by posed boxes (#541). `UploadSkinnedPrimitive` keeps, in the primitive's
`SkinBounds`, the box of the vertices each joint weighs, the box of those the shaders leave in place,
and the least and greatest weight sum; extraction transforms the joint boxes by the instance's palette
slice (`PbrFrameData.TryPosedBounds`), at a cost in instances times joints named, not vertices. The box
holds what the shaders compute, not what a renderer should: the blend `Σ wᵢ·(p·Mᵢ).xyz` with the
weights as uploaded, scaled about the origin by their sum, and the bind pose below a sum of 0.0001.
`skinMatrix` in `pbr.slang` and its twins in `pbrInstanced`, `depthNormalPrepass`, `shadow`,
`motionVectors` and the surface-shader templates (`Surface/surfaceCommon.slang`, `surfaceMotion.slang`)
are its contract: a change to their blend, threshold or joint indexing changes
`SkinBounds` with it, and `SkinBoundsTests` evaluates the shaders' formula against the box. Negative or
non-finite weights, joint indices that are not whole numbers in range, a non-finite matrix or a slice
past the palette's end leave the draw unbounded, visible everywhere, as are skinned primitives a host
built without `UploadSkinnedPrimitive`. `DrawVisibility.TryStockBounds` (shadow casters, drawn by the
stock shader whatever their material) and `TryCameraBounds` (which also asks the material to preserve
mesh bounds) are the culling sites' one source of a draw's box; `SkinnedCullingTests` compares frames
culled by them with frames that cull nothing, texel for texel. The shadow view cache still redraws
views with skinned casters, and skinned instances stay off the GPU-driven path.

`DrawPreparationFeature` selects direct or packed-and-regrouped preparation during `Setup`,
after draw extraction and trace geometry construction. Its `PbrFeatureOrder.DrawPreparation`
slot (-50) precedes `PbrFeatureOrder.First` (0), so game features using the normal order slots
see prepared draws, as do frustum culling and the later passes. The
`PbrFeatures.DrawPreparation` switch (`rendering.drawPreparation`) defaults to true. Disabling
it guarantees direct preparation through a renderer fallback before feature setup; preparation
cannot be disabled independently of rendering.

Object transforms are calculated once per scene instance and retained for a coherent frame.
Primitive draws reference those captured objects. By default, their values are written directly
into the aligned uniform ring without first filling a main-draw array. Main-pass instance staging
is allocated and filled only when an actual batch needs it. Ordinary draws and unbatched
prepasses use the uniform-ring slots. Instanced depth and shadow passes build their own compact
arrays from captured object values, without requiring main-draw packing. Culled main draws keep
their slots and do not end a main-pass run: `InstancingFeature` lists the run's visible slots in
`PbrInstanceSlots` (identity elsewhere, rewritten only over the ranges this and the last frame
listed). The 208-byte shader layout and custom material bindings remain unchanged.

Consecutive compatible draws instance automatically. To opt into canonical packed main-draw
storage and also group nonconsecutive eligible opaque draws, set
`scene.Instancing = new PbrInstancing { PackAndRegroup = true }`. This combined option defaults
to false and requires scene instancing, `rendering.instancing` and `rendering.drawPreparation`
to be enabled.
Its contiguous `DrawUniformsGpu` array follows final draw order and can be uploaded directly for
main-pass instancing, alongside the uniform ring. Packing does not eliminate duplicate GPU
uploads, and its CPU cost can outweigh draw savings; measure it on the target scene.
Both paths share one `Frame.Draws` array: eager packing fills it for the opt-in path, while the
default path fills it only for an actual main batch. Capacity survives later frames, but frames
without either need do not refresh it.
Its groups come ordered by program (below) whether or not `OrderByProgram` is set.
Regrouping can also change which material wins at equal depth. Custom programs without explicit
reorder permission and alpha-masked materials form boundaries that grouping never crosses;
transparent draws retain back-to-front order.
Compatibility includes the complete primitive descriptor and effective skinning mode.

`scene.Instancing.OrderByProgram`, on by default, orders the opaque draws by what binds a pipeline in the main
pass (#613): the program a material draws with (each variant is one), the faces it culls, the draw's
winding and its vertex stream. It is a stable sort (`PbrFrameData.OrderSegment`) inside the boundaries
regrouping keeps: pipelines come in the order they first appear, and a pipeline's draws in the order
they were submitted. It packs nothing and needs no instancing, only `rendering.drawPreparation`; with
`PackAndRegroup` the draws are always ordered first and grouped after, which keeps each program's groups
together in the order they first appear. Like regrouping it can change the winner at equal depth, so content
that lays coplanar opaque surfaces of different pipelines over each other and relies on their order turns it
off, and it costs CPU time for each draw. On the benchmark's `--with mixed-materials`
(four programs shuffled over 8,248 draws, 1920x1080, RX 6900 XT, native Windows, medians of nine
alternating rounds) it takes `Main` from 6.82 to 1.11 ms on D3D12 and from 6.10 to 0.97 on the Vulkan
backend, by binding 186 pipelines instead of 6,294, for 0.5 to 0.7 ms more of `Setup`; a scene of one
program, or one that already comes in order, is scanned (a few tenths of a millisecond at most for 12,500
draws) and left as it is. The ranges and the other orders are in the [benchmark's README](../../src/Rendering/Paradise.Rendering.Pbr.Benchmarks/README.md#opaque-draws-ordered-by-program-613).

Preserve these contracts:

- What selects a main-pass pipeline for an opaque draw that may be reordered belongs in
  `MaterialResourceCache.OpaquePipelineKey`, or ordered draws alternate over it. Whether a draw is
  instanced selects one too, and follows from the order, so it is not in the key.
- The camera's opaque passes (the prepass, depth priming, the main pass and the motion vectors) draw the
  list in the one order `DrawPreparationFeature` leaves (`PbrFrameData.ReorderOpaque`), so equal-depth
  winners agree across them. None of them orders it again.
- The main pass binds a pipeline only for a draw it makes. A draw the camera culled still asks for its
  pipeline, so that one is built before the draw comes into view.

Custom program registration accepts `MaterialProgramOptions`. `PreservesMeshBounds` enables
camera culling for rigid, static primitives. `AllowsOpaqueReordering` permits ordering by
program, which scenes do by default, and regrouping when the scene opts in. `OpaqueCoverage` separately guarantees stock geometry without displacement
or fragment discard for occlusion; a roof dissolve can preserve bounds without solid coverage.
`StockAlphaCutout` promises that an alpha-masked material's fragments are discarded exactly where
the stock material's are (`resolvePbrSurface`, or `materialCovers(materialCoverageAlpha(texcoord))`
in a fragment entry of its own), so the depth prepass and the shadow casters cut it out with the stock
shaders instead of drawing whole triangles. They bind the material's standard entries in the stock
layout, and place the stock vertices: a vertex displacement is not followed there.
Unspecified capabilities retain the conservative behavior.

Provide `InstancedVertexEntryPoint` to instance a custom material. Include
`Common/pbrInstancing.slang` and call `pbrTransformVertexInstanced(input, instanceId)`.
An ordinary fragment entry can be reused if it does not read the single-draw uniform. Otherwise
provide `InstancedFragmentEntryPoint` accepting `InstancedFragmentInput`. Its `surface` holds the
ordinary fragment input; `pbrInstanceDraw(input.instanceDrawIndex)` supplies the model/flags.
Material bindings, including per-room dissolve buffers, remain part of batch compatibility.
Instanced shaders read `instanceDraws[visibleInstances[SV_InstanceID]]` (group 0 bindings 1 and 2,
through `pbrInstanceSlot`): never index `instanceDraws` with `SV_InstanceID` directly. A CPU batch
lists its own consecutive slots; GPU culling lists the survivors in whatever order its atomics
produce, so instanced shaders must not depend on the order of instances in a draw.

`PbrMaterialDesc.DoubleSided = false` culls back faces in every pass that must agree with the
scene about visible surfaces: scene, depth/normal prepass, motion vectors and occluder depth.
Shadow casters stay double-sided so a single-sided wall still blocks light from behind.
Double-sided is the default, and shaders flip the normal of a back face they shade.

Front faces wind counter-clockwise (glTF's convention), except in a draw whose model matrix
mirrors (negative determinant, such as a negative scale). Mirroring reverses a triangle's winding,
so those draws use `FrontFace.Clockwise` pipelines. Culling and `SV_IsFrontFace` then still
describe the outside, whatever the material's sidedness. The pass-internal `Facing` (cull mode
plus mirroring) is part of each pipeline key, of instancing runs, of the `PackAndRegroup` batch
key and of `DepthGeometry`. So batches never mix sidedness or winding, and mirrored copies of a
primitive still instance together. Passes that read no `SV_IsFrontFace` (depth priming, occluder
depth, motion vectors and shadow casters) share one pipeline for both windings when nothing is
culled.

The determinant is the instance's `Model`, so a skinned draw mirrored by its root transform is
handled the same way. A skinning palette that mirrors only some joints is not: winding is chosen
per draw, not per vertex. glTF cooking already flips the triangles of mirrored rigid nodes, so
cooked content arrives counter-clockwise.

Depth/normal and shadow passes also batch compatible geometry, independently of main materials
and the `PackAndRegroup` option. Custom-material instancing and visibility culling likewise remain
available with this option or the draw preparation feature disabled.
The prepass combines consecutive geometry in the final main order; shadows group by geometry.
They retain full vertex strides and per-instance transforms/joint offsets. Camera visibility
applies to the prepass; shadows use each light view's frustum, testing skinned casters by their
posed boxes and keeping mutable or unbounded ones, so offscreen shadow casters are not lost.

The motion-vector pass batches its CPU-path draws the same way when instancing is on
(`MotionVectorsFeature.RecordBatches`, `motionVectorsInstanced.slang`), keyed by geometry, vertex
stream and depth-only facing, each instance reading its current and previous MVP, joint offsets
and validity from a storage buffer. It must write exactly what its per-draw path writes, so
keep the two computing a record with the same code (`Motion`) and the two shaders doing the same
arithmetic. Opaque draws batch only while consecutive, as the prepass's do: the first of two
opaque draws at equal depth wins the texel, so moving one earlier can change its motion. Blended
draws regroup across their bucket: each writes zero wherever it passes, which no order changes.
Its depth stays its own: the depth prime biases its depth on purpose, so the passes do not
share one. `MotionVectorsBatchingTests` compares the two paths texel for texel; see
[motion vectors](../../src/Rendering/Paradise.Rendering.Pbr/MOTION_VECTORS.md#batching).
Like the prepass, both paths skip the draws the camera's frustum culled (#544), before batching, so
runs span them. A culled draw rasterizes nothing, and `MotionHistory.Capture` still keeps every opaque
draw, culled or not, so a draw entering the view keeps its history: keep the capture over the whole
bucket. `MotionVectorsCullingTests` compares frames with culling on and off texel for texel; see
[culling](../../src/Rendering/Paradise.Rendering.Pbr/MOTION_VECTORS.md#culling).

Levels of detail are chosen in frame extraction (`LodSelection`), by projected size or by projected error where the
mesh's levels carry one (`PbrMeshLod.GeometricError`), before any of this: a
`PbrMesh.Lods` level replaces the instance's primitives in every list it reaches, so batching,
culling and motion history see an ordinary draw of the same `PbrInstance`. GPU-driven instances
select theirs on the GPU instead (see below). When the shadow
level differs from the camera's, the camera draws carry `FrameDraw.CastsShadow = false` and the
shadow level's opaque primitives join `PbrFrameData.ShadowsOnly`.

Culling by size (`PbrVisibility.MinScreenPixels`, `MinShadowTexels`, #646) is decided per object, not per draw.
Extraction measures each CPU-path object once (`ObjectSizes`: level 0's sphere, or a skinned object's posed boxes) and decides
the camera's; `FrustumCullingFeature` puts the verdict in `VisibilityFrameData`, which every camera pass reads. The object
stays in `Opaque`: motion history, shadow casters and ray tracing walk that list. `ShadowFeature` decides each view's while
recording it, after the frustum's test, and `ShadowSizeMemory` keeps the decisions. Preserve these:

- `SizeCulling.Culls` and `gpuTooSmall` are one rule, and what counts as remembered is part of it: nothing on the first
  frame of the setting, the object, or the view. A view keeps what it decided of an object that is outside it.
- A kept shadow view holds what an earlier decision drew. Anything a decision reads that the cache does not compare must
  redraw it: the rule invalidates the cache, and `CullWhenSmall` is part of a caster's state.

`PbrInstance.ShadowsOnly` instances never enter the camera's draw lists: no prepass, main,
occlusion or motion-vector draw sees them, so screen-space reflections, SSAO and contact shadows
read the visible scene behind them. Their opaque primitives go to `PbrFrameData.ShadowsOnly`, which
the shadow atlas renders and bounds after the camera's opaque draws. Probe GI still follows
`GiMode`, so a hidden roof can block sky light while staying invisible.

Trace geometry is built before raster regrouping, retaining submission order so identical
visible and GI geometry can share their hierarchy. Frustum and occlusion indices and main-pass
`FirstInstance` refer to the final raster order; instanced depth/shadow offsets refer to each
pass's compact array. Under GPU occlusion a single opaque draw keeps its individual indirect
record, while an opaque instance batch draws through one record at its first slot, filled by
`Instancing.CompactCulled`, which lists the survivors' draw slots in a culled visible list from
that slot on. This needs `IRenderer.SupportsIndirectFirstInstance`; without it batches fall back
to individual records.

### Surface shaders

A surface shader (#555) is one Slang file over `Common/surfaceShader.slang` that defines
`void surface(SurfaceInput input, inout PbrSurface s)`, which receives the stock surface
(`resolvePbrSurfaceUnmasked`) and hands it to the stock lighting, and optionally
`void displace(inout SurfaceVertex v)`, which moves a vertex in object space, after skinning, in
every pass. `s.baseColor.a` is the opacity: a `PbrAlphaMode.Mask` material is cut out by it in
every pass, a `Blend` one blends by it; the alpha mode stays on `PbrMaterialDesc`. A
`SlangSurfaceShader` item (`src/SlangSurfaceShaders.targets`, imported by `Slang.targets` and by
the package's `build/` targets) writes, for each file, wrappers that include it before a template
under `Shaders/Surface/`, and compiles them as `SlangShader` items: `Shaders.<Name>` (the main
pass: one draw, instanced, skinned, depth priming, masked and unmasked fragments, under the names
of `pbr.slang` and `pbrInstanced.slang`), `Shaders.<Name>.extended` and `Shaders.<Name>.layered` (the same
main pass for [extended](#extended-materials) and [layered](#layered-materials) materials), `Shaders.<Name>.depth` (the prepass and the shadow
casters) with its own `Shaders.<Name>.extended.depth` and `Shaders.<Name>.motion`, with `Shaders.<Name>.surface.json`. Whether the file has the
vertex hook is found by compiling it before `Surface/surfaceProbe.slang`, never declared; with it,
every program is compiled with `PARADISE_SURFACE_DISPLACES`, and without it the templates call the
stock transforms verbatim. `PbrRenderer.RegisterSurfaceShader(PbrSurfaceShader.Load(assembly,
"Shaders.<Name>"))` returns a program ID that `AddMaterial` takes as a whole program's; its own
bindings are group-2 bindings from `StandardMaterialEntryCount` (7) to 31, declared as bindings or, so that they ride
in a [material record](#a-programs-own-parameters) too, with `materialParameterBlock` and `materialParameterTexture`. A surface that declares any
gets the generated parameters type of a `MaterialParameters="true"` program (#570): the main
program's item is marked `MaterialParameters="surface"`, so `waveSurface.slang` yields
`WaveSurfaceParameters` from `Shaders.waveSurface`'s reflection, whose `LoadSurfaceShader()` loads
the programs. A surface without bindings of its own generates nothing, and
`MaterialParameters="false"` on its `SlangSurfaceShader` item opts one out, for bindings the
generator cannot mirror (see [typed material parameters](runtime-render-assets.md#typed-material-parameters)).

Preserve these contracts:

- A surface that changes nothing draws the stock image, texel for texel, in the main pass, the prepass,
  the shadow atlas and the motion vectors, rigid, instanced, skinned and GPU-driven
  (`SurfaceShaderTests`). The templates keep the stock programs' arithmetic, skinning included
  (`surfaceSkin` is `pbr.slang`'s blend, `surfaceSkinInstanced` `pbrInstanced`'s); change them
  together.
- What a surface may change decides which programs draw it. Without the hook, its depth, shadow and
  motion passes are the stock ones (no pipeline of its own), except that an alpha-masked material is
  cut out by its own depth program, which evaluates the surface for its opacity: whether a surface
  writes the opacity is not found from the shader, so every masked material of a surface takes that
  program. With the hook, every pass places its vertices with the surface's programs, which bind the
  material's own group; such a material keeps no mesh bounds (`PbrPathReason.Deforming`, never
  culled, a shadow caster that redraws every local view) and primes depth through its own transform.
- The depth and motion programs bind what the main program does at the same numbers, so a surface
  reads the same names: group 1 holds the frame uniforms (0) and the joint palette (4), and the motion
  pass adds the previous palette (10, `MaterialPrograms.SurfaceMotionFrameGroup`); their own draws
  sit at group 0 bindings 3 and 4, beside pbrCore's `draw` at 0. In these passes a surface and its
  hook may read the material, `frame` and their inputs, not the lighting bindings, which they do not
  bind. The shadow pass binds the draw uniforms with the light's transform as `mvp`, so the prepass
  and the shadow casters share one vertex path.
- One parameters type serves every program: registration requires their group 2 to be the main
  program's, and `AddMaterial` checks the type against the depth and motion programs' uniform blocks
  as well as the main one's (`MaterialParameterLayout.Verify(PbrSurfaceShader)` checks them all, the extended variant's own bindings too), so a
  material's buffers and textures bind in every pass under the one bind group
  (`SurfaceShaderTests.a_surface_material_binds_its_parameters_in_every_pass_and_is_checked_against_each`;
  `waveSurface`'s hook reads its `wave.rise` in the prepass, the shadow casters and the motion vectors).
- `SurfaceVertex.time` is `frame.time.x`, except in the motion pass's previous position, which is
  placed at the seconds of the frame that became the previous one (`params.w` of its draw record), so
  a time-animated hook has motion vectors.

### Diffuse and reflection

A dielectric's diffuse is what its reflection leaves (#593). `lightPbrSurface` in `Common/shading.slang` scales it by 1
minus the reflection's directional albedo, `reflectionAlbedo`: the environment's split sum with the energy compensation,
at the fragment's view angle and roughness. It comes from the one read of the DFG table the reflection already makes,
once a fragment, and depends on no light. In a white furnace a white dielectric and white metal return 1.000 at every
texel; before, a dielectric of roughness 0.04 returned 1.04 facing the viewer and 1.46 at its brightest texel.

- **Whose reflection.** That of the surface's dielectric share: F0 0.04 and f90 1 in the base programs, and in a
  layered program the extensions' F0 and strength. The largest channel counts, as `KHR_materials_specular` has it. A
  metal has no diffuse, and `metallic` mixes the two as before, so a white surface returns at most 1 at any `metallic`.
- **Under a film** the share's F0 is bounded, not known: iridescence is worked out over the whole surface's F0, not
  over each share's. What the film adds to that F0 it is taken to add to the dielectric share's, and that share
  reflects at least what a metal share reflecting everything would leave of the filmed F0. This is exact at `metallic`
  0, where there is one share, and keeps a partly metallic surface from returning more than it receives
  (`the_formula_returns_no_more_than_it_receives_for_any_material`); such a surface may still return less than its two
  shares shaded apart would, which is the film's reflection over a mixed F0 and not the diffuse.
- **Lights.** A light draws its highlight by `PbrLight.Specular` (0.5 by default, Godot's), so the diffuse it lights
  loses that share: `1 - albedo · saturate(Specular)`. A light with no highlight leaves the diffuse whole. The albedo is
  the environment table's, not the integral of the lights' own lobe, which has another visibility term: light from
  every direction returns up to 1.0104 of a white dielectric at roughness 1 near grazing, and less than 1 of a smooth
  one, whose highlight the floored distribution and the capped visibility cut
  (`lights_from_every_direction_return_no_more_than_arrived`).
- **Environment.** The ambient's diffuse loses all of the albedo where the probes or the sky are reflected, the
  screen-space reflection's weight of it where that pass stands alone, and nothing where the environment has no
  reflection to pay for: under an ambient light with `SkyReflections` off a surface is shaded as before.
- **Layered models** attenuate what lies under them as before, and nothing is reduced twice. The coat's weight and the
  sheen's scale apply to the base's sum, whose diffuse has already lost the base reflection's share. Specular strength,
  color and IOR change the albedo with the reflection, and a strength of 0 leaves the diffuse whole. What a
  [translucent](#translucent-materials) surface lets through is a share of the same diffuse and loses the same.
- **Every path agrees**, since every main-pass program compiles this one function.
  `a_white_sphere_returns_what_it_receives_on_every_path` draws the furnace through the base, coated, layered and three
  extended variants and through a plain and a layered surface shader, each as single draws, instanced, GPU-driven,
  skinned and alpha-masked; `in_a_white_furnace_no_surface_returns_more_than_it_receives` adds each layered model over
  white metal and a white dielectric. `MaterialModels.Shade` in the tests is the C# twin: change the two together.
- **What does not share it.** Probe GI shades what its rays hit as a Lambert surface of `baseColor · (1 - metallic)`
  with no reflection (`probeTrace.slang`) and keeps the whole diffuse: a bounce has no view to take an albedo at, and
  what the hit would have reflected stays in the bounce. The SDF renderer has a BRDF of its own, without the table,
  which still adds its reflection to a whole diffuse.
- **It costs the base programs on Dawn.** On the Vulkan backend no row of the benchmark moved by more than 0.5% at
  4K. On Dawn (over Vulkan, RX 6900 XT through Dozen) the base program's `Main` pass is 3–4% slower at 4K, and the
  layered programs' is within 0.6% of what it was. It is a step, not a slope: the ambient's term alone cost 5.3% and the lights' alone 4.7%, and
  seven other ways of writing the whole term cost 2.7–5.5% each, so rewriting it does not buy the step back. The
  [benchmark's README](../../src/Rendering/Paradise.Rendering.Pbr.Benchmarks/README.md#the-diffuse-loses-what-the-reflection-takes-593)
  has the tables and what was tried.
- **Image baselines.** The only committed images are the pass matrix's 24 for `osx-arm64` (Dawn on Metal), under
  `Paradise.Rendering.Pbr.Test/Baseline/Golden/pixels`. Other runtime identifiers have none: there the test holds the
  signatures alone, which are command streams and do not change with a shading term. A change that is meant to move
  the images redraws them on an Apple-silicon Mac with `PARADISE_UPDATE_GOLDEN=1` and
  `--treenode-filter "/*/*/PassMatrixBaselineTests/pass_matrix_matches_the_committed_baseline"`. Without a Mac, CI's
  Metal lane does the same when its tests fail and uploads the images as the artifact
  `pass-matrix-baselines-osx-arm64`, to look at and commit.

### Layered materials

The shading of the glTF material extensions (#579) is compiled only under
`PARADISE_PBR_LAYERED_MATERIAL`. A program that has it is *layered*: it binds what the base program does, 15
sampled textures and the same group 2, so it runs on every device the base program runs on. The `Layered` variant of
the main-pass programs (`pbrLayered`, `pbrInstancedLayered`, a surface shader's `.layered`) draws every material whose
`PbrMaterialDesc.Extensions` is not `None`, through the [variants' table](#extended-materials). A material with
extended textures prefers an extended variant, which applies them over the factors
([which one](#extended-materials) follows from what it uses); on a device at 16 textures it draws layered, from its factors alone.

The stock programs have a second, narrower layered variant: `Coated` (`pbrCoated`, `pbrInstancedCoated`), the layered shading without
sheen, anisotropy and iridescence, which draws a material that uses only specular, IOR and clear coat (#601). A surface
shader has no such variant, because it may set a sheen on any material and a program without the lobe would drop it. Its
materials draw through `.layered` whichever extension they use.

Preserve these contracts:

- The base programs do not contain the shading and do not change with it. As branches on
  `material.extensions` in the base programs, specular, IOR and clear coat alone cost materials without an
  extension 1.2–2.1% of the `Main` pass on the Vulkan backend and 3.8–6.1% on Dawn (RX 6900 XT through Mesa's Dozen), and
  refactoring the base code around them cost Dawn up to 5% by itself. So a change to a term goes inside the
  `#ifdef`, and leaves the compiled `pbr`, `pbrInstanced` and plain surfaces byte for byte as they were:
  compare the `.wgsl` and `.spv` files under `obj/…/shaders` with `main`'s.
- Inside a layered program the terms test the surface's values, not the material's bits, so that a surface can
  coat a material without the extension. One thing goes by the bit: the coat's specular anti-aliasing takes
  derivatives, which WGSL allows only in uniform control flow, so a coat on a material without `Clearcoat`
  keeps the roughness the surface set.
- The build's probe of a surface shader finds that its file names one of `PbrSurface`'s extension fields
  (slangc reports them missing without the define) and compiles its base, depth and motion programs with the define;
  its variants have it anyway, and take only the hook's define, since slangc warns of a macro defined twice.
  `SlangCompiler.GenerateSurface` looks for the same text. A field under the game's own `#ifdef
  PARADISE_PBR_LAYERED_MATERIAL` is not found, and is compiled into the variants alone.
- A whole material program is layered if it defines the macro itself. The renderer does not know, so it says nothing
  when a material with an extension draws through a whole program.
- `Common/materialModels.slang` holds the terms as functions with no binding, for `MaterialModelTests`;
  `MaterialModels.cs` in the tests is their C# twin and `LayeredMaterialTests` compares whole lit pixels with it.
  Change the two together.

What a layered material pays: the `Main` pass of the benchmark's stress scene with the model on every material (CPU path,
12,500 instances, one sun, RX 6900 XT through Dozen, medians of alternating runs, five at 1080p and three at 4K; Dawn's
timer steps by 0.066 ms):

| On every material | Vulkan, 1080p | Vulkan, 4K | Dawn on Vulkan, 1080p | Dawn on Vulkan, 4K |
| --- | ---: | ---: | ---: | ---: |
| none (stock program) | 1.169 ms | 1.877 ms | 1.704 ms | 3.015 ms |
| specular and IOR | 1.206 (+3%) | 1.986 (+6%) | 1.769 (+4%) | 3.211 (+7%) |
| clear coat | 1.245 (+7%) | 2.084 (+11%) | 1.835 (+8%) | 3.408 (+13%) |
| sheen | 1.327 (+14%) | 2.315 (+23%) | 1.966 (+15%) | 3.604 (+20%) |
| anisotropy | 1.323 (+13%) | 2.301 (+23%) | 1.966 (+15%) | 3.604 (+20%) |
| iridescence | 1.352 (+16%) | 2.381 (+27%) | 2.032 (+19%) | 3.736 (+24%) |
| all of them | 1.477 (+26%) | 2.705 (+44%) | 2.228 (+31%) | 4.260 (+41%) |

All of them with their seven textures, through the extended program, cost 64% on Vulkan (1.905 ms against that run's stock
1.164) and 62% on Dawn (2.753 against 1.704), at 1080p, five runs. A material that uses fewer draws through a
[narrower extended program](#extended-materials).

The scene pass is limited by the registers its light loop holds, so a lobe costs a material that does not use it:

- When sheen, anisotropy and iridescence joined the one layered program (#589), specular and IOR went from +3% to +69% on
  the Vulkan backend. AMD's Vulkan compiler (Radeon GPU Analyzer 2.15.1's, gfx1030) gave that program 181 VGPRs where it
  had 137, though every new lobe sat behind a test. What a lobe reads stays live across the loop, and the compiler moves
  the invariant parts of its formula out of the loop too. `Coated` takes 143 and `Layered` now 171.
- So `evaluateDirectLight` sums what a light adds before its shadow lookups, where the most is live, and
  `PbrLayerTerms` carries only what is dear to work out again. Measure a change there with the benchmark's
  `--with layered-materials`, `coated-materials` and `sheen-materials` on both backends, against its parent commit.
- The coat shares the base layer's walk over the probes (`sampleProbeIrradianceLayered`); a walk of its own made it
  27–30% with every feature on.

The terms:

- **Specular and IOR.** F0 is `min(((ior - 1) / (ior + 1))² · specularColor, 1) · specular` and f90 is `specular`,
  both mixed toward the metal's by `metallic`. A surface with neither keeps the stock f90, which falls off with F0.
  The diffuse loses this reflection's albedo, as the stock path's loses its own
  ([diffuse and reflection](#diffuse-and-reflection)).
- **Clear coat.** A second GGX lobe of IOR 1.5 with its own roughness and normal. Its weight,
  `clearcoat · (0.04 + 0.96 · (1 - |N·V|)⁵)`, is what it reflects and what everything under it loses, emission
  included. The lobe's peak is cut at 4096, which a roughness of 0.125 reaches, since the fp16 scene target holds
  no more of a punctual light's highlight on a smooth coat. The coat's default normal is the geometric one.
- **Sheen.** The Charlie lobe with Conty and Kulla's visibility, over the base and under the coat. What the layers
  under it keep is `1 - max(sheenColor) · E`, the less of E at the view and at the light, where E is the lobe's
  albedo. E is a fit, `sheenAlbedo`, not a table, which would take a texture slot: within 0.03 of the integral
  (`the_sheens_albedo_is_its_lobe_integrated`). The environment lights the sheen with the diffuse irradiance times
  the same E that scales the layers under it, so there it gains no energy whatever the fit's error. The roughness is at
  least 0.07. Below about 0.2 the extension's lobe returns more than it receives near grazing, for direct lights.
- **Anisotropy.** GGX with the squared roughness raised to `mix(α, 1, strength²)` along the direction, with the
  exact Smith visibility where the isotropic lobe has Hammon's approximation. The environment is one lookup at
  the base roughness about a normal bent toward the view, as the extension suggests. The direction is in
  `sampleNormal`'s tangent frame, and zero tangents draw isotropic. Where glTF has no tangents and the material has
  a normal map, a clear coat normal map or anisotropy, `GltfSceneReader` computes them with MikkTSpace from the
  normals and the first texture coordinates, as glTF asks, and splits the vertices a mirrored texture gives two
  (`GltfPrimitive.HasGeneratedTangents`). It cannot for a primitive without normals or texture coordinates, nor for
  a corner whose triangles have no area in space or in the texture: there it writes zero tangents if the material
  is anisotropic without a normal map, and +X elsewhere, since a zero tangent also turns the normal map off. So does
  it for a material with none of the three: an anisotropy or a normal map that the material document adds later meets
  +X, and stretches its highlights along it. Below a strength of 0.05 the lobe blends
  into the isotropic one, whose floored denominator dims smooth highlights.
- **Iridescence.** Belcour and Barla's thin film, evaluated once a fragment at the view angle. For the lights it
  replaces the Fresnel term, by its strength; for the environment it becomes the F0 whose Schlick curve passes through it. It
  is cut to 0–1, since Rec. 709 cannot hold every interference color.
- **What sees only the base layer:** decals, which lie under the coat; the prepass's normal; probe GI's and
  ray-traced AO's traced materials; the depth and shadow passes; and a transmissive material's opacity. The
  reflection pass is unchanged too. It traces about the geometric normal whatever the roughness, so the lighting
  gives the coat its result by the coat's own roughness: a smooth coat on a rough surface reflects the screen. An
  anisotropic surface takes the pass's reflection unbent, and a sheen takes none, its lobe being too wide.

### Translucent materials

`KHR_materials_diffuse_transmission` (#605) is the diffuse light a thin surface lets through: a leaf lit from behind shows
the light on its front. Its shading is compiled only under `PARADISE_PBR_DIFFUSE_TRANSMISSION`, beside
`PARADISE_PBR_LAYERED_MATERIAL`, in four more variants of the stock programs: `CoatedTranslucent` and `LayeredTranslucent`
over the base bindings, `ExtendedCoatedTranslucent` and `ExtendedTranslucent` with the extension's texture. Each is the
variant of the same lobes with the term. A material whose `PbrMaterialDesc.DiffuseTransmission` is set asks for the narrowest
that shades all it uses (`MaterialResourceCache.WantedVariants`), and no other material asks for any.

Preserve these contracts:

- No other program holds the term or its data, and none changed with it: a material without the extension draws through the
  program it drew through, compiled from the declarations it had. So the factors are not in `MaterialUniforms`, which every
  program declares: they and the texture's transform are a block of their own, `materialDiffuseTransmission`
  (`DiffuseTransmissionUniforms`, 48 bytes, group 2 binding 44), which the translucent variants alone declare. The texture
  (`materialDiffuseTransmissionTexture`, the colour in RGB and the factor in alpha) is binding 43, the eleventh of the
  extended textures, in the two extended ones alone, which bind 26 a stage. A change to the term goes inside the `#ifdef`
  and leaves every other compiled file byte for byte as it was: compare them with `main`'s, as for the
  [layered](#layered-materials) ones (`only_the_translucent_programs_hold_the_term`).
- A translucent material binds a reserved entry whatever its variant, so where it is cut out it keeps a second bind group
  for the passes without a variant, as an extended one does. `MaterialResourceCache.ReservedEntry` fills a variant's
  reserved bindings by their numbers: a new one is a case there and a declaration in `Common/material.slang`.
- Only the stock programs have the variants. A surface shader's or a whole program's material with the extension draws
  without the term, and the renderer says so once a program (event 92). A translucent variant declares a reserved block,
  which a surface's base program may not, so a surface needs variants of its own for it; what those cost every surface
  shader's build is not decided (#605). Until a game's shader can reach them, `PbrSurface.diffuseTransmission` and
  `diffuseTransmissionColor`, which exist only under the define, and the block are not in the shader API's record. The
  extension's bit of `material.extensions`, `MaterialDiffuseTransmission`, is: a name added to version 5's.
- **No [record](#material-records) holds the block or the texture**, and there is no record program of a translucent
  variant (`PbrMaterialVariantInfo.RecordProgram` is null, and the define refuses `PARADISE_PBR_BINDLESS_MATERIAL`). On the
  GPU-driven path of a backend with bindless tables a translucent material therefore keeps its bind group and draws through
  its own program beside the records, ending a multi-draw as a material past the table does
  (`a_translucent_material_keeps_its_bind_group_and_draws_beside_the_records`, and without a device
  `without_a_device_a_translucent_material_gets_no_record_and_its_own_programs_pipeline`). A leaf is mostly cut out, which
  no record draws either. Record programs for the four variants would be four more SPIR-V programs, about 2.6 MB of the
  DLL by the size of the four they would stand beside, and a sixteenth texture slot and 48 bytes in every material's
  record; whether that is worth it waits on how many variants stay (#605).
- `MaterialModels.Shade` is the term's C# twin, and `LayeredMaterialTests.Translucent.cs` holds a leaf to the extension's
  formula. The pixels it holds to a number are of a surface without reflection (a specular strength of 0), whose diffuse
  light is whole whatever the stock model takes from it for the reflection (#593).

The term:

- **The two shares.** The factor's share `t` of the diffuse light crosses the surface and the rest is reflected: a light adds
  `baseColor · (1 − t) · max(N·L, 0)` from the front and `diffuseTransmissionColor · t · max(−N·L, 0)` from behind, each
  times `1 − metallic` and the light, whose size widens either cosine. The factor and the colour are cut to 0–1, so the
  shares sum to no more than the diffuse light: in a white furnace a surface that lets through its own base colour returns
  what it returned without the extension. Both are shares of what the reflection leaves
  ([diffuse and reflection](#diffuse-and-reflection)), under a light and under the environment alike.
- **The shadow** is read on the light's side of the surface, as a front that faced the light reads it: the lookup is lifted
  along the flipped geometric normal. Lifted along the surface's own it would land behind the surface, in the shadow the
  surface casts itself. So a leaf is not shadowed by itself and is by what stands between it and the light, which a closed
  mesh's far wall does: light does not cross two walls. Contact shadows march the depth buffer from the visible side, and
  leave a light behind the surface alone.
- **The side** a light is on is the surface's own to say, by its geometric normal, and not a normal map's. With the shadow
  read on the light's side, the surface's own shadow no longer hides a reflection that a map leaning toward a light behind
  would add, so the front's lobes and the coat fade out once the light has left the front, and what crosses once it has
  left the back: gone 1/16 of a cosine (3.6°) past the light's edge (`TranslucentSideFade`), where a normal without a map
  has no light left. A step would draw a line across a mapped surface. This holds for a light without shadows too, which
  is where a translucent surface differs from the same surface with a factor of 0.
- **The ambient** behind the surface is the hemisphere, the harmonics or the probes about the flipped normal. The harmonics'
  linear band changes sign; the probes are those the front weighs, read along the opposite direction. One occlusion serves
  both sides.
- **Under the other layers.** A sheen scales what crosses by what it leaves at the view, and a clear coat lies over it as over
  all else. `KHR_materials_transmission`'s glass response applies to the sum, as before.
- **Not shaded:** the light a leaf lets through does not go on to the ground behind it, whose shadow of the leaf stays whole,
  nor into the probes, which trace the base layer as for every layered material. `KHR_materials_volume`'s attenuation of
  what crosses a thick medium belongs to #517's Transparency group, and the diffusion across a surface to #605's second
  model.

What it costs is known only in bytes: the eight programs add 10.8 MB to `Paradise.Rendering.Pbr.dll` (22.8 to 33.6 MB), of
which 5.5 MB is SPIR-V and 4.0 MB the two copies of the reflection. The session that wrote it had no GPU, so the `Main`
pass's cost is the native run's to measure, with the benchmark's `--with translucent-materials`, alone and beside
`sheen-materials`, `extended-materials` and `detail-materials`, against `coated-materials` and no option (#605).

### Shader hot reload

`Paradise.Rendering.ShaderReload` is a development tool that no other package references
(`no_package_reaches_shader_hot_reload`); it is off until a host creates a
`MaterialProgramReloader` (see its [README](../../src/Rendering/Paradise.Rendering.ShaderReload/README.md)).
It reloads custom material programs, surface shaders and the engine's own programs.

- One compile, two callers. `Slang.targets` writes `obj/…/shaders/slang-shaders.json` (compiler,
  `SlangEmitSpirv`, the `-I` directories in order, each shader's source and `SpirvOnly`) from
  `SlangShaderManifest.targets`, and outside Release copies it beside the assembly as
  `<assembly>.slang-shaders.json`. A Release build of a game or a package carries none. The test projects that
  compile at run time (`Paradise.Rendering.Pbr.Test`, `Paradise.Rendering.ShaderReload.Test`) set
  `SlangShaderManifestToOutput` for their own and copy `Paradise.Rendering.Pbr`'s from its `obj`, so they run in
  Release too; another such project does the same. `SlangCompiler` runs slangc with `CompileSlangShaders`' arguments
  from it (plus `-depfile`) and applies the WGSL patch from `src/SlangWgslPatch.cs`, the one source
  the build's `PatchShadowDepthTextureWgsl` task is compiled from. A change to the build's arguments
  or post-processing lands in `SlangCompiler.Arguments` too; `SlangCompilerTests` compiles every
  shader of `Paradise.Rendering.Pbr` and of its own project and compares the files with the
  embedded resources byte for byte.
- `ShaderWatcher` learns each watched program's dependencies from slangc's dependency file (one
  compile at `Watch`, which hands nothing over), watches their directories, debounces, and compiles
  on its own workers through `ShaderReloadQueue`, whose hand-over the
  `Paradise.Rendering.ShaderReload.CoyoteTest` runner explores. The frame thread takes results with
  `TakeCompiled`/`ApplyPending`, which never wait.
- `PbrRenderer.ReloadMaterialProgram(programId, program)` runs between frames. It validates as
  registration does, with the entry points and `MaterialProgramOptions` the program was registered
  with, then requires the group-2 layout its materials were built with
  (`MaterialResourceCache.RequireProgramLayout`) and the same fields in the program's own group-2
  buffers (a binding can keep its size and move its fields), before it changes anything; then it replaces the
  program under its ID and destroys only that program's cached pipelines, which rebuild on their
  next use. Materials, their IDs and bind groups are untouched. A refusal names the group and
  binding, and the old program keeps drawing. A surface shader is refused here: its passes'
  programs are replaced together.
- Surface shaders. The manifest lists each `SlangSurfaceShader` (`surfaces`: name and file), and
  `MaterialProgramReloader.Watch(programId, name)` watches a surface by its name.
  `SlangCompiler.GenerateSurface` writes what `SlangSurfaceShaders.targets` writes, the probe, the
  wrappers, `<name>.options`, `<name>.surface.json` and, for a surface whose item says `Bindless="true"`
  where the build emits SPIR-V (the manifest's `bindless` and `emitSpirv`), the wrappers of its
  [record programs](#material-records), byte for byte the build's (`SlangSurfaceCompilerTests`
  holds the files and the compiled programs to the build's); a change to the targets' wrappers or
  probe lands there too. `CompileSurface` runs the probe again, so an edit can add or remove
  `displace`, then compiles the four programs at once. The watcher keeps the surface's file and
  what the programs include as dependencies, not the generated wrappers.
  `PbrRenderer.ReloadSurfaceShader(programId, surface)` validates them as `RegisterSurfaceShader`
  does and as a whole program's reload does, then replaces `CustomProgram.Surface` and destroys every
  pass's pipelines of the program (`_surfacePipelines` included), and invalidates the shadow views
  the cache kept, which a masked material of a surface cuts out by its own opacity. An edit that adds
  or removes `displace` is refused by the surface's name: `MaterialResourceCache` fixed each
  material's `Displaces`, `SurfaceDepth` and occluder flag when it was made, and the program's
  options (`PreservesMeshBounds`, `OpaqueCoverage`) follow the hook, as do the culling, shadow-cache
  and GPU-driven decisions read from them, so that edit needs a restart.
- The engine's own programs (stage two). Every part of the renderer loads them from
  `PbrContext.Shaders` (`EnginePrograms`), never with `ShaderProgramLoader` or `ShaderPrograms.Load`
  directly, and only when it builds pipelines, never in a frame: a host that never reloads pays a
  dictionary lookup per load and nothing per frame. `PbrRenderer.ReloadEngineProgram(name, program)`
  requires the replacement to keep the program's interface (`EnginePrograms.RequireSameInterface`:
  entry points, every binding of every group, push constants, vertex inputs, and the fields of its
  uniform and storage blocks), since bind groups, layouts and CPU mirrors were built from the
  embedded program; a refusal names what changed. It then calls `MaterialPrograms.ProgramReplaced`
  (`pbr`, `pbrInstanced`, their variants and the stock record programs, `pbrBindless` and its variants:
  `a_replaced_stock_record_program_draws_the_next_frame`) and `IEngineProgramUser.ProgramReplaced` on every feature of the pipeline,
  which destroys what it built from that program and builds it again, now or on next use, and builds nothing
  it had not built. A feature creates its pipelines in the first frame that draws with them, never in its
  constructor (#652; `OnDemandPipelineTests`): it pays for what an app turns on, and `PbrRenderer.WarmUp(id)`
  (`IEngineProgramUser.WarmUp`) creates them ahead for an effect about to be turned on in play. A feature that
  adds a program loads it from `_ctx.Shaders`, implements `IEngineProgramUser` and rebuilds there;
  `every_engine_program_a_frame_uses_is_rebuilt_from_its_replacement` replaces each program with its
  own code marked and fails for a feature that keeps the old pipelines. The shadow cache redraws
  every view after any replacement. `MaterialProgramReloader.WatchEngineProgram(name)` and
  `WatchEnginePrograms()` compile them from `Paradise.Rendering.Pbr`'s manifest, which an engine
  built from source copies beside the application; the packages carry none.
- The backends' refcounted shader-module and pipeline caches release a replaced program's natives
  with its pipelines: `repeated_reloads_leave_the_backend_holding_what_the_first_did` holds the
  counts on Dawn and on the Vulkan backend.

### PBR shader API

Game shaders include `Shaders/Common` (`pbrCore.slang`), so its names are an API with a version,
`PARADISE_PBR_SHADER_API` in `Common/shaderApi.slang` and `PbrShaderApi.Version` in C#.
[SHADER_API.md](../../src/Rendering/Paradise.Rendering.Pbr/Shaders/SHADER_API.md) lists it with a
changelog, and `Shaders/ShaderApi/v<version>.txt` records its declarations exactly: the names a game
shader uses, and the group 0, 1 and 3 bindings (with the structs behind them) every game program carries.
The `material` block's `[ShaderApi("Paradise.Rendering.Pbr", PARADISE_PBR_SHADER_API)]` attribute puts the
version in each compiled program's reflection (`ShaderProgramDesc.ShaderApis`), and
`MaterialPrograms.Register` refuses another version, or none, before its layout checks.

Preserve these contracts:

- A change to the name, signature or layout of anything in the current record is a new version: bump
  both version constants, keep each replaced name as a `[deprecated("shader API N: <old> is <new>")]` shim
  for the new version where one can be written (an `extension` property or function that reads through the
  replacement, as `material.slang` keeps the base-color transform's old lanes), remove the previous version's shims, add the
  changelog entry and record `v<new>.txt`. A record is frozen once merged except for added names; a name
  added to the API needs no new version. `ShaderApiTests` fails when the headers no longer declare the
  current record, when a shim names another version, or when the changelog lacks the current version.
- A shim adds no data and no code that runs unless a shader names it: the stock programs' WGSL and SPIR-V
  stay byte-identical, and a fixture that names it draws what its replacement draws. Shader API 5 and 6 have no
  shim (they added names and replaced none), so they have no such fixture; the next version that replaces a name adds
  one.
- The stock headers read the material through the accessors of shader API 5 (`materialUniforms()`,
  `materialExtendedUniforms()`, `materialTexture(name)`), never `material.` or a texture binding by name: the
  [record programs](#material-records) compile the same headers without those bindings. The accessors are macros
  for the bindings' own names in every other program, which is why those stay byte for byte what they were. Shader
  API 6 is the record's layout with a program's own parameters in it: a change to `MaterialRecord` or
  `MaterialTextureSlots` is a new version, though no bound program reads them, because a record program compiled
  against the old one reads the table wrongly.
  The one block read by its name is `materialDiffuseTransmission`, under `PARADISE_PBR_DIFFUSE_TRANSMISSION`, which no
  record holds and no record program is compiled with ([translucent materials](#translucent-materials)).
- Every program a game's shader can include binds at most 15 sampled textures a stage, so that a game's program
  has one of WebGPU's default 16 for itself (`SampledTextureBudgetTests`, beside `StorageBufferBudgetTests`). A
  new stock texture binding takes that slot from every game: it needs the owner's decision, not a test edit. A
  material's own texture goes in the [extended material](#extended-materials) instead.
- `CompileSlangShaders` runs one slangc a shader, `SlangMaxParallelism` at a time (one a processor by default). A
  multi-targeted project that sets `SlangShadersTargetFramework` compiles its shaders in that target framework alone and
  copies them in the others; `src/Directory.Build.props` sets it for the engine, whose shaders no target framework
  changes. A project whose shaders, include paths or `SlangEmitSpirv` do differ by target framework must clear it.
- `Slang.Diagnostics.targets` turns slangc's diagnostics (`-enable-machine-readable-diagnostics`, one
  `obj/…/shaders/<name>.diagnostics` per shader) into MSBuild errors at compile time and warnings on every
  build, coded `SLANG<number>`; `tools/slang/test_shader_diagnostics.py` checks the deprecation warning's
  file, line and replacement, and `verify_staged_packages.py` the same through the packages, each with a
  shader that deprecates a name of its own while the API has no shim.

### Extended materials

The textures of glTF's material extensions and of the material features need 25 slots where a device at WebGPU's
default has 16, so they are bound only by a second variant of the main-pass programs (#578): `pbrExtended`,
`pbrInstancedExtended` and each surface shader's `.extended`, the base source compiled with
`PARADISE_PBR_EXTENDED_MATERIAL`. The stock programs have three such variants, which bind the same and differ in shading
(#609): `ExtendedPlain` has the stock model alone, for a material that uses a [feature](#material-features) and nothing of
the glTF extensions; `ExtendedCoated` has specular, IOR and clear coat; `Extended` has every lobe. A surface shader has
`Extended` alone, since it may set a sheen on any material. "The extended variant" below means any of the three. It adds group-2 bindings 32 to 42, a second uniform block
(`ExtendedMaterialUniforms`: the textures' transforms and the features' fields) and ten textures, 25 a stage in all.
`ExtendedCoated` and `Extended` each have a [translucent](#translucent-materials) twin, which binds an eleventh texture and
a block besides, and is an extended variant in everything said below.

But for `ExtendedPlain` it shades with the [layered](#layered-materials) terms, and the stock path (`applyExtensionTextures` in
`Common/surface.slang`) resolves their fields of `PbrSurface` from the factors and the textures the material has (#591);
one it does not have leaves its factors as they are:

| Texture | What it does |
| --- | --- |
| `Clearcoat` | red scales `clearcoat`, green `clearcoatRoughness` |
| `ClearcoatNormal` | `clearcoatNormal`, scaled by `NormalScale`, about the geometric normal; the coat ignores the material's own normal map |
| `Sheen` | RGB scales `sheenColor`, alpha `sheenRoughness` |
| `Anisotropy` | red and green are the direction, turned by the material's `Rotation`; blue scales `anisotropy` |
| `Specular` | RGB scales `specularColor`, alpha `specular` |
| `Iridescence` | red scales `iridescence`; green picks `iridescenceThickness` between `ThicknessMinimum` and `ThicknessMaximum`, the maximum without the texture |
| `Transmission` | red scales `TransmissionFactor` in the glass response; `PbrSurface` has no field for it, so `Common/shading.slang` takes it from the stock surface |

The clear coat's normal and the anisotropy want tangents: on a mesh whose tangents are zero the coat keeps the geometric
normal and the surface is isotropic. On a device at 16 textures all of this is lost and the factors stand alone: a coat, a
film or glass that its texture confines to a part of the mesh covers all of it. A program of its own that calls
`shadePbrCore` gets the layers of the factors, without the textures.

It shades the [material features](#material-features) too, which move the extensions' textures as they move the stock five.

What the narrower programs save (`Main` pass in ms, every material alike, CPU path, 12,500 instances, one sun, 1080p, RX 6900 XT
through Dozen, medians of five alternating runs; the ranges are on #609):

| Every material | Vulkan, every lobe | Vulkan, narrowest | Dawn, every lobe | Dawn, narrowest |
| --- | ---: | ---: | ---: | ---: |
| detail color and normal | 1.725 | 1.419 | 2.359 | 2.163 |
| triplanar | 1.796 | 1.419 | 2.490 | 2.228 |
| parallax, 16 steps | 2.204 | 1.834 | 3.277 | 3.080 |
| a clear coat with a texture | 1.479 | 1.332 | 2.228 | 2.032 |

More programs are more pipeline switches where draws of different kinds alternate, which they did on the CPU path before
`OrderByProgram` (#613) was the default. `--with mixed-materials` is the worst case, four kinds shuffled over 8,248 draws: there the split cost 10% on Vulkan (7.09 to
7.79 ms) and 13% on Dawn (5.11 to 5.77), on top of what the switches cost before it. With `PackAndRegroup`, which
draws each mesh and material together, or GPU-driven, which orders by program too, the split saves 3–8%: 1.67 to 1.54 on Vulkan regrouped, 2.36 to 2.29 on Dawn. `OrderByProgram`
removes the switches alone, without packing: 1.41 ms on Vulkan and 2.03 on Dawn for the same draws. So a game that mixes kinds
of material leaves it on.

Every backend reports `IRenderer.MaxSampledTexturesPerShaderStage`. Dawn and the browser backend request all their
adapter offers of that one limit and no other, never more, so no device that started before fails to start.
Measured: 48 on Dawn over Dozen (RX 6900 XT) and over lavapipe, 1,000,000 on the Vulkan backend over Dozen, 16 on
Chromium's software adapter. `WebGpuRendererOptions.MaxSampledTexturesPerShaderStage` and its Vulkan twin hold it
lower, which is how tests run the fallback.

Preserve these contracts:

- The variants of the main-pass programs are a table, `PbrMaterialVariants.All`, that loading, registration, pipelines,
  the build and hot reload all go through. To add one: a value of `PbrMaterialVariant` and its entry (name and
  defines) there, the files `pbr<Name>.slang` and `pbrInstanced<Name>.slang`, (unless its entry is `StockOnly`) a `SlangSurfaceVariant` item of the same
  name and defines in `SlangSurfaceShaders.targets`, and the materials that want it in
  `MaterialResourceCache.WantedVariants`. A variant may keep the base layout, and then costs a material no second block
  or group. `the_build_makes_every_variant_the_engine_lists` and `SlangSurfaceCompilerTests` hold the lists together.
- `MaterialResourceCache.WantedVariants` alone decides which variants a material asks for, the preferred first: the
  extended one for an extended texture slot, `Detail`, `Height` or `Triplanar`. The material takes the first that
  `MaterialPrograms.VariantMaterialGroup` finds in its program and that fits the device, else the base program. A
  material not drawn extended uploads none of those textures, and the renderer logs why, once a program and variant
  (`PbrRenderer.SupportsExtendedMaterials` asks beforehand).
- A stock material draws through the narrowest extended variant that shades all it uses, by its extensions and its textures: a
  specular or a transmission texture scales a factor that a material has without the extension, so any of the extensions' textures
  asks for `ExtendedCoated` at least (`the_narrowest_extended_program_draws_what_the_one_with_every_lobe_does`). Code that asks
  whether a variant binds the extended block asks `PbrMaterialVariants.BindsExtended`, not whether it is `Extended`. The
  three share one depth program, under `Extended`'s ID.
- A material that needs none pays nothing: base programs, layouts and blocks are what they were, the stock
  variants are loaded when the first such material is made (or a surface shader is registered, whose own variant is
  checked against them), and pipelines are built when one first draws
  (`a_renderer_with_no_extended_material_builds_no_extended_pipeline`).
- A variant is keyed as a program of its own, its base's ID with the variant in the top byte (`GetDrawProgramId`), in the
  pipeline caches and in the GPU-driven groups' order. `GetProgramId` stays the ID the game registered.
- The motion and priming passes have no variant and bind the base layout, through `GetBaseBindGroup`; so do the prepass and
  the shadow casters, through `GetDepthBindGroup`, but for a masked material whose features move its coverage
  ([below](#material-features)). An extended material that a surface shader draws, or that is cut out, keeps a second bind
  group for them, rebuilt with the first when a parameter changes. A new pass that binds a material outside the main pass
  uses one of the two.
- Group 2 belongs to a game from binding 7 to 31 and to the engine from 32
  (`MaterialResourceCache.ReservedMaterialBindingStart`); registration refuses a game program that binds past it.
- A texture slot's order in `PbrMaterialTextures.Extended` is its binding's and its bit's in
  `materialExtended.textures`. `ExtendedMaterialTests` reads every slot back from the fragment stage on every path and
  shows that its own transform moves it and no other.

### Material features

Detail maps, triplanar mapping and parallax (#590) are shaded in the extended variant alone, and
`Common/materialSampling.slang` is the one place that says where a material's textures are read: `materialSampling` works
out the shifted coordinate, or the three planar ones and their weights, and `sampleMaterialColor` and
`sampleMaterialNormal` read there. Nothing else in the shaders knows which feature is on. A new texture of a material is read
through them, never at `input.texcoord`.

- **Detail maps.** The base color goes to the detail color by `ColorStrength` (a mix, not a product; the alpha stays), and
  the detail normal is turned to stand on the normal map (reoriented normal mapping), its slopes scaled by `NormalStrength`.
  Both are read at `Detail.UvTransform` of the coordinate the material's textures are read at. There is no fade with
  distance besides the mip chain's, which ends in the map's mean color and a flat normal.
- **Triplanar mapping.** Every texture is read along the world's axes at `Scale` repeats a unit and blended by the
  normal's components raised to `Sharpness`. On a face along an axis the pattern is upright and unmirrored seen from
  outside (up is +Y, and −Z on a floor), and is exactly the image of a plain material with such texture coordinates. Each
  projection's normal is turned about the surface's before they blend. A projection that weighs under 0.002 is not read.
  The pattern stands still in the world: it slides over an object that moves, turns or is skinned. An object-space option
  would be one field beside `triplanar` and the model's matrix in the fragment stage; nothing has asked for it.
- **Parallax.** Every texture is read where the view ray meets the height map under the surface: `Steps` even steps
  (at most `PbrHeight.MaxSteps`, 256), then the crossing on the line between the last two. White is the surface and black
  `Scale` texture coordinates below it. The shift stops growing where the view is within 6 degrees of the surface. It needs
  tangents, and reads with the unshifted coordinate's derivatives, so no seam shows where the search jumps.
- **The extensions' textures** are read there too, the transmission texture included. The coat's normal is turned as the normal map's
  is. Under triplanar mapping the anisotropy's direction, a texture's or the angle alone, runs along each projection's u and is
  blended as a line in the world, so that two projections whose u run against each other agree, then taken in the mesh's tangent frame, where the lighting has it: a mesh without tangents
  stays isotropic, as under its own mapping. That is for a material with the `Anisotropy` extension: a surface shader that makes
  another material anisotropic finds the direction along the mesh's tangent, as without the mapping, and may set its own.
- **Together.** Detail works under both mappings, which move it as they move the rest. A triplanar material has no
  coordinate to shift: it ignores its height map, and the renderer logs the material's name (event 93).
- **On a device at 16 textures** a material draws through the base program as if it had no feature, in every pass alike.

Preserve these contracts:

- The base programs hold none of this, and `resolvePbrSurfaceUnmasked` keeps their reads written out: routed through the
  header they would compile to other code. Compare the compiled files with `main`'s, as for [layered](#layered-materials) ones.
- A material extended for its extension textures alone draws through the extended program's `fragmentMain` and
  `fragmentMainUnmasked`, which hold none of the features' code; one that uses a feature draws through their `Featured` twins
  (`MaterialPrograms.FeaturedId`, a bit in the ID that draws it, so its pipelines are its own). As branches it never took, the code
  cost the first kind 0.34 ms on the Vulkan backend and 0.20 ms on Dawn in the scene below. New feature code goes under
  `resolveExtendedSurface<true>`, and `readMaterial` branches on the mapping once for all of a material's textures: a branch in
  each read cost another 0.2 ms.
- WGSL allows implicit derivatives only in uniform control flow, so a branch around a `Sample` tests the uniform block
  (`materialIsTriplanar`, `materialHasParallax`), never a field of `MaterialSampling`; under a fragment's own condition
  use `SampleGrad`.
- A masked material whose features move its textures is cut out in the prepass and the shadow casters by the shading's own
  coordinate, through a depth program of the variant: `depthCoverage` for the stock program, which binds the standard entries
  with the extended block and the height map alone, and `<surface>.extended.depth` for a surface shader, which binds what
  its main pass does. `MaterialResourceCache.SurfaceDepthProgram` names it, and a variant marked `HasDepthProgram` (`Depth` on its
  `SlangSurfaceVariant` item) has one.
- Under parallax a shadow is cut out by the camera's view of the card, not the light's, so that it is the shadow of
  what is seen. It therefore changes as the camera moves: the local views such a caster reaches are drawn again in a
  frame whose camera moved (`ShadowViewCache.AddCaster`'s `recut`), and kept once it stands.
- `MaterialMapping.cs` in the tests is the C# twin of the search and of the projections, and `MaterialFeatureTests` compares
  whole images with it. Change the two together.

What a feature costs, on the benchmark's stress scene with every material using it (`--with detail-materials`,
`triplanar-materials`, `parallax-materials`; `Main` pass, CPU path, 12,500 instances, 1080p, RX 6900 XT through Dozen,
medians of five runs in rotating order, in ms):

| Every material | Vulkan backend | Dawn |
|---|---:|---:|
| stock, no feature (the same programs as before #590) | 1.164 | 1.704 |
| extended, a texture in every extension slot, no feature (`main` before #590: 1.655 and 2.359) | 1.547 | 2.294 |
| detail color and normal | 1.725 | 2.359 |
| triplanar | 1.798 | 2.490 |
| parallax, 16 steps | 2.204 | 3.277 |
| detail and triplanar | 2.361 | 3.277 |

These were measured with every lobe in the program; [narrower programs](#extended-materials) have since taken 0.3 to 0.4 ms off the features
on the Vulkan backend and 0.2 to 0.3 ms on Dawn. Runs of one row lie within 0.02 ms on the Vulkan backend. On Dawn, whose timestamps step by 0.066 ms, other work on the machine
raised some runs by up to 0.26 ms. The features' rows have no extension textures. The scene's materials have no stock textures
either, so real ones, whose reads the mappings multiply, cost more.

### GPU-driven instances

`scene.Visibility.GpuDriven` (default false; the `rendering.gpuDriven` switch defaults on) moves
eligible opaque instances out of the CPU draw lists into a persistent GPU instance store
(`GpuScene`, owned by `GpuDrivenFeature`). It needs instancing and
`IRenderer.SupportsIndirectFirstInstance`; otherwise the frame stays on the CPU path. An instance
is eligible when every level of its mesh is rigid, static, bounded and drawn by an opaque,
non-cutout program that supports instancing; the others keep the CPU path in the same frame.

Preserve these contracts:

- An instance keeps one slot while it stays in `scene.Instances`, keyed by its identity, as
  `PbrSceneBuilder` keeps one instance per key. A slot's `DrawUniformsGpu` and `GpuInstance`
  records upload only when its transform, flags, mesh or LOD bias change; the CPU writes every field
  but `mvp`, which the cull pass writes per frame from the camera's view projection. Previous model
  matrices for motion follow the same change-only rule.
- Groups are one per (primitive, winding) of every mesh in use, ordered by program, facing and
  material (or, for groups whose materials are read from [records](#material-records), one key between them),
  and rebuilt only when meshes or their instance counts change, or what decides a group's program or record does. Each group owns a slice of
  every view's visible list sized for every instance that could select it, so no prefix sum runs.
- `GpuDriven.Cull` (`Shaders/gpuCull.slang`) resets the camera's indexed-indirect records from the
  group table, selects every live slot's camera and shadow levels as `LodSelection` does (level 0's
  bounding sphere in `GpuMesh.lodSphere`, `PbrLod`'s biases, hysteresis and forced level, the
  instance's `LodBias`), keeping them per slot in `LodStateBuffer` as hysteresis' memory, then
  appends every live slot whose bounds the camera's frustum keeps, and that is not too small, to the groups of its camera
  level. The tables are static: `GpuLevel.threshold` is a level's authored size or its error (`GpuMeshLevelsByError`), and what
  follows the frame, the projection, the render height and the pixels allowed, is in `GpuCullUniforms.lodError`. Bit 17 of a
  slot's state says the camera left it out for its size; occlusion's second phase treats such a slot as not visible, so it
  draws in the frame it returns in.
  A new slot starts without remembered levels, as does every slot when the scene object changes. `Shadow.CullGpu` (`Shaders/gpuShadowCull.slang`, declared by `GpuShadowCasters`, which
  `ShadowFeature` owns, once it has planned the frame's views) does the same for every admitted shadow view, one thread per slot
  and view, with `CasterCullingEnabled` and its own records and visible lists. A frame with `MinShadowTexels` or
  `CountCulled` runs `cullShadowViewsBySize` instead, whose view records and slot bits cost 0.2 to 0.3 ms at 108 views of 37,501
  slots (RX 6900 XT) even where nothing is small: keep them out of `cullShadowViews`. The program binds eight storage buffers, all there are. Bounds enclose every
  level of the mesh, and the test is `Visibility.IntersectsFrustum`'s. Passes draw each group with
  one `DrawIndexedIndirect` whose first instance is the group's slice; they declare the arguments as
  a read and bind the store and visible list through the graph. Every pass draws its groups through
  `GpuDrivenFrameData.DrawGroups`, which forms runs and chooses multi-draw; a pass supplies only its
  pipeline per group (a struct `IGpuGroupPipelines`, so the loop allocates nothing) and, in the
  main pass, the materials.
- With `scene.Visibility.OcclusionEnabled` (and `rendering.occlusionCulling`) the camera's shading
  draws split into two phases, and `OcclusionCullingFeature` does not run for the frame. The CPU
  path's draws in that frame are therefore not occlusion-culled, only frustum-culled; they still
  prime depth as occluders. Culling them against the pyramid is #466. `GpuDriven.Cull` lists the slots in the frustum that were visible last frame in a
  first-phase view (bit 16 of the slot's level state remembers it). `Main.DepthPrime` draws them,
  with the CPU path's occluders, at `Opaque - 10`, whatever `DepthPrimingEnabled` says.
  `GpuDriven.DepthPyramid` reduces that depth into 8-pixel tiles and then 2x2 levels down to one
  texel (`GpuDepthPyramid`, farthest depth, the minimum under reversed Z), and
  `GpuDriven.CullOcclusion` tests every slot in the frustum against it. The test is
  `Visibility.TryProject` and `IsOccluded` on the finest level whose texels the rectangle spans
  at most two of. The slots it finds visible and the first phase did not draw are listed in a
  second-phase view, which `Main.DepthPrime.Late` primes and the main pass draws after the
  first. Nothing is reprojected: the pyramid is this frame's, built from what was visible last frame,
  so a disocclusion draws in the same frame. The prepass and motion vectors draw the frustum view;
  shadow views are not occlusion culled. Draws left to the CPU path are not occlusion culled in such a
  frame. Keep the pyramid test's texel reads loop-free: a loop over the texels made Mesa's Dozen hang
  compiling the pipeline.
- Groups are numbered in draw order, so a run of groups sharing pipeline, material (`GpuDrawGroup.MaterialKey`)
  and buffers has its indirect records end to end. On a backend with `IRenderer.SupportsMultiDrawIndirect` such a run is
  one `RenderCommandKind.MultiDrawIndexedIndirect` (`wgpuRenderPassEncoderMultiDrawIndexedIndirect`
  through a P/Invoke, `DawnNative`); elsewhere one indirect draw per group. Every draw of a
  multi-draw reads the same vertex and index buffers, so a renderer on such a backend uploads rigid,
  static primitives into `GeometryPool` pages: `PbrPrimitive.VertexByteOffset` and
  `IndexByteOffset` place them, CPU-path draws bind those ranges (`GeometryBinding.SetGeometry`), and
  GPU-driven groups bind the whole page with the base vertex and first index in their records. Dawn
  offers the feature only behind its `allow_unsafe_apis` toggle, and never on Metal.
  `WebGpuRendererOptions.AllowUnsafeApis` sets the toggle and is on by default; since Dawn has no narrower one, **use
  nothing else it unlocks** (binding arrays, timestamps outside a pass, shaders that turn off uniformity analysis): Dawn
  no longer refuses them here and still would for a host that turns the option off. Tests of the plain capabilities use
  `TestBackend.CreateHeadlessBaseline`, which does; `GpuMultiDrawTests` compares it pixel for pixel with the plain path and skips where it is
  absent.
- Dawn's Direct3D 12 backend records consecutive `DrawIndexedIndirect` commands with adjacent records as one
  `ExecuteIndirect` (`IndirectDrawBatcher` in its `CommandBufferD3D12.cpp`), without any optional feature;
  `IRenderer.MergesIndirectDraws` says so, and geometry is pooled there too. **Any command between two draws of a run
  ends the call**, and on AMD's driver an `ExecuteIndirect` takes longer the more were recorded before it (#632: 92% of
  a 382-view frame's samples were inside it), so record nothing between them. No test sees whether Dawn still joins
  them: after a Dawn update, run the benchmark's 382-view command (its README, #632).
- A shadow view's records are in `GpuScene.ShadowOrder`, by buffers, not in the order of the group tables: one program
  draws every caster, so materials need not end a run. `gpuShadowCull.slang` finds a group's record through
  `shadowRecord`, packed after the groups; `GpuDrawGroup.Index` stays its place in the tables.
- `Paradise.Rendering.Pbr.Benchmarks` is the stress scene (up to 50,000 instances of 200 meshes with
  three levels each); its README has the measurements. The GPU-driven path's renderer CPU time stays
  at a few milliseconds as instances grow, while the CPU path's grows with them. Every group costs an
  indirect call per view whether or not it has visible instances. Where indirect calls are
  expensive, as under Mesa's Dozen on WSL2 (about 0.6 ms each for instanced pipelines), the path
  pays off only with multi-draw.
- The mesh, level, level-group and group tables travel packed in one buffer of `uint4`s that
  `Common/gpuTables.slang` decodes, so each cull pass stays within WebGPU's default of eight
  storage buffers per stage. The tables have no reflected layout; `GpuTablesTests` decodes them on
  the GPU into typed buffers and checks both their reflected layout and their values.
- Depth priming and the main pass draw through `pbrInstanced` or the material's instanced program;
  the prepass, motion vectors and shadow casters have GPU-driven programs of their own
  (`depthNormalPrepassGpu`, `motionVectorsGpu`, `shadowGpu`). Motion history is valid from the
  frame after a slot is filled. Ray-traced AO traces level 0 of GPU-driven instances; probe GI and
  shadow fitting see them as they see any instance.
- `PbrRenderer.LastPathReport` (#524) must follow the behaviour, not describe it. Extraction takes an
  instance's `PbrPathReason` from the predicates it decides by, so a new eligibility rule is a new
  reason in `PbrFrameData.PrimitivePathOf` (or the frame's or instance's test), never a second check
  beside it. `DrawVisibility.UnreliableBounds` is the GPU-driven path's test of a primitive's uploaded bounds;
  the CPU path culls by `TryCameraBounds` and `TryStockBounds`, which agree with it on rigid primitives and
  pose skinned ones.
  Draws by pass come from the recorded commands, attributed by pass name in
  `PbrRenderer.GeometryPassOf`: a new raster pass that draws scene geometry needs its name there.
  Every `IGpuGroupPipelines` declares the `PbrGeometryPass` its runs count under, and a new condition
  that ends a run in `DrawGroups` belongs in `BreakBetween`, which both forms the runs and names the
  break. Counting the draws on the first read keeps the cost off frames nobody reports on; keep it
  allocation-free (`PathReportTests` checks a read allocates nothing). Why a material of the groups binds its own
  group rather than being read from its [record](#material-records) is `PbrPathReport.Records`, by the same rule.

### Material records

Where the backend has bindless tables (`IRenderer.SupportsBindless`, the Vulkan backend alone), the GPU-driven path's
main pass can read each instance's material from a record in one table instead of binding a group for it (#604). A run of
groups, and a segment, then no longer ends where the material changes, so one multi-draw spans materials, in the main
pass and in every camera pass that draws a segment a count draw. The image is the same either way. Dawn, the browser
backend and the CPU path take no part in it.

Preserve these contracts:

- **The switch.** `scene.Visibility.MaterialRecords` is `PbrMaterialRecords`: `Automatic` (the default), `On` or `Off`.
  Automatic reads records where the GPU-driven groups hold at least `scene.Visibility.MaterialRecordThreshold` distinct
  materials that have a record, since records save a call for each material after the first and cost every fragment a read
  through the table. The count is taken when the groups form (`GpuScene.DecideRecords`, from `RebuildGroups`), never per
  frame, so the path does not flap while nothing changes; a change of the switch or of the threshold has the groups form
  again, once (`GpuRecordUse`, compared in `GpuScene.Sync`). `PbrVisibility.DefaultMaterialRecordThreshold` is 64,
  the lowest count tried on a native driver where the frame is clearly faster from records at 1280x720 and at 3840x2160
  ([below](#what-records-save-and-cost)). The count of materials stands in for the calls the groups would take, which is
  what records save.
- **The table.** `MaterialTable`, which `MaterialResourceCache` makes when a material first gets a record, is one
  storage buffer of `MaterialRecord`s and one bindless array holding each distinct texture once. A record is 1,024 bytes
  (`MaterialTable.RecordBytes`, `MaterialRecordBytes` in `Common/material.slang`): the material's `MaterialUniforms`, its
  `ExtendedMaterialUniforms`, a slot for each of its 15 textures and for 16 of its program's own, and up to 208 bytes of its
  program's own block. `CreateMaterial` gives a record to a material the path can draw from one: opaque, not cut out, of a
  program with a record program for the material's variant and no vertex hook, whose own bindings, if it has any, ride in
  the record ([below](#a-programs-own-parameters)). It keeps its bind group as well, which every other pass and path
  binds. The design size is 4,096 records (`MaterialTable.MaxRecords`, `PbrRenderer.MaxMaterialRecords`), and the textures
  are as many as `IRenderer.BindlessCapacity` (16,384 at most): a material past either keeps its group alone, for its life,
  and draws beside the records in the same frame
  (`a_material_past_the_table_keeps_its_bind_group_and_draws_beside_the_records`). A record is given when the material is
  made and never later, so the table has twice as many record slots as it lets live (`MaterialTable.RecordSlots`): a whole
  set released and replaced between two frames, a level's, finds records while the old slots wait.
- **Slots.** A record's index is its material's for the material's life. A released record, and a texture slot whose
  last material left, is taken again only after four more frames were submitted (`RetiringSlots.ReuseDelayFrames`): a
  backend keeps at most four frames unfinished, so every frame that could read the old content has passed. A freed
  texture slot holds the white texture meanwhile, since its owner may destroy the texture at once. The table's bind
  group is built again, in `GpuDrivenFeature.Setup` and never while recording, when its textures or its buffer changed.
  `materials_added_and_removed_over_many_frames_leak_no_slot_and_show_no_stale_texture` churns materials for forty
  frames beside a renderer that binds groups, and counts the slots;
  `materials_with_textures_of_their_own_come_and_go_without_a_leaked_slot_or_a_stale_texture` does it with a game's own
  textures, each destroyed as its material leaves.
- **The record's layout.** `MaterialRecordGpu` is written by hand (`MaterialTable.cs`) and left out of
  `SlangShaderStructs`: the record's `parameters` member is each program's own type, and its last member, `reserved`, is
  placed with `[[vk::offset]]` so that every program's record is the one size, which Slang's reflection does not report.
  `MaterialPrograms.VerifyRecord` holds every record program to the engine's members at their offsets and reads the stride
  from the compiled module (`SpirvStorage.ElementStride`), never from the reflection. A game project that sets
  `SlangShaderStructs` and builds record programs excludes `MaterialRecord` the same way (`SlangShaderStructsExclude`).
- **The programs.** `pbrBindless` and `pbrBindless<Variant>`, one for each of `PbrMaterialVariants.All` but the
  [translucent](#translucent-materials) ones, whose block no record holds and whose materials keep their groups: the instanced
  program compiled with `PARADISE_PBR_BINDLESS_MATERIAL`, with the rigid vertex entry and the fragment entries without the
  cutout, which is all the path draws. Under the define `Common/material.slang` declares the records (group 2, binding 0),
  the sampler (2) and the texture table (63, the group's highest, which a bind group sizes for itself) in place of the
  block and the textures, and the accessors read the record the fragment entry selected (`selectMaterialRecord`). They
  are `SpirvOnly`, loaded when a group first draws through one, and laid out by `MaterialPrograms.LaidOutRecords`, which
  holds each to the instanced program's other groups and to one group 2 between them all.
- **Every other program is what it was.** Without the define the accessors are macros for `material`,
  `materialExtended` and the texture named, and the declaring macros are the bindings they name, so `pbr`, `pbrInstanced`,
  their variants, the depth programs and every surface compile from the tokens they had. Compare the `.wgsl` and `.spv`
  files under `obj/…/shaders` with `main`'s after a change to these headers, as for [layered](#layered-materials) ones. A
  function in an accessor's place copies the whole block into a local in every program (measured: `pbr.wgsl` gained a
  40-field constructor).
- **Which record.** A record's index reaches the shader as a vertex input stepped per instance (location 4,
  `MaterialRecordLocation`), not through a buffer: `GpuScene.VisibleRecords` holds each group's record over its slice of
  a view's visible list, `GpuDrivenFeature` uploads it for every view when the groups, the views or the buffer change,
  and the main pass binds it as vertex buffer 1. An instance reads the element its place in the visible list names,
  the indirect record's first instance included. So a record program binds `pbrInstanced`'s seven storage buffers and
  the records, eight a stage, the limit `StorageBufferBudgetTests` holds every embedded program to.
- **Order.** `GpuDrawGroup.MaterialKey` is what ends a run (`BreakBetween`) and a segment (`SameSegment`): the
  material's ID, or one key for every group read from a record. A new condition belongs in both, as before. Variants
  still split draws: the group's program says which variant shades it, not its record.
- <a id="a-programs-own-parameters"></a>**A program's own parameters.** A program declares its block with
  `materialParameterBlock(binding, Type, name)` and its textures with `materialParameterTexture(binding, name)`, and reads
  them through `materialParameters(name)` and `materialTexture(name)`. Bound, the macros are the bindings and their names,
  so the generated parameters type (#556, #570) is what it was and the C# surface does not change. Under the define the
  block is the record's `parameters` (the macro names its type in `materialRecordScope`, which the record's member is
  looked up in ahead of the default, `NoMaterialParameters`) and a texture is the slot of `parameterTextures` its binding
  names, 7 to 22. `MaterialPrograms.OwnParametersOf` decides from the bound program what rides
  (`RecordParameterLayout`): at most one uniform block whose fields end within 208 bytes, and plain 2D textures at
  bindings 7 to 22. Anything else keeps the program's materials on bind groups: a second block, a sampler of its own, a
  texture array or 3D texture, a texture past binding 22, **a storage buffer (the record programs are at eight a stage, so
  a game's has no room)**, or a block whose fields a record lays out at other offsets than the constant buffer does
  (`SameBlock`: an array of scalars, a nested struct; `gainsSurface` is the fixture). A material rides only where a
  parameters type supplies every binding: one that binds an extra entry or a frame target keeps its group. The record
  holds the block's bytes as the material's own uniform buffer does and its textures at their slots; a changed parameter
  is written into the record in place in `UploadParameters`, before the next frame's groups are set up, and a changed
  texture takes a slot while the one it left waits like any freed one
  (`a_changed_parameter_updates_the_record_in_place_before_the_next_frame`). Where the table has no slot left for a
  changed texture the material loses its record (`MaterialResourceCache.RecordsLost`), and the groups form again.
- **Surface shaders.** `Bindless="true"` on a `SlangSurfaceShader` item builds `<name>.bindless` and
  `<name>.<variant>.bindless` from `Surface/surfaceBindless.slang` where the build emits SPIR-V; the file must read the
  material through the accessors and declare bindings of its own with the macros. A surface's `<name>.options` under
  `obj/…/surface` holds what of its item and of the build decides its wrappers, each as `true` or `false`, and is an input
  of their generation, so turning `Bindless` on for a surface already built writes them
  (`tools/slang/test_incremental_shaders.py`). Registration takes them only for a surface without a vertex hook whose own
  bindings ride. `MaterialResourceCache.DrawRecordOf` asks the programs each time the groups form, and
  `ReloadSurfaceShader` has them form again. The hot-reload compiler writes and compiles the record programs as the build
  does (`SlangCompiler.GenerateSurface`, from the manifest's `bindless` flag of each surface), so a surface reloaded
  through it keeps its records (`a_surface_reloaded_through_the_compiler_keeps_its_records_and_draws_its_edit`); one
  replaced without them returns its materials to bind groups.
- **Whole programs.** `MaterialProgramOptions.RecordProgram` is a whole program compiled once more under the define
  (a second `SlangShader` item, `SpirvOnly="true"`, whose file defines `PARADISE_PBR_BINDLESS_MATERIAL` and includes the
  first: `recordProgramFixture.bindless.slang`), with a vertex entry that takes the record's index and a fragment entry
  that selects it (`RecordVertexEntryPoint`, `RecordFragmentEntryPoint`; `vertexMain` and `fragmentMain` unless named). It
  needs the instanced entry and `PreservesMeshBounds`, without which the path does not draw the program. Registration
  checks it on every backend. `ReloadMaterialProgram(id, program)` leaves the program without one, which was compiled from
  the source before the edit; the overload that takes both replaces both, and `MaterialProgramReloader.Watch(id, shader,
  recordShader)` watches both.
- **The report.** `PbrPathReport.Records(PbrRecordReason)` counts the distinct materials of the GPU-driven groups, and
  the groups, by why the main pass binds a group for them: `NoBindlessTables`, `RecordsOff`, `BelowThreshold` (the
  frame's, in that order), then the material's own, `OwnBindings`, `NoRecordProgram`, `TableFull`; `None` is read from
  its record. They come from what decides the draw, `GpuScene.RecordOf` and `DecideRecords` over
  `MaterialResourceCache.DrawRecordOf`, as the groups form: a new rule is a new reason there, never a second check
  beside it, as for [the path's own reasons](#gpu-driven-instances).

<a id="what-records-save-and-cost"></a>What it saves is per call, and what it costs is per fragment. In the benchmark's
scene of 400 materials on 400 meshes (`--materials 400`, 2,000 instances, RX 6900 XT through Mesa's Dozen, whose indirect
calls cost about 0.5 to 0.6 ms each) the main pass goes from 418 calls to 7, depth priming's count draws likewise, the
shadow atlas from 132 to 28, and the frame from 838 ms to 42 ms, the frame of the same scene with one material. With one
material, where there is nothing to save, `Main` is 12 to 14% slower read from records (0.268 to 0.307 ms at 1280x720),
since every texture is reached through the table; with two, the frame is already half (59.5 ms to 31.7 ms).
On a native driver the balance is other. The same scene on the RX 6900 XT's own Vulkan driver (#626, medians of ten
rounds after 1,000 warm-up frames) takes 0.94 ms a frame from records at every count of materials at 1280x720, and from
bind groups 0.94 with 8, 1.08 with 64 and 1.10 with 128; at 3840x2160 1.56 to 1.58 from records, and 1.52, 1.69 and 1.72
from groups. So from 64 materials records win 0.12 to 0.15 ms, and with few they lose 0.04 ms at the larger size, since
`Main` is 2 to 5% slower from records at the smaller and 7 to 11% at the larger. What they save follows the calls and not
the materials: with 400, one a mesh, the groups need 132 shadow calls where 64 need 1,556, and neither way wins. The
[benchmark README](../../src/Rendering/Paradise.Rendering.Pbr.Benchmarks/README.md#many-materials-on-the-gpu-driven-path-604)
has the runs, the commands and the native driver's figures.

### Compute ray tracing and probe GI

`PbrScene.Gi.Enabled` enables runtime probe lighting; `PbrGi.Volume` can override the static-scene
bounds. This uses WebGPU compute, without baking or hardware ray tracing:

- `Paradise.Geometry` builds binned-SAH BVHs, collapsed to eight-wide `BvhNode` records (96 bytes)
  with conservative 8-bit bounds. `Common/bvh.slang` mirrors the layout; CPU traversal is the oracle.
- `TraceScene` merges nodes, triangles and vertices into one buffer per kind, rebasing primitive
  indices on upload. Its per-frame top-level BVH uses opaque `PbrGiMode.Static` instances in leaf
  order and rebuilds only when a frame traces.
- Mesh BVHs build off the frame thread (#540). The first frame that traces, or
  `PbrRenderer.StartTraceGeometry`, queues every mesh on `TraceMeshBuilds` (`ProcessorCount - 1`
  workers), and each upload after it queues its own. Workers touch only a build's own arrays and
  publish it under one lock. `TraceScene.Join`, at the start of `BuildFrame`, is the only place
  results reach the frame thread. It takes finished builds in mesh order, at least one and then
  more until `JoinMillisecondsPerFrame` (1 ms) or `JoinTrianglesPerFrame` triangles are spent,
  appends them to the merged arrays, and uploads only the buffers' new tails. While meshes join,
  the instance hierarchies over them (12,500 instances took 14–33 ms a frame on the frame thread)
  rebuild on a one-worker `TraceBuilds<TraceHierarchyBuild>` over a copy of the frame's instances;
  the last one applied is traced, moved past the meshes' nodes as they grow, until the next
  finishes, so a mesh is traced a frame or two after it joins. Outside the joining, and after a
  release lays the meshes out again, the hierarchies build on the frame thread as before. A mesh
  still building is left out of tracing, but its bounds already count toward `SceneBounds`, so
  the probe volume does not refit as meshes join. Probes relocated and classified against the
  partial scene keep that state once it is whole: offsets that cost `Gi.Trace` 70–90% for good,
  and inactive probes that stay inactive until reset. Which meshes had joined in each frame
  depends on the machine's timing, and each frame's rays are rotated anew, so that state made the
  converged image differ from run to run (#548). So the first frame that traces the whole of the
  GI geometry, after meshes joined over frames, starts the probes over as a new volume does
  (`TraceScene.GiStartOver`, `ProbeGiFeature.StartOver`): every probe back on its grid point and
  awaiting its first trace, the update schedule and the ray rotations from their start. From then
  on the probes see what the load-time path's probes saw from its first frame, frame for frame:
  `GiJoinConvergenceTests` forces several join orders and compares the frame, at the same probe
  age, with the load-time path's, byte for byte. At the same frame number the probes are younger
  by the frames the joining took, so two runs differ by what the load-time path's own frames
  differ by that many frames apart (the ray rotations keep a converged frame changing). Meshes that
  join once the probes have seen the scene whole are streamed geometry: the probes whose rays
  could reach them are reset (`TraceScene.JoinedGiBounds`, grown by the rays' reach and the
  relocation limit), the rest keep their history. Releasing a mesh
  cancels its build, and a result for a released mesh is dropped at the join. A build that
  throws is rethrown at the join, and its mesh is left out. `Dispose` closes the queue without
  waiting: a running build finishes into arrays nobody reads. `PbrRenderer.BuildTraceGeometry()`
  is the load-time path. It builds everything, on the calling thread as well as the workers, then
  joins and uploads, so the next frame traces the whole scene. Tests that compare traced images
  call it first. `Paradise.Rendering.Pbr.CoyoteTest` explores the queue's interleavings.
- `ProbeGiFeature` traces rays, blends ping-ponged octahedral irradiance/distance atlases and
  relocates/classifies probes. Irradiance tiles are 8×8, distance tiles 14×14, each with a one-texel
  wrap border. Hits use current lights/shadows and previous probes for multiple bounces; misses
  use sky ambient. `pbrCore.slang` samples probes inside the volume with Chebyshev visibility.
  `RayTracedAoFeature` provides a simpler visible tracer check.
- A relocated probe must come to rest. The lookup weighs a probe by where it stands in that frame:
  its direction from the surface, and the Chebyshev test against distances stored from where it
  stood before. A probe that moves changes everything shaded from it at once. `probeUpdate.slang`
  steps a probe out of geometry when more than a quarter of its rays hit back faces, nudges it
  `MinFrontDistanceFraction` (5% of the spacing) off a surface nearer than that, and otherwise
  relaxes it toward its grid point, stopping `RelaxFrontDistanceFraction` (10%) short of the nearest
  surface. The two distances must differ: each frame's rotated rays measure the nearest surface
  differently, and with one distance for both, nearly every relocated probe hopped between the
  nudge and the relax in every frame (#563; `relocated_probes_come_to_rest`).
- The trace decides a back face by winding alone, whatever the material's `DoubleSided`. A closed
  mesh wound clockwise seen from outside is drawn by the raster (double-sided is the default) but
  reads as the inside of something to every probe that sees it, which then relocates into it.
- Where the backend has ray queries (`SupportsRayQuery`, the Vulkan backend), `TraceScene` also keeps a
  bottom-level acceleration structure per traced mesh and a top-level one over the visible instances
  (`TraceScene.Hardware.cs`), and RTAO traces the same rays against them (`rtaoRayQuery.slang`, which
  shares `Common/rtaoCore.slang` with `rtao.slang`). Both tracers see the same meshes and instances, and a
  test checks they occlude alike. GI stays on the compute tracer.

Preserve these contracts:

- The C# struct of a uniform block or a structured buffer's element is generated from the shader's, never
  written by hand: `Paradise.Rendering.Pbr` and `Paradise.Rendering.Sdf` set `SlangShaderStructs`, and
  `ShaderStructsGenerator` turns every struct their programs lay out in a buffer into one of the same name
  with `Gpu` appended (`FrameUniforms` gives `FrameUniformsGpu`), fields at the reflected offsets under the
  shader's names. So a field is added, moved or renamed in the shader alone, and is documented there; give
  each lane C# writes a name of its own (`uint slots; uint groups;`) rather than packing a `uint4`. One
  name is one struct: two shaders that lay a name out differently fail the build (`PSS001`).
- A generated struct is `partial` and internal. Declare a part of it to make it public or to add members
  (`UvTransformGpu.From`). A struct the shader cannot describe is written by hand and named in
  `SlangShaderStructsExclude`: `FrameLight`, a union of a light and a shadow view, and `BvhNode`, which
  `Paradise.Geometry` owns.
- When a program loads, `ShaderStruct.VerifyUniform<T>` or `VerifyStorage<T>` (`Paradise.Rendering`) checks
  that a buffer of it holds the generated struct written there. Add the check beside the program's load:
  it catches the wrong struct for a buffer, and a game's program compiled against other headers. A
  hand-written struct is checked field by field with `ShaderMirror` instead.
- Slang retains unused globals from includes. Compute shaders should include `Common/lighting.slang`
  rather than raster `pbrCore.slang`; inspect `obj/…/shaders/<name>.reflection.json` bind groups.
- Layout entries must include compute visibility. Name-based overrides inherit the file default.
  Dawn can report a dropped dispatch asynchronously; verify a compute pass with a changed image.
- Keep barriers in control flow FXC can prove uniform: Dawn's D3D12 backend still compiles through FXC
  wherever DXC is turned off (see *Backends*).
  A loop that holds a barrier, and any loop nested in it, runs a count that is the same for every
  thread and tests a thread's index inside with `if`, not in its condition, `continue` or `break`
  (see `sdfScanShared` in `sdfGridBuild.slang`). FXC rejects anything else (X3663). Dawn reports that
  as a validation error rather than an exception, and the pipeline's dispatches then do nothing:
  every grid scene drew dark on D3D12 until the scan was rewritten. Vulkan and lavapipe accept the
  same WGSL. `SdfComputeProgramTests` builds every SDF compute entry point under an error scope.
- Declare compute dependencies through `AddComputePass`, `GraphBinding.StorageTexture` (write),
  `ImportBuffer` and `GraphBinding.TrackedBuffer(..., write:)`. Private outputs with no readers
  are culled. Reading last frame's atlas needs no writer in the current frame.
- 3D textures: `Texture3D` reflects as `SampledTexture3D` and `[format(...)] WTexture3D` as
  `StorageTexture3D`; write them with `.Store`, as Slang offers no subscript on write-only textures.
  A `TextureDimension.D3` target in `GraphTextureRegistry` has one view, `View`, a
  `TextureViewDimension.D3` view over the whole volume; it has no layer or array views.
- Probes and sky use **E/π**, a cosine-weighted radiance mean. Direct hit lighting follows raster's
  no-1/π convention; sky carries exposure, which must not be applied again on the probe path.
- The depth/normal prepass declares the **whole vertex stream**; reflection derives stride from
  the struct even when the shader reads only position and normal.
- Forward+ `lightCull.slang` stays independent of `lighting.slang`: one thread per froxel tests
  view-space light spheres and writes that froxel's light set. Upload slice boundaries because WGSL
  `pow` and `MathF.Pow` may differ by an ULP and change a boundary froxel's set.
- The sets (#553) share group 1, binding 3 (`froxelLights`, `Common/froxelLights.slang`), the one storage
  buffer the two mask words a froxel took: records first, four words each (two mask words for the set's
  slots below binning's mask limit, `FroxelLightLayout.MaskedSlots` = 64, then the first word and the
  count of a list of its slots from the limit up; record 0 the point and spot lights of no range, which the
  fog shades wherever it is, record 1 + f every light that reaches froxel f), then the lists, 16-bit slots
  two a word, each list on words of its own. A frame of up to 64 lights lists nothing: its sets are the
  masks they were, and `frame.lightSets.lists` (zero) spares every fragment the list's two words. Shaders read
  them through `froxelAt` and `froxelLightCount`/`froxelLight`, never the words.
- Why masks below 64 and not one list (as the first cut of #553 had): on the RX 6900 XT a fragment that
  took each light's slot from a list in the light loop cost `Main` 14% (1280x720) to 21% (3840x2160) on
  Dawn (D3D12) and 1-3% on the Vulkan backend. In the variants timed, D3D12's `Main` was
  slow wherever Radeon GPU Analyzer found more than 128 VGPRs live in the scene program (the masks had 125,
  the list 139), the most that lets four wave64 waves share a SIMD; on Vulkan, a loop choosing between masks
  and a list every light cost up to 3%. The benchmark README's #553 section has every timed variant.
  The scene pass now walks a set as base-and-mask windows: the masks' bits (as before), then the list's
  next slots within 64 of the lowest moved into the mask (`LightSet.nextWindow`), outside the light
  loop, which picks a slot as the masks did. The count is sensitive to where values are computed: the
  fragment's view depth for the froxel lookup is computed under the clustering test (before it, `Main` is
  18% slower), and the slots past the masks that shade without clustering come from `frame.lightSets.everyFirst` and `everyEnd`;
  computed elsewhere, either one took the scene program past 128 live VGPRs again. Check a change to this loop with
  the benchmark's `--scenario lights --passes true` on Dawn (D3D12): small rearrangements move `Main` by 14% and more.
- A froxel's set holds the directional lights too, binned with `ClusterBinning.UnboundedRange` (a
  range past every froxel that stays finite squared, for compilers that assume finite arithmetic), so
  it is the whole set a fragment there shades, what the masks ORed with `frame.lightMasks` gave:
  merging a separate directional list cost `Main` about 5% at 3840x2160 on an Apple M3 Max, and the
  one set costs nothing measurable there.
- Binning is one dispatch. A thread sets its froxel's mask bits for the lights before `cull.firstListed`
  (whose slots are below the mask limit), as the masks were binned. For the rest, which a frame of up
  to 64 lights has none of (a uniform branch skips it all), it counts its froxel's lights, its workgroup
  adds up its words in shared memory and reserves them with one atomic add on a cursor (`listCursor`),
  and the thread fills its own words, in slot order, so no two threads write a word and each list is
  sorted. The first thread writes record 0, which the CPU builds into the pass's uniforms; the CPU
  uploads record 0's list, and starts the cursor past it, only in a frame that lists anything. The
  count tests a squared range 1.0001 times wider than the fill, so arithmetic the compiler contracts
  differently in the two loops can only reserve a slot too many, never find one more to fill. Chosen
  over count, prefix sum, fill (three dispatches and a scratch buffer), which binned about 30% slower on
  an Apple M3 Max (the benchmark README's #553 section); the price is that where a froxel's list lies
  changes from frame to frame, which no reader depends on. Tests lower
  `LightCullingFeature.MaskedSlots` to make lists of a frame's 64 lights.
- No list is cut short: `LightCullingFeature` sizes the buffer between frames from
  `ClusterBinning.SlotBound` of the listed lights, a count of the froxels each one's sphere can reach (the slices its
  depths meet, and in each the tiles its view-space box meets, a tile and a slice more on each side),
  which is never below what binning lists. A test holds it light by light; the shader still stops at
  its reservation and the buffer's end, so a wrong bound cannot write past either. A frame whose bound
  passes what a storage binding holds (`LightCullingFeature.MaxListBytes`, WebGPU's default of 128 MiB;
  256 lights past the masks that each reach every froxel of a 4K frame) is not binned: it shades every live slot, as
  an unsupported projection does, and the first such frame logs a warning.
- The scene pass walks its froxel's set lowest slot first; the fog walks its froxel's set and record
  0's as one sequence (`LightWalk`: the masks joined, then the lists merged), a slot both hold once.
  Without clustering both walk every slot below `sceneLightCount()`, as does the fog outside the grid.
  Ascending order keeps the floating-point sum of the loop over every slot the walk replaced, so the
  image does not change. `frame.lightSets.sun` names the element of the scene's first directional light for the sky's
  reflection: the lowest directional slot, or, where that light is dark, an element past the shadow views.
- How many lights a frame shades is the host's to say: `PbrRenderer.LightBudget`, 256 by default and at
  most `FrameUniformsGpu.MaxSceneLights` (1,024, as far as binning was measured; no table or buffer is
  sized by it). Every feature takes the frame's lights from `PbrContext.Lights` (`FrameLights`), never from
  `scene.Lights` or by a count of its own, so a slot means one light to all of them. Lights past the budget are counted in
  `LastDroppedLights` and logged when a frame first drops any. Per-light tables (binning, the shadow
  plan, the atlas allocator, the shadow view cache, the probes' light tree) start at 64 and double when a
  frame holds more. A frame past 64 lights exercises shader paths a smaller one never runs (lists, and
  without clustering the `EverySlotPosition` slots): test a change to them with more than 64 lights.
- `FrameLights.Select` is also where lights that can add no light are left out (`PbrLight.AddsLight`: color times intensity is
  zero), once a frame, after the features' `PrepareFrame`. Every use of a light multiplies by that product: the scene pass,
  the fog and the probes. Nothing else a light has makes it exactly zero everywhere: a range of zero is unlimited, and a cone of zero
  degrees still lights. Leaving them out there rather than in binning is what spares the budget, the 64 mask slots and the loops over every slot too,
  and keeps the order of the rest, so their sum does not change. Two things follow. A slot is a place among the lit lights and moves
  when a light before it goes dark, so whatever outlives a frame goes by `FrameLights.SceneIndex` (shadow requests, `ShadowView.LightIndex`,
  the view cache, the size memory). And the sky's reflection shows the sun in the first directional light's direction whatever
  its intensity, so a dark one (`FrameLights.DarkSun`) is uploaded past the views, where only `lightSets.sun` names it. How a dark light keeps
  its shadow tiles for a while is in [SHADOWS.md](../../src/Rendering/Paradise.Rendering.Pbr/SHADOWS.md#dark-lights).
- How many shadow views a frame plans is the host's to say as well: `ShadowFeature.ViewBudget`, 384 by default
  and at most `FrameUniformsGpu.MaxShadowViews` (4,096, what the largest atlas holds in the smallest tiles; no
  table or buffer is sized by it). `ShadowAtlasAllocator` spends the frame's limit in admission order, each light
  whole, and counts the lights it leaves out for it (`PastViewLimit`); `ShadowFeature` counts them
  (`LightsWithoutShadow`, `LightsPastViewLimit`) and logs them when a frame first leaves any out. The limit is
  `ShadowFeature.ViewLimit`: the budget, or what `GpuShadowCasters.MaxViews` allows where GPU-driven casters'
  visible lists (one storage binding), indirect records (one dispatch of `resetArguments`) or draws (`MaxDraws` recorded,
  `IRenderer.MaxIndirectCallsPerPass` native calls; #632, #627) hold fewer. Per-view
  tables (`ShadowFeature._redraw`, the view cache's pending, candidate and group tables) start at 64 and double
  when a frame plans more. A new per-view table or buffer follows the frame's views the same way, never the
  budget: `ShadowViewBudgetTests` holds that a budget reserves nothing, changes no frame within it, and that
  warm frames of 1,020 views allocate nothing. The frame's count reaches shaders in `frame.shadowFilter.w`
  (`shadowViewCount()`); see [SHADOWS.md](../../src/Rendering/Paradise.Rendering.Pbr/SHADOWS.md#view-budget-583).
- Decals and fog volumes are binned with the lights (#621). Both are unit cubes under a transform, so
  binning takes each as a view-space box (`CullBox` in `lightCull.slang`, `ClusterBinning.CullBox`: its
  centre, half its bounding box, the radius of its bounding sphere) and tests box and sphere against the
  froxel's bounds, in the dispatch that bins the lights. Each kind has a table of records in `froxelLights`
  after the lights' records, in their format (two mask words below slot 64, a list past it, the lists
  reserved with the lights' in the group's one reservation): `FroxelTables` says where, and
  `LightGridFrameData.Decals` and `.FogVolumes` tell the readers. A frame that has none of a kind holds
  no table of it and runs none of its loops, so a scene without decals or fog volumes bins and reads what
  it did before. The storage buffer budget is why they are here: `pbrInstanced` leaves a game's
  material one buffer, which sets in a buffer of their own would take. They share the binding's limit
  too (`MaxListBytes`), and give way first: a frame whose tables and lists together would pass it bins
  no decals and no fog volumes, whose readers then test every one, and keeps the lights' grid if that
  fits alone; the first such frame logs a warning of its own.
- Those sets only cull. A reader still tests each box it is handed (`applyDecals`, `fogMediumAt`, the
  march's `volumeInterval`), and walks its set lowest slot first, which is a decal's paint order and the
  order a fog's densities were summed in: a box a set leaves out added exactly nothing before, so the
  picture is the one drawn by walking every slot, which is what a reader does without the light grid
  (`everySlot`). `FroxelVolumeTests` compares the two, and the GPU's sets with `ClusterBinning`'s. A
  decal's edge can be hard (`EdgeFade` 0) where a light's range fades to zero, so `CullBox` pads each
  box by the float steps a fragment's froxel (from its pixel) and its test (from its interpolated world
  position) can disagree by. Keep the pad when changing either.
- A marched fog bins its volumes by screen tile, not by froxel (`cull.fogColumns`, record t for tile t,
  `ClusterBinning.BinColumns`): a marched pixel clips its whole ray against each box, before the
  camera's near plane and past its far plane too, and a step's segment crosses several depth slices, so
  what it needs is every box a ray through its tile can cross at any depth. The froxel integration
  samples points and reads the froxel its lights come from; outside the grid's depths it tests every
  volume, as it shades every light. `fog.slang` keeps the clipped intervals of its tile's first 16
  volumes (`KeptIntervals`, every volume a scene held before) and clips the rest again at each step.
- The features pack before any feature sets up: light culling (450) sets up before the decals (560) and
  the fog (710), and sizes the buffer then. `DecalFeature.PrepareFrame` and the fog features' choose and
  pack the frame's volumes and leave their transforms on `PbrContext.Decals` and `.FogVolumes`
  (`FroxelBoxes`), as `ProbeGiFeature.PrepareFrame` leaves `TraceGlobalIllumination`; their `Setup`
  reads where light culling put the sets. A feature that is switched off leaves nothing, so nothing is
  binned for it.
- How many a frame holds is the host's to say, as for lights: `PbrRenderer.DecalBudget` and
  `FogVolumeBudget`, 256 by default and at most `PbrDecals.MaxDecals` and `PbrFogVolume.MaxPerScene`
  (1,024; nothing is sized by them). A frame takes the first valid, enabled decals of the list and the
  first fog volumes; the rest are counted (`LastDroppedDecals`, `LastDroppedFogVolumes`) and logged
  when a frame first drops any, where a frame threw before. Decals are bounded a second way: one
  texture array holds `DecalAtlas.MaxMaterials` (85) materials at WebGPU's default 256 layers, and a
  decal whose material does not fit is counted and reported too. The `decals` and `fogVolumes` buffers
  start at the 32 and 16 they always held and double. `LightCullingFeature.MaskedSlots` lowers the mask
  limit of all three kinds, for tests.
- `decalFrame.settings` carries the count (x), the record of froxel 0's decal set (y, zero where the
  frame binned none) and whether a set may hold a list (z), in lanes that were unused, so no declaration
  of the shader API changed and #621 took no version: it is part of version 5, which no release carried
  before it. A program compiled against version 4 is refused as any other; one compiled against version
  5's headers before #621 still loops to `min(count, 32)` and draws the first 32 decals of a frame that
  has more.
- `applyDecals` is in every scene program, and those are the programs whose live registers decide
  `Main` on D3D12 (above). A change to how it finds or walks its set is measured there with the
  benchmark's `--scenario lights --passes true` and `--scenario decals --passes true`, against its
  parent commit.
- The [record programs](#material-records) are scene programs too, the same headers compiled with
  `PARADISE_PBR_BINDLESS_MATERIAL`, and bind the frame group the instanced program binds: they walk the
  decals of the fragment's froxel with the same code, and the sets cost them no binding, which matters
  there since a record program already binds eight storage buffers a stage.
  `records_draw_the_decals_of_a_froxel_as_bind_groups_do` compares the two paths on the Vulkan backend,
  the only one that has them.
- The probes' light tree (`GiLightHierarchy`, `giLights.slang`) is a preorder array of nodes, first a
  leaf for each light that reaches everywhere, then a BVH of the rest. `probeTrace` shades at the leaves
  its walk reaches, so it sums in the tree's order, not by slot: a hit several lights reach may differ
  from the slot-order sum in its last bits. The nodes lie in `probeUpdates`, after the probes' updates,
  because `probeTrace` has no storage buffer left. Do not move them to a uniform block: FXC, which
  compiles Dawn's D3D12 shaders where DXC does not, had not finished after five minutes on a program indexing a uniform array
  of 2,047 nodes, where 127 took seconds.
- Lights and shadow views are one storage buffer, `frameLights` (group 1, binding 9, `FrameLightGpu`),
  so they cost one storage buffer a stage: the frame's lights first, slot i at element i, then its
  shadow views from element `frame.shadowFilter.z` (the light count) on. An element is seven
  `float4`s (112 B), what a view needs; a light uses six. Shaders read them through `sceneLight(i)`
  and `shadowViewClip`/`shadowViewRect`/`shadowViewData`/`shadowViewDepth(v)` in `lighting.slang`,
  never the words directly. The uniform block keeps only per-frame values. `FrameLightingFeature`
  uploads lights plus views and doubles the buffer between frames; consumers bind
  `FrameLightingData.Lights` with `LightBytes`, which changes only when it grows. WebGPU's default is
  eight storage buffers a stage and `probeTrace` uses all eight, so the trace materials ride in the
  trace vertex buffer after the vertices (`TraceUniforms.materialBase`). `StorageBufferBudgetTests`
  counts every embedded program's storage buffers from its layout; a new one must fit or free a slot.
- `frameLights` costs every program that shades a slot it did not use before #545: `pbr` goes from
  4 to 5, `pbrInstanced` from 6 to 7 a stage. A custom instanced material shares `pbrInstanced`'s
  groups 0, 1 and 3, so it now has room for **one** storage buffer of its own in group 2 within
  the default of eight, where it had two; a game shader that declares two fails pipeline creation
  on a device at the default limit. `the_instanced_scene_program_leaves_a_custom_material_one_storage_buffer`
  holds that line. A surface shader's main program is laid out as `pbrInstanced` is, so it has the same
  room; its depth and motion programs bind at most three storage buffers besides its own, and
  `every_program_a_surface_shader_generates_stays_within_the_default_storage_buffers_a_stage` counts
  each pass's layout.
- Orthographic froxels keep constant tile XY bounds across depth; perspective tiles expand.
  Both use `ViewDepthMapping`: `viewXY = origin(ndc) + depth * slope(ndc)`, with coefficients
  derived once from the validated projection and uploaded as two `float4`s. CPU and GPU binning
  share this geometry without a projection-kind flag or inverse-projection matrix. Off-center
  and jittered cameras are supported; XY mixing and oblique depth terms are rejected.
  Unsupported or infinite depth ranges fall back to all lights. Fog uses the current ray sample's
  slice and falls back outside the grid, retaining directional and unbounded lights; froxel fog
  looks up each cell's sample point by its screen tile and view depth the same way.
- Keep CPU oracles (`ClusterBinning`, `BvhTraversal.ClosestHit`). Test binning against brute-force
  inclusion and ensure lists do not hold every light; the GPU's lists are read back and compared with
  `ClusterBinning.Bin` list for list. Attenuation is zero at/beyond range, so correct binned/unbinned
  frames are bit-identical; pass-matrix pixel goldens check this.

### Signed distance field path

`Paradise.Rendering.Sdf` is a second renderer over the same backend contract, with its own scene
types, targets (`SdfTargets`) and feature switches; it has no dependency on the PBR renderer. See
its [README](../../src/Rendering/Paradise.Rendering.Sdf/README.md) for the scene model and limits.

Preserve these contracts:

- `Common/sdf.slang` and `SdfMath.cs` are twins, and `SdfField` folds shapes exactly as
  `Common/sdfShapes.slang` does over the whole list.
- `Common/sdfShapes.slang` is shipped for game shaders (`sdfFieldDistance`, `sdfFieldSurface`,
  `sdfFieldNormal`, the `SdfShape` struct and its `sdfShapes` binding) and must keep compiling
  without `sdfField.slang`'s frame uniforms, probes or module-scope ray state. Renderer-only code
  goes in `sdfField.slang`. `SdfFieldGpuTests` compares it with `SdfField` per point.
- Both rendering packages ship their shaders under `shaders/` with a `build/` targets file that
  adds the include path and imports the packaged `Slang.targets` once (which imports
  `Slang.Diagnostics.targets`, packed beside it). Whichever imports it sets
  `ParadisePackagedSlang`, so the other still adds its include path; a source override that
  imported `Slang.targets` itself supplies its own. `Slang.targets` imports
  `SlangMaterialParameters.targets` from beside it, so both packages pack that file too.
  `verify_staged_packages.py` compiles a shader that includes both packages' headers, a custom
  program with `MaterialParameters="true"` whose generated type the consumer's C# sets, and a surface
  shader with a binding of its own, whose generated type it sets and loads. `SdfField` packs the bytes the shader reads, so a change to a
  formula, the fold or `SdfShapeGpu` lands in both languages; the GPU parity tests compare them
  per pixel. `sdfApplyFog` and `SdfMath.FogOpacity`, and `sdfGiRayDirection` and
  `SdfGiMath.RayDirection`, are twins in the same way.
- The fold starts from the `1e9` sentinel, and `sdfCombine` tests for it instead of computing
  with it. Writing the blend carefully is not enough: Metal's compiler rearranges it into
  `a + (b − a)·h`, which returns zero for the first shape because `b` vanishes beside `1e9`.
  Keep every other use of the sentinel to comparisons and sums that survive rearranging.
- Only unions may be skipped by their bounding sphere, and only because the polynomial blend
  equals the hard minimum outside its radius. Keep `SdfShapeGpu.Bounds` conservative.
- Each ray selects its shapes once (`sdfSelectCandidates`) and its samples fold only those, in
  list order. A sample at ray parameter t reads surfaces within `pad + slope·t`; any new kind of
  sample must be inside the reach its ray was selected with, as the occlusion samples are inside
  the eye ray's. A hit's normal comes from the fold that blends its material
  (`sceneSurfaceNormal`): each shape's closed-form gradient mixed by the factor that mixes its
  distance (`sdfGradientWeight`), which the polynomial blends' correction term leaves alone.
  `SdfField.Gradient` is its CPU twin; `SdfField.Normal` and `sdfFieldNormal` keep the tetrahedral
  taps for game shaders. Occlusion runs before the lights because each shadow ray
  replaces the selection, and so do a reflection ray and a probe ray: whatever reads the field
  after one of them selects again. A probe lookup reads no field: it weighs visibility by the
  probes' stored distances.
- Field code costs frame time where a uniform switches it off: the reflection and probe code,
  present but never run, slowed the plain frame by a quarter on the measured path, and on Dawn
  over Dozen a scene program that looks probes up ran 20–24% slower per pixel whether or not it
  read one (#470, #472). The scene pass is therefore one body, `Common/sdfSceneMain.slang`,
  compiled by four entry files: plain (`sdfScene`), with `SDF_REFLECTIONS`, with both defines,
  and with `SDF_GBUFFER`. A frame with probes and no reflections runs the last: lit by the sky
  like the plain program, it also writes each surface's ambient weights through occlusion and fog
  and its octahedrally packed normal to `SdfTargets.AmbientIrradiance` and `AmbientSharp`
  (`Rgba16Float`, as attachments 1 and 2). `Sdf.Ambient` (`sdfAmbient.slang`) recovers each hit
  from `SdfTargets.Depth`, reads the two targets, and adds the difference the probes make to the
  sky's ambient light with additive blending. That is exact because the ambient term is linear in
  irradiance and mirror radiance (`sdfAmbientWeights`) and fog is linear in color. Reflections stay
  in the scene pass: on Dawn over Dozen each extra attachment cost the scene pass about 0.3 ms at
  1080p, whatever its format or load op, more than tracing them from the ambient pass saved. Put new
  optional field code behind a define and a program of its own, or a pass of its own, not behind
  a branch, and keep the plain program free of it.
- The probe bindings (`sdfProbes`, `sdfGi`, and `sdfProbeDistances` at 10) exist only in
  programs that define `SDF_PROBES`, so the plain programs keep the frame, shapes and lights; the
  ambient pass adds the scene's depth at binding 4 (`sdfDepthTexture`, read as unfilterable float)
  and the two targets at 5 and 6. `ValidateScene` is told which kind it checks. Without
  `SdfGi.Visibility` no distance pass runs and the passes bind `Textures.Black` at 10.
- Probe visibility follows DDGI (Majercik et al. 2019, #470). The probe trace writes each ray's
  hit distance to a second target (`SdfTargets.ProbeRayDistances`; `SDF_PROBE_RAY_DISTANCE`, in
  the trace's program only, exposes it), and `Sdf.ProbeDistances` (`sdfProbeDistances.slang`)
  folds those into `SdfTargets.ProbeDistances`: per probe a tile of 14x14 octahedral texels
  (`sdfOctEncode`, the G-buffer's normal packing) with a one-texel border, holding the mean
  distance and mean squared distance in probe spacings, capped at 3.5, blended over frames as the
  light is. A ray that hits nothing is stored at the cap, not at its reach: the reach is only
  clamped to one spacing, and a lookup can ask about points up to 3.5 spacings away, which a
  stored reach would hide. `sdfSampleProbes` reads four texels a probe and weighs it by the cubed Chebyshev bound.
  `SdfGiMath.OctEncode`, `OctDecode` and `DistanceBorderSource` are the CPU twins. It replaced a
  field sample halfway to each probe, which cost the ambient pass 0.43 ms at 1080p and the probes
  and reflections program 3.5 ms; it reads no field, so the ambient pass declares no selection.
  Its failure mode is DDGI's: thin walls seen at grazing angles pass a little light (the field
  test passed some too, at walls under a fifth of the spacing).
- Shapes (binding 1) and lights (binding 7, `sdfLights`) are storage buffers that start at 256
  and 8 elements and double when a scene outgrows them. A pass reads `SdfSceneData.ShapeBuffer`,
  `LightBuffer` and their sizes after `Upload`, every frame, since a grown buffer is a new
  handle. A pass binds only what its program's layout declares (`SdfContext.Declared`). Moving
  the lights out of the frame uniforms changed no image and no frame time on Dozen.
- Past `SdfGrid.MinShapes` (1,024) shapes the scene and ambient passes and the probe trace run
  the programs whose entry files define `SDF_GRID` (`sdf*Grid.slang`), chosen per frame by the
  shape count. Their samples fold their cell's list in `sdfGrid` (binding 9) and declare no
  hierarchy; every other program compiles to the WGSL it did before the grid, which the small
  scenes need: the grid's code merely present cost them 25-32% on Dozen and native Vulkan.
  The grid's one invariant: every shape a cell leaves out lies farther than the cell's
  clearance from it, by its bounds plus its ray margin. A sample therefore returns at most that
  clearance; `sdfAdvance` may step further only along the marched ray, to the cell's edge plus
  the clearance. Shadow rays clear `gRayDirection` and step by what their samples answer, since
  the penumbra estimate between samples needs consecutive spheres to meet; with cell-edge steps
  the lit comparison tests failed. Planes join a cell's fold where its shapes blend, in place of
  the band. `a_cell_s_list_is_the_whole_field_within_its_clearance_and_never_more_than_it` checks
  the invariant on the CPU; `the_grid_programs_light_a_scene_as_the_others_do` renders each grid
  program against its twin. `SdfSceneData` skips packing and uploading when the scene's shapes,
  groups and instances are byte for byte unchanged.
- A frame that moves part of a grid scene patches the GPU's grid (`SdfGridGpu`,
  `Shaders/sdfGridBuild.slang`'s `patch*` passes) instead of building it: every list a patch
  writes must be, entry for entry, the list a build makes, so that the frame draws what a build
  would on the same cells. A patch therefore needs the grid it changes, which `SdfGridGpu.TryPatch`
  checks: the same cells, items and kept shapes, buffers that did not grow, no plane or intersection
  moved, and the last build or patch recorded; otherwise the frame builds, and `SdfGridUpdate` says
  why. So that items that walk, or whose blend margins change, keep the cells, a plan that follows
  the last (`SdfGrid.PlanGpu`) keeps the last grid's box while the items' bounds stay inside it, and
  pads a new one by 2% of each axis when they leave it, and keeps the cell width while the items'
  sizes ask for one within 2% of it. A plan that does not follow the last, as a still scene's, fits
  the bounds exactly, as the CPU build does; a moving frame is exact on its cells but not
  byte-identical to a new renderer's. A moved item whose radius changed is patched from its old
  sphere's cells and its new one's. A cell's whole list (before pruning)
  sits in `gridLists` at the place of its pruned list in the grid; a patch keeps its entries that
  did not move, merges in the moved items that reach it now, prunes with `pruneCells`' code, and
  recomputes the cell's blend flag from its entries. The build's passes are dispatched in every
  patch and return at once unless the arena ran out; a new pass that writes the grid must run in
  both, or check the same flag. `a_grid_patched_where_items_moved_is_the_grid_a_new_renderer_builds_on_its_cells`
  compares a patched grid's records, pruned and whole lists, and image with those of a new renderer
  planned on the same cells (`SdfGrid.PlanOnGridOf`), with the arena large and too small, and
  `a_walk_builds_the_grid_where_it_leaves_the_box_and_patches_margins_that_change` does the same
  after a walk out of the box and margins that change. The build stays within eight storage buffers a stage: a patch's
  moved items, stamps and staged entries share `gridScratch`.
- Below `SdfShadowResolution.Full`, the shadow mask (`SdfShadowMaskFeature`) reads the field only
  at surfaces the eye-depth pass found. `Sdf.EyeDepth` (`Common/sdfEyeDepthMain.slang`) writes each
  pixel's hit distance to `SdfTargets.EyeDepth` (R32Float, bound at 18 as `sdfEyeDepth`, a name the
  loader makes unfilterable). `Sdf.ShadowMask` marches each texel's shadows at the surface of the
  pixel `sdfMaskSamplePixel` picks, and the `*Masked` scene programs shade from the eye depth
  without marching. `sdfMaskSamplePixel` and `sdfReadShadowMask`'s weights must agree on which
  pixel a texel holds, or shadow edges shift by a fraction of a texel (measured: twice the changed
  pixels). The mask's scale travels in the frame uniforms' `occlusion.y`, which only those programs
  read. Every field variant has an eye-depth program (and, for the grid ones, a cone twin), a mask
  program, and the four masked scene programs.
- The grid's masked sky and G-buffer programs define `SDF_DEFER_FALLBACK`: a pixel whose surface
  needs a term the mask does not give appends itself (pixel and NDC) to `sdfFallbackPixels`
  (binding 20, its count at 19), shades with 1 for every term it lacks, and writes its slot plus
  one to `SdfTargets.FallbackSlots` (R32Float, the target after the program's others). A full
  list, or a reflection's surface, marches in place as before. `Sdf.SceneFallback` runs the
  `*Fallback` program, the same `sdfScenePixel` compiled as a compute entry with
  `SDF_FALLBACK_PASS`, over the list, writes each result to `SdfTargets.FallbackResults`, then
  empties the list (`fallbackResetMain`). `Sdf.SceneFallbackResolve` copies the results over
  the scene pass's targets where the slots say. The results go through a storage texture of their
  own and a raster pass rather than storage writes to the HDR target, which would need storage
  usage on it in every frame. A fallback shader's loop has no barrier, since WGSL requires barriers
  in uniform control flow and the list's length comes from an atomic. Known host issue: under WSL2,
  Dawn over Mesa's dzn loses the device in a frame that runs the fallback pass, whatever it binds
  (measured with storage writes to the HDR target, a results buffer and this texture), while Dawn
  over lavapipe, as CI runs it, and the Vulkan backend over dzn render it byte-identically; the
  frame is the SDF renderer's first to run a compute pass between two raster passes. `sdfScenePixel` returns `SdfScenePixel`, which has no
  semantics: Slang gives a struct's `SV_Depth` a second `@location(0)` in a compute program's
  WGSL, which Dawn rejects.
- A scene with instances (`SdfScene.Instances`) runs a third variant of each field program,
  `sdf*Instanced.slang`, which defines `SDF_GRID` and `SDF_INSTANCES` and adds the instances
  (binding 11, `SdfInstanceGpu`) and every group's packed shapes (binding 12) to its `*Grid`
  twin's bindings; `SdfSceneData.ProgramVariant` picks 0, 1 or 2 for every feature. Each
  instance's shapes are binned into the grid one by one as `SdfGrid.InstanceEntry`
  (`InstanceBit | instance << 13 | shape`), after every scene shape in fold order, so a cell's run
  of one instance's entries folds in its space and unions hard with the rest. The grid and
  non-instanced programs compile to the WGSL they did before instancing: the instance code merely
  present slowed the grid programs by 6-8%. `SdfField` folds instances with the same skips (each
  group in its instance's space, scaled back, hard union), and is the twin to change with
  `sdfField.slang`'s run fold; `traced_instances_match_the_cpu_field_in_coverage_and_material`
  holds the two together. A run skips a union shape beyond its own blend of the run so far, or
  beyond the fold outside the run by the shape's ray margin (`cull.x`), never by that fold plus
  its blend radius alone: a shape too far to beat the scene can still blend into a later sibling
  that does. Skipping by the run alone cost the crowds 4-9% of their GPU time and moved no pixel
  more than 2 levels against the margin rule.
- Past `SDF_LIST_SHAPES` (64) shapes, `sdfSelectCandidates` walks the bounding hierarchy
  (`SdfHierarchy`, binding 8) instead of the list. It must select exactly what the list would:
  a leaf runs the list's test on its shape's own bounds, an inner sphere holds every shape below
  with its margin, and its test subtracts the radius times `1 + slope`, since distance to the
  ray and the clamped way along it change no faster than the point. Shapes every ray keeps are
  leaves before the tree. `the_walk_selects_exactly_the_shapes_the_list_does` repeats the walk
  on the CPU, and the benchmark's images are byte-identical with and without the hierarchy.
  Below 64 shapes the walk was up to 24% slower on Dozen, so the list stays there.
- A new `SdfShapeKind` needs a distance and a gradient twin (`Common/sdf.slang`, `SdfMath`), a
  conservative bounding radius in `SdfField.Pack`, a never-overestimates test and a place in
  `TestFrame.ParityScene`, which the GPU parity tests fold. Kinds past the plane (5) are not planes:
  `sdfField.slang` tests for the plane as `abs(kind - 5) < 0.5`. `sdfPrimitive` dispatches as a
  balanced tree; appending the round cone and revolved rectangle after the plane in a chain cost
  every scene 1-2% (#475).
- Temporal anti-aliasing (`SdfTemporalFeature`, #474) jitters the frame's camera matrices in
  `PrepareFrame`, before any pass uploads them, so the field programs carry no jitter code; the
  resolve (`sdfTemporal.slang`, the SDF path's own copy of the approach of the PBR `taa.slang`)
  reprojects through the unjittered matrices (`SdfContext.UnjitteredViewProjection`). A per-pixel
  interleaved jitter, which keeps lines under half a pixel through the clamp, was measured and left
  out: it zippers edges in motion. Its state advances only in `EndFrame(submitted)` (#451).
- A pass may declare up to `RenderPassDesc.MaxColorAttachments` (8) color attachments on both
  backends; a pipeline names the formats of attachments 1 and up with
  `CreatePipeline(additionalColorFormats:)`, and every target takes its blend. Mind WebGPU's
  `maxColorAttachmentBytesPerSample` (32 by default): HDR plus two `Rgba32Float` targets exceed it.
- A pass may have four samples a pixel where `IRenderer.SupportsMultisampling`: the WebGPU backends, not Vulkan,
  which refuses a texture, a pipeline or a resolve of more than one. Its attachments are textures of `SampleCount` 4,
  the depth attachment included, its pipelines come from `CreatePipeline(sampleCount: 4)` and, for a depth prepass,
  `CreateDepthOnlyPipeline(sampleCount: 4)`, and
  `PassBuilder.Resolve(slot, target)` (`ColorAttachmentDesc.ResolveView`) averages a color attachment into a
  single-sampled texture of its size and format as the pass ends. The pass is that texture's producer; the samples
  themselves are discarded unless a later pass loads or reads them, so on a tiled GPU they never leave the tile. A
  pass resolves into a texture it writes in no other way, and the graph refuses anything else by name.
  There is no alpha-to-coverage, which would write the alpha it reads: a fragment stage that returns `SV_Coverage`
  picks its samples itself and writes what it likes.
- A probe stores the mean of the radiance around it and three times the mean of radiance times
  direction; a surface reads irradiance over π as `m + ⅔ v·n`. The factors 3 and ⅔ belong
  together and assume ray directions that average to zero with outer products averaging to a
  third of the identity, which `the_ray_set_has_the_moments_the_probe_reconstruction_assumes`
  checks for the Fibonacci set. The trace and the blend must compute the same direction for a
  ray index.
- The probe atlas is two textures written in turn. The blend and the trace bind last frame's by
  view and declare it with `ReadsHistory`; the scene reads this frame's through the graph.
  `ReadsHistory` covers only the atlas read, not the one written, so the blend is `NeverCull`
  with an explicit `StoreOp.Store`: with the scene or composite switched off nothing reads this
  frame's atlas, and the graph would otherwise cull the pass or discard its output while the
  feature still swaps atlases.
  Probe validity is not blended over time, and a changed grid restarts the history, since a
  probe's light belongs to where it stood.
- The composite writes the backbuffer unless a feature requires `FrameRequirements.DisplayColor`;
  then it writes `SdfTargets.DisplayColor` with the linear entry point, and that feature is the
  one that encodes and presents.
- `SdfShapeGpu.Cull.X` is 2.5 times the largest blend radius that can reach the shape: its own,
  or that of a later blending shape whose margin reaches its bounds (`SdfField.Reach`), which
  follows chains of blends; hard shapes pass nothing on, and a blending plane reaches every shape
  before it. It is not a proof: chains of blends can carry a far shape's pull to a surface.
  `shapes_a_ray_stays_a_margin_from_do_not_move_what_it_hits` measures the shift, under a
  thousandth of the radius at 2.5 and a hundredth at 1.25, and
  `hard_shapes_out_of_reach_of_a_later_wide_blend_do_not_move_what_it_hits` does the same for
  wide blends after hard shapes. Intersections are never left out.
- A ray that passes a shape's bounding sphere is tested again against the shape's local box,
  grown by the same reach (`sdfMissesExtent`), so long, thin shapes are not selected by rays
  that pass inside their sphere and far from them. The test runs as a second pass over the
  candidates: folded into the first loop it made the base scene program 15–25% slower on
  Dozen, through code generation rather than the work it adds.
- A union plane takes part in a ray only from where the ray reaches it (`gPlanesFrom`) or beside
  selected shapes with a margin (`gBandFrom`–`gBandUntil`), and `sdfAdvance` stops the march at
  each start. Samples that belong to no march set `gPlanesFrom` to zero first. A ray reaches a
  plane where the plane comes within its full hit threshold, the rule `SdfField.TryRaycast` hits
  by; a narrower band lets a ray that starts inside the threshold, or grazes into it, miss a
  plane that picking hits.
- The selection is a module-scope array written with a dynamic index. That path is verified on
  Dawn over Vulkan, D3D12 (an RX 6900 XT's driver, within 0.2% of pixels of the Vulkan backend) and
  Metal, and on naga over OpenGL.
- Shapes take similarity transforms only. A new primitive must return a true distance, or at
  least never overestimate it: the marcher steps by the value it is given.
- The scene pass writes `SV_Depth` for every pixel, 1 for sky, under `CompareFunction.Always`.
  With `Less` the sky fragments would be rejected against the cleared depth, color included.
- Tests that render carry `[NotInParallel]`: on a software adapter concurrent frames outlast
  `ReadbackColor`'s five-second wait.

### Backends

Two backends implement `IRenderer` and run the same command streams: `WebGpuRenderer` (Dawn, the default, and
the only one on macOS and in browsers) and `VulkanRenderer`, a native Vulkan 1.3 backend (#479). Optional
GPU features are `IRenderer` capabilities that default to false and are false on Dawn; see the
[Vulkan README](../../src/Rendering/Paradise.Rendering.Vulkan/README.md) for the list, the environment
variables (`PARADISE_VULKAN_VALIDATION`, `PARADISE_VULKAN_DEVICE`) and how the backend reproduces WebGPU's
conventions.

Preserve these contracts:

- A renderer path that uses an optional feature checks its capability and keeps the WebGPU path beside
  it: PBR's async light binning (`SupportsAsyncCompute`), ray-query RTAO (`SupportsRayQuery`) and GPU-driven
  count draws (`SupportsMultiDrawIndirectCount`) are the models. Dawn and the browser backend refuse the
  commands that need one.
- GPU-driven count draws compact each *segment* of groups (consecutive groups with the same buffers, material,
  program and winding; groups read from [material records](#material-records) count as one material) in order. Every `IGpuGroupPipelines` must choose its pipeline from those alone, or a
  pass's draw run would split a segment; a new per-group pipeline input belongs in `SameSegment` too.
- The backend needs dynamic rendering, synchronization2 and timeline semaphores: Vulkan 1.3, or 1.2 with the two
  extensions (Dozen under WSL2). Host passes call the `KHR` entry points when
  `VulkanNativeHandles.ApiVersion` is below 1.3; `PARADISE_VULKAN_1_2=1` runs the 1.2 path on any device.
- `ValidationLog` logs the loader's and the layers' errors as errors (event 71), and only validation errors raise
  `VulkanValidationException`. One loader error is a warning (72): a manifest it cannot open whose path is registered
  as a layer's in Windows' registry (`LayerManifests`), such as Steam's overlay: the loader skips it. It reports a
  driver's manifest in the same words, so match no loader error by its text or type alone.
- Shaders compile once to WGSL and SPIR-V with one reflection; an entry point that needs an optional
  feature goes in a file of its own, marked `SpirvOnly="true"` in the project, since a module declares the
  capabilities of all its entry points. Never rely on Slang's SPIR-V instance or vertex index semantics:
  the Vulkan backend patches them to WGSL's.
- `PassBuilder.AsyncCompute()` is a hint for work that reads nothing rendered earlier in the frame; the
  backend joins it back before the first pass that binds what it used.
- Signature and baseline tests run on `TestBackend.CreateHeadlessBaseline`, which turns off the Vulkan
  features Dawn lacks by default, so both backends record the same streams. `PARADISE_RENDER_BACKEND=vulkan`
  runs the PBR and SDF GPU suites on Vulkan; the pixel goldens stay Dawn's, and the parity tests compare
  the two backends on the same device.
- `IRenderer.Adapter` (`GpuAdapterInfo`) names the adapter a backend runs on: backend, name, driver and type, read
  once at device creation. `IsSoftware` goes by the type the backend reports (Dawn's adapter type, Vulkan's physical
  device type: `Cpu` is software, discrete and integrated are not) and by name (WARP, llvmpipe, lavapipe,
  SwiftShader) only where the type is unknown or a virtual GPU. `WebGpuRenderer.DescribeAdapter` does the same for
  a Dawn device a host made itself.
- A GPU test hands every renderer or device it creates to `GpuRequirement.Accept` (`src/Shared`; `TestBackend`
  does it for the suites that use it). It prints the adapter once a process as `GPU adapter: ...`, to the test's
  output, to the process's error stream and to the file `PARADISE_GPU_REPORT` names, which `run-tests.sh` prints
  at the end of the GPU phase. `PARADISE_REQUIRE_GPU` decides what a run accepts (#595):

  | Value | A GPU test without a device | A GPU test on a software adapter |
  |---|---|---|
  | unset, `0`, `false` | skips | runs |
  | `1`, `true` | fails | runs |
  | `hardware` | fails | fails, naming the adapter |

  `hardware` also fails a test whose backend reported neither a type nor a name for its adapter
  (`GpuAdapterInfo.IsIdentified`), which nothing shows to be a GPU. Any other value fails the GPU tests, so a
  misspelt requirement is not read as none. **A verification run on a
  GPU sets `PARADISE_REQUIRE_GPU=hardware`** and quotes the `GPU adapter:` line in its report: on 23 December
  2026 the test machine's GPU was down and a `=1` run on Dawn's D3D12 backend passed on Microsoft Basic Render
  Driver (WARP). CI's Metal lane, run before a release, sets `hardware`; the lavapipe lane sets `1`, lavapipe being what it is meant to
  run on. The benchmarks print each backend's adapter and stop on a software one unless given
  `--software-adapter true`.
- The backend binds Dawn through [Paradise.WebGPU](https://github.com/ParadiseEngine/Paradise.WebGPU), our own binding,
  which `Paradise.WebGPU.Native` brings Dawn for; the two packages have one version, which is Dawn's release. The binding
  maps neither Dawn's toggles nor its pipeline cache descriptor, so `Internal/DawnInterop.cs` declares the requests that
  take them (`DawnAdapter`, `DawnDevice`) and the structs those need. `DawnInteropTests` compares the structs with the
  binding's, so a new Dawn that changes one fails there; the two Dawn-only descriptors have no counterpart to compare
  with, and `DeviceCallbackTests` and `MultiDrawIndirectTests` are what runs them. Once the binding maps them, drop the
  file. Uncaptured errors log as event 61 and a lost device as 62, from Dawn's threads.
- **To update Dawn**, set the new version of both packages in `src/Directory.Packages.props` and run the GPU suites on
  Metal, Vulkan and D3D12. Dawn changes its API without notice; each release's notes list what changed.
- `Internal/Direct3D12DeviceKeeper.cs` makes, before the process's first adapter request on any backend, one Dawn
  instance with a Direct3D 12 adapter and keeps it for the life of the process (Windows only). Since #612 a disposed
  renderer's instance is freed, and in a process that makes renderers on two threads that cost the Direct3D 12
  device: device creation failed with `DXGI_ERROR_DEVICE_REMOVED` in 4 or 5 of every 10 runs of
  `Paradise.Rendering.WebGPU.Test`, two tests at a time, on an RX 6900 XT, in none of 10 with one test at a time and
  in none before, when nothing was freed. With the instance, none of 41 runs. Taken later it does not help (after
  the first renderer's device: 9 of 12 runs lost the device; after a renderer on Dawn's Vulkan backend: 12 of 16),
  so **nothing may ask Dawn for an adapter before `Direct3D12DeviceKeeper.Keep`**: `WebGpuDevice.Create` calls it
  first. Why the order matters is not known; the loss was not reproduced through Dawn's C API alone. It costs a
  renderer on D3D12 nothing, and gives a Windows process that only uses Dawn's Vulkan backend a D3D12 device it does
  not draw with. After Dawn reports a device removed, the instance is released before the next adapter request and
  made again (read, not run: no device was removed on purpose).
- `WebGpuRendererOptions.PipelineCache` (`IWebGpuPipelineCache`, chained as Dawn's
  `DawnCacheDeviceDescriptor`) keeps what Dawn compiled. With FXC, D3D12 takes several seconds for each large
  SDF program, and the SDF renderer builds its programs up front: a cold start takes minutes, and the PBR
  renderer's took about 48 s. It defaults
  to `WebGpuDiskPipelineCache.Default`, a per-user directory; `null` turns it off. `TestBackend` shares one
  in-memory `WebGpuPipelineCache` across a test process.
- The WebGPU backend builds a pipeline when a submitted stream first binds it, through Dawn's asynchronous creation
  (`WebGpuRendererOptions.ParallelPipelineCreation`, on by default, #566). `Create*Pipeline` returns a handle at once
  and queues the pipeline (`Internal/PipelineBuilder.cs`); a stream about to run hands Dawn the pipelines it binds,
  in the order it binds them, at most two at a time, and waits where it first binds one not yet built, so a frame
  draws what it drew before and only when FXC runs changes. Dawn compiles on two worker threads, first come first
  served, and nothing handed to it can be reordered or cancelled; its second thread starts only when a task is posted
  while another waits, so the first three bound pipelines go to it at once. The render thread compiles a third,
  synchronously, when its wait lasts while another bound pipeline waits for a lane. Requests are
  completed in waits on the render thread, as `FrameFences` does: Dawn's device
  is not thread-safe without `implicit_device_synchronization`. A pipeline no stream binds is never built, so a
  feature turned on in play waits for its pipelines then, and disposal waits only for builds a stream started; one
  destroyed while Dawn builds it is dropped when Dawn ends it. A failed asynchronous build is created again
  synchronously where it is bound, so its error reaches the device as before. What Dawn builds asynchronously goes
  through the `IWebGpuPipelineCache` as a synchronous build does, from its worker threads. On the RX 6900 XT with
  the cache off, the PBR benchmark's first frame came in 5.1 s instead of 14.8 s, 10.1 s instead of 15.1 s with every
  feature on, and the image did not change (`Paradise.Rendering.Pbr.Benchmarks/README.md`, #566).
- The browser backend creates every pipeline with `createRenderPipelineAsync` or `createComputePipelineAsync` (#651):
  Chrome builds those in parallel, and the synchronous ones one after another. JavaScript cannot wait, so
  `BrowserRenderer.TrySubmit` runs nothing and answers false while a pipeline the frame binds is being built, and the
  host's next `RenderFrame` tries again: the canvas keeps its last picture meanwhile. That is the dropped frame every
  feature already handles in `EndFrame(submitted)`, so **a pass that runs once must stay due until a frame with it was
  submitted**; clearing its flag while recording loses it (`SdfGridGpu` did). `Submit` and `SubmitOffscreen` cannot
  answer, so they build what is missing synchronously. A host that renders on demand renders until
  `PbrRenderer.LastFrameSubmitted` (`SdfRenderer` has it too); `BrowserRenderer.WaitForFrameDrawnAsync` completes once the
  GPU has finished a frame. A rejected build is created again synchronously, so its error reaches `TakeGpuError` as an
  uncaptured error, as before. A build writes to the entry its slot held when it began, never to the slot.
- On win-x64 Dawn's D3D12 backend compiles with DXC, Microsoft's `Microsoft.Direct3D.DXC`, which
  `Paradise.WebGPU.Native`'s build files put beside `webgpu_dawn.dll` in the output of every project and package consumer;
  `Direct3D12ShaderCompilerTests` checks that a device loads it. `WebGpuRendererOptions.UseDxc = false` picks FXC, whose
  `d3dcompiler_47.dll` Dawn finds, like `vulkan-1.dll`, only because `DawnInstance` adds System32 to its search paths.
  On the RX 6900 XT the `Main` pass took 2–40% less GPU time than with FXC, most for sheen, and a first frame with no
  pipeline cache came in 1.7–2.5 s instead of 6.2–11.9 s (#615, measured on an earlier Dawn).
- `Paradise.WebGPU.Native` has no win-arm64 library, so the WebGPU backend does not run there.
- `WebGpuRendererOptions.SkipShaderOptimizations` (off by default) sets Dawn's `d3d_skip_shader_optimizations`
  device toggle: FXC compiles without optimizing, for development builds and shader hot reload (#557). The same cold
  start took 1.8 s instead of 5.1 s, for 4% more pass time with every feature on (18% in `Rtao.Trace`) and an image
  within 1/255. It changes nothing off D3D12.
- `VulkanRendererOptions.PipelineCacheDirectory` keeps the backend's `VkPipelineCache` between runs, a file
  a device, loaded at creation and saved at dispose by a renderer that built a pipeline. Both caches use
  `Internal/PipelineCacheFiles.cs` in `Paradise.Rendering`: files written beside their name and moved over
  it, with a SHA-256 of the payload and an identity tag (for Vulkan: vendor, device, driver version and
  pipeline cache UUID), so a damaged file or a driver update reads as a miss. Both live under
  `LocalApplicationData/Paradise/PipelineCache` (`dawn`, `vulkan`); `PARADISE_PIPELINE_CACHE` names
  another root, or `off`.
- `IRenderer.PipelineCreations` (`PipelineCreationLog`, #522) reports every native pipeline a backend builds, once:
  kind, the program's `ShaderProgramDesc.Name` and entry points, the time its caller waited for it, and the cache
  outcome. Dawn reports a pipeline when it is built: inside the frame that first bound it, with the time the render
  thread spent on it (creating it, waiting for it or building it), so a frame's pipelines add up to what it waited;
  or, with `ParallelPipelineCreation` off, in the call that built it. Its cache outcome comes from the lookups of the
  `IWebGpuPipelineCache` while it was built (a stage and the pipeline are looked up apart, so `Partial`); for
  pipelines built at the same time it is `Hit` or `Miss` when every lookup among them was one, `Unknown` otherwise.
  Vulkan's from `VK_EXT_pipeline_creation_feedback` (core in 1.3,
  enabled on 1.2 where offered), except ray-tracing pipelines, which report `Unknown`: AMD's Windows driver crashes
  in `vkCreateRayTracingPipelinesKHR` with the feedback chained. A handle that shares a native pipeline of the same content reports nothing. Counting
  allocates nothing; records are kept only while `Recording`. A new path that builds a pipeline reports it, and the
  report never changes when a pipeline is built. `PbrRenderer.StartupPipelines` covers its creation until its first
  submitted frame and `LastFramePipelines` each frame's own (late after start-up, logged at debug level);
  `Paradise.Rendering.Pbr.Benchmarks --scenario traversal` prints them.

### Profiling

Build with `-p:ParadiseProfiling=true` to enable `PARADISE_PROFILING` timestamps, CPU phase laps
and the sample benchmark. API members remain present otherwise but report no timings.
`WebGpuRenderer.PassTimingEnabled` and `ReadPassTimings` use `FrameGraph.LivePassNames`.
`VulkanRenderer` times passes in every build, as Vulkan's timestamps need no optional feature.
`Paradise.Rendering.Pbr.Benchmarks --backend dawn,vulkan` compares the two backends on one scene.

Frames in flight are observed through `IReadbackRenderer` (#526). Each presenting submission gets a frame ID,
counted from 1 (`SubmittedFrames`); `CompletedFrames` is the highest ID the GPU has finished, read without
waiting (Dawn: one `OnSubmittedWorkDone` future per frame, polled with a zero timeout, never timed waits,
which leaked D3D12 events; headless targets only). `TryReadPassTimings(frame)` returns `Pending`, `Read` or
`Missed` without waiting, for the last eight timed frames; `FramePassTimings.Frame` is the frame's GPU time,
never given by Dawn. Vulkan measures it on the graphics queue alone, from the first graphics pass's begin to
the last one's end, and gives it when the frame's async compute work lies between them: the async work
waits for the graphics segment before it and the frame's last segment waits for it, so no compute-queue
timestamp is compared (`VulkanRenderer.FrameSpan`). `HeadlessFramesInFlight` on
either backend's options lets a headless renderer keep up to four frames in flight; it defaults to one, so a
headless frame waits for the one before it as it always did. The benchmarks' `--mode continuous` uses all of
this, through `src/Rendering/Benchmarking`, which `Paradise.Rendering.Test` tests without a GPU.

Run `src/Paradise.Rendering.Sample` in the sibling
[ParadiseSamples](https://github.com/ParadiseEngine/ParadiseSamples) repository with `--gi-demo --bench`; `--pbr --bench` reports nothing. On Apple GPUs, overlapping
passes inflate per-pass wall times: trust the idle-to-idle GPU frame total and compare feature
toggles (`--no-gi`, `--rtao`, `--no-bloom`, `--gi-rays`, `--gi-max-probes`, `--gi-probes-per-frame`,
`--lights`). Workgroup ray staging, any-hit traversal and half-resolution AO helped; nearest-first
child sorting cost more than it saved. Verify optimization images as well as frame totals.

Historical measurements (2026-09-07): `LightCull.Bin` scaled linearly on an Apple M-series
at 1280×960, measuring 0.039, 0.093,
0.312 and 1.229 ms at 64, 256, 1024 and 4096 lights. Two-level culling and per-tile workgroups
were no faster; raising the tile-list capacity from 256 to 2048 also had no effect. Measure
this pass on the current scene and hardware before restructuring it; these timings are a baseline,
not a current performance guarantee.
