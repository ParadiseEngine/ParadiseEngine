# Paradise.Rendering.Sdf.Benchmarks

Frame cost of `SdfRenderer` on fixed scenes, rendered headless through the engine's own WebGPU
backend (Dawn), or its native Vulkan backend with `--backend vulkan`, and the images those frames draw, so a change to the renderer can be judged by what it
shows as well as by what it costs.

```bash
dotnet build -c Release -f net11.0 -p:ParadiseProfiling=true src/Rendering/Paradise.Rendering.Sdf.Benchmarks
dotnet src/Rendering/Paradise.Rendering.Sdf.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Sdf.Benchmarks.dll --out before
# change the renderer, build again, then
dotnet src/Rendering/Paradise.Rendering.Sdf.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Sdf.Benchmarks.dll --out after
dotnet src/Rendering/Paradise.Rendering.Sdf.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Sdf.Benchmarks.dll --diff before after
```

| Option | Default | |
| --- | --- | --- |
| `--size WxH` | 1920x1080 | |
| `--frames N` | 60 | frames timed, after the warm-up |
| `--warmup N` | 20 | at least 120 for scenes with probes, which take that long to converge |
| `--only a,b*` | every scene | names, or prefixes ending in `*` |
| `--out DIR` | | saves each scene's last frame as `.png` and `.raw` |
| `--timestamps false` | true | times frames by wall clock only |
| `--orbit D` | 0 | circles the camera D degrees a frame about the vertical axis through the origin, for moving views |
| `--moving true` | false | moves every shape and instance a little each frame, outside the timing, so the renderer packs the scene again as it would one whose shapes all move; without it a frame whose shapes did not change skips that |
| `--moving-share F` | 1 | with `--moving true`, moves only every (1/F)th shape and instance, for scenes that move in part; with `--walk`, walks only every (1/F)th figure |
| `--walk S` | | in the crowd scenes, the figures walk S metres a second (a frame being a 60th of one), each its own way, outside the timing; trees and posts stand |
| `--walk-bounded true` | false | with `--walk`, the figures turn back at the crowd's edges, so its bounds stay about as they were |
| `--shadows false`, `--ao F` | the scene's | override `Tracing.Shadows` and `Tracing.AmbientOcclusion`, for what shadows and AO cost |
| `--shadow-resolution R` | the scene's | sets `Tracing.ShadowResolution`: `full`, `half` or `quarter` |
| `--stand-in-pixels P` | the scene's | sets `SdfStandIn.Pixels` of every group's stand-in; 0 draws every instance as its own group |
| `--backend vulkan` | webgpu | renders through the native Vulkan backend instead of Dawn; `webgpu-d3d12`, `webgpu-vulkan` and `webgpu-metal` pin Dawn to one native API |
| `--pipeline-cache DIR` | the renderer's own, `WebGpuDiskPipelineCache.Default` | where Dawn keeps the shaders and pipelines it compiled, for later runs; `none` compiles every renderer's from scratch. On Dawn's D3D12 backend a grid scene's first run spends minutes in FXC, later runs seconds |
| `--features LIST` | | switches features for the run, as `FeatureOverrides.Parse` reads them: `-rendering.sdfCone` marches every eye ray from the eye |
| `--passes true` | false | prints each pass's median GPU ms under the scene, and the median time `RenderFrame` itself takes on the CPU |
| `--software-adapter true` | false | measures a software adapter (WARP, lavapipe, SwiftShader); without it the tool prints the adapter it got and stops with exit code 2 (#595). The first renderer prints its adapter either way, as `<backend> adapter: ...` |
| `--diff A B` | | compares the frames two `--out` runs saved, and writes the difference beside B |

With `--moving`, `--walk` or `--orbit`, a `grid` line under the scene counts what the timed frames did with the GPU grid: patched it, left it unmoved, or built it and why (`SdfGridUpdate`).

Each frame starts and ends with the GPU idle. **Frame ms** is the wall time between, the median
over the timed frames; **Pass sum ms** adds up the passes' GPU intervals (called GPU ms before #526),
for comparing scenes and builds: it is not the frame's GPU time, since passes can overlap or wait, and
on Dawn's Metal backend a sum came to 217.88 ms against a 17.12 ms frame (#487). **Scene ms** is `Sdf.Scene`
alone, **Probes ms** the passes that trace and blend the probes (`Sdf.Probe*`) and **Ambient ms**
the pass that adds their light (`Sdf.Ambient`), all zero without timestamps. **Shapes** and
**Instances** count the scene's own shapes and the group copies it places, and **Stand-ins** how many of those the last timed frame drew as their groups' stand-ins. `--diff` counts the pixels whose largest channel moved by
more than 2, 8 and 32 levels.

## Continuous mode (#526)

A frame that starts with the GPU idle says what it costs, not how fast the renderer runs: a game keeps
frames in flight. `--mode continuous` renders each scene's frames back to back, at most `--in-flight` of
them submitted and not finished (the backend's `HeadlessFramesInFlight`). Between frames the tool asks
the backend which frames have finished, by the frame ID it numbered each submission with, and reads the
pass timings of those that have, without waiting for any; once the last frame has gone out it waits for
every measured frame to finish and be read, and reports any that did not.

```bash
dotnet src/Rendering/Paradise.Rendering.Sdf.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Sdf.Benchmarks.dll --mode continuous --only garden,crowd2048-instanced --backend vulkan
dotnet src/Rendering/Paradise.Rendering.Sdf.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Sdf.Benchmarks.dll --mode continuous --only garden --orbit 0.5 --backend webgpu-d3d12
```

| Option | Default | |
| --- | --- | --- |
| `--mode continuous` | isolated | renders frames back to back, as below |
| `--in-flight N` | 2 | frames submitted and not finished, 1 to 4 |
| `--control false` | true | skips the control run |
| `--stall-factor F` | 2 | a frame whose interval is more than F times the median is a stall; more than 1 |

`--frames` defaults to 600 in this mode, and `--warmup` to 60 (a scene's own minimum, 120 with probes,
still applies): the JIT keeps compiling a frame's code over its first few dozen frames, which would read as
stalls. `--orbit`, `--moving` and `--walk` move the scene inside the
loop, as a game would, and their time is the Update column; `--out` and `--passes` do nothing here.

Each scene gets two rows. The `measured` row times frames as below; the `control` row renders the same
frames with pass timing off, observing nothing until the last frame, so that it measures the loop alone:
where the two differ by more than run-to-run noise, measuring costs that much. A control row prints `off`
for what it does not measure.

- **FPS** is the measured frames over the seconds from the first one's start to the end of the last one's
  loop iteration.
- **Interval p50, p95, p99, Max** is the frame interval, from one frame's start to the next's, as a game
  measures its delta time: with a bounded number in flight, the GPU's pace when the GPU is the slower and
  the CPU's otherwise. Percentiles are nearest rank, never interpolated.
- **Stalls** counts frames whose interval is more than `--stall-factor` times the median; under the row
  each is listed by frame ID with its CPU phases, ten at most.
- **Update p50** is the scene's motion; **RenderFrame p50** is `SdfRenderer.RenderFrame` on the CPU, which
  also holds the backend's wait for a free frame in flight: when the GPU is the slower, the CPU waits there.
- **Pass sum p50** is the median of each frame's pass intervals added up: not the frame's GPU time (#487).
- **GPU frame p50** is the median of the frame's GPU time, from its first pass's start to its last pass's
  end, where the backend gives one: on the Vulkan backend when every pass ran on the graphics queue, which
  the SDF renderer's always do. Dawn gives `n/a`: its timestamps are not known to share one clock across
  passes.
- **Missed** counts frames whose pass timings the backend no longer had when asked, or never recorded.
- **In flight** is the most frames seen submitted and not finished just after a frame went out.

Under each row, the measured frames' IDs, how many timings were read and missed, and each CPU phase's p50
and p95.

A stall count from one run is not a property of the build: on the RX 6900 XT, stalls came in bursts of 5-10
consecutive frames at 2-5 times the median, at arbitrary frame IDs, in measured and control runs alike,
and some runs had none. Compare stall counts, p99 and Max over several runs before reading a change into
them.

### Baseline: AMD RX 6900 XT, native Windows (#526)

The RX 6900 XT machine of the PBR benchmark's native Windows tables (Windows 11, i5-12400), with nothing else
running, at 8ab07bc (#529, before the warm-up default above: these runs warmed up for 20 frames),
1920x1080, 600 frames:

```bash
dotnet src/Rendering/Paradise.Rendering.Sdf.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Sdf.Benchmarks.dll --mode continuous --only garden,crowd2048-instanced --backend vulkan
dotnet src/Rendering/Paradise.Rendering.Sdf.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Sdf.Benchmarks.dll --mode continuous --only garden,crowd2048-instanced --backend webgpu-d3d12
```

The native Vulkan backend:

| Scene | Run | FPS | Interval p50 ms | p95 ms | p99 ms | Max ms | Stalls | Update p50 ms | RenderFrame p50 ms | Pass sum p50 ms | GPU frame p50 ms | Missed | In flight |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| crowd2048-instanced | measured | 141.7 | 7.04 | 7.32 | 7.49 | 9.12 | 0 | 0.00 | 7.03 | 7.01 | 7.01 | 0 | 2 |
| crowd2048-instanced | control | 141.9 | 7.02 | 7.32 | 7.49 | 8.47 | 0 | off | off | off | off | off | off |
| garden | measured | 347.3 | 2.87 | 3.04 | 3.18 | 4.07 | 0 | 0.00 | 2.87 | 2.85 | 2.85 | 0 | 2 |
| garden | control | 348.1 | 2.86 | 3.03 | 3.26 | 4.46 | 0 | off | off | off | off | off | off |

Dawn on D3D12:

| Scene | Run | FPS | Interval p50 ms | p95 ms | p99 ms | Max ms | Stalls | Update p50 ms | RenderFrame p50 ms | Pass sum p50 ms | GPU frame p50 ms | Missed | In flight |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| crowd2048-instanced | measured | 110.7 | 9.05 | 9.59 | 10.24 | 13.37 | 0 | 0.00 | 9.02 | 8.91 | n/a | 0 | 2 |
| crowd2048-instanced | control | 110.8 | 9.03 | 9.57 | 10.11 | 10.30 | 0 | off | off | off | off | off | off |
| garden | measured | 220.3 | 4.53 | 4.88 | 5.43 | 8.01 | 0 | 0.00 | 4.51 | 4.46 | n/a | 0 | 2 |
| garden | control | 220.6 | 4.54 | 4.88 | 5.17 | 6.01 | 0 | off | off | off | off | off | off |

- **Both scenes run at the GPU's pace.** The interval is within 0.03 ms of the pass sum on the Vulkan backend
  (garden: 2.87 against 2.85 ms) and within 0.14 ms on Dawn (crowd2048-instanced: 9.05 against 8.91 ms), and
  `RenderFrame` holds nearly all of it, waiting for a free frame in flight.
- **On the Vulkan backend the GPU frame equals the pass sum** (2.85 and 7.01 ms): the SDF passes run back to
  back on the graphics queue, so their intervals add up to the frame.
- **Measuring costs nothing that shows:** measured and control rows agree to within 0.02 ms at the median.
- Every row read all 600 timed samples and missed none.

## Scenes

| Scene | |
| --- | --- |
| `blended12` | the sample garden as first published: 12 shapes, mostly blended, a sun and a lamp, both shadowed |
| `ground16` | a ground plane and 15 hard shapes in a grid, the same lights |
| `shapes64`, `128`, `256`, `1024`, `4096` | a ground plane and shapes of every kind scattered over a square that grows with the count, a quarter of them blended |
| `street4096`, `16384`, `65536` | the same field seen from eye height at its edge, looking across it, with the far plane past it: rays pass near many shapes on their way, as through a town |
| `crowd60`, `512`, `2048`, `3072` | a town square from eye height: that many figures, trees and lamp posts, about 17 shapes each, 2 m apart, their shapes copied into the scene; `crowd60-grid` adds buried spheres that put the 60 on the grid |
| `crowd60`, `512`, `2048`, `3072`, `16384`, `65536` with `-instanced` | the same squares placed as instances of five groups (`SdfScene.Instances`), which always run the grid programs; the two largest exceed `MaxShapes` copied. An instance scales its group's blend radii and unions hard, so images differ from the copies' where figures stand close |
| `lamps32`, `128`, `255` | `shapes64` lit by the sun and that many point lamps reaching 4 m each, three of them shadowed, in place of its lamp, spread wider as they grow in number |
| `thin64` | a ground plane and 63 long, thin capsules and boxes lying across each other: bounding spheres many times wider than the shapes |
| `late-blend64` | `shapes64` with every shape hard but one widely blended sphere at the end of the list, in a corner |
| `garden` | today's sample garden, 16 shapes and three shadowed lights, without the optional lighting |
| `garden-reflections`, `-gi`, `-all` | the same with traced reflections, probe GI, or those with fog, bloom and FXAA |
| `garden-gi-unweighed`, `garden-gi-unread` | probe GI without visibility weighing, and with probes traced and blended but read by no pixel (`Intensity` 0) |
| `garden-fxaa`, `garden-temporal` | the garden with FXAA, or with temporal anti-aliasing: each minus `garden` is what that costs |
| `primitives-475` | round cones and revolved rectangles: a tapered post, a limb blended into a sphere, a ring, a disc and a washer |
| `aa-torus`, `aa-capsules` (and `-fxaa`, `-temporal`) | a torus whose tube is about half a pixel across, and rows of thin capsules running into the distance, for comparing anti-aliasing |
| `street*-clipped`, `crowd*-clipped` | the scene with `MaxDistance` cut where the last ray leaves the field's box: what ending sky rays there could save (#493) |
| `crowd16384-instanced-aerial`, `crowd65536-instanced-aerial` | the instanced squares seen from 0.2 × the side above, where the far crowd fills the frame |
| `crowd*-instanced[-aerial]-standins` | the same with a stand-in of 3 to 6 shapes for each group, drawn below 16 pixels (`SdfShapeGroup.StandIn`, #493 item 7) |
| `*-unshadowed` | the scene without marched shadows |
| `shadow-s4`, `-s16`, `-s64` | a box and a thin capsule casting onto the ground at that `ShadowSharpness` |
| `shadow-low-sun` | a post and a ball under a sun 7° above the horizon |

The garden is frozen at 3 s of its animation. The scenes of the package README's Cost section
were not published; `blended12` and `garden` are the same scenes, the others are of the same kind.

## Results

A Radeon RX 6900 XT under WSL2, Dawn's Vulkan backend over Mesa's Dozen (Vulkan on D3D12),
1920x1080, at the commit that added this benchmark:

| Scene | Frame ms |
| --- | ---: |
| blended12 | 6.4 |
| blended12, unshadowed | 3.6 |
| ground16 | 2.4 |
| shapes64 | 6.9 |
| shapes128 | 9.3 |
| shapes256 | 13.5 |
| garden | 7.6 |
| garden, unshadowed | 4.1 |
| garden with reflections | 10.0 |
| garden with probe GI | 9.3 |
| garden with everything | 12.2 |

- Runs repeat within 1%, while nothing else uses the GPU.
- The package README's Cost figures replayed the compiled shaders through wgpu-native's OpenGL
  backend on the same GPU. The scenes both measured take about 1.55 times as long here, and the
  ratios between them hold: reflections add 2.4 ms here and 2.5 ms there, 256 shapes cost about
  twice 64.
- Shadows are 45% of `blended12` and 47% of `garden`.
- On this host Dozen loses the device when the SDF passes write timestamps, so these were taken
  with `--timestamps false`.
- Shader code generation moves these figures by more than many changes do. A change that leaves
  a frame's work alone can still make the whole scene program faster or slower, through how the
  driver compiles it. Compare an A/B of builds, alternating runs, and say which program changed.
