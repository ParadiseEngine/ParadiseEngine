# PBR shader API

A game's material shaders include this package's headers (`#include "Common/pbrCore.slang"`, through the
include path that `build/Paradise.Rendering.Pbr.targets` adds) and call into them. This file says which
of their names a game shader may rely on, and what each version of that API changed.

## The version

The version is `PARADISE_PBR_SHADER_API`, an integer defined in `Common/shaderApi.slang`, which
`pbrCore.slang` and `material.slang` include. A shader can test it:

```slang
#if PARADISE_PBR_SHADER_API >= 3
    float cutoff = material.alphaCutoff;
#else
    float cutoff = material.uvRotation.y;
#endif
```

A program compiled against the headers carries the version: the `material` block (group 2, binding 0) is
marked `[ShaderApi("Paradise.Rendering.Pbr", PARADISE_PBR_SHADER_API)]`, Slang writes the attribute into
the program's reflection, and `ShaderProgramLoader` reads it into `ShaderProgramDesc.ShaderApis`
(`PbrShaderApi.VersionOf(program)`). `PbrRenderer.RegisterMaterialProgram` refuses a program of any other
version, or of none, before it checks the layout, with a message that names both versions: rebuild the
shader against the package the game runs with. An older program is refused even when its layout still
matches, because what the engine writes into a binding can change without its layout changing.
`PbrShaderApi.Version` is the version this engine accepts.

## The API

These are the names a game shader may use. Each version's exact declarations are recorded in
`ShaderApi/v<version>.txt` beside this file; everything else in `Common/` is internal and changes
without notice.

| Header | Names |
| --- | --- |
| `pbrCore.slang` | The entry point to include. `pbrTransformVertex` (from a `VertexInput` and an object-space offset, or from explicit components, optionally with a `DrawUniforms`), `shadePbr`, `shadePbrUnmasked` |
| `surface.slang` | `PbrSurface`, `resolvePbrSurface`, `resolvePbrSurfaceUnmasked`, `shadeSurface`, `shadeSurfaceMasked`, `sampleNormal`, `surfaceSampling` |
| `materialSampling.slang` | [Where a material's textures are read](#where-a-materials-textures-are-read) (included by `surface.slang`): `MaterialSampling`, whose fields are internal, `materialSampling`, `sampleMaterialColor`, `sampleMaterialNormal`, `materialCoverageAlpha` of a `MaterialSampling`, `identityUv` |
| `shading.slang` | `shadePbrCore`, `shadePbrCoreMasked` |
| `uniforms.slang` | `VertexInput`, `VertexOutput`, `FragmentInput`, `DrawUniforms` and its binding `draw` |
| `froxelLights.slang` | The Forward+ light sets (included by `uniforms.slang`) and their binding `froxelLights`: `froxelAt(pixel, viewDepth)`, the froxel a fragment's pixel and view depth fall in; `froxelLightCount(froxel)` and `froxelLight(froxel, n)`, the lights that reach it, directional ones included, in ascending slot order: the lights a fragment there shades. Only while clustering is on (`frame.clusterParams.x >= 1`): without it every slot below `sceneLightCount()` shades |
| `material.slang` | [The accessors](#reading-a-material-bound-or-from-its-record) `materialUniforms()`, `materialExtendedUniforms()` and `materialTexture(name)`, which read the fragment's material however the program was compiled, and for [a program's own parameters](#a-programs-own-parameters-in-a-record) `materialParameterBlock(binding, Type, name)`, `materialParameterTexture(binding, name)` and `materialParameters(name)`. `MaterialUniforms` and its binding `material`, the six standard texture and sampler bindings (`baseColorTexture`, `baseColorSampler`, `metallicRoughnessTexture`, `normalTexture`, `occlusionTexture`, `emissiveTexture`), `UvTransform`, `transformUv`, `transformBaseColorUv`, `transformMetallicRoughnessUv`, `transformNormalUv`, `transformOcclusionUv`, `transformEmissiveUv`, the `extensions` bits (`MaterialClearcoat`, `MaterialSheen`, `MaterialAnisotropy`, `MaterialSpecular`, `MaterialIor`, `MaterialIridescence`, `MaterialDiffuseTransmission`), `materialCovers`, `materialCoverageAlpha`. Under `PARADISE_PBR_EXTENDED_MATERIAL` only, [the extended material](#the-extended-material): `ExtendedMaterialUniforms` and its binding `materialExtended`, the ten `material…Texture` bindings, and the bits of `materialExtended.textures` (`MaterialClearcoatTexture` to `MaterialHeightTexture`) |
| `lighting.slang` | `FrameUniforms` and its binding `frame`, `SceneLight`, `sceneLight(i)`, the shadow-view accessors `shadowViewClip`, `shadowViewRect`, `shadowViewData` and `shadowViewDepth`, `getDistanceAttenuation`, `getSpotAttenuation`, `sampleSceneLightShadow`, `PI`, `MaxSceneLights`, `MaxShadowViews`, `sceneLightCount`, `shadowViewCount` |
| `pbrInstancing.slang` | `instanceDraws`, `visibleInstances`, `InstancedFragmentInput`, `pbrInstanceSlot`, `pbrTransformVertexInstanced`, `pbrInstanceDraw`. Under `PARADISE_PBR_BINDLESS_MATERIAL` only, what a record program's entry points are written with: `MaterialRecordLocation`, `RecordVertexOutput`, `RecordFragmentInput`, `pbrTransformVertexRecord` |
| `surfaceShader.slang` | The entry point of a surface shader (a `SlangSurfaceShader` item), which includes `pbrCore.slang`: `SurfaceInput`, `SurfaceVertex`. The shader itself defines `void surface(SurfaceInput, inout PbrSurface)` and, optionally, `void displace(inout SurfaceVertex)`, which the generated programs call |
| `materialParameters.slang` | The annotations a generated parameters type reads from a game's own uniform fields: `[Range(min, max)]`, `[Default(x)]` to `[Default4(x, y, z, w)]` (`RangeAttribute`, `DefaultAttribute` to `Default4Attribute`) |

### Layered programs

`PbrSurface` also has the fields of the glTF material extensions, in a program compiled with
`PARADISE_PBR_LAYERED_MATERIAL` defined, and only there: `specular`, `specularColor`, `ior`, `clearcoat`,
`clearcoatRoughness`, `clearcoatNormal`, `sheenColor`, `sheenRoughness`, `anisotropy`, `anisotropyDirection`,
`iridescence`, `iridescenceIor` and `iridescenceThickness`. Each arrives as the material's factor, in the
`Extended` variant with the material's texture for it already applied, and the lighting shades with what the surface
leaves there. The bindings are the same with the define and without.

- The stock programs' `Layered` and `Extended` variants, and each surface shader's, are compiled with the define. A
  material that uses an extension draws through one. The stock programs' two coated variants,
  which no surface shader has, are compiled with it too, and leave out sheen, anisotropy and iridescence.
- A surface shader defines nothing. Where its file names one of the fields, the build compiles its other
  programs with the define too, so its materials are shaded with them whatever extensions they use. A file that
  names them only under `#ifdef PARADISE_PBR_LAYERED_MATERIAL` reaches them in the variants alone.
- A whole program defines it before it includes `pbrCore.slang`. `shadePbrCore` then shades with the
  extensions' factors of the material.
- Without the define a program is what it was, and does not pay for the shading.

A game's own bindings stay in group 2 from binding 7 (`MaterialResourceCache.StandardMaterialEntryCount`)
to 31: the engine keeps 32 and up (`MaterialResourceCache.ReservedMaterialBindingStart`), and registration
refuses a program that binds there. The record also lists the bindings of groups 0, 1 and 3 that a game program shares with the built-in
one and the structs behind them: a shader should not read those, but a compiled program carries their
layout, so a change to one is a new version as well.

## Reading a material: bound or from its record

A material program is compiled one of two ways (#604). *Bound*, the way every program was before shader API 5, group 2
is one material's block and textures. Under `PARADISE_PBR_BINDLESS_MATERIAL` group 2 holds every material instead:
`materialRecords`, a storage buffer of `MaterialRecord`s (a material's `MaterialUniforms`, its
`ExtendedMaterialUniforms`, where each of its textures is and its program's own block), `materialTextures`, one unbounded
array of textures, and `baseColorSampler` as before. The GPU-driven path draws through such *record programs* where the backend has
bindless tables (the Vulkan backend; WebGPU has none), so that one multi-draw spans materials. They exist as SPIR-V
alone.

Three accessors read the fragment's material either way:

| Accessor | Bound, it is | From a record, it reads |
| --- | --- | --- |
| `materialUniforms()` | `material` | the record's `uniforms` |
| `materialExtendedUniforms()` | `materialExtended` (extended variant only) | the record's `extended` |
| `materialTexture(name)` | the texture binding `name`, such as `baseColorTexture` or `materialHeightTexture` | that texture of the record, in `materialTextures` |

```slang
void surface(SurfaceInput input, inout PbrSurface s)
{
    float3 stamp = materialTexture(emissiveTexture).Sample(baseColorSampler, input.texcoord * 2.0).rgb;
    s.emissive += materialUniforms().procColorA.rgb * 0.5 + stamp * 0.25;
}
```

- They are macros: bound, each is its binding's own name, so a program compiled bound is the program it was. The stock
  headers read the material through them throughout.
- `material.<field>`, `materialExtended.<field>` and the texture bindings by name stay valid. A shader that names
  them compiles bound only, and its materials keep their bind groups: on the GPU-driven path each still ends a
  multi-draw.
- A surface shader is built to read records as well when its `SlangSurfaceShader` item says `Bindless="true"` (and
  the build emits SPIR-V); it then fails to compile where it names a binding of the engine's directly. One with a
  `displace` hook keeps bind groups whatever the item says: the GPU-driven path does not draw it.
- A record program's fragment entry takes `RecordFragmentInput` and calls `selectMaterialRecord(input.materialRecord)`
  before anything reads the material; its vertex entry takes the record's index as an input stepped per instance at
  `MaterialRecordLocation` and returns `pbrTransformVertexRecord`'s result. The generated programs do this. A whole
  program writes both entries itself, under `#ifdef PARADISE_PBR_BINDLESS_MATERIAL`, compiles once more with the define
  as a second, `SpirvOnly` shader, and hands that to `MaterialProgramOptions.RecordProgram`:

  ```slang
  // lava.slang                                   // lava.bindless.slang
  #include "Common/pbrInstancing.slang"           #define PARADISE_PBR_BINDLESS_MATERIAL
  ...                                             #include "lava.slang"
  #ifdef PARADISE_PBR_BINDLESS_MATERIAL
  [shader("vertex")]
  RecordVertexOutput vertexMain(VertexInput input, [[vk::location(MaterialRecordLocation)]] uint materialRecord : MATERIALRECORD,
      uint instanceId : SV_InstanceID)
  {
      return pbrTransformVertexRecord(input, instanceId, materialRecord);
  }

  [shader("fragment")]
  float4 fragmentMain(RecordFragmentInput input) : SV_Target
  {
      selectMaterialRecord(input.materialRecord);
      return shadeLava(input.surface);
  }
  #else
  // vertexMain, vertexMainInstanced, fragmentMain and fragmentMainInstanced, as before
  #endif
  ```

- A record program binds one more storage buffer than `pbrInstanced`, eight in all: WebGPU's default a stage, which
  the engine holds its own programs to. **A program with a storage buffer of its own therefore has no record program
  that fits, and keeps bind groups.**

### A program's own parameters in a record

A program's own bindings (group 2, 7 to 31) are one material's as well, so a record has to hold them for the program's
materials to be drawn from records. Three macros make a declaration compile both ways (shader API 6):

| Macro | Bound, it is | From a record |
| --- | --- | --- |
| `materialParameterBlock(binding, Type, name);` | `[[vk::binding(binding, 2)]] ConstantBuffer<Type> name;` | `Type` becomes the type of the record's `parameters` |
| `materialParameterTexture(binding, name);` | `[[vk::binding(binding, 2)]] Texture2D<float4> name;` | `name` becomes the record's slot `parameterTextures[binding - 7]`, which `materialTexture(name)` reads |
| `materialParameters(name)` | `name` | the record's `parameters` |

```slang
#include "Common/surfaceShader.slang"
#include "Common/materialParameters.slang"

struct Glow
{
    [Default3(1.0, 1.0, 1.0)] float3 tint;
    [Range(0.0, 4.0)] float gain;
};
materialParameterBlock(8, Glow, glow);
materialParameterTexture(7, glowMap);

void surface(SurfaceInput input, inout PbrSurface s)
{
    float3 map = materialTexture(glowMap).Sample(baseColorSampler, input.texcoord).rgb;
    s.emissive += materialParameters(glow).tint * materialParameters(glow).gain * map;
}
```

- Bound, the program is the one the bindings written out compile to, and its reflection is the same: the generated
  parameters type (`MaterialParameters="true"`, or a surface's own) and the C# that sets it do not change. On the
  GPU-driven path with records, the same values are written into the material's record, and a change reaches it before
  the next frame.
- A record holds **one** block, whose fields end within `MaterialRecordParameterBytes` (208), and textures at bindings 7
  to 22 (`MaterialParameterTextureCount`, 16), each a plain `Texture2D<float4>` read with `baseColorSampler` or any
  sampler the engine binds. A second `materialParameterBlock` does not compile in a record program (slangc reports an
  ambiguous reference to `MaterialRecordParameters`): put the fields in one block, or build the program without records.
- A program keeps bind groups, and `PbrRenderer.LastPathReport.Records(PbrRecordReason.OwnBindings)` counts its
  materials, where it has a binding a record does not hold: a second block or a larger one, a sampler of its own, a
  texture array or 3D texture, a texture at binding 23 or above, a storage buffer, or a binding it declares directly in
  its record program. So does one whose block a record would lay out otherwise than the constant buffer: an array of
  scalars or of two- or three-component vectors, or a nested struct, which the two are padded differently for. Use
  `float4`s for those. A material also keeps its group where it binds an extra entry or a frame target instead of
  setting everything through the parameters type.
- A record's sixteen slots are more than a bound program has room for on every device: the stock programs bind 15 of
  WebGPU's default 16 sampled textures a stage, which leaves a game's bound program one of its own there, and its
  materials need that program on every backend and in every pass that does not read records.
- The macros are needed only for the record: a program that declares its bindings directly compiles bound as before.

## The extended material

The textures of the glTF material extensions and of the material features (detail, height, triplanar mapping)
take a program past WebGPU's default 16 sampled textures a stage, so only a second variant of a program declares
them, compiled from the same source with `PARADISE_PBR_EXTENDED_MATERIAL` defined. The build makes that variant of
every surface shader, and a material draws through it where it has such a texture or feature and the device allows
enough textures (`PbrRenderer.SupportsExtendedMaterials`).

The stock path reads the extensions' textures itself: `PbrSurface`'s fields arrive with them applied, so a surface that
multiplies one in again applies it twice. The transmission texture has no field; the lighting applies it. The stock
path shades with the detail and height textures and the triplanar fields too. A surface shader that reads any of these names
guards them, and reads a texture [where the material's are read](#where-a-materials-textures-are-read):

```slang
void surface(SurfaceInput input, inout PbrSurface s)
{
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
    // The height map's hollows gather dirt.
    float height = sampleMaterialColor(materialHeightTexture, baseColorSampler, materialExtended.heightUv, surfaceSampling(input)).r;
    s.roughness = lerp(1.0, s.roughness, height);
#endif
}
```

A texture the material lacks is white, or a flat normal map; `materialExtended.textures` says which it has. The
motion and depth priming passes compile the surface without the define, and so do the prepass and the shadow casters but for a masked
material whose features [move its textures](#where-a-materials-textures-are-read): a surface's opacity and its
`displace` hook must not depend on these names. A surface declares the same bindings of its own in both
variants. A whole program cannot bind the extended material yet.

| Binding (group 2) | Name | Channels |
| --- | --- | --- |
| 32 | `materialExtended` | the textures' transforms and the features' fields |
| 33 | `materialClearcoatTexture` | r clearcoat, g its roughness |
| 34 | `materialClearcoatNormalTexture` | rg |
| 35 | `materialSheenTexture` | rgb color, a roughness |
| 36 | `materialAnisotropyTexture` | rg direction, b strength |
| 37 | `materialSpecularTexture` | rgb color, a specular |
| 38 | `materialIridescenceTexture` | r iridescence, g thickness |
| 39 | `materialTransmissionTexture` | r |
| 40 | `materialDetailColorTexture` | rgb |
| 41 | `materialDetailNormalTexture` | rg |
| 42 | `materialHeightTexture` | r |

### Where a material's textures are read

Triplanar mapping and parallax change where every texture of a material is read, a surface shader's own included. A
surface that reads one at `input.texcoord` misses that; one that asks `surfaceSampling` reads it where the stock surface
read the material's, in a program with the features and in one without, so it needs no `#ifdef`:

```slang
void surface(SurfaceInput input, inout PbrSurface s)
{
    MaterialSampling at = surfaceSampling(input);
    s.emissive += sampleMaterialColor(glowMap, baseColorSampler, identityUv(), at).rgb;
}
```

- `sampleMaterialColor(texture, sampler, transform, at)` reads a texture through a `UvTransform` of its own, or
  `identityUv()`: once, or once for each projection that shows, blended.
- `sampleMaterialNormal(texture, sampler, transform, scale, at)` reads a normal map there, in world space.
- `materialSampling(input)` works the place out for any fragment, searching the height map again; call it in uniform control
  flow. Whole programs, which have no features, can call it too.
- A surface that calls `resolvePbrSurfaceUnmasked` again, for a second layer at another `input.texcoord` say, gets that layer
  with the material's features, and `surfaceSampling` then returns the place that call read. A triplanar material reads by
  `input.worldPos` and ignores the coordinate, so its layer moves with that.

## Deprecated names

When a version replaces a name and the old one can still be written in terms of the new, the old name stays
for that version as a shim marked `[deprecated("shader API N: <old> is <replacement>")]`, and the next
version removes it. A shader that uses one compiles, draws what its replacement draws, and builds with a
warning at the use's file, line and column that names the replacement (version 5 replaced no name and has no shim;
this is one of version 4's):

```
Shaders/water.slang(25,30,25,40): Slang warning SLANG31200: use of deprecated declaration: lightMasks has been deprecated: shader API 4: frame.lightMasks is the slots below sceneLightCount(), directional where sceneLight(i).positionAndType.w < 0.5
```

The package's Slang build reports every Slang diagnostic this way, as `SLANG<number>` (it used to print
Slang's own text, which MSBuild counted as no warning at all). The warnings follow MSBuild's settings:
`<NoWarn>SLANG31200</NoWarn>` hides them; `-warnaserror` or `MSBuildTreatWarningsAsErrors` turns them into
errors, and `<WarningsNotAsErrors>SLANG31200</WarningsNotAsErrors>` (`MSBuildWarningsNotAsErrors` outside
an SDK project) exempts them; C#'s `TreatWarningsAsErrors` leaves them warnings. They are reported on every
build, not only the one that compiled the shader.

Where no shim can be written (a field removed from a uniform block), the changelog says so, and
registration's version check refuses the programs compiled before it.

## Changing the API (engine side)

A change to the name, signature or layout of anything in the current version's record is a new version:
bump `PARADISE_PBR_SHADER_API` and `PbrShaderApi.Version`, keep each replaced name as a shim for the new
version where one can be written, remove the previous version's shims, add the version's entry below and
record its declarations as `ShaderApi/v<new>.txt`. A name added to the API needs no new version: add it to
the current record. `ShaderApiTests` fails when a header no longer declares the current record, when a shim
names another version, or when the changelog has no entry for the current version.

## Changelog

### Version 6

Since #654, with no new version: a scene may be drawn below the output's size ([render scale](../RENDER_SCALE.md)). No declaration changed.
A material shader runs at the render size, which `SV_Position` counts in, and `frame.aaSettings.w`, unused until now, is render pixels per
output pixel: 1 at native scale. A shader that means a length in pixels of the screen multiplies it by that.

Since the lights of zero intensity or color are left out of the frame, with no new version: no declaration changed, but `sceneLight(i)` is
the i-th light that can add light, not `scene.Lights[i]`. The two differ where a light before it is dark. A shader that reads a light by a number
the host gave it should get what it needs in its own parameters instead. `frame.lightSets.sun` may name an element past
`sceneLightCount()`, a dark sun's; `sceneLight` reads it as any other.

#604, step 4: a program's own parameters ride in its materials' records. Nothing a bound program names changed or moved:
a program compiled against version 6 without `PARADISE_PBR_BINDLESS_MATERIAL` is, in its WGSL and SPIR-V, the program
version 5 compiled. Programs compiled against version 5 are refused at registration, as any other version is: a record
program of version 5 reads records of 736 bytes, and the table now holds them at 1,024.

- `MaterialRecord` grew from 736 to 1,024 bytes (`MaterialRecordBytes`). After `textures` it holds `parameters`, the
  program's own block (at most `MaterialRecordParameterBytes`, 208; `NoMaterialParameters` for a program that declares
  none), and `reserved`, which holds every program's record to the one size.
- `MaterialTextureSlots` ends in `parameterTextures`, a slot for each of the program's own textures at bindings
  `MaterialParameterBindingStart` (7) to 22 (`MaterialParameterTextureCount`, 16).
- New: `materialParameterBlock(binding, Type, name)` and `materialParameterTexture(binding, name)`, which declare a
  program's own block and textures so that they compile bound and into a record, and `materialParameters(name)`, which
  reads the block either way ([a program's own parameters](#a-programs-own-parameters-in-a-record)). Macros, as the
  accessors of version 5 are. Bindings declared directly stay valid and keep bind groups.
- A whole program can be drawn from records: `MaterialProgramOptions.RecordProgram`.
- Version 5 had no shim to remove, and no name is deprecated in this version.

### Version 5

#604: a material can be read from a record. Nothing a version 4 shader names changed or moved, and a program compiled
against version 5 without `PARADISE_PBR_BINDLESS_MATERIAL` is, in its WGSL and SPIR-V, the program version 4 compiled;
programs compiled against version 4 are still refused at registration, as any other version is.

- New: the accessors `materialUniforms()`, `materialExtendedUniforms()` and `materialTexture(name)`
  ([reading a material](#reading-a-material-bound-or-from-its-record)). The stock headers read the material through
  them. Direct reads of `material`, `materialExtended` and the texture bindings stay valid and keep bind groups.
- New, under `PARADISE_PBR_BINDLESS_MATERIAL`: `MaterialRecord`, `MaterialTextureSlots`, the bindings
  `materialRecords` (group 2, binding 0) and `materialTextures` (binding 63) in place of the material's block and
  textures, `selectMaterialRecord`, and in `pbrInstancing.slang` `MaterialRecordLocation`, `RecordVertexOutput`,
  `RecordFragmentInput` and `pbrTransformVertexRecord`.
- A `SlangSurfaceShader` item takes `Bindless="true"`, which builds the surface's record programs
  (`Shaders.<Name>.bindless` and one for each variant).
- The version 4 shims (`clusterMasks` and `frame.lightMasks`) are removed: read a froxel's lights through
  `froxelAt`, `froxelLightCount` and `froxelLight`, and the frame's through `sceneLightCount()` and `sceneLight(i)`.
- No name is deprecated in this version.
- Since #621, with no new version: a frame draws more than 32 decals, and `shadePbrCore` and `shadeSurface` walk the
  decals of the fragment's froxel, in bound programs and record programs alike. No declaration of the record changed:
  `decals` holds as many elements as the frame has decals, `froxelLights` holds the decals' sets after the lights'
  records, which stay where they were, and `decalFrame.settings.y` and `.z`, unused until now, say where those sets
  are and whether they hold lists. A shader should not read any of it. A program compiled against version 4 is
  refused as before; one compiled against version 5's headers before #621, which no release carried, draws the
  first 32 decals of a frame that has more, and rebuilt it draws them all.
- Since #593 `shadePbrCore` and `shadePbrCoreMasked` take from a dielectric's diffuse what its reflection returns, so no
  surface returns more than it receives. Every program that calls them draws bright dielectrics darker toward their
  rims. No declaration changed, so this is not a new version.
- Added since, with no new version (#605): `MaterialDiffuseTransmission`, the bit of `material.extensions` for
  `KHR_materials_diffuse_transmission`, which any program may test. The stock programs have translucent variants that
  shade the extension, compiled with `PARADISE_PBR_DIFFUSE_TRANSMISSION`. What the define adds
  (`PbrSurface.diffuseTransmission` and `diffuseTransmissionColor`, the `materialDiffuseTransmission` block at group 2
  binding 44 and `materialDiffuseTransmissionTexture` at 43) is not part of the API yet: no game program is compiled
  with the define, and a program without it is compiled from the declarations it had. The block and the texture are in
  no record and behind no accessor, so the define does not go with `PARADISE_PBR_BINDLESS_MATERIAL`: a translucent
  material keeps its bind group on the GPU-driven path.
- Since #583, with no new version: how many shadow views a frame plans is the host's to say, `ShadowFeature.ViewBudget` (384 by
  default), and `MaxShadowViews`, the most any budget can be, is 4,096 where it was 384. Its declaration is the one it
  was, and no table or buffer of the engine is sized by it: a shader that bounds a view index by it stays right, and one
  that sizes a table by it gets a longer one. New: `shadowViewCount()`, the views this frame planned, from
  `frame.shadowFilter.w`, unused until now. A light's views are still `light.shadowAtlas.y` of them from
  `light.spotAngles.z`. A program compiled against version 4, as every one a release carried is, is refused as before; one
  compiled against version 5's headers before #583 that bounds by the constant stops at 384 views until it is rebuilt.

### Version 4

#553, step 2: the Forward+ froxel light sets are exact at any number of lights, not two mask words, and a frame
shades more than 64. Programs compiled against version 3 are refused at registration: binding 3 of group 1 holds
records of four words and lists now, and `FrameUniforms` ends in `lightSets` where it held `lightMasks`.

- Group 1, binding 3 is `froxelLights` (`froxelLights.slang`), where it was `clusterMasks`, two mask words a
  froxel. It holds a record for each froxel (two mask words for its slots below 64, then where the list of its
  slots from 64 up starts, and how many it holds), then the lists, 16-bit light slots in ascending order; read it
  through the accessors, as its layout may change again when the limit rises. It is still one storage buffer, so
  no program's count changes.
- A froxel's set holds every light a fragment in it shades: its point and spot lights and every directional
  light, which the masks left out and `frame.lightMasks` added.
- `FrameUniforms.lightMasks` (the directional and the live slots, 64 bits each) is gone. `lightSets`
  (`FrameLightSets`) in its place names the lowest directional slot (`sun`), whose direction the sky's reflection
  takes, and says whether a froxel's set may hold a list this frame (`lists`) and where the slots past the masks
  run without clustering (`everyFirst`, `everyEnd`).
- `MaxSceneLights` is 1,024, where it was 64: the most any frame may shade. A frame's own count is
  `sceneLightCount()`, up to the host's `PbrRenderer.LightBudget` (256 by default); loop to that.
- New: `froxelAt`, `froxelLightCount`, `froxelLight` and `sceneLightCount`. A shader that calls `shadePbrCore`
  or `shadeSurface` needs no change.
- Each old name is a deprecated shim in this version, which builds the old masks (below 64):

  | Version 3 | Version 4 |
  | --- | --- |
  | `clusterMasks[2 * f + w]` | `froxelLight(f, n)` for n below `froxelLightCount(f)`, f from `froxelAt(pixel, viewDepth)`: the point and spot lights among them |
  | `frame.lightMasks.xy` | the slots i below `sceneLightCount()` where `sceneLight(i).positionAndType.w < 0.5` |
  | `frame.lightMasks.zw` | the slots below `sceneLightCount()` |

- The version 3 shims (`material.uvOffsetScale` and `material.uvRotation`) are removed.
- Added since (#579): `PbrSurface`'s fields for the glTF material extensions, under
  `PARADISE_PBR_LAYERED_MATERIAL` ([layered programs](#layered-programs)). A program without the define is compiled
  from the same declarations as before, so this is not a new version.
- Added since, with no new version: [the extended material](#the-extended-material) (#578). The engine now keeps
  group 2 from binding 32 up, so a game program that binds there is refused at registration: move its bindings to
  7 to 31.
- Since #591 the stock path applies the extensions' textures to `PbrSurface`'s fields in the extended variant. A surface
  that applied one itself should stop. No declaration changed, so this is not a new version.
- Added since, with no new version: [where a material's textures are read](#where-a-materials-textures-are-read) (#590).

### Version 3

#571: the material block's next layout, which the glTF material extensions' shading and the material features
are written against. Programs compiled against version 2 are refused at registration: `MaterialUniforms` grew
from 128 to 352 bytes and its fields moved. Group 2's bindings did not move; a game's own still start at 7.

- Every stock texture is sampled through a transform of its own (glTF's `KHR_texture_transform`), where only the
  base color had one: `material.baseColorUv`, `metallicRoughnessUv`, `normalUv`, `occlusionUv` and `emissiveUv`,
  each a `UvTransform`, the 2x3 matrix its offset, rotation and scale compose to, applied by `transformUv(t, uv)`
  or `transform<Texture>Uv(uv)`. `sampleNormal(texcoord, ...)` applies the normal texture's. An identity transform
  samples exactly what version 2 sampled.
- The values that rode in spare lanes have names: `material.transmissionFactor` (was `emissiveFactor.w`),
  `material.alphaCutoff` (was `uvRotation.y`) and `material.alphaMasked`, 1 for an alpha-masked material (was
  `uvRotation.z`). `emissiveFactor` is a `float3`.
- New: the factors of `KHR_materials_clearcoat` (`clearcoatFactor`, `clearcoatRoughnessFactor`,
  `clearcoatNormalScale`), `_sheen` (`sheenColorFactor`, `sheenRoughnessFactor`), `_anisotropy`
  (`anisotropyStrength`, `anisotropyRotation`), `_specular` (`specularFactor`, `specularColorFactor`), `_ior`
  (`ior`) and `_iridescence` (`iridescenceFactor`, `iridescenceIor`, `iridescenceThicknessMinimum`,
  `iridescenceThicknessMaximum`), with glTF's defaults where a material does not use one, and `extensions`, a bit
  for each that it does (`MaterialClearcoat` to `MaterialIridescence`). The stock shading reads none of them yet.
- The two old fields are deprecated shims in this version, properties that read the new ones:

  | Version 2 | Version 3 |
  | --- | --- |
  | `material.uvOffsetScale` (xy offset, zw scale) | `material.baseColorUv`, applied by `transformBaseColorUv(uv)` |
  | `material.uvRotation.x` (rotation) | `material.baseColorUv` |
  | `material.uvRotation.y` (alpha cutoff) | `material.alphaCutoff` |
  | `material.uvRotation.z` (1 when masked) | `material.alphaMasked` |

  The shims do not reproduce a mirrored transform (a negative scale): they read the scale as the matrix's column
  lengths, never negative, and the rotation from the second column, which a negative scale turns by half a turn. A
  shader that applies its own transform from them draws a mirrored `KHR_texture_transform` unmirrored; one that
  calls `transformBaseColorUv` draws it as the stock path does.
  `material.emissiveFactor.w` has no shim, the field being a `float3`: read `material.transmissionFactor`.
- The version 2 shims (`frame.sceneLights` and the shadow-view arrays) are removed.

### Version 2

What #547 left, the first version a program records. Programs compiled before it record no version and are
refused at registration.

- The lights and shadow views left `FrameUniforms` (49,616 B to 464 B) for one storage buffer, `frameLights`
  (group 1, binding 9), read through accessors. Each old name is a deprecated shim in this version:

  | Version 1 | Version 2 |
  | --- | --- |
  | `frame.sceneLights[i]` | `sceneLight(i)` |
  | `mul(frame.sceneLightShadowMatrices[v], float4(p, 1))` | `shadowViewClip(v, p)` |
  | `frame.shadowViewRects[v]` | `shadowViewRect(v)` |
  | `frame.shadowViewData[v]` | `shadowViewData(v)` |
  | `frame.shadowViewDepth[v]` | `shadowViewDepth(v)` |

- `frame.shadowFilter.z` is the `frameLights` element of shadow view 0.
- `frameLights` costs a storage buffer in every stage that shades: a custom instanced material now has room
  for one storage buffer of its own within WebGPU's default of eight, where it had two.
- `PARADISE_PBR_SHADER_API` and the `ShaderApi` attribute on `material` are new.

### Version 1

The headers before #547, which defined no version: the lights and shadow views were arrays in
`FrameUniforms` (`sceneLights`, `sceneLightShadowMatrices`, `shadowViewRects`, `shadowViewData`,
`shadowViewDepth`).
