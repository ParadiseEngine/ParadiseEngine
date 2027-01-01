# Paradise.Rendering.Pbr.Benchmarks

Measures `PbrRenderer` on a large instanced scene, comparing the CPU path with the GPU-driven path
(`PbrVisibilitySettings.GpuDriven`), with and without occlusion and multi-draw (#457). The scene has a
ground plane and up to 50,000 instances of 200 meshes, each with three levels of detail, using eight
materials and lit by a shadowing sun with four cascades. It renders headless at 1280x720, on Dawn or on the
native Vulkan backend (#479). Options turn on the features a game ships with (SSAO, soft and contact
shadows, TAA, bloom, probe GI, SSR, ray-traced AO, fog), add point lights, and break each row down by
pass and CPU phase, so a change to the renderer can be measured where it lands (#506). Scenarios add the
workloads the optimization items of #517 act on, each with the options that measure it (see
[Scenarios](#scenarios-the-optimization-items-of-517)).

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 50000 --moving 500 --only multi-draw
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --backend dawn,dawn-vulkan,vulkan
```

Options:

| Option | Meaning | Default |
|---|---|---|
| `--instances` | Comma-separated instance counts | `12500,25000,50000` |
| `--meshes` | Number of distinct meshes | `200` |
| `--frames` | Frames measured | `60` |
| `--warmup` | Frames rendered before measuring | `10` |
| `--moving` | Instances moved each frame | `0` |
| `--size` | Resolution, `WxH` | `1280x720` |
| `--only` | Run only configurations whose name contains this text | all |
| `--backend` | Comma-separated backends: `dawn` (Dawn's default API), `dawn-vulkan`, `dawn-d3d12`, `dawn-metal`, `vulkan` (the native backend) | `dawn` |
| `--with` | Comma-separated scene features to turn on: `ssao`, `soft-shadows`, `contact-shadows`, `taa`, `bloom`, `gi`, `ssr`, `rtao`, `fog`, `motion-vectors`, `regroup` (`PbrInstancing.PackAndRegroup`), `extended-materials` (a texture in every extension and feature slot, drawn through the extended programs, #578), `layered-materials` (a specular strength and an IOR on every material) `coated-materials` (a clear coat), `sheen-materials`, `anisotropic-materials` and `iridescent-materials`, each drawn through the layered programs (#579), `detail-materials` (a detail color and a detail normal map on every material), `triplanar-materials` and `parallax-materials` (a height map searched in 16 steps), each drawn through the extended programs (#590), `coat-texture-materials` (a clear coat whose strength and roughness a texture scales, #609), `mixed-materials` (by turns none of these, detail maps, a textured clear coat, and a sheen with every extended texture), `translucent-materials` (half of every material's diffuse light let through, drawn through a translucent program: the narrow one alone, the one with every lobe beside `sheen-materials`, the extended ones beside `extended-materials` or a feature, #605), `submission-order` (`PbrInstancing.OrderByProgram` off, which is on by default, #613), `sorted-instances` (the field's instances come kind by kind, as a scene that is already in order), or `all`, which is every one but `regroup`, `submission-order`, `sorted-instances` and the options that end in `-materials`. May be given more than once | none |
| `--depth-priming` | `PbrVisibility.DepthPrimingEnabled` | `true` |
| `--point-lights` | Point lights reaching the visible field, on a grid 20–100 m ahead of the camera | `0` |
| `--shadowed-lights` | How many of `--point-lights` cast shadows | `0` |
| `--off-screen-lights` | Point lights behind the camera, whose range reaches no visible pixel | `0` |
| `--spot-lights` | Spot lights 6 m above the field, 25–95 m ahead of the camera, pointing down | `0` |
| `--shadowed-spot-lights` | How many of `--spot-lights` cast shadows | `0` |
| `--share-shadow-atlas` | `ShadowFeature.ShareAtlas`: lights the atlas has no room for at full resolution are lowered together rather than dropped | `false` |
| `--shadow-views` | `ShadowFeature.ViewBudget`: the most shadow views a frame plans, up to 4,096 ([below](#shadow-views-beyond-384-583)) | `384` |
| `--shadow-atlas` | `ShadowFeature.AtlasSize`: 4096 holds 1,024 of the smallest tiles and 8192 holds 4,096 | `4096` |
| `--dark-lights` | The percentage of the point and spot lights whose intensity is zero, spread evenly through the scene's list ([below](#lights-of-zero-intensity)) | `0` |
| `--dof` | Depth of field with this `PbrDepthOfField.MaxRadiusPixels`, focused 60 m ahead ([below](#depth-of-field-samples-by-radius)) | off |
| `--dof-lens` | `fast`, 300 mm at f/0.5, blurs nearly all of the field by the whole radius; `normal`, 50 mm at f/2.8, leaves nearly all of it in focus | `fast` |
| `--highlights` | Emissive spheres 5–20 cm across over the visible field, far brighter than white; they lower the tonemap's exposure to 0.3 | `0` |
| `--light-field` | How many times larger each side of the point and spot lights' grids is, at least 1 | `1` |
| `--decals` | Decals 2.5 m across projected down onto the field, on a grid 20–100 m ahead of the camera, four tints by turns (#621) | `0` |
| `--fog-volumes` | Local fog volumes 5 m across standing on the field, on the same grid; they turn the fog on, as `--with fog` does (#621) | `0` |
| `--fog-integration` | `froxels`, the fog's grid, or `march`, a march a pixel (`PbrFog.Integration`) | `froxels` |
| `--skinned` | Skinned characters 30–130 m ahead of the camera: 4,753 vertices and 16 joints each, every one posed each frame through a palette of its own | `0` |
| `--skinned-off-view` | The percentage of `--skinned` that stands out of the camera's view, spread evenly through the grid: in turn 15–55 m behind the camera and 150–190 m beside the field (#541) | `0` |
| `--transparent` | Alpha-blended spheres 30–130 m ahead of the camera | `0` |
| `--debris` | Objects 5–20 cm across over the whole field, most of them a few pixels or less on screen | `0` |
| `--levels` | Levels of detail each of the field's meshes has, level 0 included, 1 to 6 | `3` |
| `--lod-error` | The field's levels carry their geometric errors and are chosen by them, against this many pixels (`PbrLod.MaxErrorPixels`, [below](#levels-by-error-and-culling-by-size-646)); `0` draws level 0 everywhere | their authored screen sizes |
| `--render-scale` | `PbrUpscaling.Scale`: 1 to 4, or `native`, `quality`, `balanced` or `performance` ([below](#render-scale-654)) | `1` |
| `--upscaling` | `PbrUpscaling.Filter`, what rebuilds the output at a lower render scale: `temporal` or `stretch` ([below](#render-scale-654)) | `temporal` |
| `--min-pixels` | `PbrVisibility.MinScreenPixels`: the camera leaves out instances smaller than this | `0` |
| `--min-texels` | `PbrVisibility.MinShadowTexels`: each shadow view leaves out casters smaller than this many of its texels | `0` |
| `--sun-elevation` | The sun's height over the horizon, in degrees | the scene's own, 63 |
| `--materials` | Materials the field's meshes take in turn; with as many as `--meshes`, every mesh has its own ([below](#many-materials-on-the-gpu-driven-path-604)) | `8` |
| `--material-records` | `PbrVisibility.MaterialRecords`: `auto` reads the GPU-driven path's materials from records where the groups hold at least `--material-record-threshold` of them, `on` always, `off` binds a group for each (`true` and `false` are `on` and `off`) | `auto` |
| `--material-record-threshold` | `PbrVisibility.MaterialRecordThreshold`: the distinct materials from which `auto` reads records | `64` |
| `--gi-probes-per-frame` | `PbrGi.ProbesPerFrame` with `--with gi`; `0` traces the whole volume every frame | `0` |
| `--features` | Engine switches for the run, as `FeatureOverrides.Parse` reads them, such as `-rendering.depthNormalPrepass` | none |
| `--passes` | `true` prints, under the table, each pass's median GPU ms and each CPU phase's median ms for every row | `false` |
| `--report` | `true` prints, under each row, `PbrRenderer.LastPathReport` of its last frame: what stays off the GPU-driven path and why, each pass's calls by path and the pipelines it binds, the runs and their breaks, and the draws culled by view and reason, which the GPU counts for such a run alone ([below](#what-stays-off-the-gpu-driven-path-in-mixed-524)) | `false` |
| `--series` | A pass name (`Main`), or a CPU phase as `cpu.Compile`, whose time is printed for every measured frame under its row | none |
| `--repeat` | Measures each row this many times, each with a renderer of its own | `1` |
| `--out` | Saves each row's last frame there as `.png` and `.raw` | none |
| `--pipeline-cache` | Where both backends keep compiled pipelines between runs (`dawn` and `vulkan` under it), or `off` | the renderers' own, a per-user directory |
| `--pipeline-creation` | `parallel`: Dawn builds a pipeline when a stream first binds it, several at a time; `sync`: in the call that creates it, as before #566 (`WebGpuRendererOptions.ParallelPipelineCreation`) | `parallel` |
| `--skip-shader-optimizations` | `true`: Dawn's D3D12 backend compiles shaders without optimizing them (`WebGpuRendererOptions.SkipShaderOptimizations`), for development builds ([below](#skipping-shader-optimizations-566)) | `false` |
| `--dxc` | `true` or `false`: the compiler Dawn's D3D12 backend hands its HLSL to, DXC or FXC (`WebGpuRendererOptions.UseDxc`). | the library's own choice: DXC where it has it |
| `--trace-geometry` | `load` builds the scene's trace hierarchies with the scene (`PbrRenderer.BuildTraceGeometry()`), so the first frame that traces sees all of it; `frames` builds them on workers from that frame and joins them over the frames after it (#540). Probe GI starts over in the first frame that traces the whole scene (#548), so in a `frames` run the probes are k frames younger than in a `load` run, k being the frames the joining took, and otherwise the same | `frames` |
| `--software-adapter` | `true` measures a backend that runs on a software adapter (WARP, lavapipe, SwiftShader). Without it the tool stops with the adapter's name and exit code 2, so a table is never measured on one unnoticed (#595) | `false` |
| `--diff A B` | Compares the frames two `--out` runs saved, pixel by pixel, and writes the difference beside B. Given alone | |
| `--light-grid [counts]` | Prints what the light grid's froxels would hold with that many point and spot lights (`63,256,1024,4096` when left out), without drawing anything ([below](#lights-beyond-64-what-the-froxels-would-hold-553)). Given alone | |
| `--volume-grid` | Prints what the light grid's sets hold of `--decals`' and `--fog-volumes`' boxes, without drawing anything ([below](#decals-and-fog-volumes-in-the-froxels-what-the-sets-hold-621)). Given alone | |
| `--scenario` | Comma-separated [scenarios](#scenarios-the-optimization-items-of-517), or `all`. Options given with it override the scenario's own; `--with` adds to them | none |

The first renderer of each backend prints the adapter it runs on, as
`Dawn (D3D12) adapter: Dawn on D3D12, <name>, driver <driver>, Discrete, hardware`: its backend, name, driver,
type and whether it counts as software (`IRenderer.Adapter`). The line comes from the renderers the run measures,
not from one made to ask, which would shorten the Start it measures; for Dawn it therefore stands above the
backend's first row. Quote it with any table taken from a run.

Every frame starts with the GPU idle. Each column is a median over the measured frames:

| Column | What it measures |
|---|---|
| Engine | The renderer's own CPU work: extraction, feature setup, graph compile and uploads |
| Submit | Encoding the frame and handing it to the driver |
| Frame | Wall time until the GPU has finished |
| Pass sum | The passes' GPU intervals added up (`ReadPassTimings`), for comparing rows; not the frame's GPU time. Passes can overlap, and on Dawn's Metal backend the sum came to 217.88 ms against a 17.12 ms frame (#487). Before #526 this column was called GPU passes |
| GPU frame | The frame's GPU time, from its first graphics pass's start to its last graphics pass's end, read on the graphics queue's clock alone, where the backend gives one: the Vulkan backend. A frame's async compute work (light binning, on a device with a compute-only queue) counts when it runs between two of the frame's graphics passes, which then hold it: it waits for the work before it and the frame's last graphics passes wait for it. `n/a` on Dawn, whose timestamps are not known to share one clock across passes, and on a Vulkan frame whose async work begins before its first graphics pass or may end after its last (#526) |
| Scene calls, Shadow calls | Draw calls in the main pass and in the shadow views |
| Start | Creating the `PbrRenderer` and rendering its first frame until the GPU is done, scene upload excluded: what compiling the pipelines costs, not a median |

Under the table, `Geometry` gives the bytes of vertices and indices of every primitive the scene uploaded.

With `--passes true`, a second table gives each pass's median GPU ms, one column per row of the first
table (passes of the same name in a frame are summed, and a frame that skips a pass counts it as zero),
and a third the median of each `PbrRenderer.LastCpuTimings` phase: `Partition` (scene extraction and
CPU culling), `TraceBuild`, `Setup` (feature setup and pass declaration), `Compile` (graph compile,
which records the draws), `Upload` and `Submit`. Compare passes one by one: their sum is not the
frame's GPU time, and on Dawn's Metal backend it is far from it (#487). GPU pass times can be disturbed
for a few runs at a time, so measure a change with `--repeat`, read `--series` for the pass it touches,
and take the before and after close together.

To check that a change leaves the image alone, save the frames before and after it and compare them:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --frames 20 --warmup 20 --only "CPU path" --backend vulkan --with all --point-lights 48 --passes true --out before
# change the renderer, then the same command with --out after, and
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --diff before after
```

`ParadiseProfiling` is what turns on the CPU phase timings, and Dawn's timestamps; the Vulkan backend
times passes in every build. The GPU-driven rows need an adapter with indirect first instance, without
which the renderer stays on the CPU path. The multi-draw rows also need multi-draw indirect, which Dawn
offers only under its `allow_unsafe_apis`, a renderer's default; the other rows run with it off on both backends. Where the
adapter lacks either one, the tool prints the row with the missing feature instead of numbers. The Vulkan
backend picks the most capable device, or the one `PARADISE_VULKAN_DEVICE` names (`Microsoft` for Dozen).
On Vulkan the frame also uses what the device offers beyond Dawn: here, light binning runs on the async
compute queue.

`--with motion-vectors` turns on `PbrMotionVectors` without a temporal consumer, so the
`MotionVectors.Geometry` pass can be measured alone; `taa` turns it on as well, and `all` includes
it.

## Many materials on the GPU-driven path (#604)

A scene of many materials with a few instances each is what [material records](../../../docs/development/rendering.md#material-records)
are for: bound a group each, every material ends a multi-draw; read from records, none does.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --backend vulkan --only multi-draw --meshes 400 --instances 2000 --materials 400 --passes true --report true --frames 40 --warmup 10
```

`--materials 1` is the same scene with one material, the most there is to gain, and `--material-records off` the bind
groups' path in the same build (`on` in the tables below, which were measured when the switch had two positions and
records were its default). 400 meshes of three levels, 2,000 instances, one shadowed sun, 1280x720, Vulkan backend
with multi-draw and indirect counts on an RX 6900 XT through Mesa's Dozen (WSL2). Medians of alternating runs with their
ranges, 40 frames after 10 warm-up (26 December 2026, 05:14 to 05:41 UTC, 1-minute load 3 to 10 on 12 threads; `main` is
9bf49c9 with the `--materials` option):

| GPU-driven, multi-draw (5 runs) | `main`, 400 materials | records, 400 materials | records off, 400 | `main`, 1 material | records, 1 material |
|---|---:|---:|---:|---:|---:|
| Engine ms | 1.43 (1.41–1.45) | 1.45 (1.40–1.50) | 1.34 (1.30–1.46) | 1.39 (1.32–1.57) | 1.40 (1.21–1.50) |
| Submit ms | 611.4 (574.3–621.6) | 28.6 (26.2–38.2) | 576.3 (573.5–612.1) | 28.9 (26.0–31.5) | 29.3 (26.5–30.8) |
| Frame ms | 838.4 (772.4–852.7) | 41.8 (37.7–58.6) | 794.4 (770.1–840.0) | 41.8 (36.4–45.5) | 42.5 (37.6–46.4) |
| Pass sum, GPU ms | 2.41 (2.40–4.19) | 1.43 (1.42–1.44) | 2.40 (2.38–3.75) | 1.39 (1.37–1.41) | 1.43 (1.43–1.44) |
| `Main`, GPU ms | 0.719 (0.715–1.093) | 0.311 (0.309–0.324) | 0.710 (0.706–1.096) | 0.274 (0.270–0.281) | 0.308 (0.307–0.312) |
| `Main.DepthPrime`, GPU ms | 0.702 (0.699–1.416) | 0.130 (0.129–0.130) | 0.696 (0.693–1.507) | 0.129 (0.128–0.131) | 0.130 (0.128–0.132) |
| Scene calls | 418 | 7 | 418 | 7 | 7 |
| Shadow calls | 132 | 28 | 132 | 28 | 28 |

| GPU-driven, occlusion, multi-draw (3 runs) | `main`, 400 materials | records, 400 materials | records, 1 material |
|---|---:|---:|---:|
| Engine ms | 1.61 (1.43–1.68) | 1.49 (1.27–1.63) | 1.45 (1.32–1.48) |
| Submit ms | 1182.4 (1143.6–1282.5) | 35.7 (35.2–39.8) | 36.6 (36.6–37.2) |
| Frame ms | 1611.8 (1594.5–1820.6) | 51.7 (51.6–59.7) | 52.6 (52.0–53.0) |
| `Main`, GPU ms | 1.088 (1.034–1.324) | 0.311 (0.306–0.315) | 0.309 (0.308–0.312) |
| Scene calls | 836 | 14 | 14 |

- The frame of 400 materials is the frame of one: 7 calls where `main` issues 418 in the main pass and 418 count draws in
  depth priming, and 28 in the shadow atlas where it issues 132, since the draw order no longer sorts by material before
  buffer. `--out` and `--diff` find no pixel that differs between `main` and the records, in either configuration.
- **The factor is Dozen's.** An indirect call costs about 0.6 ms there whatever it draws, which is nearly all of `Submit`;
  a native driver's call costs far less, and what the records save there is not measured here. The renderer's own CPU time
  does not change.
- **A record costs the fragment.** With one material, where there is nothing to gain, `Main` is 12% slower read from
  records (0.274 to 0.308 ms): every texture of the material is reached through the table. Copying the record at the
  selection instead of indexing it at each read measured the same (0.305 against 0.308). That is per fragment, whatever
  the count of materials; what records save is per call.
- Shorter runs mislead here: with 20 frames after 5 warm-up the records' `Engine` read 4.0 ms against `main`'s 1.7, because
  frames that take 40 ms leave the runtime's tiered compiler less time before the measured ones than frames that take
  1.5 s. From 40 frames after 10 they agree, and at 120 after 30 the records' is 1.0 ms.

### From how many materials records pay

`PbrVisibility.MaterialRecords` is `Automatic` by default: records where the GPU-driven groups hold at least
`MaterialRecordThreshold` distinct materials with a record. The same scene over one to eight materials, records on and
off, `--only "GPU-driven, multi-draw"`, 120 frames after 30 warm-up, 5 alternating runs each, medians with ranges
(26 December 2026, 13:31 to 13:43 UTC, 1-minute load 0.6 to 1.4 on 12 threads; no run failed):

`Vulkan adapter: Vulkan, Microsoft Direct3D12 (AMD Radeon RX 6900 XT), driver Dozen, Mesa 27.0.0-devel (git-ccce802877), Discrete, hardware`

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --backend vulkan --only "GPU-driven, multi-draw" --meshes 400 --instances 2000 --materials 2 --material-records on --passes true --report true --frames 120 --warmup 30
```

| Materials | Frame ms, groups | Frame ms, records | Submit ms, groups | Submit ms, records | `Main` GPU ms, groups | `Main` GPU ms, records | Main calls | Shadow calls |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 30.67 (30.10–32.09) | 33.00 (31.61–34.87) | 22.72 (21.79–23.32) | 23.95 (23.41–24.87) | 0.268 (0.267–0.272) | 0.307 (0.306–0.311) | 7 / 7 | 28 / 28 |
| 2 | 59.50 (56.53–65.92) | 31.73 (29.11–35.34) | 44.75 (42.17–48.81) | 23.11 (21.22–25.63) | 0.273 (0.270–0.278) | 0.306 (0.304–0.312) | 14 / 7 | 56 / 28 |
| 3 | 88.43 (87.03–96.01) | 34.80 (30.28–37.64) | 66.61 (63.16–71.51) | 24.77 (21.82–27.07) | 0.274 (0.274–0.281) | 0.309 (0.305–0.310) | 21 / 7 | 84 / 28 |
| 4 | 113.40 (110.64–124.62) | 29.63 (27.96–31.02) | 84.55 (81.62–93.13) | 21.44 (20.18–22.29) | 0.277 (0.274–0.278) | 0.307 (0.306–0.313) | 28 / 7 | 112 / 28 |
| 8 | 217.57 (211.74–227.48) | 30.06 (28.40–31.49) | 165.10 (158.50–169.74) | 22.00 (20.61–23.23) | 0.283 (0.282–0.287) | 0.307 (0.307–0.308) | 54 / 7 | 216 / 28 |

- Read through Dozen, records pay from the second material: it costs 42 more calls a frame (7 in the main pass, 7 count
  draws in depth priming, 28 in the four shadow views), about 0.5 ms each, against 0.039 ms of `Main` that records cost
  every frame. With one material they lose, `Main` 14% and nothing saved.
- **On a native driver they pay from far more: `DefaultMaterialRecordThreshold` is 64.** The same scene on the RX 6900 XT's
  own Vulkan driver (26.12.1, native Windows, 28 December 2026, [the run](https://github.com/ParadiseEngine/ParadiseEngine/pull/626#issuecomment-8155215273)), ten
  alternating rounds of 120 frames after 1,000 warm-up, the machine quiet, `Frame` in ms:

  | Materials | 1280x720, records | groups | 3840x2160, records | groups | Main / shadow calls, groups |
  |---:|---:|---:|---:|---:|---:|
  | 1 | 0.94 (0.92–0.94) | 0.94 (0.93–0.95) | 1.56 (1.56–1.57) | 1.52 (1.51–1.54) | 7 / 28 |
  | 8 | 0.94 (0.93–0.95) | 0.94 (0.92–0.95) | 1.56 (1.56–1.58) | 1.52 (1.50–1.53) | 54 / 216 |
  | 16 | 0.94 (0.93–0.94) | 0.93 (0.92–0.96) | 1.57 (1.55–1.57) | 1.53 (1.52–1.54) | 102 / 408 |
  | 32 | 0.94 (0.93–0.95) | 0.96 (0.95–0.97) | 1.57 (1.56–1.60) | 1.56 (1.55–1.57) | 198 / 792 |
  | **64** | 0.94 (0.92–0.95) | 1.08 (1.03–1.10) | 1.56 (1.55–1.58) | 1.69 (1.66–1.71) | 389 / 1,556 |
  | 128 | 0.94 (0.93–0.95) | 1.10 (1.05–1.15) | 1.58 (1.54–1.58) | 1.72 (1.67–1.74) | 418 / 1,672 |
  | 400 | 0.95 (0.94–0.96) | 0.93 (0.92–0.97) | 1.58 (1.58–1.59) | 1.56 (1.55–1.58) | 418 / 132 |

  Records take 7 and 28 calls at every count. 64 is the lowest count tried where they are clearly faster at both sizes; at
  3840x2160 the crossing lies above 16, and these runs place it no closer.
- **What records save follows the calls, not the materials.** With 400, one a mesh, groups need few shadow calls and neither
  way wins. A rule on the runs the groups would form might fit better than the count; nobody has tried it.
- **Warm up long.** After 30 frames the renderer's CPU side is some five times slower than after 1,000, each call dearer with
  it, and records seem to pay from 8 materials at 1280x720. That is a game's first frames and not its steady state.
- `--report true` prints the decision under each row: `Materials of the GPU-driven groups: 8 in 1198 groups read from
  records`, or `bind groups (BelowThreshold)`, with the other reasons a material keeps its group.

### A game's parameters in the record: before and after

Step 4 of #604 made a record 1,024 bytes where it was 736 (a program's own block and texture slots), and the switch
automatic. `main` is a68ca34, where records were on by default; the branch is the pull request's, with its defaults of that
day, a threshold of 2 (so with 8 and 400 materials it read records).
The same command for both, `--materials 400`, `8` and `1`, 120 frames after 30 warm-up, 5 alternating runs each, medians
with ranges (26 December 2026, 15:42 to 15:47 UTC, 1-minute load 0.8 to 1.1 on 12 threads; no run failed), on the
adapter above:

| GPU-driven, multi-draw | `main`, 400 | branch, 400 | `main`, 8 | branch, 8 | `main`, 1 | branch, 1 (automatic) | branch, 1, `--material-records on` |
|---|---:|---:|---:|---:|---:|---:|---:|
| Engine ms | 0.69 (0.63–1.06) | 0.66 (0.64–0.91) | 0.67 (0.57–0.70) | 0.65 (0.60–0.72) | 0.61 (0.59–0.70) | 0.60 (0.59–0.94) | 0.66 (0.59–1.02) |
| Submit ms | 22.21 (21.80–24.13) | 22.24 (21.63–27.16) | 22.65 (21.41–23.85) | 22.40 (21.25–24.11) | 22.40 (21.39–24.36) | 22.13 (21.70–25.49) | 24.49 (22.09–24.91) |
| Frame ms | 30.37 (29.79–33.26) | 30.37 (30.26–38.04) | 30.60 (29.42–32.41) | 30.65 (29.84–32.29) | 30.36 (29.07–32.62) | 30.00 (29.65–35.43) | 32.68 (29.91–34.61) |
| `Main`, GPU ms | 0.312 (0.308–0.314) | 0.313 (0.307–0.316) | 0.312 (0.307–0.314) | 0.313 (0.308–0.315) | 0.306 (0.306–0.312) | 0.273 (0.270–0.275) | 0.310 (0.306–0.314) |
| Main / shadow calls | 7 / 28 | 7 / 28 | 7 / 28 | 7 / 28 | 7 / 28 | 7 / 28 | 7 / 28 |

- The larger record costs nothing measurable: `Main` 0.312 to 0.313 ms with 400 materials and with 8.
- With one material automatic binds the group, and `Main` is the bind groups' 0.273 ms where `main` read the record at
  0.306.
- `--out` and `--diff` find no pixel that differs between `main` and the branch with 400, 8 and 1 materials, nor between
  `main` and the branch with `--material-records off`, in either multi-draw configuration.

### Folding the extended variants on the record path (#604, proposal 4): measured, not built

A record holds every texture slot whatever the material has, so a record program of an extended variant can draw the
materials of its plain twin too (`ExtendedPlain` for the base program's, `ExtendedCoated` for `Coated`, `Extended` for
`Layered`), which would halve the stock record programs and the pipelines a mixed scene breaks its runs on. Measured in a
scratch build that sends each group read from a record through the twin (not in the tree): 64 materials,
`--material-records on`, 5 alternating runs, 120 frames after 30 warm-up (26 December 2026, 15:51 to 16:01 UTC, load 0.9 to
2.9), same adapter:

| Scene | `Main` GPU ms, its own program | through the extended twin |
|---|---:|---:|
| stock materials (`pbrBindless` / `pbrBindlessExtendedPlain`) | 0.312 (0.308–0.314) | 0.301 (0.300–0.302) |
| `--with coated-materials` (`Coated` / `ExtendedCoated`) | 0.339 (0.335–0.348) | 0.335 (0.332–0.340) |
| `--with sheen-materials` (`Layered` / `Extended`) | 0.352 (0.351–0.365) | 0.369 (0.365–0.380) |
| `--with mixed-materials` | 0.376 (0.374–0.379) | 0.378 (0.377–0.382) |

- The images are the same, pixel for pixel, in all four scenes (`--diff`, maximum difference 0).
- Folding costs the fragment nothing for stock and coated materials here, and 4.8% of `Main` for sheen ones.
- It saved no call in `--with mixed-materials` (28 main-pass calls either way): that scene's four kinds are four pipelines
  folded too, because a material with detail maps draws through its program's featured entries. Where a variant occurs
  beside its twin, a coated material beside one with a textured coat say, folding would leave one pipeline for the two;
  going by this scene's 28 main-pass and 112 shadow calls over four pipelines against 7 and 28 over one, that is 7
  main-pass calls, 7 count draws and 28 shadow calls a pair. That was not measured: no option of the tool makes such a
  scene.
- Not decided here: it is three programs fewer against 5% on one of them, read through Dozen.

## Motion vectors in batches (#525)

Since #525 the motion pass draws its CPU-path draws in instanced batches when instancing is on, as the
prepass does ([motion vectors](../Paradise.Rendering.Pbr/MOTION_VECTORS.md#batching)): opaque draws batch while consecutive
draws share a geometry, blended draws across their whole bucket. Measured on the AMD RX 6900 XT machine of
the native Windows tables below (Windows 11, i5-12400), Dawn on D3D12 and the Vulkan backend, 1280x720,
with nothing else running on the machine. Before is 33ad884, the commit before #525, with #525's
`--with motion-vectors` added to the tool; after is 0076881, #525 as merged.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --only "CPU path" --frames 60 --warmup 20 --passes true --backend dawn-d3d12,vulkan --with motion-vectors
# the same with --with taa, --with bloom, --with taa,bloom and --with motion-vectors,regroup
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario skinning --frames 60 --warmup 20 --passes true --backend dawn-d3d12,vulkan
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario mixed --with motion-vectors --frames 60 --warmup 20 --passes true --backend dawn-d3d12,vulkan
```

Each side ran twice, in the order before, after, after, before, and each figure is the median of its
side's two runs, before → after, in ms. MV.Geometry is the `MotionVectors.Geometry` pass's GPU time;
Dawn's D3D12 pass times come in steps of about 0.066 ms. Compile is `cpu.Compile`, which records the
draws.

12,500 instances on the CPU path, `--with` as in each table's heading:

`motion-vectors`

| Backend | Path | Submit | Frame | MV.Geometry | Compile | Engine |
|---|---|---:|---:|---:|---:|---:|
| Dawn (D3D12) | CPU path | 27.62 → 24.13 | 40.12 → 37.66 | 0.918 → 0.918 | 5.447 → 5.678 | 10.39 → 10.77 |
| Vulkan | CPU path | 5.93 → 5.70 | 17.48 → 17.01 | 0.895 → 0.917 | 5.183 → 5.398 | 9.83 → 9.89 |
| Dawn (D3D12) | CPU path, occlusion | 35.77 → 32.54 | 50.39 → 47.23 | 0.885 → 0.918 | 5.581 → 5.845 | 11.24 → 11.28 |
| Vulkan | CPU path, occlusion | 7.15 → 6.95 | 20.38 → 19.96 | 0.895 → 0.916 | 5.739 → 5.821 | 11.65 → 11.53 |

`taa`

| Backend | Path | Submit | Frame | MV.Geometry | Compile | Engine |
|---|---|---:|---:|---:|---:|---:|
| Dawn (D3D12) | CPU path | 30.77 → 24.70 | 44.31 → 37.66 | 0.918 → 0.918 | 5.415 → 5.329 | 10.36 → 10.05 |
| Vulkan | CPU path | 5.81 → 5.72 | 16.82 → 17.00 | 0.897 → 0.918 | 4.854 → 5.236 | 9.47 → 9.68 |
| Dawn (D3D12) | CPU path, occlusion | 37.06 → 35.85 | 51.17 → 50.50 | 0.885 → 0.918 | 5.377 → 5.753 | 10.98 → 11.22 |
| Vulkan | CPU path, occlusion | 6.96 → 7.08 | 18.82 → 19.71 | 0.896 → 0.916 | 4.969 → 5.520 | 10.31 → 10.91 |

`bloom`, which runs no motion pass: the control

| Backend | Path | Submit | Frame | MV.Geometry | Compile | Engine |
|---|---|---:|---:|---:|---:|---:|
| Dawn (D3D12) | CPU path | 15.38 → 15.27 | 25.09 → 25.06 | — | 3.365 → 3.383 | 7.22 → 7.21 |
| Vulkan | CPU path | 2.98 → 2.92 | 11.92 → 11.32 | — | 3.375 → 3.155 | 7.13 → 6.71 |
| Dawn (D3D12) | CPU path, occlusion | 22.86 → 22.69 | 33.88 → 33.61 | — | 3.731 → 3.623 | 8.06 → 7.87 |
| Vulkan | CPU path, occlusion | 3.92 → 3.96 | 13.79 → 13.71 | — | 3.587 → 3.507 | 8.02 → 8.00 |

`taa,bloom`

| Backend | Path | Submit | Frame | MV.Geometry | Compile | Engine |
|---|---|---:|---:|---:|---:|---:|
| Dawn (D3D12) | CPU path | 25.30 → 19.13 | 38.01 → 30.71 | 0.918 → 0.918 | 4.630 → 4.313 | 9.25 → 8.29 |
| Vulkan | CPU path | 4.89 → 3.99 | 14.91 → 13.61 | 0.897 → 0.917 | 4.176 → 4.085 | 8.29 → 7.77 |
| Dawn (D3D12) | CPU path, occlusion | 29.63 → 26.51 | 42.23 → 39.28 | 0.885 → 0.918 | 4.363 → 4.518 | 8.95 → 8.95 |
| Vulkan | CPU path, occlusion | 5.47 → 4.98 | 16.48 → 16.04 | 0.896 → 0.916 | 4.245 → 4.467 | 8.97 → 9.01 |

`motion-vectors,regroup` (`PbrInstancing.PackAndRegroup`, which groups the frame's opaque draws by primitive)

| Backend | Path | Submit | Frame | MV.Geometry | Compile | Engine |
|---|---|---:|---:|---:|---:|---:|
| Dawn (D3D12) | CPU path | 11.99 → 5.33 | 24.29 → 17.09 | 0.918 → 0.983 | 3.894 → 3.567 | 8.43 → 8.04 |
| Vulkan | CPU path | 2.79 → 1.58 | 12.94 → 11.84 | 0.907 → 0.988 | 3.466 → 3.574 | 7.63 → 7.79 |
| Dawn (D3D12) | CPU path, occlusion | 17.46 → 11.21 | 30.71 → 24.40 | 0.918 → 0.983 | 3.939 → 3.828 | 9.04 → 8.77 |
| Vulkan | CPU path, occlusion | 3.75 → 2.44 | 15.92 → 14.41 | 0.906 → 0.988 | 3.873 → 3.729 | 9.10 → 8.78 |

`--scenario skinning`: 1,000 skinned characters, `ssao,taa`, no field. The first Dawn row carries the
process's JIT in Engine and Compile.

| Backend | Path | Submit | Frame | MV.Geometry | Compile | Engine |
|---|---|---:|---:|---:|---:|---:|
| Dawn (D3D12) | CPU path | 1.03 → 0.33 | 9.56 → 8.52 | 0.459 → 0.524 | 2.791 → 2.352 | 3.70 → 3.28 |
| Vulkan | CPU path | 0.51 → 0.22 | 5.69 → 5.41 | 0.483 → 0.530 | 0.315 → 0.331 | 0.96 → 0.96 |
| Dawn (D3D12) | CPU path, occlusion | 0.94 → 0.34 | 6.65 → 5.91 | 0.459 → 0.524 | 0.378 → 0.341 | 0.74 → 0.71 |
| Vulkan | CPU path, occlusion | 0.41 → 0.21 | 5.56 → 5.46 | 0.483 → 0.529 | 0.328 → 0.346 | 0.90 → 0.95 |

`--scenario mixed --with motion-vectors`: 50,000 instances on the GPU-driven path, with 200 skinned
characters and 500 transparent instances on the CPU path.

| Backend | Path | Submit | Frame | MV.Geometry | Compile | Engine |
|---|---|---:|---:|---:|---:|---:|
| Dawn (D3D12) | GPU-driven | 9.32 → 9.26 | 26.08 → 26.21 | 2.753 → 2.753 | 0.445 → 0.423 | 4.00 → 4.07 |
| Vulkan | GPU-driven | 1.14 → 1.03 | 16.71 → 16.77 | 2.737 → 2.750 | 0.297 → 0.297 | 3.56 → 3.71 |
| Dawn (D3D12) | GPU-driven, occlusion | 11.99 → 11.63 | 28.88 → 28.93 | 2.753 → 2.753 | 0.346 → 0.344 | 3.46 → 3.41 |
| Vulkan | GPU-driven, occlusion | 1.17 → 1.08 | 16.56 → 16.34 | 2.742 → 2.749 | 0.343 → 0.336 | 3.48 → 3.42 |
| Dawn (D3D12) | GPU-driven, multi-draw | 1.96 → 1.80 | 18.23 → 18.32 | 2.753 → 2.753 | 0.175 → 0.193 | 3.44 → 3.67 |
| Vulkan | GPU-driven, multi-draw | 0.49 → 0.39 | 15.80 → 15.98 | 2.755 → 2.764 | 0.174 → 0.178 | 3.22 → 3.46 |
| Dawn (D3D12) | GPU-driven, occlusion, multi-draw | 2.21 → 1.85 | 18.67 → 18.38 | 2.753 → 2.753 | 0.192 → 0.198 | 3.31 → 3.26 |
| Vulkan | GPU-driven, occlusion, multi-draw | 0.47 → 0.43 | 15.82 → 16.13 | 2.756 → 2.773 | 0.190 → 0.235 | 3.28 → 3.72 |

- **Where the draws come in batches, Submit and Frame fall.** With `regroup` the frame's opaque draws
  arrive grouped by primitive, and Submit goes from 11.99 to 5.33 ms on Dawn (D3D12) and from 2.79 to
  1.58 ms on the Vulkan backend, Frame from 24.29 to 17.09 ms and from 12.94 to 11.84 ms. The 1,000
  characters of `skinning` are one batch: Submit goes from 1.03 to 0.33 ms and from 0.51 to 0.22 ms.
- **Without `regroup` the stress scene leaves little to batch.** Its 12,500 instances of 200 meshes come in
  random order, so few opaque draws are consecutive. Dawn (D3D12) still submits 3.5–6.2 ms faster without
  occlusion (27.62 → 24.13 ms with motion vectors alone, 25.30 → 19.13 ms with TAA and bloom); the Vulkan
  backend moves by 0.1–0.9 ms. The `taa` rows varied between the two runs of a side by as much as they
  changed (Dawn's occlusion row submitted in 39.29 and 34.84 ms in its two before runs), so read them for their direction only.
- **The pass costs a little more GPU time.** `MotionVectors.Geometry` goes from 0.895–0.897 to
  0.916–0.918 ms on the Vulkan backend without `regroup`, from 0.906–0.907 to 0.988 ms with it, and from
  0.483 to 0.529–0.530 ms in `skinning`; on D3D12 it moves by one timestamp step in those cases (0.918 →
  0.983 ms, 0.459 → 0.524 ms). The instanced vertex stage reads each instance's two matrices from a storage
  buffer by instance index, where the per-draw one read them from a uniform block. Wherever the draws batch,
  the Submit saved is far larger, and the frame is shorter.
- **Bloom alone does not change**: it runs no motion pass. Nor does `mixed` beyond its run-to-run spread:
  there the GPU-driven groups make up most of the pass, and only the 700 characters and transparent
  instances are on the CPU path.

## Continuous mode (#526)

Every frame above starts with the GPU idle, which says what one frame costs but not how fast the renderer
runs: a game keeps frames in flight, and the CPU records one while the GPU draws another. `--mode
continuous` renders the same scene that way. Its frames go back to back, at most `--in-flight` of them
submitted and not finished; between frames the tool asks the renderer which frames have finished and
reads the pass timings of those that have, without waiting for any (`IReadbackRenderer.CompletedFrames`
and `TryReadPassTimings`, by the frame ID the renderer numbered each submission with). Nothing waits
for the GPU until the last frame has gone out; then the tool waits for every measured frame to finish and
be read, and reports any that did not.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --mode continuous --instances 50000 --backend dawn-d3d12,vulkan
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --mode continuous --in-flight 3 --instances 12500 --only "CPU path" --backend vulkan --repeat 3
```

| Option | Meaning | Default |
|---|---|---|
| `--mode` | `isolated`, every frame from an idle GPU (the tables above), or `continuous` | `isolated` |
| `--in-flight` | Frames that may be submitted and not finished, 1 to 4: the renderer's `HeadlessFramesInFlight` | `2` |
| `--control` | `false` skips the control run | `true` |
| `--stall-factor` | A frame whose interval is more than this many times the median is a stall; more than 1 | `2` |

`--frames` defaults to 600 in this mode, so that the p99 rests on six frames, and `--warmup` to 60: the JIT
keeps compiling a frame's code over its first few dozen frames, and after the isolated mode's 10 warm-up
frames the first measured frames read as stalls. On the RX 6900 XT, frames #11, #12 and #13 took 31-46 ms
against a 15 ms median, with 14-31 ms of `cpu.Compile`; after 60 warm-up frames they did not. A scenario's
own `--warmup`, or one on the command line, still wins. The other options are the isolated mode's; `--passes`, `--series` and `--out` print nothing here. Build with
`-p:ParadiseProfiling=true`: the tool stops without the CPU phase timings.

Each configuration gets two rows. The `measured` row times what the isolated table does; the `control`
row renders the same frames with pass timing and the CPU phase timings off and observes nothing until the
last frame, so that it measures the loop alone. Where the two differ by more than run-to-run noise, the
measuring itself costs that much.

| Column | What it measures |
|---|---|
| FPS | Measured frames over the seconds from the first one's start to the end of the last one's loop iteration |
| Interval p50, p95, p99, Max | The frame interval, from one frame's start to the next's, as a game measures its delta time. With a bounded number in flight it is the GPU's pace when the GPU is the slower, and the CPU's otherwise. Percentiles are nearest rank, never interpolated |
| Stalls | Frames whose interval is more than `--stall-factor` times the median. Under the row, each is listed by its frame ID with its CPU phases, ten at most |
| Engine p50 | The median of every CPU phase before Submit, as in the isolated table |
| Submit p50 | The median of the Submit phase, which also holds the backend's wait for a free frame in flight: when the GPU is the slower, this is where the CPU waits |
| Pass sum p50 | The median of each frame's pass intervals added up: not the frame's GPU time (#487) |
| GPU frame p50 | The median GPU frame time, where the backend gives one; see GPU frame above |
| Missed | Measured frames whose pass timings the backend no longer had when asked, or never recorded: Dawn keeps eight timed frames, the Vulkan backend `2 x 4` |
| In flight | The most frames seen submitted and not finished just after a frame went out; at most `--in-flight` |

Under each row, the frame IDs of the measured frames, how many timings were read and missed, and each
CPU phase's p50 and p95. A control row prints `off` for what it does not measure.

A stall count from one run is not a property of the build. On the RX 6900 XT, stalls came in bursts of 5-10
consecutive frames at 2-5 times the median, at arbitrary frame IDs, in measured and control runs alike,
and some runs had none: the machine's, not the renderer's. Compare stall counts, p99 and Max over several
runs (`--repeat`), and longer captures, before reading a change into them.

### Baseline: AMD RX 6900 XT, native Windows (#526)

The RX 6900 XT machine of the other native Windows tables (Windows 11, i5-12400), Dawn on D3D12 and the
native Vulkan backend, 1280x720, with nothing else running. `main` at 0076881, the stress scene's default
(one shadowed sun, static), 600 frames after 60 warm-up:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --mode continuous --in-flight 2 --instances 12500,50000 --backend dawn-d3d12,vulkan --warmup 60
```

One run a row. The 50,000-instance CPU path rows come from a second run of those rows alone, as the first
was disturbed: its Vulkan CPU path row read 56.7 ms p50, and two repeats gave 38.12 and 37.45 ms; the
second repeat is the one below. The `GPU frame` cells predate the change that times Vulkan frames with
async light binning: on this GPU binning runs on the async compute queue in every frame, so the column was
`n/a` in every row then.

| Instances | Backend | Path | Run | FPS | Interval p50 ms | p95 ms | p99 ms | Max ms | Stalls | Engine p50 ms | Submit p50 ms | Pass sum p50 ms | GPU frame p50 ms | Missed | In flight |
|---:|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 12500 | Dawn (D3D12) | CPU path | measured | 46.5 | 21.04 | 24.17 | 27.38 | 32.05 | 0 | 6.35 | 14.41 | 2.10 | n/a | 0 | 1 |
| 12500 | Dawn (D3D12) | CPU path | control | 44.6 | 21.24 | 28.92 | 36.10 | 57.07 | 3 | off | off | off | off | off | off |
| 12500 | Vulkan | CPU path | measured | 105.4 | 9.26 | 11.07 | 12.50 | 13.88 | 0 | 6.48 | 2.64 | 2.06 | n/a | 0 | 1 |
| 12500 | Vulkan | CPU path | control | 104.7 | 9.23 | 11.73 | 13.41 | 14.62 | 0 | off | off | off | off | off | off |
| 12500 | Dawn (D3D12) | CPU path, occlusion | measured | 31.6 | 30.20 | 37.47 | 63.25 | 114.42 | 7 | 7.53 | 22.33 | 2.75 | n/a | 0 | 1 |
| 12500 | Dawn (D3D12) | CPU path, occlusion | control | 32.3 | 30.00 | 35.46 | 47.73 | 83.94 | 3 | off | off | off | off | off | off |
| 12500 | Vulkan | CPU path, occlusion | measured | 80.0 | 11.63 | 15.73 | 26.40 | 71.82 | 10 | 7.68 | 3.79 | 2.69 | n/a | 0 | 1 |
| 12500 | Vulkan | CPU path, occlusion | control | 84.0 | 11.54 | 14.16 | 16.38 | 17.35 | 0 | off | off | off | off | off | off |
| 12500 | Dawn (D3D12) | GPU-driven | measured | 145.2 | 6.36 | 10.11 | 13.61 | 34.04 | 8 | 0.75 | 5.55 | 3.21 | n/a | 0 | 1 |
| 12500 | Dawn (D3D12) | GPU-driven | control | 120.8 | 7.39 | 11.00 | 27.44 | 70.09 | 13 | off | off | off | off | off | off |
| 12500 | Vulkan | GPU-driven | measured | 438.0 | 2.28 | 2.61 | 2.82 | 3.46 | 0 | 0.67 | 1.58 | 2.13 | n/a | 0 | 2 |
| 12500 | Vulkan | GPU-driven | control | 422.6 | 2.29 | 2.80 | 3.70 | 16.31 | 2 | off | off | off | off | off | off |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion | measured | 100.7 | 9.65 | 11.75 | 13.43 | 15.84 | 0 | 0.88 | 8.70 | 3.74 | n/a | 0 | 1 |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion | control | 100.4 | 9.64 | 11.97 | 13.84 | 15.54 | 0 | off | off | off | off | off | off |
| 12500 | Vulkan | GPU-driven, occlusion | measured | 426.1 | 2.35 | 2.67 | 2.91 | 3.24 | 0 | 0.74 | 1.60 | 2.20 | n/a | 0 | 2 |
| 12500 | Vulkan | GPU-driven, occlusion | control | 423.5 | 2.36 | 2.72 | 3.10 | 3.90 | 0 | off | off | off | off | off | off |
| 12500 | Dawn (D3D12) | GPU-driven, multi-draw | measured | 389.1 | 2.56 | 2.89 | 3.12 | 4.10 | 0 | 0.64 | 1.89 | 2.16 | n/a | 0 | 2 |
| 12500 | Dawn (D3D12) | GPU-driven, multi-draw | control | 354.1 | 2.57 | 3.91 | 7.62 | 28.53 | 13 | off | off | off | off | off | off |
| 12500 | Vulkan | GPU-driven, multi-draw | measured | 439.3 | 2.28 | 2.44 | 2.59 | 4.35 | 0 | 0.60 | 1.64 | 2.14 | n/a | 0 | 2 |
| 12500 | Vulkan | GPU-driven, multi-draw | control | 441.3 | 2.27 | 2.41 | 2.53 | 2.69 | 0 | off | off | off | off | off | off |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | measured | 325.4 | 2.89 | 4.33 | 5.97 | 13.02 | 7 | 0.73 | 2.15 | 2.42 | n/a | 0 | 2 |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | control | 347.9 | 2.86 | 3.17 | 3.40 | 4.66 | 0 | off | off | off | off | off | off |
| 12500 | Vulkan | GPU-driven, occlusion, multi-draw | measured | 426.8 | 2.35 | 2.49 | 2.60 | 2.95 | 0 | 0.64 | 1.68 | 2.20 | n/a | 0 | 2 |
| 12500 | Vulkan | GPU-driven, occlusion, multi-draw | control | 425.8 | 2.35 | 2.52 | 2.61 | 2.79 | 0 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | GPU-driven | measured | 108.5 | 9.08 | 10.64 | 12.01 | 13.23 | 0 | 2.77 | 6.17 | 9.04 | n/a | 0 | 2 |
| 50000 | Dawn (D3D12) | GPU-driven | control | 94.2 | 10.46 | 13.14 | 13.81 | 16.39 | 0 | off | off | off | off | off | off |
| 50000 | Vulkan | GPU-driven | measured | 113.8 | 8.76 | 9.30 | 9.63 | 10.32 | 0 | 2.75 | 5.99 | 8.57 | n/a | 0 | 2 |
| 50000 | Vulkan | GPU-driven | control | 113.6 | 8.76 | 9.21 | 9.62 | 10.12 | 0 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion | measured | 76.7 | 12.15 | 16.47 | 23.10 | 54.97 | 6 | 2.85 | 9.19 | 9.63 | n/a | 0 | 1 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion | control | 82.4 | 11.90 | 13.86 | 15.55 | 17.60 | 0 | off | off | off | off | off | off |
| 50000 | Vulkan | GPU-driven, occlusion | measured | 112.7 | 8.83 | 9.51 | 9.86 | 10.11 | 0 | 2.69 | 6.13 | 8.59 | n/a | 0 | 2 |
| 50000 | Vulkan | GPU-driven, occlusion | control | 112.6 | 8.84 | 9.49 | 9.82 | 10.32 | 0 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | GPU-driven, multi-draw | measured | 110.4 | 9.00 | 9.61 | 9.98 | 17.93 | 0 | 2.74 | 6.22 | 8.59 | n/a | 0 | 2 |
| 50000 | Dawn (D3D12) | GPU-driven, multi-draw | control | 110.7 | 8.99 | 9.65 | 10.94 | 18.28 | 1 | off | off | off | off | off | off |
| 50000 | Vulkan | GPU-driven, multi-draw | measured | 112.4 | 8.81 | 9.31 | 9.95 | 10.16 | 0 | 2.70 | 6.19 | 8.60 | n/a | 0 | 2 |
| 50000 | Vulkan | GPU-driven, multi-draw | control | 113.4 | 8.78 | 9.12 | 9.75 | 10.15 | 0 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | measured | 106.9 | 9.24 | 10.14 | 11.69 | 32.24 | 3 | 2.65 | 6.55 | 8.72 | n/a | 0 | 2 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | control | 107.6 | 9.23 | 9.90 | 10.52 | 17.72 | 0 | off | off | off | off | off | off |
| 50000 | Vulkan | GPU-driven, occlusion, multi-draw | measured | 113.3 | 8.77 | 9.15 | 9.65 | 10.05 | 0 | 2.63 | 6.16 | 8.58 | n/a | 0 | 2 |
| 50000 | Vulkan | GPU-driven, occlusion, multi-draw | control | 113.6 | 8.76 | 9.10 | 9.53 | 10.23 | 0 | off | off | off | off | off | off |
| 50000 | Vulkan | CPU path | measured | 25.9 | 37.45 | 44.21 | 51.85 | 131.34 | 2 | 27.42 | 9.61 | 8.22 | n/a | 0 | 1 |
| 50000 | Vulkan | CPU path | control | 25.6 | 37.92 | 45.33 | 55.64 | 99.76 | 3 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | CPU path | measured | 11.5 | 84.71 | 94.20 | 134.91 | 229.78 | 4 | 29.30 | 54.68 | 8.32 | n/a | 0 | 1 |
| 50000 | Dawn (D3D12) | CPU path | control | 10.9 | 85.40 | 115.05 | 168.59 | 347.90 | 6 | off | off | off | off | off | off |
| 50000 | Vulkan | CPU path, occlusion | measured | 20.7 | 46.64 | 53.23 | 91.40 | 154.41 | 5 | 31.94 | 14.09 | 10.45 | n/a | 0 | 1 |
| 50000 | Vulkan | CPU path, occlusion | control | 20.9 | 46.91 | 53.85 | 62.44 | 114.98 | 2 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | CPU path, occlusion | measured | 7.8 | 122.15 | 161.88 | 180.72 | 382.40 | 4 | 34.51 | 87.06 | 10.68 | n/a | 0 | 1 |
| 50000 | Dawn (D3D12) | CPU path, occlusion | control | 8.0 | 121.09 | 140.22 | 225.13 | 327.35 | 5 | off | off | off | off | off | off |

The isolated mode of the same build, right after, 60 frames after 20 warm-up. Against `main` before #529,
which added the continuous mode, the isolated numbers are equal within one D3D12 timestamp step (0.066 ms)
on Dawn and within 0.03 ms on the Vulkan backend, with the same call counts:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500,50000 --backend dawn-d3d12,vulkan --warmup 20
```

| Instances | Backend | Path | Engine ms | Submit ms | Frame ms | Pass sum ms | GPU frame ms | Scene calls | Shadow calls | Start ms |
|---:|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 12500 | Dawn (D3D12) | CPU path | 6.99 | 14.89 | 24.13 | 2.10 | n/a | 8259 | 1231 | 900.1 |
| 12500 | Vulkan | CPU path | 7.35 | 3.30 | 12.84 | 2.07 | n/a | 8259 | 1231 | 595.8 |
| 12500 | Dawn (D3D12) | CPU path, occlusion | 7.64 | 22.39 | 33.27 | 2.75 | n/a | 8259 | 1231 | 588.0 |
| 12500 | Vulkan | CPU path, occlusion | 7.83 | 3.95 | 13.62 | 2.70 | n/a | 8259 | 1231 | 529.2 |
| 12500 | Dawn (D3D12) | GPU-driven | 1.31 | 7.37 | 12.33 | 3.21 | n/a | 601 | 2404 | 582.8 |
| 12500 | Vulkan | GPU-driven | 0.70 | 0.51 | 3.33 | 2.13 | n/a | 601 | 2404 | 526.2 |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion | 0.97 | 9.06 | 13.93 | 3.67 | n/a | 1202 | 2404 | 540.3 |
| 12500 | Vulkan | GPU-driven, occlusion | 0.82 | 0.63 | 3.56 | 2.20 | n/a | 1202 | 2404 | 506.6 |
| 12500 | Dawn (D3D12) | GPU-driven, multi-draw | 0.70 | 0.85 | 4.32 | 2.23 | n/a | 27 | 108 | 557.0 |
| 12500 | Vulkan | GPU-driven, multi-draw | 0.67 | 0.13 | 3.05 | 2.13 | n/a | 27 | 108 | 548.3 |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | 0.65 | 1.06 | 4.77 | 2.36 | n/a | 54 | 108 | 524.4 |
| 12500 | Vulkan | GPU-driven, occlusion, multi-draw | 0.74 | 0.15 | 3.25 | 2.20 | n/a | 54 | 108 | 511.9 |
| 50000 | Dawn (D3D12) | CPU path | 29.22 | 55.09 | 90.73 | 8.32 | n/a | 33280 | 1680 | 627.9 |
| 50000 | Vulkan | CPU path | 27.80 | 9.50 | 43.11 | 8.26 | n/a | 33280 | 1680 | 556.9 |
| 50000 | Dawn (D3D12) | CPU path, occlusion | 34.44 | 86.97 | 128.24 | 10.68 | n/a | 33280 | 1680 | 673.6 |
| 50000 | Vulkan | CPU path, occlusion | 32.38 | 14.22 | 52.45 | 10.46 | n/a | 33280 | 1680 | 578.9 |
| 50000 | Dawn (D3D12) | GPU-driven | 2.94 | 6.04 | 18.51 | 9.04 | n/a | 601 | 2404 | 570.9 |
| 50000 | Vulkan | GPU-driven | 2.79 | 0.75 | 12.15 | 8.57 | n/a | 601 | 2404 | 531.1 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion | 3.11 | 9.14 | 22.49 | 9.63 | n/a | 1202 | 2404 | 560.6 |
| 50000 | Vulkan | GPU-driven, occlusion | 2.95 | 0.86 | 12.33 | 8.56 | n/a | 1202 | 2404 | 530.1 |
| 50000 | Dawn (D3D12) | GPU-driven, multi-draw | 2.77 | 1.00 | 13.19 | 8.59 | n/a | 27 | 108 | 543.3 |
| 50000 | Vulkan | GPU-driven, multi-draw | 2.81 | 0.18 | 11.78 | 8.57 | n/a | 27 | 108 | 532.7 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | 2.93 | 1.23 | 13.71 | 8.72 | n/a | 54 | 108 | 536.4 |
| 50000 | Vulkan | GPU-driven, occlusion, multi-draw | 2.69 | 0.20 | 11.59 | 8.55 | n/a | 54 | 108 | 547.6 |

What the two say:

- **Back to back, the GPU-driven rows run at the GPU's pace, which the isolated Frame overstates.** At
  50,000 instances the Vulkan backend's GPU-driven rows hold an interval of 8.76-8.83 ms (112-114 frames a
  second) against pass sums of 8.57-8.60 ms, where the isolated Frame of the same rows is 11.59-12.33 ms;
  Dawn on D3D12 with multi-draw holds 9.00-9.24 ms against 13.19-13.71 ms isolated. At 12,500 instances the
  Vulkan backend's GPU-driven rows hold 2.28-2.35 ms against 3.05-3.56 ms isolated. The isolated Frame adds
  what a frame in flight hides: the CPU's work before the GPU starts, and the wait for the GPU to drain.
- **The CPU path rows are bound by the CPU.** Their interval is about Engine plus Submit, with one frame in
  flight: at 12,500 instances on the Vulkan backend, 6.48 + 2.64 ms of a 9.26 ms interval. The isolated
  Frame of that row, 12.84 ms, also waits for the GPU.
- **Measuring costs nothing that shows.** Measured and control rows agree within run-to-run spread wherever
  neither has a burst of stalls (for example 8.76 and 8.76 ms, 2.28 and 2.27 ms on the Vulkan backend).
  Dawn on D3D12's GPU-driven rows without occlusion or multi-draw are the exception: over three runs their
  interval swung by 15-35% from run to run, in the measured and the control run alike, so a measured row
  and the control row of one process cannot be compared there. Interval p50, measured / control, at 12,500
  instances: 6.31 / 7.98, 6.36 / 7.39 and 7.65 / 7.26 ms; at 50,000 instances: 9.09 / 9.12, 9.08 / 10.46
  and 12.37 / 9.09 ms (the first and third runs with other sessions building on the machine). The rows
  with occlusion or multi-draw, and every Vulkan row, agreed within a few percent in all three runs.
- **Dawn's GPU-driven rows without multi-draw spend 5.55-9.19 ms in Submit**, and three of those four rows
  kept only one frame in flight (the 50,000-instance GPU-driven row reached two); every multi-draw row on
  Dawn reached two.
- **Every row accounted for every frame:** 600 timed samples read and none missed, here and in the SDF
  tool's runs.

### GPU frame on the RX 6900 XT (#536)

Once the Vulkan backend timed frames whose async light binning its graphics passes enclose (#536), the
same machine gave `GPU frame` in every GPU-driven row on the Vulkan backend and in none of its CPU path rows.
In the CPU path the frame's first pass is `LightCull.Bin` itself: binning reads only uploaded data, so it is
declared before the shadows and goes out on the async compute queue before any graphics pass has begun, and
a frame whose async work starts before its first graphics pass stays `n/a` (its start is not on the graphics
queue's clock). The GPU-driven rows begin with their culling passes on the graphics queue, so binning runs
between graphics passes and the frame holds it. Dawn gives `n/a` throughout, as before.

Isolated, 50,000 instances, 60 frames after 20 warm-up:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 50000 --backend vulkan,dawn-d3d12 --warmup 20 --passes true
```

| Instances | Backend | Path | Engine ms | Submit ms | Frame ms | Pass sum ms | GPU frame ms | Scene calls | Shadow calls | Start ms |
|---:|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 50000 | Vulkan | CPU path | 28.49 | 10.03 | 44.28 | 8.21 | n/a | 33280 | 1680 | 918.7 |
| 50000 | Dawn (D3D12) | CPU path | 29.43 | 55.07 | 90.73 | 8.26 | n/a | 33280 | 1680 | 777.4 |
| 50000 | Vulkan | CPU path, occlusion | 32.92 | 14.34 | 52.58 | 10.40 | n/a | 33280 | 1680 | 588.8 |
| 50000 | Dawn (D3D12) | CPU path, occlusion | 40.05 | 106.75 | 150.46 | 10.55 | n/a | 33280 | 1680 | 710.2 |
| 50000 | Vulkan | GPU-driven | 3.78 | 0.92 | 13.22 | 8.52 | 9.11 | 601 | 2404 | 721.0 |
| 50000 | Dawn (D3D12) | GPU-driven | 3.86 | 7.44 | 20.32 | 8.98 | n/a | 601 | 2404 | 606.8 |
| 50000 | Vulkan | GPU-driven, occlusion | 3.35 | 0.92 | 12.73 | 8.51 | 8.96 | 1202 | 2404 | 565.1 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion | 3.34 | 10.10 | 23.41 | 9.57 | n/a | 1202 | 2404 | 590.3 |
| 50000 | Vulkan | GPU-driven, multi-draw | 3.12 | 0.22 | 12.04 | 8.52 | 8.54 | 27 | 108 | 581.3 |
| 50000 | Dawn (D3D12) | GPU-driven, multi-draw | 3.37 | 1.06 | 13.60 | 8.52 | n/a | 27 | 108 | 630.1 |
| 50000 | Vulkan | GPU-driven, occlusion, multi-draw | 3.18 | 0.22 | 12.07 | 8.50 | 8.52 | 54 | 108 | 560.2 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | 3.32 | 1.50 | 14.19 | 8.65 | n/a | 54 | 108 | 585.2 |

Continuous, the GPU-driven rows, 600 frames after 60 warm-up. Another session was running a CPU benchmark
on the machine: read the Dawn rows' intervals, and the stall counts, with that in mind.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --mode continuous --instances 12500,50000 --backend vulkan,dawn-d3d12 --only GPU-driven
```

| Instances | Backend | Path | Run | FPS | Interval p50 ms | p95 ms | p99 ms | Max ms | Stalls | Engine p50 ms | Submit p50 ms | Pass sum p50 ms | GPU frame p50 ms | Missed | In flight |
|---:|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 12500 | Vulkan | GPU-driven | measured | 369.3 | 2.29 | 4.49 | 6.80 | 30.59 | 28 | 1.13 | 1.14 | 2.12 | 2.23 | 0 | 2 |
| 12500 | Vulkan | GPU-driven | control | 443.1 | 2.23 | 2.68 | 3.15 | 5.55 | 2 | off | off | off | off | off | off |
| 12500 | Dawn (D3D12) | GPU-driven | measured | 108.6 | 7.65 | 11.22 | 22.87 | 507.27 | 12 | 0.97 | 6.59 | 3.28 | n/a | 0 | 1 |
| 12500 | Dawn (D3D12) | GPU-driven | control | 123.0 | 7.26 | 10.80 | 22.22 | 65.56 | 14 | off | off | off | off | off | off |
| 12500 | Vulkan | GPU-driven, occlusion | measured | 433.4 | 2.30 | 2.61 | 2.82 | 3.11 | 0 | 0.80 | 1.46 | 2.19 | 2.27 | 0 | 2 |
| 12500 | Vulkan | GPU-driven, occlusion | control | 433.3 | 2.29 | 2.63 | 2.84 | 3.42 | 0 | off | off | off | off | off | off |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion | measured | 94.1 | 10.24 | 12.98 | 14.44 | 14.98 | 0 | 0.93 | 9.28 | 3.74 | n/a | 0 | 1 |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion | control | 92.9 | 10.14 | 13.59 | 19.03 | 28.23 | 5 | off | off | off | off | off | off |
| 12500 | Vulkan | GPU-driven, multi-draw | measured | 449.0 | 2.22 | 2.35 | 2.49 | 2.67 | 0 | 0.65 | 1.55 | 2.12 | 2.20 | 0 | 2 |
| 12500 | Vulkan | GPU-driven, multi-draw | control | 435.6 | 2.28 | 2.55 | 2.67 | 3.11 | 0 | off | off | off | off | off | off |
| 12500 | Dawn (D3D12) | GPU-driven, multi-draw | measured | 391.0 | 2.55 | 2.84 | 3.04 | 3.14 | 0 | 0.60 | 1.93 | 2.16 | n/a | 0 | 2 |
| 12500 | Dawn (D3D12) | GPU-driven, multi-draw | control | 391.7 | 2.54 | 2.83 | 3.03 | 3.35 | 0 | off | off | off | off | off | off |
| 12500 | Vulkan | GPU-driven, occlusion, multi-draw | measured | 430.1 | 2.32 | 2.49 | 2.65 | 4.64 | 1 | 1.03 | 1.27 | 2.19 | 2.30 | 0 | 2 |
| 12500 | Vulkan | GPU-driven, occlusion, multi-draw | control | 429.6 | 2.32 | 2.45 | 2.60 | 2.67 | 0 | off | off | off | off | off | off |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | measured | 348.3 | 2.85 | 3.26 | 3.45 | 4.15 | 0 | 0.73 | 2.09 | 2.36 | n/a | 0 | 2 |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | control | 349.3 | 2.85 | 3.19 | 3.34 | 3.60 | 0 | off | off | off | off | off | off |
| 50000 | Vulkan | GPU-driven | measured | 114.7 | 8.70 | 9.13 | 9.32 | 9.82 | 0 | 3.74 | 5.00 | 8.54 | 8.67 | 0 | 2 |
| 50000 | Vulkan | GPU-driven | control | 114.1 | 8.71 | 9.23 | 9.68 | 27.52 | 1 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | GPU-driven | measured | 79.6 | 12.37 | 16.71 | 29.04 | 138.98 | 8 | 4.02 | 8.39 | 9.04 | n/a | 0 | 2 |
| 50000 | Dawn (D3D12) | GPU-driven | control | 108.5 | 9.09 | 10.83 | 12.17 | 14.08 | 0 | off | off | off | off | off | off |
| 50000 | Vulkan | GPU-driven, occlusion | measured | 113.4 | 8.78 | 9.38 | 9.84 | 10.02 | 0 | 3.12 | 5.66 | 8.57 | 8.72 | 0 | 2 |
| 50000 | Vulkan | GPU-driven, occlusion | control | 106.8 | 8.74 | 9.96 | 23.99 | 200.38 | 7 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion | measured | 68.3 | 13.70 | 17.66 | 27.94 | 82.11 | 8 | 3.22 | 10.15 | 9.63 | n/a | 0 | 1 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion | control | 67.5 | 13.89 | 19.52 | 20.26 | 24.30 | 0 | off | off | off | off | off | off |
| 50000 | Vulkan | GPU-driven, multi-draw | measured | 111.8 | 8.76 | 10.60 | 11.00 | 20.99 | 1 | 3.58 | 5.43 | 8.58 | 8.71 | 0 | 2 |
| 50000 | Vulkan | GPU-driven, multi-draw | control | 109.0 | 8.78 | 10.66 | 10.88 | 11.01 | 0 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | GPU-driven, multi-draw | measured | 111.0 | 8.99 | 9.36 | 9.61 | 9.81 | 0 | 3.57 | 5.38 | 8.59 | n/a | 0 | 2 |
| 50000 | Dawn (D3D12) | GPU-driven, multi-draw | control | 110.9 | 8.99 | 9.36 | 9.49 | 9.89 | 0 | off | off | off | off | off | off |
| 50000 | Vulkan | GPU-driven, occlusion, multi-draw | measured | 114.1 | 8.74 | 9.01 | 9.13 | 9.44 | 0 | 2.87 | 5.80 | 8.58 | 8.71 | 0 | 2 |
| 50000 | Vulkan | GPU-driven, occlusion, multi-draw | control | 113.9 | 8.73 | 9.06 | 10.79 | 23.85 | 2 | off | off | off | off | off | off |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | measured | 102.3 | 9.38 | 11.55 | 13.58 | 41.30 | 2 | 3.07 | 6.27 | 8.72 | n/a | 0 | 2 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | control | 101.8 | 9.48 | 11.36 | 11.64 | 11.86 | 0 | off | off | off | off | off | off |

On the Vulkan backend, the GPU frame p50 of the continuous GPU-driven rows is 8.67-8.72 ms against pass sums
of 8.54-8.58 ms at 50,000 instances, and 2.20-2.30 ms against 2.12-2.19 ms at 12,500; the isolated GPU frame
of those rows at 50,000 is 8.52-9.11 ms.

## Scenarios: the optimization items of #517

`--scenario` runs the workload each group of optimization items in #517 acts on, and prints which figures
those items should move. Measure an item with its scenario before and after the change, on the same
host and close together, as above. `--scenario all` runs every one; other options override the
scenario's (`--scenario skinning --backend vulkan --repeat 3`), except `--with`, which adds to them.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario all --warmup 20 --backend dawn-d3d12,vulkan
```

| Scenario | #517 items | Workload | Read |
|---|---|---|---|
| `lights` | Lights (#369) | 12,500 instances, 40 point and 8 spot lights in view, 15 off screen: 64 with the sun, what the froxel masks hold | `Main`, `LightCull.Bin`, `cpu.Setup` |
| `lights-256`, `lights-1024` | Lights beyond 64 (#553) | as `lights`, with 256 and 1,024 lights in the same proportions on the same field; `--light-field 2` and `4` keep the scenario's spacing instead | as `lights` |
| `decals` | Decals beyond 32 (#621) | 12,500 instances and 32 decals in view, the most a frame drew before their froxel sets | `Main`, `LightCull.Bin`, `cpu.Setup` |
| `decals-256`, `decals-1024` | Decals beyond 32 (#621) | as `decals`, with 256 and 1,024 decals on the same field, where they overlap their neighbours | as `decals` |
| `fog-volumes` | Fog volumes beyond 16 (#621) | 12,500 instances and 16 fog volumes in view, the most a scene held before their froxel sets; `--fog-integration march` marches them | `Fog.Froxels.Scatter` or `Fog.Integrate`, `LightCull.Bin`, `cpu.Setup` |
| `fog-volumes-256` | Fog volumes beyond 16 (#621) | as `fog-volumes`, with 256 volumes on the same field | as `fog-volumes` |
| `shadows` | Shadow caching, shadow update budget, caster culling by receivers | 12,500 static instances, the sun, 8 shadowed point and 8 shadowed spot lights | `Shadow.Atlas`, Shadow calls, `cpu.Compile` |
| `shadows-moving` | Shadow caching, shadow update budget | `shadows` with 500 instances moving every frame | as `shadows` |
| `culling` | Spatial index for CPU culling, screen-size culling | 50,000 instances, 1,000 of them moving, and 50,000 pieces of debris | `cpu.Partition`, `cpu.Compile`, `Main`, Scene calls |
| `recording` | Parallel command recording | 12,500 and 50,000 instances on the CPU path | `cpu.Compile`, Submit |
| `skinning` | Skinning once per frame, compact skinned vertices, morph targets | 1,000 skinned characters alone, with SSAO and TAA, so the depth-normal prepass and motion vectors draw them too | `Shadow.Atlas`, `Prepass.DepthNormal`, `MotionVectors.Geometry`, `Main.DepthPrime`, `Main` |
| `transparency` | Order-independent transparency, refraction, dithered fade | 12,500 instances and 2,000 transparent ones | `Main`, `cpu.Compile`, Scene calls |
| `mixed` | Occlusion for CPU-path draws in GPU-driven frames (#466), meshlets and cluster culling | 50,000 instances GPU-driven, with 200 characters and 500 transparent instances left on the CPU path | `Main`, `Shadow.Atlas`, Scene calls |
| `startup` | Persistent Vulkan pipeline cache, Dawn pipeline cache on desktop, pipeline warm-up | Every scene feature on, characters and transparent instances, three renderers a row | Start |
| `memory` | Compact vertex formats, 16-bit indices | The field and 100 characters | `Geometry` |

Not covered: transient target aliasing and the GPU memory budget need the renderer to report the memory
it allocates, which it does not yet; texture streaming needs textured materials, which the scene does not
have; several views per frame, and the content renderers, need features the renderer does not have yet.

Only the first row a process measures includes .NET's JIT compiling the renderer in Start. Both backends
keep what they compiled on disk (#520), so Start depends on what earlier runs left there: measure a cold
start with a new `--pipeline-cache` directory, or none with `off`. Drivers can keep a shader cache of their
own as well, so on the Vulkan backend Start may be short even then; to see a cold Vulkan start, clear the
driver's shader cache first.

### Baseline: AMD RX 6900 XT, native Windows

Measured on the host of the results below (Windows 11 build 26300, i5-12400, Adrenalin 32.0.21045.29003,
Vulkan driver 26.11.2) at the commit that added the scenarios, with the command above (`startup` in a
process of its own, without `--warmup 20`). Medians of 60 frames; D3D12 pass times come in steps of
about 0.066 ms.

| Scenario | Row | Backend | Engine ms | Submit ms | Frame ms | Pass sum ms | Scene calls | Shadow calls |
|---|---|---|---:|---:|---:|---:|---:|---:|
| `lights` | CPU path | Dawn (D3D12) | 6.85 | 15.78 | 24.96 | 2.23 | 8259 | 1231 |
| | | Vulkan | 6.73 | 2.99 | 11.57 | 2.11 | 8259 | 1231 |
| `shadows` | CPU path | Dawn (D3D12) | 11.74 | 15.84 | 29.89 | 2.23 | 8259 | 1831 |
| | | Vulkan | 11.88 | 2.91 | 16.56 | 2.21 | 8259 | 1831 |
| `shadows-moving` | CPU path | Dawn (D3D12) | 11.86 | 15.90 | 30.28 | 2.23 | 8258 | 1830 |
| | | Vulkan | 12.03 | 2.94 | 16.83 | 2.21 | 8258 | 1830 |
| `culling` | CPU path | Dawn (D3D12) | 51.20 | 80.98 | 143.73 | 13.63 | 44624 | 1684 |
| | | Vulkan | 49.49 | 16.62 | 76.80 | 13.44 | 44624 | 1684 |
| `recording` | CPU path, 12,500 | Dawn (D3D12) | 6.61 | 15.96 | 24.38 | 2.10 | 8259 | 1231 |
| | | Vulkan | 6.62 | 2.81 | 11.03 | 2.06 | 8259 | 1231 |
| | CPU path, 50,000 | Dawn (D3D12) | 29.25 | 56.55 | 92.21 | 8.32 | 33280 | 1680 |
| | | Vulkan | 28.24 | 10.06 | 43.92 | 8.21 | 33280 | 1680 |
| `skinning` | CPU path | Dawn (D3D12) | 0.70 | 1.15 | 6.44 | 4.33 | 2 | 8 |
| | | Vulkan | 0.78 | 0.31 | 5.34 | 4.09 | 2 | 8 |
| `transparency` | CPU path | Dawn (D3D12) | 7.04 | 17.51 | 27.25 | 2.56 | 9784 | 1231 |
| | | Vulkan | 7.18 | 3.23 | 12.65 | 2.58 | 9784 | 1231 |
| `mixed` | GPU-driven, multi-draw | Dawn (D3D12) | 3.02 | 1.95 | 14.86 | 9.18 | 400 | 112 |
| | | Vulkan | 2.95 | 0.37 | 12.69 | 9.19 | 400 | 112 |

The passes and CPU phases the items act on, in ms (CPU path rows; Vulkan, with Dawn on D3D12 where it differs):

| Scenario | Figure | Value | Against |
|---|---|---:|---|
| `shadows` | `cpu.Compile` | 8.40 | 3.16 in `recording` at 12,500: the 16 shadowed lights' 600 extra shadow calls cost 5.2 ms of CPU |
| `shadows` | `Shadow.Atlas` | 0.88 | 0.76 in `recording`: 0.12 ms of GPU |
| `culling` | `cpu.Partition` | 8.27 | 6.18 in `recording` at 50,000 |
| `culling` | `Main` | 7.39 | 2.79 in `recording` at 50,000: the debris adds 11,344 calls and 4.6 ms, for objects a few pixels across or less |
| `culling` | Submit | 16.62 (Dawn 80.98) | 10.06 (56.55) in `recording` at 50,000 |
| `recording` | `cpu.Compile` + Submit, 50,000 | 23.6 (Dawn 69.8) | the single-threaded recording parallel recording would divide |
| `skinning` | `Shadow.Atlas`, `Prepass.DepthNormal`, `MotionVectors.Geometry`, `Main.DepthPrime`, `Main` | 1.86, 0.49, 0.48, 0.47, 0.72 | 4.75 M vertices skinned again in each of the five passes |
| `transparency` | `Main` | 1.25 | 0.72 in `recording` at 12,500: 2,000 transparent instances add 0.52 ms and 1,525 calls |
| `lights` | `Main` | 0.77 | 0.72 in `recording`: 63 lights at today's cap |
| `mixed` | `Shadow.Atlas` + `Main.DepthPrime` + `Main` | 9.10 | the GPU-driven multi-draw frame, characters and transparent instances on the CPU path |
| `memory` | `Geometry` | 26.24 MiB of vertices, 12.27 MiB of indices | 48-byte rigid and 80-byte skinned vertices, 32-bit indices |

Start, from `--scenario startup --backend dawn-d3d12,vulkan` in a fresh process (every scene feature on),
before the backends kept their pipelines on disk:

| Backend | Run 1 | Run 2 | Run 3 |
|---|---:|---:|---:|
| Dawn (D3D12), CPU path | 49,750 ms | 47,291 ms | 46,927 ms |
| Vulkan, CPU path | 1,172 ms | 1,136 ms | 1,196 ms |

- **Dawn on D3D12 took 47–50 s to start** with every feature on, and 23–45 s in the other scenarios:
  it compiled every program again for each renderer, the second and third no faster than the first.
  The disk caches of #520 take that to about 1.1 s (below). The Vulkan backend starts in 0.5–1.2 s,
  probably helped by the driver's own shader cache.
- **Shadowed lights cost CPU more than GPU** on the CPU path: 16 of them add 5.2 ms of graph compile for
  0.12 ms of atlas time, so caching their views saves recording first.
- **The debris more than doubles the main pass** at 50,000 instances, for objects a few pixels across or
  less: the case screen-size culling removes.
- **Skinning the characters again in every pass** costs 4.0 ms of GPU for 1,000 characters; the shadow
  atlas (four cascades) takes half of it.

### Pipeline caches on disk (#520)

The same host and `--scenario startup --backend dawn-d3d12,vulkan --only "CPU path"`, three processes in a row:
the first with `--pipeline-cache off`, as before #520; the second with a new directory, which starts empty;
the third with the directory the second filled. Start, ms, three renderers a row:

| Cache | Backend | CPU path | CPU path, occlusion |
|---|---|---|---|
| off | Dawn (D3D12) | 48,269 / 51,221 / 50,008 | 47,175 / 46,965 / 46,897 |
| | Vulkan | 1,200 / 1,176 / 1,111 | 1,091 / 1,202 / 1,092 |
| empty | Dawn (D3D12) | 39,639 / 1,104 / 1,081 | 1,253 / 1,267 / 1,340 |
| | Vulkan | 1,206 / 1,364 / 1,349 | 1,149 / 1,111 / 1,111 |
| filled | Dawn (D3D12) | 1,721 / 1,098 / 1,068 | 1,107 / 1,114 / 1,152 |
| | Vulkan | 1,193 / 1,161 / 1,096 | 1,254 / 1,092 / 1,119 |

- **Dawn on D3D12 starts in about 1.1 s instead of 47–51 s** once a run has filled the cache: 1.7 s for the
  first renderer of a process, which also pays for the JIT. Only the very first renderer compiles (40 s); every
  later one in the same process or a later one loads. The cache holds 158 files, 2 MiB, for this scene.
- **The Vulkan backend's Start does not change** on this host: the AMD driver keeps compiled shaders on disk
  itself, so its 1.1–1.4 s is not compile time. Its cache file is 0.95 MiB. It matters where the driver keeps
  nothing between runs.

### Kept shadow views (#523)

Spot lights and point lights' faces keep their atlas tiles until something that reaches them changes
(`Paradise.Rendering.Pbr/SHADOWS.md`). Two options go with that:

- **`--shadow-redraw true`** draws every view every frame, as before. The default `false` keeps them.
  This is the same build's own before and after, for one change at a time.
- **`--passes true`**, which the `shadows` and `shadows-moving` scenarios set, also prints what each row
  kept and redrew after the table. That is the median of each cause, then kept/redrawn for every
  measured frame. `--mode continuous` takes `--shadow-redraw` but prints no such figures.

```bash
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario shadows,shadows-moving --backend dawn-d3d12,vulkan
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario shadows,shadows-moving --backend dawn-d3d12,vulkan --shadow-redraw true
```

In `shadows` every light stands still with nothing moving, so each frame keeps all 56 local views (8 spot
lights, 8 point lights of 6 faces) and redraws the sun's 4 cascades alone. `Shadow.Atlas`, Shadow calls
and `cpu.Compile` should fall toward what the cascades alone cost. `shadows-moving` redraws the views
its 500 moving instances reach, which varies from frame to frame.

When most casters move every frame (#533), the cache stops comparing them and draws every local view,
as `--shadow-redraw true` does, looking at a sample of the casters until they settle. The printed figures
count those views under `churn`. `--scenario shadows --moving 12500` moves all of them:

```bash
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario shadows --moving 12500 --backend vulkan --only "CPU path" --warmup 20
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario shadows --moving 12500 --backend vulkan --only "CPU path" --warmup 20 --shadow-redraw true
```

#### Kept shadow views on the RX 6900 XT

AMD RX 6900 XT machine (Windows 11, i5-12400), Dawn on D3D12 and the native Vulkan backend, 1280x720,
no other session running. 12,500 instances, CPU path, ms throughout. Before is `f5f1fcd`; Kept and Forced
are `33ad884` (#530) without and with `--shadow-redraw true`. Command:
`--scenario <name> --backend dawn-d3d12,vulkan --warmup 20 --only "CPU path"`, 60 frames. Each figure is
the median of 4 runs, ordered before, kept, forced, forced, kept, before, twice.

**Exactness.** `Paradise.Rendering.Pbr.Test` at `e6f792c`: Dawn (D3D12) 453 passed, 3 skipped. Vulkan
452 passed; its 4 failures (`GpuDrivenTests` and `CustomMaterialOptimizationTests`) also fail on `main` on
that host, from a stale Steam layer manifest. All 32 `Shadow*` tests pass on both backends. The last
frame of every row of `shadows` and `shadows-moving`, kept against `--shadow-redraw true`, on both
backends: 0 pixels differ, maximum difference 0.

`shadows`: 60 views, 56 local kept, 4 cascades drawn. CPU path:

| Figure | Dawn Before | Dawn Kept | Dawn Forced | Vulkan Before | Vulkan Kept | Vulkan Forced |
|---|---:|---:|---:|---:|---:|---:|
| Engine | 12.38 | 7.58 | 12.28 | 12.25 | 7.22 | 12.27 |
| Submit | 15.26 | 15.04 | 15.09 | 3.07 | 2.87 | 2.99 |
| Frame | 30.66 | 25.29 | 30.09 | 17.14 | 11.86 | 16.96 |
| cpu.Compile | 8.677 | 3.245 | 8.641 | 8.611 | 3.195 | 8.558 |
| cpu.Setup | 1.345 | 1.941 | 1.328 | 1.171 | 1.654 | 1.143 |
| Shadow.Atlas | 0.852 | 0.786 | 0.852 | 0.883 | 0.763 | 0.883 |
| Shadow calls | 1831 | 1231 | 1831 | 1831 | 1231 | 1831 |

`shadows`, CPU path, occlusion (Before / Kept / Forced):

| Figure | Dawn | Vulkan |
|---|---|---|
| Engine | 13.14 / 8.33 / 13.45 | 13.21 / 8.64 / 13.38 |
| Frame | 38.93 / 33.50 / 39.22 | 19.09 / 14.31 / 19.00 |
| cpu.Compile | 8.854 / 3.567 / 9.095 | 8.848 / 3.592 / 8.885 |
| cpu.Setup | 1.988 / 2.489 / 2.022 | 1.977 / 2.584 / 1.978 |

`shadows-moving`: 500 moving; median 36 kept and 24 redrawn, of which 4 cascades and 20 for casters;
6.22 M texels redrawn per frame. CPU path:

| Figure | Dawn Before | Dawn Kept | Dawn Forced | Vulkan Before | Vulkan Kept | Vulkan Forced |
|---|---:|---:|---:|---:|---:|---:|
| Engine | 12.65 | 9.62 | 12.50 | 12.20 | 9.13 | 12.26 |
| Frame | 30.84 | 27.26 | 30.45 | 16.91 | 13.75 | 17.01 |
| cpu.Compile | 8.736 | 5.258 | 8.624 | 8.553 | 5.076 | 8.620 |
| cpu.Setup | 1.365 | 1.938 | 1.337 | 1.142 | 1.704 | 1.163 |
| Shadow.Atlas | 0.885 | 0.852 | 0.852 | 0.883 | 0.825 | 0.884 |
| Shadow calls | 1830 | 1342 | 1830 | 1830 | 1342 | 1830 |

`shadows-moving`, CPU path, occlusion, Engine / Frame (Before / Kept / Forced):

| Backend | Before | Kept | Forced |
|---|---|---|---|
| Dawn | 13.02 / 38.72 | 10.37 / 35.83 | 13.09 / 38.98 |
| Vulkan | 13.23 / 18.91 | 10.38 / 16.02 | 13.26 / 19.04 |

Dawn's D3D12 pass times come in steps of about 0.066 ms.

- Static: `cpu.Compile` falls from 8.6–8.7 to 3.2 ms (the `recording` scenario without those lights is
  3.16). Engine falls 4.8–5.0 ms; Frame falls 5.3–5.4 ms (31% on Vulkan, 18% on Dawn).
- Static atlas GPU time falls 0.12 ms on Vulkan and one timestamp step on D3D12.
- Forced costs the same as before #530, within spread.
- The comparison costs 0.5–0.6 ms of `cpu.Setup`.
- Moving: `cpu.Compile` −3.4 to −3.5 ms; Frame −2.9 to −3.6 ms.

**Continuous mode**, at `0076881`, four runs each:
`--mode continuous --scenario shadows-moving --backend vulkan --only "CPU path" --control false`, 600
frames, 2 in flight.

- Frame interval p50: kept 14.66–15.32 ms against forced 17.88–18.22 ms (62.8–65.8 against
  52.5–55.3 fps).
- Four runs each (600 frames after 10 warm-up). Worst frame: 21.3, 45.5, 50.5 and 56.2 ms kept; 24.8,
  43.7, 38.3 and 71.2 ms forced. Stalls a run: 0, 8, 13 and 25 kept; 0, 2, 3 and 7 forced (a stall is an
  interval over twice the run's p50, and kept's p50 is the lower, so the same hitch counts more often
  there). Some were the first measured frames, which a 10-frame warm-up leaves to the JIT.
- Three longer runs each (1,200 frames after 120 warm-up) had the same shape: bursts of 5-10
  consecutive frames at 2-5 times the median at arbitrary frame IDs in kept and forced alike, and one
  run of each without any (worst frame 21.7 ms kept, 19.8 ms forced).
- So these runs do not show keeping views making the worst frame worse, and do not show it making it
  better.

**High churn (#533)**, at `0076881`, before #533's change:
`--scenario shadows --moving 12500 --backend vulkan --only "CPU path" --warmup 20`, runs ordered kept,
forced, forced, kept, twice.

| Figure | Kept (default) | Forced redraw |
|---|---|---|
| Views kept / redrawn | 3 / 57 (53 for casters) | 0 / 60 |
| cpu.Setup | 3.61, 3.42, 3.53, 3.46 | 1.78, 1.67, 1.60, 1.63 |
| cpu.Compile | 10.35, 9.75, 10.23, 9.94 | 11.06, 10.14, 10.26, 10.39 |
| Engine | 17.12, 15.93, 16.75, 16.46 | 15.98, 14.66, 14.91, 14.98 |
| Frame | 23.21, 21.96, 22.55, 22.54 | 22.57, 20.76, 21.08, 20.97 |

Here kept cost more than forced, through the per-frame caster comparison. #533 changes that: the
comparison now stops once every view is reached, and a churn like this one is drawn as forced is, from a
sample of the casters.

#### After #533 (#535) on the RX 6900 XT

Same machine, at `9b3213c`.

**Tests.** `Paradise.Rendering.Pbr.Test` on Dawn (D3D12): 461 passed, 3 skipped. On the Vulkan backend
459 passed and 5 failed: the 4 that fail on `main` on this host (the stale Steam layer manifest), and
`steady_froxel_frames_allocate_no_more_than_marched_ones`, which fails now and then on this host on
`main` too (run alone four times: 1 of 4 on `main` at `0076881`, 2 of 4 on #535).

**Image**, kept against `--shadow-redraw true`, last frame of every row, both backends: 0 pixels differ
in `shadows`, in `shadows-moving`, and in the churn case (`--scenario shadows --moving 12500`) run for
30, 31, 33 and 37 frames, so that it ends on different frames of the sampled, full and compared
sequence.

**Churn**, the #533 case, Vulkan backend, CPU path:
`--scenario shadows --moving 12500 --backend vulkan --only "CPU path" --warmup 20 --frames 120`. Four
runs each, in the order kept, forced, before, before, forced, kept, twice. Before is `main` at `0076881`
(kept, before this change). ms.

| | Before (0076881, kept) | #535 kept | #535 forced |
|---|---|---|---|
| `cpu.Setup` | 3.387, 3.385, 3.274, 3.453 | 1.465, 1.449, 1.447, 1.615 | 1.456, 1.522, 1.425, 1.611 |
| Engine | 16.28, 16.10, 15.62, 17.14 | 14.37, 14.98, 14.27, 15.61 | 14.12, 14.45, 14.45, 15.89 |
| Frame | 22.08, 22.23, 21.51, 23.08 | 19.73, 20.46, 19.74, 21.51 | 19.90, 19.90, 19.88, 21.96 |
| `cpu.Compile` | 9.627, 9.652, 9.460, 10.447 | 9.807, 10.204, 9.742, 10.891 | 9.959, 10.140, 10.028, 10.942 |

Views a frame on #535: kept 0, redrawn 60 (4 cascades, 56 churn), 11.63 M texels. On both backends
with 60 frames (medians of 4 runs, before / kept / forced), `cpu.Setup`: Dawn (D3D12) CPU path
3.336 / 1.645 / 1.700, with occlusion 4.155 / 2.567 / 2.591; Vulkan with occlusion
3.974 / 2.261 / 2.511.

So under churn kept now costs what forced costs, within run-to-run spread (Engine 14.27-15.61 against
14.12-15.89 ms), where it cost about 1.9 ms more `cpu.Setup` before.

The comparison also got cheaper where views are kept. `cpu.Setup`, kept, `main` at `0076881` against
#535, two runs each (another process was loading the machine in this batch, so compare the pairs, not
these figures with the table of #530's results above): static `shadows`, Vulkan 1.850, 1.904 against
1.496, 1.584; Dawn (D3D12) 2.409, 2.376 against 1.845, 2.075. `shadows-moving`, Vulkan 2.045, 1.993
against 1.578, 1.693. The savings are as before: `shadows` still keeps 56 views with 1,231 shadow calls
against 1,831 forced, `shadows-moving` still keeps 36 and redraws 24 (20 for casters) with 1,342
calls.

### Pipelines built after start-up (#522)

The disk caches store compiled pipelines; they do not build a pipeline before the first draw that needs it. Most
features build theirs at first use (a material's facing, skinned, cutout and instanced variants, motion vectors, the
depth-normal prepass, fog, the GPU-driven passes), so content or a feature that first appears in the middle of play
builds its pipelines inside that frame. `--scenario traversal` measures it: the field of `--instances` under the sun
at start-up, then one step a frame, each followed by `--frames` frames with nothing new (5 by default):

1. a skinned character, 2. a cutout, double-sided material, 3. a single-sided material, 4. a mirrored instance of it,
5. a blended material, 6. a shadowed spot light, 7. a shadowed point light, 8. TAA, 9. bloom, 10. SSAO, 11. fog,
12. probe GI (`--gi-probes-per-frame` a frame), 13. SSR, 14. the GPU-driven path, 15. occlusion culling.

For each backend it prints the first-playable time (renderer creation, scene upload and the first frame until the
GPU is done), the pipelines built at start-up and late with their time and cache outcomes, the worst late frame, and
a row for every step and every other frame that built a pipeline:

| Column | What it measures |
|---|---|
| Pipelines, Building ms | What the backend built during the frame (`PbrRenderer.LastFramePipelines`) and the time those calls took |
| Frame ms | The frame until the GPU is done, as in the other scenarios |
| Steady ms | The median of the frames after it with nothing new: the same content without building |
| x median | Frame ms against the median of every frame after the first |
| Outside the frame | Pipelines the step built before its frame, while it changed the scene; none of today's steps do |

Under the table, every late frame lists what it built: kind, program, entry points, time and cache outcome (`Hit`,
`Miss`, `Partial` where Dawn found a stage and compiled the rest, `Unknown` where the backend cannot tell). Frame ms
minus Steady ms is the hitch; when it is well above Building ms, the driver compiled more at the first draw than at
creation, which no pipeline report sees. Building ms is time the frame waited. The tables below were measured before
#566, when Dawn built every pipeline in the call that created it, on the calling thread; `--pipeline-creation sync`
still measures that way. Since #566 Dawn builds a pipeline when a stream first binds it, several at a time, and
reports it in that frame with the time the frame spent on it, so the pipelines a feature creates with the renderer
(bloom, probe GI, SSR) are built, and reported, in the frame that turns it on ([below](#start-up-pipelines-built-in-parallel-566)).

Run it the three ways of the table above, each in a process of its own: the cache off, a new directory, and that
directory again once filled.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario traversal --backend dawn-d3d12,vulkan --pipeline-cache off
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario traversal --backend dawn-d3d12,vulkan --pipeline-cache traversal-cache
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario traversal --backend dawn-d3d12,vulkan --pipeline-cache traversal-cache
```

Which pipelines the steps build does not depend on the GPU. On both backends start-up builds 39–40 pipelines and the
traversal 42–43 more: two to four for each new material or winding, five each for TAA and SSAO (motion vectors and
the prepass, a variant for each kind of content already in the scene), three for fog and 15–16 for the GPU-driven path.
The lights build nothing (the sun's shadow pipelines serve them), nor do bloom, probe GI and SSR, whose features
build their pipelines with the renderer whether or not they are on.

#### Measured on the RX 6900 XT

The AMD RX 6900 XT machine of the native Windows tables below (Windows 11, i5-12400). The commands above, defaults:
12,500 instances, 1280x720, one frame a step then 5 steady ones. Four processes, each on its own: the cache off, a
new directory (empty, filled by the run), then that directory twice (filled). Other builds ran on the machine at the
same time, so frame times carry some noise; the building times are far above it. Times in ms; the filled rows give
both runs.

| Cache | Backend | First playable | Start-up pipelines | Late pipelines | Worst late frame | Median frame |
|---|---|---:|---|---|---|---:|
| off | Dawn (D3D12) | 27,662 | 39 in 26,573 (unknown) | 43 in 58,413 (unknown) | 12,301 (278x) | 44.2 |
| | Vulkan | 937 | 40 in 55.0 (miss) | 42 in 4,250 (miss) | 2,040 (144x) | 14.2 |
| empty | Dawn (D3D12) | 27,855 | 39 in 26,850 (miss 26, partial 13) | 43 in 15,016 (miss 19, partial 23, unknown 1) | 12,373 (286x) | 43.3 |
| | Vulkan | 699 | 40 in 37.1 (miss) | 42 in 8.6 (miss) | 31.5 (2.2x) | 14.5 |
| filled | Dawn (D3D12) | 1,165 / 1,134 | 39 in 107 / 99 (hit) | 43 in 82.9 / 80.4 (hit 42, unknown 1) | 120 / 123 (2.5x / 2.6x) | 47.8 / 46.8 |
| | Vulkan | 749 / 708 | 40 in 36.2 / 38.8 (hit) | 42 in 8.5 / 8.8 (hit) | 34.1 / 43.4 (2.2x / 2.7x) | 15.2 / 16.2 |

Each step's frame, cache off / empty / filled (the first filled run; the second shows the same, within the noise).
Pipelines is Dawn's count, then Vulkan's where it differs:

| Step | Pipelines | Dawn building | Dawn frame | Vulkan building | Vulkan frame |
|---|---:|---|---|---|---|
| a skinned character | 3 | 6,503 / 106 / 8.7 | 6,557 / 160 / 69 | 1.3 / 1.3 / 0.7 | 14.6 / 15.0 / 13.5 |
| a cutout, double-sided material | 3 | 12,155 / 12,337 / 12.5 | 12,198 / 12,373 / 57 | 2,024 / 1.0 / 1.1 | 2,040 / 16.6 / 17.3 |
| a single-sided material | 4 | 12,105 / 12.5 / 7.9 | 12,142 / 46 / 52 | 1,997 / 0.8 / 1.0 | 2,011 / 12.4 / 12.3 |
| a mirrored instance of it | 2 | 6,686 / 5.9 / 5.2 | 6,713 / 36 / 52 | 2.4 / 0.4 / 0.4 | 14.6 / 12.3 / 12.0 |
| a blended material | 2 | 12,275 / 8.4 / 6.3 | 12,301 / 36 / 49 | 1.0 / 0.7 / 0.6 | 12.9 / 12.0 / 13.4 |
| a shadowed spot light | 0 | | 28 / 29 / 46 | | 14.2 / 13.5 / 13.8 |
| a shadowed point light | 0 | | 34 / 31 / 73 | | 17.6 / 15.9 / 15.2 |
| TAA | 5 | 220 / 167 / 8.2 | 298 / 229 / 85 | 85 / 0.7 / 0.7 | 103 / 19.6 / 26.4 |
| bloom | 0 | | 59 / 40 / 41 | | 18.7 / 15.4 / 16.0 |
| SSAO | 5 | 132 / 91 / 7.3 | 210 / 254 / 87 | 58 / 0.8 / 0.8 | 95 / 31.5 / 34.1 |
| fog | 3 | 1,801 / 1,974 / 5.9 | 1,863 / 2,035 / 70 | 50 / 0.6 / 0.5 | 70 / 22.0 / 19.5 |
| probe GI | 0 | | 649 / 653 / 687 | | 469 / 475 / 477 |
| SSR | 0 | | 54 / 58 / 55 | | 22.2 / 23.5 / 22.4 |
| the GPU-driven path | 16, 15 | 6,536 / 314 / 21.0 | 6,739 / 491 / 120 | 31 / 2.3 / 2.7 | 54 / 26.7 / 28.1 |
| occlusion culling | 0 | | 54 / 50 / 52 | | 10.3 / 10.9 / 11.2 |

- **With a filled cache, late pipelines cost less than a frame.** Dawn on D3D12 builds its 43 in 80–83 ms over
  nine frames, 4–21 ms in any one, against a median frame of 47 ms. Its worst late frame, 120–123 ms (2.5–2.6x), is
  the switch to the GPU-driven path: 21 ms of it builds 16 pipelines, the rest is that step's other first-use work.
  The Vulkan backend builds its 42 in 8.5–8.8 ms, 0.5–2.7 ms in any one frame. So a warm-up from a list recorded in
  earlier runs (#517) is not built: on every run after the first, the disk cache of #520 leaves it nothing to remove.
- **The first run on a machine is what remains.** With no cache, Dawn on D3D12 takes 27.7 s to the first playable
  frame and 58 s more for the 43 late pipelines, in late frames of 6–12 s. Each main-pass variant of `Shaders.pbr`
  and `Shaders.pbrInstanced` takes about 6 s to build (FXC), `Shaders.fogScatter` 1.8 s, and every other late
  pipeline under 110 ms. A first run that fills the cache as it goes still stalls 12.4 s at the first cutout material. On the
  Vulkan backend four main-pass variants took about 1 s each when first built; later runs were served by the AMD
  driver's own shader cache, even with ours empty. A list from earlier runs cannot help a first run. A list shipped
  with the content and built at load could, as could a faster compile: Dawn's DXC path instead of FXC is the first
  thing to measure. That is a follow-up.
- **Not every first-use hitch is a pipeline.** Turning probe GI on costs one frame of 470–790 ms on both backends,
  with no pipeline built in it, whatever the cache. That frame built the trace hierarchy of every mesh in the scene
  (`cpu.TraceBuild`). Since #540 the hierarchies build on worker threads and join a few at a time over the frames
  that follow, at most 1 ms of joining a frame, with the instance hierarchy over them rebuilt on a worker as well.
  RX 6900 XT, two runs a side, `main` at 5a1c15f against #540:
  - `--instances 12500 --only "CPU path" --with gi --warmup 0 --frames 16 --series cpu.TraceBuild`: the worst
    `cpu.TraceBuild` frame goes from 415–631 ms (frame 1) to 12–36 ms on Dawn (the process's first frame, which
    joins nothing) and 4–6 ms on the Vulkan backend; every frame after it in those 16 took at most 10.0 ms. In
    instrumented runs the scene's 601 meshes took from 8 to more than 20 frames to join.
  - With `--warmup 300 --frames 60 --passes true`, `Gi.Trace` is unchanged: 1.95–2.03 ms against 1.99–2.00 ms on
    the Vulkan backend, 5.05–5.24 ms against 5.05–5.11 ms on Dawn.
  - The traversal's "probe GI" step takes 101–107 ms on Dawn and 49–55 ms on the Vulkan backend, from 746–788 and
    463 ms; what is left of it is not the trace build and was not broken down here.
  - `PbrRenderer.BuildTraceGeometry()` for the same scene, at load: 226–309 ms in a process's first rows, 100–116 ms
    in later ones, and the first frame after it 10–40 ms of `cpu.TraceBuild`.
- **Cache outcomes.** Dawn reports unknown with the cache off; miss and partial while it fills; hit when filled, for
  all but one late pipeline (unknown, no lookup during its call). The Vulkan backend reports miss for all with an
  empty cache and hit for all 82 once filled.

### Start-up pipelines built in parallel (#566)

Dawn on D3D12 compiles with FXC, on the thread that asks. Since #566 the WebGPU backend builds a pipeline when a
stream first binds it, through Dawn's asynchronous creation: Dawn's two worker threads take the pipelines a stream
binds, in the order it binds them, the render thread compiles a third while it waits, and a pipeline no stream binds
is not built ([rendering contracts](../../../docs/development/rendering.md)). `--pipeline-creation sync` builds them
as before.

RX 6900 XT, i5-12400 (12 logical processors), Windows 11, `main` at db44284 against this change on it, the cache
off, two rows a process:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 1000 --frames 5 --warmup 2 --only "CPU path" --backend dawn-d3d12 --pipeline-cache off
```

Other sessions ran builds and test suites on the machine. Each process waited for three seconds under 1.5 busy
logical processors, the machine's load was sampled every 250 ms while it ran, and a process with more than 8% of
its samples above what it uses itself (1.2 processors for the synchronous runs, 3.2 for the parallel ones) was run
again; only the others are below. In those the machine's median was 1.2-1.3 busy processors in the synchronous runs
and 2.2 in the parallel ones. The builds ran in turn.

| Build | Start ms, both rows of each process | Median | Process wall s |
|---|---|---:|---:|
| `main` | 15,267 / 14,698, 14,839 / 14,820, 14,939 / 14,551, 14,816 / 14,941 | 14,830 | 31.0-31.5 |
| this change, `--pipeline-creation sync` | 15,045 / 15,097, 15,077 / 14,612, 15,021 / 14,498, 14,687 / 14,972 | 14,996 | 30.9-31.5 |
| this change | 5,184 / 5,016, 5,115 / 4,818, 5,276 / 5,318, 5,342 / 5,019 | 5,149 | 11.4-12.1 |
| `main`, `--with all --trace-geometry load` | 15,065 / 15,084, 15,399 / 14,993, 15,319 / 14,900 | 15,074 | 32.1-32.4 |
| this change, `--with all --trace-geometry load` | 9,948 / 10,719, 10,806 / 9,816, 10,223 / 9,694 | 10,086 | 22.1-22.9 |
| `main`, a filled cache | 796 / 556, 807 / 549, 792 / 571 | | 2.7 |
| this change, a filled cache | 759 / 541, 754 / 543, 759 / 538 | | 2.7 |

- **The default scene's first frame comes 2.9 times sooner**, 14.8 s to 5.1 s. Its first frame binds the two main-pass
  fragment stages of `Shaders.pbr` and `Shaders.pbrInstanced`, which compile side by side; nothing it does not bind
  is built. `main` itself starts in 14.8 s now, against 18.1 s at c9bc565 in #566; that was not looked into.
- **With every feature on, 15.1 s to 10.1 s**: the first frame then binds `Shaders.probeTrace`, and no schedule is
  shorter than its compile.
- **With a filled cache nothing changes** (0.76-0.81 s for a process's first renderer either way).
- **A process ends sooner**: 11.4-12.1 s against 31.0-31.5 s for two rows. Disposing a renderer waits only for builds
  Dawn has started, and nothing is started before a stream binds it.
- **The image does not change.** `--out` of `main` against this change, cache off, `--diff`: `--instances 12500
  --frames 5 --warmup 2`, all six rows, and `--instances 12500 --only "CPU path" --frames 5 --with all
  --point-lights 48 --shadowed-lights 6 --spot-lights 8 --shadowed-spot-lights 4 --warmup 300 --trace-geometry load`,
  both rows: no pixel differs, maximum 0.

`--scenario traversal --backend dawn-d3d12 --pipeline-cache off`, one process each, quiet:

| | `main` | This change |
|---|---:|---:|
| First playable, ms | 14,917 | 5,575 |
| Built at start-up | 39 in 13,920 ms | 7 in 4,482 ms |
| Built late | 44 in 25,561 ms over 9 frames | 48 in 23,069 ms over 14 frames |
| The cutout, single-sided and blended materials' frames, ms | 5,798, 5,539, 5,486 | 2,780, 2,684, 2,769 |
| The probe GI frame, ms | 106 | 6,338 |
| The GPU-driven path's frame, ms | 3,149 | 2,958 |

The frames waited 27.6 s in all against 39.5 s. A new material's frame builds only the main-pass variant it draws:
the single-draw twin `MaterialPrograms` creates beside an instanced one is built when a stream first binds it, not
with it. The other side of it: a feature whose pipelines the renderer creates with it, such as probe GI, has them
built in the frame that turns it on, 6.3 s for `Shaders.probeTrace` with no cache. The stall when a new variant
first appears in play remains; removing it needs a readiness contract (#566).

### Skipping shader optimizations (#566)

`WebGpuRendererOptions.SkipShaderOptimizations` (`--skip-shader-optimizations true`) sets Dawn's
`d3d_skip_shader_optimizations` device toggle: FXC compiles with `D3DCOMPILE_SKIP_OPTIMIZATION`. It is off by
default, for development builds and shader hot reload (#557), where every edit pays FXC again. Same machine and
command, three processes each after one that filled AMD's driver cache with the unoptimized code:

| | Optimized | Skipped |
|---|---:|---:|
| Start ms, parallel (median) | 5,149 | 1,848 (1,711-1,989) |
| Start ms, `--pipeline-creation sync` (median) | 14,996 | 5,628 (5,466-5,958) |

Its GPU cost, `--instances 12500 --only "CPU path" --with all --point-lights 48 --shadowed-lights 6 --spot-lights 8
--shadowed-spot-lights 4 --warmup 300 --frames 60 --passes true`, the cache filled, in the order optimized, skipped,
skipped, optimized (CPU path row, ms):

| | Optimized | Skipped |
|---|---:|---:|
| Pass sum | 18.42, 18.28 | 19.20, 19.14 (+4.4%) |
| `Rtao.Trace` | 2.556, 2.556 | 3.015, 3.015 (+18%) |
| `Gi.Trace` | 7.209, 7.209 | 7.602, 7.602 (+5.5%) |
| `Main` | 4.456, 4.456 | 4.456, 4.456 |

No pixel differs by more than 1/255 from the optimized frame, as two optimized runs differ. What Dawn compiles with
the toggle is cached under other keys: a cache filled without it is not used with it (1,979 ms for the first renderer
over the filled directory of the table above).

### What stays off the GPU-driven path in `mixed` (#524)

`--report true` prints `PbrRenderer.LastPathReport` of each row's last frame under the row: the scene's
instances by the reason extraction leaves them off the GPU-driven path, with the primitives and triangles of
the level the camera draws (level 0 for GPU-driven instances, whose level the GPU selects); then, for each
geometry pass, the calls on each path, GPU-driven, CPU instanced (more than one instance a call) and CPU per
draw, with the instances and triangles of the direct calls; the times the pass binds a pipeline (#613), which
a pass does only where the pipeline changes, and how many of those no draw follows; and, where the path runs, the runs its groups
formed and the material, pipeline and buffer changes that broke them. The counts depend on the scene and on
whether the backend multi-draws, which pools geometry, not on the GPU. The `mixed` scenario's rows, then the
same scene's CPU rows with and without `--with regroup`:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario mixed --report true
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario mixed --report true --only "CPU path"
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario mixed --report true --only "CPU path" --with regroup
```

Of the 50,701 instances (the field, the ground, 200 characters and 500 transparent spheres), the GPU-driven
rows draw 50,001 on the path and leave 700 to the CPU path:

| Reason | Instances | Triangles each | Triangles |
|---|---:|---:|---:|
| `Skinned`: the characters | 200 | 9,216 | 1,843,200 |
| `Blended`: the transparent spheres | 500 | 1,024 | 512,000 |

Passes are named as the report names them (`PbrGeometryPass`).

The CPU rows give all 50,701 `PathOff`. The calls each pass makes, by path, with the CPU paths' instances
and triangles (the field's at the level the camera selects):

| Row | Pass | GPU-driven calls | CPU instanced: calls, instances, triangles | CPU per draw: calls, triangles |
|---|---|---:|---:|---:|
| CPU path | `Main` | | 165, 561, 2,111,848 | 33,488, 18,807,640 |
| | `DepthPrime` | | 72, 342, 1,887,592 | 33,209, 18,521,944 |
| | `Shadows` | | 1,427, 24,899, 44,275,824 | 257, 499,144 |
| CPU path, `--with regroup` | `Main` | | 3,431, 31,486, 15,584,528 | 2,563, 5,334,960 |
| | `DepthPrime` | | 3,338, 31,267, 15,360,272 | 2,284, 5,049,264 |
| | `Shadows` | | 1,427, 24,899, 44,275,824 | 257, 499,144 |
| GPU-driven | `Main` | 601 | 94, 419, 2,067,456 | 279, 285,696 |
| | `DepthPrime` | 601 | 1, 200, 1,843,200 | |
| | `Shadows` | 2,404 | 4, 800, 7,372,800 | |
| GPU-driven, multi-draw | `Main` | 27 | 94, 419, 2,067,456 | 279, 285,696 |
| | `DepthPrime` | 27 | 1, 200, 1,843,200 | |
| | `Shadows` | 108 | 4, 800, 7,372,800 | |

The multi-draw rows need multi-draw indirect, which Dawn offers only with `allow_unsafe_apis`; the
GPU-driven rows need indirect first instance. With occlusion the CPU rows' main pass and depth priming make
the same calls, the opaque ones indirectly and sized by the GPU, and `OccluderDepth` adds 33,351 per-draw calls; the GPU-driven rows
draw their groups once for each of the two phases (1,202 and 54 main-pass calls), and the draws they leave to the CPU path
are the same as without it.

Runs of GPU-driven groups, per view, and what broke them:

| Row | Pass | Views | Runs | Material | Pipeline | Buffer |
|---|---|---:|---:|---:|---:|---:|
| GPU-driven | `Main` | 1 | 601 | 7 | 0 | 593 |
| | `DepthPrime` | 1 | 601 | 0 | 0 | 600 |
| | `Shadows` | 4 | 2,404 | 0 | 0 | 2,400 |
| GPU-driven, multi-draw | `Main` | 1 | 27 | 7 | 0 | 19 |
| | `DepthPrime` | 1 | 27 | 0 | 0 | 26 |
| | `Shadows` | 4 | 108 | 0 | 0 | 104 |

- **What holds back the most content in `mixed` depends on the measure.** The transparent spheres are most
  of the instances left on the CPU path (500 of 700) and nearly all of its calls: 372 of the main pass's
  373, as back-to-front order leaves few of them next to a sphere of the same mesh to instance with. The characters are most of its
  triangles: 1.84 M of 2.36 M in the main pass, the same again in depth priming, and 7.37 M in the four
  cascades, all in 6 instanced calls. So skinning (#517's skinning items) is what keeps the most geometry
  off the path, and blending what keeps the most calls.
- **Multi-draw runs break at buffer pages more than at materials.** The main pass's 27 runs end 19 times at
  a page of the geometry pool and 7 times at one of the eight materials; facing never breaks them in this
  scene. Without multi-draw nothing was pooled, so every primitive was a run of its own; Dawn on D3D12 pools
  since #632.
- Counted on a host without a GPU, at the commit that added the report: the GPU-driven rows on Dawn over
  lavapipe (the Vulkan backend's multi-draw-count rows give the same counts), the CPU rows with the same scene recorded by a renderer that draws nothing, since lavapipe
  crashes there on the 50,000-instance CPU path (at `main` too). At 500 instances the two give the same
  counts in every row.

### Posed bounds for skinned draws (#541)

Skinned draws on the CPU path are culled by the box of their pose each frame, by the camera and by every
shadow view; before, they were drawn into every view. With this change, an instanced main-pass run also
goes on past draws the camera culled, for rigid draws as well as skinned ones; before, a culled draw ended
the run. Measured on the RX 6900 XT machine above (Windows 11), 1280x720. Before is `main` at 5a1c15f
with this change's benchmark directory, so the scenes are the same; after is ed12345. Each side ran twice,
in the order before, after, after, before. Figures are for the Vulkan backend's "CPU path" row, with Dawn
(D3D12) in brackets; Dawn's timestamps step by 0.066 ms.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario skinning --frames 60 --warmup 20 --passes true --backend dawn-d3d12,vulkan --only "CPU path"
# the same with --skinned-off-view 50
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario culling --frames 40 --warmup 20 --backend dawn-d3d12,vulkan
```

`--scenario skinning`, every character in view:

| | Before | After |
|---|---:|---:|
| `Shadow.Atlas`, ms | 1.897 [1.901] | 0.756 [0.721–0.786] |
| Pass sum, ms | 4.20 [4.46] | 3.05 [3.28] |
| Frame, ms | 5.44–5.55 | 4.37–4.45 |
| Frame, Dawn "CPU path, occlusion" row, ms | 5.86–5.93 | 5.00–5.09 |
| Scene calls / shadow calls | 2 / 8 | 2 / 7 |
| `cpu.Partition`, ms | 0.076–0.090 | 0.19–0.21 |
| `cpu.Setup`, ms | 0.15–0.18 | 0.19 |

`--scenario skinning --skinned-off-view 50`, half the characters out of view:

| | Before | After |
|---|---:|---:|
| `Shadow.Atlas`, ms | 1.896 [1.901] | 0.549 [0.524] |
| `Prepass.DepthNormal`, ms | 0.501 [0.459] | 0.260 [0.262] |
| `Main.DepthPrime`, ms | 0.477 [0.459] | 0.238 [0.262] |
| `Main`, ms | 0.675 [0.786] | 0.421 [0.590] |
| `MotionVectors.Geometry`, ms | 0.518 [0.524] | 0.518 [0.524] |
| Pass sum, ms | 4.13 [4.26] | 2.05 [2.23] |
| Scene calls | 2 | 2 |
| Submit, ms | 0.20–0.21 [0.32–0.33] | 0.17–0.18 [0.31–0.34] |
| Frame, ms | 5.31–5.37 [8.09–8.55] | 3.26–3.31 [7.03–7.11] |
| Frame, Dawn "CPU path, occlusion" row, ms | 5.66–5.70 | 3.79–3.81 |

`--scenario culling`: 50,000 instances and 50,000 small objects on the CPU path, rigid draws only:

| | Before | After |
|---|---:|---:|
| Scene calls | 44,624 | 33,246 |
| Submit, ms | 16.1–16.5 [80.2–80.4] | 9.8–9.9 [56.6–62.1] |
| Submit with occlusion, ms | 24.3–24.7 [185.6–189.1] | 17.1–17.2 [103.4–105.5] |
| `Main`, ms | 7.52 [7.34] | 3.09 [3.15–3.21] |
| Pass sum, ms | 13.68 [13.96–14.09] | 9.03 [9.11] |
| Pass sum with occlusion, ms | 16.42 [20.58–20.71] | 11.18 [11.53–11.60] |
| Frame, ms | 75.4–77.5 [142.4–143.1] | 67.8–68.6 [119.4–128.9] |
| Frame with occlusion, ms | 93.0–95.5 [261.6–267.4] | 82.3–84.8 [172.7–176.9] |
| `cpu.Setup`, ms | 9.2–9.4 [9.9–10.0] | 10.1 [10.7–11.1] |

- **The four cascades skip the characters outside them.** With every character in view, `Shadow.Atlas` drops
  from 1.90 to 0.72–0.79 ms, about the 0.745 ms the same characters cost rigid (#541). The four camera
  passes are unchanged within 0.005 ms, and the pass sum drops from 4.2–4.5 to 3.1–3.3 ms.
- **With half out of view, the camera passes halve.** The depth-normal prepass, depth priming and the main
  pass drop by about half, and the scene still draws in 2 calls. The pass sum goes from 4.1 to 2.1 ms and
  the frame from 5.3 to 3.3 ms.
- **The motion pass does not change.** On the CPU path it draws every draw, camera-culled ones included, for
  rigid and skinned draws alike, as on `main` (#544 changes that, [below](#the-motion-pass-skips-what-the-camera-culled-544)).
- **Runs that span culled draws matter most for rigid scenes.** In `culling`, scene calls fall from 44,624 to
  33,246. Submit goes from 16.1–16.5 to 9.8–9.9 ms on the Vulkan backend and from 80.2–80.4 to 56.6–62.1 ms
  on Dawn (D3D12). `Main` goes from 7.5 to 3.1 ms. Listing the runs' slots costs 0.7–1.1 ms of `cpu.Setup`
  in that scene.
- **In the default scene (`--instances 12500 --only "CPU path"`) few runs hold a culled draw.** Scene calls go
  from 8,259 to 8,248, the GPU passes are unchanged, and `cpu.Setup` is 0.1–0.2 ms higher (1.12–1.22 →
  1.30–1.32 on the Vulkan row). Its Engine and Frame times swing more from run to run than the two builds
  differ, so no other CPU change is claimed for it.
- **Posing costs CPU in extraction**: `cpu.Partition` goes from 0.08–0.09 to 0.19–0.21 ms. On the process's
  first row (Dawn, CPU path) it is 0.21–0.31 ms before and 1.18–1.20 after. That is warm-up under tiered
  compilation: on a host without a GPU, the first row's `cpu.Partition` matched the other rows with
  `DOTNET_TieredCompilation=0`, and also with `--warmup 400` (0.165 ms against 0.173–0.182).
- `--scenario mixed --backend vulkan --report true`, one run each: the CPU-instanced shadow content goes
  from 4 calls, 800 instances and 7,372,800 triangles to 3 calls, 321 instances and 2,958,336 triangles.
  `Shadow.Atlas` goes from 3.52 to 3.30 ms and the pass sum from 9.31–9.33 to 9.08–9.11 ms.
- **Images:** frames from `main` and from ed12345 (`--out`, then `--diff`) were compared on both backends.
  The default scene, `culling`, `mixed` and `skinning` at half out of view differ in no pixel. `skinning`
  with every character in view differs by at most 1/255, as two runs of `main` do against each other.
- **History:** at 5cb148b a culled draw still ended a run, so with half the characters out of view the
  camera passes made 495 calls, and Submit went from 0.18 to 0.41–0.46 ms (0.30–0.33 to 1.14–1.15 on Dawn).
  ed12345 lets runs span culled draws.

### The motion pass skips what the camera culled (#544)

The CPU-path `MotionVectors.Geometry` pass draws only the draws the camera's frustum keeps, per draw and in
#525's batches, whose runs go on past a culled draw ([motion vectors](../Paradise.Rendering.Pbr/MOTION_VECTORS.md#culling));
before, it drew every CPU-path draw. Measured on the RX 6900 XT machine above (Windows 11), 1280x720. Before is
`main` at 1fc538a, after is d60f861. Each side ran twice, in the order before, after, after, before. Figures are
for the Vulkan backend's "CPU path" row, with Dawn (D3D12) in brackets; Dawn's timestamps step by 0.066 ms.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario skinning --skinned-off-view 50 --frames 60 --warmup 20 --passes true --backend dawn-d3d12,vulkan --only "CPU path"
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --only "CPU path" --with motion-vectors --frames 60 --warmup 20 --passes true --backend dawn-d3d12,vulkan
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario mixed --with motion-vectors --frames 60 --warmup 20 --passes true --backend dawn-d3d12,vulkan
```

| | Before | After |
|---|---:|---:|
| `skinning --skinned-off-view 50`: `MotionVectors.Geometry`, ms | 0.518 [0.524] | 0.274 [0.262] |
| `skinning --skinned-off-view 50`: `Prepass.DepthNormal`, ms | 0.260 | 0.260 |
| `skinning --skinned-off-view 50`: pass sum, ms | 2.04 [2.23] | 1.80 [1.97] |
| 12,500 instances: `MotionVectors.Geometry`, ms | 0.931 [0.918] | 0.639 [0.655] |
| 12,500 instances: pass sum, ms | 3.02–3.03 [3.01–3.08] | 2.73–2.74 [2.75] |
| 12,500 instances: pass sum with occlusion, ms | 3.65 [3.74] | 3.36 [3.41] |
| `mixed`: `MotionVectors.Geometry`, ms | 2.79–2.80 [2.818] | 2.79–2.80 [2.818] |

The motion pass's CPU-path draws, as `--report true` counts them (counted on a host without a discrete GPU; the
counts follow the scene, not the device):

| Scene | Before | After |
|---|---|---|
| `skinning --skinned-off-view 50` | 2 calls, 1,001 instances, 9.22 M triangles | 2 calls, 495 instances, 4.55 M triangles |
| 12,500 instances | 12,481 calls, 12,501 instances, 16.57 M triangles | 8,248 calls, 8,274 instances, 4.47 M triangles |
| `mixed` | 5 calls, 700 instances | 5 calls, 694 instances |

- **The motion pass now draws what the prepass and the main pass draw.** With half the characters out of
  view it halves, 0.518 to 0.274 ms, as the other camera passes did in #541. In the 12,500-instance scene
  it drops from 0.93 to 0.64 ms and its calls from 12,481 to 8,248, the main pass's count.
- **No Submit or Frame gain is claimed.** In the 12,500-instance scene Submit went from 3.94–4.20 to
  3.62–4.06 ms on the Vulkan row and from 18.9–19.6 to 18.4–20.9 ms on Dawn's; the two sides overlap.
  Dawn's occlusion row went from 27.6–28.0 to 25.2–25.3 ms, the one row where they do not.
- **`mixed` does not change**: 694 of its 700 CPU-path instances are in view. Its Engine, Submit and Frame
  swung more between the two before runs than between before and after.
- **Images:** final frames with TAA from `main` and from d60f861 (`--out`, then `--diff`), on both backends, for
  `skinning --skinned-off-view 50` and the 12,500-instance scene (each `--with taa --moving 1000`) and `mixed`'s
  multi-draw row, differ by at most 1/255, as two runs of `main` do against each other in such scenes.

### Probe GI over meshes joined over frames (#548)

Since #540 the trace hierarchies join over the first frames that trace, and the probes settled against the partial
scene: the GI frame differed from run to run. On the RX 6900 XT machine above, at 1fc538a, two runs of
`--instances 12500 --only "CPU path" --with gi` differed by 39–43% of the pixels at `--warmup 100` and by 10–11% at
`--warmup 600`. Since #548 the first frame that traces the whole scene starts the probes over, as at load.

- **A `frames` run is a `load` run k frames younger**, k being the frames the joining took: 12 to 21 on the RX 6900
  XT, depending on the row and the run. At the same probe age the two render the same frame, byte for byte
  (`GiJoinConvergenceTests`). At the same frame number they differ by 3.9–5.8% of the pixels (more than 2/255), as
  much as the load-time path's own frames ten apart differ by (4.6%): a shift in time, not a different result.
  Measured at 12,500 instances, `--warmup 600`, on a WSL2 host's software Vulkan (lavapipe), images only.
- **To compare GI images between runs, pass `--trace-geometry load`**: it gives the same frame every run.
- **Not taken: catching up.** A second GI update a frame, until the probes had had one for every frame, made the
  default path's frame the load-time path's exactly (f405efc, not merged; on the RX 6900 XT no pixel differed on
  either backend). It ran for as many frames as the joining took, at 1.8–2.7 ms a frame on the Vulkan backend and
  4.4–7.1 ms on Dawn (D3D12), with a third atlas pair meanwhile. No player sees which of two frames k apart a frame
  is, so the default path does not pay for it; the exact frame is `--trace-geometry load`'s.

### Lights and shadow views in a storage buffer (#545)

The scene lights and shadow views moved out of the 49,616-byte frame uniform block into one storage buffer,
`frameLights`: the lights first, then the shadow views. The limits stay at 64 lights and 384 views (both became
budgets since: [lights](#step-3-up-to-1024-lights), [shadow views](#shadow-views-beyond-384-583)).

Measured on the RX 6900 XT machine above (Windows 11), 1280x720, at cbc3377 (with #550 and `main` at 9b0d2ea merged
in). Before is `main` at 9b0d2ea unless the table says otherwise. Each side ran twice, in the order before, after,
after, before. Figures are GPU ms for the Vulkan backend's row, with Dawn (D3D12) in brackets; Dawn's timestamps step
by 0.066 ms.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario lights --passes true --backend dawn-d3d12,vulkan --only "CPU path"
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario shadows --passes true --backend dawn-d3d12,vulkan --only "CPU path"
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --only "CPU path" --with gi --warmup 300 --trace-geometry load --passes true --backend dawn-d3d12,vulkan
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 50000 --only "GPU-driven, multi-draw" --point-lights 40 --spot-lights 8 --passes true --backend dawn-d3d12,vulkan
```

| Scene | Pass | Before | After |
|---|---|---:|---:|
| `--scenario lights` | `Main` | 0.782–0.789 [0.918] | 0.778–0.784 [0.852] |
| | Pass sum | 2.15 [2.29] | 2.14–2.15 [2.23] |
| | `cpu.Upload` | 0.81–0.82 [0.61–0.65] | 0.82–0.84 [0.61–0.63] |
| `--scenario shadows` | `Main` | 0.763–0.768 [0.852] | 0.756–0.757 [0.786] |
| | `Shadow.Atlas` | 0.776 [0.786] | 0.776 [0.786] |
| `--with gi --warmup 300 --trace-geometry load`, before = 5a1c15f | `Gi.Trace` | 1.99 [5.11–5.18] | 1.98–1.99 [5.05–5.11] |
| | `Gi.Blend` | 0.369 [0.524] | 0.370 [0.524] |
| | `Main` | 0.901 [1.114] | 0.922 [1.114] |
| 50,000 instances, `GPU-driven, multi-draw`, 40 point and 8 spot lights | `Main` | 3.144–3.149 [3.211] | 3.146–3.148 [3.211] |

- **Nothing moves by more than a timestamp step on Dawn, or by more than 0.05 ms on the Vulkan backend.**
- **With probe GI, `Main` is 0.02 ms higher on the Vulkan backend** (0.901 → 0.922 ms). It was higher in every run
  at all three heads measured, and no cause is known. Dawn's `Main` does not move. The GI row compares like with
  like: both sides hold the load-time GI state, with the before side on `main` at 5a1c15f.
- **No gain is claimed for the everything-on scene** (`--with all --point-lights 48`). There is no clean before at
  this head: 5a1c15f lacks #546, which shortens the motion pass. `Main` was 1.96 ms on 5a1c15f and 1.91 here
  [2.753 and 2.687]; `Gi.Trace` was 2.04–2.06 and 2.05–2.06.
- **Images:** `--out`, then `--diff`, on both backends, for both "CPU path" rows. No pixel differs in any of these:
  - Against `main` before #543 (5a1c15f, which renders the same GI frame every run), with `--trace-geometry load`:
    - `--with gi --warmup 600`;
    - `--with gi --point-lights 20 --warmup 300`;
    - `--with all --point-lights 48 --shadowed-lights 6 --spot-lights 8 --shadowed-spot-lights 4 --warmup 300`;
    - `--with rtao --warmup 60`.
  - Against `main` at 9b0d2ea: `--scenario lights`, `--scenario shadows`, and 50,000 GPU-driven multi-draw
    instances with 40 point lights, 8 spot lights, 4 shadowed point and 4 shadowed spot lights.
  - GI images are compared only with the geometry built at load. At these heads, GI frames that joined their trace
    geometry over several frames varied between runs, even on `main` (#548); since #548 they are the load-time
    path's frames a few frames younger, which still differs from run to run.
- **Tests:** `Paradise.Rendering.Pbr.Test` on Dawn (D3D12) had 503 passed, 3 skipped, 0 failed. On the Vulkan
  backend, 502 of 506 passed; the 4 failures are the ones this host has on `main`.

### Probe GI from frame to frame (#563)

The scene is static, yet with `--with gi` its frame kept changing long after the probes had converged, at 600, 1,200
and 2,400 frames alike: whole objects dimmed by 16–27 levels from one frame to the next and recovered over about
six. Without `gi`, consecutive frames were identical. Two things caused it:

- **The scene's spheres were wound clockwise seen from outside**, against their own normals. The raster drew them
  all the same, as the back faces of double-sided materials, which get no direct sun. The probe trace read each one
  as the inside of something. Of the 2,025 probes above the field, 1,222 saw more than a quarter back faces in their
  first frame and relocated into the objects; 654 were inactive by frame 600. `StressScene.Sphere` now winds its
  triangles counter-clockwise.
- **A relocated probe never came to rest**: about 1,014 probes moved in every frame, most by up to 5% of the spacing.
  `probeUpdate.slang` now stops a relaxing probe twice as far from a surface as the nudge starts
  ([rendering contracts](../../../docs/development/rendering.md#compute-ray-tracing-and-probe-gi)).

Measured on an Apple M3 Max (Dawn on Metal), 1280x720. Before is `main` at c9bc565.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --only "CPU path" --frames 5 --with gi --trace-geometry load --warmup 600 --out w600
# the same with --warmup 599, 588, 2399 and 2400, then
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --diff w599 w600
```

| `--warmup` of the two runs | | Pixels > 2/255 | > 8/255 | > 32/255 | Max |
|---|---|---:|---:|---:|---:|
| 599 and 600 | Before | 24,113 (2.62%) | 6,493 (0.70%) | 723 (0.08%) | 124 |
| | After | 0 | 0 | 0 | 2 |
| 588 and 600 | Before | 45,592 (4.95%) | 21,353 (2.32%) | 1,599 (0.17%) | 128 |
| | After | 43 (0.00%) | 0 | 0 | 8 |
| 2,399 and 2,400 | After | 1 | 0 | 0 | 3 |

Both "CPU path" rows give these numbers. The same warm-up still gives the same frame, byte for byte. What is left
is the ray rotation under a hysteresis of 0.97.

- **Every image this tool saves changes**: the objects are sunlit now. Compare `--out` runs only on the same side
  of #563.
- **Rows with `gi` trace for longer: `Gi.Trace` went from 6.5–8.0 to 9.3–11.2 ms** on this host, over the four rows
  it offers at 12,500 instances (`--with gi --trace-geometry load --warmup 300 --passes true`, two runs a side in the
  order before, after, after, before, with another session at work on the machine). All 4,050 probes trace now, and
  a ray that hits an object is lit where it used to return at once as a back face. Rows without `gi` did not move
  beyond the spread between runs (the CPU path row's Frame was 25.9 and 27.1 ms before, 23.5 and 30.0 ms after).
- **The tables in this file from before #563 were measured with the old winding**: every RX 6900 XT table. Their
  figures with `gi` (`Gi.Trace` under #545) will read higher when measured again; they are not re-measured here.
- **With the winding right, no probe of this scene relocates.** Its fitted volume is two layers of probes 9.6 m
  apart, one under the ground and one above every object. `relocated_probes_come_to_rest` covers the renderer's
  fix, in a scene whose probes do relocate: 44 to 51 of 52 relocated probes moved in every frame before, one of 53
  after.

### Lights beyond 64: what the froxels would hold (#553)

When this was measured a frame shaded 64 lights, and each froxel of the light grid (a 32 px tile in one of 32 depth
slices) kept its lights as two mask words. Before the masks become lists, `--light-grid` counts what the lists would hold: every point and spot
light of a scene, binned on the CPU by the reference the shader is tested against (`LightGridOccupancy`). It draws
nothing and needs no GPU, and its figures follow the scene and the frame size alone, so every machine prints these.

```sh
dotnet run -c Release -f net11.0 --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --light-grid
```

The lights are the `lights` scenario's, in its proportions (40 point lights in view, 8 spot lights and 15 point
lights off screen of every 63), laid out two ways: **dense**, on the scenario's field, where more lights stand closer
together, and **spread**, on a field grown to keep the scenario's spacing, where more lights reach further out. At
1920x1080 (65,280 froxels; at 1280x720 and 3840x2160 the tests and the memory follow the froxels, and the rest
differs little):

| Layout | Lights | Tests, M | Occupied | Mean | p95 | Largest | Over 14 | Over 30 | Over 62 | Exact lists, MB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| either | 63 | 4.1 | 15.2% | 3.0 | 6 | 10 | 0.0% (0.0%) | 0.0% (0.0%) | 0.0% (0.0%) | 0.30 |
| dense | 256 | 16.7 | 17.0% | 9.8 | 27 | 42 | 27.7% (21.5%) | 1.9% (0.8%) | 0.0% (0.0%) | 0.46 |
| dense | 1,024 | 66.8 | 17.3% | 36.3 | 108 | 166 | 59.9% (70.0%) | 43.1% (48.0%) | 23.8% (18.5%) | 1.03 |
| dense | 4,096 | 267.4 | 17.4% | 142.7 | 445 | 697 | 82.0% (91.0%) | 69.0% (82.6%) | 56.6% (68.6%) | 3.33 |
| spread | 256 | 16.7 | 25.5% | 3.6 | 10 | 15 | 0.1% (0.0%) | 0.0% (0.0%) | 0.0% (0.0%) | 0.36 |
| spread | 1,024 | 66.8 | 72.8% | 3.3 | 11 | 34 | 2.4% (3.2%) | 0.1% (0.0%) | 0.0% (0.0%) | 0.55 |
| spread | 4,096 | 267.4 | 74.6% | 3.6 | 16 | 86 | 5.4% (19.9%) | 1.7% (6.0%) | 0.1% (0.3%) | 0.59 |

- **Tests**: sphere-box tests a frame when every froxel tests every light, as `lightCull.slang` does. At 3840x2160,
  4,096 lights are 1,069.5 M.
- **Occupied**: froxels a light reaches. **Mean**, **p95** and **Largest**: lights in an occupied froxel.
- **Over K**: occupied froxels more than K lights reach and, in brackets, the share of all froxel-light pairs a list
  of K lights a froxel would drop.
- **Exact lists**: one word a froxel and 16 bits a froxel-light pair, the least a list of any length takes. Lists of
  a fixed 14, 30 or 62 lights a froxel (8, 16 or 32 words: a count, then two 16-bit slots a word) take 1.99, 3.98 and
  7.97 MB at 1920x1080 and four times that at 3840x2160, whatever the scene; the masks take 0.50 MB today.

What they say:

- **At the spacing the `lights` scenario has, more lights hardly fill a froxel more**: 4,096 lights leave the mean
  at 3.6 and the 95th percentile at 16. The froxels far from the camera are the ones that fill (86 in the largest).
- **Lights crowded on one field fill every froxel in proportion**: 1,024 put 36 in the mean froxel and 166 in the
  largest, and a list of 62 would drop 18.5% of the pairs.
- **A fixed list is both too large and too small**: exact lists take 0.59 MB where 4,096 lights are spread and 3.33 MB
  where they are crowded, against 3.98 MB for lists of 30 that drop 6.0% and 82.6% of the pairs there.
- **Binning's tests grow with the froxels and the lights**: against the 4.1 M tests of 63 lights at 1920x1080,
  1,024 lights there are 16 times as many, and 4,096 at 3840x2160 are 260 times. What a test costs on the GPU is not
  measured here: `LightCull.Bin` with 63 lights at 1280x720 reads 0.000-0.066 ms on the Apple GPU this was written
  on (Dawn on Metal), which is its timer's step. The one measurement of more lights is an old one in
  `docs/development/rendering.md` (2026-09-07, an Apple M-series, 1280x960, so 38,400 froxels): 0.039, 0.093, 0.312
  and 1.229 ms at 64, 256, 1,024 and 4,096 lights, linear in the lights, with a two-level cull no faster. If a
  test still costs what it did there, 1,024 lights at 1920x1080 would bin in about 0.5 ms and 4,096 at 3840x2160
  in about 8 ms; that is arithmetic, not a measurement.

#### Step 2: exact sets at 64 lights

A froxel's lights are exact at any number of lights now, at the same limit of 64: each froxel has a record of two
mask words for its slots below 64 and, for the slots from 64 up, where a list of them starts and how many it holds,
16-bit slots in ascending order; every directional light is among them. They live in the binding the masks had
(`froxelLights`, [rendering contracts](../../../docs/development/rendering.md#compute-ray-tracing-and-probe-gi)).
A frame of up to 64 lights lists nothing. `--light-grid` prints what it did before: its scenes have no sun, and the
sets hold what it counts.

The first cut held every slot in the list, no masks. The Apple figures below are of that cut; the RX 6900 XT's, which
made the masks come back for the slots below 64, follow them.

Measured on an Apple M3 Max (Dawn on Metal) that other sessions were using at the same time, so the figures are
rough. Before is `main` at 4416523. Dawn's timestamps step by 0.066 ms on this machine, so `LightCull.Bin` and `Main`
below are the mean of each frame's figure (`--series`, the slowest fifth and fastest twentieth of the frames left
out), which steps finer than a median of them; `cpu.Setup` is the median.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario lights --passes true --series Main --frames 120
# the same with --size 3840x2160, and with --series LightCull.Bin --frames 60 --size 1920x1080 and 3840x2160
```

**How binning fills the lists.** Either each thread counts its froxel's lights, its workgroup sums the counts in
shared memory and takes the group's words with one atomic add, and the thread fills them (one dispatch), or a count
pass, a prefix sum over the froxels and a fill pass (three dispatches and a scratch buffer). Both test every light
twice. `LightCull.Bin`, ms, two runs each, `CPU path` / `CPU path, occlusion`:

| Frame | Masks (`main`) | One dispatch, atomic per workgroup | Count, prefix sum, fill |
|---|---:|---:|---:|
| 1920x1080 | 0.037/0.048, 0.117/0.071 | 0.064/0.054, 0.053/0.057 | 0.080/0.072, 0.079/0.074 |
| 3840x2160 | 0.130/0.121, 0.120/0.121 | 0.133/0.166, 0.137/0.137 | 0.193/0.190, 0.179/0.174 |

The one dispatch is the one kept, about 30% faster than the three; at 3840x2160 it is within noise of the masks.
The price is that where a froxel's list lies changes from frame to frame, which no reader depends on.

**How the scene pass walks them.** Directional lights shade every fragment and are not culled, so the first cut kept
them in a list of the frame's and merged it with the froxel's, slot by slot. `Main` at 3840x2160, ms, `CPU path` /
`CPU path, occlusion`:

| Walk | Runs |
|---|---|
| Masks (`main`) | 4.50/4.36, 4.41/4.35, 4.47/4.36, 4.65/4.42, 4.48/4.42 |
| The froxel's list merged with the directional one | 4.78/4.62, 4.70/4.59, 4.71/4.63, 4.70/4.64, 4.69/4.67 |
| One list with the directional lights in it | 4.38/4.31, 4.38/4.34, 4.36/4.29 |

The merge cost about 5% of `Main`; one list, walked with two words of state as the masks were, costs nothing
measurable. So every froxel's list holds the directional lights, a slot each, and the merge is left to the fog,
whose list also takes the point and spot lights of no range.

**Before and after**, alternating (after, before, before, after, after, before, before, after), `--scenario lights
--passes true`, `CPU path` / `CPU path, occlusion`:

| Frame | Figure | Before | After |
|---|---|---|---|
| 1280x720 | `Main` | 2.95/2.51, 2.83/2.76, 3.37/2.91, 2.73/2.50 | 2.93/2.80, 2.84/2.82, 2.97/2.68, 3.33/2.47 |
| | `LightCull.Bin` (median) | 0.000-0.066 | 0.066 |
| | `cpu.Setup` | 0.85-0.99 / 1.24-1.35, one run 1.76/3.08 | 0.86-0.89 / 1.25-1.34 |
| 3840x2160 | `Main` | 4.34/4.29, 4.35/4.29, 4.36/4.29, 4.43/4.29 | 4.34/4.33, 4.39/4.37, 4.36/4.31, 4.37/4.36 |
| | `LightCull.Bin` (median) | 0.131 | 0.131 |
| | `cpu.Setup` | 0.89-0.95 / 1.28-1.34 | 0.86-1.06 / 1.25-1.69 |

- **Nothing moves beyond the spread between runs** on this machine. At 1280x720 `Main` spans 0.9 ms between runs
  of the same build. The authoritative figures are the RX 6900 XT's, on Dawn (D3D12) and the Vulkan backend.
- **`cpu.Setup` gains a bound** on what the lists hold together, from each light's extent in froxels
  (`ClusterBinning.SlotBound`), which sizes the buffer between frames so no list is cut short; at 64 lights it does
  not show against the spread.
- **Images:** `--out`, then `--diff`, against `main` at 4416523, both rows: no pixel differs (the largest difference
  is 0) in `--scenario lights`, `--scenario shadows`, `--instances 12500 --only "CPU path" --with fog --point-lights
  48 --spot-lights 8 --shadowed-lights 4 --shadowed-spot-lights 2 --off-screen-lights 7`, and `--instances 12500
  --only "CPU path" --with all --point-lights 48 --shadowed-lights 6 --spot-lights 8 --shadowed-spot-lights 4
  --warmup 300 --trace-geometry load`.

#### Step 2 on the RX 6900 XT: masks below 64, lists past them

On the AMD RX 6900 XT of the native Windows tables (Adrenalin 32.0.21045.29003, i5-12400), the first cut made `Main`
of `--scenario lights --passes true` 14% slower on Dawn (D3D12) at 1280x720 (0.918 to 1.049 ms) and 21% at 3840x2160
(1.835 to 2.228 ms), and 1-3% on the Vulkan backend.

**Where the time went.** The evidence points at the registers the scene program holds. Dawn caches the DXBC it
compiles (FXC, `ps_5_1`) in the pipeline cache, and Radeon GPU Analyzer 2.15.1 compiles that DXBC for gfx1030
(wave64), with a stand-in vertex shader and root signature. It finds at most 125 VGPRs live in `main`'s scene program
and 139 in the first cut's. In every variant below that was both analysed and timed, `Main` is within a timer step of
`main`'s where at most 128 are live, and four to eight steps slower where more are. 128 is what lets four wave64 waves
share a SIMD's registers, so fewer waves in flight would explain it, but that was not observed directly, and the count
RGA says the driver requests does not predict the time (128 live and 231 requested ran within a step of `main`). Loads are a
part at most: reading a slot ahead changed nothing, reading one word for two lights won back 0.13 of the 0.39 ms. The
Vulkan backend's programs (counts from AMD's pipeline cache, wave32) hold 141 to 144 VGPRs in every variant; there, a
loop that chose between a mask and a list every light compiled to three nested branches.

**What was tried.** Peak live and requested VGPRs of the D3D12 scene program (RGA), and `Main` at 3840x2160, CPU
path, ms. Vulkan figures are against `main` in the same sitting, as they drift between sittings (`main` read
1.627-1.630 early in the day). A few more rearrangements were only analysed, not timed, and are not listed.

| Variant | VGPRs live / requested | D3D12 `Main` | Vulkan `Main`, against `main` |
|---|---:|---:|---|
| `main`: two mask words | 125 / 128 | 1.835 | 1.590-1.605 |
| The first cut: one list, a slot read every light | 139 / 148 | 2.163-2.228 | 1.642 against 1.602 |
| The same, the next slot read a light ahead | not read | 2.228 | 1.709 (first cut that sitting: 1.678) |
| The same, one word read for two lights | 142 / 151 | 2.097 | 1.610-1.613 (`main` not run beside it) |
| Masks below 64 and a list, one loop taking each slot from either by branches | 128 / 128 | 1.835 | 1.640 against 1.602-1.604 |
| The same, chosen with selects | 128 / 128 | 1.901 | 1.640-1.642 against 1.601 |
| The same by branches, the list emptied where a uniform says the frame has none | 128 / 231 | 1.835-1.901 | 1.650 against 1.601 |
| A loop over the masks, then one over the list | 140 / 151 | 2.294 | 1.639-1.642 against 1.600 |
| One of two loops picked by whether the fragment has a list | 143 / 167 | 2.228 | 1.627-1.629 against 1.602-1.604 |
| The list stored as windows (a base and two mask words) | 143 / 156 | 2.359 | 1.628 against 1.601 |
| List slots moved into the masks a window at a time, list words read in every frame | 132-133 / 141 | 2.097 | 1.616-1.620 against 1.602-1.605 |
| **The same, list words read only in a frame that lists (kept)** | **128 / 128** | **1.835** | **1.601-1.615 against 1.590-1.605** |
| Kept, the view depth computed before the clustering test | 144 / 152 | 2.163 | 1.591-1.594 against 1.596-1.598 |
| Kept, the next window behind a test of the uniform | 130 / 231 | 2.097 | 1.609 against 1.598 |
| Kept, all records' masks stored apart from their list words | 131 / 140 | 2.097-2.163 | 1.610-1.613 against 1.600-1.602 |
| For scale: the masks alone, no list (not exact past 64) | 125 / 128 | 1.835 | 1.580-1.587 against 1.597-1.601 |

The kept walk reads the masks as `main` did, takes each slot from them in a loop that differs from `main`'s by one add,
and, only once the masks are spent, moves the list's next slots within 64 of the lowest into the mask and goes round
again. Its list words are read only in a frame that lists anything (`frame.lightSets.lists`). The register count is
sensitive to where values are computed: the fragment's view depth is computed under the test for clustering, and the
slots past the masks that shade without clustering come from the frame uniforms (computed in the shader they took
131-132 live VGPRs, which was not timed).

**Before and after**, `main` at db44284 against this branch, in the order before, after, after, before, two sets
(`--scenario lights --passes true --backend dawn-d3d12,vulkan`), `CPU path` / `CPU path, occlusion`, ms:

| Frame | Figure | Before | After |
|---|---|---|---|
| 1280x720 | D3D12 `Main` | 0.918/0.918 in all four | 0.918/0.918 in all four |
| | Vulkan `Main` | 0.796/0.784, 0.789/0.787, 0.797/0.785, 0.791/0.790 | 0.794/0.794, 0.792/0.790, 0.799/0.797, 0.795/0.794 |
| | Vulkan `LightCull.Bin` | 0.007 | 0.007 |
| | Pass sum, D3D12 / Vulkan | 2.23/2.88, 2.12-2.13/2.73-2.74 | 2.23/2.88, 2.13-2.14/2.74-2.75 |
| 3840x2160 | D3D12 `Main` | 1.835/1.835 in all four | 1.835/1.835 in all four |
| | Vulkan `Main` | 1.599/1.588, 1.603/1.588, 1.597/1.590, 1.600/1.590 | 1.609/1.596, 1.613/1.596, 1.610/1.600, 1.610/1.598 |
| | Vulkan `LightCull.Bin` | 0.022 | 0.023 |

- **D3D12:** `Main` is `main`'s to the timer's step (0.0655 ms) at both sizes, in every run. The first cut's 0.13 and
  0.39 ms are gone. Its pass sum moves by one step at 3840x2160 between runs of either side (`Shadow.Atlas` reads
  0.721 or 0.786, `LightCull.Bin` 0.000 or 0.066), not with the change.
- **Vulkan:** at 1280x720 `Main` is within the spread of `main`'s runs. At 3840x2160 it is 0.01 ms (0.6%) above them
  in every interleaved run (six more pairs: 1.608-1.615 against 1.597-1.602): small, but repeatable. The light loop's
  slot selection compiles to `main`'s instructions and one add, and variants that differ only in code no frame of 64
  lights runs span -1% to +3%, so it looks like code generation rather than work done. `LightCull.Bin` is
  `main`'s at 1280x720 and 0.001 ms more at 3840x2160 (four record words a froxel written, where two were). The first
  cut's `LightCull.Bin` was 0.012 and 0.031 ms.
- **CPU:** `cpu.Setup`, Engine and Frame move by up to 10% from run to run on both sides, and show nothing of the
  change. Other load was sampled during the runs: a web view used 1-2% of the GPU's 3D engine throughout, and Pikibun
  (up to 126% of a thread) and a WSL VM (69%) were busy in single samples; the D3D12 figures repeated to the digit.
- **Again after merging `main` at dea3cc8** (#567 changed how Dawn's pipelines are built), two sets against it: D3D12
  `Main` 0.918 on both sides at 1280x720, and 1.835 at 3840x2160 but for one run of this branch at 1.901, a step up.
  Vulkan `Main` 0.788-0.799 before and 0.799-0.801 after at 1280x720, 1.597-1.601 before and 1.609-1.613 after at
  3840x2160. The images below were compared again and still do not differ.
- **Again after merging `main` at 806e25c**, two sets against it, `CPU path`. `main` itself had become slower on D3D12:
  timed commit by commit, `Main` went from 0.918 to 1.049 ms at 1280x720 and from 1.835 to 2.228 ms at 3840x2160 at
  fcd1ab7 (#575, the larger material block) and stayed there. This branch, which holds #575 too, reads 0.918 and 1.901 in
  all four runs of each size (the next point says where the rise comes from). Vulkan `Main` is 0.788-0.798 on `main` and 0.791-0.802 here at 1280x720, and 1.598-1.603 and
  1.609-1.616 at 3840x2160, the same 0.01 ms (0.7%) as before. Vulkan `LightCull.Bin` is 0.007 on both sides, and 0.022
  and 0.023. The images below do not differ from `main`'s.
- **Where #575's rise comes from:** `transformUv` (`material.slang`), which it applies to four more textures, as two
  `dot`s with `float3(uv, 1)`. On `main` with those four transforms taken out and the 352-byte block kept, D3D12 `Main`
  is back at 0.918 and 1.769-1.835 ms. It is a cliff, not a cost a transform: the normal, occlusion or emissive one
  alone brings all of it, and taking any one of the four out wins nothing back. That fits a register limit, as above,
  but the compiled programs were not inspected. The same transform written `dot(u.xy, uv) + u.z` also removes it on
  `main`, with the image unchanged in `--scenario lights` and the `--with all` row. Interleaved, `CPU path`, D3D12
  `Main`, ms (four runs each, two for `--with all`):

  | | `main` | `main`, rewritten | This branch | This branch, rewritten |
  |---|---|---|---|---|
  | `lights`, 1280x720 | 1.049 | 0.918 | 0.918 | 0.918 |
  | `lights`, 3840x2160 | 2.228 | 1.835 | 1.901 | 1.901 |
  | `--with all`, 1280x720 | 4.981-5.046 | 4.391-4.456 | 4.456 | 4.522 |

  The rewrite wins nothing on this branch, so it is not in it. Against a `main` without the rise, this branch is one
  step of the timer (0.066 ms) slower at 3840x2160 on D3D12, in every run.
- **Images:** `--out`, then `--diff`, against `main` at db44284, `--backend dawn-d3d12,vulkan`: no pixel differs (the
  largest difference is 0) in `--scenario lights`, `--scenario shadows`, the fog and `--with all` rows above, and
  `--instances 50000 --only "GPU-driven, multi-draw" --frames 5 --point-lights 40 --spot-lights 8 --shadowed-lights 4
  --shadowed-spot-lights 4`.

#### Step 3: up to 1,024 lights

`PbrRenderer.LightBudget` replaces the limit of 64: 256 lights by default, 1,024 at most. Measured on the RX 6900 XT
of step 2, `CPU path`, ms, D3D12 (whose timer steps by 0.066 ms) / Vulkan, two runs each, the first shown (the second is
within a timer step on D3D12 and 0.02 ms on Vulkan). **Dense** is every light on the `lights` scenario's field, **spread**
the field grown to keep its spacing:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario lights,lights-256,lights-1024 --only "CPU path" --backend dawn-d3d12,vulkan --size 1920x1080
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --scenario lights-1024 --light-field 4 --only "CPU path" --backend dawn-d3d12,vulkan --size 1920x1080
```

| Lights | `Main`, 1280x720 | 1920x1080 | 3840x2160 | `LightCull.Bin`, 1280x720 | 1920x1080 | 3840x2160 |
|---|---:|---:|---:|---:|---:|---:|
| 64 | 0.918 / 0.802 | 1.114 / 0.981 | 1.901 / 1.616 | 0.000 / 0.007 | 0.000 / 0.008 | 0.066 / 0.023 |
| 256 spread | 1.245 / 0.983 | 1.507 / 1.207 | 2.621 / 2.174 | 0.066 / 0.041 | 0.066 / 0.043 | 0.131 / 0.097 |
| 256 dense | 1.966 / 1.531 | 2.294 / 1.849 | 4.063 / 3.297 | 0.066 / 0.043 | 0.066 / 0.043 | 0.131 / 0.094 |
| 1,024 spread | 1.769 / 1.438 | 2.097 / 1.698 | 3.932 / 3.108 | 0.197 / 0.162 | 0.328 / 0.193 | 0.852 / 0.533 |
| 1,024 dense | 6.554 / 5.015 | 7.537 / 5.933 | 13.304 / 10.931 | 0.197 / 0.165 | 0.262 / 0.168 | 0.590 / 0.381 |

- **Shading is what lights cost**, by how many overlap a pixel: 1,024 at the scenario's spacing about double `Main`,
  crowded on its field they take about seven times as long. Binning stays under 1 ms, so a coarser first level
  (#553, point 6) was not built.
- **256 as the default holds**: 0.4 to 1.2 ms of `Main` more than 64 lights at 1920x1080 on D3D12.
- **At 64 lights nothing moves**, against `main` at b92c12a, interleaved, four runs a side: `Main` 0.918 at 1280x720 and
  1.901 at 3840x2160 on both sides on D3D12, 0.799-0.802 against 0.796-0.806 and 1.615-1.621 against 1.614-1.619 on
  Vulkan. `LightCull.Bin` is the same.
- **Probe GI** (`--with gi --warmup 60 --trace-geometry load`, 1280x720, the `lights` scenario's lights): `Gi.Trace` went from
  7.209-7.274 to 6.554-6.619 ms on D3D12, and is the same on Vulkan (2.454-2.485 against 2.462-2.474): the walk
  shades at the leaves it reaches instead of collecting a mask, and reads its nodes from a storage buffer. With 256 and 1,024
  lights it is 6.619 and 6.881 on D3D12, 2.500 and 2.582 on Vulkan.
- **Images**, `--out` then `--diff` against b92c12a on both backends: no pixel differs in `--scenario lights`, `--scenario
  shadows`, the fog and `--with all` rows of step 2, the GI row above, and 50,000 GPU-driven multi-draw instances with
  lights. The probes sum a hit's lights in another order now, which could move last bits; it moved none here.

### Shadow views beyond 384 (#583)

`ShadowFeature.ViewBudget` replaces the limit of 384 views: 384 by default, 4,096 at most, which is what an 8192 atlas
holds in 128-texel tiles. `--shadow-views` sets it and `--shadow-atlas` the atlas; with `--share-shadow-atlas true` the
scene's shadowed point lights are lowered together until they fit, so their count decides the views. Under the table,
`--passes true` prints each row's views, the frame's limit and the lights left without a shadow.

```sh
# 63, 127, 340 and 640 shadowed point lights beside the sun: 382, 766, 2,044 and 3,844 views
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --only "CPU path" --point-lights 127 --shadowed-lights 127 --share-shadow-atlas true --shadow-views 4096 --passes true --backend dawn-d3d12,vulkan
# the same with 340 and 640 lights and --shadow-atlas 8192; with --moving 500; with --shadow-redraw true; and --only "GPU-driven"
```

**The CPU's side alone, on an Apple M3 Max**: the scene above through `PbrRenderer.RenderFrame` on a backend that
records and draws nothing, so without a backend's encoding and without any GPU time (the session that made the
change had no GPU; its harness is in #620). Whole frame, ms, medians of three runs of 150 frames:

| Shadowed point lights | Views | Every local view kept | 500 instances moving | Every view drawn (`--shadow-redraw true`) |
| ---: | ---: | ---: | ---: | ---: |
| 0 | 4 | 4.52 (4.52-4.63) | 4.93 (4.82-4.96) | |
| 63 | 382 | 4.66 (4.63-4.74) | 10.66 (10.50-10.80) | 11.93 (11.91-12.55) |
| 127 | 766 | 4.78 (4.75-4.80) | 15.97 (14.76-16.16) | 19.05 (17.50-19.14) |
| 340 | 2,044 | 4.94 (4.94-5.02) | 30.09 (28.14-30.78) | 38.78 (35.22-38.90) |
| 640 | 3,844 | 5.18 (5.18-5.21) | 48.86 (48.52-49.83) | 64.30 (64.20-65.55) |

The machine was shared with other builds while these ran (2026-12-26, 04:13-04:17 UTC, load average 5.6-6.5 on 14
cores).

- **Kept views are nearly free**, 3,462 more of them 0.5 ms: the budget bounds the frames that draw their views.
- **A drawn view costs the CPU 15 to 19 microseconds here**, its casters' culling and recording. That is why
  the default stays at 384.
- **500 moving instances cost nearly what drawing every view does**, though a third of the views are drawn (118 of 382,
  1,127 of 3,844), on `main` as here. The figures fit what the code does, and it was not profiled: the first face a point
  light draws lists the casters near the light by testing every caster of the frame (#506 item 4), about 0.1 ms a light
  at 12,500 casters, and the moving instances reach a face of most lights. So the CPU's cost follows the lights that
  draw any face, times the casters.
- **At 382 views nothing moves**, against `main` at 9bf49c9, five alternating runs a side of 300 frames (03:47-03:50
  UTC, load 3.8-6.0), `main` / this change: 4.28 (4.20-4.55) / 4.27 (4.23-4.61) kept, 10.59 (10.03-11.46) / 10.20
  (10.07-10.64) with 500 instances moving, 12.19 (11.63-12.58) / 11.63 (11.50-12.20) with every view drawn, and 4.09
  (4.03-4.35) / 4.09 (4.02-4.33) without local lights. What a backend is handed is the same too: this scene's frame is
  79,309 commands with its 382 views kept, 98,257 with every view drawn and 693,926 GPU-driven, and each stream is
  bit for bit `main`'s, as is every buffer the frame uploads but the 464-byte frame block, which now carries the view
  count. Every program the engine compiles is byte for byte `main`'s.
- **GPU-driven**, the frame's views stop at 894 with 12,500 instances at three levels, where their visible lists fill
  one storage binding (340 lights asked for 2,044 views and 148 got their shadows), and each view records one
  indirect call a group: 229,582 for 382 views of 600 groups, 3.98 ms a frame against 0.60 with the sun alone, 7.47
  for 766 views and 8.92 for 892 (three runs each; 3.91 on `main` against 3.88 at 382 views, four alternating runs).

**On the RX 6900 XT**, native Windows, Dawn on D3D12 (the vendored library) / the Vulkan backend, at a92c683, the
commands above, one run each of 60 frames after 10 with the CPU 5-17% busy before it (the whole run is in
[#620](https://github.com/ParadiseEngine/ParadiseEngine/pull/620#issuecomment-8090108358)). No device error in any
row. CPU path, ms:

| Lights | Views | Drawn a frame | `Shadow.Atlas` | `Main` | `cpu.Compile` | Frame |
| ---: | ---: | --- | ---: | ---: | ---: | ---: |
| 127 | 766 | 4, the rest kept | 0.786 / 0.762 | 1.704 / 1.420 | 3.83 / 3.57 | 26.22 / 14.63 |
| 127 | 766 | 294 (`--moving 500`) | 1.573 / 1.486 | 1.704 / 1.442 | 21.66 / 21.14 | 48.34 / 33.12 |
| 127 | 766 | all (`--shadow-redraw true`) | 2.359 / 2.179 | 1.704 / 1.418 | 27.83 / 26.37 | 56.53 / 38.73 |
| 340 | 2,044 | 4, the rest kept | 0.786 / 0.762 | 3.867 / 3.240 | 4.21 / 5.05 | 30.09 / 20.95 |
| 340 | 2,044 | 771 (`--moving 500`) | 2.949 / 2.713 | 3.932 / 3.305 | 52.37 / 50.95 | 88.85 / 67.28 |
| 340 | 2,044 | all (`--shadow-redraw true`) | 5.046 / 4.539 | 3.867 / 3.268 | 66.29 / 67.47 | 110.53 / 86.09 |
| 640 | 3,844 | 4, the rest kept | 0.786 / 0.762 | 7.274 / 6.108 | 4.19 / 3.48 | 34.05 / 19.50 |
| 640 | 3,844 | 1,461 (`--moving 500`) | 5.046 / 4.567 | 7.406 / 6.255 | 96.69 / 98.46 | 146.26 / 122.50 |
| 640 | 3,844 | all (`--shadow-redraw true`) | 8.913 / 8.060 | 7.340 / 6.178 | 118.73 / 120.14 | 183.01 / 149.49 |

- **Kept views cost the GPU nothing**: `Shadow.Atlas` is the sun's 0.79 / 0.76 ms at every count. Drawing all 3,844
  takes it 8.9 / 8.1 ms. `Main` grows with the lights that shade, which grow with the views here.
- **At 382 views nothing moves on a GPU either**, `main` at fa3bb01 against a92c683, four alternating runs a side:
  `Shadow.Atlas` 0.786 / 0.760 and `Main` 1.049 / 0.89 on both sides, within a timer step on D3D12 and 0.01 ms on
  Vulkan, kept, moving and redrawn, and the images are `main`'s bit for bit.
- **GPU-driven wanted multi-draw** until #632 (below). 766 views are 460,366 indirect calls a frame: the Vulkan backend
  submits them in 48 ms (`Shadow.Atlas` 16.6 ms), and with multi-draw 20,682 calls in 2.7 ms (11.6 ms). Dawn on D3D12
  took 17 s a frame for 382 views without multi-draw, on `main` as here, and 0.1 to 0.4 s with it.
- **Dawn lost the device where one pass held too many multi-draw calls** (`Too many multiDrawIndexedIndirect calls to
  validate`): between 174,704 and 177,632 of them, on `main` as here. A pass's calls are bounded since #627 (below).
- **The records' dispatch** (above 4,194,240 records): `main` at 382 views and `--meshes 4000` (some 11,450 groups) is
  refused every frame on D3D12 (`Dispatch workgroup count X (68337) exceeds max compute workgroups per dimension`);
  a92c683 draws `364 views of at most 366`.

### The indirect calls of GPU-driven shadow views (#632, #627)

Dawn on D3D12 took seconds to submit many shadow views without multi-draw, and lost the device with it where one pass
held some 175,000 multi-draws. The commands, with 16, 33 or 63 lights for 100, 202 or 382 views, then #627's:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --only "GPU-driven" --point-lights 63 --shadowed-lights 63 --share-shadow-atlas true --passes true --backend dawn-d3d12 --frames 2 --warmup 1
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --meshes 4000 --only "GPU-driven, multi-draw" --point-lights 60 --shadowed-lights 60 --share-shadow-atlas true --passes true --backend dawn-d3d12 --frames 2 --warmup 1
```

On the RX 6900 XT, native Windows, 2026-12-30, `main` at 7fc55e5 against the change, four alternating runs a side on an
otherwise idle machine, medians with their ranges, ms (2 frames after 1; Vulkan 30 after 5; the sun alone and the CPU
path 120 after 30):

```
Dawn (D3D12) adapter: Dawn on D3D12, AMD Radeon RX 6900 XT, driver D3D12 driver version 32.0.21045.35002, Discrete, hardware
Vulkan adapter: Vulkan, AMD Radeon RX 6900 XT, driver AMD proprietary driver, 26.12.1 (AMD proprietary shader compiler), Discrete, hardware
```

| Backend, path | Views | `Submit`, `main` | `Submit`, change | `Shadow.Atlas`, `main` → change | Shadow calls, `main` → change |
|---|---:|---:|---:|---:|---:|
| Dawn (D3D12), GPU-driven | 100 | 1,580 (1,314-1,744) | 44 (33-59) | 26.7 → 9.8 | 60,100, joined to 400 |
| Dawn (D3D12), GPU-driven | 202 | 6,333 (4,379-6,941) | 66 (53-76) | 51.8 → 18.7 | 121,402, joined to 808 |
| Dawn (D3D12), GPU-driven | 382 | 26,662 (18,331-27,582) | 82 (62-103) | 95.9 → 33.8 | 229,582, joined to 1,528 |
| Dawn (D3D12), GPU-driven, multi-draw | 382 | 143 (100-180) | 27 (25-37) | 36.7 → 33.9 | 10,314 → 1,528 |
| Dawn (D3D12), GPU-driven, the sun alone | 4 | 8.62 (7.85-10.18) | 1.49 (1.03-1.62) | 1.90 → 0.79 | 2,404, joined to 16 |
| Dawn (D3D12), CPU path, the sun alone | 4 | 19.6 (11.6-22.2) | 17.0 (12.8-21.0) | 0.79 → 0.79 | 1,231 |
| Vulkan, GPU-driven | 382 | 28.4 (26.6-43.3) | 26.7 (21.0-43.9) | 8.54 → 8.54 | 229,582 |
| Vulkan, GPU-driven, multi-draw | 382 | 1.69 (1.49-2.55) | 0.68 (0.45-0.83) | 6.11 → 6.03 | 10,314 → 1,528 |
| Dawn (D3D12), #627's, multi-draw | 364, now 268 | device lost, 4 of 4 | 281 (226-317) | – → 769 | 177,632 → 16,348 |

The "joined" counts are the runs, which Dawn's source makes one `ExecuteIndirect` each; they were not counted in Dawn.

- **Where the time went.** The render thread's native stack, sampled every 5 ms through the 382-view command's four
  configurations: 92% of the samples were in `amdxc64.dll` under `ID3D12GraphicsCommandList::ExecuteIndirect`, 91% in
  one function of it, and 1.7% in Dawn's own code. At 100 views that function had 53%. So it is not Dawn's validation,
  as #632 supposed: the driver's time in a call grows with the calls before it. With multi-draw it does too: 174,704
  multi-draws (358 views, `main`'s order of the records, one run) took 10.5 s to submit.
- **#627's limit follows the device**, in Dawn's `IndirectDrawValidationEncoder.cpp` at the pinned v20261225.195847: a
  pass's multi-draws, each `maxDrawCount` records of 28 bytes aligned to 256, may not pass
  `maxStorageBufferBindingSize`, 128 MiB unless a device asks for more. 24 records are 768 bytes, so 174,762 fit.
- **#627's scene is slow still**, some 1.1 s a frame, 0.77 s of it the GPU reading 3 million records, nearly all empty.
  Without multi-draw it ended in an `OutOfMemoryException` on `main`, 4.2 million recorded draws; now it has 40 of its 364
  views and submits in 98 ms (one run of 3 frames).
- **The image is `main`'s**, no channel of any pixel different, in every row but #627's.

#### Multi-draw by default on Dawn

`WebGpuRendererOptions.AllowUnsafeApis` is on by default since #643's follow-up, so a renderer has multi-draw wherever Dawn
offers it. Without it against with it, on the RX 6900 XT and drivers above, native Windows, 2026-12-30, four runs,
alternating for the CPU path and in one process for the GPU-driven rows, medians in ms (WSL2 sessions were open on
the same machine; every run is within 12% of its median but the 382-view `Submit` with multi-draw, within 30%):

| Backend | Scene, 12,500 instances | `Submit` | Frame |
|---|---|---:|---:|
| Dawn (D3D12) | CPU path, the sun alone | 10.59 → 10.59 | 20.46 → 20.47 |
| Dawn (D3D12) | GPU-driven, the sun alone | 0.91 → 0.48 | 4.84 → 3.72 |
| Dawn (D3D12) | GPU-driven, 382 shadow views | 43.4 → 8.4 | 87.3 → 51.6 |
| Dawn (D3D12) | GPU-driven, `--meshes 4000`, 60 shadowed lights | 84.5 → 137.8 | 188 → 956 |
| Dawn (Vulkan) | CPU path, the sun alone | 10.21 → 9.54 | 20.14 → 19.52 |
| Dawn (Vulkan) | GPU-driven, the sun alone | 2.39 → 0.60 | 6.74 → 3.58 |
| Dawn (Vulkan) | GPU-driven, 382 shadow views | 109.3 → 6.1 | 155.0 → 19.9 |
| Dawn (Vulkan) | GPU-driven, `--meshes 4000`, 60 shadowed lights | 272.0 → 80.5 | 332 → 258 |

The scene of 4,000 meshes takes D3D12 longer because it draws more: 268 of the 364 shadow views it asks for instead of
40, over 3 million records the GPU reads. Vulkan draws all 364. The CPU path's images are the same with it and without.

### Levels by error and culling by size (#646)

12,500 instances of 200 meshes and 25,000 pieces of debris 5 to 20 cm across, 1280x720, with SSAO and motion vectors, so that
every pass that draws geometry runs. RX 6900 XT, native Windows, 2026-12-30, medians of four runs that alternate with the other
settings', forwards and backwards by turns; 40 frames after 60 on the CPU path and 100 after 400 GPU-driven. The machine was
otherwise idle (median load 5%).

`Dawn (D3D12) adapter: Dawn on D3D12, AMD Radeon RX 6900 XT, driver D3D12 driver version 32.0.21045.35002, Discrete, hardware`
`Vulkan adapter: Vulkan, AMD Radeon RX 6900 XT, driver AMD proprietary driver, 26.12.1 (AMD proprietary shader compiler), Discrete, hardware`

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --debris 25000 --with ssao,motion-vectors --backend dawn-d3d12,vulkan --passes true --only "GPU-driven, multi-draw" --frames 100 --warmup 400 --min-pixels 1
# --only "CPU path" --frames 40 --warmup 60; --min-pixels, --min-texels or --lod-error at 0.5, 1, 2 and 4
# local lights: --point-lights 16 --shadowed-lights 16 --spot-lights 8 --shadowed-spot-lights 8 --share-shadow-atlas true --shadow-redraw true
```

"Sun" is the sun alone, four cascades; "local" adds 16 point and 8 spot lights with shadows, 108 views in all, each drawn
every frame. GPU is the pass sum, but for the Vulkan backend's GPU frame where the table says so; Engine and Frame as in the other tables.
The pixels are those that differ by more than 8/255 from the reference, of 921,600; they are the same on both paths and,
within one or two in a hundred thousand, on both backends.

**The defaults cost nothing.** `main` against the change, five alternating runs: every median of Engine, Submit, Frame, pass sum and
`Shadow.CullGpu` lies inside the other side's range or within 2% of its median, on both paths, backends and scenes. No pixel differs in
any of 24 images, nor does a command of 32 frames.

**Camera, `--min-pixels`**, against nothing left out. 24,678 of the 37,501 instances are in the frustum:

| Pixels | Left out | Pixels changed | Sun, GPU-driven: GPU ms, D3D12 / Vulkan | Frame ms | Sun, CPU path: GPU ms | Engine ms | Local, GPU-driven: GPU ms | Local, CPU path: GPU ms | Engine ms |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 0 | 0 | | 4.39 / 4.12 | 7.63 / 6.06 | 4.36 / 4.04 | 23.3 / 20.3 | 14.55 / 6.16 | 4.75 / 4.38 | 40.0 / 37.2 |
| 0.5 | 5,568 | 0 | 4.26 / 3.95 | 7.63 / 5.84 | 4.19 / 3.87 | 22.9 / 21.4 | 14.42 / 6.02 | 4.59 / 4.21 | 39.2 / 37.9 |
| 1 | 12,863 | 0.001% | 4.00 / 3.71 | 7.42 / 5.57 | 4.00 / 3.66 | 21.7 / 19.8 | 14.16 / 5.80 | 4.36 / 3.99 | 38.2 / 37.0 |
| 2 | 15,612 | 0.004% | 3.93 / 3.63 | 7.07 / 5.49 | 3.87 / 3.57 | 21.1 / 19.3 | 14.09 / 5.72 | 4.26 / 3.91 | 37.8 / 36.0 |
| 4 | 16,312 | 0.022% | 3.93 / 3.62 | 7.11 / 5.47 | 3.87 / 3.56 | 21.0 / 19.0 | 14.16 / 5.68 | 4.26 / 3.89 | 37.0 / 36.1 |

- **At 1 pixel half of what the camera draws goes, and with it 0.35 to 0.4 ms of 4,** for about ten pixels. The rest of the way to
  4 pixels saves 0.1 ms more and changes twenty times as many.
- Measuring 37,501 objects costs the CPU path about a millisecond, which drawing fewer pays back from 1 pixel up.

**Shadow views, `--min-texels`**, against nothing left out:

| Texels | Left out: cascades / local | Pixels changed | Sun, GPU-driven: GPU ms, D3D12 / Vulkan | Sun, CPU path: GPU ms | Engine ms | Local, GPU-driven: GPU ms, D3D12 / Vulkan's GPU frame | `Shadow.CullGpu` ms | Local, CPU path: GPU ms | Engine ms |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 0 | 0 / 0 | | 4.39 / 4.11 | 4.33 / 4.04 | 23.3 / 20.5 | 14.58 / 6.21 | 0.52 / 0.51 | 4.72 / 4.37 | 39.9 / 37.0 |
| 0.5 | 1,067 / 0 | 0 | 4.39 / 4.11 | 4.33 / 4.03 | 24.2 / 21.8 | 14.71 / 6.45 | 0.66 / 0.76 | 4.72 / 4.37 | 40.6 / 38.6 |
| 1 | 5,378 / 25 | 0 | 4.36 / 4.08 | 4.26 / 4.00 | 24.1 / 21.4 | 14.71 / 6.48 | 0.72 / 0.82 | 4.72 / 4.33 | 40.4 / 38.0 |
| 2 | 10,189 / 210 | 0 | 4.33 / 4.04 | 4.26 / 3.96 | 23.9 / 21.2 | 14.64 / 6.49 | 0.72 / 0.85 | 4.65 / 4.30 | 40.4 / 37.7 |
| 4 | 11,301 / 542 | 0 | 4.33 / 4.04 | 4.26 / 3.96 | 23.3 / 21.0 | 14.68 / 6.44 | 0.69 / 0.81 | 4.65 / 4.29 | 40.2 / 38.1 |

- **It saves 0.05 to 0.09 ms of the atlas and is not worth it here.** On the CPU path deciding costs more than the draws it saves,
  since the debris is one instanced call a view either way; GPU-driven with 108 views its cull costs 0.2 to 0.3 ms.
- No pixel changes with this sun. With `--sun-elevation 15` and `30`, where small casters throw long shadows, none does up to 1 texel, and
  at 2 and 4 fewer than one in a hundred thousand.

**Levels, `--lod-error`.** The same three tessellations a mesh, chosen by the error the tool measures of each, against level 0
everywhere (`--lod-error 0`):

| Levels | Pixels changed | PSNR, dB | Sun, GPU-driven: GPU ms, D3D12 / Vulkan | Frame ms | Sun, CPU path: GPU ms | Local, GPU-driven: GPU ms | Local, CPU path: GPU ms |
|---|---:|---:|---:|---:|---:|---:|---:|
| Level 0 everywhere | | | 10.29 / 9.86 | 14.02 / 12.72 | 10.06 / 9.67 | 20.58 / 11.86 | 10.68 / 10.21 |
| Authored screen sizes | 0.47% | 34.9 | 4.39 / 4.12 | 7.53 / 5.96 | 4.36 / 4.04 | 14.61 / 6.17 | 4.78 / 4.38 |
| Error, 0.5 px | 0.33% | 36.3 | 5.05 / 4.75 | 8.25 / 6.76 | 4.98 / 4.63 | 15.27 / 6.81 | 5.37 / 4.96 |
| Error, 1 px | 0.99% | 31.8 | 3.47 / 3.23 | 6.64 / 5.06 | 3.41 / 3.18 | 13.70 / 5.30 | 3.74 / 3.48 |
| Error, 2 px | 2.21% | 27.9 | 2.62 / 2.35 | 5.79 / 4.15 | 2.69 / 2.48 | 12.71 / 4.42 | 2.95 / 2.72 |
| Error, 4 px | 4.02% | 25.0 | 2.29 / 2.06 | 5.31 / 3.87 | 2.49 / 2.34 | 12.42 / 4.09 | 2.75 / 2.55 |

- The authored sizes of this scene lie between half a pixel and one. The error bounds how far
  surfaces move, not how they shade, and most of the pixels that change here look like shading: coarser levels interpolate fewer normals. That
  was not measured apart.

**More levels, fewer shadow views.** Every level adds groups to each shadow view's records and lists, so a scene of thousands of
meshes gets fewer views; [the table](../Paradise.Rendering.Pbr/SHADOWS.md#the-draws-of-gpu-driven-casters-632-627) is from
`--meshes 4000 --levels 1`, `3` and `6` with `--point-lights 63 --shadowed-lights 63 --share-shadow-atlas true`.

### The diffuse loses what the reflection takes (#593)

What the term costs the `Main` pass: the base program and the layered ones, with one sun and with 48 point lights.
Before is 9bf49c9 and after is #593 as merged, in alternating runs that swap who goes first, on the RX 6900 XT under
WSL2 on 2026-12-26 while two other sessions built on the machine (the load is its one-minute average):

```
Vulkan adapter: Vulkan, Microsoft Direct3D12 (AMD Radeon RX 6900 XT), driver Dozen, Mesa 27.0.0-devel (git-ccce802877), Discrete, hardware
Dawn (Vulkan) adapter: Dawn on Vulkan, Microsoft Direct3D12 (AMD Radeon RX 6900 XT), driver Dozen: Mesa 27.0.0-devel (git-ccce802877) 26.99.99, Discrete, hardware
```

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --only "CPU path" --frames 60 --warmup 20 --passes true --backend vulkan,dawn-vulkan --size 1920x1080
# the same with --point-lights 48, and each with --with layered-materials, coated-materials and sheen-materials
# at 4K: --size 3840x2160 --frames 120 --series Main
```

At 1080p, `Main` in ms, the median of five runs a side with their range. Dawn's timer steps by 0.066 ms, so its
medians move a step at a time. The stock rows were taken from 03:53 to 04:03 UTC (load 2.6 to 16.2) and the others
from 10:51 to 11:30 (load 0.8 to 4.9), when something else was using the GPU: their ranges are wider on both sides.

| Every material | Lights | Vulkan, before | Vulkan, after | Dawn, before | Dawn, after |
|---|---|---:|---:|---:|---:|
| stock | one sun | 1.170 [1.168–1.173] | 1.170 [1.170–1.181] | 1.704 [1.704–1.704] | 1.704 [1.704–1.769] |
| stock | 48 point lights | 1.365 [1.362–1.369] | 1.358 [1.357–1.363] | 2.163 [2.163–2.163] | 2.228 [2.228–2.228] |
| specular and IOR | one sun | 1.209 [1.207–1.230] | 1.230 [1.206–1.234] | 1.769 [1.769–2.032] | 1.835 [1.769–2.097] |
| specular and IOR | 48 point lights | 1.405 [1.401–1.408] | 1.408 [1.407–1.433] | 2.294 [2.294–2.294] | 2.294 [2.294–2.490] |
| clear coat | one sun | 1.242 [1.241–1.242] | 1.245 [1.244–1.263] | 1.835 [1.835–2.097] | 1.901 [1.835–2.097] |
| clear coat | 48 point lights | 1.451 [1.450–1.453] | 1.454 [1.452–1.456] | 2.425 [2.359–2.621] | 2.359 [2.359–2.687] |
| sheen | one sun | 1.324 [1.323–1.325] | 1.322 [1.321–1.324] | 2.163 [1.901–2.228] | 2.163 [1.966–2.228] |
| sheen | 48 point lights | 1.582 [1.573–1.600] | 1.578 [1.573–1.591] | 2.556 [2.490–2.687] | 2.556 [2.490–2.556] |

At 4K, each figure is the mean of a run's 120 frames from `--series Main` with the twelve highest and the twelve lowest
left out, which resolves what a median of stepped values cannot: a frame on Dawn reads one of two neighbouring steps.
The stock rows are two runs a side (07:36 to 07:45 UTC, load 6.6 to 9.2) and the others five (10:31 to 10:51, load 0.9
to 4.1), each with the runs' median and range:

| Every material | Lights | Vulkan, before | Vulkan, after | | Dawn, before | Dawn, after | |
|---|---|---:|---:|---:|---:|---:|---:|
| stock | one sun | 1.875 [1.873–1.877] | 1.879 [1.877–1.881] | +0.2% | 3.052 [3.043–3.062] | 3.167 [3.159–3.174] | +3.8% |
| stock | 48 point lights | 2.342 [2.341–2.342] | 2.338 [2.337–2.339] | −0.1% | 4.036 [4.012–4.060] | 4.165 [4.153–4.178] | +3.2% |
| specular and IOR | 48 point lights | 2.461 [2.458–2.476] | 2.473 [2.470–2.511] | +0.5% | 4.304 [4.286–4.309] | 4.298 [4.286–4.318] | −0.1% |
| sheen | 48 point lights | 2.912 [2.903–2.932] | 2.917 [2.913–2.952] | +0.2% | 4.803 [4.796–5.047] | 4.831 [4.805–5.095] | +0.6% |

- **The Vulkan backend pays nothing**: no row moved by more than 0.5% at 4K. At 1080p the rows moved by −0.5% to
  +0.2%, but for specular and IOR with one sun (+1.7%), whose runs were disturbed: the two sides' ranges are the same.
- **Dawn's base program pays 3–4%**, with one sun as with 48 lights, so it is a cost a fragment and not a cost a
  light. The layered programs, which do the same arithmetic and more, stay within 0.6%.
- **It is a step, not a slope.** The stock row at 4K with 48 lights, on Dawn, with the term written otherwise (one or
  two pairs of runs each; the Vulkan backend's change beside it):

  | The term | Dawn | Vulkan |
  |---|---:|---:|
  | as merged, in an earlier pair of runs | +4.0% | −0.1% |
  | the ambient's loss written into the branches that add the reflection | +4.4% | −0.2% |
  | one reciprocal shared with the energy compensation | +4.7% | −0.2% |
  | the albedo baked into the DFG table's unused blue channel | +2.7% | +0.4% |
  | without the energy compensation, which is no longer exact | +2.8% | +0.5% |
  | with the compensation's green channel, exact only at `metallic` 0 | +3.5% | +1.1% |
  | the lights take the whole albedo, whatever their specular amount | +4.2% | +0.6% |
  | the lights subtract a loss worked out before the loop | +5.5% | +0.5% |
  | the ambient's term alone, the lights as they were | +5.3% | −0.4% |
  | the lights' term alone, the ambient as it was | +4.7% | +0.5% |
  | the ambient worked out ahead of the light loop | +9.9% | +1.7% |

  Half the term costs as much as all of it, and a table read costs as much as the arithmetic. What cost nothing on
  Dawn was a constant in the albedo's place, or an expression of values the code after the loop already had
  (`0.04 · scale + bias`) in the ambient alone. Summing a light's lobes before its shadow lookups in the base program,
  as the layered ones do, gained nothing on Dawn and cost the Vulkan backend 0.8%. So the base program on Dawn sits
  at an edge that any new value in it crosses, as the layered materials' work found when refactoring alone cost it up
  to 5% ([layered materials](../../../docs/development/rendering.md#layered-materials)). Native D3D12 compiles other code
  and has to be measured by itself.
- **The images** change little in this tool's scenes, which are overexposed: frames saved with `--out` before and after
  and compared with `--diff` (Vulkan backend, 1280x720):

  | Scene | Pixels > 2/255 | > 8/255 | > 32/255 | Max |
  |---|---:|---:|---:|---:|
  | `--instances 12500 --only "CPU path"` | 21,804 (2.37%) | 0 | 0 | 7 |
  | the same `--with all --point-lights 48` | 56,148 (6.09%) | 489 (0.05%) | 0 | 16 |
  | `--scenario lights` | 27,757 (3.01%) | 0 | 0 | 7 |
  | `--scenario transparency` | 42,510 (4.61%) | 1,647 (0.18%) | 0 | 16 |
  | `--scenario skinning` | 189,746 (20.59%) | 0 | 0 | 5 |

### Decals and fog volumes in the froxels: what the sets hold (#621)

Before #621 a fragment walked every decal of the frame, 32 at most, and every fog sample every volume, 16 at most.
Now light culling bins both in its grid, and a reader walks its set. `--volume-grid` counts what the sets hold of
`--decals`' and `--fog-volumes`' boxes, binned on the CPU by the reference the shader is tested against
(`LightGridOccupancy.MeasureDecals` and `MeasureFogVolumes`). It draws nothing and needs no GPU, and its figures
follow the scene and the frame size alone, so every machine prints these.

```sh
dotnet run -c Release -f net11.0 --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --volume-grid
```

At 1920x1080 (65,280 froxels, 2,040 tiles; at 1280x720 and 3840x2160 the tests and the records follow the sets, and
the rest differs little):

| Sets | Count | Tests, M | Occupied | Mean | p95 | Largest | Records, MB | Lists at most, MB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| decals, a froxel | 32 | 2.1 | 1.5% | 1.1 | 2 | 2 | 1.00 | 0.00 |
| decals, a froxel | 256 | 16.7 | 2.5% | 3.9 | 9 | 15 | 1.00 | 0.01 |
| decals, a froxel | 1,024 | 66.8 | 2.5% | 17.0 | 36 | 60 | 1.00 | 0.05 |
| fog volumes, a froxel (the froxel integration) | 16 | 1.0 | 1.2% | 1.0 | 1 | 1 | 1.00 | 0.00 |
| fog volumes, a froxel | 256 | 16.7 | 3.6% | 6.6 | 12 | 20 | 1.00 | 0.03 |
| fog volumes, a froxel | 1,024 | 66.8 | 3.7% | 24.7 | 54 | 87 | 1.00 | 0.11 |
| fog volumes, a screen tile (the march) | 16 | 0.0 | 21.0% | 1.0 | 1 | 2 | 0.03 | 0.00 |
| fog volumes, a screen tile | 256 | 0.5 | 47.3% | 8.1 | 17 | 23 | 0.03 | 0.01 |
| fog volumes, a screen tile | 1,024 | 2.1 | 47.8% | 31.7 | 71 | 100 | 0.03 | 0.06 |

- **Tests**: box tests a frame when every set tests every box, as `lightCull.slang` does.
- **Occupied**: sets that name any box. **Mean**, **p95** and **Largest**: how many an occupied set names, which is what
  a fragment, a fog cell or a marched pixel there walks.
- **Records**: four words a set, held only in a frame that has the kind. **Lists at most**: 16 bits a set and member,
  were every slot past the masks; a frame of up to 64 of a kind lists nothing.

What they say:

- **At the old limits a reader walks one or two where it walked all**: a fragment in the `decals` scenario lies in a
  froxel no decal reaches (98.5% of them) or one that names 1.1 on average, where it walked 32; a fog cell tests 1
  volume or none where it tested 16.
- **More fill a set in proportion, on the same field**: 1,024 decals put 17 in the mean occupied froxel and 60 in the
  largest. That is the scenario's layout, where they overlap their neighbours; decals spread further would not.
- **A marched tile sees more than a froxel holds**, since it sees every depth: 32 volumes in the mean occupied tile at
  1,024, 71 at the 95th percentile. The march keeps the clipped intervals of a tile's first 16 volumes and clips the
  rest again at every step, so that is where many volumes cost a marched frame.

Not measured here: any GPU time. This was written in a session without a GPU. What the native run has to measure is
listed with its commands in #622: `Main`, `LightCull.Bin` and the fog passes of the `decals` and `fog-volumes`
scenarios before and after, the larger scenarios after, and the `lights` scenario, whose scene program holds
`applyDecals` too.

### Opaque draws ordered by program (#613)

The CPU path draws opaque instances in the order the scene lists them, and binds a pipeline wherever two
neighbours differ in program, unless `PbrInstancing.OrderByProgram` orders them. It is on by default since these
measurements, which were made with it off: then `--with order-by-program` turned it on, and now `--with
submission-order` turns it off. `PackAndRegroup` orders its groups always now, so its rows without ordering are
history. It sorts the
opaque draws by pipeline and changes nothing else; `--with sorted-instances` builds the same scene with its
instances already in that order; `--report true` counts the pipelines each pass binds.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --only "CPU path" --backend vulkan,dawn --size 1920x1080 --frames 60 --warmup 20 --passes true --report true --with mixed-materials
# the other orders: add --with submission-order, or --with regroup
# one kind of material: leave out mixed-materials. Already in order: --with mixed-materials --with sorted-instances
```

**On native drivers** (RX 6900 XT, native Windows, Dawn on D3D12 with driver 32.0.21045.29003 and the Vulkan backend with
26.11.2, 26 December 2026, nine alternating rounds of the same scene, medians with ranges;
[the run](https://github.com/ParadiseEngine/ParadiseEngine/pull/617#issuecomment-8093800053)) a pipeline bind costs 0.93 µs
on D3D12 and 0.84 µs on Vulkan, and ordering is what saves them:

| Scene and order | Pipelines bound in `Main` | D3D12 `Main`, ms | Vulkan `Main`, ms | D3D12 Frame, ms | Vulkan Frame, ms |
|---|---:|---:|---:|---:|---:|
| `mixed-materials`, submission order | 6,294 | 6.816 (6.816–7.078) | 6.100 (6.074–6.167) | 38.21 (34.61–110.68) | 26.19 (21.43–73.16) |
| **ordered by program** | 186 | 1.114 (1.049–1.114) | 0.970 (0.957–0.986) | 29.51 (26.35–47.22) | 16.99 (13.59–49.45) |
| `PackAndRegroup`, groups as they first appear | 449 | 1.245 (1.245–1.245) | 1.092 (1.087–1.121) | 15.75 (14.72–33.39) | 11.98 (10.34–70.88) |
| **`PackAndRegroup`, groups ordered** | 128 | 1.114 (1.114–1.114) | 1.028 (1.022–1.054) | 15.66 (14.44–32.78) | 11.34 (10.18–69.34) |
| one kind of material, submission order | 53 | 0.918 (0.918–0.918) | 0.883 (0.878–0.895) | 27.19 (23.74–38.87) | 12.81 (11.77–69.92) |
| one kind of material, ordered | 53 | 0.918 (0.918–1.180) | 0.885 (0.878–0.894) | 27.41 (25.10–88.80) | 14.67 (12.00–68.60) |

`Setup` grows by 0.5 to 0.7 ms on the shuffled scene, and by a few tenths of a millisecond at most where nothing moves. The
machine was busy in some rounds, which the CPU columns' ranges show and the GPU's do not. No pixel differs with ordering on
or off. That is why it is the default.

**Measured through Mesa's Dozen**, on 26 December 2026, 03:06 to 04:16 UTC: WSL2 on an i5-12400, the Vulkan backend
on `Microsoft Direct3D12 (AMD Radeon RX 6900 XT), driver Dozen, Mesa 27.0.0-devel` and Dawn on Vulkan over the same.
12,500 instances, one sun, the "CPU path" row, one process a run, the configurations in
alternating order; medians of five runs with their ranges, three for the `PackAndRegroup` rows. `main` is 9bf49c9.
Two other sessions were building on the machine (1-minute load 2 to 16 at the start of the runs, once far higher): the
GPU pass times did not move with it, the CPU columns did. Dawn's timer steps by 0.066 ms.

`mixed-materials`, four programs shuffled:

| Order | Draws in `Main` | Pipelines bound in `Main` | Vulkan `Main`, ms | Dawn `Main`, ms |
|---|---:|---:|---:|---:|
| Submission order, `main` | 8,248 | 9,382 (2,550 for no draw) | 7.833 (7.810–7.846) | 5.702 (5.702–5.767) |
| Submission order | 8,248 | 6,294 | 7.846 (7.828–7.870) | 5.767 (5.702–5.767) |
| Ordered by program | 8,179 | 186 | 1.411 (1.409–1.416) | 2.032 (2.032–2.097) |
| `PackAndRegroup`, `main` | 540 | 819 (317 for no draw) | 1.555 (1.550–1.560) | 2.294 (2.294–2.294) |
| `PackAndRegroup` | 540 | 449 | 1.547 (1.539–1.559) | 2.294 (2.294–2.294) |
| `PackAndRegroup`, groups ordered by program | 540 | 128 | 1.359 (1.359–1.364) | 2.032 (2.032–2.032) |

| | Vulkan Submit, ms | Vulkan Frame, ms | Dawn Submit, ms | Dawn Frame, ms |
|---|---:|---:|---:|---:|
| Submission order, `main` | 16.91 (16.41–17.46) | 35.70 (34.55–36.54) | 38.37 (36.10–39.79) | 56.63 (54.54–57.58) |
| Ordered by program | 12.66 (11.65–14.15) | 26.53 (23.89–28.51) | 32.49 (29.30–35.97) | 48.21 (43.51–52.23) |

One kind of material, and the mixed scene with its instances already in order, where ordering can only cost:

| Scene | Order | Pipelines bound in `Main` | Vulkan `Main`, ms | Dawn `Main`, ms |
|---|---|---:|---:|---:|
| One kind | submission, `main` | | 1.170 (1.164–1.178) | 1.704 (1.704–1.704) |
| | submission | 53 | 1.170 (1.166–1.179) | 1.704 (1.704–1.704) |
| | ordered by program | 53 | 1.171 (1.167–1.176) | 1.704 (1.704–1.704) |
| | `PackAndRegroup` | 122 | 1.178 (1.173–1.178) | 1.704 (1.704–1.704) |
| | `PackAndRegroup`, groups ordered | 122 | 1.175 (1.172–1.182) | 1.704 (1.704–1.704) |
| Mixed, in order | submission | 186 | 1.419 (1.412–1.425) | 2.097 (2.032–2.097) |
| | ordered by program | 186 | 1.420 (1.413–1.427) | 2.032 (2.032–2.097) |
| | `PackAndRegroup` | 128 | 1.367 (1.365–1.367) | 2.032 (2.032–2.032) |
| | `PackAndRegroup`, groups ordered | 128 | 1.370 (1.370–1.373) | 2.032 (2.032–2.032) |

- **The pipeline changes are the cost, not the draw count**: 8,179 draws in order are faster than 540 regrouped, and
  the mixed scene submitted in order draws as fast with the option off as the shuffled one with it on.
- **`Main.DepthPrime` does not move** (Vulkan 0.822 and 0.818 ms, Dawn 0.655), though it binds 183 pipelines for 53:
  its binds alternate between the single and the instanced depth pipeline. Ordering brings more equal neighbours
  together (92 instanced calls for 26), which is also why the draws fall from 8,248 to 8,179.
- **What it costs on the CPU.** `Setup`, which holds draw preparation: shuffled, 1.92 to 2.64 ms on Vulkan and 1.64 to
  2.23 on Dawn; one kind, 1.79 to 1.81 and 1.57 to 1.58; in order, 2.08 to 2.25 and 1.82 to 2.01. With a stopwatch around
  the call (Vulkan, medians over 60 frames of two processes each): the sort takes 0.32 to 0.41 ms for the 12,500
  shuffled draws and 0.08 to 0.17 ms where nothing moves; after it, staging the uniforms reads the objects out of
  order, and preparation as a whole goes from 0.30–0.36 to 0.81–0.92 ms.
- **A culled draw no longer binds its pipeline** (`main` bound 2,550 for no draw). On the plain CPU path that changes
  no time; with CPU-path occlusion Vulkan's `Main` went from 8.381 (8.367–8.391) to 7.827 (7.824–7.876) ms, and Dawn's
  stayed at 5.767.
- **Images.** `--out` with and without ordering, compared byte for byte: no pixel differs, on either
  backend, with or without occlusion, in `--with mixed-materials` alone, with `regroup`, and with `--with all
  --point-lights 48 --trace-geometry load`. An order can only decide a pixel where two opaque surfaces meet at equal
  depth, and this scene has none.
- **Under Dozen, `Submit` on the "CPU path, occlusion" row grows by about 1 ms for every instanced batch that
  occlusion culls**, on both backends and on `main`: 58 ms in submission order (26 batches), 124 ms ordered by program
  (92), 529 ms with `regroup` on `main` (469). The mixed scene submitted in order pays the same 137 ms with the
  option off, so it follows the batches and not the option. The native tables in this file show nothing like it.

### Depth of field: samples by radius

The pass gathered 64 samples a pixel whatever its maximum radius; now it takes 8 a pixel of radius, as 8, 16, 32 or 64
([post processing](../Paradise.Rendering.Pbr/POST_PROCESSING.md#lenses-motion-and-color-lookup)). `--dof` turns it on, focused so that
nearly all of the field is blurred by the whole radius; `--highlights` scatters small bright spheres, which show too few samples first.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --backend vulkan,dawn-d3d12 --only "CPU path, occlusion" --instances 12500 --size 1920x1080 --frames 60 --warmup 20 --passes true --dof 1
# the same with --dof 4, 16 and 64, with --dof-lens normal, and at --size 3840x2160
# the errors: --dof 1 --highlights 600 --out before, the same after, and --diff before after
```

**The error that chose the curve.** Share of the pixels of a 1920x1080 frame with 600 highlights that differ by more than 2 and by more than
8 of 255 from a disk of 1,024 samples (Vulkan backend, AMD Radeon RX 6900 XT, 1 January 2027). The counts other than 64 came from a build that took any; it
also lifted the 32-pixel limit for the last row. In bold what the pass takes now:

| Maximum radius | 8 samples | 16 | 32 | 64 |
|---:|---:|---:|---:|---:|
| 1 px | **2.9%, 0.3%** | 1.4%, 0.0% | 0.5%, 0.0% | 0.0%, 0.0% |
| 2 px | 6.4%, 1.1% | **3.1%, 0.3%** | 1.4%, 0.1% | 0.3%, 0.0% |
| 4 px | 13.3%, 3.6% | 7.9%, 1.5% | **3.6%, 0.5%** | 1.0%, 0.2% |
| 8 px | 23.9%, 8.9% | 16.7%, 4.4% | 9.6%, 2.3% | **4.3%, 1.0%** |
| 16 px | 36.1%, 17.2% | 29.1%, 10.4% | 20.3%, 6.2% | **12.0%, 4.0%** |
| 32 px | 48.3%, 28.0% | 42.5%, 19.4% | 33.8%, 13.0% | **24.4%, 9.5%** |
| 64 px, past the limit | 52.8%, 37.4% | 49.6%, 29.2% | 43.7%, 23.0% | 36.3%, 18.4% |

- **No radius is sampled worse than 8 pixels always was.** Down the bold cells the error falls with the radius from what 64 samples
  give at 8 pixels. Above that 64 samples are already too few for small highlights, which is why no count was lowered there.
- **Against the 64 samples before**, 2.6% of the pixels differ by more than 2 of 255 at 1 pixel, 2.7% at 2 and 3.3% at 4, and 0.3%, 0.3%
  and 0.5% by more than 8. Above 4 pixels none differs at all, on either backend.

**What it costs.** ms of GPU time, `main` at 4be6bb2 against this change, medians of four alternating runs with their ranges, 1 January 2027. Adapters: Dawn on D3D12,
AMD Radeon RX 6900 XT, driver 32.0.21045.35002; Vulkan, AMD Radeon RX 6900 XT, driver 26.12.1. D3D12's times come in steps of about 0.066 ms.
WSL2 on the same machine was not stopped.

| Maximum radius | Size | Backend | `Post.DepthOfField` before | after | Pass sum before | after | |
|---|---|---|---:|---:|---:|---:|---:|
| 1 px | 1920x1080 | Dawn (D3D12) | 0.79 (0.72–0.79) | 0.13 (0.13–0.13) | 4.65 (4.59–4.65) | 4.00 (4.00–4.06) | −14% |
| 1 px | 1920x1080 | Vulkan | 0.79 (0.78–0.79) | 0.10 (0.10–0.10) | 4.61 (4.57–4.61) | 3.91 (3.89–3.91) | −15% |
| 1 px | 3840x2160 | Dawn (D3D12) | 3.02 (3.02–3.02) | 0.39 (0.39–0.46) | 8.39 (8.39–8.39) | 5.83 (5.83–5.83) | −31% |
| 1 px | 3840x2160 | Vulkan | 2.67 (2.66–2.67) | 0.51 (0.51–0.51) | 7.94 (7.92–7.95) | 5.87 (5.86–5.89) | −26% |
| 4 px | 1920x1080 | Dawn (D3D12) | 0.79 (0.72–0.79) | 0.39 (0.39–0.39) | 4.65 (4.65–4.65) | 4.33 (4.33–4.33) | −7% |
| 4 px | 1920x1080 | Vulkan | 0.87 (0.86–0.87) | 0.45 (0.44–0.45) | 4.69 (4.67–4.69) | 4.26 (4.24–4.27) | −9% |
| 4 px | 3840x2160 | Dawn (D3D12) | 3.02 (3.02–3.02) | 1.57 (1.57–1.57) | 8.45 (8.39–8.45) | 6.95 (6.95–6.95) | −18% |
| 4 px | 3840x2160 | Vulkan | 3.24 (3.23–3.25) | 1.69 (1.69–1.70) | 8.52 (8.51–8.53) | 6.96 (6.95–6.96) | −18% |
| 16 px | 1920x1080 | Dawn (D3D12) | 0.79 (0.72–0.79) | 0.79 (0.79–0.85) | 4.69 (4.65–4.72) | 4.72 (4.65–4.72) | +1% |
| 16 px | 1920x1080 | Vulkan | 0.89 (0.89–0.89) | 0.86 (0.86–0.86) | 4.71 (4.69–4.72) | 4.68 (4.66–4.68) | −1% |
| 16 px | 3840x2160 | Dawn (D3D12) | 3.47 (3.47–3.47) | 3.41 (3.41–3.41) | 8.91 (8.91–8.91) | 8.85 (8.85–8.85) | −1% |
| 16 px | 3840x2160 | Vulkan | 3.45 (3.45–3.45) | 3.37 (3.37–3.37) | 8.74 (8.73–8.74) | 8.66 (8.65–8.66) | −1% |
| 64 px (the renderer takes 32) | 1920x1080 | Dawn (D3D12) | 0.92 (0.92–0.92) | 0.85 (0.85–0.92) | 4.81 (4.78–4.85) | 4.78 (4.78–4.85) | −1% |
| 64 px (the renderer takes 32) | 1920x1080 | Vulkan | 0.88 (0.88–0.88) | 0.81 (0.81–0.81) | 4.70 (4.67–4.70) | 4.63 (4.61–4.63) | −1% |
| 64 px (the renderer takes 32) | 3840x2160 | Dawn (D3D12) | 3.80 (3.80–3.80) | 3.67 (3.67–3.67) | 9.18 (9.18–9.18) | 9.04 (9.04–9.04) | −2% |
| 64 px (the renderer takes 32) | 3840x2160 | Vulkan | 3.30 (3.30–3.30) | 3.16 (3.16–3.16) | 8.59 (8.58–8.59) | 8.44 (8.44–8.46) | −2% |
| 16 px, `--dof-lens normal` | 1920x1080 | Dawn (D3D12) | 0.75 (0.72–0.79) | 0.72 (0.72–0.72) | 4.69 (4.65–4.72) | 4.65 (4.65–4.65) | −1% |
| 16 px, `--dof-lens normal` | 1920x1080 | Vulkan | 0.89 (0.89–0.90) | 0.56 (0.56–0.56) | 4.71 (4.69–4.71) | 4.37 (4.36–4.37) | −7% |
| 16 px, `--dof-lens normal` | 3840x2160 | Dawn (D3D12) | 3.47 (3.47–3.54) | 2.88 (2.88–2.88) | 8.91 (8.91–8.91) | 8.29 (8.26–8.32) | −7% |
| 16 px, `--dof-lens normal` | 3840x2160 | Vulkan | 3.46 (3.45–3.46) | 2.27 (2.27–2.27) | 8.74 (8.73–8.76) | 7.54 (7.53–7.54) | −14% |

- **A constant count, not a uniform.** At the same count a loop bound read at run time took 12 to 16% longer on D3D12 at radii of 1 to 16 pixels (3.74 against 3.25 ms at 64 samples, 1.90
  against 1.64 at 32, 0.52 against 0.46 at 8, 3840x2160) and 2% at 32 pixels, and at most 4% longer on the Vulkan backend. So each count has a fragment entry of its own.
- **Not reading the color of a sample of no weight** is the early-out the 64 samples have. It changes no pixel. It saves the
  most where the frame is in focus (the last rows), up to 8% of the pass where all is blurred at 16 and 32 pixels, and costs D3D12 9% where all is blurred at 8 pixels (3.28 against 3.02 ms at
  3840x2160). At 8 to 32 samples the branch mostly cost more than it saved, so they do without.
- **Not built:** skipping the whole disk where nothing near a pixel is out of focus. A near blur spreads over the sharp pixels around
  it, so only the nearest depth within the radius can tell, and that takes a pass of its own.

### Render scale (#654)

`--render-scale` draws the scene at a fraction of `--size`, and `--upscaling` says how it gets back up to it ([render scale](../Paradise.Rendering.Pbr/RENDER_SCALE.md)).

#### The temporal upscaler

```bash
# one sun; native scale is --render-scale 1, with and without --with taa
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --backend dawn-d3d12,vulkan --only "GPU-driven, occlusion, multi-draw" --instances 12500 --size 3840x2160 --frames 60 --warmup 60 --passes true --render-scale quality --upscaling temporal
# everything: add --with ssao,soft-shadows,contact-shadows,bloom,gi,ssr,rtao,fog --point-lights 40 --transparent 200 --dof 8 --gi-probes-per-frame 256
```

AMD Radeon RX 6900 XT, native Windows, in ms: medians of four runs, in an order that turned each round. D3D12's column is the sum of its passes, Vulkan's the GPU frame. "Own" is
`Taa.Resolve`, `Upscaling.Stretch`, or `Upscaling.Prepare` and `Upscaling.Resolve` together. Dawn's timer steps by 0.066 ms. "Everything" here leaves out motion vectors where nothing asks for them, which `--with all` does not.

| Scene | Output | Frame | D3D12 | Vulkan | Motion, D3D12 | Motion, Vulkan | Own, D3D12 | Own, Vulkan |
|---|---|---|---:|---:|---:|---:|---:|---:|
| One sun | 3840x2160 | Native, no TAA | 3.80 | 3.50 | – | – | – | – |
| One sun | 3840x2160 | Native, TAA | 5.21 | 5.29 | 0.85 | 0.94 | 0.46 | 0.73 |
| One sun | 3840x2160 | Stretch, 1.5x | 3.15 | 2.97 | – | – | 0.13 | 0.17 |
| One sun | 3840x2160 | Temporal, 1.5x | 4.92 | 4.76 | 0.79 | 0.79 | 1.05 | 1.05 |
| One sun | 3840x2160 | Stretch, 1.7x | 3.05 | 2.85 | – | – | 0.13 | 0.16 |
| One sun | 3840x2160 | Temporal, 1.7x | 4.72 | 4.54 | 0.72 | 0.77 | 0.98 | 0.96 |
| One sun | 3840x2160 | Stretch, 2x | 2.95 | 2.73 | – | – | 0.13 | 0.15 |
| One sun | 3840x2160 | Temporal, 2x | 4.49 | 4.31 | 0.72 | 0.74 | 0.92 | 0.89 |
| One sun | 1920x1080 | Native, no TAA | 2.75 | 2.49 | – | – | – | – |
| One sun | 1920x1080 | Native, TAA | 3.54 | 3.34 | 0.72 | 0.74 | 0.07 | 0.09 |
| One sun | 1920x1080 | Stretch, 1.5x | 2.49 | 2.27 | – | – | 0.07 | 0.04 |
| One sun | 1920x1080 | Temporal, 1.5x | 3.28 | 3.05 | 0.59 | 0.62 | 0.23 | 0.18 |
| One sun | 1920x1080 | Stretch, 1.7x | 2.39 | 2.18 | – | – | 0.07 | 0.04 |
| One sun | 1920x1080 | Temporal, 1.7x | 3.15 | 2.90 | 0.59 | 0.58 | 0.20 | 0.17 |
| One sun | 1920x1080 | Stretch, 2x | 2.23 | 2.03 | – | – | 0.07 | 0.04 |
| One sun | 1920x1080 | Temporal, 2x | 2.95 | 2.68 | 0.52 | 0.51 | 0.20 | 0.17 |
| Everything | 3840x2160 | Native, no TAA | 38.96 | 20.52 | – | – | – | – |
| Everything | 3840x2160 | Native, TAA | 40.44 | 22.43 | 0.92 | 0.99 | 0.52 | 0.82 |
| Everything | 3840x2160 | Stretch, 1.5x | 23.20 | 12.80 | – | – | 0.13 | 0.18 |
| Everything | 3840x2160 | Temporal, 1.5x | 24.90 | 14.54 | 0.79 | 0.85 | 1.05 | 1.09 |
| Everything | 3840x2160 | Stretch, 1.7x | 20.64 | 11.48 | – | – | 0.13 | 0.16 |
| Everything | 3840x2160 | Temporal, 1.7x | 22.32 | 13.17 | 0.79 | 0.83 | 0.98 | 0.96 |
| Everything | 3840x2160 | Stretch, 2x | 17.53 | 10.22 | – | – | 0.13 | 0.15 |
| Everything | 3840x2160 | Temporal, 2x | 19.11 | 11.75 | 0.79 | 0.79 | 0.92 | 0.85 |
| Everything | 1920x1080 | Native, no TAA | 14.88 | 8.26 | – | – | – | – |
| Everything | 1920x1080 | Native, TAA | 15.76 | 9.20 | 0.79 | 0.78 | 0.10 | 0.10 |
| Everything | 1920x1080 | Stretch, 1.5x | 10.22 | 6.18 | – | – | 0.07 | 0.04 |
| Everything | 1920x1080 | Temporal, 1.5x | 11.11 | 7.03 | 0.66 | 0.66 | 0.20 | 0.21 |
| Everything | 1920x1080 | Stretch, 1.7x | 9.37 | 5.65 | – | – | 0.07 | 0.04 |
| Everything | 1920x1080 | Temporal, 1.7x | 10.22 | 6.44 | 0.59 | 0.62 | 0.20 | 0.20 |
| Everything | 1920x1080 | Stretch, 2x | 8.19 | 5.16 | – | – | 0.07 | 0.04 |
| Everything | 1920x1080 | Temporal, 2x | 8.98 | 5.87 | 0.52 | 0.54 | 0.26 | 0.19 |

No run was farther than 0.2 ms from its median. The light scene between native scale and 1.5x, measured apart:

| Output | Backend | Native, TAA | 1.1x | 1.2x | 1.3x | 1.5x |
|---|---|---:|---:|---:|---:|---:|
| 3840x2160 | D3D12 | 5.31 | 5.83 | 5.64 | 5.31 | 4.98 |
| 3840x2160 | Vulkan | 5.34 | 5.71 | 5.42 | 5.17 | 4.81 |
| 1920x1080 | D3D12 | 3.60 | 3.67 | 3.60 | 3.47 | 3.34 |
| 1920x1080 | Vulkan | 3.37 | 3.45 | 3.34 | 3.24 | 3.08 |

- The upscaler's larger cost is often not its own: motion vectors draw the scene once more.
- With all 12,500 instances moving, the GPU times were those of the still scene (measured before the last changes to `Upscaling.Prepare`).

#### The plain stretch

The commands of these runs; add `--upscaling stretch`, which was the only way then.

```bash
# one sun
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --backend dawn-d3d12,vulkan --only "GPU-driven, occlusion, multi-draw" --instances 12500 --size 3840x2160 --frames 60 --warmup 60 --passes true --render-scale quality
# everything: add --with all --point-lights 40 --transparent 200 --dof 8 --gi-probes-per-frame 256
```

AMD Radeon RX 6900 XT, native Windows, in ms: medians of four runs, taken in turn so that each scale came at each place in the
round. Percentages are against native scale. Dawn gives no GPU frame time, so its column is the sum of its passes (#487), and its timer steps
by 0.066 ms.

| Scene | Output | Scale | D3D12, passes | Vulkan, GPU frame | `Main`, D3D12 | `Main`, Vulkan | Stretch, D3D12 | Stretch, Vulkan |
|---|---|---|---:|---:|---:|---:|---:|---:|
| One sun | 1920x1080 | `main` | 2.75 | 2.49 | 1.11 | 0.94 | – | – |
| One sun | 1920x1080 | Native, 1x | 2.75 | 2.50 | 1.11 | 0.94 | – | – |
| One sun | 1920x1080 | Quality, 1.5x | 2.53 (−8%) | 2.27 (−9%) | 0.95 | 0.79 | 0.066 | 0.039 |
| One sun | 1920x1080 | Balanced, 1.7x | 2.39 (−13%) | 2.18 (−13%) | 0.89 | 0.74 | 0.066 | 0.039 |
| One sun | 1920x1080 | Performance, 2x | 2.23 (−19%) | 2.03 (−19%) | 0.79 | 0.66 | 0.066 | 0.038 |
| One sun | 3840x2160 | `main` | 3.80 | 3.50 | 1.64 | 1.32 | – | – |
| One sun | 3840x2160 | Native, 1x | 3.80 | 3.51 | 1.64 | 1.33 | – | – |
| One sun | 3840x2160 | Quality, 1.5x | 3.21 (−16%) | 2.98 (−15%) | 1.25 | 1.06 | 0.131 | 0.174 |
| One sun | 3840x2160 | Balanced, 1.7x | 3.08 (−19%) | 2.85 (−19%) | 1.18 | 1.01 | 0.131 | 0.158 |
| One sun | 3840x2160 | Performance, 2x | 2.95 (−22%) | 2.74 (−22%) | 1.11 | 0.96 | 0.131 | 0.153 |
| Everything | 1920x1080 | `main` | 15.63 | 9.15 | 4.92 | 3.08 | – | – |
| Everything | 1920x1080 | Native, 1x | 15.66 | 9.13 | 4.92 | 3.09 | – | – |
| Everything | 1920x1080 | Quality, 1.5x | 10.88 (−31%) | 6.87 (−25%) | 3.28 | 1.99 | 0.066 | 0.039 |
| Everything | 1920x1080 | Balanced, 1.7x | 9.96 (−36%) | 6.28 (−31%) | 2.88 | 1.69 | 0.066 | 0.039 |
| Everything | 1920x1080 | Performance, 2x | 8.72 (−44%) | 5.68 (−38%) | 2.56 | 1.44 | 0.066 | 0.039 |
| Everything | 3840x2160 | `main` | 40.44 | 22.36 | 10.88 | 7.48 | – | – |
| Everything | 3840x2160 | Native, 1x | 40.37 | 22.31 | 10.85 | 7.47 | – | – |
| Everything | 3840x2160 | Quality, 1.5x | 24.15 (−40%) | 13.79 (−38%) | 6.65 | 4.34 | 0.131 | 0.190 |
| Everything | 3840x2160 | Balanced, 1.7x | 21.53 (−47%) | 12.45 (−44%) | 5.70 | 3.69 | 0.131 | 0.180 |
| Everything | 3840x2160 | Performance, 2x | 18.39 (−54%) | 11.10 (−50%) | 4.92 | 3.06 | 0.131 | 0.168 |

- At native scale the frame costs what it does on `main`: no difference is larger than the runs' own spread.
- What does not follow the pixels stays. With one sun that is most of the frame (shadows, culling, vertices), so 2x saves about a fifth. With
  everything on at 2160p, quality scale saves about 40% and performance scale half.
- Passes after the stretch run at the output size. At 2160p bloom costs the same at every scale, and so does depth of field on D3D12 (3.28 ms). On
  Vulkan depth of field falls from 3.39 to 2.51 ms at 1.5x: it reads the depth of its whole disk, which has fewer texels then.

### Lights of zero intensity

Lights that can add nothing are left out of the frame ([why there](../../../docs/development/rendering.md)). `--dark-lights` gives a percentage
of the point and spot lights no intensity:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --backend vulkan,dawn-d3d12 --only "CPU path, occlusion" --instances 12500 --size 1920x1080 --frames 60 --warmup 20 --passes true --point-lights 40 --spot-lights 8 --dark-lights 90
# the same with --point-lights 162 --spot-lights 32 --dark-lights 95, and at --size 3840x2160
```

Measured with the runs above:

| Lights | Size | Backend | `Main` before | after | `LightCull.Bin` before | after | Pass sum before | after | |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|
| 48, 43 dark | 1920x1080 | Dawn (D3D12) | 1.18 (1.18–1.18) | 0.98 (0.98–0.98) | 0.000 | 0.000 | 3.41 (3.34–3.41) | 3.21 (3.21–3.21) | −6% |
| 48, 43 dark | 1920x1080 | Vulkan | 0.97 (0.97–0.98) | 0.89 (0.89–0.89) | 0.007 | 0.003 | 3.17 (3.16–3.17) | 3.08 (3.07–3.08) | −3% |
| 48, 43 dark | 3840x2160 | Dawn (D3D12) | 2.03 (2.03–2.03) | 1.51 (1.51–1.51) | 0.000 | 0.000 | 5.11 (5.11–5.11) | 4.59 (4.59–4.59) | −10% |
| 48, 43 dark | 3840x2160 | Vulkan | 1.62 (1.62–1.62) | 1.33 (1.32–1.33) | 0.022 | 0.011 | 4.72 (4.72–4.73) | 4.42 (4.42–4.42) | −6% |
| 194, 184 dark | 1920x1080 | Dawn (D3D12) | 2.46 (2.42–2.49) | 1.02 (0.98–1.05) | 0.066 | 0.000 | 4.72 (4.72–4.72) | 3.21 (3.21–3.28) | −32% |
| 194, 184 dark | 1920x1080 | Vulkan | 1.83 (1.83–1.83) | 0.89 (0.89–0.90) | 0.035 | 0.003 | 4.05 (4.04–4.05) | 3.08 (3.07–3.09) | −24% |
| 194, 184 dark | 3840x2160 | Dawn (D3D12) | 4.46 (4.46–4.46) | 1.57 (1.57–1.57) | 0.131 | 0.000 | 7.60 (7.60–7.67) | 4.65 (4.59–4.65) | −39% |
| 194, 184 dark | 3840x2160 | Vulkan | 3.29 (3.29–3.29) | 1.33 (1.33–1.33) | 0.074 | 0.012 | 6.45 (6.45–6.45) | 4.43 (4.43–4.43) | −31% |

`--out` and `--diff` find no pixel that differs, on either backend: in the 48-light scene, in it with SSAO, soft and contact shadows, bloom, fog and probe
GI, and with shadowed lights among the dark ones in an atlas that has room for all. Where the atlas is full, the room dark lights leave goes to the others, whose
shadows then get sharper.

## Results

### AMD RX 6900 XT, native Windows: Dawn and the Vulkan backend

Measured on an Intel i5-12400 with 64 GB and an AMD RX 6900 XT under Windows 11 (build 26300), with the
same scene and settings as below, on three backends: Dawn on its default API here, D3D12 (the tool prints
it as `Dawn`), Dawn on Vulkan, and the native Vulkan backend. The Vulkan device offers async compute, ray queries and multi-draw count, so its
multi-draw rows draw each segment of GPU-driven groups with one count draw that skips the empty ones.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --frames 20 --warmup 5 --backend dawn,dawn-vulkan,vulkan
```

| Instances | Backend | Path | Engine ms | Submit ms | Frame ms | Pass sum ms | Scene calls | Shadow calls |
|---:|---|---|---:|---:|---:|---:|---:|---:|
| 12500 | Dawn (D3D12) | CPU path | 14.28 | 22.90 | 39.06 | 2.62 | 8259 | 1231 |
| 12500 | Dawn (Vulkan) | CPU path | 12.63 | 17.79 | 36.38 | 4.46 | 8259 | 1231 |
| 12500 | Vulkan | CPU path | 14.03 | 3.82 | 22.29 | 2.24 | 8259 | 1231 |
| 12500 | Dawn (D3D12) | CPU path, occlusion | 12.74 | 38.09 | 51.22 | 3.21 | 8259 | 1231 |
| 12500 | Dawn (Vulkan) | CPU path, occlusion | 12.94 | 27.83 | 44.82 | 5.11 | 8259 | 1231 |
| 12500 | Vulkan | CPU path, occlusion | 13.67 | 5.84 | 21.17 | 2.94 | 8259 | 1231 |
| 12500 | Dawn (D3D12) | GPU-driven | 2.14 | 7.90 | 14.07 | 3.60 | 601 | 2404 |
| 12500 | Dawn (Vulkan) | GPU-driven | 1.52 | 3.66 | 9.71 | 4.33 | 601 | 2404 |
| 12500 | Vulkan | GPU-driven | 2.97 | 1.20 | 6.35 | 2.29 | 601 | 2404 |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion | 1.39 | 11.27 | 17.20 | 4.26 | 1202 | 2404 |
| 12500 | Dawn (Vulkan) | GPU-driven, occlusion | 1.56 | 4.32 | 10.15 | 4.46 | 1202 | 2404 |
| 12500 | Vulkan | GPU-driven, occlusion | 2.92 | 1.07 | 5.99 | 2.32 | 1202 | 2404 |
| 12500 | Dawn (D3D12) | GPU-driven, multi-draw | 1.91 | 2.07 | 7.12 | 2.62 | 27 | 108 |
| 12500 | Dawn (Vulkan) | GPU-driven, multi-draw | 1.29 | 1.64 | 7.63 | 4.26 | 27 | 108 |
| 12500 | Vulkan | GPU-driven, multi-draw | 1.38 | 0.17 | 3.79 | 2.30 | 27 | 108 |
| 12500 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | 1.22 | 1.70 | 6.71 | 2.88 | 54 | 108 |
| 12500 | Dawn (Vulkan) | GPU-driven, occlusion, multi-draw | 1.39 | 1.97 | 8.27 | 4.33 | 54 | 108 |
| 12500 | Vulkan | GPU-driven, occlusion, multi-draw | 1.51 | 0.24 | 4.04 | 2.38 | 54 | 108 |
| 25000 | Dawn (D3D12) | CPU path | 22.12 | 35.06 | 59.48 | 4.92 | 16620 | 1465 |
| 25000 | Dawn (Vulkan) | CPU path | 23.47 | 35.95 | 64.88 | 7.93 | 16620 | 1465 |
| 25000 | Vulkan | CPU path | 21.99 | 6.83 | 31.73 | 4.26 | 16620 | 1465 |
| 25000 | Dawn (D3D12) | CPU path, occlusion | 24.57 | 55.79 | 83.29 | 6.09 | 16620 | 1465 |
| 25000 | Dawn (Vulkan) | CPU path, occlusion | 25.94 | 50.06 | 84.83 | 9.18 | 16620 | 1465 |
| 25000 | Vulkan | CPU path, occlusion | 27.85 | 9.86 | 41.00 | 5.50 | 16620 | 1465 |
| 25000 | Dawn (D3D12) | GPU-driven | 3.15 | 7.47 | 16.47 | 5.51 | 601 | 2404 |
| 25000 | Dawn (Vulkan) | GPU-driven | 3.05 | 4.54 | 14.86 | 7.47 | 601 | 2404 |
| 25000 | Vulkan | GPU-driven | 2.59 | 0.63 | 7.51 | 4.33 | 601 | 2404 |
| 25000 | Dawn (D3D12) | GPU-driven, occlusion | 3.41 | 12.17 | 21.87 | 6.16 | 1202 | 2404 |
| 25000 | Dawn (Vulkan) | GPU-driven, occlusion | 2.83 | 4.31 | 14.77 | 7.60 | 1202 | 2404 |
| 25000 | Vulkan | GPU-driven, occlusion | 2.34 | 0.80 | 7.36 | 4.32 | 1202 | 2404 |
| 25000 | Dawn (D3D12) | GPU-driven, multi-draw | 2.58 | 1.56 | 9.74 | 4.85 | 27 | 108 |
| 25000 | Dawn (Vulkan) | GPU-driven, multi-draw | 2.69 | 1.70 | 12.47 | 7.54 | 27 | 108 |
| 25000 | Vulkan | GPU-driven, multi-draw | 2.19 | 0.19 | 6.70 | 4.35 | 27 | 108 |
| 25000 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | 2.89 | 2.23 | 10.97 | 5.05 | 54 | 108 |
| 25000 | Dawn (Vulkan) | GPU-driven, occlusion, multi-draw | 3.02 | 2.09 | 13.32 | 7.80 | 54 | 108 |
| 25000 | Vulkan | GPU-driven, occlusion, multi-draw | 2.17 | 0.22 | 6.79 | 4.43 | 54 | 108 |
| 50000 | Dawn (D3D12) | CPU path | 48.67 | 69.18 | 124.81 | 9.50 | 33280 | 1680 |
| 50000 | Dawn (Vulkan) | CPU path | 45.69 | 65.43 | 124.05 | 14.09 | 33280 | 1680 |
| 50000 | Vulkan | CPU path | 44.20 | 13.42 | 64.93 | 8.25 | 33280 | 1680 |
| 50000 | Dawn (D3D12) | CPU path, occlusion | 54.45 | 109.09 | 173.51 | 11.73 | 33280 | 1680 |
| 50000 | Dawn (Vulkan) | CPU path, occlusion | 53.65 | 103.75 | 171.26 | 16.25 | 33280 | 1680 |
| 50000 | Vulkan | CPU path, occlusion | 54.91 | 18.41 | 78.99 | 10.59 | 33280 | 1680 |
| 50000 | Dawn (D3D12) | GPU-driven | 5.85 | 7.68 | 23.33 | 9.70 | 601 | 2404 |
| 50000 | Dawn (Vulkan) | GPU-driven | 6.33 | 4.45 | 23.73 | 13.50 | 601 | 2404 |
| 50000 | Vulkan | GPU-driven | 5.34 | 0.76 | 14.42 | 8.46 | 601 | 2404 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion | 5.88 | 13.08 | 30.31 | 10.49 | 1202 | 2404 |
| 50000 | Dawn (Vulkan) | GPU-driven, occlusion | 5.68 | 4.72 | 23.50 | 13.43 | 1202 | 2404 |
| 50000 | Vulkan | GPU-driven, occlusion | 6.85 | 0.94 | 16.34 | 8.32 | 1202 | 2404 |
| 50000 | Dawn (D3D12) | GPU-driven, multi-draw | 5.46 | 1.66 | 17.24 | 9.24 | 27 | 108 |
| 50000 | Dawn (Vulkan) | GPU-driven, multi-draw | 6.69 | 1.95 | 22.44 | 13.50 | 27 | 108 |
| 50000 | Vulkan | GPU-driven, multi-draw | 5.59 | 0.25 | 14.17 | 8.46 | 27 | 108 |
| 50000 | Dawn (D3D12) | GPU-driven, occlusion, multi-draw | 4.74 | 1.66 | 16.75 | 9.37 | 54 | 108 |
| 50000 | Dawn (Vulkan) | GPU-driven, occlusion, multi-draw | 6.13 | 2.13 | 22.65 | 13.43 | 54 | 108 |
| 50000 | Vulkan | GPU-driven, occlusion, multi-draw | 5.31 | 0.22 | 13.77 | 8.48 | 54 | 108 |

What the numbers show:

- **Submit.** Encoding and handing the frame to the driver costs 5–10× less on the native backend:
  13 ms against 65–69 ms for Dawn on the CPU path at 50,000 instances (33,280 draws), and 0.25 ms
  against 1.7–2.0 ms for the multi-draw path. Dawn validates every command and translates it to the
  underlying API; the native backend records Vulkan commands directly.
- **Frame time.** It follows submit: the CPU path at 50,000 instances takes 65 ms against 124 ms on
  either Dawn backend, and the GPU-driven multi-draw path 14.2 ms against 17.2 ms (D3D12) and 22.4 ms
  (Dawn on Vulkan).
- **Pass sums.** The passes add up to about as much on the native backend as on Dawn's D3D12 backend (8.3 ms
  against 9.5 ms on the CPU path at 50,000), and less than on Dawn's Vulkan backend (14 ms), which adds
  its own work to every pass on this driver.
- **The renderer's own CPU work** (Engine) is the same on every backend, as it should be: the backend
  starts at submit.
- On the native backend, light binning runs on the async compute queue. This scene's only light is the
  directional sun, which binning skips, so the overlap doesn't show in these totals.

### AMD RX 6900 XT, native Windows: the changes of #506

The same host (Adrenalin driver 32.0.21045.29003, Vulkan driver 26.11.2), at 12,500 instances on the CPU path:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 12500 --frames 60 --warmup 30 --only "CPU path" --passes true --backend dawn-d3d12,vulkan
```

plus the options in each table. Before and after ran in turn, ABBA twice after a warm-up run, so each side
has four runs; each figure is the median of the four. Dawn's D3D12 pass times come in steps of about
0.066 ms, so read its per-pass changes to that step; the Vulkan backend's are exact to the microsecond.

`--with regroup` (`PbrInstancing.PackAndRegroup`) cuts scene calls from 8,259 to 1,591. Before → after:

| Backend | Path | Submit ms | Frame ms | Main.DepthPrime ms | Setup ms |
|---|---|---:|---:|---:|---:|
| Dawn (D3D12) | CPU path | 15.35 → 5.58 | 26.92 → 17.57 | 0.590 → 0.524 | 1.65 → 2.40 |
| Vulkan | CPU path | 2.86 → 1.44 | 13.50 → 11.89 | 0.570 → 0.548 | 1.52 → 2.18 |
| Dawn (D3D12) | CPU path, occlusion | 23.05 → 11.58 | 35.98 → 25.06 | 0.590 → 0.655 | 2.34 → 3.18 |
| Vulkan | CPU path, occlusion | 3.94 → 2.34 | 15.98 → 14.71 | 0.569 → 0.546 | 2.34 → 3.13 |

The main pass's GPU time, before → after each change, with the CPU path / CPU path with occlusion:

| Change | Options | Dawn (D3D12) ms | Vulkan ms |
|---|---|---:|---:|
| Light loop over the set bits (item 1) | `--point-lights 4 --off-screen-lights 48` | 3.80 → 1.38 / 3.80 → 1.38 | 1.854 → 0.993 / 1.843 → 0.991 |
| | `--point-lights 48` | 4.00 → 2.10 / 4.00 → 2.10 | 2.050 → 1.497 / 2.040 → 1.494 |
| Early return in `evaluateDirectLight` (item 2) | `--with soft-shadows,contact-shadows --point-lights 16 --shadowed-lights 4` | 6.10 → 5.31 / 6.10 → 5.31 | 3.072 → 2.675 / 3.064 → 2.667 |
| Opaque pipelines without `discard` (item 8) | none | 1.31 → 0.79 / 1.31 → 0.79 | 0.898 → 0.744 / 0.895 → 0.735 |
| | `--depth-priming false` | 1.64 → 0.92 / 1.64 → 0.98 | 1.137 → 0.802 / 1.135 → 0.799 |

- **Regrouping** cuts Submit by 40–64% on both backends and shortens the frame by 8–35%, at 0.7–0.8 ms
  more Setup. On WSL2 under Dozen, regrouping with occlusion doubled `Main.DepthPrime` (0.80 → 1.64 ms) and
  took Submit to about 920 ms (#506, step B); that doesn't happen here: the depth prime is 4% faster on
  Vulkan, and on D3D12 within a timestamp step either way.
- **Every item is faster on both backends and both rows**, and no before and after runs overlap. Item 2 saves
  13% of the main pass on both. #506 asked for this check because, in the shadow filter, a 16-entry offset
  array kept across both loops and a run-time tap count each measured slower on this GPU under Dozen (the
  comment at `Shaders/Common/lighting.slang:257-258`); neither is an early return like item 2's.
- These shader changes move Frame by less than 8% here, since this scene's passes add up to 2–9 ms against
  11–68 ms of frame. Engine, Submit and every other pass are unchanged by them.

### AMD RX 6900 XT, WSL2 (Dozen): Dawn and the Vulkan backend

The same machine under WSL2, where Mesa's Dozen (27.0.0-devel) offers Vulkan 1.2.368 over D3D12; the native
backend runs on its Vulkan 1.2 path there. Dozen offers async compute and multi-draw count but no ray queries.
Every row comes from `--frames 20 --warmup 5`, with `PARADISE_VULKAN_DEVICE=Microsoft` so the native backend
picks Dozen rather than llvmpipe (Dawn rows from `--backend dawn`, Vulkan rows from `--backend vulkan`).

| Instances | Backend | Path | Engine ms | Submit ms | Frame ms | Pass sum ms | Scene calls | Shadow calls |
|---:|---|---|---:|---:|---:|---:|---:|---:|
| 12500 | Dawn | CPU path | 11.99 | 25.80 | 42.65 | 4.52 | 8259 | 1231 |
| 12500 | Vulkan | CPU path | 12.25 | 11.39 | 26.59 | 3.43 | 8259 | 1231 |
| 12500 | Dawn | CPU path, occlusion | 12.88 | 51.62 | 74.16 | 5.24 | 8259 | 1231 |
| 12500 | Vulkan | CPU path, occlusion | 10.84 | 33.57 | 47.83 | 4.07 | 8259 | 1231 |
| 12500 | Dawn | GPU-driven | 1.74 | 1622.77 | 2151.86 | 6.88 | 601 | 2404 |
| 12500 | Vulkan | GPU-driven | 1.51 | 1670.19 | 2171.28 | 5.51 | 601 | 2404 |
| 12500 | Dawn | GPU-driven, multi-draw | 1.30 | 80.50 | 110.54 | 4.65 | 27 | 108 |
| 12500 | Vulkan | GPU-driven, multi-draw | 1.36 | 77.21 | 102.53 | 3.50 | 27 | 108 |
| 50000 | Dawn | CPU path | 50.05 | 100.64 | 162.57 | 14.55 | 33280 | 1680 |
| 50000 | Vulkan | CPU path | 41.93 | 43.22 | 94.53 | 11.66 | 33280 | 1680 |
| 50000 | Dawn | CPU path, occlusion | 56.40 | 234.55 | 329.46 | 16.84 | 33280 | 1680 |
| 50000 | Vulkan | CPU path, occlusion | 43.92 | 138.62 | 190.53 | 13.89 | 33280 | 1680 |
| 50000 | Dawn | GPU-driven | 4.64 | 1616.08 | 2162.58 | 15.27 | 601 | 2404 |
| 50000 | Vulkan | GPU-driven | 4.63 | 1648.03 | 2152.41 | 12.46 | 601 | 2404 |
| 50000 | Dawn | GPU-driven, multi-draw | 4.66 | 76.36 | 119.85 | 14.42 | 27 | 108 |
| 50000 | Vulkan | GPU-driven, multi-draw | 4.59 | 79.09 | 106.29 | 11.45 | 27 | 108 |

- **Direct draws** submit 1.7–2.3× faster on the native backend (43 ms against 101 ms on the CPU path at 50,000
  instances), and the frame takes 95 ms against 163 ms.
- **Indirect calls** cost the same on both backends: about 0.6 ms each with instanced pipelines, so the
  GPU-driven rows without multi-draw take 1.6 s to submit either way. That settles the question below: the
  cost is Dozen's (most likely patching the first instance into each draw), not Dawn's.
- **Pass sums** are 15–25% shorter on the native backend.

The earlier Dawn-only measurements on this setup, with every configuration:

These were measured on an AMD RX 6900 XT under WSL2, running Dawn's Vulkan backend over Mesa's Dozen
(Vulkan on D3D12). The scene is static and renders at 1280x720; each figure is the median of 20 frames
after 5 warm-up frames:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --frames 20 --warmup 5
```

| Instances | Path | Engine ms | Submit ms | Frame ms | Pass sum ms | Scene calls | Shadow calls |
|---:|---|---:|---:|---:|---:|---:|---:|
| 12500 | CPU path | 12.14 | 25.20 | 41.14 | 4.52 | 8259 | 1231 |
| 12500 | CPU path, occlusion | 12.57 | 50.61 | 72.76 | 5.18 | 8259 | 1231 |
| 12500 | GPU-driven | 1.60 | 1694.69 | 2221.29 | 6.75 | 601 | 2404 |
| 12500 | GPU-driven, occlusion | 1.75 | 2297.91 | 3003.55 | 7.86 | 1202 | 2404 |
| 12500 | GPU-driven, multi-draw | 1.34 | 81.33 | 111.84 | 4.59 | 27 | 108 |
| 12500 | GPU-driven, occlusion, multi-draw | 1.33 | 98.82 | 135.93 | 4.92 | 54 | 108 |
| 25000 | CPU path | 21.81 | 45.09 | 73.90 | 8.00 | 16620 | 1465 |
| 25000 | CPU path, occlusion | 24.38 | 103.31 | 145.05 | 9.11 | 16620 | 1465 |
| 25000 | GPU-driven | 2.56 | 1761.83 | 2331.64 | 9.37 | 601 | 2404 |
| 25000 | GPU-driven, occlusion | 2.60 | 2449.19 | 3207.99 | 10.55 | 1202 | 2404 |
| 25000 | GPU-driven, multi-draw | 2.34 | 82.79 | 116.41 | 8.00 | 27 | 108 |
| 25000 | GPU-driven, occlusion, multi-draw | 2.34 | 111.02 | 153.29 | 8.26 | 54 | 108 |
| 50000 | CPU path | 46.71 | 89.72 | 150.27 | 14.22 | 33280 | 1680 |
| 50000 | CPU path, occlusion | 48.61 | 204.18 | 287.79 | 16.38 | 33280 | 1680 |
| 50000 | GPU-driven | 4.73 | 1787.07 | 2336.72 | 15.01 | 601 | 2404 |
| 50000 | GPU-driven, occlusion | 4.79 | 2266.84 | 2967.41 | 16.25 | 1202 | 2404 |
| 50000 | GPU-driven, multi-draw | 4.95 | 88.15 | 129.85 | 14.09 | 27 | 108 |
| 50000 | GPU-driven, occlusion, multi-draw | 4.65 | 110.21 | 161.28 | 14.29 | 54 | 108 |

With 1,000 of the 50,000 instances moving every frame (`--instances 50000 --frames 20 --warmup 5 --moving 1000`,
once with `--only "CPU path"` and once with `--only multi-draw`):

| Path | Engine ms | Submit ms | Frame ms |
|---|---:|---:|---:|
| CPU path | 43.96 | 84.27 | 140.53 |
| CPU path, occlusion | 53.42 | 208.45 | 292.68 |
| GPU-driven, multi-draw | 10.01 | 90.14 | 138.57 |
| GPU-driven, occlusion, multi-draw | 9.71 | 116.38 | 173.71 |

What the numbers show:

- **The renderer's own CPU work.** On the GPU-driven path it grows only with the per-instance store
  (1.6 ms at 12,500 instances, 4.7 ms at 50,000). On the CPU path it grows with every instance
  (12 ms, then 47 ms). Moving instances add the store's uploads: 10 ms at 50,000 instances with
  1,000 moving.
- **Pass sums.** The passes add up to about the same on both paths. The scene is an open field, so
  occlusion has little to reject, and its depth pyramid and second phase cost about 1–2 ms.
- **Submit time on this host.** Submit is dominated by Dawn and Dozen recording the frame: about
  0.6 ms for each indirect call that uses instanced pipelines, whatever the number of draws in it.
  Direct draws cost about 3 µs each.
  - Most likely, Dozen has to patch the first instance into every indirect draw whose shader reads
    the instance index, because D3D12's `SV_InstanceID` excludes it.
  - The GPU-driven path issues one call per group per view: 601 groups, with 4 shadow cascades and
    3 occlusion views. That is why the path without multi-draw is far slower here than the CPU path.
  - Multi-draw merges the calls into runs (27 per view). Even so, its frame time here is flat at
    110–160 ms, set by those calls. It overtakes the CPU path only at 50,000 instances: 130 ms
    against 150 ms, and 161 ms against 288 ms with occlusion.
  - Native Vulkan, D3D12 and Metal drivers execute an indirect call without that cost (see the Metal
    results below).

### Apple M3 Max (Metal)

Measured on an Apple M3 Max (30-core GPU, 36 GB) under macOS 26.6, running Dawn's Metal backend,
with the same command and settings as above. This adapter doesn't offer multi-draw indirect, so the
tool skips the multi-draw rows.

| Instances | Path | Engine ms | Submit ms | Frame ms | Pass sum ms | Scene calls | Shadow calls |
|---:|---|---:|---:|---:|---:|---:|---:|
| 12500 | CPU path | 7.33 | 13.40 | 30.94 | 10.03 | 8259 | 1231 |
| 12500 | CPU path, occlusion | 7.82 | 17.91 | 35.56 | 12.52 | 8259 | 1231 |
| 12500 | GPU-driven | 1.23 | 1.99 | 8.43 | 6.88 | 601 | 2404 |
| 12500 | GPU-driven, occlusion | 1.25 | 2.61 | 11.18 | 8.26 | 1202 | 2404 |
| 25000 | CPU path | 12.67 | 24.47 | 49.09 | 16.97 | 16620 | 1465 |
| 25000 | CPU path, occlusion | 14.46 | 32.64 | 60.43 | 19.27 | 16620 | 1465 |
| 25000 | GPU-driven | 1.48 | 1.94 | 12.61 | 12.52 | 601 | 2404 |
| 25000 | GPU-driven, occlusion | 1.73 | 2.43 | 13.91 | 12.19 | 1202 | 2404 |
| 50000 | CPU path | 27.14 | 48.28 | 96.53 | 27.59 | 33280 | 1680 |
| 50000 | CPU path, occlusion | 28.82 | 63.59 | 116.70 | 31.46 | 33280 | 1680 |
| 50000 | GPU-driven | 3.45 | 2.31 | 21.62 | 20.45 | 601 | 2404 |
| 50000 | GPU-driven, occlusion | 3.31 | 2.51 | 23.84 | 20.12 | 1202 | 2404 |

With 1,000 of the 50,000 instances moving every frame (`--moving 1000`, once with `--only "CPU path"`
and once with `--only GPU-driven`):

| Path | Engine ms | Submit ms | Frame ms | Pass sum ms |
|---|---:|---:|---:|---:|
| CPU path | 26.78 | 47.28 | 95.16 | 26.87 |
| CPU path, occlusion | 29.22 | 62.83 | 116.61 | 31.65 |
| GPU-driven | 6.72 | 2.84 | 26.34 | 21.04 |
| GPU-driven, occlusion | 6.00 | 3.25 | 27.31 | 19.92 |

- **The GPU-driven path wins here without multi-draw.** At 50,000 instances, submit falls from
  48 ms to 2.3 ms and frame time from 97 ms to 22 ms. Under Dozen the same path takes about 1.8 s to
  submit, so the per-call cost above belongs to Dozen, not to the renderer.
- **The renderer's own CPU work** falls about 8× (27 ms to 3.4 ms) and stays nearly flat as instances
  grow. Moving 1,000 instances adds about 3 ms of store uploads.
- **Pass sums** are shorter on the GPU-driven path here (20 ms against 28 ms at 50,000 instances), and on
  this Metal backend they are not frame times (#487).
- **Occlusion** costs 1–3 ms on the GPU-driven path and up to 20 ms on the CPU path. The open field
  gives it little to reject.
