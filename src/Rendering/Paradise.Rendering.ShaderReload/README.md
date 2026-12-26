# Paradise.Rendering.ShaderReload

Shader hot reload for development builds. Edit a custom material program's Slang source, a surface
shader's file, or a header either includes, save, and the next frames draw with it: no rebuild, no
restart, the scene and its materials stay loaded.

It is a development tool. No other Paradise package references it, it runs `slangc` (the build's
pinned copy, found through the build's shader manifest), and Release builds do not copy the
manifest it reads. The browser backend is not supported.

## Turning it on

Build the game in Debug (or set `SlangShaderManifestToOutput=true`): `Slang.targets` then copies
`<assembly>.slang-shaders.json` beside the application. Create a reloader with the manifest of the
assembly whose shaders the game registered, watch each program to edit, and apply what compiled
on the render thread before each frame:

```csharp
using Paradise.Rendering.ShaderReload;

using var reload = new MaterialProgramReloader(pbr, SlangShaderManifest.ForAssembly(typeof(Game).Assembly), logger);
var water = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(Game).Assembly, "Shaders.water"));
reload.Watch(water, "water");            // the shader's file name, as in Shaders.<name>

// every frame, on the render thread:
reload.ApplyPending();
pbr.RenderFrame(scene);
```

A surface shader (`SlangSurfaceShader`) is watched the same way, by its file name:

```csharp
var burn = pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(Game).Assembly, "Shaders.burn"));
reload.Watch(burn, "burn");             // a surface's name: its programs are generated again
```

A surface built to read [material records](../../../docs/development/rendering.md#material-records) as well
(`Bindless="true"`) keeps them through a reload: its record programs are generated and compiled with the
others and replaced together. A whole program registered with a record program
(`MaterialProgramOptions.RecordProgram`) keeps its records when both shaders are watched under its ID;
watched alone, its first edit leaves it without a record program and its materials draw from their bind
groups from then on:

```csharp
reload.Watch(lava, manifest.Find("lava"), manifest.Find("lava.bindless"));
```

The engine's own programs (`pbr`, `shadow`, `depthNormalPrepass`, `bloom`, the post effects and the
rest) reload too, for a game built against the engine's source (a project reference, outside
Release), whose build copies `Paradise.Rendering.Pbr.slang-shaders.json` beside the application; the
packages carry no such manifest:

```csharp
reload.WatchEngineProgram("shadow");   // one, by its file name under Paradise.Rendering.Pbr/Shaders
reload.WatchEnginePrograms();          // or all of them; each compiles once in the background first
```

An engine program's edit must keep its interface: its entry points, bindings, vertex inputs and the
fields of its buffers, which the renderer built its bind groups and uniform data around. One that
does not is refused, naming what changed.

`Unwatch` a program before releasing it. A host that wants it behind a switch reads its own
configuration (a command-line flag or a `[[features]]` entry of its own) and creates the reloader
or not; nothing in the engine turns it on.

## What happens on a save

1. The watcher sees a file the program depends on change: its source, or anything slangc reported
   it included. An edit to a shared header recompiles every watched program that includes it,
   and only those.
2. After the files are left alone for the debounce (150 ms by default), the program compiles on a
   worker thread with the build's arguments and WGSL patch. The frame never waits for it.
   A surface shader is generated first, as `SlangSurfaceShaders.targets` generates it: the probe
   compiles again to learn whether the file defines `displace`, and the main, depth and motion
   programs' sources, with those of its record programs where the build made them, are written
   (byte for byte the build's) and compiled at once. The generated
   sources are not watched; the surface's file and what its programs include are.
3. `ApplyPending` hands the program to `PbrRenderer.ReloadMaterialProgram`, a surface's to
   `PbrRenderer.ReloadSurfaceShader`, or an engine program to `PbrRenderer.ReloadEngineProgram`
   (which rebuilds every pipeline any part of the renderer built from it), which validates it as registration does and requires the
   group-2 layout the program's materials were built with, then drops the program's cached
   pipelines, every pass's, so they rebuild.

A compile error is logged with the compiler's diagnostics, file and line included; a refused
program (a changed group-2 layout, or groups 0, 1 and 3 that no longer fit the frame) is logged
with the binding at fault. A surface edit that adds or removes `displace` is refused by the
surface's name: its materials were made for a surface that does or does not move its vertices, in
every pass, so that edit needs a restart. Either way the old program keeps drawing, and saving a
fixed file recovers. To change a program's own parameters, register it again.

## Pieces

- `SlangShaderManifest`: what the build compiled with, from the manifest `Slang.targets` writes.
- `SlangCompiler`: one shader compiled exactly as the build compiles it, into files and a
  `ShaderProgramDesc`, or the compiler's diagnostics; `GenerateSurface` and `CompileSurface` do
  the same for a surface shader's generated programs.
- `ShaderWatcher`: dependency tracking, debouncing and background compiles for programs watched
  under integer keys, each made of one shader, several replaced together, or a surface shader.
- `MaterialProgramReloader`: a `ShaderWatcher` whose keys are the PBR renderer's program IDs.
