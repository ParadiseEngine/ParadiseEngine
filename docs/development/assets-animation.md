# Asset pipeline and animation

Runtime renderers consume cooked geometry spans, engine-owned material descriptions and
upload-ready textures; source-container import stays in build tooling and KTX2 decoding in the loader. See [runtime render assets](runtime-render-assets.md)
for the API migration, ownership boundary and cooked upload examples.

### Identity and outputs

`AssetReference` is `{ guid, path }`: **GUID identifies; path is a readable hint**.
Pass `AssetReference` across reference APIs, not a raw path.
Share one `AssetIndex` scan across build, bake, resolve, verify and repair. Resolve with
`AssetIndex.AssetOf`, never `assetsRoot / reference.Path`; key caches and cycle checks by GUID.
Stale paths after external renames are warnings, repairable with `verify --fix`; missing GUIDs are
errors. `assets mv` updates hints eagerly while retaining sidecar identity.

A model source (`.glb`, `.gltf`, or a format in `BlenderModelConverter.Extensions`) is source only and builds no output. Tool-owned
`.mesh`, `.skinnedmesh`, `.skeleton` and `.anim` documents name its parts with `{ source, asset,
slot, name, index, hash, skeleton }` (`asset` only for one model of a `.blend` holding several). Prefabs reference those documents, not the model. Meshes cook to
aligned native MeshBlob data (magic/version first); skeletons and clips cook to ozz archives. Clip
lookup uses name, then content hash, then index.

The GLB determines rigid versus skinned kind. A skinned document names its `.skeleton`, its own
model's or a shared one (see [shared skeletons](#shared-skeletons)); MeshBlob v3 stores that
skeleton's **built path**. Kind mismatches are build errors; when the GLB gains or
loses its rig, replace the stale document with a fresh identity.

Every GLB read of a model source goes through `ModelSource.ReadGlb`. A `.gltf` is a direct source
like a `.glb`: `GltfFile` concatenates its buffers (relative files read through `fileSystem`, so a
build records a `.bin` as an input, or `data:` uris) four-byte aligned into one BIN chunk,
re-offsets the buffer views and moves `data:` images into buffer views, so extraction treats them
as embedded; image uris stay relative to the `.gltf`. Buffer uris follow the image rule
(`MeshContainer.AssetPathFor`: percent-decoded, relative, confined to `assets/`), and each buffer
view must lie within its own buffer with a glTF-legal `byteStride`, or the read is an
`InvalidDataException` naming the view. A `.gltf`'s buffer files are container references like its
images: `MeshContainer` reads `buffers[N]` slots beside `images[N]` (a `data:` buffer names no
file), so the sidecar records a `.bin` by identity and `assets mv`, `rm`, `refs` and `verify --fix`
follow it as they do a texture. `GltfFile` finds a buffer by that recorded GUID while the uri still
spells the recorded one — through the `AssetIndex` passed to `ReadGlb` (extract, verify and the
mesh cooks pass theirs), or without one at the path the sidecar last recorded when the sidecar
there carries the GUID — and by the uri otherwise (nothing recorded yet, or a re-export changed
it). A recorded GUID nothing carries and a uri naming no file is an `InvalidDataException` naming
`buffers[N]`.

**No model source is ever written.** Sources are read-only, identity lives in sidecars, and the
DCC owns its file: nothing in the pipeline writes a `.glb`, a `.gltf` or its buffers, or a converted
source. `MeshReferences` reconciles only the sidecar: a moved file keeps the uri the container
spells and has its recorded `path` caught up. A converted source (every
extension in `BlenderModelConverter`'s import table, from which `ModelSource.IsConverted`,
`GlbImporter` and `assets convert` derive) is read through `fileSystem` (so a build records it as
the input), then through its converted GLB at `.editor/converted/<assets-relative source>.glb`,
written on the host because a build's observed file system is read-only. The conversion script
dispatches on extension, exports the GLB and lists the external files the import read, also when
the import or export fails;
`BlenderModelConverter` stamps `asset.extras` with `paradiseSourceSha256`, `paradiseConverterVersion`,
`paradiseBlenderVersion` and `paradiseDependencies` (`[{ path, sha256 }]`, paths relative to the
source's directory with `/`), a contract shared with the Blender addon. Bump `ConverterVersion`
whenever the script or export settings change. Reuse needs a matching source hash, converter version
and every dependency hash, plus a matching Blender version unless no Blender is found; each
dependency is hashed through `fileSystem` on every read, so a build records it and a changed texture
or `.mtl` rebuilds; one `fileSystem` cannot reach (another drive, or above a project-rooted mount)
is hashed on the host, so it is stamped and checked but is not a build input. The stamp's Blender
version is not a file either, so the importers that cook from a model declare `converter=` and
`blender=` (the `blender --version` line, empty without Blender) as their cache signature
(`ModelSource.ConversionSignature`), which joins the index environment when the project has a
converted source; only then is Blender run to ask. A stale GLB without Blender is an
`InvalidDataException` naming `PARADISE_BLENDER_PATH`; the script needs Blender 4.4 or newer
(`BlenderModelConverter.MinimumBlenderVersion`: `bpy.data.file_path_map` arrived in 4.4) and exits
naming the found and required versions. Each conversion notes its start time; when the source or a
listed dependency was written or removed since, or the source's hash changed, the result is
discarded and converted again, up to three attempts. The persisted GLB is the only cache of a
successful conversion; the process remembers per source only its latest failure (and, for a memory
mount, which converts in a temporary directory and persists nothing, its GLB). A remembered failure
stands while the source hash, the Blender version and the hash of every file the failed run listed
are unchanged, so fixing a `.mtl` under a running watch converts again; a run that failed before
listing anything (a `.blend` Blender could not open, a crash) is keyed on source and Blender alone.
`AssetMover` moves `.editor/converted/` entries with their sources (the whole-source GLB and the
per-asset directory), and deletes those of a source that changed extension.

`[convert] deform_bones_only = true` in `project.toml` exports a `.blend`'s armatures with
deformation bones only (the glTF exporter's `export_def_bones`): bones with `use_deform` off —
control, IK and mechanism bones — leave the converted skeleton, the skin's joints, the cooked ozz
skeleton, the palette and every clip. `ModelSource` reads it from the source's project, so `build`,
`watch`, `extract` and `convert` share one answer, and `paradise assets convert --deform-bones` or
`--all-bones` overrides it for one run. It applies to every asset collection of a file, and a `.blend`
with no armature converts as before. Other formats ignore it. The choice is stamp input
(`paradiseDeformBonesOnly`, written only when true, so GLBs from before the option still read as
full skeletons): a GLB made the other way converts again, and the manifest's hash in the build
environment rebuilds what was cooked from it. A joint the runtime needs beyond skinning must itself
deform under this setting: the root-motion bone (`root_bone`, see [root motion](#root-motion)) and
every joint an attachment reads through `JointPoses` (weapon sockets, hand mounts). Mark such bones
`use_deform` in Blender, with no vertex weights if nothing should follow them; a non-deform bone is
absent from the export, and the clip cook reports a `root_bone` it cannot find.
`MeshContainer` names no files for a converted source (its GLB embeds every image). For every
source, extracted images are files beside it while it keeps embedding them, and materials bind them
through the extraction record; an external image binds through the identity the sidecar records for
its slot, else its uri. A material pairs with its recorded document by its own name when that name
occurs once in the model and was never repeated in the record, else by a unique glTF-expressible
fingerprint (a rename), else by index among what is still unpaired. Paired materials keep their
documents before a new one picks a free stem, so inserting or removing a named material moves no
other document, and two materials never share one. Unnamed or repeated names pair only by content
or index, so identical unnamed materials can still trade documents. A
document-side material edit records both fingerprints as they stand, so the document holds until
the source's material changes. A material document holds glTF's metallic-roughness values,
`alphaCutoff`, `KHR_materials_transmission` and the base color's `KHR_texture_transform` always,
and, only where the source has them (#571), the other four textures' transforms
(`<Texture>UvOffset`, `UvScale`, `UvRotation`) and the factors of `KHR_materials_clearcoat`,
`_sheen`, `_anisotropy`, `_specular`, `_ior`, `_iridescence` and `_diffuse_transmission` (`ClearcoatFactor`,
`SheenColorFactor` and so on, colours as three linear numbers): a material without them extracts to
the document and the fingerprint it did before. The extensions' textures follow the same rule (#578):
`ClearcoatTexture`, `ClearcoatRoughnessTexture`, `ClearcoatNormalTexture`, `SheenColorTexture`,
`SheenRoughnessTexture`, `AnisotropyTexture`, `SpecularColorTexture`, `SpecularTexture`, `IridescenceTexture`,
`IridescenceThicknessTexture`, `TransmissionTexture`, `DiffuseTransmissionColorTexture` and `DiffuseTransmissionTexture`,
with a transform for each slot the renderer binds (`ClearcoatUvOffset`, `SheenUvOffset` and so on). The renderer binds five
of glTF's pairs as one texture, so the
`.material` build packs them (`TexturePacking`) into a companion of the built material, such as
`crate.lacquer.clearcoat.packed.ktx2`, and names only that. A pair that is one image already is used as it is. A lone
texture of a pair is packed too, with white in the other's channels, since glTF gives those no meaning. The smaller
of two sizes is filtered up. The pair takes one transform, the first texture's: extraction warns, by
name, where the second's differs. Packing decodes through `ktx`, as encoding does. The document alone holds what glTF
cannot say, and a re-extraction keeps it: `DetailColorTexture`, `DetailNormalTexture`, `DetailColorStrength`,
`DetailNormalStrength` and `DetailUv…`; `HeightTexture`, `HeightScale`, `HeightSteps` and `HeightUv…`; `Triplanar`
(true or false), `TriplanarScale` and `TriplanarSharpness`. An embedded image whose SHA-256 equals a
stamped dependency under `assets/` (the exporter embeds an unmodified external texture as its file's
bytes) binds that file instead of being extracted, and is not recorded. A GLB with skins or
animations but no drawable mesh extracts `.skeleton` and `.anim` documents only: no mesh document
and no prefab seed.

#### Several models in one `.blend`

A `.blend` with collections whose `asset_data` is set is one model per such collection (local, not
linked); objects in no asset collection are not exported, and a `.blend` with none is one
whole-file model. An asset is identified by the collection's `paradise_guid` custom property, a
canonical lowercase hyphenated GUID minted only by tooling (the Blender addon's save handler); the
engine never writes a `.blend`. The conversion script fails the file for
an asset collection without a valid one (`asset collection '<name>' in <file> has no Paradise GUID;
save it once in Blender with the Paradise Assets addon enabled`) or two sharing one (Blender copies
custom properties on duplicate), naming both. It also rejects a collection name that is not a file
name on every platform or that collides ignoring case (a new asset's documents are named by it), and
an asset collection nested anywhere under another (its objects would be in both models), naming
both. It exports each collection alone (active collection with nested, active scene; its layer and
every ancestor layer un-excluded) with its roots moved by `-instance_offset` through
`delta_location`, so each asset's origin is its collection's instance offset and an animation of
location is unaffected, to `<guid>.glb`, and lists the assets as `[{ guid, name }]`.
`Convert` returns the whole-source GLB or one GLB per asset (`ModelAsset`: GUID and name), never
both; `ModelSource` persists them at `.editor/converted/<rel>.glb` or
`.editor/converted/<rel>/<guid>.glb`, deleting the other form and assets no longer exported. Each
per-asset GLB is stamped as above plus `paradiseAsset` (its GUID, checked by `IsCurrent`),
`paradiseAssetName` (its collection name) and `paradiseAssets` (every asset as `{ guid, name }`,
ordered by GUID), a contract shared with the Blender addon. One current GLB names the assets, but
`ModelSource.Assets` answers from the stored conversion only while every listed asset's GLB is
current (the writes are not atomic as a set, and a GLB may be deleted); otherwise it converts again.
`ConverterVersion` is 4. `ModelSource.ReadGlb(..., asset)` reads one asset by GUID; the whole of a
file with assets, an unknown GUID, or an asset of a source that cannot hold them is an
`InvalidDataException` (`ModelSource.AssetProblem`). `assets convert --asset` takes a GUID or a
collection name (`ModelSource.FindAsset`).

The `.blend` has one sidecar. `ExtractedPart.Asset` (`asset = "<guid>"` in each `[extract]` part)
names the model a part is of; `GlbImportSettings.ReadExtraction(meta, asset)` and `WriteExtraction`
work on one model's parts and keep the others', `ReadExtractions`/`WriteExtractions` on all. Model
documents carry an optional `asset = { guid, name }` beside `source` (`MeshReferenceDocument.Asset`,
a `ModelAsset`), whose GUID cooks, verify, scene geometry and navigation baking pass to `ReadGlb`;
the name is a hint, like a reference's path half. References, `mv` and `rm` are unchanged since the
edge is still the `.blend`'s GUID. `AssetExtractor` runs once per asset, keyed by its GUID, so a
renamed collection finds its recorded documents and rewrites only their name hint (reported as
`updated: asset collection '<old>' is named '<new>' now`); a new asset's files take its collection
name as their stem under the manifest's routes. Before extracting replacements, it removes the
tool-owned `.mesh`, `.skinnedmesh`, `.skeleton` and `.anim` documents and their sidecars for models
the source no longer holds: a removed collection, one given another GUID, or the whole-file model
of a file that gained collections. A current conversion must establish which models remain before
anything is removed. Ownership comes from each document's source and asset GUIDs, not recorded path
hints, so moved documents and leftovers whose extraction records were already forgotten are cleaned
up too; malformed or temporarily unreadable documents and documents of other sources are left alone. Removed models' parts
are dropped from the extraction record. The watcher reconciles even an empty source after its last
collection is removed, and the next successful build sweeps the obsolete cooked output.
A model that still exists but temporarily has no geometry, rig or clips keeps its extraction record
during watch, including moved document identities and paths, so restoring its contents does not
create duplicate documents.
Materials, textures and prefab seeds remain authored assets: they are not deleted or rewritten,
and authored references to a removed document must be repaired or removed by the author.
This includes references to a whole-file mesh when its `.blend` gains asset collections: the
pipeline does not guess which collection should replace that mesh.
`ProjectVerifier` still reports unresolved model references as errors and stale name hints as
warnings that `verify --fix` (`MeshReferenceStep.Rewrite`) repairs.
The Blender addon's per-clip settings, `[glb] clips = [{ asset?, index, name, root_motion?, root_bone? }]`
with `asset` the model's GUID, are kept verbatim by `GlbImportSettings` (an entry with a `guid` is
the legacy extraction record) and read by the clip cook; see [root motion](#root-motion).

`ImportContext.RequireRuntimeAsset(reference, out problem)` asks the referenced asset's own importer
(`IAssetImporter.BuiltPath`) where output lands. Textures
become KTX2, prefabs/configs use the profile extension, and mesh/skeleton/clip/material/audio/binary
retain their paths. Built `.material` uses TOML or JSON by profile, detected by its first character.
Both prefab and material baking use this API; runtime readers never derive paths by convention.

It also records the returned cooked path as a runtime dependency for selective packs
(`[build.profiles.<name>] pack_roots`), which is why it is named for that: a document that spells
another asset's built path needs that asset shipped. The overload taking a relative cooked path
declares direct runtime paths or companion outputs for custom importers. Reading a source and `Resolve`
record cook inputs only: do not use them to declare a shipped dependency. These runtime edges
apply to every output of an import and persist in build index version 6. Prefab instances are
resolved before references are recorded, so an inlined child needs no separate shipped prefab.
See [asset packs](../asset-packs.md) for root selection and release manifest semantics.

### Texture presets

A texture's preset (`color`, `color-linear`, `data` or `normal`) comes from, in order:

1. `[texture] preset` in its sidecar.
2. The `.material` slots that bind it (`MaterialTextures`). Bound to several, it takes the most
   specific: normal, then data, then colour.
3. The words of its file name (`TextureEncodePolicy.PresetFromImageName`).

The second depends on files the texture does not name, so its build index entry records the answer
as a `MaterialUse` input: adding, editing or deleting a material re-encodes exactly the textures
whose preset that changes. A new texture slot needs its preset in `MaterialTextures`.

`extract` records the preset of each image it creates, and updates it when a re-export binds the image
to another slot. It leaves alone a preset the author changed and an image that has none. The recorded
preset outranks the material, so after binding an extracted image to another slot by hand in the
`.material`, change the preset in the image's sidecar too, or delete it to follow the material.
`verify` refuses a texture in a normal slot whose sidecar sets any other preset: the runtime reads a
normal map's Y from alpha, where only `normal` puts it.

### Mesh optimization

A `.mesh` or `.skinnedmesh` document can have its cooked geometry reordered for the GPU by
[meshoptimizer](https://github.com/zeux/meshoptimizer). It is off by default and opted into per asset, in the
sidecar of the mesh document (`crate.mesh.meta`, not the model's):

```toml
[mesh]
optimize = true
```

| Key | Default | Meaning |
| --- | --- | --- |
| `optimize` | `false` | Runs the three lossless steps below; without it no key may be set and the mesh cooks as it always did |
| `deduplicate` | `true` | Merges vertices whose every attribute is bitwise equal: position, normal, UV, tangent and, in a skinned mesh, joints and weights |
| `vertex_cache` | `true` | Reorders triangles so that the GPU reuses transformed vertices |
| `vertex_fetch` | `true` | Orders vertices by first use |
| `overdraw` | absent | A ratio from 1.0 to 3.0: also moves runs of triangles to shade fewer hidden pixels, using the vertex cache at most about that much worse (1.05 is 5%). Needs `vertex_cache` |

`verify` and the build refuse an unknown key, a value of the wrong kind and a combination that would do nothing, and
`verify` warns of `[mesh]` in a sidecar whose importer does not read it, such as the model's.
`MeshOptimization` runs after the cook (and a shared skeleton's rebinding) and before the blob is written.

- **What is kept.** Each draw is optimized alone, so its triangles, their winding and first corner, its material slot,
  node, skin and name, the order of the draws, the skin and the skeleton's path stay. Vertex values are copied, never
  recomputed. Vertices no triangle uses are dropped, and the bounds are those of the vertices left. The blob's format
  is the same, and the runtime needs nothing new.
- **Order-sensitive geometry.** Triangle order shows where blended triangles of one draw overlap, and in a shader that
  reads the primitive index; set `vertex_cache = false` for such a mesh, which keeps every draw's triangle order. The
  build does not guess from the model's alpha mode, since a material can be replaced after the cook. Vertex numbers
  change under any step, but `PbrMeshAssetType` renumbers them by first use when it loads a mesh anyway.
- **The image can change by a few pixels.** The triangles are the same, but their new order can change the colour of
  scattered pixels along triangle edges. In a full game on Dawn/Metal (Apple M3 Max, 1920x1080) up to 0.12% of the
  pixels moved by more than 2 of 255 levels, a few of them by up to 78; with `vertex_cache = false` most of its scenes
  matched exactly. Why the order shows there is not known. Compare such images with a tolerance, or keep the order.
- **What it is worth.** `PbrMeshAssetType` already uploads vertices in first-use order, so `vertex_fetch` changes the
  built file and not what that loader uploads. Merging helps models exported without shared vertices; reordering helps
  those whose exporter left the triangles in authoring order. The build logs each mesh's vertex counts and simulated
  cache misses; whether a frame gets faster is for a profile to say.
- **Navigation bakes** (`CookedMeshes`) read the model's own order, so setting this changes no baked result.
- **Identity.** The sidecar is the mesh's input, so changing a setting rebuilds that mesh.
  `MeshImporter` and `SkinnedMeshImporter` put `MeshOptimizer.Identity` (the release and a digest of
  `third_party/meshoptimizer/meshoptimizer.manifest.json`) in their cache signature, so another optimizer rebuilds too.

The native library is vendored in `third_party/meshoptimizer` for the hosts that build assets: Windows and Linux on
x64 and arm64, and macOS on arm64. Only `Paradise.Assets.Pipeline` and the `paradise` tool ship it. On another host,
building an opted-in mesh is an error that says so, and everything else builds. `build.py` there cross-compiles all five
from the pinned commit with one compiler (`pip install ziglang`) and `-ffp-contract=off`: clang otherwise fuses
multiply-adds on arm64 and not on x64, and the simplifier then picks other triangles.
`MeshOptimizerTests.every_host_returns_the_same_bits` compares each host with recorded digests, and CI rebuilds the
libraries when they change and compares the bytes.

`MeshOptimizer` also wraps the simplifier (`Simplify`, `SimplifyWithAttributes`, `SimplifyScale`) for generated
levels of detail; no build step calls it yet.

`OptimizedMeshImageTests` (Paradise.Runtime.Test) builds rigid and skinned models with and without the setting and
compares the frames a GPU draws of them, which are equal: opaque, alpha tested and, with `vertex_cache = false`, blended.
Those are small meshes in a plain scene, so the test does not show the edge pixels described above.

Measured in a Release build on an arm64 Mac with models of [glTF-Sample-Assets](https://github.com/KhronosGroup/glTF-Sample-Assets)
(`optimize = true` alone). ACMR is simulated transformed vertices per triangle, with a 16-entry FIFO cache emptied at each draw. The
time is the optimization's alone; simulating the cache for the build's log line adds up to 40 ms (ABeautifulGame):

| Model | Triangles | Vertices | Blob bytes | ACMR | Added cook time |
| --- | --- | --- | --- | --- | --- |
| DamagedHelmet | 15,452 | 14,556 → 14,556 | 884,248 → 884,248 | 1.070 → 0.989 | 1.7 ms |
| Lantern | 5,394 | 4,145 → 4,145 | 263,912 → 263,912 | 0.990 → 0.833 | 0.5 ms |
| Sponza | 262,267 | 192,496 → 192,493 | 12,389,980 → 12,389,836 | 0.815 → 0.811 | 33 ms |
| ABeautifulGame | 1,500,224 | 942,428 → 939,836 | 63,241,260 → 63,116,844 | 0.923 → 0.751 | 180 ms |
| Fox (skinned) | 576 | 1,728 → 434 | 146,912 → 43,392 | 3.000 → 0.804 | 0.2 ms |
| CesiumMan (skinned) | 4,672 | 3,273 → 3,273 | 319,332 → 319,332 | 2.076 → 0.830 | 0.6 ms |
| BrainStem (skinned) | 61,666 | 34,159 → 34,090 | 3,475,684 → 3,470,164 | 1.759 → 0.668 | 11 ms |

### Texture encode time

Textures are the slowest part of a cold build: every PNG/JPEG becomes UASTC KTX2 through `ktx create`.
Four things keep that out of the edit loop.

- **Profile.** `texture_quality = "fast"` encodes UASTC level 0 with Zstandard level 3; `"full"`
  encodes level 2 with level 10 and is what ships. A build that names no `--profile` uses
  `[build] default_profile` when the manifest declares one, else the built-in defaults (full quality).
  `paradise new` scaffolds `default_profile = "dev"`, so `assets build`, `assets watch` and
  `host play` iterate fast and shipping says `--profile release`:

  ```toml
  [build]
  default_profile = "dev"

  [build.profiles.dev]
  texture_quality = "fast"

  [build.profiles.release]
  texture_quality = "full"
  ```

- **Parallelism.** `assets build`, `host play` and `assets watch` encode textures on every core
  (`BuildRunner.Workers`, `AssetWatcher.Workers`).
- **The artifact cache.** An encode is keyed by the source bytes, the full `ktx create` argv and the
  tool version, so a texture is encoded once per setting, whatever the branch or output tree.
  The cache defaults to `.editor/cache`, which `assets clean` deletes; use `assets clean --keep-editor`
  to keep it, or point `PARADISE_EXPORT_CACHE` at a directory outside the project
  (`~/.paradise/cache`) so clones and worktrees share one. In CI, restore and save that directory
  (for example `actions/cache` keyed on the ktx version) so a run only encodes the textures that changed.
- **One build tree per profile.** Switching profiles re-cooks the tree but fetches each texture's
  encode from the cache once it has been built at that quality.

Measured with ktx 5.0.0-rc2 on 12 cores, 22 detailed 1024² textures: full quality one at a time
(the old watch loop) took 18.0 s, full in parallel 8.4 s, fast in parallel 1.7 s; a cache hit costs
a file copy.

### Incremental watching

`AssetWatcher` keeps one `AssetIndex`, `ReferenceGraph` and `BuildRunner` for the session.
Startup scans the inventory once, maintains sidecars, and reads actual document references,
including orphaned model documents absent from extraction records. A normal edit refreshes
only changed identities and outgoing edges. Incoming edges to deleted identities remain for
diagnostics; duplicate GUID resolution stays deterministic and verification reports conflicts.

Generated writes and removals update the same indexes before the build, without waiting for OS
notifications. Matching notification echoes do no further work; external sidecar edits are real
changes. Renames update both spellings, preserve identity and follow reverse references, with
mid-edit dependents deferred. Case-only moves preserve exact output spelling. A new event spelling
that differs from an indexed name only by case probes that one directory: APFS can announce a
rename as two creates, while a case-sensitive mount can genuinely contain both files. Delayed
events using the old spelling resolve to the surviving name. Blender's rename of an old save to
an ignored `.blend1` backup never carries away the live source's sidecar.

Removed-model cleanup examines the source's reverse dependents, then proves ownership from each
document's source and collection GUIDs before deleting it. Materials, textures and authored
prefabs are not cleanup candidates. Temporarily empty collections retain document identities.

Warm builds select candidates from recorded **content and presence inputs**, plus changed
identities and reference dependents. Unchanged build-index entries, manifest records and output
claims survive. Cleanup removes only obsolete outputs of selected or deleted sources, and checks
collisions against clean outputs; ordinary edits do not enumerate the source or output tree.
External input and output metadata are checked on each build because the filesystem watcher
covers `assets/`, not those paths. Missing or changed outputs are revalidated by content hash.

Startup, explicit Rebuild, `AssetWatcher.Invalidate()` (including watcher errors), directory
events and manifest changes perform full reconciliation. Current ignore rules are reapplied.
Renames and deletes queued in the same batch still carry or quarantine their identities before
the rescan, and references to carried or relinked identities are caught up afterwards, so a Finder
move beside a directory event keeps its GUID and leaves the tree as tidy as `mv` would.
Profile, target, importer code, encoder, converter or Blender changes invalidate build reuse.
An importer whose output also depends on something it neither reads through
`ImportContext.FileSystem` nor ships in its code (an external tool's version, a setting read from
outside `assets/`) declares it as `IAssetImporter.CacheSignature`; anything else is reused stale.
One whose signature costs a tool run overrides `CacheSignatureFor(context)` and returns empty when
`context.Sources` holds nothing the tool shapes: `MeshImporter`, `SkinnedMeshImporter` and
`AnimationImporter` state the converter and Blender versions this way, so `BuildRunner` names no tool.
After a failed or interrupted build, successful session state is not promoted; the next attempt
fully verifies the tree. Persisted reuse requires a completed manifest and valid output hashes,
so reverting an input cannot bless half-written output. Explicit full recovery also detects
unreported source changes and output corruption that preserved size and timestamp.

### Navigation baking

The canonical baked navigation asset suffix is `.navmesh`. The navmesh importer validates its
Detour MeshSet and copies it unchanged to the same relative built path. A prefab's navigation
reference uses the asset's sidecar GUID and its `.navmesh` path; the old `.navmesh.bin` suffix is
not an importer input.

`SceneNavigationBaker` bakes from the canonical level prefab. It expands prefab instances and
composes world transforms (`SceneGeometry`), then reads each mesh document as the cooked mesh
the build writes for it: `CookedMeshes` runs the same cook step as the `.mesh`/`.skinnedmesh`
importers, so rigid draws arrive with their node transforms baked and a `.blend` asset's mesh
comes from its converted GLB. Each model is cooked once per bake; a built blob is never read
back, because only a build computes the index environment that proves one current. Schema
fields marked `authoredBy: mesh` supply geometry;
`authoredBy: navmesh-geometry` booleans exclude whole subtrees, and a field marked
`authoredBy: navmesh-body` names a `PhysicsBodyType` — dynamic and kinematic bodies exclude
their subtree the same way. Skinned geometry is excluded. A mirrored placement flips triangle
winding; the cooked mesh's own winding is kept. Unresolved or malformed geometry fails the bake
rather than producing a partial result.

The generated path replaces the level's `.prefab` extension with `.navmesh`. The baker updates
the component's `authoredBy: navmesh` string field and preserves unrelated canonical data. It
stages output and checks the document has not changed before publishing. Publication also
stages the output's `.meta`: minted with `importer = "navmesh"` when absent, while an existing
identity and a recorded importer are kept, so `assets verify` passes without waiting for the
watcher. `Normalize` updates only the generated field; `Preview` reads the existing derived
binary without baking.

Editors invoke the component's C# methods through the [authored action contract](#authored-editor-actions).
Those methods call `SceneNavigationBaker` for Bake, Preview and generated-path normalization;
the component also decides whether its save hook bakes according to the saved toggle state.

`Paradise.Export.NavMesh.NavMeshBakeService` owns the underlying Recast bake, Detour
serialization and preview extraction. Its `NavMeshBakeInput` carries world-space triangles in
the engine's right-handed, Y-up coordinates, in meters, with upward-facing walkable winding.
`NavMeshBakeSettings` defaults to `CellSize = 0.2`, `CellHeight = 0.1`, `AgentRadius = 0.35`,
`AgentHeight = 1.8`, `MaxClimb = 0.3` (meters) and `MaxSlope = 45` (degrees). Coordinates and
settings must be finite; agent height must span at least three cell-height voxels, climb must
be less than agent height, and slope must be at least zero and below 90 degrees. The single-tile
bake permits at most 16,777,216 XZ cells and 8,191 vertical voxels. Reduce geometry bounds or
increase cell size/height when a bake exceeds these limits.

`NavMeshPreview` contains vertices and triangle indices for the baked walkable surface in the
same coordinates as the input. Authored actions return this geometry as a generic viewport
overlay; editors convert it for display without rebaking or interpreting the binary.

A geometry or bake failure leaves the existing binary, sidecar and canonical document intact.
The scene service stages each output beside its destination, refuses a document changed during
the bake, and replaces destinations atomically. If publishing the generated component path
fails after the binary was replaced, it restores the previous binary and sidecar. The outputs
are separate files, so their publication is not a single filesystem transaction.

### Authored editor actions

Components extend editor controls through public static C# methods:

```csharp
[AuthoredButton(DisplayName = "Bake")]
[AuthoredOnSave]
public static void Bake(AuthorActionContext context) { /* project-specific work */ }

[AuthoredToggle(DisplayName = "Auto-bake on Save")]
public static void AutoBake(AuthorActionContext context, bool enabled)
{
    context.Result.Toggles[nameof(AutoBake)] = enabled;
}

[AuthoredOnSave]
public static void BakeAfterSave(AuthorActionContext context)
{
    if (context.ToggleValues.GetValueOrDefault(nameof(AutoBake)))
        Bake(context);
}

[AuthoredPreview(DisplayName = "Preview")]
public static AuthorActionOverlay Preview(AuthorActionContext context)
{
    return new AuthorActionOverlay
    {
        Id = "surface",
        Vertices = [-1f, 0f, -1f, -1f, 0f, 1f, 1f, 0f, -1f],
        Indices = [0, 1, 2],
        Color = [0.15f, 0.8f, 0.35f, 0.35f],
    };
}
```

Buttons also accept no parameters, and toggles may accept just `bool`; both return `void`.
Save hooks take the button signature. Preview providers accept either no parameters or one
`AuthorActionContext` and return an `AuthorActionOverlay`. Invalid, ambiguous, generic, async,
or by-reference signatures produce `PAUT013`. The generated schema publishes `actions` with
method name, display name, kind (`button`, `toggle`, `preview`, or `save`), and documentation.
An `[AuthoredOnSave]` method publishes a `save` entry — alongside its control entry under the
same name when a button or toggle attribute is present — and `save` entries draw no inspector
control. Editors dispatch every `save` entry after a successful save — a marked toggle is
re-invoked with its stored value — and C# decides what the hook does from `context.ToggleValues`
and `context.IsSave`.

```sh
paradise assets invoke-action assets/levels/arena.prefab COMPONENT_GUID Bake \
  --entity OBJECT_GUID --state state.json --response response.json
```

`--value true|false` invokes a toggle; `--on-save` invokes a declared save hook. The optional
state file is a JSON object mapping toggle names to booleans. The CLI discovers and, if needed,
builds the configured game host. For an explicitly built host, pass `--assembly /absolute/host.dll
--no-build`. Only annotated methods can be invoked.

Preview providers use the same `invoke-action` command with neither `--value` nor `--on-save`.
The CLI invokes the provider and wraps its returned overlay in the ordinary action response,
setting `visible` to true. A provider returns geometry instead of mutating `context.Result`;
null returns, result mutations, malformed triangles and invalid colors fail the invocation.
Vertices must be finite XYZ triples, indices must form complete triangles within the vertex
array, and RGBA values must be finite and between zero and one. Empty geometry is valid.
The editor owns visibility for each component/object/provider, persisted outside the canonical
prefab. Enabling a preview requests fresh geometry from C#; disabling it hides the overlay
locally. Enabled previews refresh after successful actions, saves and document reloads. Preview
methods provide geometry and do not implement visibility toggles or save hooks.

`AuthorActionContext` supplies host paths for the project and document, component/object IDs,
requested value, save-hook status, and current toggle state. Methods mount content themselves.
On success the CLI writes `AuthorActionResult`: `toggles`, `documentChanged`, and named
`overlays` of flat world-space `vertices`, triangle `indices`, RGBA `color`, and `visible`.
Editors validate the response before applying it, preserve toggle state outside the canonical
prefab, and convert overlay coordinates only for display. Failed actions do not publish a response.
The triangle transport uses engine right-handed, Y-up coordinates and is independent of editor
APIs. The Blender adapter currently renders it; other editors need their own adapter to use these
controls and overlays.

### Animation contracts

`Paradise.Animation` is a managed ozz-animation port pinned to 0.17: `ozz-skeleton` v2 and
`ozz-animation` v7. Archives are persisted; runtime blobs are not. Builders/optimizer/converter
are managed; runtime skeletons, animations, poses and sampling contexts are unmanaged BLOB layouts.

`SamplingContext.Sample` and `LocalToModel.Compute` allocate nothing. Four-track `Vector128`
interpolation retains ozz's SoA layout; cursor walking remains scalar and variable-index lane
extraction uses a stack store. Use `JointPoses` batch operations in hot paths; its indexer gathers
one joint for attachments/tests.

The skeleton contains the GLB's whole node tree in depth-first, parents-first order, with siblings
ordered by glTF index. Mesh skins map palette slots to joints and inverse binds. Unanimated joints
hold rest pose. `ClipConverter` fills it before the ozz builder's identity padding, bakes STEP holds
and inserts slerped keys for rotation arcs wider than 15°. Quantization is 16-bit; optional sidecar
`[glb] optimize = { tolerance, distance }` uses ozz's 1 mm / 10 cm defaults.

A clip with root motion carries `AnimationBlob.RootMotionJoint`; its archive is ozz's followed by a
`paradise-root-motion` v1 object (tag, version, one int32 joint) in the same archive, which ozz's own
loader stops before. A clip without root motion writes exactly ozz's bytes.

#### Shared skeletons

A skeleton document is an avatar other models' parts may bind to: a `.skinnedmesh` names any
`.skeleton`, and an `.anim` may name one with an optional `skeleton = { guid, path }` (absent: its
own model's, today's cook). Sharing is opt-in by pointing a document at another model's skeleton;
extract keeps minting one skeleton per model and keeps an author's binding to another model's on
re-extraction. A part bound to its own model's skeleton cooks byte-for-byte as before.

Bound to another model's skeleton, the cook matches joints by name as ozz's `gltf2ozz` does with
skeleton import disabled, with no retargeting (`SkeletonBinding`):

- A skinned mesh's palette is re-indexed to the skeleton's joints; a skinned draw's node keeps its
  joint when the skeleton has one of that name and is −1 (the model's origin) otherwise.
- A clip's tracks are re-addressed to the skeleton's joints and cooked over it, so its track count
  is the skeleton's joint count. Unanimated paths take the skeleton's rest pose; a root-motion joint
  follows by name.
- Build errors, naming the joint: a skin joint the skeleton lacks, and a matched joint (a skin
  joint, an animated node, the root-motion joint, or an ancestor of one) whose name occurs more than
  once on either side or whose parent has another name in the skeleton. Name equality alone is not
  compatibility.
- A warning, not an error: skeleton joints the clip's model lacks (they hold rest pose, as a face rig
  an animation pack does not drive should) and animated nodes the skeleton lacks (dropped).

The skeleton reference must name a `.skeleton` document. `verify` reports a dangling reference
(the reference check), one naming another kind, and every binding error above, through the same
cooked-model memo as the other model checks; the missing-joint warning is reported by `verify` and
logged by the build. The skeleton's document and model are inputs of the part that binds to it, so
editing either re-cooks the part, and `ReferenceGraph` records the `skeleton` site for `mv`, `rm`,
`refs` and `verify --fix`. `SharedSkeletonTests` holds a clip cooked against a shared skeleton to
`GltfAnimationRig` on its own GLB within the golden tolerance.

`OzzParityTests` compares generated archives byte-for-byte against native fixtures. The glTF
reference sampler lives only in pipeline tests. `Paradise.Animation.Benchmarks` compares blob,
managed and glTF runtimes; `PARADISE_OZZ_NATIVE` selects the native shim and
`PARADISE_BENCHMARK_GLB` selects a character asset. `MixerBenchmarks` measures a player frame by
input count, with and without layers, against the two-slot cross-fade frame.

#### Root motion

A clip opts in per clip from the model's sidecar, as the Blender addon writes it (ParadiseBlenderEditor#47):

```toml
[glb]
clips = [ { index = 2, name = "Walk_Loop", root_motion = true, root_bone = "root" } ]
```

An entry is keyed by the clip's glTF animation index (in the converted GLB for a converted source) and, for a
`.blend` with asset collections, by `asset`, the collection's GUID; an entry without `asset` is the whole-file
model's. `GlbImportSettings.ClipSetting` reconciles entries with the current clip names as the addon's panel
does: an entry applies at its index while its `name` is empty or still that clip's, otherwise it follows its name
to the one clip that has it now, or stays at its index when none or several do; an entry past the last clip
applies to none and a repeated index keeps the last. `root_motion` absent or false is today's clip,
byte-for-byte. `root_bone` absent auto-detects the skin's root joint (`CookedGlb.SkinRoot`: its first joint whose
parent is not one of its joints, `skins[0].joints[0]` on a Blender rig); a name resolves to the skin joint of
that name, else any node of the tree. A name nothing has, or auto-detection without a skin, fails the clip's cook
and `verify` naming the bone, the clip and the sidecar. The sidecar is read through the build's observed file
system, so toggling a flag re-cooks the clip. `verify` reports a malformed entry under `[glb].clips`.

Travel is the root-motion joint's model-space origin projected on the ground plane (X and Z), measured on the
sampled pose before the snap; height stays in the pose, so a bob or crouch is animation, not travel.
`RootMotionDelta.Translation` is in model space, the actor's, so a host turns it into world space by the actor's
rotation; its Y is always zero. Rotation is not extracted: a root that turns keeps turning in the pose.

- **Headless sampling.** `RootMotionSampler` needs only the skeleton: `Delta(clip, time, advance, loop)` is the
  travel from `time` over `advance` clip seconds (elapsed seconds times the rate; negative plays backwards).
  A looping step adds the cycle's travel (`P(duration) − P(0)`) once per wrap, so a step across the end never
  jumps back; a one-shot clamps at its ends. `Position(clip, time)` is the joint's model-space origin. A clip
  without root motion has none.
- **Snap.** The root-motion joint's local translation moves so its origin stands over its rest position on the
  ground plane, at the height it has; its rotation and the joints below it are untouched. For a root that rests
  at the origin, `root` on a Blender rig, that is zero offset from the actor. `RootMotionSampler.Snap` does it
  to a pose a host sampled itself; `AnimationPlayer` does it to each root-motion playback before blending.
- **Player.** `AnimationPlayer.Advance` leaves the step's travel in `RootMotion`; `PlaybackState.RootMotion` is
  one playback's own. Each root-motion playback contributes its clock's travel (across loop wraps and sync-group
  wraps, at its rate) scaled by its root-motion joint's share in the pose `Evaluate` composes after the step: its
  weight relative to its layer, its layer's effective weight and mask at that joint, and what the override layers
  above leave visible. Playbacks without root motion keep their travel in the pose and contribute none, so in a
  blend of flagged and unflagged clips each clip's travel shows exactly once, partly in the actor and partly in
  the pose. Additive layers neither contribute nor hide. `Seek`, joining a sync group and the first `Add` move a
  clock without travel; a zero step reports zero, for the player and for every playback.
  Each playback is snapped through its own clip's parent chain before the local poses blend, so "exactly once"
  is exact when the blended clips agree on the root-motion joint's ancestors: a top-level `root`, or a joint
  whose ancestors hold their rest pose, as on a Blender rig. When the ancestors rotate differently per clip (a
  `pelvis` override under an animated `root`, cross-faded), the actor's travel plus what stays in the pose
  drifts from the authored total by the difference those rotations make; blending unsnapped poses and snapping
  the result would remove it.
- **Determinism.** Travel uses scalar arithmetic in a fixed order, with no dot-product or fused multiply-add
  intrinsics, so the same clip, skeleton and times give the same bits on every run and platform; a snapshot
  test pins them.

A host drives an actor per fixed step with either the player (`Advance(dt)`, read `RootMotion`, `Evaluate`) or,
with no pose at all, `RootMotionSampler.Delta(clip, time, dt * rate, loop)` keyed by its own clip table.

#### Animation player

`AnimationPlayer` plays any number of clips on one skeleton. Each `PlaybackHandle` is one clip
instance with its own clock, rate, weight and sampling cache, so a clip can play several times at
once; a handle goes stale when its playback is removed and never identifies a later one. Hosts
call `Advance` then `Evaluate` and hand `ModelMatrices` to `SkinningPalette.Compute`.

```csharp
using var player = new AnimationPlayer(skeleton, playbackCapacity: 8);
var locomotion = player.AddSyncGroup();
player.Synchronize(player.Add(walk, weight: 0.7f), locomotion);
player.Synchronize(player.Add(run, weight: 0.3f), locomotion);
var upper = player.AddLayer(AnimationLayerMode.Override, 1f, JointMask.Branch(ref skeleton.Value, "spine_02"));
player.Play(reload, upper, fadeSeconds: 0.15f, loop: false);
player.Advance(deltaSeconds);
player.Evaluate();
```

- **Layers** compose bottom to top over the rest pose, starting from `BaseLayer`. A layer blends its
  playbacks by relative weight — scaling every weight of a layer by one factor changes nothing —
  then overrides (`AnimationLayerMode.Override`) or adds to (`Additive`) the pose beneath by its own
  weight in 0..1, scaled per joint by an optional `JointMask`. A lone playback keeps full influence at
  any positive weight; fade or `Stop` its layer to reveal the pose beneath. Layers below the topmost
  unmasked override at full weight are hidden and not sampled.
- **Blending** (`PoseBlender`) normalizes each joint by the weight it received: translations and
  scales average, rotations accumulate on the running sum's hemisphere and normalize once. It never
  chains pairwise lerps, whose result depends on their order. A joint no input reached takes the rest
  pose, or identity for additive deltas.
- **Fades** (`FadeWeight`, `CrossFade`, `FadeOut`, a layer's `FadeWeight`) run on elapsed seconds,
  whatever the rates, and an interrupted fade continues from the value it reached, so the pose never
  jumps; outgoing playbacks keep advancing. `CrossFade` first rescales its layer's weights and running
  fades to sum to 1, which leaves the pose unchanged; a playback already fading out keeps its schedule,
  so however often cross-fades restart, it is gone within one fade of leaving. `SetWeight` ends a fade.
  `Play` makes a clip its layer's only playback, fading the others out and removing them at zero, and
  fades a layer that showed nothing in from the pose beneath; `Stop` fades a layer out, then removes
  its playbacks. Both ride a fade of their own and leave the layer's weight as set.
- **Additive** clips have their own type, `AdditiveAnimationBlob`, built by `AdditiveAnimationBuilder`
  from raw keys or a cooked clip against a reference pose. The convention is ozz 0.17's: translation
  minus the reference, `conjugate(reference) × rotation`, scale over the reference, applied as
  `pose × lerp(identity, delta, weight)`. Additive clips play only in additive layers, absolute clips
  only in override layers.
- **Sync groups** drive looping members from one normalized phase that advances over their
  weight-averaged duration, so gaits of different lengths stay in step; at zero total weight the phase
  holds. Joining takes the group's phase (an empty group takes the joiner's), leaving keeps the
  position, and a member refuses `Seek` and `Pause`; its own rate applies again once it leaves.

`Advance` and `Evaluate` allocate nothing, nor do weight, fade, rate, time or mask changes, nor
`Play`, `Stop` and removal within reserved capacity. The output pose and matrices live in one blob
sized by the skeleton; each playback slot owns its sampling-context blob for the player's life, so
growing past `Reserve` resizes only managed slot arrays and never moves a blob. `LocalPose` and
`ModelMatrices` stay valid until `Dispose`; read `Playbacks` and `Layers` before the next add or
remove. The player does not own clips, masks or the skeleton. One owner drives a player; players
sharing only immutable assets may evaluate concurrently.

### Importers and extraction

- `ImporterChain` alone walks importers. `Claims` reads only path/header data; sidecar creation
  records the chosen importer. Never overwrite a recorded name or fall back from an unknown name.
  Keep importer extension guards for hand-edited sidecars; a declined import is a build error.
- Builds must not edit committed sidecars to choose an importer. Build-time reconciliation uses
  `RewriteSources = false`: sidecar identity repair may not move authored document paths.
- Watchers mint tool-owned GLB part documents; `extract` may overwrite a stale part belonging to
  that GLB, never one belonging to another. Materials, textures and prefabs become authored when
  created and only `extract` writes them.
- Sidecar extraction fingerprints track both container and document state; material fingerprints
  cover only glTF-expressible fields. Refuse extraction when both sides changed. A key added to the
  expressible fields is written only where the source has the value, or every existing document's
  fingerprint would move; taking the source drops an expressible key the source no longer has, and
  keeps only the document's Paradise-only keys.
- KTX2 is build output only; `verify` rejects it beneath `assets/`.
- Read sidecar inline tables through both `CanonicalTomlTable` and `CanonicalInlineTable` because
  root-level inline tables may deserialize as generic tables.

### References

`ReferenceGraph` is derived from `AssetIndex` and importer-declared `References`, never persisted.
Document reference lists stay in documents. Container references live in `[glb]` sidecar data
because source containers are never rewritten. Preserve edges to missing identities and their
paths so diagnostics can identify their referrers.

- `mv` follows `DependentsOf` plus `Unreadable` assets through the importer rewrite API.
- `rm` refuses referenced assets unless forced; it never clears a reference slot.
- Watchers follow moved identities' dependents, deferring and retrying files still in debounce.
- Use `ReferenceChain` and `IAssetImporter.Rewrite`; verbs must not branch on extensions.
- Unrecorded container URIs remain `PathOnly`; moves follow only those they touched and report
  unresolved cases without rewriting unrelated sources.
