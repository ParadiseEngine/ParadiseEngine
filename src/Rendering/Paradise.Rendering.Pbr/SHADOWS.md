# Shadows

`ShadowFeature` renders directional cascades, point-light cube faces, and spot-light views into
one bounded `Depth32Float` atlas in `Shadow.Atlas`. The scene and probe GI shade from the same
matrices, tile rectangles, depth ranges, and Poisson PCSS implementation. The array binding stays
compatible with custom material layouts; the physical atlas has one layer. Fog uses the same
atlas rectangles, cascade selection and fade, with unbiased hardware-PCF sampling at volume
points. Contact-shadow sampling lives in the shared raster shading header.

```csharp
var shadows = renderer.Pipeline.Find<ShadowFeature>()!;
shadows.AtlasSize = 4096;
shadows.MapSize = 1024;
shadows.CascadeCount = 4;
shadows.CascadeSplitLambda = 0.65f;
shadows.MaxDistance = 100f;
shadows.CascadeBlend = 0.1f;
shadows.BlurTexels = 16f;
shadows.ShareAtlas = false;
shadows.ViewBudget = 384;

scene.Lights.Add(new PbrLight
{
    Type = PbrLightType.Point,
    Position = new Vector3(0, 3, 0),
    Range = 12,
    Intensity = 10,
    CastsShadows = true,
    SoftShadows = true,
    ShadowSourceRadius = 0.15f,
    ShadowResolution = 512,
    ShadowPriority = 10,
});
scene.ContactShadows = new PbrContactShadows
{
    Enabled = true,
    Length = 0.5f,
    Thickness = 0.05f,
    Steps = 16,
};
```

## Directional cascades

One to four slices use practical PSSM splits: `lambda = 0` gives uniform camera-depth spacing,
`lambda = 1` logarithmic spacing. The default is four slices at 0.65. Each camera-frustum slice
fits a quantized bounding sphere projected into a square, snapped to the light's texel grid.
Growing the scene does not reduce its XY texel density. Light-space depth still covers all
opaque caster bounds, including casters outside the camera slice. Perspective, orthographic,
and infinite-far perspective cameras are authored in the engine's right-handed, zero-to-one depth
convention; the camera draws them reversed (see the rendering guide), while shadow maps keep it.

`CascadeBlend` reserves an overlapping interval at each boundary and blends visibility through
it. The final cascade fades to unshadowed at `MaxDistance`. The old `DirectionalRadius` property
is a compatibility alias for half `MaxDistance`; nonpositive values use the camera far distance.
`MapSize` is the requested tile size, including its two guard texels.

## Atlas allocation

`AtlasSize` rounds up to a power of two in 512..8192. The default 4096 atlas consumes 64 MiB of
depth storage, independent of light count. Lights are admitted in descending `ShadowPriority`,
then requested resolution, then scene order. All views of one light are allocated atomically:
four directional cascades or six cube faces cannot be partially admitted. Budget pressure halves
all its tiles down to 128, then leaves the light unshadowed if it still cannot fit.

That lets the first lights fill the atlas at full resolution while the rest go without. `ShareAtlas` chooses the
other way for point and spot lights of one priority: they are lowered together, all under the highest ceiling at
which every one of them fits, and only when they do not fit at 128 are the last ones dropped.

| `ShareAtlas` | When the lights do not all fit | Suits |
| --- | --- | --- |
| `false` (default) | the first keep their resolution, the last cast no shadow | a few lights that matter; give those a higher `ShadowPriority` |
| `true` | all cast shadows, coarser near the camera | many lights of equal weight |

Priorities work with both: a higher one takes what it asks for before the lower ones divide what is left. A sun
never shares, so its cascades stay as sharp. `LightsWithoutShadow` counts the lights left out, by the atlas or by
the [view budget](#view-budget-583). While sharing, a
light that comes or goes can move the ceiling, which changes the resolution of every light at it and
redraws their kept views once.

What sharing costs is the views it adds, when they are drawn. In the benchmark's 12,500-instance field with 63
shadowed point lights on an RX 6900 XT, 8 had a shadow in turn and all 63 sharing. While nothing moved
`Shadow.Atlas` took the same time; with every view redrawn it went from 0.92 to 1.44 ms on Dawn (D3D12) and
the CPU's recording from 6.5 to 15.2 ms. GPU-driven casters redraw every view they reach every frame, so there
the cost is paid always.

Local lights may author `ShadowResolution`. Zero selects a power-of-two resolution from light
range relative to camera distance, capped by `MapSize`. Identical requests keep their tile
rectangles; removed lights release them on the next frame. New higher-priority allocations can
relocate existing tiles. `ShadowFeature.Views` exposes the most recent allocations and matrices.
Identity follows scene light indices; reordering the scene can cause repacking.

Every tile has a cleared one-texel border. Rasterization uses its inset viewport, and every raw
blocker-search or comparison tap clamps to that viewport's texel centers. This prevents hardware
bilinear comparisons from sampling neighboring lights. Casters' instances and draws are staged in pages
(`InstancePages`, `DrawRingPages`) that grow with what the frame draws and are kept; no page passes the
128 MiB a storage binding holds by WebGPU's default. They are not sized for every caster in every view: that
passed the limit at 70 views of the benchmark's 12,500 instances, and Dawn refused the frame (#583).

On the CPU path each view tests every caster's bounds against its frustum (`CasterCullingEnabled`):
a rigid caster's uploaded bounds, a skinned one's box of its pose this frame (#541). Dynamic casters,
unknown bounds and skinned poses nothing bounds are drawn into every view. A point light's six faces
are the exception: they lie inside the cube of half-size
the light's range around it, so the light's first face lists the casters whose world box reaches
that cube, and its faces test only those. In the benchmark's 12,500-instance field with four
shadowed point lights this cut graph compile from 28 ms to 6 ms (#506 item 4). Casters left off the
list count in `CulledDrawCount` for every face, as casters each face rejects do.

`scene.Visibility.MinShadowTexels` (0, off, by default) also leaves out of a view a caster inside it whose projected
diameter is below that many of the view's own texels (#646): each cascade, spot light and face for itself, whatever the
camera decides, with `scene.Lod.Hysteresis` around the minimum and `PbrInstance.CullWhenSmall` to exempt a caster.
`SmallDrawCount` counts them on the CPU path. A view remembers what it decided of each caster by its light and face
(`ShadowSizeMemory`; GPU-driven casters in a bit a slot and view), so views and casters that change places keep their memory.
It saves the atlas little and costs each view's cull a little more; in the benchmark's field it was no gain with many
local views ([the figures](../Paradise.Rendering.Pbr.Benchmarks/README.md#levels-by-error-and-culling-by-size-646)). Measure before turning it on.

## View budget (#583)

`ShadowFeature.ViewBudget` is the most views a frame plans: 384 by default, 64 point lights' faces, and at most
4,096 (`FrameUniformsGpu.MaxShadowViews`). It is a limit, not a reservation: every table and buffer follows the
views frames plan, and a frame within the budget is planned as it would be under any other.

```csharp
shadows.ViewBudget = 1024;
```

- **Past the budget.** Views are given out in the admission order above, each light whole: a light whose views would
  pass the budget casts no shadow, and a later one that needs fewer may still fit. So it is the least important
  lights that go without, not the last in the scene. The frame draws either way.
- **What is left out is counted and logged.** `LightsWithoutShadow` counts every light that casts shadows and got no
  view, `LightsPastViewLimit` those of them the view limit left out (the others found no room in the atlas), and
  `ViewLimit` is the limit the frame had. The first frame that leaves any out logs a warning (event 102) with all
  three and what to raise; it logs again only after a frame that left none out.
- **The maximum** is what the largest atlas holds in the smallest tiles, 64 x 64 tiles of 128 in 8192, so no frame
  could place more. Nothing is sized by it.
- **The atlas comes first at the default settings.** In its turn each light takes the resolution it asks for, so a
  4096 atlas with `MapSize` 1024 is full long before 384 views. `ShareAtlas` is what lets a scene reach the budget.
  The tiles an atlas holds, all at 128:

  | `AtlasSize` | Tiles of 128 | Beside a sun's four cascades of 1024 | Depth storage |
  | ---: | ---: | ---: | ---: |
  | 2048 | 256 | 0 | 16 MiB |
  | 4096 | 1,024 | 768, 128 point lights | 64 MiB |
  | 8192 | 4,096 | 3,840, 640 point lights | 256 MiB |

- **What a view costs is its drawing.** A view that keeps its tile ([below](#kept-local-views-523)) costs the CPU
  under a microsecond and the GPU nothing; a view that is drawn costs the CPU its casters' culling and
  recording, and the GPU its tile (on an RX 6900 XT `Shadow.Atlas` stays at the sun's 0.8 ms however many views are
  kept, and takes 8 to 9 ms to draw 3,844; the benchmark README has the rows). CPU time of a whole frame of the
  benchmark's 12,500-instance field under one sun,
  on an Apple M3 Max, with a backend that records and draws nothing (so without a backend's own encoding and
  without any GPU time; medians of three runs of 150 frames, the machine shared with other builds):

  | Shadowed point lights | Views | Every local view kept | 500 instances moving | Every view drawn |
  | ---: | ---: | ---: | ---: | ---: |
  | 0 | 4 | 4.5 ms | 4.9 ms | |
  | 63 | 382 | 4.7 ms | 10.7 ms | 11.9 ms |
  | 127 | 766 | 4.8 ms | 16.0 ms | 19.1 ms |
  | 340 | 2,044 | 4.9 ms | 30.1 ms | 38.8 ms |
  | 640 | 3,844 | 5.2 ms | 48.9 ms | 64.3 ms |

  So the budget bounds the frames that draw their views: a scene whose casters move, a churn, `ForceRedraw`, and
  GPU-driven casters, which draw every view they reach every frame. That is why the default stays at 384: there a
  frame that draws every view already spends 7 ms of CPU on them in this scene, and a host that raises the budget
  chooses that cost knowingly. Most of it looks to be a point light's, not a view's (the figures fit; it was not
  profiled): the first face a light draws lists the casters near it by testing every caster of the frame (above),
  about 0.1 ms a light at 12,500 casters. That would be why 500 moving instances, which reach a face of most
  lights, cost nearly what drawing every view does.
- **At 384 views and fewer nothing changed:** the same plan, the same shaders byte for byte, and the same CPU time
  (4.28 against 4.27 ms kept, 12.2 against 11.6 ms drawn, `main` against this change, medians of five alternating
  runs).
- **A frame's first plan** places every tile: 7 ms for 682 point lights in an 8192 atlas on that machine, once.
  After it the same lights keep their tiles and a plan takes 0.04 ms.

GPU-driven casters meet limits of their own before the budget, and the frame's `ViewLimit` is the lowest of all. They
list what each view keeps in one buffer with room for every instance at every level in every view,
which must fit a storage binding of 128 MiB: 894 views of 12,500 instances with three levels, 223 views of 50,000.
And they reset one indirect record per view and group in a single dispatch, which holds 4,194,240 of them: 2,097
views of 2,000 groups. The third is what one pass may draw, below. A frame that asks for more views has as many as fit,
the least important lights go without a shadow, and the warning names the cause.

### The draws of GPU-driven casters (#632, #627)

Each view records an indirect draw for every group, or a multi-draw for every run of groups that share their buffers,
and does so every frame, since a view GPU-driven casters reach is never kept. 382 views of the benchmark's 600 groups
are 229,582 draws. What they cost is the native calls they become:

- **A shadow view's records lie by the buffers they bind**, not in the main pass's order, whose materials would end a run:
  one program draws every caster (`GpuScene.ShadowOrder`). The benchmark's 27 runs a view are 4. Material records (#604)
  change neither the runs nor the views.
- **Dawn on Direct3D 12 joins consecutive indirect draws** into one `ExecuteIndirect`, but only where no command comes
  between them. The renderer therefore pools rigid geometry there without multi-draw too
  (`IRenderer.MergesIndirectDraws`), so a run binds its buffers once. AMD's driver spends time in every
  `ExecuteIndirect` that grows with the calls recorded before it: 229,582 of them took 18 to 28 seconds to submit on
  an RX 6900 XT, and the 1,528 they are now take 0.06 to 0.1.
- **A pass holds 524,288 draws at most** (`GpuShadowCasters.MaxDraws`), a multi-draw counting once: 873 views of 600
  groups, 45 of 11,449. Each costs the CPU a fraction of a microsecond whether or not it draws anything, and 4 million
  ended in an `OutOfMemoryException`.
- **And as many native calls as the backend allows** (`IRenderer.MaxIndirectCallsPerPass`): 16,384 on Dawn's Direct3D
  12, for that driver's time, and 65,536 multi-draws elsewhere on Dawn. Dawn validates a pass's multi-draws into one
  storage binding, 28 bytes a record at most with each multi-draw's aligned to 256, and loses the device where they
  pass its `maxStorageBufferBindingSize`, 128 MiB by default. That was some 175,000 multi-draws of 24 records. The
  Vulkan backend has no such limit.

So a scene of thousands of meshes under many shadowed lights reaches a limit, and loses its least important shadows,
where it lost the device: the benchmark's 4,000 meshes under 60 shadowed point lights have 268 of 364 views with
multi-draw and 40 without. **Levels of detail count here too**: every level is a group of its own a primitive, and the
visible lists have room for every instance at every level, so the limits fall as levels are added, drawn or not. The
views those 4,000 meshes get, 12,500 instances under a sun and 63 shadowed point lights that ask for 382 (RX 6900 XT, #646):

| Levels a mesh | Groups | Dawn (D3D12), multi-draw | Vulkan, multi-draw | Either, without |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 3,817 | 340 | 382 | 136 |
| 3 | 11,449 | 268 | 364 | 40 |
| 6 | 22,897 | 178 | 178 | 22 |

With 200 meshes all 382 fit at six levels too. A scene of thousands of meshes under many shadowed lights therefore
wants few generated levels a mesh. Multi-draw is still the faster on Dawn's Direct3D 12 (27 against 82 ms of `Submit` at 382
views), and on by default.

## Kept local views (#523)

A spot light's view and each face of a point light's cube keep their atlas tile from the frame they
were last drawn until something that can change it does. A kept view is decided before any caster is
listed, culled or recorded for it, so it costs neither CPU recording nor GPU drawing. A sun's cascades
move with the camera and are drawn every frame.

- **What each view keeps.** A slot per light index and face remembers the tile and the view-projection
  it was last drawn with, and whether GPU-driven casters reached it then.
- **What is compared, once a frame (#533).** Each view that only its casters can decide becomes a
  candidate. The frame's shadow casters are compared with those of the last submitted frame as they are
  listed: by position while instance and primitive match, then by identity. Only a caster that moved,
  appeared or left gets a world box, the one it had and the one it has. Each box is tested against the
  candidates it can reach, light by light, and the walk stops once every candidate is reached. A
  candidate is kept only when the walk went through every change. A frame with no candidate tests no
  box.
- **Churn.** When a compared frame finds at least an eighth of its casters moved and keeps no more than
  an eighth of its candidates, comparing costs more than it saves. The frames after it look at a
  sample of 32 casters, compare nothing and draw every local view, as `ForceRedraw` does. A frame whose
  sample did not change since the last one, or the first one 2, 4, 8, 16 or 32 frames on, takes every
  caster again and still draws every view. The frame after it compares in full and keeps views, or
  churns again. A churn that stops costs one more frame of redraws; one that eases is found after at
  most 32 sampled frames.
- **What redraws a view.** Each redrawn view counts once in `ShadowFeature.CacheStatistics`, under the
  first of these causes:
  - **Unkept:** it has no tile to keep. That is its first frame, a light newly admitted or given back
    its shadow, a frame that drew it but was not submitted, the atlas recreated, the feature switched
    on, another `MinShadowTexels` (or `Lod.Hysteresis` while it is set), or `InvalidateKeptViews()`.
  - **Tile:** its tile moved or changed size, through an atlas repack or a new resolution.
  - **Light:** its projection changed: the light moved or turned, or its cone or range changed.
  - **GpuDriven:** GPU-driven casters reach it now, or did when it was last drawn. The CPU cannot see
    their levels of detail change, so such views are drawn every frame.
  - **Churn:** the frame is churning (above), so its casters were not compared.
  - **Deforming:** a caster without a trustworthy box is in the frame, or left it. Skinned and dynamic
    primitives, unknown bounds and non-affine models count here. Such a caster may reach any view, so
    every local view is drawn. A skinned caster's posed box culls it from views each frame, but the
    cache does not yet compare poses between frames, so it still redraws them.
  - **Casters:** a changed caster's box meets its frustum. A change of mesh, level of detail or material arrives as
    another `PbrPrimitive` and counts as one caster leaving and another appearing. While small casters are left out, a change of
    `CullWhenSmall` counts too. A masked caster under parallax
     counts as changed in a frame whose camera moved: it is cut out by what the camera sees of its height map.
- **What the feature cannot see.** A mesh's vertices or a material's textures written in place, behind
  `PbrPrimitive` and the material cache, change nothing it compares. Call
  `ShadowFeature.InvalidateKeptViews()` after such a write. Material ids are never reused, and
  `UpdateExtraEntry` changes only bindings the shadow pass does not read.
- **Clearing a redrawn tile.** While any view is kept, the atlas pass loads the atlas instead of clearing
  it. Before each redrawn view it draws one triangle over the tile, with the depth compare `Always` and
  a viewport depth range of [1, 1]. That writes exactly the 1.0 a clear would, guard texels included,
  on Dawn and on the Vulkan backend alike. A frame that keeps nothing clears the atlas as before.
- **Dropped frames (#439).** A view counts as drawn only once its frame is submitted with the atlas pass
  recorded. Each submitted frame's casters become the baseline; a submitted frame that looked at a
  sample alone leaves none, so the next frame keeps nothing.

### Dark lights

A light of zero intensity or color is left out of the frame (`FrameLights`), and so asks for no shadow view. But one that was lit
keeps its place in the atlas for 240 frames (`ShadowFeature.HeldFrames`, four seconds at 60 a second), so that a flicker or a
blink costs no more than a light that stays on:

- **Its tiles are held.** They are compared with the frame's changed casters as kept views are, and never drawn. When the light
  comes back, a view no changed caster reached is kept; the others are drawn once. `CacheStatistics.HeldViews` counts
  them. While any is held the atlas pass loads the atlas. Tiles GPU-driven casters reach are not held: they
  are drawn every frame anyway.
- **The other lights keep theirs.** In an atlas with no room to spare, a place given up at once would raise the others'
  resolution and take it back a frame later, a redraw of all of them each time.
- **Its views remember which casters were too small** (`MinShadowTexels`) on the CPU path. GPU-driven casters start over.

Until then it
counts toward the atlas and the [view budget](#view-budget-583) as if it were lit, so where either is full a light switched on in its stead
may go without, as when dark lights kept their places for good. Were its views given away meanwhile, its return would take them back from the
light that got them. Dark for longer, it gives its place up; the lights that gain by it are redrawn once, and the light is when it returns. A light that was
never lit holds nothing, with one exception: places go by the light's index, since a host may replace its light objects every frame, so where a light is
removed from the list a dark one that moves into its index holds its place for the same 240 frames. `ShadowView.LightIndex`, the atlas, the kept views and the size memory all go by the
light's index in `scene.Lights`, which another light going dark does not move, unlike its slot in the shaders.

`ShadowFeature.ForceRedraw` draws every view every frame, as before: it is the reference. With it the
atlas holds the same depth, texel for texel, and the frame is the same image. `ShadowCacheTests`
compares both, after every frame, over a still room and every cause above, and also with fog and probe
GI, which read the atlas. `ShadowViewCacheTests` checks that the per-frame comparison allocates
nothing once warm.

## Filtering and contact shadows

`SoftShadows` enables 16 rotated Poisson blocker-search taps followed by 16 comparison taps.
Blocker depths are linearized before averaging. Receiver/blocker separation and emitter radius
set the filter radius, so near-contact shadows harden and separated receivers soften.
`ShadowSourceRadius` is metres for local lights; `ShadowAngularDiameter` is degrees for a
sun (default 0.53). `BlurTexels` limits both search and filtering to 0.5..32 texels. Normal-offset
bias uses each view's actual texel size, and receiver-plane depth correction applies per tap.
The hard path uses one hardware comparison sample. Wide penumbrae are intentionally bounded by
the configured search radius; 16 taps can show spatial noise without temporal accumulation.

Contact shadows march a short world-space ray toward each shadow-casting light through the
visible opaque prepass. They affect direct light only, respect `ShadowStrength`, and fade at the
screen edges and ray-length limit. They cannot see hidden or off-screen blockers. `Thickness`
sets the depth tolerance, so overly large values can falsely occlude separated surfaces; length
and step count trade reach against missed thin blockers. They complement shadow maps and can
also run with shadow maps switched off.

Both `scene.ContactShadows.Enabled` and the `rendering.contactShadows` engine switch must allow
the effect. Disabling `rendering.depthNormalPrepass` retracts contact shadows in the same frame.
The `rendering.shadows` switch controls only the atlas. No persistent contact texture or history
is retained across switches or resizes.

## Validation

`ShadowMathTests` covers practical splits, orthographic/perspective/infinite-far containment,
sub-texel stabilization, allocation pressure, atomic rejection, priority, reuse, and atlas resize.
`ShadowViewBudgetTests` covers the view budget: what it leaves out and logs, that it reserves nothing and
changes no frame within it, that warm frames of 1,020 views allocate nothing, and, on a GPU, frames of 390 and
1,020 views on the CPU path and GPU-driven, where a light whose views lie past 384 draws its shadow as it does
alone.
`GpuShadowCallTests` covers the order of GPU-driven casters' records, the draws of a run reaching a merging backend
with nothing between them, and the lights a pass's limit on calls leaves out.
`ShadowRenderingTests` uses the real WebGPU backend for cascade shadow images at multiple camera
depths, byte-identical atlas relocation/isolation, atlas resize and downscaling, directional/point/spot
emitter-size response, blocker-distance contact hardening,
and contact-shadow feature/prepass retraction. `ShadowLayerTests` keeps nonzero light indices
honest; frame-layout tests validate every new field against Slang reflection.

Capture the GPU comparison images with:

```bash
PARADISE_SHADOW_ARTIFACTS=/tmp/paradise-shadow-review \
  dotnet run --project src/Rendering/Paradise.Rendering.Pbr.Test -f net11.0 -- --treenode-filter '/*/*/Shadow*/*'
```

The full PBR suite also exercises skinned casters, probe GI shading, custom shader bindings, and
the 24-case pass/pixel matrix. The atlas pass, cascade draw count, and filtered shadow pictures
intentionally replace the earlier per-layer baseline.

The lights and shadow views live in one storage buffer, `frameLights` (group 1, binding 9), not in
the frame uniform block, which is 464 bytes: the frame's lights first, scene light slot i at
element i (`sceneLight(i)`), then its shadow views from element `frame.shadowFilter.z` on
(`shadowViewClip(v, p)`, `shadowViewRect(v)`, `shadowViewData(v)`, `shadowViewDepth(v)`, with
v = `light.spotAngles.z` + face as before). The buffer holds the frame's lights plus its views and
grows between frames. Custom game shaders that include the engine lighting headers must be recompiled
with this version, and must read `sceneLight(i)` where they read `frame.sceneLights[i]` and the
accessors where they read `frame.sceneLightShadowMatrices[v]`, `frame.shadowViewRects[v]`,
`frame.shadowViewData[v]` and `frame.shadowViewDepth[v]`; the reflection validator
rejects stale layouts. The buffer is a storage buffer more in `pbr` and `pbrInstanced`, which
leaves a custom instanced material room for one storage buffer of its own, not two, within
WebGPU's default of eight a stage (see `docs/development/rendering.md`).

Which lights shade a fragment comes from the Forward+ light sets (#553), in the binding the froxel
masks had (group 1, binding 3, `froxelLights`), so no program's storage buffers grow: every light that
reaches a froxel, directional ones included, its slots below 64 as two mask words and the rest as a list of
16-bit slots in ascending order, read through `froxelAt(pixel, viewDepth)`, `froxelLightCount(f)` and
`froxelLight(f, n)` (`Shaders/Common/froxelLights.slang`). The scene pass walks its froxel's set lowest slot
first, so it sums in the order the masks' bits gave, and finds the sun (the scene's first directional light) in
`frame.lightSets.sun`. A
custom shader that calls `shadePbrCore` is unaffected; one that read `clusterMasks` or `frame.lightMasks`
itself built with shader API 4's deprecation warnings and no longer compiles against shader API 5, which
removed those shims: it reads through those accessors (`Shaders/SHADER_API.md`).

A frame's shadow views are counted in `frame.shadowFilter.w`, read through `shadowViewCount()`. The shader constant
`MaxShadowViews` is 4,096, the most a [budget](#view-budget-583) can be, where it was the 384 a frame was held to.
