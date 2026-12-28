# ParadiseEngine agent guide

A .NET 11 / C# 15 game engine with ECS, WebGPU and native Vulkan rendering, behavior trees and an asset pipeline.
This is the canonical agent guide; `CLAUDE.md` imports it.

Complete the requested behavior and relevant validation, including resolving failures caused
by the change. Continue through CI, release or merge work when the task includes it; report a
concrete blocker when completion depends on unavailable access or a user decision.

## Task-specific references

Use the relevant reference when changing its subsystem; unrelated tasks do not need these docs.
Paths mentioned inside the references are relative to this repository unless stated otherwise.

- Shared World/ECB initializers: [component initialization](docs/development/component-initialization.md).
- Locks, queues and thread coordination: [concurrency](docs/development/concurrency.md).
- Behavior trees, blackboards and relative-pointer blobs: [BT and BLOB](docs/development/behavior-trees.md).
- Compute, GI, shader layouts or GPU profiling: [rendering contracts](docs/development/rendering.md).
- Host lifetime, snapshots or feature settings: [hosting and features](docs/development/hosting-features.md).
- Identity, importers, extraction, references or ozz animation: [assets and animation](docs/development/assets-animation.md).
- Per-frame allocation, its benchmark and CI budget: [GC allocation](docs/development/gc-allocation.md).
- Spans, refs or pointers an owner hands out, and when an owner may be disposed: [ownership](docs/development/ownership.md).

## Build and test

Choose checks for the affected projects and behavior. The solution commands are available for
cross-project changes and CI parity; documentation-only changes need link and diff checks.

```bash
dotnet build ParadiseEngine.slnx
dotnet test --solution ParadiseEngine.slnx --output normal
dotnet build src/Simulation/Paradise.BT/Paradise.BT.csproj
dotnet test src/Simulation/Paradise.BT.Test/Paradise.BT.Test.csproj --output normal
```

Pull request CI builds and tests only the projects a change reaches through project references
and shared build files (shared inputs such as `src/Directory.*` run everything); preview the
selection with `python3 .github/scripts/select-tests.py origin/main`.

Use any .NET 11 SDK (`global.json`: `11.0.100`, `rollForward: latestFeature`); 11.0.100 is the
oldest verified to build and test the solution. CI installs the newest 11.0 SDK. Feature bands
can differ in IDE style diagnostics, which warnings-as-errors makes build errors, so keep code
clean on both. Shared properties and package versions live in `src/Directory.Build.props` and
`src/Directory.Packages.props`.

Every project under `src/` targets `$(ParadiseTargetFrameworks)` (`net10.0` and `net11.0`);
only the Roslyn source generators stay `netstandard2.0` (`TargetFrameworkTests` checks both).
Browser apps publish with NativeAOT-LLVM, which exists for .NET 10 only; `net11.0` consumers still
get the `net11.0` builds. CI compiles both and tests `net11.0` only; `dotnet test` runs both locally
when a .NET 10 runtime is installed (`--framework net11.0` to skip it), and `dotnet run` of a
project needs `-f net11.0` or `-f net10.0`. Guard .NET 11-only APIs with
`#if NET11_0_OR_GREATER` (see `Paradise.Jobs/ThreadingSupport.cs`) and reference
`Microsoft.Extensions.Logging.Abstractions` for `net10.0` when a project logs: the `net10.0`
build fails otherwise. Runtime async is `net11.0`-only.

Sample applications and their build/deployment CI live in
[ParadiseSamples](https://github.com/ParadiseEngine/ParadiseSamples). Run sample commands
from that repository. Its `Paradise.BT.Sample` enables `PublishAot` to check tree construction and ticking. Tests allow
`Reflection.Emit` for the analyzer harness. BT serialization and BLOB's
`ManagedBlobAssetReference` still need dedicated AOT publish-and-run coverage.

## Coordinates

The data contract is **right-handed, Y-up, −Z forward, +X right**, in meters, with column-major
matrices. Consume Godot/glTF values without a Z mirror. ECS and rendering core are otherwise
coordinate-agnostic; conversions belong where transforms, projections or navmesh geometry form.

## Logging and filesystems

Libraries take `ILogger` and depend only on `Microsoft.Extensions.Logging.Abstractions` (in the
.NET 11 shared framework; a package for `net10.0` builds); hosts choose providers. Use `[LoggerMessage]` on partial classes for
checked, allocation-free disabled logging. Logger parameters are non-nullable; use `NullLogger.Instance`. Pass `UPath` values intact
so hosts can render them through `ParadiseConsoleOptions.RenderValue`. Sinks must be thread-safe
for Dawn, Noesis and SDL callbacks. `Console` is reserved for program output such as verb results
and schema dumps, never library diagnostics.

Content readers take Zio `IFileSystem` and `UPath`, including pipeline/documents, `AuthoredDocument`
and Noesis XAML/texture/font providers. Hosts select archive, play-tree or memory mounts.

- Keep `/` separators verbatim. Let the mount enforce containment; confine untrusted relative
  URIs, such as GLB images, with `SubFileSystem` over the source directory.
- Use `MemoryFileSystem` in tests; mount disk fixtures relative to the test output directory.
- Wwise's native bank loader requires host paths; document equivalent exceptions explicitly.

## Style and Git

`.editorconfig` is enforced with warnings-as-errors: Allman braces, four spaces, file-scoped
namespaces, LF; `_camelCase` private/internal fields, `s_camelCase` statics and PascalCase constants
and public members. Prefer keyword types, omit `this.`, and preserve zero-allocation unmanaged
paths with structs, `ref` and `Unsafe` where required.

C# 15 is enabled. Its `union` types are structs over one `object`, so a value-type case boxes
on every assignment: keep them off render, ECS and job paths, where flat structs with a kind
field (such as `BindGroupEntryDesc`) stay the pattern. `closed` hierarchies suit cold-path
results and documents. Runtime async (`Features=runtime-async=on`) is on only for `*.Test`
projects: browser-wasm (Mono) cannot run it and Coyote 1.7.11 cannot rewrite it, and one
library package serves every runtime (see `src/Directory.Build.props`).

Return empty collections instead of null, using shared instances such as `AssetReferences.None`.
Null represents an absent single object.

Prefer self-explanatory code: use clear names, small cohesive methods and straightforward control
flow instead of explanatory comments. Do not add comments that restate the code, narrate steps or
label obvious sections. Before adding a comment, improve the code's clarity where practical.
Add a concise comment only when it captures non-obvious rationale, constraints, failure modes or
cross-language contracts that the code cannot express. Remove redundant or stale comments in code
you touch; preserve useful rationale and required documentation. When XML documentation is needed,
keep summaries to one sentence and put rationale in remarks; do not add boilerplate documentation.

Feature branches start from `main`; PRs go to quabug and squash-merge. Issue fixes put
`Closes #NNN` at the top of the PR body and in the commit message, one line per issue; use
`Towards #NNN` only for deliberately partial work. Commit and push only when requested or
already authorized by the task.

Release, or bump the version, by pushing a `vX.Y.Z` tag on a `main` commit, nothing else: no PR
and no version commit. `publish-nuget.yml` packs every package with the tag's version. The
`-dev` `<Version>` in `src/Directory.Build.props` is only a local default and is not bumped
per release.
This is an independent repository; keep commits scoped to it. Use a separate worktree for
each implementation task and run Git/builds through physical paths. Do not stash a shared
checkout: another session may be editing it.

Do not modify any other repository unless the user explicitly asks for it: no edits, commits,
branches or pull requests there or in a local clone of it. That includes this organization's
own, such as [Encore](https://github.com/ParadiseEngine/Encore),
[Paradise.ImGui](https://github.com/ParadiseEngine/Paradise.ImGui) and ParadiseSamples. When a
task here seems to need a change elsewhere, report what is needed and leave the decision to the
user.
