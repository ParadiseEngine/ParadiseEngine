# Render scale

Draws the scene at fewer pixels than the output has and stretches it to the output's size (#654). It saves the passes whose cost
follows the pixels; the picture gets softer and its edges coarser for it.

```csharp
scene.Upscaling.Scale = PbrUpscaling.Quality;   // or any value from 1 to 4
```

| Name | `Scale`, output pixels a render pixel along each axis | Pixels drawn | 1920x1080 is drawn at | 3840x2160 at |
| --- | ---: | ---: | --- | --- |
| `Native` (default) | 1 | 100% | 1920x1080 | 3840x2160 |
| `Quality` | 1.5 | 44% | 1280x720 | 2560x1440 |
| `Balanced` | 1.7 | 35% | 1129x635 | 2259x1271 |
| `Performance` | 2 | 25% | 960x540 | 1920x1080 |

- Each side of the render size is rounded to the nearest pixel (`PbrUpscaling.RenderSize`). A value outside 1 to 4 is limited to
  it, and one that is not finite is 1. `renderer.RenderSize` and `renderer.OutputSize` say what the last frame used.
- A scale that keeps the size adds no pass and no target: the frame is what it was without the setting.
- A frame takes its scene's scale when it begins. A change reallocates the targets and resets what a resize resets
  (temporal antialiasing, reflections, motion, fog and exposure history), so choose a scale in a menu and do not animate it.
  Two scenes drawn in turn at different scales pay that every frame.
- The `rendering.upscaling` switch turns it off: the scene is then drawn at the output size whatever its scale.
- Give the camera `renderer.AspectRatio`, which is the output's. The render size's own ratio differs by its rounding and would
  change the view.

## The two sizes

A frame has a **render size** and an **output size**, and no third. `PbrContext`, `FrameContext`, `RenderPipeline` and
`PbrRenderer` call them `RenderSize` and `OutputSize`. They meet in one place, `UpscalingFeature`, at
`PbrFeatureOrder.Upscaling` (725) and pass event 1205: after temporal antialiasing (720, 1200), before exposure (730, 1210).

| At the render size | At the output size |
| --- | --- |
| Depth priming, main pass, sky, transparent draws, `SceneColorCapture`, probe debug view | The stretch's target, exposure and its metering chain |
| Prepass, occluder depth, occlusion tiles and the depth pyramid | Depth of field's and motion blur's color |
| Motion vectors, TAA's jitter, resolve and history | Bloom's chain |
| Fog, reflections' history; reflections and ray-traced AO at their `ResolutionScale` of it | Composite, display effects, FXAA, presentation |
| The light grid's 32-pixel tiles | The backbuffer, a host's overlays and the UI |

Shadow maps, probe atlases and the fog's froxel grid have sizes of their own.

### Lengths in pixels

| Length | Counts | Why |
| --- | --- | --- |
| `PbrLod.MaxErrorPixels`, `PbrVisibility.MinScreenPixels`, on both paths | output | They say what the player sees. In render pixels a lower scale would also drop detail. `MinShadowTexels` counts a shadow view's own texels, as before |
| SSAO's search extent, 26 pixels for each metre of radius | output | It limits how far over the screen a tap reaches. In render pixels the taps reached past the radius and were rejected: SSAO darkened the benchmark's field by 0.37 of 255 at 1.5x and 0.27 at 2x, where native has 0.54. In output pixels it is 0.53 and 0.46 |
| Depth of field's circle of confusion and `MaxRadiusPixels`, motion blur's `MaxRadiusPixels` | output | They blur the output-size color. The sample count (#655) follows that radius |
| Chromatic aberration, sharpening, film grain, FXAA | output | They run on the finished picture |
| Bloom's levels | output | Half the output and down, so the glow is as wide as at native scale |
| Contact shadows' skipped pixel and slope bias | render | They keep a surface from shadowing itself over one texel of the prepass, which has the render size. The ray's length is in metres |
| Specular antialiasing | render | It widens a highlight by how much the normal turns over one *shaded* pixel, and those are larger |
| Reflections' stride | render | At least one prepass texel a step. `MaxSteps` then reaches further over the screen |
| Froxel tiles, occlusion tiles, TAA's jitter | render | They divide or move the pixels that are drawn |

### What it saves

RX 6900 XT, the benchmark's field, GPU time against native scale; [the benchmark README](../Paradise.Rendering.Pbr.Benchmarks/README.md#render-scale-654)
has the milliseconds and the commands.

| Scene, output | Backend | 1.5x | 1.7x | 2x |
| --- | --- | ---: | ---: | ---: |
| One sun, 1920x1080 | D3D12 | −8% | −13% | −19% |
| One sun, 1920x1080 | Vulkan | −9% | −13% | −19% |
| One sun, 3840x2160 | D3D12 | −16% | −19% | −22% |
| One sun, 3840x2160 | Vulkan | −15% | −19% | −22% |
| Everything, 1920x1080 | D3D12 | −31% | −36% | −44% |
| Everything, 1920x1080 | Vulkan | −25% | −31% | −38% |
| Everything, 3840x2160 | D3D12 | −40% | −47% | −54% |
| Everything, 3840x2160 | Vulkan | −38% | −44% | −50% |

The stretch itself takes 0.04 ms at 1080p and 0.15 to 0.19 at 2160p (Vulkan).

Memory of the textures a frame writes, shadow maps and probe atlases included, for the small scene of `RenderScaleTests`:

| Output | Effects | 1x | 1.5x | 1.7x | 2x |
| --- | --- | ---: | ---: | ---: | ---: |
| 1920x1080 | none | 140 MiB | 117 | 110 | 103 |
| 1920x1080 | all | 433 MiB | 356 | 340 | 324 |
| 3840x2160 | none | 370 MiB | 275 | 247 | 220 |
| 3840x2160 | all | 1,472 MiB | 1,166 | 1,101 | 1,037 |

These are sizes times bytes a texel, not what a driver allocates. The stretch's target, 16 MiB at 1080p and 63 at 2160p, is in them.

### The filter

Catmull-Rom over 4x4 texels, limited to the range of the nearest four so that it cannot ring around a highlight. Against bilinear,
looking at both, it keeps edges and shading visibly crisper at 1.5x and 2x. On the benchmark's field at 1080p it is also nearer to
the native frame (28.7 dB against 28.1 at 1.5x, 27.3 against 26.6 at 2x), for 0.03 ms more at 2160p (0.146 against 0.117 ms
in a light scene, RX 6900 XT, Vulkan).

It filters linear HDR before exposure, so at an edge between very bright and dark the bright side wins and the step
stays hard. Weighting the texels by brightness softens that and measured 1.2 dB better, but such a weight is a curve over absolute
HDR values: it would treat a dim scene and a bright one differently and dim small highlights before bloom sees them.

Edges are as coarse as the render size makes them. With `scene.Taa` on, TAA resolves at the render size and its result is
stretched. FXAA sees the stretched picture, whose steps are wider than the ones it looks for, so it does less than at native scale.

## A game's own features and shaders

At native scale nothing changes and nothing needs to be done. At a lower scale:

- **`Resize(width, height)`, `frame.Width` and `frame.Height` are the size of the scene's color where the feature was added.** One
  added before `PbrFeatureOrder.Upscaling` is told the render size; one at or after it, or with no order, the output size. A feature
  that makes its targets from them and reads `PbrResults.SceneColor` is right on either side without a change.
- **A feature with no order whose passes draw into the scene** (`RenderPassEvent` before `BeforePost` + 5) is the exception: it is
  told the output size. Add it at an order before `Upscaling`, or use `frame.RenderSize`.
- **Depth, normals and motion stay at the render size** after the stretch. A later pass reads them by UV or with `frame.RenderSize`,
  never with its own pixel's coordinates, and cannot attach `PbrTargets.Depth` beside an output-size color: attachments of one pass
  have one size. Draw what must be tested against the scene's depth before `Upscaling`.
- **`PbrTargets.Hdr` is the render-size scene**, also after the stretch. Read the current color from `PbrResults.SceneColor`.
- `SceneColorCaptureFeature.View` has the render size and is replaced when the scale changes: `ViewChanged` is raised as for a resize,
  but at the start of a frame, inside `RenderFrame`. A material bound with `MaterialTarget` follows by itself.
- **Material shaders** run at the render size: `SV_Position` and `ssao.screen` are in render pixels and agree with each other. A
  length meant in pixels of the screen is multiplied by `frame.aaSettings.w`, render pixels per output pixel, which is 1 at native scale.
- Textures are still sampled for the render size, so they get softer with the scale.

## Replacing the stretch

`UpscalingFeature` owns one `IUpscaler`. It gets `UpscalingInputs` (color, reversed depth, motion where the frame has it, the
camera's jitter in render pixels, both sizes), declares its passes, and returns the output-size color, which becomes
`PbrResults.SceneColor`. `PlainStretch` is the only one.

## Tests

`RenderScaleTests` needs no GPU. It draws a frame with everything on at 1279x719 and 1.5x and holds every target, every pass's
reads and writes, and every uniform buffer with a frame size in it to its side. A new target, or a new buffer that holds a size, fails
until it is listed. `RenderScaleGpuTests` compares 23 kinds of frame at 1.5x and 2x with the native one, averaged over 16x16 blocks: they
differ by less than 0.5 of 255 on average and 16 at worst. `PARADISE_RENDER_SCALE_ARTIFACTS=<directory>` saves the images.
