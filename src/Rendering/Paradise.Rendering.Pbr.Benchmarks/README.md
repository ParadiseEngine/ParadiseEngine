# Paradise.Rendering.Pbr.Benchmarks

Measures `PbrRenderer` on a large instanced scene, comparing the CPU path with the GPU-driven path
(`PbrVisibilitySettings.GpuDriven`), with and without occlusion and multi-draw (#457). The scene has a
ground plane and up to 50,000 instances of 200 meshes, each with three levels of detail, using eight
materials and lit by a shadowing sun with four cascades. It renders headless at 1280x720.

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --instances 50000 --moving 500 --only multi-draw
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

Every frame starts with the GPU idle. Each column is a median over the measured frames:

| Column | What it measures |
|---|---|
| Engine | The renderer's own CPU work: extraction, feature setup, graph compile and uploads |
| Submit | Encoding the frame and handing it to the driver |
| Frame | Wall time until the GPU has finished |
| GPU passes | The sum of the passes' GPU timestamps |
| Scene calls, Shadow calls | Draw calls in the main pass and in the shadow views |

`ParadiseProfiling` is what turns on the CPU phase timings and the timestamps. The GPU-driven rows
need an adapter with indirect first instance, without which the renderer stays on the CPU path. The
multi-draw rows also need multi-draw indirect under Dawn's `allow_unsafe_apis`. Where the adapter
lacks either one, the tool prints the row with the missing feature instead of numbers.

## Results

These were measured on an AMD RX 6900 XT under WSL2, running Dawn's Vulkan backend over Mesa's Dozen
(Vulkan on D3D12). The scene is static and renders at 1280x720; each figure is the median of 20 frames
after 5 warm-up frames:

```sh
dotnet run -c Release -f net11.0 -p:ParadiseProfiling=true --project src/Rendering/Paradise.Rendering.Pbr.Benchmarks -- --frames 20 --warmup 5
```

| Instances | Path | Engine ms | Submit ms | Frame ms | GPU passes ms | Scene calls | Shadow calls |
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
- **GPU passes.** They take about the same time on both paths. The scene is an open field, so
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

| Instances | Path | Engine ms | Submit ms | Frame ms | GPU passes ms | Scene calls | Shadow calls |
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

| Path | Engine ms | Submit ms | Frame ms | GPU passes ms |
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
- **GPU passes** are shorter on the GPU-driven path here (20 ms against 28 ms at 50,000 instances).
- **Occlusion** costs 1–3 ms on the GPU-driven path and up to 20 ms on the CPU path. The open field
  gives it little to reject.
