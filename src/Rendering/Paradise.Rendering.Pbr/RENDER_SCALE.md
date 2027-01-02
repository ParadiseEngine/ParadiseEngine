# Render scale

Draws the scene at fewer pixels than the output has and rebuilds the output from several frames (#654). It saves the passes whose cost
follows the pixels, and pays for it with motion vectors and passes of its own: [what it saves](#what-it-saves) says when that is worth it.

```csharp
scene.Upscaling.Scale = PbrUpscaling.Quality;                     // or any value from 1 to 4
scene.Upscaling.Filter = PbrUpscalingFilter.PlainStretch;         // each frame by itself; Temporal is the default
```

| `Filter` | What it does | Choose it for |
| --- | --- | --- |
| `Temporal` (default) | Jitters the camera and gathers the samples of several frames at the output size. It takes temporal antialiasing's place, whether `scene.Taa` is on or not | Anything that would use TAA |
| `PlainStretch` | Stretches each frame by itself. `scene.Taa` then resolves at the render size before it | Light frames, and scenes ruled by materials that move without their geometry |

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
- `Temporal` needs the `rendering.motionVectors` and `rendering.scene` switches. Where either is off the frame is stretched, without jitter.
  `rendering.temporalAntiAliasing` does not switch it.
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
| Motion vectors, the jitter, TAA's resolve and history, the upscaler's `Upscaling.Prepare` | The upscaler's `Upscaling.Resolve` and its color history; bloom's chain |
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
| Froxel tiles, occlusion tiles, the jitter | render | They divide or move the pixels that are drawn |

### What it saves

AMD Radeon RX 6900 XT, the benchmark's field, GPU time; [the benchmark README](../Paradise.Rendering.Pbr.Benchmarks/README.md#render-scale-654)
has the milliseconds and the commands.

**The temporal upscaler**, against native scale with TAA, and against native scale without it:

| Scene, output | Backend | 1.5x | 1.7x | 2x |
| --- | --- | ---: | ---: | ---: |
| One sun, 1920x1080 | D3D12 | −7%, +19% | −11%, +15% | −19%, +5% |
| One sun, 1920x1080 | Vulkan | −9%, +22% | −13%, +16% | −20%, +8% |
| One sun, 3840x2160 | D3D12 | −6%, +32% | −9%, +26% | −14%, +19% |
| One sun, 3840x2160 | Vulkan | −10%, +36% | −14%, +29% | −19%, +23% |
| Everything, 1920x1080 | D3D12 | −29%, −25% | −36%, −32% | −43%, −40% |
| Everything, 1920x1080 | Vulkan | −24%, −15% | −30%, −22% | −37%, −29% |
| Everything, 3840x2160 | D3D12 | −38%, −36% | −45%, −43% | −52%, −51% |
| Everything, 3840x2160 | Vulkan | −35%, −29% | −42%, −36% | −48%, −43% |

Where it stops saving:

- **Against native scale with TAA**, which also draws motion vectors, it breaks even in the light scene at about 1.3x at 3840x2160 (D3D12 at 1.3x, Vulkan
  between 1.2x and 1.3x) and 1.2x at 1920x1080 (D3D12 at 1.2x, Vulkan between 1.1x and 1.2x). At 1.1x it costs more.
- **Against native scale without TAA** it adds 1.9 to 2.0 ms at 1.5x and 1.6 to 1.7 ms at 2x to what the smaller frame costs at 3840x2160, and 0.7 to 0.9 ms at 1920x1080, motion vectors included. So
  the part of the native frame that follows the pixels must be larger than about 3.4 ms (1.5x) or 2.3 ms (2x) at 3840x2160, and 1.6 or 1.0 ms at 1920x1080. With
  one sun it is not, and no scale measured here saves anything.

The two passes of its own take about 1.05 ms at 3840x2160 from 2560x1440 on both backends, and about 0.2 ms at 1920x1080. A frame in which every pixel starts anew, after a cut,
takes about 0.3 ms more at 3840x2160 on D3D12 and 0.2 on Vulkan (measured before the last changes to the first pass).

**The plain stretch**, against native scale, both without TAA:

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

Memory of the textures a frame writes, shadow maps and probe atlases included, for the small scene of `RenderScaleTests`. The plain stretch's rows are
without TAA; the upscaler's have TAA at native scale, which it replaces below:

| Output | Effects | Filter | 1x | 1.5x | 1.7x | 2x |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| 1920x1080 | none | Plain stretch | 140 MiB | 117 | 110 | 103 |
| 1920x1080 | none | Temporal | 212 MiB | 164 | 150 | 137 |
| 1920x1080 | all | Plain stretch | 385 MiB | 335 | 324 | 312 |
| 1920x1080 | all | Temporal | 433 MiB | 372 | 356 | 340 |
| 3840x2160 | none | Plain stretch | 370 MiB | 275 | 247 | 220 |
| 3840x2160 | none | Temporal | 655 MiB | 465 | 409 | 354 |
| 3840x2160 | all | Plain stretch | 1,282 MiB | 1,082 | 1,035 | 990 |
| 3840x2160 | all | Temporal | 1,472 MiB | 1,230 | 1,164 | 1,100 |

These are sizes times bytes a texel, not what a driver allocates. The stretch's target, 16 MiB at 1080p and 63 at 2160p, is in them. The upscaler
holds 16 bytes an output pixel (two RGBA16F color histories, whose alpha counts the samples of each pixel) and 24 a render pixel (two RGBA16F of surfaces, one of
prepared motion): 127 and 84 MiB at 3840x2160 and 1.5x, beside the motion vectors' 12 bytes a render pixel. So against a native frame without TAA it can take more memory, not less.

## The temporal upscaler

It is temporal antialiasing ([ANTIALIASING.md](ANTIALIASING.md)) whose history has the output's size. `UpscalingFeature` shifts the camera by less than a
render pixel each frame, over `8 x output pixels / render pixels` positions of a Halton sequence: 18 at 1.5x, 32 at 2x. Two compute passes follow.

**`Upscaling.Prepare`** (`upscalePrepare.slang`), for each render pixel:

- Takes the motion of the nearest surface in the 3x3 pixels around, so that a silhouette carries its own motion. The jitter's change is
  taken out of it: the history has no jitter.
- The sky has no motion vector and moves by the camera's rotation. A blended surface has none either, and is taken to stand still in the world.
- Rejects the history where something *nearer* covered all 3x3 pixels there before. Something farther does not count: a post thinner than a render pixel is missed by
  some frames, and its history would be thrown away each time.
- Rejects it where the pixel's motion differs by more than one to three output pixels from what any of the 3x3 pixels had there before, or where one of them was blended and nothing blended is near
  any more. Beside a moving edge a pixel takes the edge's motion and some of its color, which would stay on the wall once the edge has gone.
- Looks for what changes without moving: each sample is held against the history at the sample's own place. A single frame cannot tell a change from a thin line that the
  jitter met or missed, but over some frames those cancel out.

**`Upscaling.Resolve`** (`upscale.slang`), for each output pixel:

- Gathers the nine render samples around, each weighted by `exp(-4 d²)`, `d` its distance from the pixel's centre in output pixels.
- Reads the history with a Catmull-Rom filter and averages by weight: the history counts as the samples it holds, at most
  `HistoryWeight / (1 - HistoryWeight)` of them (9 by default), so that a new pixel converges fast and a settled one hardly changes. A moving pixel keeps
  up to 0.6, because every frame of motion filters the history again.
- **The clamp.** Bounds from nine samples that lie farther apart than the output's pixels erase what is thinner than they can see: with a full clamp everywhere the still scene's error below ends at
  8.2 instead of 5.3 (1.5x), with 48% of the reference's contrast between neighbours instead of 82%. So a pixel that has gathered 15 to 40% of the most samples is let out of the clamp, as far as it moves less than
  4 output pixels a frame and nothing there is in doubt. Elsewhere the clamp is full. It moves a color towards the mean and not each channel by itself, which can
  make a hue that no sample has.
- Where there is less than half a sample of history it fills up with the plain stretch's filter, at the jittered place. So an uncovered surface starts as
  smooth as the stretch.
- Rounds to half floats by chance and right on average. A store cuts the rest off, which the history would add up: 0.6 of 255 too dark.
  What is stored is a whole multiple of the half float's step and an eighth of a step more: where `exp2` is a hair short, as on
  GitHub's macOS runners, the bare multiple lies under its half float and is cut down to the one below, and the picture is as dark
  as without the rounding. The macOS GPU lane, which only a release or a run by hand has, is where that shows. The sum stops
  at the most a half float holds, as anything above it counts as a broken pixel and is stored as black.

Blending is in linear HDR, as in TAA, and the clamp in luminance-compressed YCoCg.

`scene.Taa`'s `HistoryWeight`, `DepthThreshold` and `VarianceGamma` apply to it too, also where `Enabled` is false. `JitterScale` does not: it needs all its positions. It starts over at
a camera cut (`TemporalHistoryVersion`), a resize, a change of scale, filter, scene or those settings, a switched feature, and where the motion vectors were reset. A dropped frame changes nothing.
`UpscalingFeature` has `HistoryReady`, `JitterPixels` and `ResetHistory()`.

### How good it is

Root mean square error, of 255, against a supersampled picture of the same frame, and in the last column the change of that error from one frame to the next.
640x360, RX 6900 XT, D3D12; Vulkan is within 0.9 of every error. `UpscalingReportTests` prints it.

**A still scene** with a fence, glass, emitters 50 times as bright as white and a detailed wall, after so many frames:

| | 1 | 4 | 8 | 16 | 32 | 64 | flicker |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Native, no TAA | 9.6 | 9.6 | 9.6 | 9.6 | 9.6 | 9.6 | 0 |
| Native, TAA | 9.4 | 10.1 | 11.1 | 11.1 | 11.1 | 11.1 | 12.4 |
| Plain stretch, 1.5x | 11.4 | 11.4 | 11.4 | 11.4 | 11.4 | 11.4 | 0 |
| **Temporal, 1.5x** | 11.1 | 8.5 | 6.6 | 5.6 | 5.4 | 5.3 | 3.0 |
| Plain stretch, 2x | 12.8 | 12.8 | 12.8 | 12.8 | 12.8 | 12.8 | 0 |
| **Temporal, 2x** | 12.8 | 9.5 | 8.9 | 7.3 | 6.2 | 6.0 | 2.8 |

Against **native TAA's own picture**, the mean of its last eight frames, the error at 1.5x is 10.1, 6.4, 6.3, 6.9, 7.1 and 7.2, and the plain stretch's is 10.4. At 2x it is 11.0, 6.5, 5.8, 6.0, 6.6 and
6.8 against 11.4. It rises again because the two do not go to the same picture: TAA at native scale keeps its history in the *jittered* frame, so its
picture moves with the jitter, which is the flicker of 12.4 above, and it is farther from the supersampled one than a frame without it.

**In motion**, mean error over the last 32 of 64 frames, at 640x360:

| | Native, TAA | Stretch 1.5x | Temporal 1.5x | Stretch 2x | Temporal 2x |
| --- | ---: | ---: | ---: | ---: | ---: |
| A thin fence, the camera sliding past | 8.6 | 10.0 | 7.6 | 11.1 | 8.5 |
| A ball crossing at 12 pixels a frame | 5.1 | 4.5 | 3.5 | 5.5 | 4.7 |
| A slow pan over fine texture | 4.7 | 4.1 | 3.4 | 5.3 | 4.4 |
| Glass, still and moving | 5.0 | 4.2 | 3.1 | 5.4 | 4.2 |
| Small bright emitters, hardly moving | 7.9 | 9.2 | 6.3 | 10.2 | 7.1 |
| A light sweeping over a wall | 4.0 | 3.3 | 2.6 | 4.0 | 3.4 |
| A wall moved by a vertex hook or a skin | 4.4 | 4.2 | 3.2 | 5.4 | 4.2 |
| A texture moving on a still wall | 5.2 | 4.2 | 4.3 | 5.2 | 4.8 |

Behind the ball 2.8 of 255 of its red is left one frame later and none after two, at 1.5x; the plain stretch leaves 3.2, and then none.

**At a display's sizes**, the 40th frame, at 1.5x:

| | 1080p: native TAA | stretch | temporal | 2160p: native TAA | stretch | temporal |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Still | 9.1 | 6.9 | 4.3 | 7.3 | 4.8 | 3.2 |
| Fence | 8.6 | 6.5 | 5.7 | 7.0 | 4.5 | 4.1 |
| Ball | 6.7 | 4.1 | 3.2 | 5.9 | 3.4 | 2.6 |
| Slow pan | 6.4 | 4.2 | 4.2 | 5.7 | 3.5 | 3.3 |
| Glass | 6.5 | 4.0 | 3.0 | 5.7 | 3.3 | 2.5 |
| Emitters | 7.5 | 5.9 | 5.5 | 6.4 | 4.3 | 4.1 |
| Moving texture | 9.0 | 4.1 | **6.1** | 9.0 | 3.4 | **3.8** |

### What looks bad

- **A texture that moves while its geometry stays** (a sign, a screen, flowing water). Nothing says that it moves. The upscaler finds out some frames late, and only in part: fine lines
  blur or come and go in patches, at 2x and at small outputs most of them are lost. This is where the plain stretch is better. A material will be able to say so with the reactive mask, a later step of #654.
- **Blended surfaces.** They write no motion, so a moving pane or a particle is taken to stand still: it keeps at most 30% of the samples and always the full clamp. They look better than the
  plain stretch does, but lines behind or in front of glass stay as broken as the render size makes them. What a moving pane leaves starts anew, but
  for one frame a strip about a render pixel wide beside its edge still shows it: that frame cannot tell it from a still pane's edge under the jitter.
- **Motion is softer** than a still picture, and softer than the plain stretch: a slow pan at 2160p keeps 75% of the supersampled picture's contrast between neighbours and the stretch 80%.
- **Specks beside thin things in motion, and dotted edges on fine texture that moves slowly**, at 2x most of all: a moving pixel keeps few samples, and each of them shows.

### The plain stretch's filter

Catmull-Rom over 4x4 texels, limited to the range of the nearest four so that it cannot ring around a highlight. Against bilinear,
looking at both, it keeps edges and shading visibly crisper at 1.5x and 2x. On the benchmark's field at 1080p it is also nearer to
the native frame (28.7 dB against 28.1 at 1.5x, 27.3 against 26.6 at 2x), for 0.03 ms more at 2160p (0.146 against 0.117 ms
in a light scene, RX 6900 XT, Vulkan).

It filters linear HDR before exposure, so at an edge between very bright and dark the bright side wins and the step
stays hard. Weighting the texels by brightness softens that and measured 1.2 dB better, but such a weight is a curve over absolute
HDR values: it would treat a dim scene and a bright one differently and dim small highlights before bloom sees them.

Edges are as coarse as the render size makes them. With `scene.Taa` on, TAA resolves at the render size and its result is
stretched, which is not what the temporal upscaler does. FXAA sees the stretched picture, whose steps are wider than the ones it looks for, so it does less than at native scale.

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

- The scene's color after the temporal upscaler is also the next frame's history, and its **alpha is not 1** but the samples each pixel has gathered. Read it, and do not draw into it.

## Another upscaler

`UpscalingFeature` chooses between `IUpscaler`s: `TemporalUpscaler` and `PlainStretch`. It owns what every temporal one needs, the jitter, the resets and dropped
frames, and gives `UpscalingInputs`: color, the opaque scene's reversed depth, motion and the depth of what wrote it (blended surfaces included), the camera's jitter in render pixels, whether the
history may be read, and both sizes. An upscaler declares its passes and returns the output-size color, which becomes `PbrResults.SceneColor`. `PbrContext.TemporalUpscaling` is decided
once a frame, before any feature prepares, so that TAA and the upscaler never both jitter.

## Tests

`UpscalingTests` (no GPU) has when the temporal upscaler runs, what starts it over and dropped frames. `UpscalingGpuTests` compares its pictures with supersampled ones over sequences, on both
draw paths, with skinned meshes, vertex hooks and odd sizes. `UpscalingReportTests` measures the tables above and saves pictures where `PARADISE_UPSCALING_REPORT` names a directory.

`RenderScaleTests` needs no GPU. It draws a frame with everything on at 1279x719 and 1.5x and holds every target, every pass's
reads and writes, and every uniform buffer with a frame size in it to its side. A new target, or a new buffer that holds a size, fails
until it is listed. `RenderScaleGpuTests` compares 23 kinds of frame at 1.5x and 2x with the native one, averaged over 16x16 blocks: they
differ by less than 0.5 of 255 on average and 16 at worst. `PARADISE_RENDER_SCALE_ARTIFACTS=<directory>` saves the images.
