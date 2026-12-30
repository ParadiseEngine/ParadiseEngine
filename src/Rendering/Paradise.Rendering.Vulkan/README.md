# Paradise.Rendering.Vulkan

A native Vulkan 1.3 backend for `Paradise.Rendering`, beside the Dawn/WebGPU one (#479). A Vulkan 1.2 device with
`VK_KHR_dynamic_rendering` and `VK_KHR_synchronization2` works too, which is what Mesa's Dozen offers under WSL2. Both run the same command
streams and the same renderers (PBR, SDF). Dawn stays the default, the macOS and browser backend and the
reference the pixel tests compare against. Vulkan adds the device's advanced features, each behind an
`IRenderer` capability that is false on Dawn, so a renderer that checks the capability keeps its WebGPU path
everywhere else.

```csharp
using var renderer = VulkanRenderer.Create(surface, new VulkanRendererOptions { PresentMode = VulkanPresentMode.Mailbox });
// or headless, for tools and tests:
using var headless = VulkanRenderer.CreateHeadless(new VulkanRendererOptions(), 1280, 720);
```

`VulkanRenderer.IsSupported()` says whether a recent enough Vulkan loader is present without creating anything;
`Create` throws `VulkanUnavailableException` when no device qualifies. `Adapter` names the physical device chosen,
its driver and its type, and `Adapter.IsSoftware` tells lavapipe, or Dozen on WARP, from a GPU.

## Capabilities

| Capability | Vulkan feature | Used by |
|---|---|---|
| `SupportsIndirectFirstInstance`, `SupportsMultiDrawIndirect` | core `drawIndirectFirstInstance`, `multiDrawIndirect` | PBR GPU-driven path and instancing (as on Dawn) |
| `SupportsMultiDrawIndirectCount` | 1.2 `drawIndirectCount` | `MultiDrawIndexedIndirectCount`; PBR GPU-driven groups skip empty draws |
| `SupportsBindless`, `BindlessCapacity` | descriptor indexing: runtime arrays, partially bound, update-after-bind, non-uniform indexing | unbounded `Texture2D t[]` bindings (`BindGroupLayoutEntryDesc.Count == 0`); PBR material records on the GPU-driven path |
| `MaxSampledTexturesPerShaderStage` | `maxPerStageDescriptorSampledImages`, or `maxDescriptorSetSampledImages` where less | PBR extended materials; `VulkanRendererOptions.MaxSampledTexturesPerShaderStage` holds it lower |
| `SupportsAsyncCompute` | a compute-only queue family | `PassBuilder.AsyncCompute()`; PBR light binning |
| `SupportsRayQuery` | `VK_KHR_acceleration_structure`, `VK_KHR_ray_query` | acceleration structures; PBR ray-traced AO |
| `SupportsRayTracingPipeline` | `VK_KHR_ray_tracing_pipeline` | `CreateRayTracingPipeline`, `TraceRays`; backend tests |
| `SupportsMeshShaders`, `SupportsTaskShaders` | `VK_EXT_mesh_shader` | `CreateMeshPipeline`, `DrawMeshTasks`; backend tests |
| `SupportsSubgroupOperations`, `SubgroupSize` | 1.1 subgroup basic, vote, ballot, arithmetic and shuffle in compute | wave intrinsics in compute; backend tests |
| `SupportsShaderInt64Atomics` | 1.2 `shaderBufferInt64Atomics` | 64-bit buffer atomics; backend tests |
| `SupportsPassTiming` | timestamps on the graphics queue | `ReadPassTimings` in every build, not only with `PARADISE_PROFILING` |

`VulkanRendererOptions.DisabledFeatures` turns any of them off on capable hardware, which is how the tests run the
fallback paths and how the shared test backend matches Dawn's defaults.

## Options and environment

| Variable / option | Meaning |
|---|---|
| `PARADISE_VULKAN_VALIDATION=1` / `Validation` | Loads the Khronos validation layer; its messages go to the renderer's `ILogger`, and an error fails the next submission or readback with `VulkanValidationException`. Fails to start when the layer is missing. |
| `PARADISE_VULKAN_DEVICE=<text>` / `DeviceName` | Picks the first device whose name contains the text (`llvmpipe`, `Microsoft` for Dozen); otherwise the most capable one. |
| `PARADISE_VULKAN_1_2=1` / `LimitToVulkan12` | Runs the Vulkan 1.2 path (dynamic rendering and synchronization2 through their extensions) on any device. |
| `PARADISE_GPU_TIMEOUT_SECONDS` | How long readbacks and frame pacing wait for the GPU (5 s by default). |
| `PARADISE_RENDER_BACKEND=vulkan` | Makes the PBR and SDF GPU test suites run on this backend. |
| `PARADISE_REQUIRE_GPU=1` / `hardware` | In the test suites: a GPU test without a device fails instead of skipping, and with `hardware` so does one on a software device such as lavapipe, by the physical device's type (see `docs/development/rendering.md`). |
| `PresentMode`, `FramesInFlight`, `AllowCapture` | Swapchain present mode (falling back to FIFO), frames recorded ahead, and whether frames can be captured. |

The Vulkan loader's own errors, such as a driver that fails to load, go to the `ILogger` as errors with or without
validation. A registered layer whose manifest is gone, as an uninstalled program leaves on Windows, is a warning: the
loader skips it.

## How it matches WebGPU

The engine's shaders and renderers are written against WebGPU's rules, and the backend reproduces them:

- Slang compiles every shader once to WGSL and SPIR-V, with one reflection for both (`src/Slang.targets`).
  `SpirvOnly="true"` compiles a shader WGSL cannot express (ray queries, mesh shaders, wave operations, 64-bit
  atomics, unbounded arrays) to SPIR-V alone.
- Slang's SPIR-V gives `SV_InstanceID` and `SV_VertexID` Direct3D's meaning, without the first instance and base
  vertex. The module patcher makes them read Vulkan's `InstanceIndex` and `VertexIndex`, which match WGSL. It
  also adds the `NonUniform` decoration to descriptors loaded through `NonUniformResourceIndex`, which Slang
  leaves off.
- Clip space is +Y up (a negative-height viewport), depth is [0, 1], and the headless target is B8G8R8A8 and
  reads back top-down, like Dawn's.
- WebGPU bind groups map one-to-one to descriptor sets; uniform offsets align to at least 256 bytes.

## Synchronization and lifetime

- Barriers are derived per buffer and per image subresource from how each pass binds a resource (the bind
  groups it sets, its attachments, vertex, index and indirect buffers), with synchronization2 and the
  generic attachment and read-only image layouts.
- Uploads (`UpdateBuffer`, `WriteTexture`, acceleration-structure builds) are recorded into a command buffer
  submitted ahead of the next frame, opening with a full barrier.
- One timeline semaphore per queue retires everything: destroyed resources, staging chunks, command pools and
  descriptor pools are released once the timeline passes the last submission that could use them. Handles
  turn stale at once (`StaleHandleException`).

## Async compute

Where the device has a compute-only queue family, buffers and images that are not attachments are created
concurrent between the graphics and compute families. A compute pass marked `AsyncCompute()` whose resources
are all shared then runs on the compute queue:

1. The graphics work recorded before it is submitted, and the compute submission waits for it.
2. The passes after it overlap it, until one binds a resource it used. That pass starts a new graphics
   submission that waits for the compute work.
3. A frame's last graphics submission always waits for all of its async work, so frame completion, readback
   and retirement stay keyed on the graphics timeline.

A pass that binds an attachment, or any pass on a device without such a family, runs in order: the hint never
changes results. PBR uses it for light binning, which reads only uploaded data and so starts before the
shadow maps.

## Host passes

`VulkanHostPass` records native commands (for a UI library, say) into the frame with `VulkanHostPassContext`,
which carries the command buffer, the target image and view, and `VulkanNativeHandles`. The renderer puts full
barriers around it, and a host pass waits for all async work in flight.

## Tests

`Paradise.Rendering.Vulkan.Test` covers the raster conventions, compute, validation, readback, every optional
feature and the async paths. With `PARADISE_RENDER_BACKEND=vulkan`, the PBR and SDF GPU suites run on this
backend as well, and both compare their frames with Dawn's on the same device; `PARADISE_VULKAN_1_2=1` runs them on
the Vulkan 1.2 path. CI runs the Vulkan and SDF suites on lavapipe under the validation layer.

Each test creates its own device. Run the GPU suites with a bounded `--maximum-parallel-tests`, as CI does: on an
RX 6900 XT under Windows, a dozen devices rendering at once made the driver end the test process, while four
ran the PBR suite cleanly.
