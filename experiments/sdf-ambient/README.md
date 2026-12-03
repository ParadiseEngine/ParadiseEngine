# Experiment: reflections from the ambient pass (#472)

Not for merging. One build of `Paradise.Rendering.Sdf.Benchmarks` measures every variant,
chosen at startup with `PARADISE_SDF_EXPERIMENT`:

| Value | What frames do |
| --- | --- |
| unset | exactly as `main` |
| `refl-half` | reflection frames: sky-lit scene pass writing the half-float G-buffer, the ambient pass traces the reflections |
| `refl-exact` | the same, the normal in full precision (`Rgba32Float` + `Rgba16Float`) |
| `refl-refold` | half-float G-buffer; the ambient pass folds the field again for the normal where it traces |
| `zero1`, `zero2` | frames without probes or reflections: the plain scene program plus one or two `Rgba16Float` attachments holding zeros, no ambient pass |

## Run

```
git clone https://github.com/ParadiseEngine/ParadiseEngine pe-main            # main, plus the build fix of #483 until it merges
git clone -b experiment/sdf-ambient-reflections https://github.com/ParadiseEngine/ParadiseEngine pe-exp
dotnet build pe-main/src/Rendering/Paradise.Rendering.Sdf.Benchmarks -c Release -f net11.0 -p:ParadiseProfiling=true
dotnet build pe-exp/src/Rendering/Paradise.Rendering.Sdf.Benchmarks -c Release -f net11.0 -p:ParadiseProfiling=true
```

1. Timestamps. Try `--timestamps true` once (the default). If the device survives, use GPU ms;
   otherwise `--timestamps false` and wall clock.
2. Attachment cost:
   `python pe-exp/experiments/sdf-ambient/abx.py 6 plain=pe-exp zero1=pe-exp@PARADISE_SDF_EXPERIMENT=zero1 zero2=pe-exp@PARADISE_SDF_EXPERIMENT=zero2 -- --frames 120 --only garden,blended12`
3. Reflections, at 1920x1080 and 3840x2160 (`--size 3840x2160 --frames 60`):
   `python pe-exp/experiments/sdf-ambient/abx.py 6 main=pe-main exp=pe-exp half=pe-exp@PARADISE_SDF_EXPERIMENT=refl-half exact=pe-exp@PARADISE_SDF_EXPERIMENT=refl-exact refold=pe-exp@PARADISE_SDF_EXPERIMENT=refl-refold -- --frames 120 --only garden,garden-reflections,garden-gi,garden-all`
4. Images: run the benchmark once per configuration with `--out DIR --only garden*`, then
   `--diff mainDir variantDir`.

Nothing else should use the GPU during a run.

## On the WSL2 host (Dawn → Vulkan → Mesa Dozen → D3D12), for comparison

- Each extra attachment cost the plain scene pass ~0.3 ms at 1080p on `garden` (5.82 → 6.30 → 6.57 ms).
- `refl-half` was +6.3% on garden-reflections and +2.0% on garden-all against main.
- Images against main, garden-reflections, pixels over 2/255: half 514 (max 119/255), exact 84 (max 61), refold 181 (max 118).
  The rest of exact's comes from the hit point recovered from depth.
