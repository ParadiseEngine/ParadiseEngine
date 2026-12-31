# Paradise Engine

A modular .NET game engine monorepo: archetype ECS, behavior trees, stateless physics
queries and rigid-body dynamics, a WebGPU (Dawn) renderer with a Slang shader pipeline
targeting desktop and the browser, cooked mesh/KTX2 asset loading, an asset build pipeline driven
by the `paradise` CLI, SDL windowing, Wwise audio, and ImGui/NoesisGUI UI integrations.
Targets `net11.0` and `net10.0`, C# 15, NativeAOT/trimming compatible. The `net10.0` builds are for
browser apps published with NativeAOT-LLVM, which exists for .NET 10 only.

All packages are published to NuGet from a single version tag — the libraries below plus
`Paradise.Cli`, which ships as a dotnet tool rather than a reference.

## Packages

### Core

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.BLOB](src/Foundation/Paradise.BLOB) | [![NuGet](https://img.shields.io/nuget/v/Paradise.BLOB.svg)](https://www.nuget.org/packages/Paradise.BLOB) | Standalone unmanaged binary blob builder (BlobArray, BlobString, BlobPtr) |
| [Paradise.Features](src/Foundation/Paradise.Features) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Features.svg)](https://www.nuget.org/packages/Paradise.Features) | Feature switches layered from configuration, environment and CLI |
| [Paradise.Features.Toml](src/Foundation/Paradise.Features.Toml) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Features.Toml.svg)](https://www.nuget.org/packages/Paradise.Features.Toml) | TOML configuration reader, isolated from switch-only consumers |
| [Paradise.Diagnostics](src/Foundation/Paradise.Diagnostics) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Diagnostics.svg)](https://www.nuget.org/packages/Paradise.Diagnostics) | Host-side console logging sink with per-level routing and an engine value renderer; libraries keep depending on the logging abstractions only |
| [Paradise.Hosting](src/Platform/Paradise.Hosting) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Hosting.svg)](https://www.nuget.org/packages/Paradise.Hosting) | Application lifetime, feature configuration, fixed-step loops, capture scheduling and pooled snapshot transport |
| [Paradise.Hosting.Desktop](src/Platform/Paradise.Hosting.Desktop) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Hosting.Desktop.svg)](https://www.nuget.org/packages/Paradise.Hosting.Desktop) | SDL/offscreen platform adapters for application hosting |
| [Paradise.Jobs](src/Foundation/Paradise.Jobs) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Jobs.svg)](https://www.nuget.org/packages/Paradise.Jobs) | Worker pools every subsystem shares: `JobWorkerPool` runs `IWorkItem` waves or a parallel `For` on its workers and the calling thread |
| [Paradise.Physics](src/Simulation/Paradise.Physics) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Physics.svg)](https://www.nuget.org/packages/Paradise.Physics) | Stateless collision queries (raycasts, shape casts) and rigid-body sphere dynamics (gravity, Coulomb friction, spin) |
| [Paradise.Animation](src/Simulation/Paradise.Animation) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Animation.svg)](https://www.nuget.org/packages/Paradise.Animation) | Managed ozz-animation port: skeleton and clip blobs, allocation-free sampling, and a layered, synchronised `AnimationPlayer` |
| [Paradise.Export.Contract](src/Assets/Paradise.Export.Contract) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Export.Contract.svg)](https://www.nuget.org/packages/Paradise.Export.Contract) | The built-document contract a game reads: scene, prefab, material and settings documents with JSON/TOML readers and authored-component routing; no DotRecast |
| [Paradise.Export](src/Assets/Paradise.Export) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Export.svg)](https://www.nuget.org/packages/Paradise.Export) | Export and bake tooling for editor hosts and the pipeline: document writers and DotRecast navmesh baking (not needed by a shipped game) |
| [Paradise.Authoring](src/Assets/Paradise.Authoring) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Authoring.svg)](https://www.nuget.org/packages/Paradise.Authoring) | `[Authored]` records and generated editor schemas |

### ECS

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.ECS](src/Simulation/Paradise.ECS) | [![NuGet](https://img.shields.io/nuget/v/Paradise.ECS.svg)](https://www.nuget.org/packages/Paradise.ECS) | Archetype-based ECS core; ships its source generator for queryables/systems |
| [Paradise.ECS.Tag](src/Simulation/Paradise.ECS.Tag) | [![NuGet](https://img.shields.io/nuget/v/Paradise.ECS.Tag.svg)](https://www.nuget.org/packages/Paradise.ECS.Tag) | Zero-size tag component support |
| [Paradise.ECS.Managed](src/Simulation/Paradise.ECS.Managed) | [![NuGet](https://img.shields.io/nuget/v/Paradise.ECS.Managed.svg)](https://www.nuget.org/packages/Paradise.ECS.Managed) | Managed class components with explicit snapshot policies, deferred commands and generated queries/systems |
| [Paradise.ECS.Concurrent](src/Simulation/Paradise.ECS.Concurrent) | [![NuGet](https://img.shields.io/nuget/v/Paradise.ECS.Concurrent.svg)](https://www.nuget.org/packages/Paradise.ECS.Concurrent) | **Experimental** (reports `PECS9000`): a separate lock-based world for multi-threaded structural changes; it cannot run schedules, compose with tag/managed worlds or snapshot |
| [Paradise.ECS.Jobs](src/Simulation/Paradise.ECS.Jobs) | [![NuGet](https://img.shields.io/nuget/v/Paradise.ECS.Jobs.svg)](https://www.nuget.org/packages/Paradise.ECS.Jobs) | Parallel ECS wave scheduling on the shared `Paradise.Jobs` pools (`JobWaveScheduler`) |

### Behavior trees

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.BT](src/Simulation/Paradise.BT) | [![NuGet](https://img.shields.io/nuget/v/Paradise.BT.svg)](https://www.nuget.org/packages/Paradise.BT) | Behavior tree runtime (inspired by EntitiesBT); ships its source generator |
| [Paradise.BT.Builder](src/Simulation/Paradise.BT.Builder) | [![NuGet](https://img.shields.io/nuget/v/Paradise.BT.Builder.svg)](https://www.nuget.org/packages/Paradise.BT.Builder) | Authoring DSL base classes |
| [Paradise.BT.Nodes](src/Simulation/Paradise.BT.Nodes) | [![NuGet](https://img.shields.io/nuget/v/Paradise.BT.Nodes.svg)](https://www.nuget.org/packages/Paradise.BT.Nodes) | Built-in node library (Sequence, Selector, Parallel, inverter/repeat/succeeder decorators, fixed-status actions) |

### Rendering

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.Rendering](src/Rendering/Paradise.Rendering) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Rendering.svg)](https://www.nuget.org/packages/Paradise.Rendering) | Backend-agnostic rendering data contract: handles, descriptors, reflection records |
| [Paradise.Rendering.WebGPU](src/Rendering/Paradise.Rendering.WebGPU) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Rendering.WebGPU.svg)](https://www.nuget.org/packages/Paradise.Rendering.WebGPU) | WebGPU (Dawn) backend via our own binding, Paradise.WebGPU |
| [Paradise.Rendering.Vulkan](src/Rendering/Paradise.Rendering.Vulkan) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Rendering.Vulkan.svg)](https://www.nuget.org/packages/Paradise.Rendering.Vulkan) | Native Vulkan 1.3 backend with ray queries and pipelines, mesh shaders, bindless, async compute, indirect count, timestamps, subgroups and 64-bit atomics where the device has them |
| [Paradise.Rendering.Browser](src/Rendering/Paradise.Rendering.Browser) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Rendering.Browser.svg)](https://www.nuget.org/packages/Paradise.Rendering.Browser) | WebAssembly WebGPU backend with a bundled JavaScript bridge |
| [Paradise.Geometry](src/Foundation/Paradise.Geometry) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Geometry.svg)](https://www.nuget.org/packages/Paradise.Geometry) | Wide quantized BVHs with CPU construction and reference traversal |
| [Paradise.Rendering.Pbr](src/Rendering/Paradise.Rendering.Pbr) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Rendering.Pbr.svg)](https://www.nuget.org/packages/Paradise.Rendering.Pbr) | PBR metallic-roughness scene renderer with embedded Slang-compiled shaders, Forward+ lights, shadow maps, and runtime probe global illumination over a compute ray tracer |
| [Paradise.Rendering.ShaderReload](src/Rendering/Paradise.Rendering.ShaderReload) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Rendering.ShaderReload.svg)](https://www.nuget.org/packages/Paradise.Rendering.ShaderReload) | Shader hot reload for development builds: recompiles a changed Slang file, and every program that includes a changed header, off the render thread with the build's own compiler and arguments, and replaces the PBR renderer's custom material programs between frames |
| [Paradise.Rendering.Sdf](src/Rendering/Paradise.Rendering.Sdf) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Rendering.Sdf.svg)](https://www.nuget.org/packages/Paradise.Rendering.Sdf) | Signed-distance-field scene renderer: analytic shapes with smooth CSG, sphere-traced with marched shadows and ambient occlusion, plus a CPU evaluator of the same field for picking and its shader headers for game compute (`Common/sdfShapes.slang`) |

### Assets

Runtime readers — what a host links against to load what the pipeline built:

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.Assets.Mesh](src/Assets/Paradise.Assets.Mesh) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Assets.Mesh.svg)](https://www.nuget.org/packages/Paradise.Assets.Mesh) | Cooked `MeshBlob` geometry format (rigid and skinned draws), written by the pipeline and read without copying |
| [Paradise.Assets.Textures](src/Assets/Paradise.Assets.Textures) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Assets.Textures.svg)](https://www.nuget.org/packages/Paradise.Assets.Textures) | KTX2 texture transcoding (BasisLZ/UASTC) via libktx, into the upload-ready payloads renderers take |
| [Paradise.Assets.Packing](src/Assets/Paradise.Assets.Packing) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Assets.Packing.svg)](https://www.nuget.org/packages/Paradise.Assets.Packing) | Chunked Zstandard release packs (written by the pipeline) mounted as seekable read-only Zio filesystems |

The build-time asset pipeline — authoring-side only; a host that merely mounts a built tree
never references these:

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.Assets.Project](src/Assets/Paradise.Assets.Project) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Assets.Project.svg)](https://www.nuget.org/packages/Paradise.Assets.Project) | Project layout, manifest, shared artifact cache and Zio mounts |
| [Paradise.Assets.Documents](src/Assets/Paradise.Assets.Documents) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Assets.Documents.svg)](https://www.nuget.org/packages/Paradise.Assets.Documents) | Canonical TOML, sidecars and prefab documents, mirrored in the Blender addon |
| [Paradise.Assets.Gltf](src/Assets/Paradise.Assets.Gltf) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Assets.Gltf.svg)](https://www.nuget.org/packages/Paradise.Assets.Gltf) | AOT-clean GLB/glTF 2.0 source reader for import/build tooling |
| [Paradise.Assets.Pipeline](src/Assets/Paradise.Assets.Pipeline) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Assets.Pipeline.svg)](https://www.nuget.org/packages/Paradise.Assets.Pipeline) | Verification, importers and asset build operations on Zio |

### Windowing and audio

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.Windowing](src/Platform/Paradise.Windowing) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Windowing.svg)](https://www.nuget.org/packages/Paradise.Windowing) | Backend-agnostic windowing contract: window control, render surfaces, timestamped raw device input |
| [Paradise.Windowing.Sdl](src/Platform/Paradise.Windowing.Sdl) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Windowing.Sdl.svg)](https://www.nuget.org/packages/Paradise.Windowing.Sdl) | SDL3 implementation of that contract, with WebGPU-ready surface descriptors for Win32/Cocoa/Wayland/X11 |
| [Paradise.Audio](src/Platform/Paradise.Audio) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Audio.svg)](https://www.nuget.org/packages/Paradise.Audio) | Backend-agnostic audio contract (`IAudioEngine`): events on emitters, listeners, parameters, switches, states and banks; `NullAudioEngine` for hosts without audio |
| [Paradise.Audio.Wwise](src/Platform/Paradise.Audio.Wwise) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Audio.Wwise.svg)](https://www.nuget.org/packages/Paradise.Audio.Wwise) | Audiokinetic Wwise implementation of `IAudioEngine`; managed bindings only (requires a Wwise licence and a local SDK install, from which the native shim is built) |

### UI

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.Ui](src/UI/Paradise.Ui) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Ui.svg)](https://www.nuget.org/packages/Paradise.Ui) | Engine-neutral UI input contract: the `UiEvent` stream, the sim-thread `IUiInput` half, and `CompositeUiInput` fan-out for stacking UI systems |
| [Paradise.Ui.ImGui](src/UI/Paradise.Ui.ImGui) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Ui.ImGui.svg)](https://www.nuget.org/packages/Paradise.Ui.ImGui) | Dear ImGui debug/overlay UI; `ImGuiRenderer` draws through any `IRenderer` command stream (scissored draws), `ImGuiWebGpuRenderer` on a native WebGPU device |
| [Paradise.Ui.Noesis](src/UI/Paradise.Ui.Noesis) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Ui.Noesis.svg)](https://www.nuget.org/packages/Paradise.Ui.Noesis) | NoesisGUI (XAML) integration (requires a NoesisGUI license) |

### Runtime composition

Optional: the packages above stay usable on their own. These compose them the way a game does, and
`Paradise.Runtime.Test` runs a reference game on them headless in CI.

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.Runtime](src/Runtime/Paradise.Runtime) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Runtime.svg)](https://www.nuget.org/packages/Paradise.Runtime) | `AssetLoader`: ref-counted handles, background read and decode, a per-frame upload budget; `PrefabInstantiator`: cooked prefabs into any world, hierarchy and authored components resolved |
| [Paradise.Runtime.Pbr](src/Runtime/Paradise.Runtime.Pbr) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Runtime.Pbr.svg)](https://www.nuget.org/packages/Paradise.Runtime.Pbr) | Cooked mesh and material asset types, `PbrKtx2Textures` (KTX2 transcoded off the render thread for a renderer that reads no file format), `PbrSceneBuilder` (snapshot to `PbrScene` with stable instances), `JointPaletteStager` |

### Tools

| Package | NuGet | Description |
| --- | --- | --- |
| [Paradise.Cli.Host](src/Tools/Paradise.Cli.Host) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Cli.Host.svg)](https://www.nuget.org/packages/Paradise.Cli.Host) | CLI library and custom-importer entry point: `BuildHost.Run(args, importers)` |
| [Paradise.Cli.Extensibility](src/Tools/Paradise.Cli.Extensibility) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Cli.Extensibility.svg)](https://www.nuget.org/packages/Paradise.Cli.Extensibility) | Versioned C# contracts for watch-tray extensions the CLI loads from `[extensions]` |
| [Paradise.Cli](src/Tools/Paradise.Cli) | [![NuGet](https://img.shields.io/nuget/v/Paradise.Cli.svg)](https://www.nuget.org/packages/Paradise.Cli) | The `paradise` dotnet tool for project, asset and toolchain operations |

Source generators (`Paradise.ECS.Generators`, `Paradise.BT.Generators`,
`Paradise.Authoring.Generators`) are not published standalone — they ship inside
`Paradise.ECS`, `Paradise.BT` and `Paradise.Authoring` under `analyzers/dotnet/cs`, so
referencing those packages activates the codegen automatically.

## Monorepo layout

Projects under `src/` are grouped by subsystem. Each directory keeps its libraries,
tests (including configuration-specific and Coyote tests), generators, and benchmarks together.
Project and package names remain independent of the directory grouping.

| Directory | Subsystems |
| --- | --- |
| `src/Foundation/` | BLOB, geometry, feature switches, diagnostics |
| `src/Simulation/` | ECS, behavior trees, physics, animation |
| `src/Assets/` | Asset readers and pipeline, authoring and schemas, export |
| `src/Rendering/` | Rendering contracts, WebGPU, native Vulkan and browser backends, PBR, the unreleased SDF renderer and its sample |
| `src/Platform/` | Hosting, windowing, audio |
| `src/UI/` | UI contracts and integrations, editor |
| `src/Runtime/` | Optional composition: asset loading, prefab instantiation, scene extraction; the reference host |
| `src/Tools/` | CLI, embeddable CLI host, extensions |
| `src/Architecture/` | Solution-wide rules: project graph, runtime/build-time boundary, packaging, CI coverage |
| `src/Shared/` | Source files linked into several test projects |

Local source consumers must use these category paths in project references, workspace overrides,
and shader/tool imports. NuGet package IDs and assembly names are unchanged.

- [ParadiseSamples](https://github.com/ParadiseEngine/ParadiseSamples) — native and browser sample applications, their NativeAOT smoke test, and website deployment. [Run the browser demos](https://paradiseengine.dev/samples/).
- `src/Directory.Build.props` / `src/Directory.Packages.props` — shared build settings, shared
  NuGet package metadata, and centrally managed package versions.
- `src/Slang.targets` — Slang → WGSL shader toolchain (downloads a pinned `slangc` per
  `tools/slang/slang.manifest.json`, compiles and embeds shaders at build time).
- `src/Ktx.targets` — libktx native-library staging for platforms not covered by Ktx2.NET.
- `tools/slang/`, `tools/ktx/` — pinned external toolchains (manifest + bootstrap) for the
  Slang shader compiler and the `ktx create` CLI the texture step shells out to.
  `paradise tools doctor` reports both; `paradise tools install <ktx|slang>` fetches one.
- `ParadiseEngine.slnx` — top-level solution covering all projects.
- `AGENTS.md` — architecture notes, custom node patterns, and the coordinate convention. The
  canonical agent guide, shared across AI tools; `CLAUDE.md` imports it.

### Coordinate convention

Right-handed, **Y-up, −Z forward, +X right** (Godot / glTF standard), meters, column-major
matrices. Editor tools (`ParadiseGodotEditor`) export this data verbatim — no handedness
conversion anywhere in the pipeline.

## Build and test

```bash
dotnet build ParadiseEngine.slnx
dotnet test --solution ParadiseEngine.slnx --output normal

# Single project
dotnet build src/Simulation/Paradise.BT/Paradise.BT.csproj
dotnet test src/Simulation/Paradise.BT.Test/Paradise.BT.Test.csproj --output normal
```

Tests use TUnit on Microsoft.Testing.Platform. The first build of a shader-owning project
downloads the pinned Slang toolchain (cached under the NuGet package root).

GPU tests skip when no WebGPU adapter is available; set `PARADISE_REQUIRE_GPU=1` to make that a
failure instead, as CI does. `1` accepts any adapter, a software one included (lavapipe, WARP,
SwiftShader). `PARADISE_REQUIRE_GPU=hardware` also fails a GPU test that got a software adapter,
naming it: use it for a run that is to verify something on a GPU, since Dawn and Vulkan hand out a
software adapter without a word when the GPU or its driver is down. Every GPU run prints the
adapter, driver and backend it used, as `GPU adapter: ...`. On Linux the Dawn library needs only glibc 2.28 and the
Vulkan loader (`libvulkan1`), and a machine without a GPU can use Mesa's lavapipe (`mesa-vulkan-drivers`). CI also runs every Coyote runner and the CPU suite on Windows.
The macOS lanes (the CPU suite, and the GPU suite on Metal) run only before a release, or when the .NET Test workflow is
started by hand. NuGet publishing is gated on all of it.

## Asset projects

The `paradise` CLI builds an `assets/` tree and its `project.toml` into `build/`.
Install globally, or use a repository tool manifest:

```bash
dotnet tool install --global Paradise.Cli
# Per repository: dotnet new tool-manifest && dotnet tool install Paradise.Cli
```

```bash
paradise new MyGame                    # scaffold an asset project
paradise assets verify                 # validate sidecars, identities and documents
paradise assets verify --fix           # repair stale reference paths
paradise assets build                  # assets/ -> build/; --editor uses .editor/play/
paradise assets watch                  # maintain sidecars and rebuild
paradise assets mv <from> <to>          # move assets, sidecars and reference hints
paradise assets rm <path>              # refuse referenced assets unless --force
paradise assets refs <path>            # references in both directions; --transitive recurses
paradise assets extract <model>        # extract parts from a model source; --all processes a directory
paradise assets convert <model>        # make a converted model's GLB current; prints its path
paradise host play --scene assets/levels/arena.prefab
paradise host play --watch             # run through dotnet watch
paradise host build                    # build the launcher
paradise tools doctor                  # tool versions and installation help
```

Use `paradise --help` for verbs and shared `--project` / `--profile` options. A command that names no
`--profile` builds the manifest's `[build] default_profile` (`dev`, fast textures, in a scaffolded
project); see [texture encode time](docs/development/assets-animation.md#texture-encode-time) for
keeping texture encoding out of the edit loop.

### Running a game

`[host]` names the launcher relative to the project root and arguments placed before caller arguments:

```toml
[host]
project = "Game.Launcher/Game.Launcher.csproj"
arguments = ["--ui", "ui/Shell.xaml"]
```

`host play` builds assets into `.editor/play/`, updates the launcher, runs the scene's built path
and waits for exit. Its exit code matches the game; SIGTERM or Ctrl+C stops the process tree.
`--no-build` reuses binaries, `--no-assets` skips assets, `-c Release` selects configuration,
and arguments after `--` go to the game.

Freshness checks use the reference closure in `obj/project.assets.json`, including injected
ProjectReferences. Newer source/project files trigger MSBuild; restore runs only when project files
changed. Unchanged inputs skip it; the first check after an external build requires a no-op pass.

`--watch` uses `dotnet watch run --non-interactive`. Method edits hot-patch; other changes may
restart. Hot Reload does not rerun constructors or static initializers: force a restart, such as
by changing a signature, for those edits. Launchers enabling `PublishAot` need
`StartupHookSupport=true` in Debug for the watch agent.

### Model extraction

`paradise assets extract Models/crate.glb` creates mesh, skeleton and clip reference documents,
material documents, texture files for embedded images and a prefab. The model remains source: build
cooks `.mesh` / `.skinnedmesh` to Paradise blobs and `.skeleton` / `.anim` to ozz archives. A skinned
mesh names its skeleton. Runtime consumers load cooked files and built materials. Clips retain keys
unless the model's sidecar enables `[glb] optimize = { tolerance = 0.001, distance = 0.1 }`. A mesh
document's sidecar can set `[mesh] optimize = true` to merge equal vertices and reorder triangles for
the GPU ([mesh optimization](docs/development/assets-animation.md#mesh-optimization)).

**Model sources are read-only.** No verb writes a `.glb`, `.gltf` (or its `.bin`) or any converted
source: the DCC owns its file, and identity lives in sidecars. Moving a texture or buffer a model
names does not rewrite the path inside the model; its sidecar records the file by GUID and the
pipeline follows that. Editing a material document never reaches the model.

A model source is a `.glb` or `.gltf`, or any file headless Blender imports: `.blend`, `.fbx`,
`.obj`, `.ply`, `.stl`, `.usd`/`.usda`/`.usdc`/`.usdz`, `.abc` and `.bvh`. Each has its own sidecar.
A `.gltf` is read like the GLB it describes: its buffers (a `.bin` beside it, or `data:` uris) are
read directly and a changed `.bin` rebuilds. A buffer file is found by the GUID its `.gltf`'s sidecar
records for its slot (`buffers[N]`) while the uri still spells what was recorded, and by the uri
itself when nothing is recorded yet or a re-export changed it; a buffer whose recorded GUID names
nothing and whose uri names no file is an error naming the slot. Buffer uris resolve against the
`.gltf`'s directory and must stay under `assets/`. The rest are read through
the GLB Blender converts them to (importer default axes and scale), kept at
`.editor/converted/<assets-relative path>.glb` and stamped in `asset.extras` with
the source's SHA-256, the converter version, the Blender version and every external file the import
read (textures, a `.mtl`, linked libraries) with its SHA-256. It is reused while the
source, every such file and the converter match and the Blender version does too — or while no
Blender is found. Otherwise the pipeline converts, and fails naming `PARADISE_BLENDER_PATH` when
Blender is missing; that variable, when set, is the only Blender used. Conversion needs Blender 4.4
or newer (`bpy.data.file_path_map`), and an older one fails naming both versions. A build records
those files as inputs, so editing a texture or `.mtl` reconverts on the next build (one outside the
project mount is only stamped), and a project with a converted source rebuilds everything when the
Blender version changes. A conversion during which the source or one of those files was saved is
discarded and run again. `assets mv` carries a converted GLB with its source. Companion files are ordinary
unclaimed assets: they get sidecars and build nothing. Every source's embedded images become texture
files beside it while the source keeps embedding them, and materials bind those files by identity
through the extraction record — except an image whose bytes are those of a file the conversion read
(a `.blend`'s external texture), which binds that file. An edited material document stands until
the source's material changes. A source with a rig or clips but no mesh (a `.bvh`) extracts only its `.skeleton` and `.anim`
documents. `assets convert` makes the GLB current and prints its path as the last line, for editors
that read the same GLB; it takes no `--dry-run`.

A `.blend` with collections marked as assets holds one model per asset collection; objects outside
every asset collection are not exported, and a `.blend` without asset collections stays one model.
Each asset collection is identified by the GUID in its `paradise_guid` custom property (lowercase,
hyphenated), which only tooling mints: the Paradise Assets Blender addon on save.
Conversion fails for a file with an asset collection lacking one (`asset collection '<name>' in
<file> has no Paradise GUID; save it once in Blender with the Paradise Assets addon enabled`) or
with two collections sharing one, naming both; saving with the addon enabled gives the copy its own.
Collection names must still be valid file names, unique ignoring case, since new documents are named
by them. An asset collection may not sit anywhere inside another, since its objects would be in both
models; conversion fails naming the two. Each asset exports on its own relative to its collection's
instance offset, to `.editor/converted/<assets-relative path>/<guid>.glb`, stamped as above plus
`paradiseAsset` (its GUID), `paradiseAssetName` (its collection name) and `paradiseAssets` (every
asset of the file as `{ guid, name }`); one Blender run converts them all. The `.blend` keeps one
sidecar: its `[extract]` parts and `[glb] clips` carry `asset = "<guid>"`, and its `.mesh`,
`.skinnedmesh`, `.skeleton` and `.anim` documents name theirs beside `source` with
`asset = { guid = "<guid>", name = "<collection name>" }`. The GUID is the identity; the name is a
hint, like a reference's path. A renamed collection keeps every document, file and identity:
re-extraction (or `watch`) rewrites only the name hint, and until then `verify` warns and
`verify --fix` catches it up. Extraction names a new asset's files by its collection (prefab seed
`<asset>.prefab`, `<asset>.mesh`, `<asset>.<material>.material`) under the usual `[extract]` routes.
A removed asset collection's documents keep their identity, `extract` names them, and `verify`
reports each as naming a model the source does not have. `assets convert <x.blend>` prints every
asset's GLB, `--asset <guid-or-name>` just that one's.

Routes are assets-relative:

```toml
[extract]
directory  = "models"          # common fallback
meshes     = "models"          # .mesh / .skinnedmesh
skeletons  = "animations"      # defaults to the meshes route
animations = "animations"      # .anim
materials  = "materials"
textures   = "textures"
prefabs    = "prefabs/models"
tilesets   = "tilesets"        # a kind declared by a game importer
```

Without routes, outputs stay beside the container. Kind-specific fallbacks precede `directory`;
a per-GLB `[glb] extract` folder overrides all routes. Routing affects new files only: recorded
outputs retain identity and location. Move them explicitly with `assets mv`.

Watchers freely mint/update tool-owned mesh, skeleton and clip documents. Materials, images and
the generated prefab become authored files. Extraction tracks container and document fingerprints:
re-exports update materials while retaining Paradise-only fields, an edited material document is
kept as it is, and image edits are reported. Changes on both sides require `--take-source` or
`--take-document`; neither writes the source. The prefab is created once and never synchronized.
KTX2 is build output; `verify` rejects authored KTX2 beneath `assets/`.

### References and sidecars

An authored reference is `{ guid = "…", path = "…" }`. **GUID identifies; path is a readable hint.**
`AssetIndex` resolves identity through sidecars. Stale hints are warnings repaired by `verify --fix`;
a missing identity is an error even if the hinted path exists. Renames preserve references when
the sidecar travels or the watcher relinks it by content hash. The watcher holds deleted identities
for 30 seconds, then reports remaining dangling references.

Container texture and buffer URIs use `[glb]` sidecar entries `{ slot, uri, guid, path }`. The DCC
follows the URI; the pipeline follows the GUID. `verify --fix`, `mv` and `watch` record missing
entries and catch up an entry's `path` after a move; the container itself is never rewritten, so
they report the sidecar (`<model>.meta`) as the file rewritten. A changed source URI is treated as
a re-export and resolved again. `ReferenceGraph` derives edges per
run from documents and sidecars; it is never persisted.
Moves follow dependents, removal protects referenced assets, and `refs` lists both directions.

Sidecar creation records `importer = "mesh"` using `Claims`, with appended importers taking
precedence. All later verbs honor that name. Change the line to choose another importer for an
existing asset; changing chain order affects newly claimed assets. Unknown names are errors,
missing names are repairable warnings, and a named importer declining an asset fails its build.

### Custom importers

Implement `IAssetImporter`: `Claims` examines the path and at most a header; `Import` builds it.
The global CLI can load public, parameterless importer classes from prebuilt assemblies:

```toml
[extensions]
assemblies = ["tools/assets/bin/Debug/net11.0/MyGame.Assets.dll"]
```

For extensions with source in the project, list the project paths instead:

```toml
[extensions]
projects = ["tools/YarnExtension/YarnExtension.csproj", "tools/AudioExtension/AudioExtension.csproj"]
```

Before loading an extension, the CLI runs an incremental Release publish and places the DLL and
its dependencies under `.editor/extensions/`. `YarnExtension.csproj` produces
`.editor/extensions/YarnExtension.dll`; no output path or DLL mapping is configured.
The project must retain its default assembly name (the project filename without `.csproj` or `.proj`).
It runs on every watcher start or other extension-loading command; MSBuild incrementality avoids
unnecessary recompilation. A fresh checkout needs no prepublished DLL, and restarting the watcher
picks up extension source changes. Build failures stop the command without loading an old DLL.
Each publish also retracts the files that project's previous publish produced and the new one no
longer does, so a dropped dependency does not stay resolvable beside the DLL.
Projects with colliding output names are rejected. `--dry-run` and `assets clean` skip publishing.
The `assemblies` list remains available for extensions supplied as prebuilt binaries.

Paths are project-root-relative. Importers append to the same chain used by every verb, including
watch and host play. Dynamic loading requires compatible Paradise versions; the CLI therefore
is not trimmed or NativeAOT-published. For CI, a game-owned console tool gives MSBuild control
of the complete dependency graph:

```csharp
return Paradise.Cli.BuildHost.Run(args, [.. AssetImporters.All, new MyBankImporter()]);
```

Implement `References` to expose sites and `Rewrite` to repair them; source bytes may change only
when the context permits. This integrates the kind with build, verify, watch, move, remove and refs.

Extraction uses the same importer and recorded name. Declare output kinds to enable it:

```csharp
public string Name => "crate";
public bool Claims(ImportCandidate candidate) => candidate.Asset.GetExtensionWithDot() == ".crate";
public IReadOnlyList<ExtractKindDeclaration> ExtractKinds { get; } =
[
    new("tilesets"),
    new(ExtractKind.Materials),
];
```

`HasParts`, `HasAuthoredParts`, `IsExtracted`, `Extract` and `MintReferences` have defaults for
non-container importers. Verify rejects routes for undeclared kinds. Call extraction only from
extract/watch: `ImportContext.FileSystem` is read-only, and writing build inputs would invalidate
the incremental index.

Shared extraction APIs handle these contracts:

- `ExtractionRecord` stores kind, ownership, index, name, identity and two fingerprints in the
  `[extract]` sidecar domain.
- `ToolOwned` parts follow the container; `TwoSided` documents can change on either side;
  `Blob` parts are authored bytes whose edit stays a visible divergence.
- `ExtractionSync.Decide` classifies changes and conflicts. After `TakeDocument`, the importer
  chooses what to record: the built-in extractor never writes a source, so a material records both
  sides as they stand and an image keeps its last-synced pair.
- Generated prefabs are unrecorded; validate their route immediately after writing.
- `SidecarMaintainer.Ensure` mints identity; `AssetIndex.Resolve` finds moved outputs by GUID.
  Update recorded path hints when resolving them.

See `GameExtractorTests` for a complete public-API example with routing, conflicts and moves.

## Third-party libraries

Versions are centrally managed in `src/Directory.Packages.props`; see that file for the
reasoning behind each pin.

| Library | License | Used for |
| --- | --- | --- |
| [Microsoft.CodeAnalysis.CSharp](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp) (Roslyn) | MIT | Source generators (ECS, BT, Authoring) and their tests |
| [Paradise.WebGPU](https://github.com/ParadiseEngine/Paradise.WebGPU) | MIT | Our binding of WebGPU for `Paradise.Rendering.WebGPU`, `Paradise.Ui.ImGui` and `Paradise.Ui.Noesis`, a fork of Olve.WebGPU |
| [Paradise.WebGPU.Native](https://www.nuget.org/packages/Paradise.WebGPU.Native) | MIT, BSD-3-Clause and Apache-2.0 | Dawn, the WebGPU implementation it binds; brings Microsoft's DXC (`Microsoft.Direct3D.DXC`) on Windows |
| [Vortice.Vulkan](https://www.nuget.org/packages/Vortice.Vulkan) and [Vortice.VulkanMemoryAllocator](https://www.nuget.org/packages/Vortice.VulkanMemoryAllocator) | MIT | Vulkan and VMA bindings for `Paradise.Rendering.Vulkan` |
| [Noesis.GUI](https://www.nuget.org/packages/Noesis.GUI) | Commercial (requires a NoesisGUI licence) | NoesisGUI (XAML) player-facing UI, `Paradise.Ui.Noesis` |
| [Paradise.ImGui](https://www.nuget.org/packages/Paradise.ImGui) | MIT (Hexa.NET naming clause) | Dear ImGui binding for debug/dev tooling, `Paradise.Ui.ImGui`; our unofficial [fork](https://github.com/ParadiseEngine/Paradise.ImGui) of Hexa.NET.ImGui |
| [Paradise.ImGui.Guizmo](https://www.nuget.org/packages/Paradise.ImGui.Guizmo) | MIT (Hexa.NET naming clause) | Transform gizmos for the editor's Scene panel |
| [ppy.SDL3-CS](https://www.nuget.org/packages/ppy.SDL3-CS) | MIT | SDL3 windowing/input, `Paradise.Windowing.Sdl` |
| [Ktx2.NET](https://www.nuget.org/packages/Ktx2.NET) | Apache-2.0 (wraps libktx) | KTX2 texture transcoding, `Paradise.Assets.Textures` |
| [Zio](https://www.nuget.org/packages/Zio) | BSD-2-Clause | Filesystem abstraction every asset path goes through |
| [ZstdSharp.Port](https://www.nuget.org/packages/ZstdSharp.Port/0.8.8) | MIT | Managed Zstandard compression and decoding for asset packs |
| [Tomlyn](https://www.nuget.org/packages/Tomlyn) | BSD-2-Clause | TOML reading for authored documents and `project.toml` |
| [DotRecast.Core / .Detour / .Recast](https://www.nuget.org/packages/DotRecast.Core) | zlib | Navmesh baking in `Paradise.Export` (build-time only) |
| [ozz-animation](https://github.com/guillaumeblanc/ozz-animation) archive format | MIT | `Paradise.Animation` is a managed port reading/writing ozz's v2/v7 archives (no native dependency) |
| [MikkTSpace](https://github.com/mmikk/MikkTSpace) | zlib | `Paradise.Assets.Gltf` computes tangents for meshes without them with a managed port of `mikktspace.c` (no native dependency; notice in `third_party/mikktspace`) |
| [TUnit](https://www.nuget.org/packages/TUnit) | MIT | Test framework (Microsoft.Testing.Platform) |
| [Microsoft.Coyote.Test](https://www.nuget.org/packages/Microsoft.Coyote.Test) | MIT | Systematic concurrency testing (`*.CoyoteTest` projects) |
| [BenchmarkDotNet](https://www.nuget.org/packages/BenchmarkDotNet) | MIT | Benchmarking (e.g. `Paradise.Animation.Benchmarks`) |

Not on NuGet, vendored/downloaded by the build itself:

| Tool | License | Used for |
| --- | --- | --- |
| Slang (`slangc`) | Apache-2.0 WITH LLVM-exception | Slang → WGSL and SPIR-V shader compilation, via `src/Slang.targets` |
| libktx (`ktx` CLI) | Apache-2.0 | KTX2 texture creation, via `src/Ktx.targets` |
| libktx (static wasm archives) | Apache-2.0 | Browser KTX2 transcoding, linked into the app's wasm module from `third_party/ktx/browser-wasm` or `browser-wasm-standard-eh` |
| [meshoptimizer](https://github.com/zeux/meshoptimizer) | MIT | Opt-in mesh optimization in `Paradise.Assets.Pipeline` (build-time only), from `third_party/meshoptimizer` |
| Audiokinetic Wwise | Commercial (requires a Wwise licence) | Native audio engine behind `Paradise.Audio.Wwise` (requires a licensed local SDK) |

## Releasing

Pushing a `v*` tag (or manually dispatching the *Publish NuGet packages* workflow with a
version) packs all library projects at that version and pushes them to nuget.org via OIDC
trusted publishing:

```bash
git tag v0.2.0
git push origin v0.2.0
```

## Package-specific notes

- `src/Foundation/Paradise.BLOB/README.md` — blob builders and serialization format
- `src/Simulation/Paradise.BT/README.md` — behavior tree pipeline, custom nodes, serialization
- `src/Simulation/Paradise.Physics/README.md` — collision world and query semantics
