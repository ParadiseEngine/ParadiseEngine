# Paradise.Rendering.ShaderReload

Shader hot reload for development builds. Edit a custom material program's Slang source, or a
header it includes, save, and the next frames draw with it: no rebuild, no restart, the scene and
its materials stay loaded.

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

`Unwatch` a program before releasing it. A host that wants it behind a switch reads its own
configuration (a command-line flag or a `[[features]]` entry of its own) and creates the reloader
or not; nothing in the engine turns it on.

## What happens on a save

1. The watcher sees a file the program depends on change: its source, or anything slangc reported
   it included. An edit to a shared header recompiles every watched program that includes it,
   and only those.
2. After the files are left alone for the debounce (150 ms by default), the program compiles on a
   worker thread with the build's arguments and WGSL patch. The frame never waits for it.
3. `ApplyPending` hands the program to `PbrRenderer.ReloadMaterialProgram`, which validates it as
   registration does and requires the group-2 layout the program's materials were built with,
   then drops the program's cached pipelines so they rebuild.

A compile error is logged with the compiler's diagnostics, file and line included; a refused
program (a changed group-2 layout, or groups 0, 1 and 3 that no longer fit the frame) is logged
with the binding at fault. Either way the old program keeps drawing, and saving a fixed file
recovers. To change a program's own parameters, register it again.

## Pieces

- `SlangShaderManifest`: what the build compiled with, from the manifest `Slang.targets` writes.
- `SlangCompiler`: one shader compiled exactly as the build compiles it, into files and a
  `ShaderProgramDesc`, or the compiler's diagnostics.
- `ShaderWatcher`: dependency tracking, debouncing and background compiles for programs watched
  under integer keys, each made of one shader or several replaced together.
- `MaterialProgramReloader`: a `ShaderWatcher` whose keys are the PBR renderer's program IDs.
