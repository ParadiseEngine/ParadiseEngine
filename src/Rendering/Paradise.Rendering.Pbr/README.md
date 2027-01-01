# PBR visibility

Camera frustum culling runs by default. GPU occlusion is opt-in per scene:

```csharp
scene.Visibility.FrustumEnabled = true;
scene.Visibility.OcclusionEnabled = true;
```

The engine switches `rendering.frustumCulling` and `rendering.occlusionCulling` must also
be enabled. Both default to enabled; the scene's occlusion setting defaults to false.
Switch changes take effect at the next frame, including removal of previously computed
visibility. The features are available through `renderer.Pipeline.Find<T>()`.

Frustum culling tests the local bounds, transformed to clip space, against the six WebGPU
clip planes: a plane rejects the box when its corner farthest inside is still outside, found from
the transformed center and half-edges without transforming each corner (#506 item 9). It skips camera and normal/depth prepass draws, keeping the full scene for
shadow maps and probe/ray-traced lighting. Transparent draws retain their original
back-to-front sorting and all draws retain their uniform-ring slots.

GPU occlusion uses the current camera and transforms each frame. A dedicated depth pass
renders solid stock rigid materials, then compute reduces depth to conservative 8×8
farthest-depth tiles (the minimum, under reversed Z). A second compute pass tests expanded
projected bounds and writes the 20-byte `DrawIndexedIndirectCommand` arguments consumed by the opaque pass. Hidden draws get zero
instances without a CPU readback. Moving objects and camera cuts therefore need no history
invalidation or delayed visibility recovery. The graph tracks depth, tile and argument
buffer dependencies; the visibility passes disappear when their scene consumer disappears.

Unknown bounds, mutable vertex streams and custom vertex programs stay visible. Skinned geometry
is tested by the box of its pose this frame, from the box of each joint's vertices under the
instance's palette (#541); a pose nothing bounds stays visible. Bounds crossing the eye or near
plane also bypass occlusion. Skinned geometry still never contributes occluder depth. Alpha cutouts,
transparent/transmissive surfaces, custom shaders and deformed geometry never contribute
occluder depth. Fully covered tiles are required: background pixels, silhouettes and holes
can reduce culling efficiency but cannot hide geometry through an uncovered pixel.

The extra depth pass and tile tests have a cost. Enable occlusion for scenes where avoiding
hidden material shading justifies that cost; it is not a claim of lower GPU time for every
scene. A single opaque draw keeps one indirect command per original draw. Opaque instance
batches stay batched when the device grants `IndirectFirstInstance`
(`IRenderer.SupportsIndirectFirstInstance`; the native and browser backends request it when the
adapter offers it): `Instancing.CompactCulled`, a compute pass after the cull, lists each
batch's surviving draw slots in a culled visible list from the batch's first draw slot on and
counts them into one indexed-indirect record per batch, whose first instance is that slot. The
depth-priming and main passes then draw each batch with one indirect command, so turning
occlusion on no longer costs instancing. Without the feature WebGPU would draw nothing for a
non-zero first instance, so batches fall back to one indirect command per original draw.
`OcclusionCullingFeature.IndirectBuffer` and `DrawCount` expose the per-draw arguments for tools;
`FrustumCullingFeature.CulledDrawCount` reports CPU rejections, `SmallDrawCount` those [by size](#culling-by-size).

`Visibility` contains the CPU references. `VisibilityTests` tests homogeneous clipping,
conservative fallbacks, actual GPU argument changes, current-frame disocclusion, partial
edge tiles after resize, feature transitions, and byte-identical output with culling disabled,
including eight jittered TAA frames with moving geometry, fog and directional shadows; for
batches, that each batch's count and compacted instances match the per-draw results.
The indirect command is implemented by the native WebGPU and browser backends.

### Levels of detail

`PbrMesh.Lods` lists coarser levels, finest first, each with its own primitives and the
projected size below which it replaces the finer level:

```csharp
var mesh = new PbrMesh(fine)
{
    Lods = [new PbrMeshLod(medium, ScreenSize: 0.25f), new PbrMeshLod(coarse, 0.08f), new PbrMeshLod([], 0.01f)],
};
```

The projected size is the diameter of level 0's bounds over the view height. Frame extraction
selects a level per instance on the CPU, scaled by `scene.Lod.Bias` and `PbrInstance.LodBias`;
an empty level culls the instance. An instance changes level only once its size is past a
threshold by `scene.Lod.Hysteresis` (default 10%), remembering its level by instance identity.
The instance stays the same object across levels, so motion vectors and TAA history continue
through a switch. Shadow casters select their own level with the size further scaled by
`scene.Lod.ShadowBias` (default 0.5); where it differs from the camera's, shadow maps draw only
the shadow level and camera passes only theirs. `scene.Lod.ForcedLevel` pins every instance to
one level for debugging. Probe GI traces level 0 or `GiMesh`; ray-traced AO traces the level
the camera draws. Instances the GPU-driven path draws select their levels on the GPU, in
`GpuDriven.Cull`, by the same rules with the hysteresis state kept per store slot; `LodSelection`
is the CPU reference `GpuLodTests` compares that selection with, frame by frame. Ray-traced AO
traces level 0 of those instances.

#### Levels chosen by their error

A level can say how wrong it looks instead of when to use it (#646):

```csharp
var mesh = new PbrMesh(fine)
{
    Lods = [PbrMeshLod.ByError(medium, geometricError: 0.004f), PbrMeshLod.ByError(coarse, 0.02f)],
};
scene.Lod.MaxErrorPixels = 1f;   // the default
```

`PbrMeshLod.GeometricError` is the largest distance of the level's surface from **level 0's**, in the mesh's own units,
before the instance's transform: a simplifier's error made absolute, and not the error against the level before. The
instance draws the coarsest level whose error covers at most `MaxErrorPixels` pixels, so the choice follows distance,
scale, field of view and render height, and a scope or a 4K target brings the detail back.

- The error is projected at the nearest depth of level 0's bounding sphere, so no part of a large mesh passes the pixels
  allowed. An instance whose sphere reaches the camera's plane draws level 0. The projection is of a length across the view; one
  toward the edge of a wide view covers a little more.
- `Bias`, `LodBias` and `ShadowBias` multiply the projected error as they do a projected size, `Hysteresis` is the band
  around `MaxErrorPixels`, and `ForcedLevel` pins the level. With the default `ShadowBias` of 0.5 a shadow caster's error
  may be twice the pixels.
- Errors are finite, not negative and do not decrease from level to level, and every level of a mesh has one or none
  does; `RenderFrame` throws an `ArgumentException` otherwise. A level with an error has no use for its `ScreenSize`.
- The error is of positions alone. A level whose normals or texture coordinates moved shades differently at any error.

### Culling by size

```csharp
scene.Visibility.MinScreenPixels = 1f;   // the camera; 0, the default, leaves out nothing
scene.Visibility.MinShadowTexels = 0f;   // each shadow view, in its own texels
marker.CullWhenSmall = false;            // PbrInstance: this one stays at any distance
```

A view leaves out an instance whose projected diameter, that of level 0's bounding sphere, is below the minimum (#646).
Both are off by default, because the image changes: an instance half a pixel wide does cover a sample now and then.
Each view decides for itself: what the camera leaves out still casts its shadow, and the reverse. Every camera pass
follows the camera's decision. Motion history goes on for an instance left out, so it returns with valid motion; probe
GI and ray-traced AO are not affected.

- An instance goes, or returns, only once its diameter is past the minimum by `scene.Lod.Hysteresis`, from what that
  view last decided of it. The first time a view decides, the minimum itself does.
- Without bounds to trust nothing is left out: dynamic geometry, unknown bounds, and for the camera programs that may move
  vertices beyond the bounds. A skinned instance is measured by the box of its pose.
- The CPU path and the GPU-driven path decide alike; `SizeCulling` is the CPU reference and `SizeCullingTests` compares
  the two instance by instance. The `rendering.frustumCulling` switch turns the camera's off with the frustum's.
- `LastPathReport.Culled[view, reason]` counts the draws the CPU path left out, by kind of view (`PbrCullView`) and
  reason (`PbrCullReason`). What the GPU decides, for GPU-driven instances and by occlusion, `PbrRenderer.TryReadGpuCulled`
  reads back for tools; set `GpuDrivenFeature.CountCulled` first.

The benchmark README has [what both cost and save](../Paradise.Rendering.Pbr.Benchmarks/README.md#levels-by-error-and-culling-by-size-646).

### GPU-driven instances

```csharp
scene.Visibility.GpuDriven = true;
```

Eligible opaque instances then leave the CPU draw lists: `GpuDrivenFeature` keeps each in a slot of
a persistent GPU instance store, keyed by the instance, and uploads a slot only when its transform,
flags or LOD bias change. A compute pass, `GpuDriven.Cull`, lists every instance inside the
camera's frustum in the groups of its level, one group per primitive and winding, and
`Shadow.CullGpu` does the same for each shadow view, cascades included, in place of
`ShadowFeature`'s CPU caster test. Each pass draws a group with one indexed-indirect call.
With `scene.Visibility.OcclusionEnabled` the path culls in two phases instead of running the
occluder depth pass: depth priming draws what was visible last frame, `GpuDriven.DepthPyramid`
builds a hierarchical depth pyramid from it, and `GpuDriven.CullOcclusion` adds what the pyramid
shows visible and the first phase did not draw, in a late priming pass and the main pass. A
disocclusion therefore draws in the same frame, and `GpuOcclusionTests` checks the phases, the
pyramid and each slot's decision against a CPU reference, and the image against unculled frames.
`OcclusionCullingFeature` stays off in such a frame, so instances left on the CPU path (skinned,
dynamic, blended, alpha-tested) are frustum-culled but not occlusion-culled; they still prime depth
as occluders (#466).

Where the backend can multi-draw (`IRenderer.SupportsMultiDrawIndirect`), each run of groups that
share a pipeline, a material and buffers is one `MultiDrawIndexedIndirect` call. That needs every
draw of the run to read the same buffers, so such a renderer uploads rigid, static primitives into
shared pages (`PbrPrimitive.VertexByteOffset` and `IndexByteOffset` say where). Dawn offers the
feature only behind its `allow_unsafe_apis` toggle, which the renderer sets by default and a host can leave off:

```csharp
var renderer = WebGpuRenderer.Create(surface, new WebGpuRendererOptions { AllowUnsafeApis = false });
```

Metal never offers multi-draw; without it each group draws with its own
indirect call and the image is the same. Dawn on Direct3D 12 joins such calls itself where nothing comes between them
(`IRenderer.MergesIndirectDraws`), so there the renderer shares pages without multi-draw as well. An instance is eligible
when every level of its mesh is rigid, static, bounded and drawn by an opaque, non-cutout program
that supports instancing; skinned, dynamic, blended and alpha-tested instances keep the CPU path in
the same frame. The path needs instancing and `IRenderer.SupportsIndirectFirstInstance`, and the
`rendering.gpuDriven` switch (on by default); without them the frame stays on the CPU path, which
remains the default. `GpuDrivenTests` compares its frames, visible lists and uploads with the CPU path.

Where the backend has bindless tables (`IRenderer.SupportsBindless`: the Vulkan backend), the main pass can read
each of these instances' materials from a record in one table instead of binding a group for it (#604), so a
multi-draw spans materials: a scene of 400 materials draws in the calls of one. The image is the same either way.
`scene.Visibility.MaterialRecords` is `PbrMaterialRecords.Automatic` by default, `On` or `Off`: reading a record costs
every fragment a little (2 to 11% of `Main` in the benchmark's scene on a native driver, more the larger the frame) and
saves calls where materials share meshes, so automatic reads records only where the GPU-driven groups hold at least
`scene.Visibility.MaterialRecordThreshold` distinct materials with a record. Its default, 64, is the lowest count tried
where the frame was clearly faster from records on a native driver. Where calls are dear, as through a translation layer
such as Mesa's Dozen, set it to 2.

A material has a record when its program has a record program (the built-in program; a surface shader built with
`Bindless="true"`; a whole program registered with `MaterialProgramOptions.RecordProgram`), a record can hold the
program's own bindings (one uniform block of at most 208 bytes and 2D textures at bindings 7 to 22, declared with
`materialParameterBlock` and `materialParameterTexture` and set through the generated parameters type), and the table
has room, up to `PbrRenderer.MaxMaterialRecords` (4,096) at once. The others keep their bind groups in the same frame,
and `PbrRenderer.LastPathReport.Records(reason)` says how many for which reason: `RecordsOff`, `BelowThreshold`,
`OwnBindings`, `NoRecordProgram`, `TableFull`, or `NoBindlessTables` on another backend. See
[material records](../../../docs/development/rendering.md#material-records) and
[the shader API](Shaders/SHADER_API.md#a-programs-own-parameters-in-a-record).

### What stays off the path

`PbrRenderer.LastPathReport` says, for the last frame, what the GPU-driven path left to the CPU path and
why, and what each geometry pass drew on each path (#524). Read it between frames; it allocates nothing.

```csharp
pbr.RenderFrame(scene);
var report = pbr.LastPathReport;
var characters = report.Content(PbrPathReason.Skinned);       // instances, primitives, triangles
var shadowCalls = report.Draws(PbrGeometryPass.Shadows, PbrDrawPath.CpuPerDraw).Calls;
var mainRuns = report.Runs(PbrGeometryPass.Main);              // runs, and the material, pipeline and buffer breaks between them
```

- **Content by reason.** Extraction gives every instance one `PbrPathReason`, the first that applies in
  the enum's order: no primitives; the frame's (path off, no indirect first instance, instancing off);
  shadows-only; more levels than the path holds; then the earliest of any primitive of any level:
  skinned, dynamic geometry, missing bounds, a program that may move vertices beyond the bounds,
  blended, cutout, a program without an instanced entry. The reasons come from the predicates
  extraction decides by (`DrawVisibility.UnreliableBounds` and the material cache's), so the report cannot
  disagree with what the path takes. Skinned is a reason for the GPU-driven path only: the CPU path culls
  skinned draws by the box of their pose each frame. Triangles are those of the level the
  camera draws; for GPU-driven instances, whose level the GPU selects, of level 0.
- **Draws by pass and path.** The main pass, depth priming, the depth-normal prepass, the shadow atlas,
  motion vectors and CPU-path occlusion's occluder depth, each split into GPU-driven, CPU instanced (more
  than one instance a call) and CPU per draw. They are counted from the frame's recorded commands on the
  first read after the frame, so a host that never reads the report does not pay for them, and the count
  follows whatever a pass records. Instances and triangles cover direct calls only: an indirect call's
  instance count is the GPU's.
- **Runs.** `GpuDrivenFrameData.DrawGroups` counts each run it forms per pass and view, and what ended
  it, by the test that ends it: a pipeline change (program or facing), else a material change (main pass
  only), else a buffer change. Where geometry is pooled, with multi-draw or on a backend that merges
  indirect draws, that is a page boundary; elsewhere nearly every group is a buffer break of its own.

### Depth priming

`scene.Visibility.DepthPrimingEnabled` (default true) draws the opaque bucket's depth in a
depth-only pass, `Main.DepthPrime`, before the main pass shades anything. On an immediate-mode
GPU every opaque layer a pixel's draws cover is otherwise shaded until the nearest one is drawn;
primed, a fragment behind the nearest opaque surface fails the depth test before its fragment
shader runs. Stock materials, and custom programs that declare `OpaqueCoverage`, prime through
the stock transform (`Shaders/Common/depthPrime.slang`); displaced or discarding programs are
left to their own draws. A surface shader without a vertex hook primes as a stock material does,
and an opaque one with a hook through its own transform. The primed depth sits slightly behind the surface, so the shading
draws' own `Greater` test still decides each pixel, equal-depth ties included, and the image is
the one an unprimed frame draws. The cost is a second vertex pass and its draw encoding over the
opaque occluders; a scene with almost no overdraw can turn it off.

## Render scale

`scene.Upscaling.Scale = PbrUpscaling.Quality` draws the scene at 1/1.5 of the output's width and height and rebuilds the output from several frames before
exposure and the post effects, in the place of TAA; `PbrUpscalingFilter.PlainStretch` stretches each frame by itself. [Render scale](RENDER_SCALE.md) has the scales, when it saves time and what looks bad, which pass and which length uses which size, and what a game
with features or shaders of its own has to know.

## Surface shaders

A game writes a material as one Slang file and the build generates every pass's program from it:

```slang
#include "Common/surfaceShader.slang"

[[vk::binding(7, 2)]] Texture2D<float4> burnMask;   // the surface's own bindings: group 2, from 7 up

void surface(SurfaceInput input, inout PbrSurface s)  // s arrives as the stock surface
{
    float burn = burnMask.Sample(baseColorSampler, input.texcoord).r;
    s.emissive += float3(4, 1, 0) * burn;
    s.baseColor.a *= 1 - burn;                       // opacity: a Mask material is cut out by it
}

void displace(inout SurfaceVertex v)                 // optional; object space, every pass
{
    v.position.y += sin(v.time + v.position.x) * 0.05;
}
```

```xml
<ItemGroup>
  <SlangSurfaceShader Include="Shaders/Surfaces/*.slang" />
</ItemGroup>
```

```csharp
var programId = renderer.RegisterSurfaceShader(BurnParameters.LoadSurfaceShader());
var burn = new BurnParameters { BurnMask = MaterialTexture.Of(maskTexture, in maskDesc) };
var material = renderer.Materials.AddMaterial(desc, textures, programId, burn);
```

A surface with bindings of its own gets a generated parameters type, `<Name>Parameters`, as a
`MaterialParameters="true"` program does (see [typed material parameters](../../../docs/development/runtime-render-assets.md#typed-material-parameters));
its `LoadSurfaceShader()` loads the surface's programs, and every pass binds what it sets. A surface
without any gets none and loads with `PbrSurfaceShader.Load(assembly, "Shaders.<Name>")`.
Its materials draw single, instanced, skinned and on the GPU-driven path, with no entry point or
instancing code. A surface without `displace` leaves the depth, shadow and motion passes to the stock
programs (an alpha-masked material is cut out there by the surface's opacity); one with it is placed by
it in every pass and is not culled by its mesh's bounds. `PbrMaterialDesc.AlphaMode` still decides
whether a material is opaque, cut out or blended. File names share the shader resources' namespace
with the project's other `SlangShader` items. See
[surface shaders](../../../docs/development/rendering.md#surface-shaders) for the contract.
`RegisterMaterialProgram` still takes a whole program, with today's rules.

## The glTF material extensions

A material that sets `PbrMaterialDesc.Specular`, `Ior`, `Clearcoat`, `Sheen`, `Anisotropy` or `Iridescence` (glTF's
`KHR_materials_specular` and so on) is shaded with them, for lights, the sky, the probes and screen-space reflections:

```csharp
var paint = renderer.Materials.AddMaterial(new PbrMaterialDesc
{
    BaseColorFactor = new Vector4(0.6f, 0.02f, 0.02f, 1), RoughnessFactor = 0.5f,
    Clearcoat = new PbrClearcoat { Factor = 1, RoughnessFactor = 0.05f },
});
```

It draws through the *layered* variant of its program, on every device: the shading costs time even in a material that
uses none of it, so the base programs do not contain it. A surface shader can set the same values, on any material;
one whose file names them needs nothing more:

```slang
void surface(SurfaceInput input, inout PbrSurface s)
{
    s.clearcoat = 1;                                 // arrives as the material's factor, times its texture if it draws extended
    s.clearcoatRoughness = lerp(0.05, 0.4, dirt(input.texcoord));
}
```

A whole material program shades with them if it defines `PARADISE_PBR_LAYERED_MATERIAL` before it includes the headers.
An anisotropic mesh needs tangents. Where a glTF mesh has none and its material has a normal map, a clear coat normal
map or anisotropy, the importer computes them (MikkTSpace). Where it cannot, for want of normals or texture
coordinates, it leaves them out (zero) for an anisotropic material without a normal map, and such a mesh draws
isotropic; any other mesh without tangents gets +X, along which its highlights would stretch. The contract is in
[layered materials](../../../docs/development/rendering.md#layered-materials).

`PbrMaterialDesc.DiffuseTransmission` (`KHR_materials_diffuse_transmission`) is for thin surfaces that let diffuse light
through, such as leaves and paper: `Factor` of the diffuse light that falls on one side leaves the other, tinted by
`ColorFactor`, and the rest is reflected.

```csharp
var leaf = renderer.Materials.AddMaterial(new PbrMaterialDesc
{
    BaseColorFactor = new Vector4(0.2f, 0.5f, 0.1f, 1), AlphaMode = PbrAlphaMode.Mask,
    DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.6f, ColorFactor = new Vector3(0.6f, 0.9f, 0.2f) },
}, new PbrMaterialTextures { BaseColor = leafColor });
```

A light behind the leaf lights its front, and the light's shadow is read on the light's side, so the leaf is shadowed by
what stands between it and the light and not by itself. Only the stock programs shade it, through *translucent* variants
that no other material draws through; a surface shader's or a whole program's material draws without it, and the renderer
logs so. On the GPU-driven path it is not read from a material record: it keeps its bind group there and ends a
multi-draw. See [translucent materials](../../../docs/development/rendering.md#translucent-materials).

## Extended materials

A material with a texture of one of glTF's material extensions (`PbrMaterialTextures.Clearcoat` and on), or with
`Detail`, `Height` or `Triplanar` data, draws through a variant of its program that binds them:

```csharp
if (!renderer.SupportsExtendedMaterials()) { /* the device binds too few textures: factors only */ }
var lacquer = renderer.Materials.AddMaterial(
    new PbrMaterialDesc { Clearcoat = new PbrClearcoat { Factor = 1 } },
    new PbrMaterialTextures { Clearcoat = coat, ClearcoatNormal = ripple });
```

The variant needs 25 sampled textures a shader stage and a device may allow only 16, where the material draws from its
factors and the renderer logs so once. The stock programs have three, and a material draws through the one that shades no more
than it uses: a detail map costs no clear coat, and a clear coat's texture no sheen. The stock shading draws the features ([material
features](../../../docs/development/rendering.md#material-features)) and applies the extensions' textures over their factors, before a
surface shader runs, which can read all of them under `PARADISE_PBR_EXTENDED_MATERIAL` ([shader API](Shaders/SHADER_API.md#the-extended-material)). The engine keeps group-2
bindings from 32 up, so a program's own are 7 to 31. See
[extended materials](../../../docs/development/rendering.md#extended-materials) for the contract.

## Resource lifetime

Upload and release resources on the render thread between `RenderFrame` calls. Remove all raster
and GI users first, then submit or discard any recorded command streams that reference them.
Backend destruction invalidates handles immediately without blocking for the GPU; WebGPU preserves
already-submitted work until it completes. Offscreen-only hosts do not need to present a frame
to retire resources.

The renderer accepts geometry spans and `PbrMaterialDesc` / `PbrMaterialTextures`, not source
containers or texture files. Runtime loaders open cooked meshes, skeletons, clips and material
documents, resolve and decode texture dependencies, and retain the resulting primitive and material IDs for unloading. glTF/GLB
parsing remains in import/build tooling; there is no renderer-level source scene upload API.
See [runtime asset migration](../../../docs/development/runtime-render-assets.md) for cooked mesh
upload, texture inputs and downstream migration guidance.

- `renderer.ReleasePrimitive(primitive)` releases uploaded vertex/index buffers and trace geometry.
  Copies made with `with`, including material variants, share the same geometry ownership; they do
  not acquire another lease. Release once after the final user retires. Repeated release returns
  false, and geometry belonging to another renderer is rejected. Materials have a separate lifetime.
- `renderer.Materials.ReleaseMaterial(id)` releases the material uniform buffer and bind group,
  and releases each uploaded texture after its final material user retires. Extra binding resources
  remain caller-owned; release their materials before destroying those buffers, textures or views.
  Default textures and the shared sampler remain cache-owned. Unknown or released IDs return false.
  A material made from generated `MaterialParameters` owns their uniform buffers and releases them
  too; the parameters are then free for another material. The textures they name stay caller-owned.
- `renderer.ReleaseMaterialProgram(id)` releases a custom program's or a surface shader's
  pipelines, every pass's. Release its materials first; a live material prevents program release. Program zero
  is built in and cannot be released. Unknown or released custom IDs return false.
- `renderer.ReloadMaterialProgram(id, program)` replaces a custom program's shaders under its ID,
  between frames, and destroys only that program's pipelines; its materials and their bind groups
  stay. The replacement must keep the group-2 layout the materials were built with, or it is
  refused and the old program keeps drawing. A surface shader is refused here: its passes' programs
  are replaced together, by the next call.
- `renderer.ReloadSurfaceShader(id, surface)` replaces a surface shader's programs and every
  pass's pipelines under its ID, on the same terms, and redraws the shadow views kept from earlier
  frames. An edit that adds or removes `displace` is refused, naming the surface: whether a surface
  displaces decided how every pass draws, culls and caches its materials when they were made, so
  that edit needs a restart.
- `renderer.ReloadEngineProgram("Shaders.shadow", program)` replaces one of the engine's own
  programs; every feature that built pipelines from it builds them again. The replacement keeps the
  program's interface (entry points, bindings, vertex inputs, buffer fields), or it is refused,
  naming what changed. Shader hot reload (`Paradise.Rendering.ShaderReload`) calls all three.

Material and custom-program IDs are not reused. Hosts own sharing and retention of primitives,
material IDs and program IDs; copying a descriptor does not extend its lifetime. Renderer disposal
releases resources still owned by it. Native and browser backends share shader modules and binding
layouts while their owning handles remain live, and drop cache references after the last owner
releases them.

Browser lifetime checks run without a GPU using `dotnet test --project
src/Rendering/Paradise.Rendering.Browser.Test/Paradise.Rendering.Browser.Test.csproj` and
`node --test src/Rendering/Paradise.Rendering.Browser.Test/ResourceLifetime.test.mjs` from the repository root.
The Node tests exercise the shipped JavaScript shim with a mock WebGPU device; the Linux CI lane
runs them. One `BrowserRenderer` is live per page: dispose it before creating another.

In a browser, pipelines build in parallel while frames that bind them are held: `RenderFrame` leaves the
canvas as it was and `renderer.LastFrameSubmitted` is false. A render loop needs nothing more; a host that
renders on demand renders again until it is true. `await backend.WaitForFrameDrawnAsync()` completes when
the picture is on the canvas, for a loading screen to go. An effect creates its pipelines in the first
frame it runs; `renderer.WarmUp(PbrFeatures.Bloom.Id)` creates them ahead of turning it on in play.

## Game shaders and the shader API

A game's material shaders include `Common/pbrCore.slang` from the include path this package's
`build/Paradise.Rendering.Pbr.targets` adds, and register through `RegisterMaterialProgram`. The names
they may rely on are versioned: [SHADER_API.md](Shaders/SHADER_API.md), packed as
`shaders/SHADER_API.md`, lists them with a changelog, and `PARADISE_PBR_SHADER_API`
(`Common/shaderApi.slang`) is the version a shader can test with `#if`. A compiled program records the
version it was built against (`ShaderProgramDesc.ShaderApis`), and registration refuses another version,
or none, before its layout checks, naming both versions: rebuild the shader against the package the game
runs with. A name a version replaced stays as a deprecated shim for that version, so the shader still
builds and draws, with an MSBuild warning (`SLANG31200`) at each use that names the replacement.
Shader API 5 adds accessors that read a material however its program was compiled, from its bind group or
from its record, and shader API 6 macros that declare a program's own block and textures both ways: a surface
shader or a whole program written with them can be drawn from records, its own parameters included.

## Typed material parameters

A custom program's own bindings (group 2, from binding 7) can be set through a type the build
generates from the shader's reflection, instead of a hand-written struct and buffer. Mark the
shader, and include `Common/materialParameters.slang` for `[Range]` and `[Default]`:

```xml
<SlangShader Include="Shaders/lava.slang" MaterialParameters="true" />
```

```csharp
var program = pbr.RegisterMaterialProgram(LavaParameters.LoadProgram());
var lava = new LavaParameters { Tint = new Vector3(1, 0.3f, 0.1f), Flow = 0.4f, Noise = MaterialTexture.Of(noise, in noiseDesc) };
var id = pbr.Materials.AddMaterial(desc, textures, program, lava);
lava.Flow = 0.8f; // reaches the GPU before the next frame, allocating nothing
```

See [runtime render assets](../../../docs/development/runtime-render-assets.md#typed-material-parameters)
for what is generated, what is checked and what is refused.

The same type sets a program's parameters where the GPU-driven path draws its materials from
[records](../../../docs/development/rendering.md#a-programs-own-parameters): declare the block and the textures with
`materialParameterBlock` and `materialParameterTexture` instead of their bindings
([the shader API](Shaders/SHADER_API.md#a-programs-own-parameters-in-a-record)), and a change still reaches the GPU
before the next frame, in the record as in the material's own buffer.

## DDGI debugging

GI settings belong to `ProbeGiFeature`, not `PbrScene`. Replace them on the rendering thread
before `RenderFrame` to tune DDGI live:

```csharp
var gi = renderer.Pipeline.Find<ProbeGiFeature>()!;
gi.Settings = gi.Settings with
{
    Enabled = true,
    ProbeSpacing = 1f,
    RaysPerProbe = 128,
    ProbesPerFrame = 256,
};

switches.Set(PbrFeatures.GiProbes.Id, true);
renderer.Pipeline.Find<ProbeGiDebugFeature>()!.ProbeRadius = 0.08f;
```

`ProbeGiDebugFeature` owns the visualization pipeline and `Gi.DebugProbes` pass. Its
`rendering.debug.giProbes` switch defaults off. Markers respect scene depth and show relocated
positions (green active, red inactive), without adding traced geometry. `ProbeRadius` sets
their size in metres. Turning off visualization leaves GI updates running. With GI disabled
through its settings or `rendering.globalIllumination`, no markers are drawn.

`ProbeSpacing` is a minimum spacing for the automatic grid; zero derives density from
`MaxProbes`. The budget and atlas limits can widen it. An authored `Volume` overrides fitting;
replace its spacing/counts to change its density. Grid changes restart probe convergence.
`RaysPerProbe` (8–256), `ProbesPerFrame` (zero updates all probes), `Hysteresis`, `Intensity`,
`NormalBias`, and `ViewBias` take effect on the next frame. The feature's `ActiveVolume` and
`ProbeCount` report the effective grid. ParadiseSamples' renderer showcase exposes these
controls in its **DDGI** panel. Migrating callers should replace `scene.Gi` assignments with
`renderer.Pipeline.Find<ProbeGiFeature>()!.Settings` assignments.

## Bounded, scrolling DDGI

A dense volume spanning an entire town spends probes on places the player cannot use.
Set `Scrolling = true` with an authored `Volume`, then move the requested origin around gameplay:

```csharp
var halfSpan = new Vector3(16, 4, 16);
gi.Settings = new PbrGi
{
    Enabled = true,
    Scrolling = true,
    Volume = new PbrProbeVolume(playerPosition - halfSpan, new Vector3(2), 17, 5, 17),
    MaxProbes = 2048,
    RaysPerProbe = 128,
    ProbesPerFrame = 128,
    UpdateFocus = playerPosition,
};

// Before each frame, on the rendering thread:
gi.Settings = gi.Settings with
{
    Volume = gi.Settings.Volume! with { Origin = playerPosition - halfSpan },
    UpdateFocus = playerPosition,
};
```

The resident grid moves only by whole cells; `ActiveVolume` reports its snapped origin. Interior
probes retain their world positions, relocation, classification and atlas tiles. Only entering
planes become invalid. Shape/spacing changes or a teleport beyond the overlap reset the whole
grid. Invalid probes cannot sample stale lighting and their first blend replaces history.
This follows the storage-reuse principle in NVIDIA's
[infinite scrolling volume design](https://github.com/NVIDIAGameWorks/RTXGI-DDGI/blob/main/docs/DDGIVolume.md#infinite-scrolling-movement).

New and explicitly invalidated probes get update priority. With `UpdateFocus`, half the remaining
budget updates nearby probes and half maintains a background sweep; a one-probe budget alternates
between the two. Without a focus, the background sweep is round-robin. `Invalidate(bounds)`
resets history and classification within the bounds plus one probe cell. Supply the affected
lighting region when lights change; an object's own bounds alone may not cover its distant
indirect effect.

Budgeted blending and classification dispatch only selected probes. `Gi.Carry` copies the previous
selection's tiles and states only where the current selection will not overwrite them, preserving
the prior bounce without full-atlas maintenance. A full-to-budgeted transition can still carry a
large selection once. Inactive probes skip traversal but still occupy scheduled slots; GPU
compaction and convergence-driven scheduling are future work. This remains one volume, with the
existing sky fallback outside it; multiple volumes require a separate blending/coverage design.

## How many lights a frame shades

`PbrRenderer.LightBudget` is the most scene lights a frame shades: 256 by default, up to 1,024. It is a
limit, not a reservation: tables and buffers follow the lights frames hold.

```csharp
renderer.LightBudget = 1024;
```

A frame shades the first lights of `scene.Lights`, so put the ones that matter first when a scene may
hold more. `LastDroppedLights` counts those left out, and the first frame that leaves any out logs a warning.
A light whose intensity or color is zero is left out before that count: it takes no place in the budget, is not binned,
shaded or bounced by the probes, and gets no shadow view, so lights that are switched off may stay in the list. One that flickers through
zero costs its shadow no redraw ([SHADOWS.md](SHADOWS.md#dark-lights)).
What a light costs is mostly the pixels it reaches: on an RX 6900 XT at 1920x1080, 1,024 lights spread over
the benchmark's field took the main pass from 1.11 to 2.10 ms, and 1,024 crowded on a sixteenth of it to
7.54 ms (Dawn, D3D12); assigning them to froxels took 0.33 ms or less. Shadows have a budget of their own,
`ShadowFeature.ViewBudget`: 384 shadow views a frame by default, up to 4,096
([SHADOWS.md](SHADOWS.md#view-budget-583)).

## How many decals and fog volumes a frame holds

`PbrRenderer.DecalBudget` and `PbrRenderer.FogVolumeBudget` are the same kind of limit for decals and local fog
volumes (#621): 256 by default, up to 1,024 (`PbrDecals.MaxDecals`, `PbrFogVolume.MaxPerScene`), and no
reservation.

```csharp
renderer.DecalBudget = 1024;
renderer.FogVolumeBudget = 512;
```

A frame draws the first valid, enabled decals of `scene.Decals.Volumes` and holds the first volumes of
`scene.FogVolumes`; `LastDroppedDecals` and `LastDroppedFogVolumes` count the rest, and the first frame that leaves
any out logs a warning. Both are assigned to the light grid's froxels with the lights, so a fragment pays for the
decals near it and a fog sample for the volumes near it, not for every one in the scene. Decals also share one
texture array of 85 materials; a decal whose material does not fit is counted and reported the same way
([decals](../../../docs/rendering/decals.md), [fog](FOG.md)).

## GI hit-light culling

GI ray hits use a conservative world-space light BVH, independent of camera froxels. Directional
and unlimited-range lights remain global; zero indirect energy is discarded before shadow work.
Each light is shaded as the walk reaches it, in the tree's order, so a hit that several lights reach can
differ from a sum in scene order in its last bits. `LightCullingEnabled = false` provides an unculled
comparison. The probes take the same lights as the rest of the frame, up to `PbrRenderer.LightBudget`.

An Apple M3 Max fixture with 64 distributed point/spot lights, 405 probes, 128 rays per probe,
and a 96×96 render measured median `Gi.Trace` at 0.590 ms unculled versus 0.262 ms culled.
Synchronous render plus timing readback measured 2.720 versus 2.155 ms, while CPU setup rose from
0.100 to 0.145 ms. These are 40-frame samples in alternating off/on/on/off runs after warmup;
the synchronous measurement includes CPU/readback and is not an idle-to-idle GPU frame total.
The GPU regression requires identical culled/unculled pixels. Measure representative gameplay
before extrapolating this fixture to a larger world.

## GI geometry for large scenes

`PbrInstance.GiMesh` substitutes an uploaded, simplified mesh for that instance's probe tracing.
The proxy uses the instance's transform and its own primitive materials. Instances sharing a
proxy also share its uploaded mesh BVH. Rasterization, direct shadows and ray-traced AO keep
using `Mesh`.

`scene.GiGeometry.Instances` adds geometry used only by GI, including coarse distant walls that
must continue to block sky rays after detailed geometry streams out. Set
`scene.GiGeometry.IncludeSceneInstances = false` to supply the complete participating set
explicitly. Only static, opaque or alpha-tested primitives participate, matching the existing
tracer rules; alpha tests and material textures are still approximated by material factors.
The automatic probe-volume fit uses this GI set's bounds.

```csharp
building.GiMesh = sharedBuildingProxy;
scene.GiGeometry.Instances.Add(distantOccluder);

// A host that manages the complete GI set can replace its membership each frame.
scene.GiGeometry.IncludeSceneInstances = false;
scene.GiGeometry.Instances.Clear();
scene.GiGeometry.Instances.AddRange(residentGiInstances);
gi.Invalidate(changedWorldBounds);
```

Change membership on the render thread before `RenderFrame`, and invalidate changed regions
to reclassify probes previously inside removed geometry. Tracing membership updates next frame;
release unused uploads through `ReleasePrimitive` after their last raster and GI user retires.
This API supplies participation and proxy selection; hosts own streaming, proxy creation and mesh residency budgets. GI and AO
share mesh buffers and, when their participating sets match, their instance hierarchy too.
Use an authored bounded probe volume when distant occluders should not enlarge probe coverage.

## Trace geometry builds

Probe GI and ray-traced AO trace a BVH for each uploaded mesh. Nothing is built until a frame first
traces. From then on the hierarchies build on worker threads. Each frame joins the finished ones, at
least one mesh and then more for up to 1 ms, so no frame waits for the whole scene; the instance
hierarchy over them rebuilds on a worker too while they join, and a mesh is traced a frame or two
after it joins. A mesh uploaded while tracing is on builds the same way. Until then a mesh neither
occludes nor bounces light, but its bounds already fit the probe volume. Probes settle against the
partial scene meanwhile, so in the first frame that traces the whole scene they start over, as at load,
and converge to what the load-time path converges to, only as many frames later as the joining took.
A mesh that joins after that is streamed in: the probes whose rays reach it are reset, the rest keep
their history. A host that wants the whole scene traced from the first frame builds at load:

```csharp
// At load, between frames: build, merge and upload every hierarchy now.
renderer.BuildTraceGeometry();

// Or start the builds early, show a loading screen while they run, and finish at the end.
renderer.StartTraceGeometry();
while (renderer.PendingTraceHierarchies > 0) RenderLoadingScreen();
renderer.BuildTraceGeometry();
```

`ReleasePrimitive` cancels a hierarchy that is still building, and `Dispose` does not wait for one.
