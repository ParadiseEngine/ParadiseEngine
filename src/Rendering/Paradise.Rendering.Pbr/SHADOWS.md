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
never shares, so its cascades stay as sharp. `LightsWithoutShadow` counts the lights left out. While sharing, a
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
bilinear comparisons from sampling neighboring lights. A frame has at most 384 views, which 64 point
lights take; they are given out in the admission order above, each light whole, so past that it is the
least important lights that go without a shadow, not the last in the scene. Casters' instances and draws are staged in pages
(`InstancePages`, `DrawRingPages`) that grow with what the frame draws and are kept; no page passes the
128 MiB a storage binding holds by WebGPU's default. They are not sized for every caster in every view: that
passed the limit at 70 views of the benchmark's 12,500 instances, and Dawn refused the frame (#583).

GPU-driven casters list what each view keeps in one buffer with room for every instance at every level in
every view. Where that would pass 128 MiB (about 220 views of 50,000 instances with three levels), the frame has
fewer views than 384, and the least important lights go without a shadow.

On the CPU path each view tests every caster's bounds against its frustum (`CasterCullingEnabled`):
a rigid caster's uploaded bounds, a skinned one's box of its pose this frame (#541). Dynamic casters,
unknown bounds and skinned poses nothing bounds are drawn into every view. A point light's six faces
are the exception: they lie inside the cube of half-size
the light's range around it, so the light's first face lists the casters whose world box reaches
that cube, and its faces test only those. In the benchmark's 12,500-instance field with four
shadowed point lights this cut graph compile from 28 ms to 6 ms (#506 item 4). Casters left off the
list count in `CulledDrawCount` for every face, as casters each face rejects do.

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
    on, or `InvalidateKeptViews()`.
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
    another `PbrPrimitive` and counts as one caster leaving and another appearing. A masked caster under parallax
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
first, so it sums in the order the masks' bits gave, and finds the sun (the lowest directional slot) in
`frame.lightSets.sun`. A
custom shader that calls `shadePbrCore` is unaffected; one that read `clusterMasks` or `frame.lightMasks`
itself built with shader API 4's deprecation warnings and no longer compiles against shader API 5, which
removed those shims: it reads through those accessors (`Shaders/SHADER_API.md`).
