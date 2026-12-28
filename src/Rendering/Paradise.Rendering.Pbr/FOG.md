# Fog and volumetric lighting

> Sample commands in this document run from [ParadiseSamples](https://github.com/ParadiseEngine/ParadiseSamples), which now owns the sample applications.

Enable fog per scene; the process-wide `rendering.fog` switch can disable it independently:

```csharp
scene.Fog = new PbrFog
{
    Enabled = true,
    Density = 0.02f,
    HeightFalloff = 0.2f,
    BaseHeight = 0f,
    Color = new Vector3(0.2f, 0.25f, 0.3f),
    LightScattering = true,
    Albedo = new Vector3(0.9f),
    Anisotropy = 0.3f,
    MaxDistance = 60f,
};
```

Density is extinction per meter. Height fog density decays exponentially above `BaseHeight`;
`HeightFalloff = 0` produces homogeneous fog. `Color` is constant linear in-scattered radiance.
`Albedo` controls direct-light scattering, and anisotropy selects the Henyey–Greenstein phase:
zero scatters isotropically, positive values favor looking toward a light. Directional, point,
and spot lights use the scene's attenuation and shadow maps. Volume shadows use hardware PCF
at each sample point, without surface-normal/depth offsets or the raster surface's wide
soft-shadow filter. `LightScattering = false` retains height/distance fog with its constant color.

Local media add density inside transformed unit boxes:

```csharp
scene.FogVolumes.Add(new PbrFogVolume
{
    Transform = Matrix4x4.CreateScale(4, 2, 6) * Matrix4x4.CreateTranslation(0, 1, -4),
    Density = 0.1f,
    Albedo = new Vector3(0.7f, 0.85f, 1f),
});
```

The box occupies [-0.5,+0.5] on each local axis before transformation. Overlapping boxes add
extinction and combine their scattering albedos by density. Global density can be zero to draw
local media alone. Non-finite, singular or projective transforms are rejected. Non-finite color and
albedo components become zero; albedo is clamped to [0,1].

A frame's fog holds up to `PbrRenderer.FogVolumeBudget` volumes: 256 by default, 1,024
(`PbrFogVolume.MaxPerScene`) at most, the first of `scene.FogVolumes`. The rest hold no fog;
`PbrRenderer.LastDroppedFogVolumes` counts them and the first frame that leaves any out logs a
warning (before #621 a 17th volume threw). Light culling assigns the volumes to its light grid, so
a sample tests the volumes near it rather than every one: a froxel's volumes for a cell of the
froxel grid, and a screen tile's for a marched pixel, whose ray the grid's depths do not bound.
With `rendering.lightCulling` off every sample tests every volume, and the fog is the same.

Fog integrates front to back into HDR before temporal AA, bloom, and tone mapping. The
near-plane ray origin is used for orthographic cameras; perspective rays originate at the
camera. Geometry depth stops integration at opaque surfaces; sky rays stop at `MaxDistance`.
`StartDistance` provides a clear region near the viewer. This is single scattering without
multiple scattering. When enabled, TAA accumulates the fogged HDR scene. Blended surfaces use
opaque depth; their per-layer fog distances are not resolved independently.

That matters most for water: a ray through a blended water plane would gather fog down to the
bed, and height fog is densest there. `FloorHeight` sets a height below which the medium holds
no fog, so with it at the water level a ray stops gathering where it crosses the surface. It
clips local volumes too, and from a camera below it only the stretch above the floor fogs. Null,
the default, has no floor.

The default is disabled and incurs no fog pass or fog GPU resources.

`Integration` chooses how the medium is integrated: in a froxel grid, the default, or by a
per-pixel ray march. Each is its own render feature, `FroxelFogFeature` and `RayMarchFogFeature`,
behind the one `rendering.fog` switch; a frame runs whichever its scene asks for. They share the
medium (`FogMedium`: settings, local volumes, their buffers and the lighting group) and the
shader includes `Common/fogUniforms.slang` and `Common/fogMedium.slang`.

## Froxel grid (default)

The medium is lit once per cell of a camera-aligned grid, as Unreal and Frostbite do, so fog costs
what the grid costs rather than what the resolution does:

```csharp
scene.Fog = scene.Fog with
{
    StartDistance = 130f,
    MaxDistance = 320f,
    Froxels = new PbrFroxelGrid(160, 90, 64), // the default
    TemporalBlend = 0.9f,                     // the default
};
```

Three passes:

1. `Fog.Froxels.Scatter` (compute) gives every cell its extinction and the light it scatters toward
   the eye: height fog, local volumes, the floor, and with `LightScattering` the shadowed
   directional light plus the point and spot lights the Forward+ light grid lists for the cell's
   tile and depth. The grid reuses the light grid; it does not bin lights of its own. The local
   volumes come from the same froxel: the ones whose boxes reach it, or every volume where the
   cell lies outside the light grid's depths.
2. `Fog.Froxels.Accumulate` (compute) walks each column of cells front to back, storing the light
   gathered and the transmittance left at every slice.
3. `Fog.Froxels.Apply` reads that volume once per pixel, trilinearly, at the distance of the
   opaque surface (or `MaxDistance` for sky).

The grid's slices span `StartDistance..MaxDistance` along each ray, not the camera's near..far,
so cells sit where there is fog: set the two to where the scene's fog actually is. Slices crowd
toward the start (`distance = start + range·s²`), where a froxel is narrowest. The grid is three
Rgba16Float 3D textures of the given size (two alternating scattering grids and the accumulated
one): 7.4 MB each at the default. Each axis is clamped to 1–512. Half floats cannot hold the
extinction of very dense height fog, so a cell caps it (and, for bright light, lowers it further)
where the cell is already opaque within millimetres: dense fog saturates to its colour, as the
march's 32-bit result does.

Each frame samples every cell at a different point inside it and blends the result with the
previous frame's grid, reprojected through the previous camera, by `TemporalBlend` (clamped to
[0, 0.98]). The blend hides the grid's low resolution; zero samples cell centres without history,
and higher values smooth more while letting lighting changes trail. History restarts on
`PbrScene.TemporalHistoryVersion`, a new grid, a new start or end distance, and whenever a frame
ran without froxels. `FroxelFogFeature.HistoryReady` says whether the current frame blended.

What the grid gives up: local volumes and the floor are sampled at cell points rather than
clipped exactly, so a box thinner than a cell flickers into the average rather than holding its
exact extinction; shadow and light-range edges are as sharp as a cell; and light that changes
faster than the blend trails it. `Steps` is unused.

On an Apple M3 Max, ParadiseTown's zoomed-out island at 3200×1800 (a 1600×900 window on Retina)
measured about 0.5 ms for froxel haze with light scattering (0–0.9 ms across windows), against
12–14 ms for the march with scattering and 0.4–0.8 ms for the march without it (8 steps; medians
of 120-frame windows against neighbouring windows with `rendering.fog` off, so thermal drift
falls on both sides). The froxel cost follows the grid, so a 1600×900 target costs the same.

## Per-pixel march

`Integration = PbrFogIntegration.RayMarch` runs `Fog.Integrate` instead: every pixel marches
`Steps` samples (clamped to 1–128) from `StartDistance` to the surface it sees, lighting each.
Ray–box intersections preserve thin-volume extinction even between samples, and shadows are
resolved per pixel. Height density and lighting use midpoint samples; more steps improve rapidly
varying density and shadow detail. Local lighting is approximated at the segment midpoint.

A pixel clips the volumes binned to its 32-pixel screen tile: those whose boxes a ray through the
tile can cross at any depth, before the camera's near plane and past its far plane too. It keeps
the clipped intervals of the first 16 of them and clips the ones past 16 again at every step, so
a tile that sees many volumes pays for them at each step.

Cost scales with pixels, steps, lights and the local volumes a tile sees: a Retina window pays four times what the
same window pays at 1×. Use it for fog that covers a small part of a modest target, or that needs
exact thin-box extinction or per-pixel shadow edges.

## Run the sample

The Cornell room includes height fog and a local floor volume with `--fog`. Add `--taa` to
accumulate the final HDR scene; `--no-gi` isolates direct volumetric lighting from probe GI:

```sh
dotnet run --project src/Paradise.Rendering.Sample -- --gi-demo --fog --taa --no-gi
```

For reproducible captures, append `--static-lights --size 640x480 --headless 80 --screenshot fog.png`.
Add `--features -rendering.fog` for the matching fog-disabled view. For performance comparisons,
build with `-p:ParadiseProfiling=true`, then run with `--no-build` and append `--bench`.
Compare GPU idle-to-idle frame totals; per-pass timestamps overlap on Apple GPUs.

On an Apple M3 Max, the command above at 640×480 with the 48-step march measured 4.18 ms with
fog versus 2.68 ms with the fog switch disabled (60 measured frames after 20 warm-up frames), before
froxels became the default. These are sample-specific frame totals, not a general performance
guarantee.

## Validation

`FroxelFogTests` hold the grid to Beer–Lambert and to the march: opaque depth for both
projections, lit scattering, shadows, the floor, history that converges for a still view,
reprojects for a moving one and restarts when it should, resizing, clamped settings and
steady-state allocation. The fifteen `FogTests` cover the march: phase normalization,
Beer–Lambert attenuation, height falloff, opaque depth and infinite-far projection,
thin/rotated/overlapping volumes, input validation, all three light types' shadow maps, coarse
shadow-map bias, AA/bloom ordering, resizing and feature switches. `FroxelVolumeTests` compares the
volumes' froxel and tile sets with their CPU twin and fogs of up to 300 volumes, on both
integrations, from the sets and without them. Run them with:

```sh
dotnet run --project src/Rendering/Paradise.Rendering.Pbr.Test -f net11.0 -- --treenode-filter '/*/*/FroxelFogTests/*' --maximum-parallel-tests 1
dotnet run --project src/Rendering/Paradise.Rendering.Pbr.Test -f net11.0 -- --treenode-filter '/*/*/FogTests/*' --maximum-parallel-tests 1
```

Set `PARADISE_FOG_ARTIFACTS` to a directory to save thin-volume, scattering and shadowed/unshadowed GPU captures.
