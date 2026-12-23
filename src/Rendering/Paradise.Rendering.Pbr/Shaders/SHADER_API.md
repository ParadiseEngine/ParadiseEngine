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
| `surface.slang` | `PbrSurface`, `resolvePbrSurface`, `resolvePbrSurfaceUnmasked`, `shadeSurface`, `shadeSurfaceMasked`, `sampleNormal` |
| `shading.slang` | `shadePbrCore`, `shadePbrCoreMasked` |
| `uniforms.slang` | `VertexInput`, `VertexOutput`, `FragmentInput`, `DrawUniforms` and its binding `draw`, `clusterMasks` |
| `material.slang` | `MaterialUniforms` and its binding `material`, the six standard texture and sampler bindings (`baseColorTexture`, `baseColorSampler`, `metallicRoughnessTexture`, `normalTexture`, `occlusionTexture`, `emissiveTexture`), `UvTransform`, `transformUv`, `transformBaseColorUv`, `transformMetallicRoughnessUv`, `transformNormalUv`, `transformOcclusionUv`, `transformEmissiveUv`, the `extensions` bits (`MaterialClearcoat`, `MaterialSheen`, `MaterialAnisotropy`, `MaterialSpecular`, `MaterialIor`, `MaterialIridescence`), `materialCovers`, `materialCoverageAlpha`. Under `PARADISE_PBR_EXTENDED_MATERIAL` only, [the extended material](#the-extended-material): `ExtendedMaterialUniforms` and its binding `materialExtended`, the ten `material…Texture` bindings, and the bits of `materialExtended.textures` (`MaterialClearcoatTexture` to `MaterialHeightTexture`) |
| `lighting.slang` | `FrameUniforms` and its binding `frame`, `SceneLight`, `sceneLight(i)`, the shadow-view accessors `shadowViewClip`, `shadowViewRect`, `shadowViewData` and `shadowViewDepth`, `getDistanceAttenuation`, `getSpotAttenuation`, `sampleSceneLightShadow`, `PI`, `MaxSceneLights`, `MaxShadowViews` |
| `pbrInstancing.slang` | `instanceDraws`, `visibleInstances`, `InstancedFragmentInput`, `pbrInstanceSlot`, `pbrTransformVertexInstanced`, `pbrInstanceDraw` |
| `surfaceShader.slang` | The entry point of a surface shader (a `SlangSurfaceShader` item), which includes `pbrCore.slang`: `SurfaceInput`, `SurfaceVertex`. The shader itself defines `void surface(SurfaceInput, inout PbrSurface)` and, optionally, `void displace(inout SurfaceVertex)`, which the generated programs call |
| `materialParameters.slang` | The annotations a generated parameters type reads from a game's own uniform fields: `[Range(min, max)]`, `[Default(x)]` to `[Default4(x, y, z, w)]` (`RangeAttribute`, `DefaultAttribute` to `Default4Attribute`) |

A game's own bindings stay in group 2 from binding 7 (`MaterialResourceCache.StandardMaterialEntryCount`)
to 31: the engine keeps 32 and up (`MaterialResourceCache.ReservedMaterialBindingStart`), and registration
refuses a program that binds there. The record also lists the bindings of groups 0, 1 and 3 that a game program shares with the built-in
one and the structs behind them: a shader should not read those, but a compiled program carries their
layout, so a change to one is a new version as well.

## The extended material

The textures of the glTF material extensions and of the material features (detail, height, triplanar mapping)
take a program past WebGPU's default 16 sampled textures a stage, so only a second variant of a program declares
them, compiled from the same source with `PARADISE_PBR_EXTENDED_MATERIAL` defined. The build makes that variant of
every surface shader, and a material draws through it where it has such a texture or feature and the device allows
enough textures (`PbrRenderer.SupportsExtendedMaterials`). A surface shader therefore guards what reads them, and
draws from the factors otherwise:

```slang
void surface(SurfaceInput input, inout PbrSurface s)
{
    float coat = material.clearcoatFactor;
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
    coat *= materialClearcoatTexture.Sample(baseColorSampler, transformUv(materialExtended.clearcoatUv, input.texcoord)).r;
#endif
    // ...
}
```

A texture the material lacks is white, or a flat normal map; `materialExtended.textures` says which it has. Only the
main pass has the variant: the depth, shadow and motion passes compile the surface without the define, so its opacity
and its `displace` hook must not depend on these names. A surface declares the same bindings of its own in both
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

## Deprecated names

When a version replaces a name and the old one can still be written in terms of the new, the old name stays
for that version as a shim marked `[deprecated("shader API N: <old> is <replacement>")]`, and the next
version removes it. A shader that uses one compiles, draws what its replacement draws, and builds with a
warning at the use's file, line and column that names the replacement:

```
Shaders/water.slang(25,33,25,46): Slang warning SLANG31200: use of deprecated declaration: uvOffsetScale has been deprecated: shader API 3: material.uvOffsetScale is material.baseColorUv, applied by transformBaseColorUv(uv)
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
- Added since, with no new version: [the extended material](#the-extended-material) (#578). The engine now keeps
  group 2 from binding 32 up, so a game program that binds there is refused at registration: move its bindings to
  7 to 31.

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
