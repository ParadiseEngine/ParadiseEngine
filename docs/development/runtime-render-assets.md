# Runtime render assets

## Boundary

GLB/glTF is an import/build format, not a runtime renderer input. Importers extract source
containers and cook `.mesh` / `.skinnedmesh` to MeshBlob, `.skeleton` / `.anim` to ozz archives,
and textures to KTX2. Runtime loaders read those outputs and resolve baked material and prefab
references. `Paradise.Rendering.Pbr` has no dependency on `Paradise.Assets.Gltf`, nor on
`Paradise.Assets.Textures`: it reads no file format at all, and the architecture tests keep every
`Paradise.Rendering*` package free of `Paradise.Assets.*`.

The loader owns asset identity, I/O, dependencies, sharing, upload transactions and unload policy.
`Paradise.Runtime`'s `AssetLoader` is the engine's loader: ref-counted handles, read and decode on
a worker, uploads within a per-frame budget on the render thread, unload on last release.
`Paradise.Runtime.Pbr` supplies the cooked-mesh and material asset types, and the reference host in
`Paradise.Runtime.Test` shows the whole path. A game with its own loader can still drive the renderer
directly as below. The renderer owns GPU resources and trace geometry. Do not reconstruct a source container or add
a source-format adapter to the runtime renderer merely to upload cooked data.

## Materials and textures

Map a cooked material document to `PbrMaterialDesc`, then supply each independently resolved,
upload-ready texture (`CompressedTextureData`, in `Paradise.Rendering`) through
`PbrMaterialTextures`. There is no per-container image table or image index. A null or empty
payload selects the corresponding default texture. The loader decodes: `Paradise.Runtime.Pbr`'s
`PbrKtx2Textures.Transcode` turns cooked KTX2 into those payloads, each in its slot's colour space.
For example, after the loader reads `baseColorKtx2` and `normalKtx2` from the cooked paths:

```csharp
var description = new PbrMaterialDesc
{
    Name = "painted-metal",
    BaseColorFactor = tint,
    MetallicFactor = 0.8f,
    RoughnessFactor = 0.35f,
};
// On a worker: pure CPU work, no renderer access.
var textures = new PbrKtx2Textures
{
    BaseColor = baseColorKtx2,
    Normal = normalKtx2,
}.Transcode(backend.SupportedTextureCompression);

// On the render thread: upload only.
var materialId = pbr.Materials.AddMaterial(description, textures);
```

A built `.material` document maps to the description with `PbrMaterialDocument.Describe`
(`Paradise.Runtime.Pbr`), over the `LevelMaterialData` that `ExportDocumentReader.ReadMaterial` reads; its
texture slots are paths the loader resolves into `PbrKtx2Textures` itself. A document written before a field
existed maps to the description's default for it, and it refuses an alpha mode or a procedural recipe
(`MaterialKind`) the renderer does not have, by name.

Each of the five textures has a `KHR_texture_transform` of its own (`BaseColorUvTransform`,
`MetallicRoughnessUvTransform`, `NormalUvTransform`, `OcclusionUvTransform`, `EmissiveUvTransform`; the
identity by default), which the shaders apply as the matrix `PbrUvTransform.ToMatrix()` builds. The
description also carries the factors of glTF's material extensions (#571): `Clearcoat`, `Sheen`, `Anisotropy`,
`Specular`, `Ior` and `Iridescence`, null where a material does not use one, and `Extensions`, which says
which are set. They reach the material block with glTF's defaults for the ones left null. A material that uses an
extension draws through a layered variant of its program, which shades with the factors
([layered materials](rendering.md#layered-materials)). `DiffuseTransmission` (`KHR_materials_diffuse_transmission`, #605)
is the diffuse light a thin surface lets through, with the `DiffuseTransmission` texture slot (sRGB colour, the factor in
alpha); its factors are a block of their own, which a material without it does not have, and the stock programs alone
shade it ([translucent materials](rendering.md#translucent-materials)).

Their textures are further slots of `PbrMaterialTextures` (#578), each with a transform on its extension's record:
`Clearcoat` (red, its roughness in green), `ClearcoatNormal`, `Sheen` (sRGB color, roughness in alpha),
`Anisotropy`, `Specular` (sRGB color, strength in alpha), `Iridescence` (red, thickness in green) and `Transmission`
(red). The stock shading applies them over the factors (#591). Beside them are the material features, which glTF has no words for: `Detail` with the `DetailColor` and
`DetailNormal` slots, `Height` with the `Height` slot, and `Triplanar`: see [material features](rendering.md#material-features)
for what each draws. A height map needs tangents, and a triplanar material neither them nor texture coordinates.
A material with any of these slots or features draws through its program's extended variant where the device binds
enough textures, and from its factors elsewhere: see [extended materials](rendering.md#extended-materials).

A built document names each texture by the slot's name with `Texture` appended (`SheenColorTexture`,
`SpecularColorTexture` and `DiffuseTransmissionColorTexture` for the three colors). An authored one also names the second
texture of each of glTF's pairs (`ClearcoatRoughnessTexture`, `SheenRoughnessTexture`, `SpecularTexture`,
`IridescenceThicknessTexture`, `DiffuseTransmissionTexture`), which the build folds into the first (see
[assets](assets-animation.md)).

`AddMaterial` uploads payloads synchronously without retaining them. Keep them valid and
unchanged until the call returns; afterwards the loader may release or reuse their memory.
`PbrMaterialAssetType` transcodes in its worker-side `Decode` and uploads in `Upload`. A host that
drives the renderer without `Paradise.Runtime.Pbr` calls `Ktx2Transcoder.Transcode` per slot
(`Paradise.Assets.Textures`), or supplies payloads from any other decoder.
The cache shares uploads by format and content: base, emissive, sheen, specular, diffuse transmission and detail colors are sRGB,
the data slots are linear, and normal maps use the normal-map transcode path, so one KTX2 image
used in two colour spaces is two textures. Destroying one material does not destroy a texture
still used by another. A payload that failed to decode is empty and takes the default texture.
A failed upload releases its partial resources and acquired shares.

The transcode target follows `IRenderer.SupportedTextureCompression`: BC7/BC5 when the device
granted BC, otherwise ASTC 4×4 for colour and data with EAC RG11 for normal maps (ETC2 RGBA8 when
ASTC is missing), otherwise RGBA32. ASTC alone cannot hold the two-channel normal layout, so
those normals decode to RGBA32. WebGPU requires a compressed texture's base size to be whole
4×4 blocks; other sizes decode to RGBA32. Pre-compressed BC1/3/4/5/7, ETC2 RGBA8, EAC RG11 and
ASTC 4×4 payloads pass through when their family is granted; other block formats, and any block
format whose base size is not whole blocks, fall back to the default texture. The material slot,
not the container tag, selects sRGB.

Browser-wasm apps that reference `Paradise.Assets.Textures`, directly or through
`Paradise.Runtime.Pbr`, link libktx statically: the package adds its `ktx.a` as a
`NativeLibrary`, which makes the app relink `dotnet.native.wasm` and so requires the `wasm-tools`
workload (`wasm-tools-net10` for `net10.0`), or `EMSDK` with NativeAOT-LLVM. An app that uses
`Paradise.Rendering.Pbr` alone links no libktx.

The package holds two archives of the same libktx, because browsers refuse a module that mixes legacy
and standard WebAssembly exception instructions, which publishing does not warn of:

| Archive (`third_party/ktx/`) | Emscripten | Exceptions | Linked by |
| --- | --- | --- | --- |
| `browser-wasm/ktx.a` | 3.1.56 | legacy | NativeAOT-LLVM apps, and `net10.0` apps on `wasm-tools-net10` |
| `browser-wasm-standard-eh/ktx.a` | 6.0.2 | standard | `net11.0` apps on `wasm-tools` |

`buildTransitive/Paradise.Assets.Textures.targets` takes the standard one when the workload's Emscripten
(`EmscriptenVersion`) is 6.0 or newer and NativeAOT-LLVM (`IlcLlvmTarget`) does not link the app.
`ParadiseKtxBrowserWasmArchive` names another archive instead; its file must be called `ktx.a` too. A
browser app that references the project rather than the package imports that targets file itself.
`third_party/ktx/build-browser-wasm.sh legacy|standard` rebuilds an archive with its workload's
Emscripten, to the same bytes for the same pack. When a workload moves to another Emscripten, rebuild
its archive with it; `tools/ktx-browser-smoke` links each into an app and transcodes a texture in Node.

Custom programs, surface shaders, extra bindings and target-following entries use the same `AddMaterial`
method: `programId` (from `RegisterMaterialProgram` or `RegisterSurfaceShader`), `extraEntries` and
`targets` are optional named arguments. Extra GPU resources remain caller-owned. A custom program must
be compiled against the package's own headers: `RegisterMaterialProgram` refuses one that records another
PBR shader API version, or none, before it checks the layout (`PbrShaderApi`, and the package's
`shaders/SHADER_API.md` for what changed), and `RegisterSurfaceShader` refuses a surface's main program the
same way. PBR alpha modes preserve blending and conservative coverage classification.
`Mask` cuts a material out where its base-color alpha is below `PbrMaterialDesc.AlphaCutoff`
(glTF's `alphaCutoff`, 0.5 by default) in the main pass, and for stock materials in the depth
prepass and the shadow casters too, so SSAO, contact shadows and shadows see the cutout. A custom
program that resolves its surface through the stock path cuts out in the main pass only, and its depth
passes draw full triangles, unless it is registered with `MaterialProgramOptions.StockAlphaCutout`:
the promise that its fragments are discarded exactly where the stock material's are. The depth passes
then cut it out with the stock shaders, binding its standard entries (bindings 0..6) in the stock
material layout, a second bind group the cache keeps for each such material. A surface shader's masked
materials are cut out in every pass by the surface's own opacity (`s.baseColor.a` after `surface`), the
depth passes through the surface's generated depth program, which binds the material's own group with
its extra entries (see [surface shaders](rendering.md#surface-shaders)). Loaders map the source's
`alphaCutoff` and `doubleSided` onto the description. The stock opaque pipelines of a material that
is not masked use `fragmentMainUnmasked`, which resolves the surface through
`resolvePbrSurfaceUnmasked` and holds no `discard`: a `discard` anywhere in a fragment shader can
cost early depth testing even where it never runs (#506 item 8). The color is the same, except on
Metal at a few texels on triangle edges (#594): there the screen-space derivatives of a fragment
function that holds a `discard`, even one that never runs, are not those of one that holds none, so
the roughness the specular anti-aliasing widens differs between the two entries. It matches what is
reported of Apple GPUs, which shade the fragments of adjacent triangles in one 2x2 quad ("triangle
merging") unless the function can discard or writes a sample mask: an entry that writes a sample
mask and holds no `discard` drew the masked entry's image exactly. Measured through Dawn on the
hosted macOS runner's Apple Paravirtual device, on spheres of 24 by 48 segments about a pixel a
triangle: 12 to 14 of 4,225 texels, by at most 0.0035 in a channel of linear color (0.5% of the
texel's brightest), and none with the specular anti-aliasing off. The varyings and the shading normal were the same in both.
`LayeredMaterialTests.MetalMaskedTexels` holds the tests' bound.

A masked material's fragment below the cutoff is discarded before it is lit. WGSL keeps a discarded
fragment running, so that the derivatives its neighbours take stay defined, and Dawn's backends
follow it: a `discard` ahead of the lighting draws the right image and still pays for every light,
shadow lookup, probe and SSAO tap of the fragments it cut out, which on a leaf card is most of the
quad. So `shadePbr` resolves the surface without its cutout and hands the test to
`shadeSurfaceMasked`, which takes the decals and the specular anti-aliasing (the two places the
lighting path takes screen-space derivatives), returns for a fragment the mask cuts out, and only
then lights the rest (`lightPbrSurface`, which takes no implicit derivative). An extension that
makes its own cutout calls `shadePbrCoreMasked(..., covered)` for the same saving;
`resolvePbrSurface` with `shadeSurface` still works, at the old cost.

## Typed material parameters

A custom program declares its own parameters as group-2 bindings from 7 up
(`MaterialResourceCache.StandardMaterialEntryCount`). Rather than mirror a block in a hand-written
struct, fill a buffer and pass `BindGroupEntryDesc.ForBuffer(7, buffer, 0, 16)`, a game marks the
shader and the build generates a type for it from the reflection JSON it already writes:

```xml
<SlangShader Include="Shaders/lava.slang" MaterialParameters="true" />
```

```slang
#include "Common/pbrCore.slang"
#include "Common/materialParameters.slang"

struct Lava
{
    [Default3(1.0, 0.3, 0.1)] float3 tint;
    [Range(0.0, 1.0)] [Default(0.4)] float flow;
};
[[vk::binding(7, 2)]] ConstantBuffer<Lava> lava;
[[vk::binding(8, 2)]] Texture2D noise; // sampled with the material's baseColorSampler, or a SamplerState of its own
```

```csharp
var program = pbr.RegisterMaterialProgram(LavaParameters.LoadProgram());
var parameters = new LavaParameters { Flow = 0.8f, Noise = MaterialTexture.Of(noiseTexture, in noiseDesc) };
var id = pbr.Materials.AddMaterial(desc, textures, program, parameters);
parameters.Flow = 0.5f; // uploaded before the next frame
```

`src/SlangMaterialParameters.targets`, which `Slang.targets` imports and the Pbr and Sdf packages ship
beside it under `build/`, passes each marked shader's reflection to the generator that ships in the Pbr
package under `analyzers/`. The shader is compiled before the generator runs, in an IDE's design-time
build too. The type is the shader file's name plus `Parameters` (`lava.slang` gives `LavaParameters`)
in the project's root namespace. It holds:

- a blittable struct per uniform block (`LavaGpu`), its fields at the reflected offsets, and a
  property per field. Mirrored types are `float`, `int`, `uint`, `float2`/`3`/`4`
  (`Vector2`/`3`/`4`), `int2`/`3`/`4` and `uint2`/`3`/`4` (`Paradise.Rendering.Int2` to `UInt4`), `float4x4` (`Matrix4x4`, laid out as `DrawUniformsGpu`'s matrices), structs
  of these, and one-dimensional arrays of any of them, as `GetX(i)`/`SetX(i, v)` and `XLength`
  (elements padded to the uniform stride, so a `float[4]` is 64 bytes). Anything else fails the
  build with `PMP001`, naming the field: `bool` (Slang emits a WGSL `bool`, which a uniform buffer
  cannot hold, so the program would not compile on WebGPU; declare a `uint`), `float3x3`,
  `half`, arrays of arrays, arrays of resources, a texture that is not a float `Texture2D`,
  `Texture2DArray` or `Texture3D`. Storage buffers and storage textures are left to `extraEntries`.
- a `MaterialTexture` property per texture and a `SamplerHandle` property per sampler, of the kind
  the loader binds (the well-known depth names, such as `prepassDepthTexture`, are unfilterable;
  `shadowSampler` compares). A texture of the wrong dimension, a multisampled one or one of a format
  the binding cannot sample is refused when it is set, by name. An unset `Texture2D` binds white and
  an unset sampler the material sampler; another unset one is refused when the material is made,
  unless a target or an extra entry binds it: an unset texture can follow a frame target
  (`new MaterialTarget(8, PbrTargets.SceneColor)`), and its property then refuses a texture while
  the material lives.
- `[Range(min, max)]` on a scalar becomes a setter that refuses a value outside it (NaN included);
  `[Default(x)]` to `[Default4(x, y, z, w)]` the value a new instance starts with. Slang 2026.7
  reflects user attributes but not field initializers, so `float flow = 0.4;` is not carried over;
  `MaterialParameterLayout` exposes both annotations for an editor.
- `ParameterLayout`, the layout it was made from. `AddMaterial` checks it against the program's
  reflection first, as `ShaderStruct` does for the engine's own blocks, so a file generated from an
  older shader cannot draw: the error names the field, texture or sampler that differs.

A renamed or removed shader field is a compile error at the line that sets it. The parameters belong
to one material at a time: it owns a uniform buffer per block (named after the type), written when it
is made and, for each block a property changed, once before the next frame
(`MaterialResourceCache.UploadParameters`, which `PbrRenderer` calls before recording). Setting a
property and uploading allocate nothing; a texture or sampler change rebuilds the material's bind
group at that upload. `ReleaseMaterial` releases the buffers and frees the parameters for another
material; textures stay caller-owned. The generated code uses no run-time reflection, so it is
trimming and NativeAOT safe. The values live in the type, not in the buffer, so a different storage
(a record in a bindless table) can back the same type. Hand-written `extraEntries`, `targets` and
`UpdateExtraEntry` keep working, for bindings the type does not hold or textures it leaves unset;
they cannot name a block, a sampler or a texture it sets.

A surface shader needs no marking: a `SlangSurfaceShader` whose file declares bindings of its own
(group 2, from 7) gets its type from its main program's reflection, named after the file, and the
type's `LoadSurfaceShader()` takes the place of `LoadProgram()`:

```slang
#include "Common/surfaceShader.slang"
#include "Common/materialParameters.slang"

struct Wave
{
    [Range(-10.0, 10.0)] float rise;
};
[[vk::binding(7, 2)]] ConstantBuffer<Wave> wave;

void surface(SurfaceInput input, inout PbrSurface s) { }
void displace(inout SurfaceVertex v) { v.position.y += wave.rise * v.time; }
```

```csharp
var program = pbr.RegisterSurfaceShader(WaveParameters.LoadSurfaceShader()); // wave.slang
var id = pbr.Materials.AddMaterial(desc, textures, program, new WaveParameters { Rise = 0.2f });
```

The surface's depth and motion programs declare the same group 2 (registration requires it), so the
one type serves all three: `AddMaterial` checks it against each program's reflection, and the
material's one bind group carries its buffers and textures into the prepass, the shadow casters and
the motion vectors. A surface without bindings of its own generates nothing and builds as before. One
whose bindings the generator cannot mirror fails the build with `PMP001`, as a marked program does;
`<SlangSurfaceShader Include="..." MaterialParameters="false" />` leaves its bindings to
`extraEntries` instead. A project with surface shaders compiles them in an IDE's design-time build
too, so the types are there before the first build.

### Structs for a game's own passes

A game with render features or compute passes of its own can have the engine's treatment for their buffers:
`<SlangShaderStructs>true</SlangShaderStructs>` in the project generates an internal `partial` C# struct for
each struct its shaders lay out in a constant or structured buffer, `Ripple` as `RippleGpu`. Write it to the
buffer, and check the pairing at load with `ShaderStruct.VerifyUniform<RippleGpu>(program, "ripple")`.
`SlangShaderStructsExclude` names, comma-separated, the structs the project writes by hand. A project whose
shaders include `Common/pbrCore.slang` gets structs for the engine's blocks they declare too.

## Cooked geometry

`UploadPrimitive` accepts `ReadOnlySpan<float>` and `ReadOnlySpan<uint>`. The rigid stream is
12 floats per vertex. `UploadSkinnedPrimitive(vertices, indices, materialId)` accepts a cooked
20-float interleave; the overload with a separate joint/weight span remains useful for
procedural data. Every overload consumes its spans synchronously and retains no source memory.

A loader can upload a cooked draw without constructing managed geometry arrays:

```csharp
using var reference = MeshBlobFormat.Open(cookedBytes);
ref var mesh = ref reference.Value;
var vertices = mesh.Vertices.ToSpan();
var indices = mesh.Indices.ToSpan();
var uploaded = new List<PbrPrimitive>();
try
{
    for (var i = 0; i < mesh.Draws.Length; i++)
    {
        ref var draw = ref mesh.Draws[i];
        var drawIndices = indices.Slice((int)draw.FirstIndex, (int)draw.IndexCount);
        var materialId = materialIds[draw.MaterialSlot];
        uploaded.Add(draw.IsSkinned
            ? pbr.UploadSkinnedPrimitive(vertices, drawIndices, materialId)
            : pbr.UploadPrimitive(vertices, drawIndices, materialId, stride: mesh.FloatsPerVertex));
    }
}
catch
{
    foreach (var primitive in uploaded) pbr.ReleasePrimitive(primitive);
    throw;
}
```

`materialIds` is the loader's resolved slot map; validate it before allocating and retain every
material ID the loader creates, including materials not currently referenced by a draw. The
example borrows those materials, so geometry rollback does not release them. A loader creating
materials in the same transaction must also roll back its owned material IDs. Retain the
skeleton, skin bindings and draw/node metadata required for animation independently of GPU
geometry, and stage the evaluated joint palettes before rendering. Do not copy relative-pointer
MeshBlob headers: access blob members through `ref` while their owning reference is alive.

This example uploads each draw independently, including its vertex stream. It is not a packed
shared-buffer mesh uploader. Such packing is a separate optimization, not an import boundary.

## Migration and lifetime

Both source-container `PbrRenderer.UploadMesh` overloads are removed, with no obsolete forwarding
shim. The old glTF-typed `AddMaterial` overloads are also removed. Engine-owned `PbrMaterialDesc`,
`PbrAlphaMode`, `PbrUvTransform` and upload-ready texture payloads replace their runtime usage.
The KTX2-typed `PbrMaterialTextures` slots, `PbrTranscodedTextures` and the renderer-side
`Transcode` are removed as well: `PbrKtx2Textures` in `Paradise.Runtime.Pbr` holds the KTX2 slots. Sprites use the
same material path. `Paradise.Assets.Gltf` remains available to import/build tools and their tests.

Before adopting this engine version, downstream sample/viewer and game loaders must replace
source-scene loading with cooked assets and migrate material construction to the new inputs.
A dedicated source preview tool may import and cook on demand before using the runtime path;
it must not restore glTF dependencies to the renderer or game runtime. Downstream repositories
have their own commits and package pins; this engine change does not update them automatically.

Unload on the render thread between frames, after all raster/GI users retire and recorded work
has been submitted or discarded. Release each owned primitive once, then owned material IDs,
then unused custom programs and caller-owned extra resources. Descriptor copies borrow the
same geometry lifetime and do not acquire another lease. Asset-level sharing is the loader's
responsibility; renderer disposal is a final cleanup, not the normal asset-unload mechanism.

Material release retires the ID before backend destruction and attempts its bind group, uniform
buffer and every acquired texture share even when a destroy throws. Shared textures remain live
for other materials. Cache disposal closes the cache first, then attempts every live material,
both defaults and the sampler. Repeated release/disposal does not retry a handle that a throwing
backend may already have invalidated. PBR renderer disposal still attempts its other owning
subsystems after a material-cleanup failure.

A single cleanup failure is rethrown with its original identity and stack; multiple failures are
reported together as an `AggregateException`. Upload rollback preserves the triggering error,
combining it with cleanup errors when necessary. These are best-effort release guarantees, not a
claim that a throwing backend freed native storage; the host must still dispose its backend/device.

`RuntimeAssetBoundaryTests` checks the dependency boundary, real cooked rigid/skinned uploads,
source-memory independence, material slot mapping, unload and failed multi-draw rollback.
Material lifecycle tests cover texture sharing, failed uploads and target/extra-binding updates.
