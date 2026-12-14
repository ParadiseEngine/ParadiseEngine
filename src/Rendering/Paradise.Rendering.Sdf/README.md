# Paradise.Rendering.Sdf

A renderer for scenes described as signed distance fields: a list of analytic shapes combined
with smooth CSG and sphere-traced per pixel. It is a path of its own beside
`Paradise.Rendering.Pbr`, depending only on `Paradise.Rendering`; it draws no meshes and shares
no shaders, targets or scene types with the PBR renderer.

```csharp
using var sdf = new SdfRenderer(backend, switches, width, height);

var scene = new SdfScene
{
    Camera = new SdfCamera
    {
        View = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY),
        Projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, sdf.AspectRatio, 0.1f, 100f),
    },
};
scene.Shapes.Add(SdfShape.Plane());
scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 1f, 0f), 1f) with
{
    Material = new SdfMaterial(new Vector3(0.9f, 0.25f, 0.2f), Roughness: 0.35f),
});
scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(1.3f, 0.6f, 0.4f), new Vector3(0.6f), cornerRadius: 0.08f) with
{
    Smoothness = 0.35f, // melts into the sphere over 35 cm
});
scene.Shapes.Add(SdfShape.Sphere(new Vector3(0.35f, 1.45f, 0.85f), 0.45f) with { Operation = SdfOperation.Subtraction });
scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f) });

sdf.RenderFrame(scene); // once per frame, on the render thread
```

## The field

`SdfShapeKind` offers sphere, box, capsule, cylinder, torus, plane, round cone (two spheres of
different radius joined along their tangents, for limbs and tapers) and revolved rectangle (a
rounded rectangle turned about the shape's axis at an offset: a ring, washer, disc or drum);
`SdfShape.Size` holds each kind's local dimensions. Shapes fold in list order: each combines with everything before it through
its `Operation` (union, subtraction, intersection), so a subtraction carves the earlier shapes and
none of the later ones. `Smoothness` is the blend radius in world units; zero gives a hard edge. A
union or intersection blends the two materials across that radius, while a subtraction leaves the
carved surface with the material it had.

A transform may rotate, translate and scale uniformly. Shear and non-uniform scale are rejected
with `ArgumentException`: a distance survives only a similarity transform, and anything else makes
the marcher step through surfaces. Stretch a shape through its `Size` instead.

The scene holds at most `SdfRenderer.MaxShapes` (65,536) shapes and `SdfRenderer.MaxLights`
(256) lights. Their buffers start at 256 shapes and 8 lights and double when a scene outgrows them,
so a scene within those sizes never reallocates. How cost grows past a few hundred shapes is under
Cost below.

## Cost

A pixel costs a few dozen samples of the field whatever it shows: the march to the surface, a
march toward each shadow-casting light, one fold for the normal and material, and the taps for
ambient occlusion. What
the scene controls is how much each sample costs:

- Up to 1,024 shapes, each eye ray and shadow ray finds the shapes it can come near once, and
  then samples only those, at most 32; a ray near more than that samples the whole list. Up to
  64 shapes it tests every shape's bounding sphere; past that it walks a bounding hierarchy over
  them, built on the CPU each frame, which finds the same shapes while testing only those near
  its path. It then tests the box around each shape whose sphere it passes, so long, thin shapes
  cost no more than compact ones.
- Past 1,024 shapes a sample reads no ray's selection but the list of its cell in a grid over
  the scene, about five shapes, so no ray is ever limited to 32: a ray that crosses a crowded
  field from eye height passes far more than that, and through the selection it would fold every
  shape at every sample. See Large scenes below.
- `Smoothness` widens that test. A shape is kept by any ray within 2.5 times the largest blend
  radius that can reach it: its own, or that of a later blending shape near enough to blend with
  it, through chains of such shapes. Large blend radii are selected by more rays, as are shapes
  near them; a hard shape far from every blend is not.
- An intersection is kept by every ray, since it removes whatever lies outside it.
- `AmbientOcclusionReach` widens the eye ray's test by twice the reach. On the garden a reach of
  0.5 m cost 15% more per frame than the default 0.13 m, and 1.3 m 47%.
- A union plane joins a ray only where the ray reaches it or passes a shape that could blend
  with it, so open ground costs one step instead of a march down to it. Planes with another
  operation, and planes that blend with each other, are sampled throughout.

Measured at 1920×1080 on a Radeon RX 6900 XT, by replaying the compiled shaders through
wgpu-native's OpenGL backend (Mesa over D3D12) rather than through the engine's Dawn backend.
`Paradise.Rendering.Sdf.Benchmarks` measures scenes of the same kinds through the engine's own
backend and compares the images two builds draw; its README has its figures for the same GPU.
Direct light and sky ambient only, none of the optional lighting below:

| Scene | ms/frame |
| --- | --- |
| 12 shapes, mostly blended, two shadowed lights | 4.2 |
| 16 shapes on a ground plane, same lights | 3.2 |
| 64 shapes | 4.2 |
| 128 shapes | 5.6 |
| 256 shapes | 8.7 |

Cost is linear in pixels: the first scene takes 2.2 ms at 1280×720 and 14.7 ms at 3840×2160.
Shadows are about half of a frame. Selecting per ray is what keeps the larger scenes affordable;
with every sample walking the list, 256 shapes took 151 ms.

Through the engine's Dawn backend on the same GPU (the benchmark's `shapes64` to `shapes4096`,
1920×1080), with the list each ray walked before the hierarchy for comparison:

| Shapes | ms/frame | with the list |
| --- | --- | --- |
| 64 | 4.9 | 4.8 |
| 256 | 5.8 | 9.8 |
| 1,024 | 6.1 | 30.7 |
| 4,096 | 8.5 | 134 |

Packing the scene, its blend margins and the hierarchy is CPU work on the render thread, about
1.2 ms for 1,024 shapes on an i5-12400. A frame whose shapes are byte for byte those of the frame
before skips it, and uploads nothing of them.

GPU ms in the tables below is the benchmark's pass sum (`Pass sum ms` in its output since #526). On the
Vulkan backend, where most of them were measured, an SDF frame's passes run one after another on one
queue and each pass's interval begins when the work before it has finished (#486): the intervals do not
overlap, so the sum is at most the frame's GPU time. It is not a frame time on other backends (#487).

### Large scenes

Past 1,024 shapes the frame runs programs of their own, whose samples fold the list of their cell
in a uniform grid of shape lists, built on the GPU whenever the scene changes. A cell lists, in fold order, the shapes whose
bounds and blend margin come within a guard of half a cell of it, with the planes and
intersections every ray keeps; a cell is half a shape's mean grown diameter wide. A sample
answers no more than its cell's clearance from every shape it left out, so a step never reaches
one and a shadow is never lighter for it; a march toward a surface steps as far as the ray
stays within that clearance of its cell, and empty cells count their distance to the nearest
listed one. The grid's code lives only in those programs: present in the others it cost every
small scene a quarter of its frame.

Each list is then pruned to what its fold needs within the cell (Barbier et al., "Lipschitz
Pruning", EG 2025, for a fold in list order). Every shape is 1-Lipschitz, so throughout a cell it
lies within the cell's half-diagonal of its distance at the center, and the blends equal their
hard operations a blend radius apart: a shape that changes the fold nowhere in the cell is
dropped, and so is everything before one that is the whole fold throughout it. The result is
exact, for distance and material; it shortens crowds' lists by about a fifth, and their GPU time
by 11–14%. Where the fold at a cell's center lies outside its shapes and more than twice the
half-diagonal from their surface, every point of the cell is at least that less the half-diagonal
from them: the cell answers that bound for its listed shapes instead of folding them (the paper's
far field), 2–4% more on crowds.

The CPU chooses the grid, writes its header and the planes and intersections every list keeps,
and uploads each bounded scene shape's grown sphere and list entry. One compute pass before the
frame's first trace (`Shaders/sdfGridBuild.slang`) places every instance's shapes, counts the cells
each sphere reaches, sums where each list starts, writes and sorts the lists (entries number the
fold order), counts the empty cells' clearance, and prunes; it runs only on frames whose scene
changed.

The benchmark's `street` scenes look across fields of 4,096 to 65,536 shapes from eye height;
through the hierarchy the first took 1,946 ms a frame, since 8% of its rays passed more than 32
shapes, and the larger ones lost the device. Through the grid (Vulkan backend, RX 6900 XT,
1920×1080):

| Scene | GPU ms | ms/frame, still | ms/frame, every shape moving |
| --- | --- | --- | --- |
| `street4096` | 4.7 | 5.3 | 6.0 |
| `street16384` | 5.1 | 5.9 | 8.3 |
| `street65536` | 6.4 | 7.6 | 18.3 |
| `shapes4096` (from above) | 3.8 | 4.3 | 6.0 |

GPU time hardly grows with the count. A scene that moves all its shapes each frame rebuilds its
grid every frame: 1.3 ms of GPU time for 65,536 shapes, where the CPU took 26 ms; what remains of
the moving frame is packing the shapes on the CPU and uploading them, most of it finding each
shape's blend margin, which follows the list from its end. One whose shapes stand still builds it
once.

A scene that moves only some of its shapes and instances packs only those again (#493). The
frame finds what differs byte for byte from the last frame, packs it, and follows the blend
margins it changes. Only a shape before a moved blend, near where the blend was or where it is now,
can change, and through it the shapes before it. They come out as the whole pass finds them, to
the bit. The frame uploads only those shapes and instances. It plans the grid by updating the
bounds, the radii's sum and each item's box of cells for what moved, and uploads only the moved
items; the GPU patches the grid rather than building it again (below). Past an eighth of the
scene, or when a blend radius or a bound changes, the frame packs everything. With `--moving-share` (Vulkan backend, RX 6900 XT,
1920×1080; ms/frame, before → after):

| Scene | still | 1% moving | 10% moving | all moving |
| --- | --- | --- | --- | --- |
| `street65536` | 6.5 | 21.4 → 9.3 | 20.4 → 12.7 | 20.5 → 20.4 |
| `crowd3072` | 12.0 | 34.7 → 18.4 | 36.6 → 33.3 | 35.7 → 33.2 |
| `crowd3072-instanced` | 10.6 | 14.6 → 12.3 | 14.3 → 12.4 | 13.5 → 13.8 |
| `crowd65536-instanced` | 23.7 | 50.7 → 33.0 | 51.8 → 35.9 | 51.4 → 51.3 |

The images are those of a full repack, byte for byte. A shape's margin is the largest of its own
and those blends carry to it, so a moved blend changes one only by carrying it more than it has,
or by no longer carrying what was its largest; only those are found again. At 1% moving
`crowd3072` finds 503 margins again for its 503 moved shapes, where it found 2,666.

The switch `rendering.sdfParallelMargins` (`SdfField.ParallelMargins`, off by default) finds
margins on several threads as well: the whole pass from 16,384 shapes, a slab of the scene a
thread, each slab's blends from its own and then those near a slab's edge again from all; and, for
many moved shapes, their packing and the margins of those that do not blend. The margins are the
same either way, so it may be flipped between any two frames. It pays where the CPU bounds the
frame, as far as free cores allow. `SdfField.Set` alone (`--cpu true`, i5-12400, ms; main, off, on):

| Scene | all moving | 10% moving | 1% moving |
| --- | --- | --- | --- |
| `crowd3072` | 11.8, 11.2, 7.0 | 13.8, 7.5, 6.8 | 2.1, 1.0, 1.0 |
| `street65536` | 7.5, 7.6, 4.9 | 2.5, 2.5, 1.7 | 0.53, 0.51, 0.53 |
| `crowd512` | 1.8, 1.8, 1.8 | 1.9, 0.8, 0.8 | 0.26, 0.10, 0.10 |
Images through the grid match the hierarchy's but at silhouettes, where a ray can land on one
shape or its neighbor: 0.08% of `street4096`'s pixels moved more than 32 levels.

On the GPU too, a frame that moves part of the scene lists again only the cells its moved items
reached or reach (#493). A scene that moves in part keeps every cell's whole list, before
pruning, in a buffer of its own beside the pruned one, at the same place, and each listed cell's
slot leaves room for a few more entries. A patch notes where each moved item was, places it
anew, and marks the cells either sphere reaches; each marked cell keeps the entries of its whole
list that did not move, merges in the moved items that reach it now, in fold order, and prunes
the result. A list that outgrows its slot, or a cell that had none, takes a new one from an arena
past the lists, and where a cell turns empty or listed the empty cells' clearance is counted
again. Every list comes out entry for entry as a build would make it, so the frame draws the same
image. When the arena runs out, the build's passes, which a patch also dispatches and which return
at once otherwise, build the grid again in the same frame; a frame whose grid changes its cells,
which moves a plane or an intersection, or which moves more than an eighth of the items builds it
too. Keeping the whole lists doubles the grid's memory, for scenes that move in part only.

GPU ms, Vulkan backend, RX 6900 XT, 1920×1080, building every frame → patching:

| Scene | still | 1% moving | 10% moving | all moving |
| --- | --- | --- | --- | --- |
| `street65536` | 5.19 | 6.58 → 5.48 | 6.63 → 6.17 | 6.58 → 6.60 |
| `crowd3072` | 10.80 | 13.35 → 11.33 | 13.33 → 12.47 | 13.38 → 13.43 |
| `crowd3072-instanced` | 10.15 | 11.82 → 10.48 | 11.83 → 10.84 | 11.85 → 11.88 |
| `crowd65536-instanced` | 20.29 | 27.87 → 21.06 | 27.91 → 23.62 | 27.87 → 27.83 |

The images are byte-identical to building every frame. A patch costs 0.3–0.8 ms at 1% moving,
where the build took 1.4–7.6 ms; about 0.15 ms of it is the build's passes returning at once.

A second grid for the moving items alone, which every sample would look up as well, was measured
first and dropped: the lookup cost every frame 6–12% of its GPU time, still frames included, and a
blend between a moving shape and a still one needs the two lists merged in fold order.

A moving scene keeps its grid's cells while it can (#493). A figure walking at a crowd's edge
moved the grid's origin, and copied figures that walk change their neighbors' blend margins, so
the sum of radii that sizes the cells; either built the whole grid. A plan that follows the last
now keeps the last grid's box while the items stay inside it, pads a new one by 2% of each axis
when one leaves, and keeps the cell width while the items' sizes ask for one within 2% of it. A
still scene, and one that moves inside its bounds, keeps the exact fit, so its frames are
byte-identical to before. Moving frames are exact on their cells, but rays step through other
cells: on the walking crowds below, 0.23–0.40% of pixels moved more than 8 levels, along
silhouettes and shadow edges. Frames built of 120 and GPU ms (Vulkan backend, RX 6900 XT,
1920×1080, medians of 3 runs), figures walking at 1.4 m/s, before → after:

| Scene | 1% walking | 10% walking |
| --- | --- | --- |
| `crowd3072` | 106 → 1 built, 13.41 → 11.24 | 120 → 1 built, 13.45 → 11.47 |
| `crowd3072-instanced` | 88 → 1 built, 11.71 → 10.69 | 92 → 1 built, 11.60 → 10.77 |
| `crowd65536-instanced` | 57 → 1 built, 21.4 or 29.1 → 21.2 | 65 → 1 built, 28.89 → 24.23 |

With 57 of 120 frames built, the median of `crowd65536-instanced` at 1% falls among the patched
frames (21.4 ms) or the built ones (29.1 ms) from run to run.

### Where eye rays start

In a grid scene, rays that look far take many samples: 30 to 38 on average in the `street`
scenes, and 41 to 49 for the sky, which a ray reaches only by walking the grid's empty cells
(#493). Before the scene pass, `SdfConeFeature` (`rendering.sdfCone`, on by default) marches
one beam for each 8×8 tile of pixels: the tile's centre ray, widened to hold every eye ray of
the tile and a pixel around it, jitter included. The beam steps only as far as every point of it
stays a hit threshold clear of the field, by the field's Lipschitz bound for the cell's shapes
and by the cell's clearance for the rest, at most 32 samples. Each pixel of the tile starts its
ray where its beam stopped, and a tile whose beam reached the far end is sky without a sample.
No ray starts past a surface it would have hit. The scene pass runs programs of their own in
those frames (`*Cone`), so a frame without the prepass runs exactly what it always did.

Eye-ray samples per pixel fall to 6–9 in the `street` scenes and the crowds, and GPU time with
them (Vulkan backend, RX 6900 XT, 1920×1080, the prepass included):

| Scene | GPU ms, `rendering.sdfCone` off | on | prepass |
| --- | --- | --- | --- |
| `street4096` | 4.70 | 3.88 (−17%) | 0.15 |
| `street65536` | 6.34 | 5.16 (−19%) | 0.19 |
| `shapes4096` | 3.79 | 3.71 (−2%) | 0.13 |
| `crowd3072` | 11.34 | 10.73 (−5%) | 0.35 |
| `crowd65536-instanced` | 24.95 | 22.76 (−9%) | 0.60 |

What it changes in the image: a ray that starts beside a surface converges to a point elsewhere
within its hit threshold than one that marched from the eye, which moves the shading of
silhouette and edge pixels, 1–2.4% of them by more than 2 levels; and rays that ran out of
`SdfTracing.MaxSteps` near the horizon, and showed sky, now reach the distant shapes there (up
to 0.25% of pixels). Turn `rendering.sdfCone` off for the march from the eye. Scenes the grid
does not serve never run it: their rays select their own shapes, and take few samples.

### Instances

Repeated content, a crowd's figures or a street's trees, can be defined once and placed many
times. `SdfScene.Groups` holds shape groups, each in a space of its own, and `SdfScene.Instances`
places them, each by a group index and a rotation, translation and uniform scale:

```csharp
var tree = new SdfShapeGroup();
tree.Shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0f, 1f, 0f), 0.12f, 1f) with { Material = bark });
tree.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 2.3f, 0f), 0.8f) with { Smoothness = 0.25f, Material = leaves });
scene.Groups.Add(tree);
scene.Instances.Add(new SdfInstance(0, Matrix4x4.CreateScale(1.2f) * Matrix4x4.CreateTranslation(4f, 0f, -3f)));
```

An instance is not the same as its shapes copied into `Shapes`:

- Its shapes fold among themselves, in their group's order, and the result unions with a hard
  edge after every scene shape and every other instance. An instance never blends with anything
  outside its group, and nothing outside its group carves it: a scene subtraction leaves it
  whole, and two instances that touch meet at a crease.
- Its scale scales the group's blend radii with everything else. A copy's `Smoothness` stays in
  world units unless the host scales it.

A group holds at most `SdfRenderer.MaxGroupShapes` (8,192) shapes and no planes, which have no
bounds to place; a scene places at most `SdfRenderer.MaxInstances` (262,144) instances, which do
not count toward `MaxShapes`. Every instance's shapes are binned into the grid one by one, so a
cell lists only the shapes of an instance that come near it. An intersection is the exception:
it removes everything outside it, so a group that holds one is listed whole in every cell its
instances reach. A scene with instances always runs the grid programs, whatever its shape count.
Those programs (`sdf*Instanced`) are separate again: with the instance code merely present, the
grid programs were 6–8% slower on scenes without instances.

The benchmark's crowds place three figures, a tree and a lamp post, about 17 shapes each, 2 m
apart, either copied into the scene or as instances (Vulkan backend, RX 6900 XT, 1920×1080):

| Crowd | GPU ms, copied | GPU ms, instanced | ms/frame, all moving, copied | ms/frame, all moving, instanced |
| --- | --- | --- | --- | --- |
| 512 | 10.0 | 8.2 | 14 | 10 |
| 2,048 | 11.1 | 10.3 | 24 | 13 |
| 3,072 | 11.4 | 10.8 | 30 | 14 |
| 16,384 | over `MaxShapes` | 13.8 | | 26 |
| 65,536 | over `MaxShapes` | 25.1 | | 59 |

The GPU time falls because blend margins stop at a group's edge, so cells are smaller and lists
shorter. A moving instance saves packing its shapes, and the GPU places them and rebuilds the
grid: 1.5 ms for 3,072 instances and 8 ms for 65,536, about 1.1 million listed shapes. Images differ from the copied crowds where figures stand
within a blend radius of each other, and by the scaled blend radii: about 1% of pixels by more
than 8 levels.

A grid that would pass `MaxCells` widens its cells to about the narrowest that keep within it.
Widened in steps of a quarter, as they were, the cells of the larger crowds came out up to 16%
wider than that. At the narrowest, `crowd2048-instanced` takes 8.7 GPU ms instead of 9.9,
`crowd16384-instanced` 11.8 instead of 12.9 and `crowd65536-instanced` 20.2 instead of 22.7;
`crowd3072-instanced` takes 10.1 instead of 10.0 (#493).

#### Stand-ins

A group may name a simpler group to draw in its place where an instance of it looks small:

```csharp
var figure = new SdfShapeGroup { StandIn = new SdfStandIn(Group: 5, Pixels: 16f) };
```

Each frame, an instance whose bounding sphere spans fewer than `Pixels` pixels of the frame's
height is drawn as an instance of the stand-in, with the same transform, and a stand-in may have
one of its own for still smaller sizes. Shadows, occlusion, reflections and probes see what is
drawn; `SdfField` folds the groups the instances name, for the host's queries. The stand-in is the
host's to make, and how close it comes to the group decides what the swap shows: a few shapes in
the group's colors, covering what it covers.

- An instance that changes group is packed again and the grid rebuilt, as for one that moved.
  The renderer keeps its choice until the eye has moved a tenth of the distance at which the
  nearest instance would change, so a moving camera rebuilds the grid every few metres rather
  than every frame: an instance may change up to about a tenth past its size. A camera that
  only turns changes nothing.
- Grid cells are sized leaving out instances of any group that stands in for another. A
  stand-in's shapes are larger, and counted they widened the cells the detailed shapes near the
  eye are listed in: with one-shape stand-ins past 30 m, a crowd at eye height took 12% more GPU
  time than without them.

The benchmark's crowds with stand-ins (`*-standins`) give each of their groups one of 3 to 6
shapes in the same colors: a figure's legs, body, arms, head and hat; a tree's trunk and three
crowns; a lamp post's pole, lamp and cap. GPU ms on the Vulkan backend, RX 6900 XT, 1920×1080,
with the stand-ins' `Pixels` set by `--stand-in-pixels` (none: 0):

| Scene | none | 8 | 16 | 32 |
| --- | --- | --- | --- | --- |
| `crowd3072-instanced-standins` | 10.2 | 10.1 | 10.1 | 10.0 |
| `crowd65536-instanced-standins` | 20.3 | 20.2 | 20.4 | 20.0 |
| `crowd16384-instanced-aerial-standins` | 22.1 | 21.8 | 18.9 (−14%) | 13.6 (−38%) |
| `crowd65536-instanced-aerial-standins` | 36.4 | 31.8 (−13%) | 20.3 (−44%) | 16.8 (−54%) |

From eye height they save nothing: near figures hide the far crowd, whose figures cover a few
pixels of the horizon. From above (`-aerial`, the eye at a fifth of the square's side) the far
crowd fills the frame. There, circling the square by 0.2° a frame (about 0.9 m), 65,536 instances
took 23.0 ms a frame with stand-ins at 16 pixels and 38.2 without, rebuilding the grid about once
every 14 frames; at eye height the rebuilds cost 6% a frame on the median.

At these sizes the crowd's figures and posts are a few pixels across, and an image with one ray a
pixel moves wherever anything about the march changes: the narrower cells above alone move 9% of
`crowd65536-instanced-aerial`'s pixels by more than 8 levels, and 5.7% of its 4×4 blocks. Stand-ins
at 16 pixels move 15% of its blocks by as much, and at 8 pixels 8%. In side-by-side crops at 16
pixels the figures are hard to tell from their stand-ins, and the trees' crowns come out rounder.

Lights cost little until they light a pixel. A point or spot light whose range ends short of a
surface, or that faces away from it, is a few instructions there and marches no shadow: 32 lamps
reaching 4 m each, three of them shadowed, over the 64-shape field cost 5.4 ms, against 4.9 ms
for the field with its sun and one shadowed lamp (`lamps32`, `shapes64`).

The optional lighting, measured the same way on the sample garden (16 shapes, three shadowed
lights, 4.9 ms without any of it):

| Added | ms/frame added |
| --- | --- |
| Fog, bloom or FXAA | under 0.1 each |
| Temporal anti-aliasing | 0.06 (0.4 at 3840x2160) |
| Traced reflections on surfaces up to roughness 0.5, shadowed | 2.5 |
| The same, unshadowed | 0.7 |
| The same, shadowed, up to roughness 0.2 | 0.5 |
| Probe global illumination: 1,170 probes, 32 rays each | 2.6 |
| The same without visibility weighing | 1.9 |
| All of it | 6.3 |

Of the 2.6 ms for global illumination, 0.7 ms traces and blends the probes and does not grow
with resolution; the rest is the lookup at each pixel. Visibility has since read stored
distances instead of the field (#470): on the benchmark's garden at 1920x1080 through Dawn it
costs 0.10 ms instead of 0.57, and through the native Vulkan backend the ambient pass takes
0.18 ms instead of 0.59. With everything on the garden takes
6.5 ms at 1280×720, 11.2 ms at 1920×1080 and 36.6 ms at 3840×2160.

Code that marches the field costs frame time even in a frame whose settings switch it off: with
the reflection and probe code merely present, the first scene above took 5.4 ms instead of 4.2.
The scene pass is therefore compiled several times, plain, with reflections, and with both, and
`SdfSceneFeature` runs the program a frame needs. A frame with probes and no reflections runs a
sky-lit program that also writes each surface's normal and ambient weights into two more targets,
and adds the probes' light in a pass of its own, `Sdf.Ambient`, which reads them rather than
folding the field again. On the benchmark's garden (see `Paradise.Rendering.Sdf.Benchmarks`) the
separate pass made probe GI 8% cheaper at 1920x1080 and 11% at 3840x2160, and reading the targets
made it a further 5% cheaper at 1920x1080 and 12% at 3840x2160. Reflections stay in the scene
pass: traced from the ambient pass they cost less, but each extra target cost the scene pass about
0.3 ms at 1920x1080, whatever its format, and the trace saved less than the two cost. A frame
pays for reflections or probes only while it uses them.

## Lighting

Directional, point and spot lights use the PBR path's light units (Lambert without 1/π, GGX
specular scaled by π), so an intensity means the same brightness in both renderers. A point or
spot light falls off with the inverse square of distance, windowed to reach zero at `Range`; a
zero range is unbounded. A spot light is at full strength within `InnerConeAngle` of its axis and
fades to nothing at `OuterConeAngle`. `SdfLight.Direction` always points from a lit surface
toward the light, so for a spot it is the reverse of the way the beam points.

Shadows, ambient occlusion and ambient light all read the field itself:

- `SdfTracing.Shadows` marches from the surface toward each light with `CastsShadows`, and
  `ShadowSharpness` sets how hard the penumbra is. The same formula darkens surfaces lit at a
  grazing angle of a few degrees.
- `SdfTracing.AmbientOcclusion` compares the field along the normal with free space, up to
  `AmbientOcclusionReach` (13 cm by default, for metre-scale scenes) and noticing occluders about
  twice as far. Scale the reach with a scene built at another scale; occlusion then looks the same.
- `SdfSky` is a zenith/horizon/ground gradient used as background, ambient light and reflection.
  It is not cosine-convolved.

Shadows and occlusion are most of a small scene's frame. `SdfShadowMaskFeature`
(`rendering.sdfShadowMask`, on by default) marches them at a lower resolution, which
`SdfTracing.ShadowResolution` chooses (#493):

| `ShadowResolution` | Shadows and occlusion marched |
| --- | --- |
| `Full` | at every pixel, as with the feature switched off |
| `Half` (default) | once for every 2x2 pixels |
| `Quarter` | once for every 4x4 pixels |

Below `Full`, the frame runs two passes before the scene pass:

- `Sdf.EyeDepth` marches every pixel's eye ray, from where the cone prepass let it start, and
  writes how far it went (`SdfTargets.EyeDepth`).
- `Sdf.ShadowMask` writes one texel for each square of pixels. It takes the surface of one of
  them where the eye-depth pass found it, marches there the shadows of the first three shadowed
  lights and the occlusion, and keeps where that surface lies and how it faces.

The scene pass then shades where the eye-depth pass hit, without marching:

- Each pixel takes the shadow and occlusion terms from the four texels around it, bilinearly
  weighted. It uses only texels whose surface lies on its own surface's tangent plane and faces its
  way, and for each shadow only the texels that marched it.
- A term none of them gives, at a silhouette, a crease or the edge of a light's range, the pixel
  marches itself. So does a reflection, for everything it lights.

In grid scenes lit by the sky or by probes, those pixels march in a pass of their own instead.
Marched in the scene pass, the 0.2–1% of pixels that need a term kept their whole wave waiting:
they took 55–80% of the scene pass. Now:

- the scene pass lists them, and writes each one's place in the list to `SdfTargets.FallbackSlots`;
- `Sdf.SceneFallback`, a compute pass, shades the listed pixels again with those terms marched;
- `Sdf.SceneFallbackResolve` writes what it shaded over those pixels.

The image is the same, byte for byte. Reflections still march in the scene pass, as do the scenes
the grid does not serve: there, the fallback pass took about as long as marching in place.

| Scene | GPU ms, marched in the scene pass → in a pass of their own |
| --- | --- |
| `crowd3072` | 9.73 → 9.01 (−7.4%) |
| `crowd3072-instanced` | 9.92 → 9.20 (−7.3%) |
| `crowd65536-instanced` | 20.02 → 18.72 (−6.5%) |
| `shapes4096` | 3.27 → 2.61 (−20%) |
| `street16384` | 3.71 → 3.61 (−2.7%) |

Penumbrae and occlusion come out a texel softer, and a shadow's edge can move by a pixel. Pixels
changed by more than 8 levels, against every pixel marching its own:

| Scenes | `Half` | `Quarter` |
| --- | --- | --- |
| `garden`, `garden-reflections`, `garden-gi`, `blended12`, `ground16` | 0.08–0.3% | 0.2–0.5% |
| `street4096` to `street65536` | 0.33–0.41% | 0.8–1.1% |
| crowds | 0.5–0.8% | 1.5–2% |
| `shapes64` to `shapes4096`, `thin64` | 0.3–1.2% | 0.8–3% |

At `Quarter`, shadow edges on the ground seen at a grazing angle show steps a few pixels long.

The mask runs for scenes of at least 8 shapes, or that the grid serves, with one to three shadowed
lights. Elsewhere it cost more than it saved:

- With more shadowed lights than the mask holds, the scene pass still marches the rest at every
  pixel (`lamps128` +13%). Holding each texel's first lights by index instead cost more again
  (`lamps32` +6%, `lamps128` +22%): these lamps reach 4 m, and the mask pass cost about what the
  shadows did.
- In scenes of a few shapes the passes' own cost is more than their shadows (`aa-torus` +30%).

The eye-depth pass is what makes the mask pay in grid scenes. A version that marched the eye
rays again for the mask, at half resolution, made `crowd3072` 16% slower and `street65536` 21%.

GPU ms, Vulkan backend, RX 6900 XT. In the scenes the grid does not serve, `main` ran the earlier
mask, which marched its own eye rays at half resolution:

| Scene | main | `Half` | `Quarter` |
| --- | ---: | ---: | ---: |
| `ground16` | 1.34 | 1.34 | 1.14 (−15%) |
| `blended12` | 3.31 | 2.77 (−16%) | 2.16 (−35%) |
| `shapes64` | 3.19 | 3.24 (+2%) | 2.87 (−10%) |
| `shapes256` | 4.10 | 3.97 (−3%) | 3.59 (−12%) |
| `thin64` | 3.33 | 3.48 (+5%) | 3.29 (−1%) |
| `garden` | 3.85 | 3.35 (−13%) | 2.66 (−31%) |
| `garden-reflections` | 6.03 | 5.86 (−3%) | 5.09 (−16%) |
| `garden-gi` | 4.93 | 4.16 (−16%) | 3.56 (−28%) |
| `garden-all` | 6.89 | 6.69 (−3%) | 5.89 (−15%) |
| `shapes4096` | 3.72 | 3.29 (−12%) | 3.15 (−15%) |
| `street4096` | 3.91 | 3.42 (−13%) | 3.19 (−18%) |
| `street16384` | 4.46 | 3.72 (−17%) | 3.39 (−24%) |
| `street65536` | 5.22 | 4.16 (−20%) | 4.06 (−22%) |
| `crowd60-grid` | 6.80 | 5.76 (−15%) | 5.11 (−25%) |
| `crowd512` | 9.55 | 7.94 (−17%) | 7.39 (−23%) |
| `crowd3072` | 10.85 | 9.78 (−10%) | 8.89 (−18%) |
| `crowd3072-instanced` | 10.18 | 9.97 (−2%) | 9.20 (−10%) |
| `crowd65536-instanced` | 20.42 | 20.25 (−1%) | 18.53 (−9%) |

At 3840×2160: `garden` 12.41 → 10.50 → 8.26, `street65536` 14.42 → 10.36 → 9.50, `crowd3072`
27.56 → 21.03 → 19.11, `crowd3072-instanced` 25.70 → 21.64 → 19.65.

Instanced crowds gain least: the scene pass, shading from the eye depth, reads the instances again
for each pixel's surface, which costs about what the mask saves at 1920×1080.

The scene pass runs programs of their own in the frames the mask runs in (`*Masked`, for each
field variant), so a frame without it runs exactly the programs it always did.

Everything below is off until the scene enables it.

### Global illumination

`SdfGi` lights the ambient term from a grid of irradiance probes instead of the bare sky:

```csharp
scene.Gi = new SdfGi
{
    Enabled = true,
    BoundsMin = new Vector3(-8f, -0.5f, -8f),
    BoundsMax = new Vector3(8f, 5.5f, 8f),
    ProbeSpacing = 1f,
};
```

Each frame every probe marches `RaysPerProbe` rays through the field. A ray returns the sky, or
the surface it hits lit by the lights, shadowed, plus the light that surface received from last
frame's probes. Each frame therefore adds a bounce, and the probes converge on the sky as the
scene occludes it together with the light surfaces pass on to each other: ground under a roof
darkens, and a lit red wall tints the floor beside it. A surface blends the eight probes around
it.

- Probes hold light as a mean and a first moment, enough for a smooth gradient across the sphere
  and no more. Light varies across a surface no faster than `ProbeSpacing`, so contact shadows
  stay the job of `AmbientOcclusion`, which still applies on top.
- `Hysteresis` is how much of a probe's history survives a frame. The default 0.92 smooths the
  few rays of one frame; a change in the scene or its lights fades in over about 28 frames, half
  a second at 60 frames a second. The rate is per frame, so a slower frame rate takes longer.
- `Visibility` weighs each probe by whether it sees the surface, as DDGI does (Majercik et al.
  2019): every probe keeps, per direction, the mean distance its rays travel and the mean of its
  square, and a probe whose rays stop short of the surface counts for almost nothing. Without it
  light leaks through walls thinner than the spacing. The test is statistical: a wall a tenth of
  the spacing thick, seen at a grazing angle, passes a few percent of the light behind it, and a
  probe close to a surface is dimmed less than a test of the field would dim it. Switching it on
  restarts the probes; off, the distance pass does not run.
- The grid is centered on the bounds and widens its spacing to stay within `MaxProbes`, at most
  4,096. `SdfGiMath.Fit` returns the grid a setting produces. Changing the bounds, spacing or
  ray count restarts the probes from nothing.
- Outside the bounds the sky's ambient light is used, with a fade over the last cell. A probe
  inside a shape is ignored; a region whose eight probes are all inside shapes falls back to
  the sky.
- A reflection that is not traced reads the probes too, as their light from the mirror direction.

### Reflections

`SdfReflections` traces one mirror ray from each surface no rougher than `MaxRoughness` and shows
what it hits, lit as a matte surface: direct light, shadowed unless `Shadows` is off, plus
ambient light. Roughness blends the mirror image toward the surface's irradiance rather than
blurring it, and a reflection seen in a reflection shows no further reflection. Shadowing the
reflected surface is most of the cost; `MaxRoughness` decides how many pixels pay it.

### Fog

`SdfFog` is exponential fog from the eye to the surface, optionally thinning with height
(`HeightFalloff`, `BaseHeight`) and starting at `StartDistance`. The sky is fogged as if it stood
at the far plane or `SdfTracing.MaxDistance`, whichever the ray reaches first, so it matches
a surface clipped there; and `MaxOpacity` caps how much fog may hide. It does not shadow
and is not lit by the lights. `SdfMath.FogOpacity` is the same formula on the CPU, for a host
that fogs its own geometry to match.

### Bloom, anti-aliasing and tonemapping

`SdfBloom` adds a glow around pixels brighter than `Threshold`, built from a chain of
progressively halved blurs. `SdfFxaa` smooths edges of the tonemapped frame. `SdfTemporal`
jitters each frame's camera within a pixel along an 8-point Halton sequence and blends the frames,
reprojected through the camera and clamped to the current neighbourhood, in a pass before bloom:
edges settle and shapes down to most of a pixel thick show their coverage instead of breaking
up, which FXAA on one ray per pixel cannot recover. Reprojection follows the camera only, so a
moving shape is kept from ghosting by the clamp and smoothed less while it moves; a host that cuts
to another view calls `SdfTemporalFeature.ResetHistory()`. With a still camera, features thinner
than about half a pixel still break up, since in some frames no ray of a neighbourhood crosses
them and the clamp lets the history go. `SdfTonemap` selects linear or ACES output with an
exposure.

## CPU queries

`SdfField` packs a scene's shapes and instances into the exact data the shader reads and
evaluates it on the CPU with the same formulas, fold order and stepping rule:

```csharp
var field = new SdfField();
field.Set(scene);                                  // or Set(shapes) for shapes alone

var distance = field.Distance(point);              // signed, negative inside
field.Sample(point, out var material);             // blended material at a point
var normal = field.Normal(surfacePoint);          // tetrahedral taps, as sdfFieldNormal
var shaded = field.Gradient(surfacePoint);        // closed form, the normal the renderer shades with

if (SdfMath.TryScreenPointToRay(mouse, viewport, view * projection, out var origin, out var direction, out var length)
    && field.TryRaycast(origin, direction, length, out var hit))
{
    var picked = origin + direction * hit;         // the point the renderer drew under the cursor
}
```

The CPU field has no grid: each sample tests every instance's bounding sphere, and folds the
group of each instance it comes near, so queries on scenes of many thousands of instances cost
accordingly.

## GPU queries

The same field is available to a game's own shaders: baking splats or meshes from it, colliding
particles with it, or answering many queries at once. The package ships its shader sources and
adds them to the Slang include path of any project with `SlangShader` items, as
`Paradise.Rendering.Pbr` does; it brings the Slang toolchain too, so a game that references only
this package can compile shaders.

`Common/sdfShapes.slang` holds the packed shapes and the whole-list fold. Upload
`SdfField.Shapes` as its `sdfShapes` buffer, and pass the shape count:

```slang
#define SDF_SHAPES_BINDING 2 // left out, the shapes sit at (1, 0) as in the renderer's passes
#include "Common/sdfShapes.slang"

[[vk::binding(0, 0)]] ConstantBuffer<Bake> bake;

[shader("compute")]
[numthreads(64, 1, 1)]
void bakeMain(uint3 id : SV_DispatchThreadID)
{
    float3 p = samplePoint(id.x);
    SdfSurface surface;
    float distance = sdfFieldSurface(p, bake.shapeCount, surface);
    float3 normal = sdfFieldNormal(p, bake.shapeCount, 1e-3);
    // ...
}
```

```csharp
var program = ShaderProgramLoader.Load(typeof(MyBake).Assembly, "Shaders.myBake");
SdfUniformLayout.ValidateShapes(program); // the shader's SdfShape still matches SdfShapeGpu
var shapes = renderer.CreateBufferWithData(
    new BufferDesc("Bake.Shapes", (ulong)(field.Count * Unsafe.SizeOf<SdfShapeGpu>()), BufferUsage.Storage), field.Shapes);
```

`sdfFieldDistance`, `sdfFieldSurface` and `sdfFieldNormal` return what `SdfField.Distance`,
`Sample` and `Normal` return: they fold every shape in list order with the same bounding-sphere
skip. `SdfFieldGpuTests` holds them to the CPU field at points through and on the surface of
every primitive and operation. They do no per-ray shape selection: that belongs to marching,
and `Common/sdfField.slang`, which the renderer's passes include, adds it on top. They fold
`Shapes` only: instances live in the renderer's grid programs, and a shader that should see them
folds them as `SdfField` does, each group in its instance's space after every shape.

`Common/sdf.slang` and `SdfMath.cs` are twins and must change together. `SdfRendererGpuTests`
renders every primitive and operation and requires each pixel away from a silhouette to match
the CPU field's coverage and blended material. `SdfLightingGpuTests` checks the optional
lighting against values worked out by hand, such as the share of the sky a wall receives
directly and by way of the ground.

## Extending the frame

The frame is a `RenderPipeline` of nine features, in this order:

| Feature | Switch | Passes |
| --- | --- | --- |
| `SdfParallelMarginsFeature` | `rendering.sdfParallelMargins`, off by default | none: blend margins on several threads |
| `SdfGiFeature` | `rendering.sdfGi` | `Sdf.ProbeTrace`, `Sdf.ProbeBlend` |
| `SdfConeFeature` | `rendering.sdfCone` | `Sdf.Cone`, in grid scenes |
| `SdfShadowMaskFeature` | `rendering.sdfShadowMask` | `Sdf.EyeDepth`, `Sdf.ShadowMask`, in scenes of 8 shapes or more, or that the grid serves, with one to three shadowed lights and `ShadowResolution` below full |
| `SdfSceneFeature` | `rendering.sdfScene` | `Sdf.Scene`; in grid scenes the mask runs for, without reflections, `Sdf.SceneFallback` and `Sdf.SceneFallbackResolve`; and `Sdf.Ambient` with probes and no reflections |
| `SdfTemporalFeature` | `rendering.sdfTemporal` | `Sdf.Temporal` |
| `SdfBloomFeature` | `rendering.sdfBloom` | `Sdf.Bloom.Bright`, `.Down`, `.Up` |
| `SdfCompositeFeature` | `rendering.sdfComposite` | `Sdf.Composite` |
| `SdfFxaaFeature` | `rendering.sdfFxaa` | `Sdf.Fxaa` |

A switch turns a feature off whatever the scene asks; with the switch on, global illumination,
temporal anti-aliasing, bloom and FXAA run only while the scene's settings enable them. A host adds its own feature
through `renderer.Pipeline.Add(feature, order)` at a slot between those in `SdfFeatureOrder`:

- `SdfResults.SceneColor` is the current linear HDR stage on the frame blackboard. Read it, and
  advance it if the feature writes a new stage.
- Under temporal anti-aliasing `SdfResults.SceneColor` is, from the resolve on, also the next
  frame's history: an effect after it writes a target of its own and advances the stage rather
  than drawing into it. The scene's depth is jittered with the camera.
- `SdfResults.Probes` is the probe atlas of a frame in which global illumination ran, and
  `SdfResults.Bloom` the glow the composite will add.
- A feature that returns `FrameRequirements.DisplayColor` makes the composite tonemap into
  `SdfTargets.DisplayColor` instead of the backbuffer and publish it as
  `SdfResults.DisplayColor`, linear and unencoded. That feature must then present the frame,
  as `SdfFxaaFeature` does.
- `SdfTargets.Depth` holds the device depth of the traced surface, and 1 for sky. A raster pass
  that loads it as its depth attachment draws gizmos, particles or meshes correctly in front of
  and behind the traced shapes. `SdfHostFeatureTests` shows such a pass.
- In frames with probes and no reflections, `SdfTargets.AmbientIrradiance` and
  `SdfTargets.AmbientSharp` hold how much of the ambient irradiance and of the mirror direction's
  light each traced surface reflects, through ambient occlusion and fog, with its normal packed
  octahedrally across their alphas (`sdfOctDecode` unpacks it).

Upload and release host resources on the render thread between `RenderFrame` calls. A rejected
scene throws before anything is submitted and leaves the renderer usable.

## Sample

`Paradise.Rendering.Sdf.Sample` in [ParadiseSamples](https://github.com/ParadiseEngine/ParadiseSamples)
opens a window on an animated scene with an orbit camera, click-to-pick and a key to toggle
each of the lighting features above. Like every sample
there it builds against the published package, so it runs once a release includes this one.

## Tests

```bash
dotnet test --project src/Rendering/Paradise.Rendering.Sdf.Test/Paradise.Rendering.Sdf.Test.csproj --output normal
```

Distance functions, the field, the probe grid and ray set, the fog formula and the uniform
layouts are tested without a GPU. Tests that render
skip when no WebGPU adapter is available and run one at a time: a software adapter traces every
pixel on CPU threads, and concurrent frames outlast the backend's five-second readback wait.
CI runs this project in its GPU phase (`.github/scripts/run-tests.sh gpu`), where a missing adapter
fails instead of skipping.
